"""Controlled smoke test, multi-repeat baseline benchmark orchestrator, and safe recovery teardown."""

from __future__ import annotations

from collections.abc import Callable, Sequence
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import tempfile
import time
from typing import Any

from .adb import RIMWORLD_DATA_REL, SafeAdbClient
from .agent_rpc import AgentSession
from .apk_verify import load_trusted_build_manifest, normalize_sha256_digest
from .integrity import sha256_file
from .models import (
    DeviceProfile,
    ExitInfoResult,
    GfxinfoProbeResult,
    LabPaths,
    MeminfoSnapshot,
    REPO_ROOT,
    SafetyPolicy,
    ThermalHistory,
    ThermalSnapshot,
    assert_outside_repo,
    validate_physical_device_profile,
    validate_test_package,
)
from .parsers import (
    SCHEDULE_MODE_TO_CODE,
    SPEED_SETTING_TO_RIMWORLD_NAME,
    aggregate_steady_state_samples,
    parse_loaded_save_names,
    parse_perf_log_lines,
    parse_scene_set_events,
    parse_smoke_mod_markers,
    parse_startup_ms,
)
from .redactor import (
    build_baseline_benchmark_report,
    hash_bundle_directory,
    redact_text,
    validate_and_export_public_report,
)

BASELINE_POPULATION_TIERS: tuple[int, ...] = (3, 10, 30, 50, 100)
LAB_SAVE_NAME_RE = re.compile(r"^ca_lab_[a-z0-9_]{1,48}$")
FATAL_STDERR_RE = re.compile(
    r"(Fatal error\.|Unhandled exception\.|Stack overflow\.|Scribe.*error|Could not load save)",
    re.IGNORECASE,
)
PREFS_UISCALE_RE = re.compile(r"<uiScale>\s*([0-9]+(?:\.[0-9]+)?)\s*</uiScale>", re.IGNORECASE)
PREFS_WIND_SWAY_RE = re.compile(r"<plantWindSway>\s*(true|false)\s*</plantWindSway>", re.IGNORECASE)

OFFICIAL_DLC_PACKAGE_IDS: dict[str, str] = {
    "Royalty": "ludeon.rimworld.royalty",
    "Ideology": "ludeon.rimworld.ideology",
    "Biotech": "ludeon.rimworld.biotech",
    "Anomaly": "ludeon.rimworld.anomaly",
    "Odyssey": "ludeon.rimworld.odyssey",
}
SMOKE_TEST_MOD_PACKAGE_ID = "thisisnotflag.colonyautonomy.smoketest"


class _RunAbortError(RuntimeError):
    """Internal control-flow exception raised on thermal abort, lost PID, or invalid monitoring."""

    def __init__(self, reason: str, *, thermal_abort: bool = False, early_exit: bool = False) -> None:
        super().__init__(reason)
        self.reason = reason
        self.thermal_abort = thermal_abort
        self.early_exit = early_exit


def validate_lab_save_name(save_name: str) -> str:
    """Enforce isolated `ca_lab_<slug>` save naming so personal saves can never be overwritten."""
    cleaned = save_name.strip()
    if not LAB_SAVE_NAME_RE.fullmatch(cleaned):
        raise ValueError(
            f"Isolated lab save name '{save_name}' must match '^ca_lab_[a-z0-9_]{{1,48}}$' "
            "to guarantee zero collision with personal saves."
        )
    return cleaned


def format_perftest_config(
    *,
    save_name: str | None = None,
    speed: int | None = 3,
    camera_size: float | None = 24.0,
    camera_x: int | None = None,
    camera_z: int | None = None,
    interval_seconds: float = 5.0,
) -> str:
    """Render Port17 `<ext>/game/perftest.txt` matching `mobile/Perf.cs` lines 65-85."""
    if interval_seconds < 1.0:
        raise ValueError("interval_seconds must be >= 1.0.")
    lines: list[str] = []
    if save_name is not None:
        if not save_name or "/" in save_name or "\\" in save_name or ".." in save_name or any(c.isspace() for c in save_name):
            raise ValueError("save_name must be a plain RimWorld save name without path separators or whitespace.")
        lines.append(f"load {save_name}")
    if speed is not None:
        if speed not in (0, 1, 2, 3, 4):
            raise ValueError("speed must be an integer in 0..4.")
        lines.append(f"speed {speed}")
    if camera_size is not None:
        if camera_size <= 0:
            raise ValueError("camera_size must be positive.")
        lines.append(
            f"camera {camera_size:.1f} {camera_x} {camera_z}"
            if camera_x is not None and camera_z is not None
            else f"camera {camera_size:.1f}"
        )
    lines.append(f"interval {interval_seconds:.1f}")
    return "\n".join(lines) + "\n"


def format_mobile_settings_config(
    *,
    target_fps_cap: int = 60,
    port17_schedule_mode: str = "default",
) -> str:
    """Render Port17 `<ext>/game/mobile.txt` enforcing exact `frameRate` and `schedule` settings."""
    if target_fps_cap not in (30, 60, 90, 120):
        raise ValueError(f"Unsupported target_fps_cap {target_fps_cap}; expected 30, 60, 90, or 120.")
    if port17_schedule_mode not in SCHEDULE_MODE_TO_CODE:
        raise ValueError(f"Unsupported port17_schedule_mode {port17_schedule_mode!r}.")
    sched_code = SCHEDULE_MODE_TO_CODE[port17_schedule_mode]
    return f"frameRate={target_fps_cap}\nschedule={sched_code}\n"


def build_isolated_mods_config_xml(
    *,
    rimworld_version: str = "1.7.4998 rev312",
    active_dlcs: Sequence[str] = (),
    with_smoke_mod: bool = False,
) -> str:
    """Build deterministic isolated `ModsConfig.xml` for stock or `ColonyAutonomy.SmokeTest` verification."""
    mods = ["brrainz.harmony", "ludeon.rimworld"]
    for dlc in active_dlcs:
        pkg = OFFICIAL_DLC_PACKAGE_IDS.get(dlc)
        if pkg and pkg not in mods:
            mods.append(pkg)
    if with_smoke_mod:
        mods.append(SMOKE_TEST_MOD_PACKAGE_ID)
    items = "\n".join(f"    <li>{m}</li>" for m in mods)
    expansions = "\n".join(
        f"    <li>{OFFICIAL_DLC_PACKAGE_IDS[d]}</li>" for d in active_dlcs if d in OFFICIAL_DLC_PACKAGE_IDS
    )
    known_block = f"\n{expansions}\n  " if expansions else ""
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        "<ModsConfigData>\n"
        f"  <version>{rimworld_version}</version>\n"
        "  <activeMods>\n"
        f"{items}\n"
        "  </activeMods>\n"
        f"  <knownExpansions>{known_block}</knownExpansions>\n"
        "</ModsConfigData>\n"
    )


def execute_cleanup_plan(
    actions: Sequence[tuple[str, Callable[[], Any]]],
) -> dict[str, Any]:
    """Attempt EVERY cleanup action in sequence even when earlier actions fail or raise.

    Surfaces all non-zero exit codes, timeouts, and exceptions so callers never mask cleanup drift.
    """
    completed: list[str] = []
    errors: list[str] = []
    interrupted = False

    for label, action in actions:
        try:
            res = action()
            if res is not None and hasattr(res, "returncode"):
                timed_out = bool(getattr(res, "timed_out", False))
                rc = int(getattr(res, "returncode", 0))
                if timed_out:
                    errors.append(f"{label}: command timed out.")
                elif rc != 0:
                    stderr = str(getattr(res, "stderr", "")).strip()
                    detail = f" ({stderr})" if stderr else ""
                    errors.append(f"{label}: failed with exit code {rc}{detail}.")
                else:
                    completed.append(label)
            elif isinstance(res, list):
                # e.g. list of directory cleanup error strings
                if res:
                    errors.extend(f"{label}: {item}" for item in res)
                else:
                    completed.append(label)
            else:
                completed.append(label)
        except KeyboardInterrupt:
            interrupted = True
            errors.append(f"{label}: interrupted during cleanup.")
        except BaseException as exc:  # noqa: BLE001
            errors.append(f"{label}: {exc}")

    return {
        "ok": len(errors) == 0,
        "completed": completed,
        "errors": errors,
        "interrupted": interrupted,
    }


def cleanup_temporary_device_state(
    adb: SafeAdbClient | None,
    *,
    serial: str | None,
    policy: SafetyPolicy,
    local_port: int = 18765,
    dry_run: bool = False,
) -> dict[str, Any]:
    """Safely stop owned lab process and remove temporary lab files/forwards without touching personal data."""
    safe_pkg = validate_test_package(policy.test_package)
    remote_files = [
        f"/sdcard/Android/data/{safe_pkg}/files/game/agent.txt",
        f"/sdcard/Android/data/{safe_pkg}/files/game/agentcmd.txt",
        f"/sdcard/Android/data/{safe_pkg}/files/game/perftest.txt",
        f"/sdcard/Android/data/{safe_pkg}/files/game/perfcmd.txt",
        f"/sdcard/Android/data/{safe_pkg}/files/game/Mods/ColonyAutonomy.SmokeTest/About/About.xml",
        f"/sdcard/Android/data/{safe_pkg}/files/game/Mods/ColonyAutonomy.SmokeTest/1.7/Assemblies/ColonyAutonomy.SmokeTest.dll",
    ]
    if dry_run:
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "test_package": safe_pkg,
            "planned_process_stop": safe_pkg,
            "planned_removals": remote_files,
            "planned_forward_removal": f"tcp:{local_port} (if owned by CA Device Lab)",
        }

    if adb is None:
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "errors": ["ADB binary is not available on this host."],
        }

    if not policy.authorize_device_writes:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "errors": ["Live device cleanup requires --authorize-device-writes."],
        }

    selection = adb.select_device(serial)
    if not selection["ok"]:
        return {
            "ok": False,
            "dry_run": False,
            "status": selection["status"],
            "errors": [selection["reason"]],
        }

    target_serial = selection["serial"]
    actions: list[tuple[str, Callable[[], Any]]] = [
        (f"force_stop:{safe_pkg}", lambda: adb.force_stop_test_app(target_serial, safe_pkg)),
    ]
    for remote in remote_files:
        actions.append(
            (f"remove:{remote}", lambda r=remote: adb.remove_isolated_file(target_serial, r, safe_pkg))
        )
    actions.append(
        ("rmdir:smoke_mod_dirs", lambda: adb.remove_owned_smoke_mod_dirs(target_serial, safe_pkg))
    )

    forward_owned = adb._lookup_owned_forward(target_serial, local_port) is not None
    if forward_owned:
        actions.append(
            (f"remove_forward:tcp:{local_port}", lambda: adb.remove_forward(target_serial, local_port))
        )

    plan_res = execute_cleanup_plan(actions)
    removed_files = [
        label[len("remove:") :]
        for label in plan_res["completed"]
        if label.startswith("remove:")
    ]
    forward_removed = f"remove_forward:tcp:{local_port}" in plan_res["completed"]
    return {
        "ok": plan_res["ok"],
        "dry_run": False,
        "status": "LOCAL_VERIFIED" if plan_res["ok"] else "BLOCKED",
        "test_package": safe_pkg,
        "removed_files": removed_files,
        "forward_owned": forward_owned,
        "forward_removed": forward_removed,
        "completed_actions": plan_res["completed"],
        "errors": plan_res["errors"],
    }


