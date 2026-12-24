"""Typed models, safety policies, and external-storage path helpers for CA Device Lab."""

from __future__ import annotations

from dataclasses import asdict, dataclass, field
import math
import os
from pathlib import Path
import re
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent.parent

DEFAULT_TEST_PACKAGE = "com.local.waylith.port.calab"
DEFAULT_TEST_LABEL = "Port17 CA Lab"
PROTECTED_PERSONAL_PACKAGES: frozenset[str] = frozenset(
    {
        "com.local.waylith.port",
        "com.local.waylith.porttest",
    }
)
# Dedicated CA Device Lab isolated package namespace: refuses personal packages AND all third-party domains.
ALLOWED_LAB_PACKAGE_RE = re.compile(r"^com\.local\.waylith\.port\.calab(?:\.[a-z][a-z0-9_]{0,31})?$")

# Hard non-relaxable thermal and timeout safety ceilings (DEVICE_LAB_SPECIFICATION.md & BENCHMARK_PROTOCOL.md)
HARD_MAX_START_TEMP_C = 34.0
HARD_MAX_RUN_TEMP_C = 43.0
HARD_MAX_SEVERE_THERMAL_STATUS = 3  # Android PowerManager.THERMAL_STATUS_SEVERE
HARD_MIN_PLAUSIBLE_BATTERY_TEMP_C = 5.0
HARD_MAX_PLAUSIBLE_BATTERY_TEMP_C = 95.0
HARD_MAX_COMMAND_TIMEOUT_S = 300.0

DEFAULT_MAX_START_TEMP_C = HARD_MAX_START_TEMP_C
DEFAULT_MAX_RUN_TEMP_C = HARD_MAX_RUN_TEMP_C
DEFAULT_SEVERE_THERMAL_STATUS = HARD_MAX_SEVERE_THERMAL_STATUS

DEFAULT_COMMAND_TIMEOUT_S = 30.0
DEFAULT_BUILD_STEP_TIMEOUT_S = 3600.0
DEFAULT_MIN_DISK_FREE_GIB = 16.0


def resolve_lab_home(explicit_home: Path | None = None, repo_root: Path = REPO_ROOT) -> Path:
    """Resolve the external Device Lab root directory outside the tracked repository."""
    if explicit_home is not None:
        lab_home = explicit_home.expanduser().resolve()
    else:
        env_home = os.environ.get("CA_DEVICE_LAB_HOME", "").strip()
        if env_home:
            lab_home = Path(env_home).expanduser().resolve()
        else:
            lab_home = (repo_root.resolve().parent / ".ca-device-lab").resolve()
    assert_outside_repo(lab_home, repo_root)
    return lab_home


def assert_outside_repo(candidate: Path, repo_root: Path = REPO_ROOT) -> None:
    """Fail closed if a lab storage path resolves inside the tracked Git repository."""
    resolved_candidate = candidate.expanduser().resolve()
    resolved_repo = repo_root.expanduser().resolve()
    try:
        resolved_candidate.relative_to(resolved_repo)
    except ValueError:
        return
    raise ValueError(
        "Unsafe Device Lab path: binary/private/signing artifacts MUST live outside the "
        f"tracked repository (refused path inside {resolved_repo.name})."
    )


def validate_test_package(package_id: str) -> str:
    """Ensure the Android package ID belongs strictly to the isolated CA Device Lab package namespace."""
    pkg = package_id.strip()
    if not pkg:
        raise ValueError("Test package ID must not be empty.")
    if pkg in PROTECTED_PERSONAL_PACKAGES:
        raise ValueError(
            f"Refused protected personal/upstream package '{pkg}'. "
            f"Use the dedicated isolated lab package '{DEFAULT_TEST_PACKAGE}'."
        )
    parts = pkg.split(".")
    if len(parts) < 3 or any(not p or not p[0].isalpha() or not all(c.isalnum() or c == "_" for c in p) for p in parts):
        raise ValueError(f"Invalid Android package identifier '{pkg}'.")
    if not ALLOWED_LAB_PACKAGE_RE.fullmatch(pkg):
        raise ValueError(
            f"Refused non-lab Android package '{pkg}'. CA Device Lab restricts all installs and device writes "
            f"strictly to '{DEFAULT_TEST_PACKAGE}' (or '{DEFAULT_TEST_PACKAGE}.<suffix>')."
        )
    return pkg


