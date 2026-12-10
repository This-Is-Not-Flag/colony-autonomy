"""Typed models, safety policies, and external-storage path helpers for CA Device Lab."""

from __future__ import annotations

from dataclasses import asdict, dataclass, field
import os
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent.parent

DEFAULT_TEST_PACKAGE = "com.local.waylith.port.calab"
DEFAULT_TEST_LABEL = "Port17 CA Lab"
PROTECTED_PERSONAL_PACKAGES: frozenset[str] = frozenset({"com.local.waylith.port"})

# Thermal safety boundaries from DEVICE_LAB_SPECIFICATION.md and BENCHMARK_PROTOCOL.md
DEFAULT_MAX_START_TEMP_C = 34.0
DEFAULT_MAX_RUN_TEMP_C = 43.0
DEFAULT_SEVERE_THERMAL_STATUS = 3  # Android PowerManager.THERMAL_STATUS_SEVERE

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
    """Ensure the Android package ID is a valid, isolated side-by-side test package."""
    pkg = package_id.strip()
    if not pkg:
        raise ValueError("Test package ID must not be empty.")
    if pkg in PROTECTED_PERSONAL_PACKAGES:
        raise ValueError(
            f"Refused protected personal package '{pkg}'. "
            f"Use an isolated side-by-side test package such as '{DEFAULT_TEST_PACKAGE}'."
        )
    parts = pkg.split(".")
    if len(parts) < 3 or any(not p or not p[0].isalpha() or not all(c.isalnum() or c == "_" for c in p) for p in parts):
        raise ValueError(f"Invalid Android package identifier '{pkg}'.")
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
    def private_runs_dir(self) -> Path:
        return self.lab_home / "private"

    @property
    def public_reports_dir(self) -> Path:
        return self.lab_home / "public"

    def ensure_dirs(self) -> None:
        for path in (
            self.lab_home,
            self.keys_dir,
            self.staging_dir,
            self.private_runs_dir,
            self.public_reports_dir,
        ):
            path.mkdir(parents=True, exist_ok=True)


@dataclass(frozen=True)
class SafetyPolicy:
    """Non-negotiable operational safety policy for CA Device Lab."""

    test_package: str = DEFAULT_TEST_PACKAGE
    test_label: str = DEFAULT_TEST_LABEL
    max_start_temp_c: float = DEFAULT_MAX_START_TEMP_C
    max_run_temp_c: float = DEFAULT_MAX_RUN_TEMP_C
    severe_thermal_status: int = DEFAULT_SEVERE_THERMAL_STATUS
    command_timeout_s: float = DEFAULT_COMMAND_TIMEOUT_S
    authorize_device_writes: bool = False
    authorize_downloads: bool = False
    allow_local_dirty: bool = False

    def __post_init__(self) -> None:
        validate_test_package(self.test_package)
        if self.max_start_temp_c <= 0 or self.max_run_temp_c <= 0:
            raise ValueError("Thermal thresholds must be positive Celsius values.")
        if self.max_start_temp_c > self.max_run_temp_c:
            raise ValueError("max_start_temp_c cannot exceed max_run_temp_c.")
        if self.command_timeout_s <= 0:
            raise ValueError("command_timeout_s must be positive.")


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
    warnings: list[str] = field(default_factory=list)

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class ThermalSnapshot:
    """Point-in-time thermal and battery telemetry snapshot."""

    thermal_status: int | None
    battery_temp_celsius: float | None
    usb_powered: bool | None
    charge_counter_uah: int | None
    raw_status_text: str | None = None

    def is_unsafe(self, policy: SafetyPolicy) -> tuple[bool, str | None]:
        if self.thermal_status is not None and self.thermal_status >= policy.severe_thermal_status:
            return (
                True,
                f"Android thermal status reached {self.thermal_status} (>= severe threshold {policy.severe_thermal_status}).",
            )
        if self.battery_temp_celsius is not None and self.battery_temp_celsius > policy.max_run_temp_c:
            return (
                True,
                f"Battery temperature reached {self.battery_temp_celsius:.1f} C (> unsafe limit {policy.max_run_temp_c:.1f} C).",
            )
        return False, None

    def exceeds_start_envelope(self, policy: SafetyPolicy) -> tuple[bool, str | None]:
        unsafe, reason = self.is_unsafe(policy)
        if unsafe:
            return True, reason
        if self.thermal_status is not None and self.thermal_status > 0:
            return (
                True,
                f"Thermal start status is {self.thermal_status} (protocol requires 0 / NONE before run start).",
            )
        if self.battery_temp_celsius is not None and self.battery_temp_celsius > policy.max_start_temp_c:
            return (
                True,
                f"Start battery temperature {self.battery_temp_celsius:.1f} C exceeds {policy.max_start_temp_c:.1f} C cooldown limit.",
            )
        return False, None

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class MeminfoSnapshot:
    """Parsed `adb shell dumpsys meminfo <pkg>` summary in MiB."""

    android_pss_mib: float | None
    native_heap_mib: float | None
    gpu_allocated_mib: float | None
    process_rss_mib: float | None

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class GfxinfoProbeResult:
    """Outcome of probing `adb shell dumpsys gfxinfo <pkg> framestats` on Vulkan."""

    supported: bool
    sample_rows: int
    reason: str

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class ExitInfoResult:
    """Parsed `adb shell dumpsys activity exit-info <pkg>` stability counts."""

    crash_count: int | None
    anr_count: int | None
    native_crash_count: int | None
    verified: bool
    reason: str | None = None

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass(frozen=True)
class PerfSample:
    """Single 5-second interval line emitted by Port17's PortMobile.Perf."""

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

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)