def check_thermal_guard(
    snapshot: ThermalSnapshot,
    policy: SafetyPolicy,
    *,
    is_start: bool = False,
) -> dict[str, Any]:
    """Evaluate thermal state against start cooldown limit or active-run abort threshold (fail-closed)."""
    if is_start:
        blocked, reason = snapshot.exceeds_start_envelope(policy)
    else:
        blocked, reason = snapshot.is_unsafe(policy)
    valid, _ = snapshot.monitoring_valid()
    return {
        "safe": not blocked,
        "monitoring_valid": valid,
        "abort_required": blocked,
        "reason": reason,
        "thermal_status": snapshot.thermal_status,
        "battery_temp_celsius": snapshot.battery_temp_celsius,
    }


def _push_text_file(
    adb: SafeAdbClient,
    *,
    serial: str,
    package_id: str,
    remote_rel_under_files: str,
    content: str,
    scratch_dir: Path,
    local_name: str,
) -> None:
    local_file = scratch_dir / local_name
    local_file.write_text(content, encoding="utf-8")
    remote_path = f"/sdcard/Android/data/{package_id}/files/{remote_rel_under_files}"
    res = adb.push_isolated_file(serial, local_file, remote_path, package_id)
    if res.returncode != 0 or getattr(res, "timed_out", False):
        raise RuntimeError(f"Failed pushing {remote_rel_under_files} (exit {res.returncode}): {res.stderr.strip()}")


def _wait_for_pid(
    adb: SafeAdbClient,
    *,
    serial: str,
    package_id: str,
    policy: SafetyPolicy,
    thermal_history: ThermalHistory,
    timeout_s: float,
    poll_interval_s: float,
    clock_fn: Callable[[], float],
    sleep_fn: Callable[[float], None],
) -> int:
    deadline = clock_fn() + timeout_s
    while True:
        snap = adb.read_thermal(serial)
        thermal_history.record(snap)
        guard = check_thermal_guard(snap, policy, is_start=False)
        if guard["abort_required"]:
            raise _RunAbortError(guard["reason"] or "Unsafe thermal state during launch.", thermal_abort=True)
        pid = adb.read_pidof(serial, package_id)
        if pid is not None and pid > 0:
            return pid
        now = clock_fn()
        if now >= deadline:
            raise _RunAbortError(
                f"Process '{package_id}' did not start within {timeout_s:.1f}s after am start.",
                early_exit=True,
            )
        sleep_fn(min(max(0.05, poll_interval_s), max(0.0, deadline - now)))


def _wait_for_thermal_start_envelope(
    adb: SafeAdbClient,
    *,
    serial: str,
    policy: SafetyPolicy,
    cooldown_timeout_s: float,
    poll_interval_s: float,
    clock_fn: Callable[[], float],
    sleep_fn: Callable[[float], None],
) -> ThermalSnapshot:
    """Wait for device to cool into start envelope (`<= 34 C`, `status == 0`), failing closed on unsafe/missing sensors."""
    deadline = clock_fn() + max(0.0, cooldown_timeout_s)
    while True:
        snap = adb.read_thermal(serial)
        # Immediately abort if monitoring is missing/broken or temperature is at active danger limit
        unsafe, unsafe_reason = snap.is_unsafe(policy)
        if unsafe:
            raise _RunAbortError(unsafe_reason or "Thermal monitoring unavailable or unsafe.", thermal_abort=True)
        exceeded, start_reason = snap.exceeds_start_envelope(policy)
        if not exceeded:
            return snap
        now = clock_fn()
        if now >= deadline:
            raise _RunAbortError(
                start_reason or "Device failed to reach thermal start envelope before cooldown timeout.",
                thermal_abort=True,
            )
        sleep_fn(min(max(0.1, poll_interval_s), max(0.0, deadline - now)))