@dataclass(frozen=True)
class LabPaths:
    """Strictly separated external directories for CA Device Lab runtime artifacts."""

    lab_home: Path

    @property
    def upstream_port17(self) -> Path:
        return self.lab_home / "upstream" / "port17"

    @property
    def deps_dir(self) -> Path:
        return self.lab_home / "port17-deps"

    @property
    def keys_dir(self) -> Path:
        return self.lab_home / "keys"

    @property
    def keystore_path(self) -> Path:
        return self.keys_dir / "calab.keystore"

    @property
    def staging_dir(self) -> Path:
        return self.lab_home / "staging"

    @property
    def state_dir(self) -> Path:
        return self.lab_home / "state"

    @property
    def owned_forwards_file(self) -> Path:
        return self.state_dir / "owned_forwards.json"

    @property
    def private_runs_dir(self) -> Path:
        return self.lab_home / "private"

    @property
    def public_reports_dir(self) -> Path:
        return self.lab_home / "public"

    def build_manifest_path(self, package_id: str = DEFAULT_TEST_PACKAGE) -> Path:
        safe_pkg = validate_test_package(package_id)
        return self.staging_dir / f"{safe_pkg}-build-manifest.json"

    def staged_apk_path(self, package_id: str = DEFAULT_TEST_PACKAGE) -> Path:
        safe_pkg = validate_test_package(package_id)
        return self.staging_dir / f"{safe_pkg}-port17-tester.apk"

    def ensure_dirs(self) -> None:
        for path in (
            self.lab_home,
            self.keys_dir,
            self.staging_dir,
            self.state_dir,
            self.private_runs_dir,
            self.public_reports_dir,
        ):
            path.mkdir(parents=True, exist_ok=True)


@dataclass(frozen=True)
class SafetyPolicy:
    """Non-negotiable operational safety policy for CA Device Lab with hard safety ceilings."""

    test_package: str = DEFAULT_TEST_PACKAGE
    test_label: str = DEFAULT_TEST_LABEL
    max_start_temp_c: float = DEFAULT_MAX_START_TEMP_C
    max_run_temp_c: float = DEFAULT_MAX_RUN_TEMP_C
    severe_thermal_status: int = DEFAULT_SEVERE_THERMAL_STATUS
    command_timeout_s: float = DEFAULT_COMMAND_TIMEOUT_S
    authorize_device_writes: bool = False
    authorize_downloads: bool = False
    authorize_key_creation: bool = False
    allow_local_dirty: bool = False

    def __post_init__(self) -> None:
        if not isinstance(self.test_package, str):
            raise ValueError("test_package must be a string.")
        validate_test_package(self.test_package)
        if not isinstance(self.test_label, str) or not self.test_label.strip():
            raise ValueError("test_label must be a non-empty string.")

        for bool_field in (
            "authorize_device_writes",
            "authorize_downloads",
            "authorize_key_creation",
            "allow_local_dirty",
        ):
            if not isinstance(getattr(self, bool_field), bool):
                raise ValueError(f"{bool_field} must be a boolean.")

        for float_field in ("max_start_temp_c", "max_run_temp_c", "command_timeout_s"):
            raw_val = getattr(self, float_field)
            if isinstance(raw_val, bool) or not isinstance(raw_val, (int, float)) or not math.isfinite(float(raw_val)):
                raise ValueError(f"{float_field} must be a finite number (got {raw_val!r}).")

        if isinstance(self.severe_thermal_status, bool) or not isinstance(self.severe_thermal_status, int):
            raise ValueError(f"severe_thermal_status must be an integer (got {self.severe_thermal_status!r}).")

        if self.max_start_temp_c <= HARD_MIN_PLAUSIBLE_BATTERY_TEMP_C or self.max_run_temp_c <= HARD_MIN_PLAUSIBLE_BATTERY_TEMP_C:
            raise ValueError(
                f"Thermal thresholds must exceed {HARD_MIN_PLAUSIBLE_BATTERY_TEMP_C:.1f} C."
            )
        if self.max_start_temp_c > HARD_MAX_START_TEMP_C:
            raise ValueError(
                f"max_start_temp_c ({self.max_start_temp_c:.1f} C) cannot exceed non-relaxable safety ceiling "
                f"{HARD_MAX_START_TEMP_C:.1f} C."
            )
        if self.max_run_temp_c > HARD_MAX_RUN_TEMP_C:
            raise ValueError(
                f"max_run_temp_c ({self.max_run_temp_c:.1f} C) cannot exceed non-relaxable safety ceiling "
                f"{HARD_MAX_RUN_TEMP_C:.1f} C."
            )
        if self.max_start_temp_c > self.max_run_temp_c:
            raise ValueError("max_start_temp_c cannot exceed max_run_temp_c.")
        if self.severe_thermal_status < 1 or self.severe_thermal_status > HARD_MAX_SEVERE_THERMAL_STATUS:
            raise ValueError(
                f"severe_thermal_status ({self.severe_thermal_status}) must be in 1..{HARD_MAX_SEVERE_THERMAL_STATUS} "
                "(cannot relax beyond THERMAL_STATUS_SEVERE=3)."
            )
        if self.command_timeout_s <= 0 or self.command_timeout_s > HARD_MAX_COMMAND_TIMEOUT_S:
            raise ValueError(
                f"command_timeout_s must be in (0, {HARD_MAX_COMMAND_TIMEOUT_S:.1f}]."
            )


