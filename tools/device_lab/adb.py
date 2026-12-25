"""Safe ADB wrapper, device discovery, APK/path/forward isolation guards, and Android telemetry parsers."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import posixpath
import re
import shlex
import tempfile
from typing import Any, Literal

from .apk_verify import PORT_SETUP_RULES_HASH_RE, verify_apk_before_install
from .command_runner import CommandRunner, SubprocessRunner
from .models import (
    CommandResult,
    DEFAULT_COMMAND_TIMEOUT_S,
    DeviceProfile,
    ExitInfoResult,
    GfxinfoProbeResult,
    MeminfoSnapshot,
    PROTECTED_PERSONAL_PACKAGES,
    SafetyPolicy,
    ThermalSnapshot,
    validate_test_package,
)

SERIAL_FORMAT_RE = re.compile(r"^[A-Za-z0-9._:-]{2,128}$")
EMULATOR_SERIAL_RE = re.compile(r"^emulator-\d+$", re.IGNORECASE)
EMULATOR_HARDWARE_RE = re.compile(r"\b(goldfish|ranchu|cuttlefish|vsoc|vbox86|nox|bluestacks)\b", re.IGNORECASE)

ALLOWED_GETPROP_RE = re.compile(r"^ro\.[a-zA-Z0-9._-]{1,96}$")
LOGCAT_TIMESTAMP_RE = re.compile(r"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}$")

# Shell/glob metacharacters forbidden anywhere in remote paths
UNSAFE_PATH_CHARS_RE = re.compile(r"[;&|$`><(){}\[\]*?!~#'\"\\\r\n\t]")

RIMWORLD_DATA_REL = "home/unity3d/Ludeon Studios/RimWorld by Ludeon Studios"

OWNED_TEMP_GAME_FILES: frozenset[str] = frozenset(
    {
        "game/agent.txt",
        "game/agentcmd.txt",
        "game/perftest.txt",
        "game/perfcmd.txt",
        "game/mobile.txt",
        "game/args.txt",
    }
)

OWNED_SMOKE_MOD_FILES: frozenset[str] = frozenset(
    {
        "game/Mods/ColonyAutonomy.SmokeTest/About/About.xml",
        "game/Mods/ColonyAutonomy.SmokeTest/1.7/Assemblies/ColonyAutonomy.SmokeTest.dll",
    }
)

OWNED_SMOKE_MOD_DIRS_ORDERED: tuple[str, ...] = (
    "game/Mods/ColonyAutonomy.SmokeTest/1.7/Assemblies",
    "game/Mods/ColonyAutonomy.SmokeTest/1.7",
    "game/Mods/ColonyAutonomy.SmokeTest/About",
    "game/Mods/ColonyAutonomy.SmokeTest",
)

OWNED_CONFIG_FILES: frozenset[str] = frozenset(
    {
        f"{RIMWORLD_DATA_REL}/Config/ModsConfig.xml",
    }
)

OWNED_LAB_SAVE_REL_RE = re.compile(
    rf"^{re.escape(RIMWORLD_DATA_REL)}/Saves/ca_lab_[a-z0-9_]{{1,48}}\.rws$"
)

READABLE_LOG_FILES: frozenset[str] = frozenset(
    {
        "logs/stderr.txt",
        "logs/stderr-1.txt",
        "setup/result.txt",
        "setup/version.txt",
        "game/port-setup.txt",
        "game/Version.txt",
        f"{RIMWORLD_DATA_REL}/Logs/Player.log",
        f"{RIMWORLD_DATA_REL}/Logs/Port17.log",
        f"{RIMWORLD_DATA_REL}/Config/Prefs.xml",
    }
)

READABLE_SETUP_PROBE_FILES: frozenset[str] = frozenset(
    {
        "game/Assembly-CSharp.dll",
        "game/Assets.zip",
        "game/Data/Core/About/About.xml",
    }
)

PM_PATH_APK_RE = re.compile(r"^package:(/data/app/[^\r\n;'\"`$\\]+\.apk)$")
WM_SIZE_RE = re.compile(r"(?:Override|Physical)\s+size:\s*(\d+)x(\d+)", re.IGNORECASE)

MALI_G720_RISK_RE = re.compile(r"(mali[\s\-_]*g720|mt6989|dimensity\s*9300)", re.IGNORECASE)
MEMTOTAL_RE = re.compile(r"^MemTotal:\s+([0-9]+)\s+kB", re.MULTILINE)
MEMINFO_HEADER_PID_RE = re.compile(r"\*\*\s+MEMINFO\s+in\s+pid\s+(\d+)\s+\[([^\]]+)\]\s+\*\*", re.IGNORECASE)
TOTAL_PSS_RE = re.compile(r"TOTAL\s+PSS:\s*([0-9]+)", re.IGNORECASE)
TOTAL_RSS_RE = re.compile(r"TOTAL\s+RSS:\s*([0-9]+)", re.IGNORECASE)
NATIVE_HEAP_PSS_RE = re.compile(r"^\s*Native Heap\s+([0-9]+)", re.MULTILINE)
GRAPHICS_PSS_RE = re.compile(r"^\s*(?:Graphics|EGL mtrack|GL mtrack)\s+([0-9]+)", re.MULTILINE)
THERMAL_STATUS_RE = re.compile(r"Current\s+Status\s*:\s*([0-6])", re.IGNORECASE)
BATTERY_TEMP_RE = re.compile(r"^\s*temperature:\s*(-?[0-9]+)", re.MULTILINE | re.IGNORECASE)
USB_POWERED_RE = re.compile(r"^\s*(?:USB|AC|Wireless)\s+powered:\s*(true|false)", re.MULTILINE | re.IGNORECASE)
CHARGE_COUNTER_RE = re.compile(r"^\s*Charge\s+counter:\s*([0-9]+)", re.MULTILINE | re.IGNORECASE)
VULKAN_FEATURE_RE = re.compile(r"feature:android\.hardware\.vulkan\.version=(\d+)")
GLES_RENDERER_RE = re.compile(r"GLES:\s*([^,\n]+),\s*([^,\n]+),\s*(.+)")

EXIT_BLOCK_START_RE = re.compile(r"^\s*ApplicationExitInfo\s+#(\d+)\s*:", re.IGNORECASE)
EXIT_PID_RE = re.compile(r"\bpid=(\d+)\b", re.IGNORECASE)
EXIT_TIMESTAMP_RE = re.compile(r"\btimestamp=(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}(?:\.\d+)?)\b", re.IGNORECASE)
EXIT_PROCESS_RE = re.compile(r"\bprocess=([^\s]+)", re.IGNORECASE)
EXIT_REASON_RE = re.compile(
    r"\breason=(?:(\d+)\s*\(\s*([A-Z_ ]+)\s*\)|([A-Z_]+)\b)",
    re.IGNORECASE,
)

KNOWN_EXIT_REASONS: frozenset[str] = frozenset(
    {
        "UNKNOWN",
        "EXIT_SELF",
        "SIGNALED",
        "LOW_MEMORY",
        "CRASH",
        "REASON_CRASH",
        "CRASH_NATIVE",
        "REASON_CRASH_NATIVE",
        "ANR",
        "REASON_ANR",
        "INITIALIZATION_FAILURE",
        "REASON_INITIALIZATION_FAILURE",
        "PERMISSION_CHANGE",
        "EXCESSIVE_RESOURCE_USAGE",
        "USER_REQUESTED",
        "USER_STOPPED",
        "DEPENDENCY_DIED",
        "OTHER",
        "FREEZER",
        "PACKAGE_STATE_CHANGE",
        "PACKAGE_UPDATED",
    }
)

CLEAN_INTENTIONAL_EXIT_REASONS: frozenset[str] = frozenset(
    {
        "USER_REQUESTED",
        "USER_STOPPED",
        "EXIT_SELF",
    }
)
CRASH_EXIT_REASONS: frozenset[str] = frozenset(
    {
        "CRASH",
        "REASON_CRASH",
        "CRASH_NATIVE",
        "REASON_CRASH_NATIVE",
        "INITIALIZATION_FAILURE",
        "REASON_INITIALIZATION_FAILURE",
        "LOW_MEMORY",
        "SIGNALED",
    }
)
ANR_EXIT_REASONS: frozenset[str] = frozenset(
    {
        "ANR",
        "REASON_ANR",
        "EXCESSIVE_RESOURCE_USAGE",
    }
)


def redact_serial(serial: str, salt: str = "colony-autonomy-device-lab-v1") -> str:
    """Produce a deterministic schema-valid redacted device alias (`device-<12-hex>`)."""
    digest = hashlib.sha256(f"{salt}:{serial}".encode("utf-8")).hexdigest()[:12]
    return f"device-{digest}"


def validate_adb_serial(serial: str, *, reject_emulator: bool = True) -> str:
    """Validate an explicit ADB serial string, preventing CLI option injection and emulators."""
    if not isinstance(serial, str):
        raise ValueError("ADB device serial must be a string.")
    cleaned = serial.strip()
    if not cleaned:
        raise ValueError("Explicit ADB device serial is required and must not be empty.")
    if cleaned.startswith("-"):
        raise ValueError("Invalid ADB device serial (leading '-' option injection refused).")
    if not SERIAL_FORMAT_RE.fullmatch(cleaned):
        raise ValueError("Invalid ADB device serial characters.")
    if reject_emulator and EMULATOR_SERIAL_RE.fullmatch(cleaned):
        raise PermissionError(
            "Refused Android emulator target; CA Device Lab requires an authorized physical ARM64 Android device."
        )
    return cleaned


def normalize_and_validate_remote_path(
    remote_path: str,
    package_id: str,
    *,
    purpose: Literal["push", "remove", "pull", "rmdir", "stat"],
) -> tuple[str, str]:
    """Normalize and allowlist an isolated remote path under `/sdcard/Android/data/<lab_pkg>/files/`.

    Rejects traversal (`..`, `.`), duplicate slashes, control characters, backslashes, shell/glob
    metacharacters, protected personal packages, and any path not explicitly allowlisted for `purpose`.
    Returns `(normalized_remote_path, relative_path_under_files)`.
    """
    safe_pkg = validate_test_package(package_id)
    if not isinstance(remote_path, str) or not remote_path:
        raise PermissionError("Remote device path must be a non-empty string.")
    if any(ord(ch) < 32 or ord(ch) == 127 for ch in remote_path):
        raise PermissionError("Refused remote device path containing control characters.")
    if UNSAFE_PATH_CHARS_RE.search(remote_path):
        raise PermissionError("Refused remote device path containing shell/glob metacharacters or backslashes.")

    for protected in PROTECTED_PERSONAL_PACKAGES:
        if f"/{protected}/" in remote_path or remote_path.endswith(f"/{protected}"):
            raise PermissionError(f"Refused path touching protected personal package '{protected}'.")

    expected_prefix = f"/sdcard/Android/data/{safe_pkg}/files/"
    if not remote_path.startswith(expected_prefix):
        raise PermissionError(
            f"Refused device path outside isolated lab package files root ({expected_prefix})."
        )

    rel_part = remote_path[len(expected_prefix) :]
    if not rel_part or rel_part.endswith("/"):
        raise PermissionError("Remote device path must name a concrete allowlisted entry, not a root/trailing slash.")

    segments = rel_part.split("/")
    for seg in segments:
        if not seg or seg in (".", ".."):
            raise PermissionError("Refused remote device path containing traversal or empty path segments.")

    normalized = posixpath.normpath(remote_path)
    if normalized != remote_path:
        raise PermissionError("Refused non-canonical remote device path.")

    if purpose == "push":
        allowed = (
            rel_part in OWNED_TEMP_GAME_FILES
            or rel_part in OWNED_SMOKE_MOD_FILES
            or rel_part in OWNED_CONFIG_FILES
            or bool(OWNED_LAB_SAVE_REL_RE.fullmatch(rel_part))
        )
        if not allowed:
            raise PermissionError(f"Refused write to non-allowlisted lab path '{rel_part}'.")
    elif purpose == "remove":
        allowed = (
            rel_part in OWNED_TEMP_GAME_FILES
            or rel_part in OWNED_SMOKE_MOD_FILES
            or rel_part in OWNED_CONFIG_FILES
            or bool(OWNED_LAB_SAVE_REL_RE.fullmatch(rel_part))
        )
        if not allowed:
            raise PermissionError(
                f"Refused removal of non-owned path '{rel_part}'; removal is restricted strictly to owned temporary lab files."
            )
    elif purpose == "rmdir":
        if rel_part not in OWNED_SMOKE_MOD_DIRS_ORDERED:
            raise PermissionError(f"Refused rmdir on non-owned directory '{rel_part}'.")
    elif purpose == "pull":
        allowed = (
            rel_part in READABLE_LOG_FILES
            or rel_part in OWNED_CONFIG_FILES
            or rel_part in OWNED_TEMP_GAME_FILES
            or rel_part in OWNED_SMOKE_MOD_FILES
            or bool(OWNED_LAB_SAVE_REL_RE.fullmatch(rel_part))
        )
        if not allowed:
            raise PermissionError(f"Refused pull of non-allowlisted device path '{rel_part}'.")
    elif purpose == "stat":
        allowed = (
            rel_part in READABLE_LOG_FILES
            or rel_part in READABLE_SETUP_PROBE_FILES
            or rel_part in OWNED_CONFIG_FILES
            or rel_part in OWNED_TEMP_GAME_FILES
            or rel_part in OWNED_SMOKE_MOD_FILES
            or rel_part in OWNED_SMOKE_MOD_DIRS_ORDERED
            or bool(OWNED_LAB_SAVE_REL_RE.fullmatch(rel_part))
        )
        if not allowed:
            raise PermissionError(f"Refused stat probe of non-allowlisted device path '{rel_part}'.")
    else:
        raise ValueError(f"Unknown remote path purpose: {purpose!r}")

    return normalized, rel_part


def parse_adb_devices(output: str) -> list[dict[str, str]]:
    """Parse `adb devices -l` into structured entries."""
    devices: list[dict[str, str]] = []
    for raw in output.splitlines():
        line = raw.strip()
        if not line or line.startswith("List of devices") or line.startswith("*"):
            continue
        parts = line.split()
        if len(parts) < 2:
            continue
        entry: dict[str, str] = {"serial": parts[0], "state": parts[1]}
        for token in parts[2:]:
            if ":" in token:
                k, v = token.split(":", 1)
                entry[k] = v
        devices.append(entry)
    return devices


def parse_adb_forwards(output: str, *, serial: str | None = None) -> list[dict[str, Any]]:
    """Parse `adb forward --list` output into structured forward mappings."""
    entries: list[dict[str, Any]] = []
    for raw in output.splitlines():
        parts = raw.strip().split()
        if len(parts) < 3:
            continue
        dev_serial, local_spec, remote_spec = parts[0], parts[1], parts[2]
        if serial is not None and dev_serial != serial:
            continue
        local_port: int | None = None
        if local_spec.startswith("tcp:") and local_spec[4:].isdigit():
            local_port = int(local_spec[4:])
        entries.append(
            {
                "serial": dev_serial,
                "local": local_spec,
                "remote": remote_spec,
                "local_port": local_port,
            }
        )
    return entries


def parse_meminfo(
    output: str,
    *,
    captured_while_running: bool = False,
    expected_pid: int | None = None,
) -> MeminfoSnapshot:
    """Parse `adb shell dumpsys meminfo <pkg>` into MiB metrics (missing/dead-process fields remain None)."""
    if not output.strip() or "no process found" in output.lower():
        return MeminfoSnapshot(
            android_pss_mib=None,
            native_heap_mib=None,
            gpu_allocated_mib=None,
            process_rss_mib=None,
            captured_while_running=False,
            captured_pid=None,
        )

    header_match = MEMINFO_HEADER_PID_RE.search(output)
    observed_pid = int(header_match.group(1)) if header_match else expected_pid
    if expected_pid is not None and header_match and observed_pid != expected_pid:
        return MeminfoSnapshot(
            android_pss_mib=None,
            native_heap_mib=None,
            gpu_allocated_mib=None,
            process_rss_mib=None,
            captured_while_running=False,
            captured_pid=observed_pid,
        )

    def _kb_to_mib(match: re.Match[str] | None) -> float | None:
        if not match:
            return None
        return round(int(match.group(1)) / 1024.0, 2)

    pss = _kb_to_mib(TOTAL_PSS_RE.search(output))
    rss = _kb_to_mib(TOTAL_RSS_RE.search(output))
    native_heap = _kb_to_mib(NATIVE_HEAP_PSS_RE.search(output))
    gpu_matches = [int(m.group(1)) for m in GRAPHICS_PSS_RE.finditer(output)]
    gpu_mib = round(sum(gpu_matches) / 1024.0, 2) if gpu_matches else None

    return MeminfoSnapshot(
        android_pss_mib=pss,
        native_heap_mib=native_heap,
        gpu_allocated_mib=gpu_mib,
        process_rss_mib=rss,
        captured_while_running=bool(captured_while_running and pss is not None),
        captured_pid=observed_pid if (captured_while_running and pss is not None) else None,
    )


def parse_thermal_and_battery(thermal_output: str, battery_output: str) -> ThermalSnapshot:
    """Parse `dumpsys thermalservice` and `dumpsys battery` safely (never inventing missing readings)."""
    status_match = THERMAL_STATUS_RE.search(thermal_output)
    thermal_status = int(status_match.group(1)) if status_match else None

    temp_match = BATTERY_TEMP_RE.search(battery_output)
    battery_temp_c = round(int(temp_match.group(1)) / 10.0, 2) if temp_match else None

    powered_flags = [m.group(1).lower() == "true" for m in USB_POWERED_RE.finditer(battery_output)]
    usb_powered: bool | None = any(powered_flags) if powered_flags else None

    charge_match = CHARGE_COUNTER_RE.search(battery_output)
    charge_uah = int(charge_match.group(1)) if charge_match else None

    return ThermalSnapshot(
        thermal_status=thermal_status,
        battery_temp_celsius=battery_temp_c,
        usb_powered=usb_powered,
        charge_counter_uah=charge_uah,
        raw_status_text=f"status={thermal_status}" if thermal_status is not None else "thermal_status_unavailable",
    )


def parse_gfxinfo_framestats_probe(
    output: str,
    *,
    captured_while_running: bool = False,
) -> GfxinfoProbeResult:
    """Validate whether `dumpsys gfxinfo <pkg> framestats` returns real Vulkan swapchain rows."""
    if not output.strip():
        return GfxinfoProbeResult(
            supported=False,
            sample_rows=0,
            reason="dumpsys gfxinfo returned empty output; NativeActivity Vulkan swapchains bypass hwui View rendering.",
            captured_while_running=captured_while_running,
        )
    in_profile = False
    valid_rows = 0
    for raw in output.splitlines():
        line = raw.strip()
        if line == "---PROFILEDATA---":
            in_profile = not in_profile
            continue
        if in_profile:
            if line.startswith("Flags,"):
                continue
            cols = [c for c in line.split(",") if c != ""]
            if len(cols) >= 14 and cols[0].isdigit() and any(c.isdigit() and int(c) > 0 for c in cols[1:14]):
                valid_rows += 1
    if valid_rows == 0:
        return GfxinfoProbeResult(
            supported=False,
            sample_rows=0,
            reason=(
                "dumpsys gfxinfo PROFILEDATA contained 0 populated frame rows on Vulkan NativeActivity; "
                "use PortMobile.Perf swapchain frameTimes as authoritative frame timing source."
            ),
            captured_while_running=captured_while_running,
        )
    return GfxinfoProbeResult(
        supported=True,
        sample_rows=valid_rows,
        reason=f"dumpsys gfxinfo returned {valid_rows} non-empty framestats rows.",
        captured_while_running=captured_while_running,
    )


def parse_exit_info(
    output: str,
    package_id: str,
    *,
    target_pid: int | None = None,
    since_timestamp: str | None = None,
) -> ExitInfoResult:
    """Parse Android 11+ `dumpsys activity exit-info <pkg>` scoped to PID/window.

    Never defaults unrecognized, empty, or unmatched output to 0 crashes/ANRs.
    """
    if not output.strip():
        return ExitInfoResult(
            crash_count=None,
            anr_count=None,
            native_crash_count=None,
            verified=False,
            reason="dumpsys activity exit-info produced empty output (Android < 11 or command failed).",
        )
    lower = output.lower()
    if "not supported" in lower or "unknown command" in lower or "permission denial" in lower:
        return ExitInfoResult(
            crash_count=None,
            anr_count=None,
            native_crash_count=None,
            verified=False,
            reason="dumpsys activity exit-info is unavailable or denied on this Android build.",
        )

    blocks: list[list[str]] = []
    current_block: list[str] | None = None
    for raw_line in output.splitlines():
        if EXIT_BLOCK_START_RE.match(raw_line):
            if current_block is not None:
                blocks.append(current_block)
            current_block = [raw_line]
        elif current_block is not None:
            current_block.append(raw_line)
    if current_block is not None:
        blocks.append(current_block)

    if not blocks:
        return ExitInfoResult(
            crash_count=None,
            anr_count=None,
            native_crash_count=None,
            verified=False,
            reason="dumpsys activity exit-info contained zero recognized ApplicationExitInfo records.",
        )

    parsed_records: list[dict[str, Any]] = []
    for block in blocks:
        joined = "\n".join(block)
        pid_m = EXIT_PID_RE.search(joined)
        ts_m = EXIT_TIMESTAMP_RE.search(joined)
        proc_m = EXIT_PROCESS_RE.search(joined)
        reason_m = EXIT_REASON_RE.search(joined)
        if reason_m is None:
            return ExitInfoResult(
                crash_count=None,
                anr_count=None,
                native_crash_count=None,
                verified=False,
                reason="Unrecognized ApplicationExitInfo record missing reason field; refusing to default to zero.",
            )
        reason_name = (reason_m.group(2) or reason_m.group(3) or "").strip().upper().replace(" ", "_")
        if reason_name not in KNOWN_EXIT_REASONS:
            return ExitInfoResult(
                crash_count=None,
                anr_count=None,
                native_crash_count=None,
                verified=False,
                reason=f"Unrecognized ApplicationExitInfo reason '{reason_name}'; refusing to default to zero.",
            )
        rec_pid = int(pid_m.group(1)) if pid_m else None
        rec_ts = ts_m.group(1).strip() if ts_m else None
        rec_proc = proc_m.group(1).strip() if proc_m else None
        if rec_proc and rec_proc != package_id and not rec_proc.startswith(f"{package_id}:"):
            continue
        parsed_records.append(
            {
                "pid": rec_pid,
                "timestamp": rec_ts,
                "process": rec_proc,
                "reason": reason_name,
            }
        )

    # Filter strictly to BOTH exact PID (when provided) AND current run timestamp window (when provided).
    # Never accept a stale same-PID record from an earlier run/day!
    scoped: list[dict[str, Any]] = []
    target_pid_seen_in_window = False
    stale_same_pid_rejected = False
    since_prefix = since_timestamp[:19] if since_timestamp and len(since_timestamp) >= 19 else None

    for rec in parsed_records:
        if since_prefix is not None:
            rec_ts = rec["timestamp"]
            if rec_ts is None or rec_ts[:19] < since_prefix:
                if target_pid is not None and rec["pid"] == target_pid:
                    stale_same_pid_rejected = True
                continue

        if target_pid is not None:
            if rec["pid"] == target_pid:
                target_pid_seen_in_window = True
                scoped.append(rec)
            elif since_prefix is not None and rec["process"] and rec["process"].startswith(f"{package_id}:"):
                scoped.append(rec)
        else:
            scoped.append(rec)

    if target_pid is not None and not target_pid_seen_in_window:
        stale_note = (
            f" (rejected stale same-PID record predating {since_prefix})" if stale_same_pid_rejected else ""
        )
        return ExitInfoResult(
            crash_count=None,
            anr_count=None,
            native_crash_count=None,
            verified=False,
            reason=f"dumpsys activity exit-info did not contain a current-run exit record for PID {target_pid}{stale_note}.",
            matched_pid=None,
            matched_entries=0,
        )

    if not scoped:
        return ExitInfoResult(
            crash_count=None,
            anr_count=None,
            native_crash_count=None,
            verified=False,
            reason=f"No ApplicationExitInfo records matched the current run window for {package_id}.",
            matched_pid=None,
            matched_entries=0,
        )

    crash_count = 0
    native_crash_count = 0
    anr_count = 0
    unexpected_reasons: list[str] = []
    for rec in scoped:
        rname = rec["reason"]
        if rname in ("CRASH_NATIVE", "REASON_CRASH_NATIVE"):
            native_crash_count += 1
            crash_count += 1
        elif rname in CRASH_EXIT_REASONS:
            crash_count += 1
        elif rname in ANR_EXIT_REASONS:
            anr_count += 1
        elif rname not in CLEAN_INTENTIONAL_EXIT_REASONS:
            unexpected_reasons.append(rname)

    if unexpected_reasons:
        return ExitInfoResult(
            crash_count=crash_count if crash_count > 0 else None,
            anr_count=anr_count if anr_count > 0 else None,
            native_crash_count=native_crash_count if native_crash_count > 0 else None,
            verified=False,
            reason=(
                f"Unexpected non-clean ApplicationExitInfo reason(s) {unexpected_reasons} for {package_id}; "
                "refusing to classify as clean shutdown."
            ),
            matched_pid=target_pid if target_pid_seen_in_window else scoped[0]["pid"],
            matched_entries=len(scoped),
            unexpected_reasons=unexpected_reasons,
        )

    return ExitInfoResult(
        crash_count=crash_count,
        anr_count=anr_count,
        native_crash_count=native_crash_count,
        verified=True,
        reason=f"Verified {len(scoped)} current-run ApplicationExitInfo record(s) for {package_id}.",
        matched_pid=target_pid if target_pid_seen_in_window else scoped[0]["pid"],
        matched_entries=len(scoped),
    )


def _decode_vulkan_version(raw_int: int) -> str:
    major = (raw_int >> 22) & 0x7F
    minor = (raw_int >> 12) & 0x3FF
    patch = raw_int & 0xFFF
    return f"{major}.{minor}.{patch}"


class SafeAdbClient:
    """Guarded ADB client enforcing explicit serial validation, lab package/path allowlists, and typed reads."""

    def __init__(
        self,
        adb_binary: str,
        *,
        policy: SafetyPolicy | None = None,
        runner: CommandRunner | None = None,
        owned_forwards_file: Path | None = None,
    ) -> None:
        self.adb_binary = adb_binary
        self.policy = policy or SafetyPolicy()
        self.runner = runner or SubprocessRunner()
        self.owned_forwards_file = owned_forwards_file
        self._session_owned_forwards: dict[tuple[str, int], int] = {}

    def _run_adb(
        self,
        args: list[str],
        *,
        serial: str | None = None,
        timeout: float | None = None,
        reject_emulator: bool = True,
    ) -> Any:
        cmd = [self.adb_binary]
        if serial is not None:
            safe_serial = validate_adb_serial(serial, reject_emulator=reject_emulator)
            cmd.extend(["-s", safe_serial])
        cmd.extend(args)
        eff_timeout = min(timeout or self.policy.command_timeout_s, 300.0)
        return self.runner.run(cmd, timeout=eff_timeout)

    def _assert_write_authorized(self, action: str) -> None:
        if not self.policy.authorize_device_writes:
            raise PermissionError(
                f"Device write/mutation '{action}' requires explicit owner authorization (--authorize-device-writes)."
            )

    def _assert_safe_package(self, package_id: str) -> str:
        safe_pkg = validate_test_package(package_id)
        if safe_pkg != self.policy.test_package:
            raise PermissionError(
                f"Package '{safe_pkg}' does not match policy-configured lab package '{self.policy.test_package}'."
            )
        return safe_pkg

    def _load_persisted_forwards(self) -> dict[str, dict[str, int]]:
        if self.owned_forwards_file is None or not self.owned_forwards_file.is_file():
            return {}
        try:
            data = json.loads(self.owned_forwards_file.read_text(encoding="utf-8"))
            return data if isinstance(data, dict) else {}
        except (OSError, ValueError):
            return {}

    def _save_persisted_forwards(self, state: dict[str, dict[str, int]]) -> None:
        if self.owned_forwards_file is None:
            return
        self.owned_forwards_file.parent.mkdir(parents=True, exist_ok=True)
        self.owned_forwards_file.write_text(json.dumps(state, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    def _record_owned_forward(self, serial: str, local_port: int, remote_port: int) -> None:
        alias = redact_serial(serial)
        self._session_owned_forwards[(alias, local_port)] = remote_port
        state = self._load_persisted_forwards()
        dev_map = state.setdefault(alias, {})
        dev_map[str(local_port)] = int(remote_port)
        self._save_persisted_forwards(state)

    def _lookup_owned_forward(self, serial: str, local_port: int) -> int | None:
        alias = redact_serial(serial)
        if (alias, local_port) in self._session_owned_forwards:
            return self._session_owned_forwards[(alias, local_port)]
        state = self._load_persisted_forwards()
        dev_map = state.get(alias, {})
        val = dev_map.get(str(local_port))
        return int(val) if isinstance(val, int) else None

    def _clear_owned_forward(self, serial: str, local_port: int) -> None:
        alias = redact_serial(serial)
        self._session_owned_forwards.pop((alias, local_port), None)
        state = self._load_persisted_forwards()
        if alias in state and str(local_port) in state[alias]:
            del state[alias][str(local_port)]
            if not state[alias]:
                del state[alias]
            self._save_persisted_forwards(state)

    def _assert_no_remote_symlink_escape(
        self,
        serial: str,
        normalized_remote: str,
        rel_part: str,
        safe_pkg: str,
    ) -> None:
        """Verify on-device that `normalized_remote` is not a symlink and canonicalizes inside lab storage."""
        safe_serial = validate_adb_serial(serial)
        quoted = shlex.quote(normalized_remote)
        link_res = self._run_adb(["shell", "test", "-L", quoted], serial=safe_serial, timeout=10.0)
        if link_res.returncode == 0:
            raise PermissionError(f"Refused symlink target at isolated lab path '{rel_part}'.")

        rp_res = self._run_adb(["shell", "realpath", "-m", quoted], serial=safe_serial, timeout=10.0)
        if rp_res.returncode != 0:
            raise PermissionError(
                f"Failed to verify canonical remote path via realpath (exit {rp_res.returncode}); failing closed."
            )
        resolved = rp_res.stdout.strip()
        allowed_roots = (
            f"/sdcard/Android/data/{safe_pkg}/files/{rel_part}",
            f"/storage/emulated/0/Android/data/{safe_pkg}/files/{rel_part}",
            f"/data/media/0/Android/data/{safe_pkg}/files/{rel_part}",
        )
        if not resolved or resolved not in allowed_roots:
            raise PermissionError(
                f"Refused remote path symlink/mount escape: resolved '{resolved}' outside '{safe_pkg}' files."
            )

    def list_devices(self) -> list[dict[str, str]]:
        res = self._run_adb(["devices", "-l"], timeout=10.0)
        if res.returncode != 0:
            raise RuntimeError(f"adb devices failed (exit {res.returncode}): {res.stderr.strip()}")
        return parse_adb_devices(res.stdout)

    def select_device(
        self,
        explicit_serial: str | None = None,
        *,
        require_explicit_serial: bool = False,
    ) -> dict[str, Any]:
        """Resolve a single authorized physical Android target device or fail closed."""
        if require_explicit_serial and (explicit_serial is None or not str(explicit_serial).strip()):
            return {
                "ok": False,
                "status": "BLOCKED",
                "serial": None,
                "serial_redacted": None,
                "reason": "Live device mutations require an explicit --serial target device identifier.",
            }
        if explicit_serial is not None:
            try:
                explicit_serial = validate_adb_serial(explicit_serial, reject_emulator=True)
            except (ValueError, PermissionError) as exc:
                return {
                    "ok": False,
                    "status": "BLOCKED",
                    "serial": None,
                    "serial_redacted": None,
                    "reason": str(exc),
                }

        devices = self.list_devices()
        if not devices:
            return {
                "ok": False,
                "status": "LOCAL_REQUIRED",
                "serial": None,
                "serial_redacted": None,
                "reason": "No Android devices detected via ADB (connect physical ARM64 device with USB debugging authorized).",
            }
        if explicit_serial:
            matched = [d for d in devices if d["serial"] == explicit_serial]
            if not matched:
                return {
                    "ok": False,
                    "status": "BLOCKED",
                    "serial": None,
                    "serial_redacted": None,
                    "reason": "Requested target device serial was not found in `adb devices -l`.",
                }
            chosen = matched[0]
        else:
            if len(devices) > 1:
                return {
                    "ok": False,
                    "status": "BLOCKED",
                    "serial": None,
                    "serial_redacted": None,
                    "reason": (
                        f"Multiple ADB devices detected ({len(devices)}); pass --serial explicitly to prevent targeting the wrong device."
                    ),
                }
            chosen = devices[0]

        try:
            clean_serial = validate_adb_serial(chosen["serial"], reject_emulator=True)
        except (ValueError, PermissionError) as exc:
            return {
                "ok": False,
                "status": "BLOCKED",
                "serial": None,
                "serial_redacted": redact_serial(chosen["serial"]),
                "reason": str(exc),
            }

        if chosen["state"] != "device":
            return {
                "ok": False,
                "status": "BLOCKED",
                "serial": None,
                "serial_redacted": redact_serial(clean_serial),
                "reason": f"Target Android device is in state '{chosen['state']}' (expected authorized 'device').",
            }

        return {
            "ok": True,
            "status": "LOCAL_VERIFIED",
            "serial": clean_serial,
            "serial_redacted": redact_serial(clean_serial),
            "reason": "Authorized Android device transport selected.",
        }

    # ---- Narrow typed read-only ADB queries (no arbitrary shell execution) ----

    def get_prop(self, serial: str, prop_name: str) -> str | None:
        safe_serial = validate_adb_serial(serial)
        if not ALLOWED_GETPROP_RE.fullmatch(prop_name):
            raise ValueError(f"Refused non-allowlisted Android system property '{prop_name}'.")
        res = self._run_adb(["shell", "getprop", prop_name], serial=safe_serial, timeout=8.0)
        val = res.stdout.strip() if res.returncode == 0 else ""
        return val or None

    def discover_device_profile(self, serial: str) -> DeviceProfile:
        """Collect read-only hardware, OS, storage, emulator flags, and Vulkan properties via typed ADB reads."""
        safe_serial = validate_adb_serial(serial, reject_emulator=False)
        is_emulator_serial = bool(EMULATOR_SERIAL_RE.fullmatch(safe_serial))

        def _prop(name: str) -> str | None:
            res = self._run_adb(["shell", "getprop", name], serial=safe_serial, timeout=8.0, reject_emulator=False)
            val = res.stdout.strip() if res.returncode == 0 else ""
            return val or None

        model = _prop("ro.product.model")
        manufacturer = _prop("ro.product.manufacturer")
        hardware = _prop("ro.hardware")
        soc = _prop("ro.soc.model") or _prop("ro.board.platform") or hardware
        cpu_abi = _prop("ro.product.cpu.abi")
        abi_list_raw = _prop("ro.product.cpu.abilist") or ""
        supported_abis = [a.strip() for a in abi_list_raw.split(",") if a.strip()] or ([cpu_abi] if cpu_abi else [])
        android_version = _prop("ro.build.version.release")
        sdk_str = _prop("ro.build.version.sdk")
        sdk_int = int(sdk_str) if sdk_str and sdk_str.isdigit() else None
        qemu_flag = _prop("ro.kernel.qemu")
        characteristics = _prop("ro.build.characteristics") or ""

        mem_res = self._run_adb(["shell", "cat", "/proc/meminfo"], serial=safe_serial, timeout=8.0, reject_emulator=False)
        ram_mib: int | None = None
        if mem_res.returncode == 0:
            m = MEMTOTAL_RE.search(mem_res.stdout)
            if m:
                ram_mib = int(m.group(1)) // 1024

        df_res = self._run_adb(["shell", "df", "-k", "/sdcard"], serial=safe_serial, timeout=8.0, reject_emulator=False)
        storage_free_mib: int | None = None
        if df_res.returncode == 0:
            lines = [ln.strip() for ln in df_res.stdout.splitlines() if ln.strip()]
            if len(lines) >= 2:
                cols = lines[-1].split()
                if len(cols) >= 4 and cols[3].isdigit():
                    storage_free_mib = int(cols[3]) // 1024

        sf_res = self._run_adb(["shell", "dumpsys", "SurfaceFlinger"], serial=safe_serial, timeout=10.0, reject_emulator=False)
        gpu_model: str | None = None
        gpu_driver_version: str | None = None
        if sf_res.returncode == 0:
            gm = GLES_RENDERER_RE.search(sf_res.stdout)
            if gm:
                gpu_model = gm.group(2).strip()
                gpu_driver_version = gm.group(3).strip()

        feat_res = self._run_adb(["shell", "pm", "list", "features"], serial=safe_serial, timeout=10.0, reject_emulator=False)
        vulkan_api_version: str | None = None
        if feat_res.returncode == 0:
            vm = VULKAN_FEATURE_RE.search(feat_res.stdout)
            if vm:
                vulkan_api_version = _decode_vulkan_version(int(vm.group(1)))

        arm64_ok = cpu_abi == "arm64-v8a" and "arm64-v8a" in supported_abis
        sdk_ok = sdk_int is not None and sdk_int >= 26
        combined_hw = " ".join(x for x in (soc, hardware, gpu_model, gpu_driver_version, model, manufacturer) if x)
        is_emulator_hw = (
            is_emulator_serial
            or qemu_flag == "1"
            or "emulator" in characteristics.lower()
            or bool(EMULATOR_HARDWARE_RE.search(combined_hw))
        )
        # Require measured core properties before marking physical=True
        has_core_hw_identity = all(
            [
                bool(model),
                bool(soc),
                ram_mib is not None and ram_mib >= 256,
                bool(android_version),
                sdk_ok,
                arm64_ok,
            ]
        )
        is_physical = bool(has_core_hw_identity and not is_emulator_hw)
        mali_risk = bool(MALI_G720_RISK_RE.search(combined_hw))

        warnings: list[str] = []
        if is_emulator_hw:
            warnings.append("Detected Android emulator/virtualized target; physical ARM64 Android hardware is required.")
        if not arm64_ok:
            warnings.append("Device primary ABI is not arm64-v8a; Port17 requires physical ARM64.")
        if not sdk_ok:
            warnings.append(f"Android SDK level {sdk_int} is below Port17 minimum API 26 (Android 8.0).")
        if ram_mib is None:
            warnings.append("Failed to measure device RAM from /proc/meminfo.")
        if storage_free_mib is not None and storage_free_mib < 3072:
            warnings.append(f"Free storage {storage_free_mib} MiB is below Port17's recommended 3,072 MiB for game import.")
        if mali_risk:
            warnings.append(
                "BLK-GPU-MALI-01 risk flag: MediaTek Dimensity 9300+ / Mali-G720 detected; watch for mali_gralloc Vulkan swapchain init errors."
            )

        return DeviceProfile(
            serial_redacted=redact_serial(safe_serial),
            state="device",
            model=model,
            manufacturer=manufacturer,
            soc=soc,
            cpu_abi=cpu_abi,
            supported_abis=supported_abis,
            android_version=android_version,
            sdk_int=sdk_int,
            ram_mib=ram_mib,
            storage_free_mib=storage_free_mib,
            gpu_model=gpu_model,
            gpu_driver_version=gpu_driver_version,
            vulkan_api_version=vulkan_api_version,
            arm64_compatible=arm64_ok,
            sdk_compatible=sdk_ok,
            mali_g720_risk_detected=mali_risk,
            is_physical_device=is_physical,
            warnings=warnings,
        )

    def read_thermal(self, serial: str) -> ThermalSnapshot:
        safe_serial = validate_adb_serial(serial)
        t_res = self._run_adb(["shell", "dumpsys", "thermalservice"], serial=safe_serial, timeout=10.0)
        b_res = self._run_adb(["shell", "dumpsys", "battery"], serial=safe_serial, timeout=10.0)
        t_out = t_res.stdout if (t_res.returncode == 0 and not t_res.timed_out) else ""
        b_out = b_res.stdout if (b_res.returncode == 0 and not b_res.timed_out) else ""
        return parse_thermal_and_battery(t_out, b_out)

    def read_pidof(self, serial: str, package_id: str) -> int | None:
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        res = self._run_adb(["shell", "pidof", safe_pkg], serial=safe_serial, timeout=8.0)
        if res.returncode != 0 or not res.stdout.strip():
            return None
        for tok in res.stdout.strip().split():
            if tok.isdigit() and int(tok) > 0:
                return int(tok)
        return None

    def read_meminfo(
        self,
        serial: str,
        package_id: str,
        *,
        expected_pid: int | None = None,
    ) -> MeminfoSnapshot:
        """Read `dumpsys meminfo` strictly while the target lab process is confirmed alive."""
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        pid_before = self.read_pidof(safe_serial, safe_pkg)
        if pid_before is None or (expected_pid is not None and pid_before != expected_pid):
            return MeminfoSnapshot(
                android_pss_mib=None,
                native_heap_mib=None,
                gpu_allocated_mib=None,
                process_rss_mib=None,
                captured_while_running=False,
                captured_pid=None,
            )
        res = self._run_adb(["shell", "dumpsys", "meminfo", str(pid_before)], serial=safe_serial, timeout=10.0)
        pid_after = self.read_pidof(safe_serial, safe_pkg)
        still_running = res.returncode == 0 and pid_after == pid_before
        return parse_meminfo(
            res.stdout if res.returncode == 0 else "",
            captured_while_running=still_running,
            expected_pid=pid_before,
        )

    def probe_gfxinfo(
        self,
        serial: str,
        package_id: str,
        *,
        expected_pid: int | None = None,
    ) -> GfxinfoProbeResult:
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        live_pid = self.read_pidof(safe_serial, safe_pkg)
        is_live = live_pid is not None and (expected_pid is None or live_pid == expected_pid)
        if not is_live:
            return GfxinfoProbeResult(
                supported=False,
                sample_rows=0,
                reason="Process was not running during gfxinfo probe.",
                captured_while_running=False,
            )
        res = self._run_adb(["shell", "dumpsys", "gfxinfo", safe_pkg, "framestats"], serial=safe_serial, timeout=10.0)
        return parse_gfxinfo_framestats_probe(
            res.stdout if res.returncode == 0 else "",
            captured_while_running=True,
        )

    def read_device_logcat_time(self, serial: str) -> str | None:
        """Read current Android device timestamp formatted for `logcat -T`, properly quoted for remote `/system/bin/sh`."""
        safe_serial = validate_adb_serial(serial)
        quoted_fmt = shlex.quote("+%Y-%m-%d %H:%M:%S.000")
        res = self._run_adb(["shell", "date", quoted_fmt], serial=safe_serial, timeout=8.0)
        candidate = res.stdout.strip() if (res.returncode == 0 and not getattr(res, "timed_out", False)) else ""
        if LOGCAT_TIMESTAMP_RE.fullmatch(candidate):
            return candidate
        return None

    def read_display_size(self, serial: str) -> str | None:
        """Read physical/override landscape display resolution (`<W>x<H>`) via `adb shell wm size`."""
        safe_serial = validate_adb_serial(serial)
        res = self._run_adb(["shell", "wm", "size"], serial=safe_serial, timeout=8.0)
        if res.returncode != 0 or not res.stdout.strip():
            return None
        matches = list(WM_SIZE_RE.finditer(res.stdout))
        if not matches:
            return None
        # Prefer last match (`Override size` follows `Physical size` in `wm size` output)
        m = matches[-1]
        dim_a, dim_b = int(m.group(1)), int(m.group(2))
        if dim_a <= 0 or dim_b <= 0:
            return None
        return f"{max(dim_a, dim_b)}x{min(dim_a, dim_b)}"

    def read_logcat_for_pid(
        self,
        serial: str,
        *,
        pid: int,
        since_timestamp: str,
    ) -> str:
        """Read `port17` logcat lines scoped strictly to `pid` AND mandatory `since_timestamp` anchor."""
        safe_serial = validate_adb_serial(serial)
        if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
            raise ValueError(f"Invalid process PID for logcat query: {pid!r}")
        if not isinstance(since_timestamp, str) or not LOGCAT_TIMESTAMP_RE.fullmatch(since_timestamp):
            raise ValueError(
                f"Mandatory verified logcat timestamp anchor is missing or invalid: {since_timestamp!r} "
                "(refusing to fall back to historical unscoped PID logs)."
            )
        args = [
            "shell",
            "logcat",
            "-d",
            "-v",
            "threadtime",
            f"--pid={pid}",
            "-T",
            shlex.quote(since_timestamp),
            "port17:I",
            "*:S",
        ]
        res = self._run_adb(args, serial=safe_serial, timeout=15.0)
        if res.returncode != 0 or getattr(res, "timed_out", False):
            raise RuntimeError(f"PID-scoped logcat read failed (exit {res.returncode}).")
        return res.stdout

    def read_exit_info(
        self,
        serial: str,
        package_id: str,
        *,
        target_pid: int | None = None,
        since_timestamp: str | None = None,
    ) -> ExitInfoResult:
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        res = self._run_adb(["shell", "dumpsys", "activity", "exit-info", safe_pkg], serial=safe_serial, timeout=10.0)
        return parse_exit_info(
            res.stdout if res.returncode == 0 else "",
            safe_pkg,
            target_pid=target_pid,
            since_timestamp=since_timestamp,
        )

    def probe_remote_path_state(
        self,
        serial: str,
        remote_path: str,
        package_id: str,
    ) -> Literal["absent", "file", "directory"]:
        """Probe remote path state unambiguously, distinguishing actual absence from ADB/I/O failures."""
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        normalized_remote, rel_part = normalize_and_validate_remote_path(
            remote_path, safe_pkg, purpose="stat"
        )
        self._assert_no_remote_symlink_escape(safe_serial, normalized_remote, rel_part, safe_pkg)
        quoted = shlex.quote(normalized_remote)
        probe_script = (
            f"if [ -s {quoted} ] || [ -f {quoted} ]; then echo CA_STATE:FILE; "
            f"elif [ -d {quoted} ]; then echo CA_STATE:DIR; "
            f"elif [ ! -e {quoted} ]; then echo CA_STATE:ABSENT; "
            f"else echo CA_STATE:OTHER; fi"
        )
        res = self._run_adb(["shell", probe_script], serial=safe_serial, timeout=10.0)
        if res.returncode != 0 or getattr(res, "timed_out", False):
            raise RuntimeError(
                f"ADB I/O failure probing remote path '{rel_part}' (exit {res.returncode}); refusing to assume absence."
            )
        token = res.stdout.strip()
        if token == "CA_STATE:FILE":
            return "file"
        if token == "CA_STATE:DIR":
            return "directory"
        if token == "CA_STATE:ABSENT":
            return "absent"
        raise RuntimeError(
            f"Unexpected remote path probe state '{token}' for '{rel_part}'; refusing to assume absence."
        )

    def probe_remote_nonempty_file(
        self,
        serial: str,
        remote_path: str,
        package_id: str,
    ) -> bool:
        """Verify an allowlisted remote file exists AND has non-zero size (`[ -s ]`), failing closed on I/O error."""
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        normalized_remote, rel_part = normalize_and_validate_remote_path(
            remote_path, safe_pkg, purpose="stat"
        )
        self._assert_no_remote_symlink_escape(safe_serial, normalized_remote, rel_part, safe_pkg)
        quoted = shlex.quote(normalized_remote)
        res = self._run_adb(
            ["shell", f"if [ -f {quoted} ] && [ -s {quoted} ]; then echo CA_NONEMPTY:YES; else echo CA_NONEMPTY:NO; fi"],
            serial=safe_serial,
            timeout=10.0,
        )
        if res.returncode != 0 or getattr(res, "timed_out", False):
            raise RuntimeError(f"ADB I/O failure checking file '{rel_part}' (exit {res.returncode}).")
        tok = res.stdout.strip()
        if tok == "CA_NONEMPTY:YES":
            return True
        if tok == "CA_NONEMPTY:NO":
            return False
        raise RuntimeError(f"Unexpected remote file check response '{tok}' for '{rel_part}'.")

    def verify_installed_lab_apk(
        self,
        serial: str,
        package_id: str,
        *,
        build_manifest_path: Path | None = None,
        expected_apk_sha256: str | None = None,
        trusted_signing_cert_sha256: str | None = None,
        apksigner_binary: Path | None = None,
        aapt2_binary: Path | None = None,
        jdk_home: Path | None = None,
        require_apksigner: bool = True,
        require_aapt2: bool = True,
        require_port_setup_asset: bool = True,
    ) -> dict[str, Any]:
        """Read-only verify the actually installed monolithic on-device lab APK (rejecting split APKs)."""
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        pm_res = self._run_adb(["shell", "pm", "path", safe_pkg], serial=safe_serial, timeout=10.0)
        if pm_res.returncode != 0 or getattr(pm_res, "timed_out", False) or not pm_res.stdout.strip():
            raise FileNotFoundError(
                f"Isolated lab package '{safe_pkg}' is not installed on target device (pm path empty or failed)."
            )
        pm_lines = [ln.strip() for ln in pm_res.stdout.splitlines() if ln.strip()]
        if len(pm_lines) != 1:
            raise PermissionError(
                f"Refused split or multi-part APK installation for '{safe_pkg}' "
                f"({len(pm_lines)} package paths returned by `pm path`); CA Device Lab requires a single verified monolithic APK."
            )
        m_path = PM_PATH_APK_RE.fullmatch(pm_lines[0])
        if not m_path:
            raise PermissionError(
                f"Unexpected `pm path {safe_pkg}` output ({pm_lines[0]!r}); refusing unverified installed path."
            )
        device_apk_path = m_path.group(1)
        with tempfile.TemporaryDirectory(prefix="ca_verify_inst_") as tmpdir:
            pulled_apk = Path(tmpdir) / "installed_base.apk"
            pull_res = self._run_adb(["pull", device_apk_path, str(pulled_apk)], serial=safe_serial, timeout=120.0)
            if pull_res.returncode != 0 or getattr(pull_res, "timed_out", False) or not pulled_apk.is_file():
                raise PermissionError(
                    f"Failed pulling installed APK '{device_apk_path}' for read-only verification (exit {pull_res.returncode})."
                )
            return verify_apk_before_install(
                pulled_apk,
                expected_package_id=safe_pkg,
                build_manifest_path=build_manifest_path,
                expected_apk_sha256=expected_apk_sha256,
                trusted_signing_cert_sha256=trusted_signing_cert_sha256,
                apksigner_binary=apksigner_binary,
                aapt2_binary=aapt2_binary,
                jdk_home=jdk_home,
                require_apksigner=require_apksigner,
                require_aapt2=require_aapt2,
                require_port_setup_asset=require_port_setup_asset,
                runner=self.runner,
            )

    def verify_imported_game_setup(
        self,
        serial: str,
        package_id: str,
        *,
        expected_rimworld_version_full: str,
        expected_port_setup_rules_hash: str | None = None,
        require_expected_rules_hash: bool = True,
    ) -> dict[str, Any]:
        """Read-only verify that owner-controlled on-device Port17 game import completed (`PAYLOAD=port` setup gate).

        Verifies `setup/result.txt == 'ok'`, `game/Version.txt`, non-empty game files, and exact match between
        `game/port-setup.txt` rules hash and the installed APK's `assets/version.txt` rules hash.
        """
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        base_remote = f"/sdcard/Android/data/{safe_pkg}/files"
        blockers: list[str] = []

        expected_rules_norm = (
            expected_port_setup_rules_hash.strip().lower()
            if isinstance(expected_port_setup_rules_hash, str) and expected_port_setup_rules_hash.strip()
            else None
        )
        if require_expected_rules_hash and (
            expected_rules_norm is None or not PORT_SETUP_RULES_HASH_RE.fullmatch(expected_rules_norm)
        ):
            blockers.append(
                "Expected PortSetup rules hash from verified APK assets/version.txt is missing or invalid."
            )

        with tempfile.TemporaryDirectory(prefix="ca_setup_check_") as tmpdir:
            tmp = Path(tmpdir)
            result_local = tmp / "result.txt"
            port_setup_local = tmp / "port-setup.txt"
            setup_ver_local = tmp / "setup_version.txt"
            version_local = tmp / "Version.txt"

            setup_result_state = self.probe_remote_path_state(safe_serial, f"{base_remote}/setup/result.txt", safe_pkg)
            port_setup_state = self.probe_remote_path_state(safe_serial, f"{base_remote}/game/port-setup.txt", safe_pkg)
            setup_ver_state = self.probe_remote_path_state(safe_serial, f"{base_remote}/setup/version.txt", safe_pkg)
            version_state = self.probe_remote_path_state(safe_serial, f"{base_remote}/game/Version.txt", safe_pkg)

            setup_status_line: str | None = None
            if setup_result_state == "file":
                r_pull = self.pull_isolated_file(safe_serial, f"{base_remote}/setup/result.txt", result_local, safe_pkg)
                if r_pull.returncode == 0 and result_local.is_file():
                    lines = [ln.strip() for ln in result_local.read_text(encoding="utf-8", errors="replace").splitlines() if ln.strip()]
                    setup_status_line = lines[0] if lines else None
            if setup_status_line != "ok":
                blockers.append(
                    f"On-device Port17 game import has not completed (`setup/result.txt` status={setup_status_line!r}); "
                    f"PAYLOAD=port APKs contain zero game files until the owner launches '{safe_pkg}' once and imports "
                    "their verified RimWorld 1.7 installation on the device."
                )

            setup_rules_hash: str | None = None
            port_setup_version: str | None = None
            if port_setup_state == "file":
                ps_pull = self.pull_isolated_file(safe_serial, f"{base_remote}/game/port-setup.txt", port_setup_local, safe_pkg)
                if ps_pull.returncode == 0 and port_setup_local.is_file():
                    ps_lines = [ln.strip() for ln in port_setup_local.read_text(encoding="utf-8", errors="replace").splitlines() if ln.strip()]
                    if len(ps_lines) >= 2:
                        setup_rules_hash, port_setup_version = ps_lines[0].lower(), ps_lines[1]
            if not setup_rules_hash or not port_setup_version:
                blockers.append("Missing or incomplete `game/port-setup.txt` from PortSetup on-device preparation.")
            elif not PORT_SETUP_RULES_HASH_RE.fullmatch(setup_rules_hash):
                blockers.append(f"On-device `game/port-setup.txt` contains malformed rules hash '{setup_rules_hash}'.")
            elif expected_rules_norm is not None and setup_rules_hash != expected_rules_norm:
                blockers.append(
                    f"On-device `game/port-setup.txt` rules hash '{setup_rules_hash}' does not match verified APK "
                    f"`assets/version.txt` rules hash '{expected_rules_norm}'; launch '{safe_pkg}' once on device so "
                    "PortSetup re-prepares assemblies for the currently installed APK."
                )

            if setup_ver_state == "file" and expected_rules_norm is not None:
                sv_pull = self.pull_isolated_file(safe_serial, f"{base_remote}/setup/version.txt", setup_ver_local, safe_pkg)
                if sv_pull.returncode == 0 and setup_ver_local.is_file():
                    sv_lines = [ln.strip() for ln in setup_ver_local.read_text(encoding="utf-8", errors="replace").splitlines() if ln.strip()]
                    if sv_lines and sv_lines[0].lower() != expected_rules_norm:
                        blockers.append(
                            f"Unpacked `setup/version.txt` rules hash '{sv_lines[0].lower()}' lags installed APK "
                            f"`assets/version.txt` '{expected_rules_norm}'."
                        )

            imported_version_full: str | None = None
            if version_state == "file":
                v_pull = self.pull_isolated_file(safe_serial, f"{base_remote}/game/Version.txt", version_local, safe_pkg)
                if v_pull.returncode == 0 and version_local.is_file():
                    v_lines = [ln.strip() for ln in version_local.read_text(encoding="utf-8", errors="replace").splitlines() if ln.strip()]
                    imported_version_full = v_lines[0] if v_lines else None
            if not imported_version_full:
                blockers.append("Missing or empty `game/Version.txt` inside isolated lab package on device.")
            elif imported_version_full != expected_rimworld_version_full:
                blockers.append(
                    f"Imported on-device RimWorld version '{imported_version_full}' does not match pinned "
                    f"'{expected_rimworld_version_full}'."
                )
            if port_setup_version and imported_version_full and port_setup_version != imported_version_full:
                blockers.append(
                    f"On-device `port-setup.txt` version '{port_setup_version}' disagrees with `game/Version.txt` '{imported_version_full}'."
                )

            for req_rel in READABLE_SETUP_PROBE_FILES:
                if not self.probe_remote_nonempty_file(safe_serial, f"{base_remote}/{req_rel}", safe_pkg):
                    blockers.append(f"Required imported game artifact '{req_rel}' is missing or empty on device.")

        ok = len(blockers) == 0
        return {
            "ok": ok,
            "status": "LOCAL_VERIFIED" if ok else "LOCAL_REQUIRED",
            "imported_rimworld_version_full": imported_version_full,
            "imported_rimworld_build": imported_version_full.split()[0] if imported_version_full else None,
            "port_setup_rules_hash": setup_rules_hash,
            "expected_port_setup_rules_hash": expected_rules_norm,
            "blockers": blockers,
        }

    def pull_isolated_file(
        self,
        serial: str,
        remote_path: str,
        local_path: Path,
        package_id: str,
    ) -> Any:
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        normalized_remote, rel_part = normalize_and_validate_remote_path(
            remote_path, safe_pkg, purpose="pull"
        )
        self._assert_no_remote_symlink_escape(safe_serial, normalized_remote, rel_part, safe_pkg)
        local_path.parent.mkdir(parents=True, exist_ok=True)
        return self._run_adb(["pull", normalized_remote, str(local_path)], serial=safe_serial, timeout=30.0)

    def list_forwards(self, serial: str) -> list[dict[str, Any]]:
        safe_serial = validate_adb_serial(serial)
        res = self._run_adb(["forward", "--list"], serial=safe_serial, timeout=10.0)
        if res.returncode != 0:
            raise RuntimeError(f"adb forward --list failed (exit {res.returncode}): {res.stderr.strip()}")
        return parse_adb_forwards(res.stdout, serial=safe_serial)

    # ---- Guarded write / mutation operations (strictly isolated to dedicated lab package) ----

    def install_test_apk(
        self,
        serial: str,
        apk_path: str | Path,
        package_id: str,
        *,
        build_manifest_path: Path | None = None,
        expected_apk_sha256: str | None = None,
        trusted_signing_cert_sha256: str | None = None,
        apksigner_binary: Path | None = None,
        aapt2_binary: Path | None = None,
        jdk_home: Path | None = None,
        require_apksigner: bool = True,
        require_aapt2: bool = True,
        require_port_setup_asset: bool = True,
    ) -> Any:
        """Cryptographically verify APK manifest package ID, trusted digest, and lab signing cert BEFORE installing."""
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        self._assert_write_authorized(f"install isolated test APK ({safe_pkg})")
        apk_file = Path(apk_path)
        verify_apk_before_install(
            apk_file,
            expected_package_id=safe_pkg,
            build_manifest_path=build_manifest_path,
            expected_apk_sha256=expected_apk_sha256,
            trusted_signing_cert_sha256=trusted_signing_cert_sha256,
            apksigner_binary=apksigner_binary,
            aapt2_binary=aapt2_binary,
            jdk_home=jdk_home,
            require_apksigner=require_apksigner,
            require_aapt2=require_aapt2,
            require_port_setup_asset=require_port_setup_asset,
            runner=self.runner,
        )
        return self._run_adb(["install", "-r", str(apk_file)], serial=safe_serial, timeout=180.0)

    def launch_test_app(self, serial: str, package_id: str) -> Any:
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        self._assert_write_authorized(f"launch isolated test package ({safe_pkg})")
        return self._run_adb(
            ["shell", "am", "start", "-n", f"{safe_pkg}/com.local.waylith.port.MainActivity"],
            serial=safe_serial,
            timeout=20.0,
        )

    def force_stop_test_app(self, serial: str, package_id: str) -> Any:
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        self._assert_write_authorized(f"force-stop isolated test package ({safe_pkg})")
        return self._run_adb(["shell", "am", "force-stop", safe_pkg], serial=safe_serial, timeout=15.0)

    def push_isolated_file(self, serial: str, local_path: str | Path, remote_path: str, package_id: str) -> Any:
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        normalized_remote, rel_part = normalize_and_validate_remote_path(
            remote_path, safe_pkg, purpose="push"
        )
        self._assert_write_authorized(f"push allowlisted file '{rel_part}' to isolated lab package ({safe_pkg})")
        local_file = Path(local_path)
        if not local_file.is_file() or local_file.is_symlink():
            raise PermissionError("Local file for push must be an existing regular non-symlink file.")
        self._assert_no_remote_symlink_escape(safe_serial, normalized_remote, rel_part, safe_pkg)
        parent_dir = posixpath.dirname(normalized_remote)
        mk_res = self._run_adb(["shell", "mkdir", "-p", shlex.quote(parent_dir)], serial=safe_serial, timeout=10.0)
        if mk_res.returncode != 0:
            return mk_res
        return self._run_adb(["push", str(local_file), normalized_remote], serial=safe_serial, timeout=60.0)

    def remove_isolated_file(self, serial: str, remote_path: str, package_id: str) -> Any:
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        normalized_remote, rel_part = normalize_and_validate_remote_path(
            remote_path, safe_pkg, purpose="remove"
        )
        self._assert_write_authorized(f"remove owned temporary file '{rel_part}' in isolated lab package ({safe_pkg})")
        self._assert_no_remote_symlink_escape(safe_serial, normalized_remote, rel_part, safe_pkg)
        return self._run_adb(
            ["shell", "rm", "-f", "--", shlex.quote(normalized_remote)],
            serial=safe_serial,
            timeout=15.0,
        )

    def remove_owned_smoke_mod_dirs(self, serial: str, package_id: str) -> list[str]:
        """Remove empty allowlisted `ColonyAutonomy.SmokeTest` directories via safe `rmdir` (never `rm -rf`)."""
        safe_serial = validate_adb_serial(serial)
        safe_pkg = self._assert_safe_package(package_id)
        self._assert_write_authorized(f"clean empty smoke mod directories ({safe_pkg})")
        errors: list[str] = []
        for rel_dir in OWNED_SMOKE_MOD_DIRS_ORDERED:
            remote_dir = f"/sdcard/Android/data/{safe_pkg}/files/{rel_dir}"
            normalized, rel_part = normalize_and_validate_remote_path(remote_dir, safe_pkg, purpose="rmdir")
            self._assert_no_remote_symlink_escape(safe_serial, normalized, rel_part, safe_pkg)
            # Only rmdir if directory exists; ignore absence cleanly
            res = self._run_adb(
                ["shell", "rmdir", shlex.quote(normalized)],
                serial=safe_serial,
                timeout=10.0,
            )
            if res.returncode != 0 and "no such file" not in (res.stderr + res.stdout).lower():
                errors.append(f"rmdir {rel_part} returned exit {res.returncode}")
        return errors

    def forward_loopback_port(self, serial: str, local_port: int, remote_port: int) -> Any:
        safe_serial = validate_adb_serial(serial)
        self._assert_write_authorized(f"configure ADB loopback forward tcp:{local_port}->tcp:{remote_port}")
        if isinstance(local_port, bool) or isinstance(remote_port, bool):
            raise ValueError("Forward ports must be integers.")
        if not (1024 <= local_port <= 65535 and 1024 <= remote_port <= 65535):
            raise ValueError("Forward ports must be non-privileged TCP ports (1024..65535).")

        existing = self.list_forwards(safe_serial)
        for entry in existing:
            if entry["local"] == f"tcp:{local_port}":
                raise PermissionError(
                    f"Refused to overwrite existing ADB forward on tcp:{local_port} (-> {entry['remote']})."
                )

        res = self._run_adb(
            ["forward", "--no-rebind", f"tcp:{local_port}", f"tcp:{remote_port}"],
            serial=safe_serial,
            timeout=10.0,
        )
        if res.returncode == 0:
            self._record_owned_forward(safe_serial, local_port, remote_port)
        return res

    def remove_forward(self, serial: str, local_port: int) -> Any:
        safe_serial = validate_adb_serial(serial)
        self._assert_write_authorized(f"remove owned ADB loopback forward tcp:{local_port}")
        if isinstance(local_port, bool) or not (1024 <= local_port <= 65535):
            raise ValueError("local_port must be an integer in 1024..65535.")

        owned_remote = self._lookup_owned_forward(safe_serial, local_port)
        if owned_remote is None:
            raise PermissionError(
                f"Refused to remove tcp:{local_port}: forward is not owned by CA Device Lab."
            )

        existing = self.list_forwards(safe_serial)
        matched = [e for e in existing if e["local"] == f"tcp:{local_port}"]
        if not matched:
            self._clear_owned_forward(safe_serial, local_port)
            return CommandResult(
                command=[self.adb_binary, "forward", "--list"],
                returncode=0,
                stdout="",
                stderr="",
                duration_s=0.0,
            )

        if matched[0]["remote"] != f"tcp:{owned_remote}":
            raise PermissionError(
                f"Refused to remove tcp:{local_port}: active mapping '{matched[0]['remote']}' "
                f"does not match owned target 'tcp:{owned_remote}'."
            )

        res = self._run_adb(["forward", "--remove", f"tcp:{local_port}"], serial=safe_serial, timeout=10.0)
        if res.returncode == 0:
            self._clear_owned_forward(safe_serial, local_port)
        return res