def run_smoke_workflow(
    adb: SafeAdbClient | None,
    *,
    lab_paths: LabPaths,
    policy: SafetyPolicy,
    serial: str | None = None,
    apk_path: Path | None = None,
    expected_apk_sha256: str | None = None,
    trusted_signing_cert_sha256: str | None = None,
    with_smoke_mod: bool = False,
    seed_save_file: Path | None = None,
    seed_save_name: str | None = None,
    save_roundtrip_name: str = "ca_lab_smoke_roundtrip",
    local_port: int = 18765,
    startup_timeout_s: float = 120.0,
    load_timeout_s: float = 120.0,
    poll_interval_s: float = 1.0,
    dry_run: bool = False,
    repo_root: Path = REPO_ROOT,
    clock_fn: Callable[[], float] = time.monotonic,
    sleep_fn: Callable[[float], None] = time.sleep,
) -> dict[str, Any]:
    """Execute or dry-run the isolated TEST_PACKAGE startup, mod verification, save/load round-trip, and exit smoke test."""
    safe_pkg = validate_test_package(policy.test_package)
    safe_rt_save = validate_lab_save_name(save_roundtrip_name)
    safe_seed_name = validate_lab_save_name(seed_save_name) if seed_save_name is not None else "ca_lab_smoke_seed"
    assert_outside_repo(lab_paths.lab_home, repo_root)

    substeps: dict[str, dict[str, Any]] = {
        "device_and_thermal_preflight": {"status": "NOT_TESTED", "detail": None},
        "apk_verification_and_install": {"status": "NOT_TESTED", "detail": None},
        "mod_configuration": {"status": "NOT_TESTED", "detail": None},
        "startup_and_main_menu": {"status": "NOT_TESTED", "detail": None},
        "smoke_mod_markers": {
            "status": "NOT_TESTED" if with_smoke_mod else "NOT_APPLICABLE",
            "detail": "Required for --with-smoke-mod." if with_smoke_mod else "Stock unmodified run (must observe 0 smoke-mod markers).",
        },
        "save_load_roundtrip": {"status": "NOT_TESTED", "detail": None},
        "clean_shutdown_and_stability": {"status": "NOT_TESTED", "detail": None},
        "cleanup_teardown": {"status": "NOT_TESTED", "detail": None},
    }

    planned_stages = [
        "select_and_validate_physical_arm64_device",
        "verify_thermal_start_envelope_fail_closed",
        "verify_apk_identity_hash_and_signing_cert_before_install" if apk_path else "use_existing_isolated_lab_apk",
        "stage_compiled_smoke_mod_and_isolated_modsconfig" if with_smoke_mod else "enforce_stock_unmodified_modsconfig",
        "provision_prelaunch_agent_txt_perftest_txt_and_owned_adb_forward",
        "launch_and_verify_main_menu_entry_via_loopback_agent",
        "load_isolated_seed_save_write_roundtrip_save_return_to_menu_and_reload",
        "capture_pid_scoped_logs_stderr_and_verify_markers_while_running",
        "stop_owned_process_cleanup_all_resources_and_verify_pid_exit_info",
    ]

    staged_mod_dir = lab_paths.staging_dir / "mods" / "ColonyAutonomy.SmokeTest"
    staged_mod_about = staged_mod_dir / "About" / "About.xml"
    staged_mod_dll = staged_mod_dir / "1.7" / "Assemblies" / "ColonyAutonomy.SmokeTest.dll"

    missing_local_prerequisites: list[str] = []
    if with_smoke_mod and (not staged_mod_about.is_file() or not staged_mod_dll.is_file()):
        missing_local_prerequisites.append(
            "Compiled ColonyAutonomy.SmokeTest artifacts are missing in <LAB_HOME>/staging/mods/ColonyAutonomy.SmokeTest/ "
            "(run `stage-smoke-mod` with local RIMWORLD_DIR first)."
        )
    if seed_save_file is None and seed_save_name is None:
        missing_local_prerequisites.append(
            "An isolated lab seed save (--seed-save-file <path.rws> or --seed-save-name ca_lab_<slug>) "
            "is required to execute a real save/load round-trip."
        )
    elif seed_save_file is not None and not seed_save_file.is_file():
        missing_local_prerequisites.append("Specified --seed-save-file does not exist locally.")

    if dry_run:
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "test_package": safe_pkg,
            "with_smoke_mod": with_smoke_mod,
            "save_roundtrip_name": safe_rt_save,
            "authorize_device_writes": policy.authorize_device_writes,
            "planned_stages": planned_stages,
            "substeps": substeps,
            "missing_local_prerequisites": missing_local_prerequisites,
            "blockers": [] if (policy.authorize_device_writes and not missing_local_prerequisites) else (
                missing_local_prerequisites
                + (
                    []
                    if policy.authorize_device_writes
                    else ["Live device execution requires --authorize-device-writes and a physical ARM64 Android device."]
                )
            ),
        }

    if adb is None:
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": ["ADB binary not found on workstation.", *missing_local_prerequisites],
            "blockers": ["ADB binary not found on workstation."],
        }

    if not policy.authorize_device_writes:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": missing_local_prerequisites,
            "blockers": ["Refused device write/launch without explicit --authorize-device-writes authorization."],
        }

    if missing_local_prerequisites:
        if with_smoke_mod and (not staged_mod_about.is_file() or not staged_mod_dll.is_file()):
            substeps["mod_configuration"] = {
                "status": "LOCAL_REQUIRED",
                "detail": "Compiled ColonyAutonomy.SmokeTest.dll is not staged locally.",
            }
        if seed_save_file is None and seed_save_name is None or (seed_save_file is not None and not seed_save_file.is_file()):
            substeps["save_load_roundtrip"] = {
                "status": "LOCAL_REQUIRED",
                "detail": "Isolated lab seed save not supplied.",
            }
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": missing_local_prerequisites,
            "blockers": missing_local_prerequisites,
        }

    selection = adb.select_device(serial)
    if not selection["ok"]:
        substeps["device_and_thermal_preflight"] = {"status": selection["status"], "detail": selection["reason"]}
        return {
            "ok": False,
            "dry_run": False,
            "status": selection["status"],
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": [],
            "blockers": [selection["reason"]],
        }

    target_serial = selection["serial"]
    profile = adb.discover_device_profile(target_serial)
    hw_errors = validate_physical_device_profile(profile)
    if hw_errors:
        substeps["device_and_thermal_preflight"] = {"status": "BLOCKED", "detail": "; ".join(hw_errors)}
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "test_package": safe_pkg,
            "device": profile.to_dict(),
            "substeps": substeps,
            "missing_local_prerequisites": [],
            "blockers": hw_errors,
        }

    thermal_history = ThermalHistory()
    thermal_start = adb.read_thermal(target_serial)
    thermal_history.record(thermal_start)
    guard = check_thermal_guard(thermal_start, policy, is_start=True)
    if guard["abort_required"]:
        substeps["device_and_thermal_preflight"] = {"status": "BLOCKED", "detail": guard["reason"]}
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "aborted_for_thermal": True,
            "test_package": safe_pkg,
            "device": profile.to_dict(),
            "thermal_start": thermal_start.to_dict(),
            "thermal_history": thermal_history.to_dict(),
            "substeps": substeps,
            "missing_local_prerequisites": [],
            "blockers": [guard["reason"]],
        }
    substeps["device_and_thermal_preflight"] = {
        "status": "LOCAL_VERIFIED",
        "detail": f"Verified physical ARM64 device ({profile.model}) within thermal start envelope.",
    }

    lab_paths.ensure_dirs()
    run_id = f"smoke-{'mod' if with_smoke_mod else 'stock'}-{datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ')}"
    private_dir = lab_paths.private_runs_dir / run_id
    private_dir.mkdir(parents=True, exist_ok=True)

    if apk_path is not None:
        if not apk_path.is_file():
            substeps["apk_verification_and_install"] = {
                "status": "LOCAL_REQUIRED",
                "detail": "Specified APK file does not exist locally.",
            }
            return {
                "ok": False,
                "dry_run": False,
                "status": "LOCAL_REQUIRED",
                "test_package": safe_pkg,
                "substeps": substeps,
                "missing_local_prerequisites": ["Specified isolated test APK file does not exist locally."],
                "blockers": ["Specified isolated test APK file does not exist locally."],
            }
        default_manifest = lab_paths.build_manifest_path(safe_pkg)
        manifest_arg = (
            default_manifest
            if (default_manifest.is_file() and expected_apk_sha256 is None and trusted_signing_cert_sha256 is None)
            else None
        )
        try:
            inst = adb.install_test_apk(
                target_serial,
                apk_path,
                safe_pkg,
                build_manifest_path=manifest_arg,
                expected_apk_sha256=expected_apk_sha256,
                trusted_signing_cert_sha256=trusted_signing_cert_sha256,
            )
        except (FileNotFoundError, PermissionError, ValueError) as exc:
            substeps["apk_verification_and_install"] = {"status": "BLOCKED", "detail": str(exc)}
            return {
                "ok": False,
                "dry_run": False,
                "status": "BLOCKED",
                "test_package": safe_pkg,
                "substeps": substeps,
                "missing_local_prerequisites": [],
                "blockers": [str(exc)],
            }
        if inst.returncode != 0 or getattr(inst, "timed_out", False) or "failure [" in inst.stdout.lower():
            detail = f"APK installation failed (exit {inst.returncode})."
            substeps["apk_verification_and_install"] = {"status": "BLOCKED", "detail": detail}
            return {
                "ok": False,
                "dry_run": False,
                "status": "BLOCKED",
                "test_package": safe_pkg,
                "substeps": substeps,
                "missing_local_prerequisites": [],
                "blockers": [detail],
            }
        substeps["apk_verification_and_install"] = {
            "status": "LOCAL_VERIFIED",
            "detail": f"Verified APK manifest, digest, and lab signing identity and installed {safe_pkg}.",
        }
    else:
        substeps["apk_verification_and_install"] = {
            "status": "NOT_APPLICABLE",
            "detail": "No --apk supplied; testing already-installed isolated lab package.",
        }

    remote_modsconfig = f"/sdcard/Android/data/{safe_pkg}/files/{RIMWORLD_DATA_REL}/Config/ModsConfig.xml"
    remote_perftest = f"/sdcard/Android/data/{safe_pkg}/files/game/perftest.txt"
    remote_perfcmd = f"/sdcard/Android/data/{safe_pkg}/files/game/perfcmd.txt"
    remote_mod_about = f"/sdcard/Android/data/{safe_pkg}/files/game/Mods/ColonyAutonomy.SmokeTest/About/About.xml"
    remote_mod_dll = f"/sdcard/Android/data/{safe_pkg}/files/game/Mods/ColonyAutonomy.SmokeTest/1.7/Assemblies/ColonyAutonomy.SmokeTest.dll"
    remote_seed_save = f"/sdcard/Android/data/{safe_pkg}/files/{RIMWORLD_DATA_REL}/Saves/{safe_seed_name}.rws"
    remote_rt_save = f"/sdcard/Android/data/{safe_pkg}/files/{RIMWORLD_DATA_REL}/Saves/{safe_rt_save}.rws"
    remote_stderr = f"/sdcard/Android/data/{safe_pkg}/files/logs/stderr.txt"

    backup_modsconfig = private_dir / "ModsConfig.backup.xml"
    had_modsconfig_backup = False
    pushed_seed_save = False
    created_rt_save = False
    run_pid: int | None = None
    pre_launch_ts: str | None = None
    raw_log = ""
    stderr_text = ""
    save_write_ms: float | None = None
    save_load_ms: float | None = None
    roundtrip_save_sha256: str | None = None
    aborted_reason: str | None = None
    aborted_for_thermal = False
    cancelled = False
    cleanup_errors: list[str] = []
    blockers: list[str] = []

    agent_session = AgentSession(
        adb,
        serial=target_serial,
        package_id=safe_pkg,
        local_port=local_port,
        remote_port=local_port,
    )

    try:
        with tempfile.TemporaryDirectory(prefix="ca_smoke_") as scratch_str:
            scratch = Path(scratch_str)
            adb.force_stop_test_app(target_serial, safe_pkg)
            pre_launch_ts = adb.read_device_logcat_time(target_serial)

            pull_mc = adb.pull_isolated_file(target_serial, remote_modsconfig, backup_modsconfig, safe_pkg)
            had_modsconfig_backup = pull_mc.returncode == 0 and backup_modsconfig.is_file()

            if with_smoke_mod:
                res_ab = adb.push_isolated_file(target_serial, staged_mod_about, remote_mod_about, safe_pkg)
                res_dl = adb.push_isolated_file(target_serial, staged_mod_dll, remote_mod_dll, safe_pkg)
                if res_ab.returncode != 0 or res_dl.returncode != 0:
                    raise _RunAbortError("Failed staging ColonyAutonomy.SmokeTest files to isolated lab storage.")
                mc_xml = build_isolated_mods_config_xml(with_smoke_mod=True)
                _push_text_file(
                    adb,
                    serial=target_serial,
                    package_id=safe_pkg,
                    remote_rel_under_files=f"{RIMWORLD_DATA_REL}/Config/ModsConfig.xml",
                    content=mc_xml,
                    scratch_dir=scratch,
                    local_name="ModsConfig.xml",
                )
                substeps["mod_configuration"] = {
                    "status": "LOCAL_VERIFIED",
                    "detail": "Staged compiled ColonyAutonomy.SmokeTest and isolated ModsConfig.xml.",
                }
            else:
                adb.remove_isolated_file(target_serial, remote_mod_about, safe_pkg)
                adb.remove_isolated_file(target_serial, remote_mod_dll, safe_pkg)
                adb.remove_owned_smoke_mod_dirs(target_serial, safe_pkg)
                mc_xml = build_isolated_mods_config_xml(with_smoke_mod=False)
                _push_text_file(
                    adb,
                    serial=target_serial,
                    package_id=safe_pkg,
                    remote_rel_under_files=f"{RIMWORLD_DATA_REL}/Config/ModsConfig.xml",
                    content=mc_xml,
                    scratch_dir=scratch,
                    local_name="ModsConfig.xml",
                )
                substeps["mod_configuration"] = {
                    "status": "LOCAL_VERIFIED",
                    "detail": "Configured unmodified stock ModsConfig.xml with zero Colony Autonomy mods.",
                }

            if seed_save_file is not None:
                push_seed = adb.push_isolated_file(target_serial, seed_save_file, remote_seed_save, safe_pkg)
                if push_seed.returncode != 0:
                    raise _RunAbortError(f"Failed pushing isolated seed save (exit {push_seed.returncode}).")
                pushed_seed_save = True

            # Stage perftest.txt (interval 1.0, no initial load so Main Menu Entry is verified first)
            perftest_cfg = format_perftest_config(
                save_name=None, speed=None, camera_size=None, interval_seconds=1.0
            )
            _push_text_file(
                adb,
                serial=target_serial,
                package_id=safe_pkg,
                remote_rel_under_files="game/perftest.txt",
                content=perftest_cfg,
                scratch_dir=scratch,
                local_name="perftest.txt",
            )

            # Stage agent.txt + owned adb forward BEFORE launching MainActivity
            client = agent_session.__enter__()

            launch_res = adb.launch_test_app(target_serial, safe_pkg)
            if launch_res.returncode != 0 or "error" in (launch_res.stdout + launch_res.stderr).lower():
                raise _RunAbortError(f"Launching {safe_pkg} failed (exit {launch_res.returncode}).")

            run_pid = _wait_for_pid(
                adb,
                serial=target_serial,
                package_id=safe_pkg,
                policy=policy,
                thermal_history=thermal_history,
                timeout_s=30.0,
                poll_interval_s=poll_interval_s,
                clock_fn=clock_fn,
                sleep_fn=sleep_fn,
            )

            def _health_check() -> None:
                snap = adb.read_thermal(target_serial)
                thermal_history.record(snap)
                g = check_thermal_guard(snap, policy, is_start=False)
                if g["abort_required"]:
                    raise _RunAbortError(g["reason"] or "Unsafe thermal state during smoke run.", thermal_abort=True)
                live_pid = adb.read_pidof(target_serial, safe_pkg)
                if live_pid != run_pid:
                    raise _RunAbortError(
                        f"Test process PID {run_pid} exited unexpectedly (current pidof={live_pid}).",
                        early_exit=True,
                    )

            # 1. Verify Main Menu (ProgramState.Entry)
            entry_ready = client.wait_until_ready(
                expected_program="Entry",
                require_not_loading=True,
                timeout_s=startup_timeout_s,
                poll_interval_s=poll_interval_s,
                health_check=_health_check,
                sleep_fn=sleep_fn,
                clock_fn=clock_fn,
            )
            if not entry_ready["ok"]:
                substeps["startup_and_main_menu"] = {"status": "BLOCKED", "detail": entry_ready["error"]}
                raise _RunAbortError(f"Main menu readiness check failed: {entry_ready['error']}")

            substeps["startup_and_main_menu"] = {
                "status": "LOCAL_VERIFIED",
                "detail": "Reached ProgramState.Entry with loopback Agent RPC responsive.",
            }

            # 2. Load isolated seed save -> Playing -> Pause -> Save round-trip -> Menu -> Reload round-trip
            _push_text_file(
                adb,
                serial=target_serial,
                package_id=safe_pkg,
                remote_rel_under_files="game/perfcmd.txt",
                content=f"load={safe_seed_name}\n# seed\n",
                scratch_dir=scratch,
                local_name="perfcmd_seed.txt",
            )
            playing_initial = client.wait_until_ready(
                expected_program="Playing",
                require_not_loading=True,
                timeout_s=load_timeout_s,
                poll_interval_s=poll_interval_s,
                health_check=_health_check,
                sleep_fn=sleep_fn,
                clock_fn=clock_fn,
            )
            if not playing_initial["ok"] or not isinstance(playing_initial["state"].get("map"), dict):
                substeps["save_load_roundtrip"] = {
                    "status": "BLOCKED",
                    "detail": playing_initial.get("error", "Seed save did not load a valid map."),
                }
                raise _RunAbortError("Failed loading isolated seed save into Playing state.")

            map_before = playing_initial["state"]["map"]
            client.set_speed("paused")

            t_save_0 = clock_fn()
            save_resp = client.save_game(safe_rt_save)
            save_write_ms = round((clock_fn() - t_save_0) * 1000.0, 2)
            if not save_resp.get("ok") or save_resp.get("saved") != safe_rt_save:
                substeps["save_load_roundtrip"] = {"status": "BLOCKED", "detail": "Agent save command failed."}
                raise _RunAbortError(f"Save write failed: {save_resp}")
            created_rt_save = True

            pulled_rt = private_dir / f"{safe_rt_save}.rws"
            pull_rt_res = adb.pull_isolated_file(target_serial, remote_rt_save, pulled_rt, safe_pkg)
            if pull_rt_res.returncode != 0 or not pulled_rt.is_file() or pulled_rt.stat().st_size < 32:
                substeps["save_load_roundtrip"] = {
                    "status": "BLOCKED",
                    "detail": "Written round-trip .rws file could not be verified on device.",
                }
                raise _RunAbortError("Round-trip .rws save artifact missing or empty on device.")
            rws_head = pulled_rt.read_text(encoding="utf-8", errors="replace")[:512]
            if "<savegame>" not in rws_head.lower():
                substeps["save_load_roundtrip"] = {
                    "status": "BLOCKED",
                    "detail": "Written round-trip .rws file lacked <savegame> XML root.",
                }
                raise _RunAbortError("Round-trip .rws save failed XML header check.")
            roundtrip_save_sha256 = f"sha256:{sha256_file(pulled_rt)}"
            # Do not keep raw .rws save file even in private bundle once digest & XML root are verified
            pulled_rt.unlink(missing_ok=True)

            # Return to Main Menu before reloading to prove full deserialization round-trip
            _push_text_file(
                adb,
                serial=target_serial,
                package_id=safe_pkg,
                remote_rel_under_files="game/perfcmd.txt",
                content="menu=1\n# return_menu\n",
                scratch_dir=scratch,
                local_name="perfcmd_menu.txt",
            )
            menu_again = client.wait_until_ready(
                expected_program="Entry",
                require_not_loading=True,
                timeout_s=startup_timeout_s,
                poll_interval_s=poll_interval_s,
                health_check=_health_check,
                sleep_fn=sleep_fn,
                clock_fn=clock_fn,
            )
            if not menu_again["ok"]:
                substeps["save_load_roundtrip"] = {
                    "status": "BLOCKED",
                    "detail": f"Return to main menu before reload failed: {menu_again['error']}",
                }
                raise _RunAbortError("Failed returning to main menu before round-trip reload.")

            t_load_0 = clock_fn()
            _push_text_file(
                adb,
                serial=target_serial,
                package_id=safe_pkg,
                remote_rel_under_files="game/perfcmd.txt",
                content=f"load={safe_rt_save}\n# reload_rt\n",
                scratch_dir=scratch,
                local_name="perfcmd_reload.txt",
            )
            playing_reloaded = client.wait_until_ready(
                expected_program="Playing",
                require_not_loading=True,
                timeout_s=load_timeout_s,
                poll_interval_s=poll_interval_s,
                health_check=_health_check,
                sleep_fn=sleep_fn,
                clock_fn=clock_fn,
            )
            save_load_ms = round((clock_fn() - t_load_0) * 1000.0, 2)
            map_after = playing_reloaded.get("state", {}).get("map") if playing_reloaded["ok"] else None
            if (
                not playing_reloaded["ok"]
                or not isinstance(map_after, dict)
                or map_after.get("sizeX") != map_before.get("sizeX")
                or map_after.get("sizeZ") != map_before.get("sizeZ")
            ):
                substeps["save_load_roundtrip"] = {
                    "status": "BLOCKED",
                    "detail": "Round-trip save reload failed or map dimensions mismatched.",
                }
                raise _RunAbortError("Round-trip save reload verification failed.")

            substeps["save_load_roundtrip"] = {
                "status": "LOCAL_VERIFIED",
                "detail": f"Verified save write ({save_write_ms} ms) and clean reload ({save_load_ms} ms) of {safe_rt_save}.",
            }

            # Capture PID-scoped logs and stderr while process is still alive
            raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
            stderr_local = private_dir / "stderr_raw.txt"
            pull_err = adb.pull_isolated_file(target_serial, remote_stderr, stderr_local, safe_pkg)
            if pull_err.returncode == 0 and stderr_local.is_file():
                stderr_text = stderr_local.read_text(encoding="utf-8", errors="replace")
                stderr_local.write_text(redact_text(stderr_text, serials=[target_serial]), encoding="utf-8")

    except KeyboardInterrupt:
        cancelled = True
        aborted_reason = "Smoke test cancelled by operator interrupt."
        blockers.append(aborted_reason)
    except _RunAbortError as exc:
        aborted_reason = exc.reason
        aborted_for_thermal = exc.thermal_abort
        blockers.append(exc.reason)
    except Exception as exc:  # noqa: BLE001
        aborted_reason = f"Smoke workflow error: {exc}"
        blockers.append(aborted_reason)
    finally:
        # Capture any remaining PID-scoped logs before stopping if not already captured
        if run_pid is not None and not raw_log:
            try:
                raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
            except Exception:  # noqa: BLE001
                pass

        cleanup_actions: list[tuple[str, Callable[[], Any]]] = [
            (f"force_stop:{safe_pkg}", lambda: adb.force_stop_test_app(target_serial, safe_pkg)),
            ("close_agent_session", lambda: (agent_session.close(), list(agent_session.cleanup_errors))[1]),
            ("remove:perftest.txt", lambda: adb.remove_isolated_file(target_serial, remote_perftest, safe_pkg)),
            ("remove:perfcmd.txt", lambda: adb.remove_isolated_file(target_serial, remote_perfcmd, safe_pkg)),
        ]
        if created_rt_save:
            cleanup_actions.append(
                (f"remove:{safe_rt_save}.rws", lambda: adb.remove_isolated_file(target_serial, remote_rt_save, safe_pkg))
            )
        if pushed_seed_save:
            cleanup_actions.append(
                (f"remove:{safe_seed_name}.rws", lambda: adb.remove_isolated_file(target_serial, remote_seed_save, safe_pkg))
            )
        if with_smoke_mod:
            cleanup_actions.extend(
                [
                    ("remove:smoke_about", lambda: adb.remove_isolated_file(target_serial, remote_mod_about, safe_pkg)),
                    ("remove:smoke_dll", lambda: adb.remove_isolated_file(target_serial, remote_mod_dll, safe_pkg)),
                    ("rmdir:smoke_mod_dirs", lambda: adb.remove_owned_smoke_mod_dirs(target_serial, safe_pkg)),
                ]
            )
        if had_modsconfig_backup and backup_modsconfig.is_file():
            cleanup_actions.append(
                ("restore:ModsConfig.xml", lambda: adb.push_isolated_file(target_serial, backup_modsconfig, remote_modsconfig, safe_pkg))
            )
        else:
            cleanup_actions.append(
                ("remove:temp_ModsConfig.xml", lambda: adb.remove_isolated_file(target_serial, remote_modsconfig, safe_pkg))
            )

        cleanup_res = execute_cleanup_plan(cleanup_actions)
        cleanup_errors.extend(cleanup_res["errors"])
        backup_modsconfig.unlink(missing_ok=True)
        substeps["cleanup_teardown"] = {
            "status": "LOCAL_VERIFIED" if cleanup_res["ok"] else "BLOCKED",
            "detail": "All owned temporary lab files and forwards cleaned." if cleanup_res["ok"] else "; ".join(cleanup_errors),
        }

    (private_dir / "logcat_port17.txt").write_text(raw_log, encoding="utf-8")
    (private_dir / "logcat_redacted.txt").write_text(
        redact_text(raw_log, serials=[target_serial]), encoding="utf-8"
    )

    thermal_end = adb.read_thermal(target_serial)
    thermal_history.record(thermal_end)
    end_guard = check_thermal_guard(thermal_end, policy, is_start=False)
    if end_guard["abort_required"] and not aborted_for_thermal:
        aborted_for_thermal = True
        blockers.append(end_guard["reason"] or "Invalid/unsafe end thermal reading.")

    exit_info = adb.read_exit_info(
        target_serial,
        safe_pkg,
        target_pid=run_pid,
        since_timestamp=pre_launch_ts,
    )
    startup_ms = parse_startup_ms(raw_log, expected_pid=run_pid)
    smoke_mod_info = parse_smoke_mod_markers(raw_log, expected_pid=run_pid)

    if startup_ms is None and substeps["startup_and_main_menu"]["status"] == "LOCAL_VERIFIED":
        substeps["startup_and_main_menu"] = {
            "status": "BLOCKED",
            "detail": "Main menu startup marker '[mobile] main menu ... s' was missing from PID-scoped logcat.",
        }
        blockers.append("Missing PID-scoped main-menu startup timing log.")

    if with_smoke_mod:
        if (
            smoke_mod_info["mod_loaded"]
            and smoke_mod_info["game_finalize_init_observed"]
            and smoke_mod_info["game_finalize_init_count"] >= 2
        ):
            substeps["smoke_mod_markers"] = {
                "status": "LOCAL_VERIFIED",
                "detail": "Observed [CA-SmokeTest] load and GameComponent.FinalizeInit across initial load and round-trip reload.",
            }
        else:
            substeps["smoke_mod_markers"] = {
                "status": "BLOCKED",
                "detail": f"Incomplete [CA-SmokeTest] markers in PID {run_pid}: {smoke_mod_info}",
            }
            blockers.append("ColonyAutonomy.SmokeTest load/FinalizeInit markers were not observed in this run's PID.")
    else:
        if smoke_mod_info["mod_loaded"] or smoke_mod_info["game_finalize_init_observed"]:
            substeps["smoke_mod_markers"] = {
                "status": "BLOCKED",
                "detail": "Stock baseline run unexpectedly contained [CA-SmokeTest] markers.",
            }
            blockers.append("Stock baseline run was contaminated by smoke mod markers.")

    has_fatal_stderr = bool(FATAL_STDERR_RE.search(stderr_text)) or bool(FATAL_STDERR_RE.search(raw_log))
    if (
        exit_info.verified
        and exit_info.crash_count == 0
        and exit_info.anr_count == 0
        and not has_fatal_stderr
    ):
        substeps["clean_shutdown_and_stability"] = {
            "status": "LOCAL_VERIFIED",
            "detail": f"Verified 0 crashes, 0 ANRs, and clean stderr for PID {run_pid}.",
        }
    else:
        substeps["clean_shutdown_and_stability"] = {
            "status": "BLOCKED",
            "detail": exit_info.reason if not exit_info.verified else (
                "Fatal/Scribe error detected in logs." if has_fatal_stderr else f"crash={exit_info.crash_count}, anr={exit_info.anr_count}"
            ),
        }
        blockers.append(substeps["clean_shutdown_and_stability"]["detail"] or "Stability verification failed.")

    if cleanup_errors:
        blockers.extend(cleanup_errors)

    required_substep_keys = [
        "device_and_thermal_preflight",
        "mod_configuration",
        "startup_and_main_menu",
        "save_load_roundtrip",
        "clean_shutdown_and_stability",
        "cleanup_teardown",
    ]
    if apk_path is not None:
        required_substep_keys.append("apk_verification_and_install")
    if with_smoke_mod:
        required_substep_keys.append("smoke_mod_markers")

    all_substeps_ok = all(substeps[k]["status"] == "LOCAL_VERIFIED" for k in required_substep_keys)
    any_substep_blocked = any(v["status"] == "BLOCKED" for v in substeps.values())
    overall_ok = (
        all_substeps_ok
        and not any_substep_blocked
        and not blockers
        and aborted_reason is None
        and not aborted_for_thermal
        and not cancelled
        and not cleanup_errors
        and not thermal_history.monitoring_failed
    )

    bundle_sha = hash_bundle_directory(private_dir)
    return {
        "ok": overall_ok,
        "dry_run": False,
        "status": "LOCAL_VERIFIED" if overall_ok else "BLOCKED",
        "cancelled": cancelled,
        "aborted_for_thermal": aborted_for_thermal,
        "run_id": run_id,
        "run_pid": run_pid,
        "test_package": safe_pkg,
        "with_smoke_mod": with_smoke_mod,
        "device": profile.to_dict(),
        "startup_ms": startup_ms,
        "save_write_ms": save_write_ms,
        "save_load_ms": save_load_ms,
        "save_roundtrip_verified": substeps["save_load_roundtrip"]["status"] == "LOCAL_VERIFIED",
        "roundtrip_save_sha256": roundtrip_save_sha256,
        "smoke_mod_markers": smoke_mod_info,
        "exit_info": exit_info.to_dict(),
        "thermal_start": thermal_start.to_dict(),
        "thermal_end": thermal_end.to_dict(),
        "thermal_peak_celsius": thermal_history.peak_temp_celsius,
        "thermal_history": thermal_history.to_dict(),
        "substeps": substeps,
        "cleanup_errors": cleanup_errors,
        "missing_local_prerequisites": [],
        "raw_log_bundle_sha256": bundle_sha,
        "blockers": blockers,
    }