@dataclass(frozen=True)
class CommandResult:
    """Outcome of a single bounded subprocess execution (never holds secret values)."""

    command: list[str]
    returncode: int
    stdout: str
    stderr: str
    duration_s: float
    timed_out: bool = False
    cancelled: bool = False

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class DeviceProfile:
    """Hardware and driver profile discovered via read-only ADB queries."""

    serial_redacted: str
    state: str
    model: str | None
    manufacturer: str | None
    soc: str | None
    cpu_abi: str | None
    supported_abis: list[str]
    android_version: str | None
    sdk_int: int | None
    ram_mib: int | None
    storage_free_mib: int | None
    gpu_model: str | None
    gpu_driver_version: str | None
    vulkan_api_version: str | None
    arm64_compatible: bool
    sdk_compatible: bool
    mali_g720_risk_detected: bool
    is_physical_device: bool = False
    warnings: list[str] = field(default_factory=list)

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


def validate_physical_device_profile(profile: DeviceProfile) -> list[str]:
    """Fail-closed validation of physical ARM64 Android hardware identity (never invents defaults)."""
    errors: list[str] = []
    if not profile.is_physical_device:
        errors.append("Device is not verified as a physical Android device (emulators/unverified targets rejected).")
    if not profile.arm64_compatible or profile.cpu_abi != "arm64-v8a" or "arm64-v8a" not in profile.supported_abis:
        errors.append(
            f"Device ABI (cpu_abi={profile.cpu_abi!r}, supported_abis={profile.supported_abis!r}) is not physical arm64-v8a."
        )
    if not profile.sdk_compatible or profile.sdk_int is None or profile.sdk_int < 26:
        errors.append(f"Device Android SDK level ({profile.sdk_int!r}) must be measured and >= 26.")
    if profile.ram_mib is None or isinstance(profile.ram_mib, bool) or profile.ram_mib < 256:
        errors.append(f"Device RAM MiB ({profile.ram_mib!r}) must be measured from hardware (>= 256 MiB); fallbacks prohibited.")
    for field_name in ("model", "soc", "android_version", "gpu_model", "gpu_driver_version", "vulkan_api_version"):
        val = getattr(profile, field_name)
        if not isinstance(val, str) or not val.strip() or val.strip().lower().startswith("unknown"):
            errors.append(f"Device hardware field '{field_name}' is missing or placeholder ({val!r}).")
    if not re.fullmatch(r"device-[0-9a-f]{6,16}", profile.serial_redacted or "") or profile.serial_redacted == "device-000000":
        errors.append(f"Invalid redacted device alias '{profile.serial_redacted}'.")
    return errors


