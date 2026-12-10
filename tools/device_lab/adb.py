"""Safe ADB wrapper, device discovery, protected-package guards, and Android telemetry parsers."""

from __future__ import annotations

import hashlib
import re
from typing import Any

from .command_runner import CommandRunner, SubprocessRunner
from .models import (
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

PROHIBITED_SHELL_TOKENS = (
    "su ",
    "su\t",
    "settings put",
    "setenforce",
    "reboot",
    "svc wifi",
    "cmd connectivity airplane-mode",
)

MALI_G720_RISK_RE = re.compile(r"(mali[\s\-_]*g720|mt6989|dimensity\s*9300)", re.IGNORECASE)
MEMTOTAL_RE = re.compile(r"^MemTotal:\s+([0-9]+)\s+kB", re.MULTILINE)
TOTAL_PSS_RE = re.compile(r"TOTAL\s+PSS:\s*([0-9]+)", re.IGNORECASE)
TOTAL_RSS_RE = re.compile(r"TOTAL\s+RSS:\s*([0-9]+)", re.IGNORECASE)
NATIVE_HEAP_PSS_RE = re.compile(r"^\s*Native Heap\s+([0-9]+)", re.MULTILINE)
GRAPHICS_PSS_RE = re.compile(r"^\s*(?:Graphics|EGL mtrack|GL mtrack)\s+([0-9]+)", re.MULTILINE)
THERMAL_STATUS_RE = re.compile(r"Current\s+Status\s*:\s*([0-6])", re.IGNORECASE)
BATTERY_TEMP_RE = re.compile(r"^\s*temperature:\s*([0-9]+)", re.MULTILINE | re.IGNORECASE)
USB_POWERED_RE = re.compile(r"^\s*(?:USB|AC|Wireless)\s+powered:\s*(true|false)", re.MULTILINE | re.IGNORECASE)
CHARGE_COUNTER_RE = re.compile(r"^\s*Charge\s+counter:\s*([0-9]+)", re.MULTILINE | re.IGNORECASE)
VULKAN_FEATURE_RE = re.compile(r"feature:android\.hardware\.vulkan\.version=(\d+)")
GLES_RENDERER_RE = re.compile(r"GLES:\s*([^,\n]+),\s*([^,\n]+),\s*(.+)")


def redact_serial(serial: str, salt: str = "colony-autonomy-device-lab-v1") -> str:
    """Produce a deterministic schema-valid redacted device alias (`device-<12-hex>`)."""
    digest = hashlib.sha256(f"{salt}:{serial}".encode("utf-8")).hexdigest()[:12]
    return f"device-{digest}"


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


def parse_meminfo(output: str) -> MeminfoSnapshot:
    """Parse `adb shell dumpsys meminfo <pkg>` into MiB metrics (missing fields remain None)."""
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
    )


def parse_thermal_and_battery(thermal_output: str, battery_output: str) -> ThermalSnapshot:
    """Parse `dumpsys thermalservice` and `dumpsys battery` safely."""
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
        raw_status_text=f"status={thermal_status}" if thermal_status is not None else None,
    )


def parse_gfxinfo_framestats_probe(output: str) -> GfxinfoProbeResult:
    """Validate whether `dumpsys gfxinfo <pkg> framestats` returns real Vulkan swapchain rows."""
    if not output.strip():
        return GfxinfoProbeResult(
            supported=False,
            sample_rows=0,
            reason="dumpsys gfxinfo returned empty output; NativeActivity Vulkan swapchains bypass hwui View rendering.",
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
        )
    return GfxinfoProbeResult(
        supported=True,
        sample_rows=valid_rows,
        reason=f"dumpsys gfxinfo returned {valid_rows} non-empty framestats rows.",
    )