def run_benchmark_workflow(
    adb: SafeAdbClient | None,
    *,
    lab_paths: LabPaths,
    policy: SafetyPolicy,
    scenario_id: str,
    scenario_category: str,
    population_tier: int,
    save_name: str,
    save_file: Path | None = None,
    repeats: int = 3,
    warmup_seconds: float = 30.0,
    measurement_seconds: float = 120.0,
    simulation_speed: str = "3x",
    target_fps_cap: int = 60,
    port17_schedule_mode: str = "default",
    cooldown_timeout_s: float = 600.0,
    launch_timeout_s: float = 30.0,
    scene_ready_timeout_s: float = 180.0,
    poll_interval_s: float | None = None,
    artifact_sha256: str | None = None,
    serial: str | None = None,
    dry_run: bool = False,
    repo_root: Path = REPO_ROOT,
    clock_fn: Callable[[], float] = time.monotonic,
    sleep_fn: Callable[[float], None] = time.sleep,
) -> dict[str, Any]:
    """Execute or dry-run a multi-repeat controlled physical Android baseline with live telemetry capture."""
    safe_pkg = validate_test_package(policy.test_package)
    assert_outside_repo(lab_paths.lab_home, repo_root)
    if population_tier not in (3, 10, 30, 50, 100, 200):
        raise ValueError(f"Unsupported population tier {population_tier}.")
    if repeats < 1:
        raise ValueError("repeats must be >= 1.")
    if warmup_seconds < 0 or measurement_seconds <= 0:
        raise ValueError("warmup_seconds must be >= 0 and measurement_seconds must be > 0.")
    if simulation_speed not in SPEED_SETTING_TO_RIMWORLD_NAME:
        raise ValueError(f"Unsupported simulation_speed {simulation_speed!r}.")

    safe_save_name = validate_lab_save_name(save_name)
    speed_num = {"paused": 0, "1x": 1, "2x": 2, "3x": 3, "4x": 4}[simulation_speed]
    perftest_text = format_perftest_config(save_name=safe_save_name, speed=speed_num)
    mobile_settings_text = format_mobile_settings_config(
        target_fps_cap=target_fps_cap,
        port17_schedule_mode=port17_schedule_mode,
    )

    if dry_run:
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "test_package": safe_pkg,
            "scenario_id": scenario_id,
            "scenario_category": scenario_category,
            "population_tier": population_tier,
            "save_name": safe_save_name,
            "repeats": repeats,
            "warmup_seconds": warmup_seconds,
            "measurement_seconds": measurement_seconds,
            "simulation_speed": simulation_speed,
            "target_fps_cap": target_fps_cap,
            "port17_schedule_mode": port17_schedule_mode,
            "perftest_preview": perftest_text.strip().splitlines(),
            "mobile_txt_preview": mobile_settings_text.strip().splitlines(),
            "thermal_policy": {
                "max_start_temp_c": policy.max_start_temp_c,
                "max_run_temp_c": policy.max_run_temp_c,
                "severe_thermal_status": policy.severe_thermal_status,
            },
            "blockers": [] if policy.authorize_device_writes else [
                "Live benchmark runs require --authorize-device-writes, an isolated TEST_PACKAGE APK, locally staged RimWorld 1.7 save fixtures, and a physical ARM64 Android device."
            ],
        }

    if adb is None:
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "blockers": ["ADB binary not found on workstation."],
        }
    if not policy.authorize_device_writes:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "blockers": ["Refused benchmark execution without explicit --authorize-device-writes authorization."],
        }

    selection = adb.select_device(serial)
    if not selection["ok"]:
        return {
            "ok": False,
            "dry_run": False,
            "status": selection["status"],
            "blockers": [selection["reason"]],
        }

    target_serial = selection["serial"]
    profile = adb.discover_device_profile(target_serial)
    hw_errors = validate_physical_device_profile(profile)
    if hw_errors:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "device": profile.to_dict(),
            "blockers": hw_errors,
        }

    resolved_artifact_sha: str | None = None
    if artifact_sha256 is not None:
        resolved_artifact_sha = normalize_sha256_digest(artifact_sha256, label="artifact_sha256")
    elif lab_paths.build_manifest_path(safe_pkg).is_file():
        manifest = load_trusted_build_manifest(lab_paths.build_manifest_path(safe_pkg))
        resolved_artifact_sha = manifest["apk_sha256"]

    lab_paths.ensure_dirs()
    run_id = f"bench-{scenario_id}-t{population_tier}-{datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ')}"
    suite_dir = lab_paths.private_runs_dir / run_id
    suite_dir.mkdir(parents=True, exist_ok=True)

    remote_save = f"/sdcard/Android/data/{safe_pkg}/files/{RIMWORLD_DATA_REL}/Saves/{safe_save_name}.rws"
    remote_perftest = f"/sdcard/Android/data/{safe_pkg}/files/game/perftest.txt"
    remote_perfcmd = f"/sdcard/Android/data/{safe_pkg}/files/game/perfcmd.txt"
    remote_mobile = f"/sdcard/Android/data/{safe_pkg}/files/game/mobile.txt"
    remote_stderr = f"/sdcard/Android/data/{safe_pkg}/files/logs/stderr.txt"
    remote_prefs = f"/sdcard/Android/data/{safe_pkg}/files/{RIMWORLD_DATA_REL}/Config/Prefs.xml"

    observed_display_px = adb.read_display_size(target_serial)
    observed_ui_scale: float | None = None
    observed_wind_sway: bool | None = None
    prefs_local = suite_dir / "_prefs_probe.xml"
    try:
        pull_pr = adb.pull_isolated_file(target_serial, remote_prefs, prefs_local, safe_pkg)
        if pull_pr.returncode == 0 and prefs_local.is_file():
            prefs_txt = prefs_local.read_text(encoding="utf-8", errors="replace")
            um = PREFS_UISCALE_RE.search(prefs_txt)
            if um:
                observed_ui_scale = round(float(um.group(1)), 2)
            wm = PREFS_WIND_SWAY_RE.search(prefs_txt)
            if wm:
                observed_wind_sway = wm.group(1).lower() == "true"
    except PermissionError:
        pass
    finally:
        prefs_local.unlink(missing_ok=True)

    observed_graphics: dict[str, Any] = {
        "render_resolution_px": observed_display_px,
        "ui_scale": observed_ui_scale,
        "plant_wind_sway": observed_wind_sway,
        "camera_zoom_tier": "middle",
    }

    # Verify / stage controlled save fixture and capture cryptographic save_id_hash
    save_id_hash: str | None = None
    pushed_save_fixture = False
    if save_file is not None:
        if not save_file.is_file():
            return {
                "ok": False,
                "dry_run": False,
                "status": "LOCAL_REQUIRED",
                "blockers": ["Specified --save-file fixture does not exist locally."],
            }
        save_id_hash = f"sha256:{sha256_file(save_file)}"
        push_sv = adb.push_isolated_file(target_serial, save_file, remote_save, safe_pkg)
        if push_sv.returncode != 0:
            return {
                "ok": False,
                "dry_run": False,
                "status": "BLOCKED",
                "blockers": [f"Failed staging save fixture {safe_save_name}.rws (exit {push_sv.returncode})."],
            }
        pushed_save_fixture = True
    else:
        pulled_save = suite_dir / "_verify_save.rws"
        pull_sv = adb.pull_isolated_file(target_serial, remote_save, pulled_save, safe_pkg)
        if pull_sv.returncode == 0 and pulled_save.is_file() and pulled_save.stat().st_size > 0:
            save_id_hash = f"sha256:{sha256_file(pulled_save)}"
            pulled_save.unlink(missing_ok=True)
        else:
            pulled_save.unlink(missing_ok=True)
            return {
                "ok": False,
                "dry_run": False,
                "status": "LOCAL_REQUIRED",
                "blockers": [
                    f"Controlled lab save '{safe_save_name}.rws' was not found on device; supply --save-file to stage it safely."
                ],
            }

    mobile_backup = suite_dir / "_mobile.backup.txt"
    pull_mob = adb.pull_isolated_file(target_serial, remote_mobile, mobile_backup, safe_pkg)
    had_mobile_backup = pull_mob.returncode == 0 and mobile_backup.is_file()

    eff_poll_s = poll_interval_s if poll_interval_s is not None else min(5.0, max(1.0, measurement_seconds / 10.0))
    min_expected_samples = max(1, int(measurement_seconds // 5.0) - 1) if measurement_seconds >= 5.0 else 1

    trial_results: list[dict[str, Any]] = []
    suite_aborted_for_thermal = False
    suite_cancelled = False
    suite_blockers: list[str] = []

    try:
        for repeat_idx in range(1, repeats + 1):
            trial_dir = suite_dir / f"repeat_{repeat_idx:02d}"
            trial_dir.mkdir(parents=True, exist_ok=True)
            (trial_dir / "perftest.txt").write_text(perftest_text, encoding="utf-8")
            (trial_dir / "mobile.txt").write_text(mobile_settings_text, encoding="utf-8")

            thermal_history = ThermalHistory()
            thermal_start: ThermalSnapshot | None = None
            thermal_end: ThermalSnapshot | None = None
            meminfo = MeminfoSnapshot(None, None, None, None, captured_while_running=False, captured_pid=None)
            gfxinfo_probe = GfxinfoProbeResult(False, 0, "gfxinfo probe not executed.", captured_while_running=False)
            exit_info = ExitInfoResult(None, None, None, verified=False, reason="exit-info not collected.")
            run_pid: int | None = None
            pre_launch_ts: str | None = None
            raw_log = ""
            stderr_text = ""
            aborted_reason: str | None = None
            aborted_for_thermal = False
            early_exit = False
            cancelled = False
            cleanup_errors: list[str] = []

            try:
                # 1. Cooldown / thermal start envelope check
                initial_cooldown = 0.0 if repeat_idx == 1 else cooldown_timeout_s
                thermal_start = _wait_for_thermal_start_envelope(
                    adb,
                    serial=target_serial,
                    policy=policy,
                    cooldown_timeout_s=initial_cooldown,
                    poll_interval_s=eff_poll_s,
                    clock_fn=clock_fn,
                    sleep_fn=sleep_fn,
                )
                thermal_history.record(thermal_start)

                # 2. Ensure clean stopped state, record timestamp anchor, stage applied settings
                adb.force_stop_test_app(target_serial, safe_pkg)
                pre_launch_ts = adb.read_device_logcat_time(target_serial)

                push_m = adb.push_isolated_file(target_serial, trial_dir / "mobile.txt", remote_mobile, safe_pkg)
                if push_m.returncode != 0:
                    raise _RunAbortError(f"Failed pushing mobile.txt (exit {push_m.returncode}).")
                push_p = adb.push_isolated_file(target_serial, trial_dir / "perftest.txt", remote_perftest, safe_pkg)
                if push_p.returncode != 0:
                    raise _RunAbortError(f"Failed pushing perftest.txt (exit {push_p.returncode}).")

                # 3. Launch and verify active PID
                launch_res = adb.launch_test_app(target_serial, safe_pkg)
                if launch_res.returncode != 0 or "error" in (launch_res.stdout + launch_res.stderr).lower():
                    raise _RunAbortError(f"Failed launching {safe_pkg} (exit {launch_res.returncode}).")

                run_pid = _wait_for_pid(
                    adb,
                    serial=target_serial,
                    package_id=safe_pkg,
                    policy=policy,
                    thermal_history=thermal_history,
                    timeout_s=launch_timeout_s,
                    poll_interval_s=min(1.0, eff_poll_s),
                    clock_fn=clock_fn,
                    sleep_fn=sleep_fn,
                )

                # 4. Wait for scene readiness (`[mobile] perf: scene set` or `scene 1`) BEFORE starting measurement timer
                scene_deadline = clock_fn() + scene_ready_timeout_s
                scene_ready = False
                while not scene_ready:
                    snap = adb.read_thermal(target_serial)
                    thermal_history.record(snap)
                    guard = check_thermal_guard(snap, policy, is_start=False)
                    if guard["abort_required"]:
                        raise _RunAbortError(guard["reason"] or "Unsafe thermal state waiting for scene.", thermal_abort=True)
                    if adb.read_pidof(target_serial, safe_pkg) != run_pid:
                        raise _RunAbortError(
                            f"Process PID {run_pid} exited before benchmark scene became ready.",
                            early_exit=True,
                        )
                    raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
                    if parse_scene_set_events(raw_log, expected_pid=run_pid) or any(
                        s.scene_count >= 1 for s in parse_perf_log_lines(raw_log, expected_pid=run_pid)
                    ):
                        scene_ready = True
                        break
                    now = clock_fn()
                    if now >= scene_deadline:
                        raise _RunAbortError(
                            f"Benchmark scene '{safe_save_name}' did not become ready within {scene_ready_timeout_s:.1f}s."
                        )
                    sleep_fn(min(max(0.05, eff_poll_s), max(0.0, scene_deadline - now)))

                # 5. Warmup + Steady-State Measurement Window
                target_elapsed_s = warmup_seconds + measurement_seconds
                window_deadline = clock_fn() + target_elapsed_s + max(20.0, eff_poll_s * 3.0)
                while True:
                    snap = adb.read_thermal(target_serial)
                    thermal_history.record(snap)
                    guard = check_thermal_guard(snap, policy, is_start=False)
                    if guard["abort_required"]:
                        raise _RunAbortError(guard["reason"] or "Unsafe thermal state during measurement.", thermal_abort=True)
                    if adb.read_pidof(target_serial, safe_pkg) != run_pid:
                        raise _RunAbortError(
                            f"Process PID {run_pid} exited prematurely during measurement window.",
                            early_exit=True,
                        )
                    raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
                    cur_samples = [
                        s for s in parse_perf_log_lines(raw_log, expected_pid=run_pid) if s.scene_count == 1
                    ]
                    if cur_samples and cur_samples[-1].scene_elapsed_s >= target_elapsed_s:
                        break
                    now = clock_fn()
                    if now >= window_deadline:
                        max_seen = cur_samples[-1].scene_elapsed_s if cur_samples else 0.0
                        raise _RunAbortError(
                            f"Measurement window timed out at scene_elapsed={max_seen:.1f}s "
                            f"(expected >= {target_elapsed_s:.1f}s)."
                        )
                    sleep_fn(min(max(0.05, eff_poll_s), max(0.0, window_deadline - now)))

                # 6. Capture meminfo, gfxinfo, logcat, stderr, and thermal_end WHILE PROCESS IS STILL RUNNING
                meminfo = adb.read_meminfo(target_serial, safe_pkg, expected_pid=run_pid)
                gfxinfo_probe = adb.probe_gfxinfo(target_serial, safe_pkg, expected_pid=run_pid)
                raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
                stderr_file = trial_dir / "stderr_raw.txt"
                pull_err = adb.pull_isolated_file(target_serial, remote_stderr, stderr_file, safe_pkg)
                if pull_err.returncode == 0 and stderr_file.is_file():
                    stderr_text = stderr_file.read_text(encoding="utf-8", errors="replace")
                    stderr_file.write_text(redact_text(stderr_text, serials=[target_serial]), encoding="utf-8")
                thermal_end = adb.read_thermal(target_serial)
                thermal_history.record(thermal_end)
                end_guard = check_thermal_guard(thermal_end, policy, is_start=False)
                if end_guard["abort_required"]:
                    raise _RunAbortError(end_guard["reason"] or "Unsafe end thermal state.", thermal_abort=True)

            except KeyboardInterrupt:
                cancelled = True
                suite_cancelled = True
                aborted_reason = "Benchmark cancelled by operator interrupt."
                if thermal_start is None:
                    thermal_start = adb.read_thermal(target_serial)
                    thermal_history.record(thermal_start)
            except _RunAbortError as exc:
                aborted_reason = exc.reason
                aborted_for_thermal = exc.thermal_abort
                early_exit = exc.early_exit
                if exc.thermal_abort:
                    suite_aborted_for_thermal = True
                if thermal_start is None and thermal_history.samples:
                    thermal_start = thermal_history.samples[0]
            except Exception as exc:  # noqa: BLE001
                aborted_reason = f"Benchmark execution error: {exc}"
            finally:
                if run_pid is not None and not raw_log:
                    try:
                        raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
                    except Exception:  # noqa: BLE001
                        pass
                trial_cleanup = execute_cleanup_plan(
                    [
                        (f"force_stop:{safe_pkg}", lambda: adb.force_stop_test_app(target_serial, safe_pkg)),
                        ("remove:perftest.txt", lambda: adb.remove_isolated_file(target_serial, remote_perftest, safe_pkg)),
                        ("remove:perfcmd.txt", lambda: adb.remove_isolated_file(target_serial, remote_perfcmd, safe_pkg)),
                    ]
                )
                cleanup_errors.extend(trial_cleanup["errors"])

            if thermal_end is None:
                thermal_end = adb.read_thermal(target_serial)
                thermal_history.record(thermal_end)
            if thermal_start is None:
                thermal_start = thermal_end

            if run_pid is not None:
                exit_info = adb.read_exit_info(
                    target_serial,
                    safe_pkg,
                    target_pid=run_pid,
                    since_timestamp=pre_launch_ts,
                )

            (trial_dir / "logcat_port17.txt").write_text(raw_log, encoding="utf-8")
            (trial_dir / "logcat_redacted.txt").write_text(
                redact_text(raw_log, serials=[target_serial]), encoding="utf-8"
            )

            samples = parse_perf_log_lines(raw_log, expected_pid=run_pid) if run_pid is not None else []
            scene_events = parse_scene_set_events(raw_log, expected_pid=run_pid) if run_pid is not None else []
            loaded_saves = parse_loaded_save_names(raw_log, expected_pid=run_pid) if run_pid is not None else []
            startup_ms = parse_startup_ms(raw_log, expected_pid=run_pid) if run_pid is not None else None
            perf_summary = aggregate_steady_state_samples(
                samples,
                warmup_seconds=warmup_seconds,
                measurement_seconds=measurement_seconds,
            )

            validation_errors: list[str] = []
            if aborted_reason:
                validation_errors.append(aborted_reason)
            if cleanup_errors:
                validation_errors.extend(cleanup_errors)
            if thermal_history.monitoring_failed:
                validation_errors.append(thermal_history.failure_reason or "Thermal monitoring failed during run.")
            if safe_save_name not in loaded_saves:
                validation_errors.append(
                    f"PID-scoped log did not confirm loading expected save '{safe_save_name}' (observed {loaded_saves})."
                )
            if not scene_events:
                validation_errors.append("Missing '[mobile] perf: scene set (...)' confirmation in PID-scoped log.")
            expected_sched_code = SCHEDULE_MODE_TO_CODE[port17_schedule_mode]
            if perf_summary["observed_fps_caps"] != [target_fps_cap]:
                validation_errors.append(
                    f"Observed applied FPS caps {perf_summary['observed_fps_caps']} did not match target_fps_cap={target_fps_cap}."
                )
            if perf_summary["observed_schedule_codes"] != [expected_sched_code]:
                validation_errors.append(
                    f"Observed schedule codes {perf_summary['observed_schedule_codes']} did not match "
                    f"port17_schedule_mode={port17_schedule_mode!r} ({expected_sched_code})."
                )
            expected_speed_name = SPEED_SETTING_TO_RIMWORLD_NAME[simulation_speed]
            if perf_summary["observed_speeds"] != [expected_speed_name]:
                validation_errors.append(
                    f"Observed simulation speed {perf_summary['observed_speeds']} did not match {simulation_speed!r} ({expected_speed_name})."
                )
            if perf_summary["samples_steady_state"] < min_expected_samples:
                validation_errors.append(
                    f"Captured {perf_summary['samples_steady_state']} steady-state samples "
                    f"(< minimum expected {min_expected_samples} for {measurement_seconds}s window)."
                )
            min_expected_duration_s = max(4.0, measurement_seconds - 5.0)
            if float(perf_summary.get("observed_duration_s", 0.0)) < min_expected_duration_s:
                validation_errors.append(
                    f"Observed steady-state duration {perf_summary.get('observed_duration_s')}s "
                    f"is shorter than required measurement window ({min_expected_duration_s:.1f}s)."
                )
            if not meminfo.captured_while_running or meminfo.android_pss_mib is None:
                validation_errors.append("Live in-process Android PSS memory measurement was not captured while game was running.")
            if not exit_info.verified or (exit_info.crash_count or 0) > 0 or (exit_info.anr_count or 0) > 0:
                validation_errors.append(
                    f"Process exit stability check failed (verified={exit_info.verified}, "
                    f"crash={exit_info.crash_count}, anr={exit_info.anr_count}, reason={exit_info.reason})."
                )
            if FATAL_STDERR_RE.search(stderr_text) or FATAL_STDERR_RE.search(raw_log):
                validation_errors.append("Fatal runtime or Scribe error observed in process logs.")

            trial_ok = len(validation_errors) == 0
            scene_first = scene_events[0] if scene_events else None

            captured_evidence = {
                "run_ok": trial_ok,
                "aborted": aborted_reason is not None,
                "aborted_for_thermal": aborted_for_thermal,
                "abort_reason": aborted_reason,
                "cancelled": cancelled,
                "early_exit_detected": early_exit,
                "cleanup_ok": len(cleanup_errors) == 0,
                "cleanup_errors": cleanup_errors,
                "validation_errors": validation_errors,
                "run_id": f"{run_id}-r{repeat_idx:02d}",
                "run_pid": run_pid,
                "package_id": safe_pkg,
                "artifact_sha256": resolved_artifact_sha,
                "scenario_id": scenario_id,
                "scenario_category": scenario_category,
                "population_tier": population_tier,
                "save_name_redacted": "<LAB_FIXTURE_SAVE>",
                "save_id_hash": save_id_hash,
                "simulation_speed": simulation_speed,
                "target_fps_cap": target_fps_cap,
                "port17_schedule_mode": port17_schedule_mode,
                "warmup_seconds": warmup_seconds,
                "measurement_seconds": measurement_seconds,
                "repeat_index": repeat_idx,
                "repeat_count": repeats,
                "observed_scene": scene_first.to_dict() if scene_first else None,
                "observed_graphics": observed_graphics,
                "startup_ms": startup_ms,
                "device": profile.to_dict(),
                "meminfo": meminfo.to_dict(),
                "gfxinfo_probe": gfxinfo_probe.to_dict(),
                "exit_info": exit_info.to_dict(),
                "thermal_start": thermal_start.to_dict(),
                "thermal_end": thermal_end.to_dict(),
                "thermal_peak_celsius": thermal_history.peak_temp_celsius,
                "thermal_max_status": thermal_history.max_thermal_status,
                "thermal_monitoring_valid": not thermal_history.monitoring_failed,
                "perf_summary": perf_summary,
            }
            (trial_dir / "captured_evidence.json").write_text(
                json.dumps(captured_evidence, indent=2, sort_keys=True) + "\n",
                encoding="utf-8",
            )
            bundle_sha = hash_bundle_directory(trial_dir)

            trial_summary = {
                "repeat_index": repeat_idx,
                "ok": trial_ok,
                "status": "LOCAL_VERIFIED" if trial_ok else "BLOCKED",
                "aborted_for_thermal": aborted_for_thermal,
                "cancelled": cancelled,
                "early_exit_detected": early_exit,
                "abort_reason": aborted_reason,
                "validation_errors": validation_errors,
                "cleanup_errors": cleanup_errors,
                "bundle_dir_name": trial_dir.name,
                "raw_log_bundle_sha256": bundle_sha,
                "perf_summary": perf_summary,
                "meminfo": meminfo.to_dict(),
                "gfxinfo_probe": gfxinfo_probe.to_dict(),
                "exit_info": exit_info.to_dict(),
                "thermal_start": thermal_start.to_dict(),
                "thermal_end": thermal_end.to_dict(),
                "thermal_peak_celsius": thermal_history.peak_temp_celsius,
            }
            trial_results.append(trial_summary)
            if not trial_ok:
                suite_blockers.extend(f"repeat {repeat_idx}: {err}" for err in validation_errors)
                break
    finally:
        final_actions: list[tuple[str, Callable[[], Any]]] = []
        if had_mobile_backup and mobile_backup.is_file():
            final_actions.append(
                ("restore:mobile.txt", lambda: adb.push_isolated_file(target_serial, mobile_backup, remote_mobile, safe_pkg))
            )
        else:
            final_actions.append(
                ("remove:temp_mobile.txt", lambda: adb.remove_isolated_file(target_serial, remote_mobile, safe_pkg))
            )
        if pushed_save_fixture:
            final_actions.append(
                (f"remove:{safe_save_name}.rws", lambda: adb.remove_isolated_file(target_serial, remote_save, safe_pkg))
            )
        final_cleanup = execute_cleanup_plan(final_actions)
        mobile_backup.unlink(missing_ok=True)
        if not final_cleanup["ok"]:
            suite_blockers.extend(final_cleanup["errors"])

    suite_ok = (
        len(trial_results) == repeats
        and all(t["ok"] for t in trial_results)
        and not suite_aborted_for_thermal
        and not suite_cancelled
        and not suite_blockers
    )
    suite_summary = {
        "ok": suite_ok,
        "dry_run": False,
        "status": "LOCAL_VERIFIED" if suite_ok else "BLOCKED",
        "aborted_for_thermal": suite_aborted_for_thermal,
        "cancelled": suite_cancelled,
        "run_id": run_id,
        "repeats_requested": repeats,
        "repeats_completed": sum(1 for t in trial_results if t["ok"]),
        "save_id_hash": save_id_hash,
        "device": profile.to_dict(),
        "trials": trial_results,
        "blockers": suite_blockers,
    }
    (suite_dir / "run_summary.json").write_text(
        json.dumps(suite_summary, indent=2, sort_keys=True) + "\n", encoding="utf-8"
    )
    return suite_summary


def redact_private_bundle_to_public_report(
    *,
    private_bundle_dir: Path,
    metadata_file: Path,
    output_path: Path,
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    """Convert a verified private trial bundle + run metadata into a validated public-safe JSON report.

    Security & data-integrity contract (CA-002-R1 Finding #4):
    - Requires `captured_evidence.json` inside `private_bundle_dir`; unbacked metadata is refused.
    - Rejects unsuccessful, aborted, cancelled, early-exit, failed-cleanup, or unverified runs when
      `verification_status == 'LOCAL_VERIFIED'`.
    - Cross-checks caller `metadata_file` against captured hardware, PID-scoped logs, applied settings,
      live `meminfo`, thermal history, and `exit-info`, refusing any fabricated or mismatched values.
    """
    evidence_path = private_bundle_dir / "captured_evidence.json"
    raw_log_path = private_bundle_dir / "logcat_port17.txt"
    if not evidence_path.is_file() or not raw_log_path.is_file():
        return {
            "ok": False,
            "written": False,
            "output_path": str(output_path),
            "errors": [
                "Private bundle is missing captured_evidence.json or logcat_port17.txt; "
                "refusing to emit public benchmark report from unbacked metadata."
            ],
        }

    meta = json.loads(metadata_file.read_text(encoding="utf-8"))
    evidence = json.loads(evidence_path.read_text(encoding="utf-8"))
    raw_log = raw_log_path.read_text(encoding="utf-8", errors="replace")

    verification_status = str(meta.get("verification_status", "LOCAL_VERIFIED"))
    errors: list[str] = []

    run_pid = evidence.get("run_pid")
    if not isinstance(run_pid, int) or isinstance(run_pid, bool) or run_pid <= 0:
        errors.append("Captured evidence is missing a valid positive integer run_pid.")

    if verification_status == "LOCAL_VERIFIED":
        if evidence.get("run_ok") is not True:
            errors.append(
                f"Refused LOCAL_VERIFIED export for unsuccessful run (validation_errors={evidence.get('validation_errors')})."
            )
        if evidence.get("aborted") is True or evidence.get("aborted_for_thermal") is True:
            errors.append(f"Refused LOCAL_VERIFIED export for aborted run ({evidence.get('abort_reason')}).")
        if evidence.get("cancelled") is True:
            errors.append("Refused LOCAL_VERIFIED export for cancelled run.")
        if evidence.get("early_exit_detected") is True:
            errors.append("Refused LOCAL_VERIFIED export for run with premature process exit.")
        if evidence.get("cleanup_ok") is not True:
            errors.append("Refused LOCAL_VERIFIED export for run with cleanup errors.")
        if evidence.get("thermal_monitoring_valid") is not True:
            errors.append("Refused LOCAL_VERIFIED export when thermal monitoring was unavailable or invalid.")

    # Cross-check metadata fields against captured evidence
    bound_scalar_checks = (
        ("package_id", "package_id"),
        ("scenario_id", "scenario_id"),
        ("scenario_category", "scenario_category"),
        ("population_tier", "population_tier"),
        ("save_id_hash", "save_id_hash"),
        ("simulation_speed", "simulation_speed"),
        ("target_fps_cap", "target_fps_cap"),
        ("port17_schedule_mode", "port17_schedule_mode"),
        ("warmup_seconds", "warmup_seconds"),
        ("measurement_seconds", "measurement_seconds"),
        ("repeat_index", "repeat_index"),
        ("repeat_count", "repeat_count"),
    )
    for meta_key, ev_key in bound_scalar_checks:
        if ev_key in evidence and evidence[ev_key] is not None and meta_key in meta:
            if meta[meta_key] != evidence[ev_key]:
                errors.append(
                    f"Metadata mismatch on '{meta_key}': meta.json has {meta[meta_key]!r}, "
                    f"captured evidence has {evidence[ev_key]!r}."
                )

    if evidence.get("artifact_sha256") and meta.get("artifact_sha256") != evidence["artifact_sha256"]:
        errors.append(
            f"Metadata artifact_sha256 ({meta.get('artifact_sha256')!r}) disagrees with "
            f"captured artifact_sha256 ({evidence.get('artifact_sha256')!r})."
        )

    dev_raw = evidence.get("device")
    if not isinstance(dev_raw, dict):
        errors.append("Captured evidence is missing device profile.")
        return {"ok": False, "written": False, "output_path": str(output_path), "errors": errors}

    if "device" in meta and isinstance(meta["device"], dict):
        for dk in ("serial_redacted", "model", "soc", "ram_mib", "android_version", "gpu_model", "gpu_driver_version", "vulkan_api_version"):
            if dk in meta["device"] and meta["device"][dk] != dev_raw.get(dk):
                errors.append(
                    f"Metadata device.{dk} ({meta['device'][dk]!r}) disagrees with captured device.{dk} ({dev_raw.get(dk)!r})."
                )

    # Reconstruct DeviceProfile strictly from captured evidence WITHOUT fake defaults
    device = DeviceProfile(
        serial_redacted=str(dev_raw.get("serial_redacted", "")),
        state=str(dev_raw.get("state", "device")),
        model=dev_raw.get("model"),
        manufacturer=dev_raw.get("manufacturer"),
        soc=dev_raw.get("soc"),
        cpu_abi=dev_raw.get("cpu_abi"),
        supported_abis=list(dev_raw.get("supported_abis") or []),
        android_version=dev_raw.get("android_version"),
        sdk_int=dev_raw.get("sdk_int"),
        ram_mib=dev_raw.get("ram_mib"),
        storage_free_mib=dev_raw.get("storage_free_mib"),
        gpu_model=dev_raw.get("gpu_model"),
        gpu_driver_version=dev_raw.get("gpu_driver_version"),
        vulkan_api_version=dev_raw.get("vulkan_api_version"),
        arm64_compatible=bool(dev_raw.get("arm64_compatible", False)),
        sdk_compatible=bool(dev_raw.get("sdk_compatible", False)),
        mali_g720_risk_detected=bool(dev_raw.get("mali_g720_risk_detected", False)),
        is_physical_device=bool(dev_raw.get("is_physical_device", False)),
    )
    hw_errors = validate_physical_device_profile(device)
    errors.extend(hw_errors)

    observed_scene = evidence.get("observed_scene")
    if isinstance(observed_scene, dict):
        if meta.get("map_size") != observed_scene.get("map_size"):
            errors.append(
                f"Metadata map_size ({meta.get('map_size')!r}) disagrees with observed scene map ({observed_scene.get('map_size')!r})."
            )
        if int(meta.get("pawn_count", -1)) != int(observed_scene.get("colonists_spawned", -2)):
            errors.append(
                f"Metadata pawn_count ({meta.get('pawn_count')!r}) disagrees with observed scene colonists ({observed_scene.get('colonists_spawned')!r})."
            )
    elif verification_status == "LOCAL_VERIFIED":
        errors.append("Captured evidence is missing observed_scene verification (`[mobile] perf: scene set`).")

    observed_gfx = evidence.get("observed_graphics")
    meta_gfx = meta.get("graphics_settings")
    if isinstance(observed_gfx, dict) and isinstance(meta_gfx, dict):
        for gk in ("render_resolution_px", "ui_scale", "plant_wind_sway", "camera_zoom_tier"):
            if observed_gfx.get(gk) is not None and meta_gfx.get(gk) != observed_gfx.get(gk):
                errors.append(
                    f"Metadata graphics_settings.{gk} ({meta_gfx.get(gk)!r}) disagrees with "
                    f"observed graphics ({observed_gfx.get(gk)!r})."
                )

    warmup = float(evidence.get("warmup_seconds", meta.get("warmup_seconds", 30.0)))
    meas_sec = float(evidence.get("measurement_seconds", meta.get("measurement_seconds", 120.0)))
    samples = parse_perf_log_lines(raw_log, expected_pid=run_pid if isinstance(run_pid, int) else None)
    perf_summary = aggregate_steady_state_samples(
        samples,
        warmup_seconds=warmup,
        measurement_seconds=meas_sec,
    )
    startup_ms = parse_startup_ms(raw_log, expected_pid=run_pid if isinstance(run_pid, int) else None)

    target_fps_cap = int(evidence.get("target_fps_cap", meta.get("target_fps_cap", 60)))
    schedule_mode = str(evidence.get("port17_schedule_mode", meta.get("port17_schedule_mode", "default")))
    sim_speed = str(evidence.get("simulation_speed", meta.get("simulation_speed", "3x")))

    if verification_status == "LOCAL_VERIFIED":
        if perf_summary["samples_steady_state"] < 1 or perf_summary.get("actual_tps") is None:
            errors.append("LOCAL_VERIFIED requires >= 1 steady-state PID-scoped Perf sample with measured actual_tps.")
        if perf_summary["observed_fps_caps"] != [target_fps_cap]:
            errors.append(
                f"PID-scoped Perf logs show FPS caps {perf_summary['observed_fps_caps']}, expected [{target_fps_cap}]."
            )
        if perf_summary["observed_schedule_codes"] != [SCHEDULE_MODE_TO_CODE.get(schedule_mode, -1)]:
            errors.append(
                f"PID-scoped Perf logs show schedule codes {perf_summary['observed_schedule_codes']}, "
                f"expected [{SCHEDULE_MODE_TO_CODE.get(schedule_mode)}]."
            )
        if perf_summary["observed_speeds"] != [SPEED_SETTING_TO_RIMWORLD_NAME.get(sim_speed, "")]:
            errors.append(
                f"PID-scoped Perf logs show speeds {perf_summary['observed_speeds']}, expected [{SPEED_SETTING_TO_RIMWORLD_NAME.get(sim_speed)}]."
            )

    mem_raw = evidence.get("meminfo") if isinstance(evidence.get("meminfo"), dict) else {}
    meminfo = MeminfoSnapshot(
        android_pss_mib=mem_raw.get("android_pss_mib"),
        native_heap_mib=mem_raw.get("native_heap_mib"),
        gpu_allocated_mib=mem_raw.get("gpu_allocated_mib"),
        process_rss_mib=mem_raw.get("process_rss_mib"),
        captured_while_running=bool(mem_raw.get("captured_while_running", False)),
        captured_pid=mem_raw.get("captured_pid"),
    )
    if verification_status == "LOCAL_VERIFIED" and (not meminfo.captured_while_running or meminfo.android_pss_mib is None):
        errors.append("LOCAL_VERIFIED requires Android PSS captured while target process was running.")

    t_start_raw = evidence.get("thermal_start") if isinstance(evidence.get("thermal_start"), dict) else {}
    thermal_start = ThermalSnapshot(
        thermal_status=t_start_raw.get("thermal_status"),
        battery_temp_celsius=t_start_raw.get("battery_temp_celsius"),
        usb_powered=t_start_raw.get("usb_powered"),
        charge_counter_uah=t_start_raw.get("charge_counter_uah"),
    )
    t_end_raw = evidence.get("thermal_end") if isinstance(evidence.get("thermal_end"), dict) else {}
    thermal_end = ThermalSnapshot(
        thermal_status=t_end_raw.get("thermal_status"),
        battery_temp_celsius=t_end_raw.get("battery_temp_celsius"),
        usb_powered=t_end_raw.get("usb_powered"),
        charge_counter_uah=t_end_raw.get("charge_counter_uah"),
    )
    peak_temp_c = evidence.get("thermal_peak_celsius")

    gfx_raw = evidence.get("gfxinfo_probe") if isinstance(evidence.get("gfxinfo_probe"), dict) else {}
    gfxinfo_probe = GfxinfoProbeResult(
        supported=bool(gfx_raw.get("supported", False)),
        sample_rows=int(gfx_raw.get("sample_rows", 0)),
        reason=str(gfx_raw.get("reason", "dumpsys gfxinfo probe unavailable on Vulkan NativeActivity.")),
        captured_while_running=bool(gfx_raw.get("captured_while_running", False)),
    )
    exit_raw = evidence.get("exit_info") if isinstance(evidence.get("exit_info"), dict) else {}
    exit_info = ExitInfoResult(
        crash_count=exit_raw.get("crash_count"),
        anr_count=exit_raw.get("anr_count"),
        native_crash_count=exit_raw.get("native_crash_count"),
        verified=bool(exit_raw.get("verified", False)),
        reason=exit_raw.get("reason"),
        matched_pid=exit_raw.get("matched_pid"),
        matched_entries=int(exit_raw.get("matched_entries", 0)),
    )
    if verification_status == "LOCAL_VERIFIED":
        if not exit_info.verified or exit_info.crash_count != 0 or exit_info.anr_count != 0:
            errors.append("LOCAL_VERIFIED requires verified PID-scoped exit-info with 0 crashes and 0 ANRs.")

    if errors:
        return {
            "ok": False,
            "written": False,
            "output_path": str(output_path),
            "errors": errors,
        }

    bundle_sha = hash_bundle_directory(private_bundle_dir)

    try:
        report = build_baseline_benchmark_report(
            report_id=meta["report_id"],
            device=device,
            package_id=validate_test_package(str(evidence.get("package_id", meta["package_id"]))),
            artifact_sha256=str(evidence.get("artifact_sha256") or meta["artifact_sha256"]),
            upstream_commit=meta["upstream_commit"],
            ca_commit=meta["ca_commit"],
            rimworld_version=meta["rimworld_version"],
            dotnet_runtime_version=meta.get("dotnet_runtime_version", "10.0.12"),
            active_dlcs=meta.get("active_dlcs", []),
            active_mods=meta.get("active_mods", []),
            scenario_id=str(evidence.get("scenario_id", meta["scenario_id"])),
            scenario_category=str(evidence.get("scenario_category", meta["scenario_category"])),
            population_tier=int(evidence.get("population_tier", meta["population_tier"])),
            pawn_count=int(observed_scene["colonists_spawned"]) if isinstance(observed_scene, dict) else int(meta["pawn_count"]),
            animal_count=int(meta.get("animal_count", 0)),
            map_size=str(observed_scene["map_size"]) if isinstance(observed_scene, dict) else str(meta["map_size"]),
            save_id_hash=str(evidence.get("save_id_hash", meta["save_id_hash"])),
            simulation_speed=sim_speed,
            target_fps_cap=target_fps_cap,
            port17_schedule_mode=schedule_mode,
            graphics_settings=meta["graphics_settings"],
            warmup_seconds=warmup,
            measurement_seconds=meas_sec,
            repeat_index=int(evidence.get("repeat_index", meta.get("repeat_index", 1))),
            repeat_count=int(evidence.get("repeat_count", meta.get("repeat_count", 1))),
            adb_connection_mode=meta.get("adb_connection_mode", "usb"),
            adb_version=meta.get("adb_version"),
            raw_log_bundle_sha256=bundle_sha,
            perf_summary=perf_summary,
            meminfo=meminfo,
            thermal_start=thermal_start,
            thermal_end=thermal_end,
            peak_temp_celsius=float(peak_temp_c) if isinstance(peak_temp_c, (int, float)) else None,
            gfxinfo_probe=gfxinfo_probe,
            exit_info=exit_info,
            modprep_rules_version=meta.get("modprep_rules_version"),
            startup_ms=startup_ms,
            save_write_ms=evidence.get("save_write_ms", meta.get("save_write_ms")),
            save_load_ms=evidence.get("save_load_ms", meta.get("save_load_ms")),
            save_corruption_count=evidence.get("save_corruption_count", meta.get("save_corruption_count")),
            save_roundtrip_verified=evidence.get("save_roundtrip_verified", meta.get("save_roundtrip_verified")),
            notes=meta.get("notes", ""),
            generated_at_utc=meta.get("generated_at_utc"),
            verification_status=verification_status,
            repo_root=repo_root,
        )
    except ValueError as exc:
        return {
            "ok": False,
            "written": False,
            "output_path": str(output_path),
            "errors": [str(exc)],
        }

    export_res = validate_and_export_public_report(report, output_path, repo_root=repo_root)
    export_res["report_id"] = report["report_id"]
    export_res["raw_log_bundle_sha256"] = bundle_sha
    return export_res