@dataclass(frozen=True)
class ThermalSnapshot:
    """Point-in-time thermal and battery telemetry snapshot (fails closed when unavailable)."""

    thermal_status: int | None
    battery_temp_celsius: float | None
    usb_powered: bool | None
    charge_counter_uah: int | None
    raw_status_text: str | None = None

    def monitoring_valid(self) -> tuple[bool, str | None]:
        """Verify both Android thermalservice status and battery sensor temperature are live and plausible."""
        if self.thermal_status is None or isinstance(self.thermal_status, bool) or not isinstance(self.thermal_status, int):
            return False, "Android thermal status unavailable (dumpsys thermalservice missing or failed); failing closed."
        if not (0 <= self.thermal_status <= 6):
            return False, f"Android thermal status {self.thermal_status} is outside valid 0..6 range; failing closed."
        if (
            self.battery_temp_celsius is None
            or isinstance(self.battery_temp_celsius, bool)
            or not isinstance(self.battery_temp_celsius, (int, float))
            or not math.isfinite(float(self.battery_temp_celsius))
        ):
            return False, "Battery temperature unavailable (dumpsys battery missing or failed); failing closed."
        if not (HARD_MIN_PLAUSIBLE_BATTERY_TEMP_C <= self.battery_temp_celsius <= HARD_MAX_PLAUSIBLE_BATTERY_TEMP_C):
            return (
                False,
                f"Battery temperature {self.battery_temp_celsius:.1f} C is outside plausible sensor bounds "
                f"({HARD_MIN_PLAUSIBLE_BATTERY_TEMP_C:.1f}..{HARD_MAX_PLAUSIBLE_BATTERY_TEMP_C:.1f} C); failing closed.",
            )
        return True, None

    def is_unsafe(self, policy: SafetyPolicy) -> tuple[bool, str | None]:
        valid, reason = self.monitoring_valid()
        if not valid:
            return True, reason
        assert self.thermal_status is not None and self.battery_temp_celsius is not None
        if self.thermal_status >= policy.severe_thermal_status:
            return (
                True,
                f"Android thermal status reached {self.thermal_status} (>= severe threshold {policy.severe_thermal_status}).",
            )
        if self.battery_temp_celsius > policy.max_run_temp_c:
            return (
                True,
                f"Battery temperature reached {self.battery_temp_celsius:.1f} C (> unsafe limit {policy.max_run_temp_c:.1f} C).",
            )
        return False, None

    def exceeds_start_envelope(self, policy: SafetyPolicy) -> tuple[bool, str | None]:
        unsafe, reason = self.is_unsafe(policy)
        if unsafe:
            return True, reason
        assert self.thermal_status is not None and self.battery_temp_celsius is not None
        if self.thermal_status > 0:
            return (
                True,
                f"Thermal start status is {self.thermal_status} (protocol requires 0 / NONE before run start).",
            )
        if self.battery_temp_celsius > policy.max_start_temp_c:
            return (
                True,
                f"Start battery temperature {self.battery_temp_celsius:.1f} C exceeds {policy.max_start_temp_c:.1f} C cooldown limit.",
            )
        return False, None

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass
class ThermalHistory:
    """Accumulates thermal readings across an entire smoke or benchmark run."""

    samples: list[ThermalSnapshot] = field(default_factory=list)
    monitoring_failed: bool = False
    failure_reason: str | None = None

    def record(self, snapshot: ThermalSnapshot) -> None:
        self.samples.append(snapshot)
        valid, reason = snapshot.monitoring_valid()
        if not valid and not self.monitoring_failed:
            self.monitoring_failed = True
            self.failure_reason = reason

    @property
    def peak_temp_celsius(self) -> float | None:
        temps = [
            float(s.battery_temp_celsius)
            for s in self.samples
            if s.battery_temp_celsius is not None
            and not isinstance(s.battery_temp_celsius, bool)
            and math.isfinite(float(s.battery_temp_celsius))
            and HARD_MIN_PLAUSIBLE_BATTERY_TEMP_C <= s.battery_temp_celsius <= HARD_MAX_PLAUSIBLE_BATTERY_TEMP_C
        ]
        return max(temps) if temps else None

    @property
    def max_thermal_status(self) -> int | None:
        statuses = [s.thermal_status for s in self.samples if s.thermal_status is not None and 0 <= s.thermal_status <= 6]
        return max(statuses) if statuses else None

    def to_dict(self) -> dict[str, Any]:
        return {
            "sample_count": len(self.samples),
            "monitoring_valid": len(self.samples) > 0 and not self.monitoring_failed,
            "failure_reason": self.failure_reason,
            "peak_temp_celsius": self.peak_temp_celsius,
            "max_thermal_status": self.max_thermal_status,
            "samples": [s.to_dict() for s in self.samples],
        }


@dataclass(frozen=True)
class MeminfoSnapshot:
    """Parsed `adb shell dumpsys meminfo <pkg>` summary in MiB."""

    android_pss_mib: float | None
    native_heap_mib: float | None
    gpu_allocated_mib: float | None
    process_rss_mib: float | None
    captured_while_running: bool = False
    captured_pid: int | None = None

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class GfxinfoProbeResult:
    """Outcome of probing `adb shell dumpsys gfxinfo <pkg> framestats` on Vulkan."""

    supported: bool
    sample_rows: int
    reason: str
    captured_while_running: bool = False

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class ExitInfoResult:
    """Parsed `adb shell dumpsys activity exit-info <pkg>` stability counts scoped to a run."""

    crash_count: int | None
    anr_count: int | None
    native_crash_count: int | None
    verified: bool
    reason: str | None = None
    matched_pid: int | None = None
    matched_entries: int = 0
    unexpected_reasons: list[str] = field(default_factory=list)

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class SceneSetEvent:
    """Parsed `[mobile] perf: scene set (...)` marker emitted when PortMobile.Perf locks the scene."""

    map_size: str
    all_pawns_spawned: int
    colonists_spawned: int
    speed_text: str
    pid: int | None = None

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class PerfSample:
    """Single interval line emitted by Port17's PortMobile.Perf."""

    fps: float
    tps: float | None
    speed_text: str
    frame_p50_ms: float
    frame_p99_ms: float
    frame_max_ms: float
    main_cpu_pct: float
    main_core: int
    main_clock_mhz: str
    render_cpu_pct: float
    render_core: int
    render_clock_mhz: str
    process_cpu_pct: float
    gen0_count: int
    gen1_count: int
    gen2_count: int
    gc_pause_ms: float
    alloc_mib_per_s: float
    gen0_before_mib: float
    promoted_mib: float
    scene_count: int
    scene_elapsed_s: float
    applied_fps_cap: int | None = None
    applied_schedule_code: int | None = None
    pid: int | None = None

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)