def parse_exit_info(output: str, package_id: str) -> ExitInfoResult:
    """Parse `adb shell dumpsys activity exit-info <pkg>` without defaulting unverified runs to 0."""
    if not output.strip():
        return ExitInfoResult(
            crash_count=None,
            anr_count=None,
            native_crash_count=None,
            verified=False,
            reason="dumpsys activity exit-info produced empty output (Android < 11 or command failed).",
        )
    if "not supported" in output.lower() or "unknown command" in output.lower():
        return ExitInfoResult(
            crash_count=None,
            anr_count=None,
            native_crash_count=None,
            verified=False,
            reason="dumpsys activity exit-info is not supported on this Android build.",
        )

    crash_count = 0
    native_crash_count = 0
    anr_count = 0
    for line in output.splitlines():
        upper = line.upper()
        if "REASON=CRASH_NATIVE" in upper or "REASON_CRASH_NATIVE" in upper:
            native_crash_count += 1
            crash_count += 1
        elif "REASON=CRASH" in upper or "REASON_CRASH" in upper:
            crash_count += 1
        elif "REASON=ANR" in upper or "REASON_ANR" in upper:
            anr_count += 1

    return ExitInfoResult(
        crash_count=crash_count,
        anr_count=anr_count,
        native_crash_count=native_crash_count,
        verified=True,
        reason=f"Inspected exit-info for {package_id}.",
    )


def _decode_vulkan_version(raw_int: int) -> str:
    major = (raw_int >> 22) & 0x7F
    minor = (raw_int >> 12) & 0x3FF
    patch = raw_int & 0xFFF
    return f"{major}.{minor}.{patch}"


class SafeAdbClient:
    """Guarded ADB client enforcing explicit target selection, package isolation, and write auth."""

    def __init__(
        self,
        adb_binary: str,
        *,
        policy: SafetyPolicy | None = None,
        runner: CommandRunner | None = None,
    ) -> None:
        self.adb_binary = adb_binary
        self.policy = policy or SafetyPolicy()
        self.runner = runner or SubprocessRunner()

    def _run_adb(
        self,
        args: list[str],
        *,
        serial: str | None = None,
        timeout: float | None = None,
    ) -> Any:
        cmd = [self.adb_binary]
        if serial:
            cmd.extend(["-s", serial])
        cmd.extend(args)
        return self.runner.run(cmd, timeout=timeout or self.policy.command_timeout_s)

    def _assert_write_authorized(self, action: str) -> None:
        if not self.policy.authorize_device_writes:
            raise PermissionError(
                f"Device write/mutation '{action}' requires explicit owner authorization (--authorize-device-writes)."
            )

    def _assert_safe_package(self, package_id: str) -> str:
        return validate_test_package(package_id)

    def _assert_safe_device_path(self, remote_path: str, package_id: str) -> None:
        safe_pkg = self._assert_safe_package(package_id)
        for protected in PROTECTED_PERSONAL_PACKAGES:
            if f"/{protected}/" in remote_path or remote_path.endswith(f"/{protected}"):
                raise PermissionError(f"Refused path touching protected personal package '{protected}'.")
        expected_prefix = f"/sdcard/Android/data/{safe_pkg}/"
        if not remote_path.startswith(expected_prefix):
            raise PermissionError(
                f"Refused device write outside isolated test package storage ({expected_prefix})."
            )

    def _assert_safe_shell(self, shell_cmd: str) -> None:
        lower = shell_cmd.lower()
        for token in PROHIBITED_SHELL_TOKENS:
            if token in lower:
                raise PermissionError(f"Refused prohibited Android system mutation command containing '{token.strip()}'.")
        for protected in PROTECTED_PERSONAL_PACKAGES:
            if protected in shell_cmd and any(op in lower for op in ("pm clear", "uninstall", "rm ", "mv ", "cp ")):
                raise PermissionError(f"Refused destructive command referencing protected package '{protected}'.")

    def list_devices(self) -> list[dict[str, str]]:
        res = self._run_adb(["devices", "-l"], timeout=10.0)
        if res.returncode != 0:
            raise RuntimeError(f"adb devices failed (exit {res.returncode}): {res.stderr.strip()}")
        return parse_adb_devices(res.stdout)

    def select_device(self, explicit_serial: str | None = None) -> dict[str, Any]:
        """Resolve a single authorized target device or fail closed with LOCAL_REQUIRED / BLOCKED."""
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

        if chosen["state"] != "device":
            return {
                "ok": False,
                "status": "BLOCKED",
                "serial": None,
                "serial_redacted": redact_serial(chosen["serial"]),
                "reason": f"Target Android device is in state '{chosen['state']}' (expected authorized 'device').",
            }

        return {
            "ok": True,
            "status": "LOCAL_VERIFIED",
            "serial": chosen["serial"],
            "serial_redacted": redact_serial(chosen["serial"]),
            "reason": "Authorized physical Android device selected.",
        }

    def shell_read(self, serial: str, shell_cmd: str, *, timeout: float | None = None) -> Any:
        self._assert_safe_shell(shell_cmd)
        return self._run_adb(["shell", shell_cmd], serial=serial, timeout=timeout)

    def discover_device_profile(self, serial: str) -> DeviceProfile:
        """Collect read-only hardware, OS, storage, and Vulkan driver properties via ADB."""
        def _getprop(prop: str) -> str | None:
            r = self.shell_read(serial, f"getprop {prop}", timeout=8.0)
            val = r.stdout.strip() if r.returncode == 0 else ""
            return val or None

        model = _getprop("ro.product.model")
        manufacturer = _getprop("ro.product.manufacturer")
        soc = _getprop("ro.soc.model") or _getprop("ro.board.platform") or _getprop("ro.hardware")
        cpu_abi = _getprop("ro.product.cpu.abi")
        abi_list_raw = _getprop("ro.product.cpu.abilist") or ""
        supported_abis = [a.strip() for a in abi_list_raw.split(",") if a.strip()] or ([cpu_abi] if cpu_abi else [])
        android_version = _getprop("ro.build.version.release")
        sdk_str = _getprop("ro.build.version.sdk")
        sdk_int = int(sdk_str) if sdk_str and sdk_str.isdigit() else None

        mem_res = self.shell_read(serial, "cat /proc/meminfo", timeout=8.0)
        ram_mib: int | None = None
        if mem_res.returncode == 0:
            m = MEMTOTAL_RE.search(mem_res.stdout)
            if m:
                ram_mib = int(m.group(1)) // 1024

        df_res = self.shell_read(serial, "df -k /sdcard", timeout=8.0)
        storage_free_mib: int | None = None
        if df_res.returncode == 0:
            lines = [ln.strip() for ln in df_res.stdout.splitlines() if ln.strip()]
            if len(lines) >= 2:
                cols = lines[-1].split()
                if len(cols) >= 4 and cols[3].isdigit():
                    storage_free_mib = int(cols[3]) // 1024

        sf_res = self.shell_read(serial, "dumpsys SurfaceFlinger", timeout=10.0)
        gpu_model: str | None = None
        gpu_driver_version: str | None = None
        if sf_res.returncode == 0:
            gm = GLES_RENDERER_RE.search(sf_res.stdout)
            if gm:
                gpu_model = gm.group(2).strip()
                gpu_driver_version = gm.group(3).strip()

        feat_res = self.shell_read(serial, "pm list features", timeout=10.0)
        vulkan_api_version: str | None = None
        if feat_res.returncode == 0:
            vm = VULKAN_FEATURE_RE.search(feat_res.stdout)
            if vm:
                vulkan_api_version = _decode_vulkan_version(int(vm.group(1)))

        arm64_ok = "arm64-v8a" in supported_abis
        sdk_ok = sdk_int is not None and sdk_int >= 26
        combined_gpu_soc = " ".join(x for x in (soc, gpu_model, gpu_driver_version, model) if x)
        mali_risk = bool(MALI_G720_RISK_RE.search(combined_gpu_soc))

        warnings: list[str] = []
        if not arm64_ok:
            warnings.append("Device does not advertise arm64-v8a ABI; Port17 requires ARM64.")
        if not sdk_ok:
            warnings.append(f"Android SDK level {sdk_int} is below Port17 minimum API 26 (Android 8.0).")
        if storage_free_mib is not None and storage_free_mib < 3072:
            warnings.append(f"Free storage {storage_free_mib} MiB is below Port17's recommended 3,072 MiB for game import.")
        if mali_risk:
            warnings.append(
                "BLK-GPU-MALI-01 risk flag: MediaTek Dimensity 9300+ / Mali-G720 detected; watch for mali_gralloc Vulkan swapchain init errors."
            )

        return DeviceProfile(
            serial_redacted=redact_serial(serial),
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
            warnings=warnings,
        )

    def read_thermal(self, serial: str) -> ThermalSnapshot:
        t_res = self.shell_read(serial, "dumpsys thermalservice", timeout=10.0)
        b_res = self.shell_read(serial, "dumpsys battery", timeout=10.0)
        return parse_thermal_and_battery(
            t_res.stdout if t_res.returncode == 0 else "",
            b_res.stdout if b_res.returncode == 0 else "",
        )

    def read_meminfo(self, serial: str, package_id: str) -> MeminfoSnapshot:
        safe_pkg = self._assert_safe_package(package_id)
        res = self.shell_read(serial, f"dumpsys meminfo {safe_pkg}", timeout=10.0)
        return parse_meminfo(res.stdout if res.returncode == 0 else "")

    def probe_gfxinfo(self, serial: str, package_id: str) -> GfxinfoProbeResult:
        safe_pkg = self._assert_safe_package(package_id)
        res = self.shell_read(serial, f"dumpsys gfxinfo {safe_pkg} framestats", timeout=10.0)
        return parse_gfxinfo_framestats_probe(res.stdout if res.returncode == 0 else "")

    def read_exit_info(self, serial: str, package_id: str) -> ExitInfoResult:
        safe_pkg = self._assert_safe_package(package_id)
        res = self.shell_read(serial, f"dumpsys activity exit-info {safe_pkg}", timeout=10.0)
        return parse_exit_info(res.stdout if res.returncode == 0 else "", safe_pkg)

    def install_test_apk(self, serial: str, apk_path: str, package_id: str) -> Any:
        self._assert_safe_package(package_id)
        self._assert_write_authorized(f"install isolated test APK ({package_id})")
        return self._run_adb(["install", "-r", apk_path], serial=serial, timeout=180.0)

    def launch_test_app(self, serial: str, package_id: str) -> Any:
        safe_pkg = self._assert_safe_package(package_id)
        self._assert_write_authorized(f"launch isolated test package ({safe_pkg})")
        return self._run_adb(
            ["shell", "am", "start", "-n", f"{safe_pkg}/com.local.waylith.port.MainActivity"],
            serial=serial,
            timeout=20.0,
        )

    def force_stop_test_app(self, serial: str, package_id: str) -> Any:
        safe_pkg = self._assert_safe_package(package_id)
        self._assert_write_authorized(f"force-stop isolated test package ({safe_pkg})")
        return self._run_adb(["shell", "am", "force-stop", safe_pkg], serial=serial, timeout=15.0)

    def push_isolated_file(self, serial: str, local_path: str, remote_path: str, package_id: str) -> Any:
        self._assert_safe_device_path(remote_path, package_id)
        self._assert_write_authorized(f"push file to isolated test package storage ({package_id})")
        return self._run_adb(["push", local_path, remote_path], serial=serial, timeout=60.0)

    def remove_isolated_file(self, serial: str, remote_path: str, package_id: str) -> Any:
        self._assert_safe_device_path(remote_path, package_id)
        self._assert_write_authorized(f"remove temporary file in isolated test package storage ({package_id})")
        return self._run_adb(["shell", f"rm -f {remote_path}"], serial=serial, timeout=15.0)

    def forward_loopback_port(self, serial: str, local_port: int, remote_port: int) -> Any:
        if not (1024 <= local_port <= 65535 and 1024 <= remote_port <= 65535):
            raise ValueError("Forward ports must be non-privileged TCP ports (1024..65535).")
        return self._run_adb(["forward", f"tcp:{local_port}", f"tcp:{remote_port}"], serial=serial, timeout=10.0)

    def remove_forward(self, serial: str, local_port: int) -> Any:
        return self._run_adb(["forward", "--remove", f"tcp:{local_port}"], serial=serial, timeout=10.0)
