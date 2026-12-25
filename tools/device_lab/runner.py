"""Controlled smoke test, multi-repeat baseline benchmark orchestrator, and ownership-safe teardown."""

from __future__ import annotations

from collections.abc import Callable, Sequence
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import secrets
import tempfile
import time
from typing import Any

from .adb import RIMWORLD_DATA_REL, SafeAdbClient
from .agent_rpc import AgentSession
from .apk_verify import (
    load_trusted_build_manifest,
    normalize_sha256_digest,
    resolve_host_jdk_home,
    resolve_pinned_sdk_tools,
    verify_build_manifest_against_lock,
)
from .command_runner import CommandRunner, SubprocessRunner
from .integrity import load_port17_lock, sha256_file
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
    parse_applied_graphics_evidence,
    parse_loaded_save_names,
    parse_mods_config_xml,
    parse_perf_log_lines,
    parse_perf_timeline_events,
    parse_scene_set_events,
    parse_smoke_mod_markers,
    parse_startup_ms,
    parse_trusted_animal_count,
)
from .redactor import (
    build_baseline_benchmark_report,
    hash_bundle_directory,
    redact_text,
    validate_and_export_public_report,
)

BASELINE_POPULATION_TIERS: tuple[int, ...] = (3, 10, 30, 50, 100)
LAB_SAVE_NAME_RE = re.compile(r"^ca_lab_[a-z0-9_]{1,48}$")
HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
FATAL_STDERR_RE = re.compile(
    r"(Fatal error\.|Unhandled exception\.|Stack overflow\.|Scribe.*error|Could not load save)",
    re.IGNORECASE,
)

OFFICIAL_DLC_PACKAGE_IDS: dict[str, str] = {
    "Royalty": "ludeon.rimworld.royalty",
    "Ideology": "ludeon.rimworld.ideology",
    "Biotech": "ludeon.rimworld.biotech",
    "Anomaly": "ludeon.rimworld.anomaly",
    "Odyssey": "ludeon.rimworld.odyssey",
}
SMOKE_TEST_MOD_PACKAGE_ID = "thisisnotflag.colonyautonomy.smoketest"


class _RunAbortError(RuntimeError):
    """Internal control-flow exception raised on thermal abort, lost PID, collision, or I/O failure."""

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


def _verify_local_rws_xml_header(save_path: Path) -> None:
    """Verify a local `.rws` save fixture is a non-empty UTF-8 `<savegame>` XML file."""
    if not save_path.is_file() or save_path.is_symlink() or save_path.stat().st_size < 32:
        raise ValueError("Local .rws save fixture is missing, empty, or a symlink.")
    head = save_path.read_text(encoding="utf-8", errors="replace")[:512]
    if "<savegame>" not in head.lower():
        raise ValueError("Local .rws save fixture lacks a valid <savegame> XML root.")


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
    rimworld_version: str,
    active_dlcs: Sequence[str] = (),
    with_smoke_mod: bool = False,
) -> str:
    """Build deterministic isolated `ModsConfig.xml` using the verified imported RimWorld version."""
    clean_ver = rimworld_version.strip()
    if not clean_ver:
        raise ValueError("rimworld_version for ModsConfig.xml must not be empty.")
    mods = ["brrainz.harmony", "ludeon.rimworld"]
    for dlc in active_dlcs:
        pkg = OFFICIAL_DLC_PACKAGE_IDS.get(dlc)
        if not pkg:
            raise ValueError(f"Unsupported DLC identifier {dlc!r}.")
        if pkg not in mods:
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
        f"  <version>{clean_ver}</version>\n"
        "  <activeMods>\n"
        f"{items}\n"
        "  </activeMods>\n"
        f"  <knownExpansions>{known_block}</knownExpansions>\n"
        "</ModsConfigData>\n"
    )


def execute_cleanup_plan(
    actions: Sequence[tuple[str, Callable[[], Any]]],
) -> dict[str, Any]:
    """Attempt EVERY cleanup action in sequence even when earlier actions fail or raise."""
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


class OwnedDeviceMutationScope:
    """Tracks owned device file mutations, verifies pre-run absence vs backups, and restores safely.

    Ownership & safety invariants (`CA-002-R2` Finding #2):
    - Probes actual remote path state (`file` / `directory` / `absent`) before any write or removal;
      ADB/I/O failures raise immediately instead of pretending the target was absent.
    - Never overwrites or deletes pre-existing `.rws` saves (`allow_backup_overwrite=False`).
    - Pulls verified backups for pre-existing fixed-path config/switch/mod files once before first
      modification; restores them in reverse LIFO order during teardown; and **retains local backups
      on disk whenever a restore fails** so prior lab state is never lost.
    - Removes a remote file during teardown ONLY if this run actually created/registered it.
    """

    def __init__(
        self,
        adb: SafeAdbClient,
        *,
        serial: str,
        package_id: str,
        backups_dir: Path,
    ) -> None:
        self.adb = adb
        self.serial = serial
        self.package_id = validate_test_package(package_id)
        self.backups_dir = backups_dir
        self.base_remote = f"/sdcard/Android/data/{self.package_id}/files"
        self._recorded_by_remote: dict[str, tuple[str, Path | None]] = {}
        self._order: list[str] = []
        self._created_smoke_mod_dirs = False
        self.retained_backups: list[str] = []
        self.cleanup_errors: list[str] = []

    def _remote_full(self, rel_under_files: str) -> str:
        return f"{self.base_remote}/{rel_under_files}"

    def _backup_slug(self, rel_under_files: str) -> Path:
        safe_name = re.sub(r"[^A-Za-z0-9._-]+", "__", rel_under_files)
        self.backups_dir.mkdir(parents=True, exist_ok=True)
        return self.backups_dir / f"{safe_name}.bak"

    def ensure_stopped(
        self,
        *,
        timeout_s: float = 10.0,
        poll_interval_s: float = 0.2,
        clock_fn: Callable[[], float] = time.monotonic,
        sleep_fn: Callable[[float], None] = time.sleep,
    ) -> None:
        """Stop owned test process and verify both `am force-stop` exit code and PID termination."""
        res = self.adb.force_stop_test_app(self.serial, self.package_id)
        if res.returncode != 0 or getattr(res, "timed_out", False):
            raise _RunAbortError(
                f"Failed stopping {self.package_id} before device file staging (exit {res.returncode})."
            )
        deadline = clock_fn() + max(0.5, timeout_s)
        while True:
            live_pid = self.adb.read_pidof(self.serial, self.package_id)
            if live_pid is None:
                return
            now = clock_fn()
            if now >= deadline:
                raise _RunAbortError(
                    f"Process {self.package_id} (PID {live_pid}) remained alive after am force-stop."
                )
            sleep_fn(min(max(0.05, poll_interval_s), max(0.0, deadline - now)))

    def _ensure_prestate_recorded(
        self,
        rel_under_files: str,
        *,
        allow_backup_overwrite: bool,
    ) -> str:
        remote_path = self._remote_full(rel_under_files)
        if remote_path in self._recorded_by_remote:
            kind, _ = self._recorded_by_remote[remote_path]
            if kind == "restore" and not allow_backup_overwrite:
                raise _RunAbortError(f"Refused overwriting pre-existing lab artifact '{rel_under_files}'.")
            return remote_path

        try:
            state = self.adb.probe_remote_path_state(self.serial, remote_path, self.package_id)
        except Exception as exc:  # noqa: BLE001
            raise _RunAbortError(f"Failed probing remote state of '{rel_under_files}': {exc}") from exc

        if state == "directory":
            raise _RunAbortError(f"Expected file or absence at '{rel_under_files}', found directory.")

        if state == "file":
            if not allow_backup_overwrite:
                raise _RunAbortError(
                    f"Refused overwriting pre-existing lab artifact '{rel_under_files}'; collision avoided."
                )
            b_file = self._backup_slug(rel_under_files)
            pull_res = self.adb.pull_isolated_file(self.serial, remote_path, b_file, self.package_id)
            if pull_res.returncode != 0 or getattr(pull_res, "timed_out", False) or not b_file.is_file():
                b_file.unlink(missing_ok=True)
                raise _RunAbortError(
                    f"Failed backing up pre-existing '{rel_under_files}' (exit {pull_res.returncode}); aborting before mutation."
                )
            self._recorded_by_remote[remote_path] = ("restore", b_file)
            self._order.append(remote_path)
        else:
            # `absent` -> record removal ownership right before mutation
            self._recorded_by_remote[remote_path] = ("remove_created", None)
            self._order.append(remote_path)
        return remote_path

    def stage_local_file(
        self,
        rel_under_files: str,
        local_source: Path,
        *,
        allow_backup_overwrite: bool = True,
    ) -> str:
        remote_path = self._ensure_prestate_recorded(
            rel_under_files, allow_backup_overwrite=allow_backup_overwrite
        )
        if rel_under_files.startswith("game/Mods/ColonyAutonomy.SmokeTest/"):
            kind, _ = self._recorded_by_remote[remote_path]
            if kind == "remove_created":
                self._created_smoke_mod_dirs = True
        res = self.adb.push_isolated_file(self.serial, local_source, remote_path, self.package_id)
        if res.returncode != 0 or getattr(res, "timed_out", False):
            raise _RunAbortError(
                f"Failed staging '{rel_under_files}' (exit {res.returncode}): {res.stderr.strip()}"
            )
        return remote_path

    def stage_text_file(
        self,
        rel_under_files: str,
        content: str,
        *,
        scratch_dir: Path,
        local_name: str,
        allow_backup_overwrite: bool = True,
    ) -> str:
        local_file = scratch_dir / local_name
        local_file.write_text(content, encoding="utf-8")
        return self.stage_local_file(
            rel_under_files, local_file, allow_backup_overwrite=allow_backup_overwrite
        )

    def temporarily_absent_file(self, rel_under_files: str) -> None:
        """Ensure `rel_under_files` is absent during the run, backing up and restoring if it pre-existed."""
        remote_path = self._remote_full(rel_under_files)
        if remote_path not in self._recorded_by_remote:
            try:
                state = self.adb.probe_remote_path_state(self.serial, remote_path, self.package_id)
            except Exception as exc:  # noqa: BLE001
                raise _RunAbortError(f"Failed probing remote state of '{rel_under_files}': {exc}") from exc
            if state == "absent":
                return
            if state == "directory":
                raise _RunAbortError(f"Expected file or absence at '{rel_under_files}', found directory.")
            b_file = self._backup_slug(rel_under_files)
            pull_res = self.adb.pull_isolated_file(self.serial, remote_path, b_file, self.package_id)
            if pull_res.returncode != 0 or getattr(pull_res, "timed_out", False) or not b_file.is_file():
                b_file.unlink(missing_ok=True)
                raise _RunAbortError(
                    f"Failed backing up pre-existing '{rel_under_files}' before temporary removal (exit {pull_res.returncode})."
                )
            self._recorded_by_remote[remote_path] = ("restore", b_file)
            self._order.append(remote_path)

        rm_res = self.adb.remove_isolated_file(self.serial, remote_path, self.package_id)
        if rm_res.returncode != 0 or getattr(rm_res, "timed_out", False):
            raise _RunAbortError(
                f"Failed temporarily removing '{rel_under_files}' (exit {rm_res.returncode})."
            )

    def reserve_new_runtime_file(self, rel_under_files: str) -> str:
        """Verify `rel_under_files` does not pre-exist and register it for owned post-run deletion."""
        return self._ensure_prestate_recorded(rel_under_files, allow_backup_overwrite=False)

    def teardown(self, *, agent_session: AgentSession | None = None) -> dict[str, Any]:
        """Stop owned process and restore/remove every owned mutation independently."""
        actions: list[tuple[str, Callable[[], Any]]] = [
            (f"force_stop:{self.package_id}", lambda: self.adb.force_stop_test_app(self.serial, self.package_id)),
        ]
        if agent_session is not None:
            actions.append(
                ("close_agent_session", lambda: (agent_session.close(), list(agent_session.cleanup_errors))[1])
            )

        for remote_path in reversed(self._order):
            kind, backup_file = self._recorded_by_remote[remote_path]
            if kind == "restore" and backup_file is not None:

                def _restore_one(rp: str = remote_path, bf: Path = backup_file) -> list[str]:
                    if not bf.is_file():
                        return [f"missing local backup file {bf.name} for {rp}"]
                    try:
                        res = self.adb.push_isolated_file(self.serial, bf, rp, self.package_id)
                    except BaseException as exc:  # noqa: BLE001
                        self.retained_backups.append(str(bf))
                        return [f"restore failed ({exc}); backup retained at {bf.name}"]
                    if getattr(res, "timed_out", False) or res.returncode != 0:
                        self.retained_backups.append(str(bf))
                        return [f"restore exit {res.returncode}; backup retained at {bf.name}"]
                    bf.unlink(missing_ok=True)
                    return []

                actions.append((f"restore:{remote_path}", _restore_one))
            else:

                def _remove_created(rp: str = remote_path) -> Any:
                    st = self.adb.probe_remote_path_state(self.serial, rp, self.package_id)
                    if st == "absent":
                        return None
                    return self.adb.remove_isolated_file(self.serial, rp, self.package_id)

                actions.append((f"remove_created:{remote_path}", _remove_created))

        if self._created_smoke_mod_dirs:
            actions.append(
                ("rmdir:smoke_mod_dirs", lambda: self.adb.remove_owned_smoke_mod_dirs(self.serial, self.package_id))
            )

        res = execute_cleanup_plan(actions)
        if agent_session is not None and agent_session.retained_backups:
            self.retained_backups.extend(agent_session.retained_backups)
        self.cleanup_errors.extend(res["errors"])
        return {
            "ok": res["ok"],
            "completed": res["completed"],
            "errors": list(self.cleanup_errors),
            "retained_backups": list(self.retained_backups),
        }


def cleanup_temporary_device_state(
    adb: SafeAdbClient | None,
    *,
    serial: str | None,
    policy: SafetyPolicy,
    local_port: int = 18765,
    dry_run: bool = False,
) -> dict[str, Any]:
    """Safely stop owned lab process and remove ephemeral IPC switch files + owned ADB forwards."""
    safe_pkg = validate_test_package(policy.test_package)
    remote_files = [
        f"/sdcard/Android/data/{safe_pkg}/files/game/agent.txt",
        f"/sdcard/Android/data/{safe_pkg}/files/game/agentcmd.txt",
        f"/sdcard/Android/data/{safe_pkg}/files/game/perftest.txt",
        f"/sdcard/Android/data/{safe_pkg}/files/game/perfcmd.txt",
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

    selection = adb.select_device(serial, require_explicit_serial=True)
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

        def _rm_if_file(r: str = remote) -> Any:
            st = adb.probe_remote_path_state(target_serial, r, safe_pkg)
            if st == "absent":
                return None
            return adb.remove_isolated_file(target_serial, r, safe_pkg)

        actions.append((f"remove:{remote}", _rm_if_file))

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


def _poll_verified_exit_info(
    adb: SafeAdbClient,
    *,
    serial: str,
    package_id: str,
    target_pid: int,
    since_timestamp: str,
    timeout_s: float = 5.0,
    poll_interval_s: float = 0.25,
    clock_fn: Callable[[], float] = time.monotonic,
    sleep_fn: Callable[[float], None] = time.sleep,
) -> ExitInfoResult:
    """Boundedly poll `dumpsys activity exit-info` for the current run's intentional shutdown record."""
    deadline = clock_fn() + max(0.2, timeout_s)
    last_res = ExitInfoResult(None, None, None, verified=False, reason="exit-info poll not executed.")
    while True:
        last_res = adb.read_exit_info(
            serial,
            package_id,
            target_pid=target_pid,
            since_timestamp=since_timestamp,
        )
        if last_res.verified or last_res.unexpected_reasons or (last_res.crash_count or 0) > 0 or (last_res.anr_count or 0) > 0:
            return last_res
        now = clock_fn()
        if now >= deadline:
            return last_res
        sleep_fn(min(max(0.05, poll_interval_s), max(0.0, deadline - now)))


def _resolve_verified_ca_commit(
    repo_root: Path,
    runner: CommandRunner | None = None,
) -> dict[str, Any]:
    """Capture exact 40-hex `ca_commit` and clean working-tree flag from the local Git repository."""
    cmd_runner = runner or SubprocessRunner()
    head_res = cmd_runner.run(["git", "-C", str(repo_root), "rev-parse", "HEAD"], timeout=10.0)
    stat_res = cmd_runner.run(["git", "-C", str(repo_root), "status", "--porcelain"], timeout=10.0)
    sha = head_res.stdout.strip() if head_res.returncode == 0 else ""
    valid_sha = sha if HEX40_RE.fullmatch(sha) else None
    clean = bool(stat_res.returncode == 0 and not stat_res.stdout.strip() and valid_sha is not None)
    return {
        "ca_commit": valid_sha,
        "worktree_clean": clean,
    }


def _verify_smoke_timeline_sequence(
    timeline: list[dict[str, Any]],
    *,
    expected_seed_save: str,
    expected_rt_save: str,
) -> tuple[bool, str | None]:
    """Verify exact ordered `load(seed) -> scene_set -> menu -> load(rt) -> scene_set` smoke sequence."""
    stages = [
        ("load", expected_seed_save),
        ("scene_set", None),
        ("menu", None),
        ("load", expected_rt_save),
        ("scene_set", None),
    ]
    stage_idx = 0
    matched_scenes: list[dict[str, Any]] = []
    for ev in timeline:
        target_kind, target_save = stages[stage_idx]
        if ev["kind"] == target_kind:
            if target_save is not None and ev.get("save") != target_save:
                continue
            if target_kind == "scene_set":
                matched_scenes.append(ev["scene"])
            stage_idx += 1
            if stage_idx == len(stages):
                break

    if stage_idx < len(stages):
        missing_kind, missing_save = stages[stage_idx]
        detail = f"{missing_kind}({missing_save})" if missing_save else missing_kind
        return False, f"PID-scoped Perf timeline did not complete round-trip stage '{detail}' (timeline={timeline})."

    s1, s2 = matched_scenes[0], matched_scenes[1]
    for key in ("map_size", "all_pawns_spawned", "colonists_spawned"):
        if s1.get(key) != s2.get(key):
            return (
                False,
                f"Round-trip reload scene '{key}' ({s2.get(key)!r}) disagreed with seed scene ({s1.get(key)!r}).",
            )
    return True, None


def run_smoke_workflow(
    adb: SafeAdbClient | None,
    *,
    lab_paths: LabPaths,
    policy: SafetyPolicy,
    serial: str | None = None,
    apk_path: Path | None = None,
    expected_apk_sha256: str | None = None,
    trusted_signing_cert_sha256: str | None = None,
    apksigner_binary: Path | None = None,
    aapt2_binary: Path | None = None,
    with_smoke_mod: bool = False,
    seed_save_file: Path | None = None,
    seed_save_name: str | None = None,
    save_roundtrip_name: str | None = None,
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
    run_nonce = secrets.token_hex(4)
    safe_rt_save = (
        validate_lab_save_name(save_roundtrip_name)
        if save_roundtrip_name is not None
        else f"ca_lab_smk_{run_nonce}_rt"
    )
    active_seed_name = (
        validate_lab_save_name(seed_save_name)
        if (seed_save_file is None and seed_save_name is not None)
        else f"ca_lab_smk_{run_nonce}_seed"
    )
    assert_outside_repo(lab_paths.lab_home, repo_root)
    lock = load_port17_lock(repo_root)
    expected_rw_full = str(
        lock.get("supported_rimworld_versions", {}).get("official_release_revision", "1.7.5028 rev893")
    ).strip()

    substeps: dict[str, dict[str, Any]] = {
        "device_and_thermal_preflight": {"status": "NOT_TESTED", "detail": None},
        "apk_verification_and_install": {"status": "NOT_TESTED", "detail": None},
        "imported_game_setup_gate": {"status": "NOT_TESTED", "detail": None},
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
        "select_explicit_serial_and_validate_physical_arm64_device",
        "verify_thermal_start_envelope_fail_closed",
        "cryptographically_verify_and_install_apk_then_verify_installed_apk"
        if apk_path
        else "cryptographically_verify_installed_lab_apk_via_apksigner_and_aapt2",
        "verify_on_device_portsetup_imported_game_gate_before_any_config_write",
        "backup_existing_files_and_stage_isolated_modsconfig",
        "provision_prelaunch_agent_txt_perftest_txt_and_owned_adb_forward",
        "launch_and_verify_main_menu_entry_with_fresh_timestamp_anchor",
        "load_seed_save_write_unique_roundtrip_save_return_to_menu_and_reload_verifying_map_identity",
        "capture_pid_scoped_logs_stderr_and_applied_modsconfig_while_running",
        "stop_owned_process_restore_or_remove_owned_files_and_poll_current_run_exit_info",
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
    elif seed_save_file is not None:
        try:
            _verify_local_rws_xml_header(seed_save_file)
        except ValueError as exc:
            missing_local_prerequisites.append(str(exc))

    if dry_run:
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "test_package": safe_pkg,
            "expected_rimworld_version_full": expected_rw_full,
            "with_smoke_mod": with_smoke_mod,
            "save_roundtrip_name": safe_rt_save if save_roundtrip_name else "ca_lab_smk_<run_nonce>_rt",
            "authorize_device_writes": policy.authorize_device_writes,
            "planned_stages": planned_stages,
            "substeps": substeps,
            "missing_local_prerequisites": missing_local_prerequisites,
            "blockers": [] if (policy.authorize_device_writes and not missing_local_prerequisites and bool(serial)) else (
                missing_local_prerequisites
                + (
                    []
                    if (policy.authorize_device_writes and bool(serial))
                    else ["Live device execution requires explicit --serial, --authorize-device-writes, verified PortSetup game import, and a physical ARM64 Android device."]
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

    selection = adb.select_device(serial, require_explicit_serial=True)
    if not selection["ok"]:
        substeps["device_and_thermal_preflight"] = {"status": selection["status"], "detail": selection["reason"]}
        return {
            "ok": False,
            "dry_run": False,
            "status": selection["status"],
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": missing_local_prerequisites,
            "blockers": [selection["reason"]],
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
                "detail": "Valid isolated lab seed save not supplied.",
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

    sdk_tools = resolve_pinned_sdk_tools(lab_paths.deps_dir)
    eff_apksigner = apksigner_binary or sdk_tools["apksigner"]
    eff_aapt2 = aapt2_binary or sdk_tools["aapt2"]
    eff_jdk_home = sdk_tools["jdk_home"] or resolve_host_jdk_home(lab_paths.deps_dir)
    if eff_apksigner is None or not eff_apksigner.is_file() or eff_aapt2 is None or not eff_aapt2.is_file():
        detail = "Pinned Android SDK build-tools 34.0.0 binaries (apksigner and aapt2) are required for live APK verification."
        substeps["apk_verification_and_install"] = {"status": "LOCAL_REQUIRED", "detail": detail}
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": [detail],
            "blockers": [detail],
        }

    default_manifest = lab_paths.build_manifest_path(safe_pkg)
    if not default_manifest.is_file() or default_manifest.is_symlink():
        detail = (
            f"Verified local build manifest ({default_manifest.name}) is missing; "
            "official live smoke/baseline runs require a keystore-bound build manifest matching upstream/port17.lock.json."
        )
        substeps["apk_verification_and_install"] = {"status": "BLOCKED", "detail": detail}
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": [],
            "blockers": [detail],
        }
    try:
        loaded_manifest = load_trusted_build_manifest(default_manifest)
    except (FileNotFoundError, ValueError) as exc:
        detail = f"Invalid build manifest: {exc}"
        substeps["apk_verification_and_install"] = {"status": "BLOCKED", "detail": detail}
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": [],
            "blockers": [detail],
        }
    manifest_lock_ok, manifest_lock_errors = verify_build_manifest_against_lock(
        loaded_manifest, lock, expected_package_id=safe_pkg
    )
    if not manifest_lock_ok:
        detail = "; ".join(manifest_lock_errors)
        substeps["apk_verification_and_install"] = {"status": "BLOCKED", "detail": detail}
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": [],
            "blockers": manifest_lock_errors,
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

    manifest_arg = default_manifest

    if apk_path is not None:
        if not apk_path.is_file():
            detail = "Specified isolated test APK file does not exist locally."
            substeps["apk_verification_and_install"] = {"status": "LOCAL_REQUIRED", "detail": detail}
            return {
                "ok": False,
                "dry_run": False,
                "status": "LOCAL_REQUIRED",
                "test_package": safe_pkg,
                "substeps": substeps,
                "missing_local_prerequisites": [detail],
                "blockers": [detail],
            }
        try:
            inst = adb.install_test_apk(
                target_serial,
                apk_path,
                safe_pkg,
                build_manifest_path=manifest_arg,
                expected_apk_sha256=expected_apk_sha256,
                trusted_signing_cert_sha256=trusted_signing_cert_sha256,
                apksigner_binary=eff_apksigner,
                aapt2_binary=eff_aapt2,
                jdk_home=eff_jdk_home,
                require_apksigner=True,
                require_aapt2=True,
                require_port_setup_asset=True,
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

    # Read-only verify the ACTUALLY INSTALLED monolithic on-device APK against the verified build manifest
    try:
        installed_apk_info = adb.verify_installed_lab_apk(
            target_serial,
            safe_pkg,
            build_manifest_path=manifest_arg,
            expected_apk_sha256=expected_apk_sha256,
            trusted_signing_cert_sha256=trusted_signing_cert_sha256,
            apksigner_binary=eff_apksigner,
            aapt2_binary=eff_aapt2,
            jdk_home=eff_jdk_home,
            require_apksigner=True,
            require_aapt2=True,
            require_port_setup_asset=True,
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
    substeps["apk_verification_and_install"] = {
        "status": "LOCAL_VERIFIED",
        "detail": f"Cryptographically verified installed on-device APK ({installed_apk_info['apk_sha256']}).",
    }

    # Read-only verify on-device PortSetup game import gate (including APK assets/version.txt rules hash) BEFORE any writes
    try:
        setup_check = adb.verify_imported_game_setup(
            target_serial,
            safe_pkg,
            expected_rimworld_version_full=expected_rw_full,
            expected_port_setup_rules_hash=installed_apk_info["port_setup_rules_hash"],
            require_expected_rules_hash=True,
        )
    except (PermissionError, RuntimeError, ValueError) as exc:
        substeps["imported_game_setup_gate"] = {"status": "BLOCKED", "detail": str(exc)}
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": [],
            "blockers": [str(exc)],
        }
    if not setup_check["ok"]:
        substeps["imported_game_setup_gate"] = {
            "status": setup_check["status"],
            "detail": "; ".join(setup_check["blockers"]),
        }
        return {
            "ok": False,
            "dry_run": False,
            "status": setup_check["status"],
            "test_package": safe_pkg,
            "substeps": substeps,
            "missing_local_prerequisites": setup_check["blockers"],
            "blockers": setup_check["blockers"],
        }

    imported_rw_full = str(setup_check["imported_rimworld_version_full"])
    imported_rw_build = str(setup_check["imported_rimworld_build"])
    substeps["imported_game_setup_gate"] = {
        "status": "LOCAL_VERIFIED",
        "detail": f"Verified on-device PortSetup import of RimWorld '{imported_rw_full}'.",
    }

    lab_paths.ensure_dirs()
    run_id = f"smoke-{'mod' if with_smoke_mod else 'stock'}-{datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ')}-{run_nonce}"
    private_dir = lab_paths.private_runs_dir / run_id
    backups_dir = private_dir / "backups"
    private_dir.mkdir(parents=True, exist_ok=True)

    rel_modsconfig = f"{RIMWORLD_DATA_REL}/Config/ModsConfig.xml"
    rel_perftest = "game/perftest.txt"
    rel_perfcmd = "game/perfcmd.txt"
    rel_mod_about = "game/Mods/ColonyAutonomy.SmokeTest/About/About.xml"
    rel_mod_dll = "game/Mods/ColonyAutonomy.SmokeTest/1.7/Assemblies/ColonyAutonomy.SmokeTest.dll"
    rel_seed_save = f"{RIMWORLD_DATA_REL}/Saves/{active_seed_name}.rws"
    rel_rt_save = f"{RIMWORLD_DATA_REL}/Saves/{safe_rt_save}.rws"
    remote_modsconfig = f"/sdcard/Android/data/{safe_pkg}/files/{rel_modsconfig}"
    remote_rt_save = f"/sdcard/Android/data/{safe_pkg}/files/{rel_rt_save}"
    remote_stderr = f"/sdcard/Android/data/{safe_pkg}/files/logs/stderr.txt"

    scope = OwnedDeviceMutationScope(
        adb,
        serial=target_serial,
        package_id=safe_pkg,
        backups_dir=backups_dir,
    )
    agent_session = AgentSession(
        adb,
        serial=target_serial,
        package_id=safe_pkg,
        local_port=local_port,
        remote_port=local_port,
        backups_dir=backups_dir,
    )

    run_pid: int | None = None
    pre_launch_ts: str | None = None
    raw_log = ""
    stderr_text = ""
    stderr_pulled = False
    applied_mods_verified = False
    save_write_ms: float | None = None
    save_load_ms: float | None = None
    roundtrip_save_sha256: str | None = None
    aborted_reason: str | None = None
    aborted_for_thermal = False
    cancelled = False
    cleanup_errors: list[str] = []
    blockers: list[str] = []

    try:
        with tempfile.TemporaryDirectory(prefix="ca_smoke_") as scratch_str:
            scratch = Path(scratch_str)
            scope.ensure_stopped(poll_interval_s=min(0.2, poll_interval_s), clock_fn=clock_fn, sleep_fn=sleep_fn)

            pre_launch_ts = adb.read_device_logcat_time(target_serial)
            if pre_launch_ts is None:
                raise _RunAbortError(
                    "Failed to obtain verified Android device timestamp anchor (`adb shell date`); "
                    "refusing to fall back to historical unscoped PID logs."
                )

            # Verify pre-existing on-device seed save (without taking delete ownership) OR stage local seed save uniquely
            if seed_save_file is not None:
                scope.stage_local_file(rel_seed_save, seed_save_file, allow_backup_overwrite=False)
            else:
                seed_state = adb.probe_remote_path_state(
                    target_serial,
                    f"/sdcard/Android/data/{safe_pkg}/files/{rel_seed_save}",
                    safe_pkg,
                )
                if seed_state != "file":
                    raise _RunAbortError(
                        f"Requested on-device seed save '{active_seed_name}.rws' does not exist in isolated lab storage."
                    )

            # Ensure round-trip output save name cannot collide with or delete any pre-existing lab save
            scope.reserve_new_runtime_file(rel_rt_save)

            if with_smoke_mod:
                scope.stage_local_file(rel_mod_about, staged_mod_about, allow_backup_overwrite=True)
                scope.stage_local_file(rel_mod_dll, staged_mod_dll, allow_backup_overwrite=True)
                mc_xml = build_isolated_mods_config_xml(rimworld_version=imported_rw_full, with_smoke_mod=True)
            else:
                scope.temporarily_absent_file(rel_mod_about)
                scope.temporarily_absent_file(rel_mod_dll)
                mc_xml = build_isolated_mods_config_xml(rimworld_version=imported_rw_full, with_smoke_mod=False)

            scope.stage_text_file(
                rel_modsconfig,
                mc_xml,
                scratch_dir=scratch,
                local_name="ModsConfig.xml",
                allow_backup_overwrite=True,
            )

            scope.temporarily_absent_file(rel_perfcmd)
            perftest_cfg = format_perftest_config(
                save_name=None, speed=None, camera_size=None, interval_seconds=1.0
            )
            scope.stage_text_file(
                rel_perftest,
                perftest_cfg,
                scratch_dir=scratch,
                local_name="perftest.txt",
                allow_backup_overwrite=True,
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

            # Verify live applied ModsConfig.xml on device after game initialization
            live_mc_path = scratch / "live_ModsConfig.xml"
            pull_live_mc = adb.pull_isolated_file(target_serial, remote_modsconfig, live_mc_path, safe_pkg)
            if pull_live_mc.returncode != 0 or not live_mc_path.is_file():
                substeps["mod_configuration"] = {
                    "status": "BLOCKED",
                    "detail": "Failed pulling live ModsConfig.xml to verify applied mod list.",
                }
                raise _RunAbortError("Could not verify applied on-device ModsConfig.xml.")
            parsed_mc = parse_mods_config_xml(live_mc_path.read_text(encoding="utf-8", errors="replace"))
            expected_non_core = [SMOKE_TEST_MOD_PACKAGE_ID] if with_smoke_mod else []
            if not parsed_mc["valid"] or parsed_mc["non_core_mods"] != expected_non_core or parsed_mc["active_dlcs"] != []:
                substeps["mod_configuration"] = {
                    "status": "BLOCKED",
                    "detail": f"Applied ModsConfig.xml mismatch: {parsed_mc}",
                }
                raise _RunAbortError(f"Applied ModsConfig.xml did not match requested smoke configuration: {parsed_mc}")
            applied_mods_verified = True
            substeps["mod_configuration"] = {
                "status": "LOCAL_VERIFIED",
                "detail": f"Verified applied ModsConfig.xml ({imported_rw_full}, non_core_mods={expected_non_core}).",
            }

            substeps["startup_and_main_menu"] = {
                "status": "LOCAL_VERIFIED",
                "detail": "Reached ProgramState.Entry with loopback Agent RPC responsive.",
            }

            # 2. Load isolated seed save -> Playing -> Pause -> Capture exact map identity -> Save round-trip
            scope.stage_text_file(
                rel_perfcmd,
                f"load={active_seed_name}\n# seed\n",
                scratch_dir=scratch,
                local_name="perfcmd_seed.txt",
                allow_backup_overwrite=True,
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

            pause_resp = client.set_speed("paused")
            if not pause_resp.get("ok"):
                raise _RunAbortError(f"Failed pausing simulation before save write: {pause_resp}")
            state_at_save = client.state()
            if not state_at_save.get("ok") or not isinstance(state_at_save.get("map"), dict):
                raise _RunAbortError("Failed querying exact game/map state before save write.")
            map_at_save = state_at_save["map"]
            ticks_at_save = state_at_save.get("ticks")

            t_save_0 = clock_fn()
            save_resp = client.save_game(safe_rt_save)
            save_write_ms = round((clock_fn() - t_save_0) * 1000.0, 2)
            if not save_resp.get("ok") or save_resp.get("saved") != safe_rt_save:
                substeps["save_load_roundtrip"] = {"status": "BLOCKED", "detail": "Agent save command failed."}
                raise _RunAbortError(f"Save write failed: {save_resp}")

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
                pulled_rt.unlink(missing_ok=True)
                substeps["save_load_roundtrip"] = {
                    "status": "BLOCKED",
                    "detail": "Written round-trip .rws file lacked <savegame> XML root.",
                }
                raise _RunAbortError("Round-trip .rws save failed XML header check.")
            roundtrip_save_sha256 = f"sha256:{sha256_file(pulled_rt)}"
            pulled_rt.unlink(missing_ok=True)

            # Return to Main Menu before reloading to prove full deserialization round-trip
            scope.stage_text_file(
                rel_perfcmd,
                "menu=1\n# return_menu\n",
                scratch_dir=scratch,
                local_name="perfcmd_menu.txt",
                allow_backup_overwrite=True,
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
            scope.stage_text_file(
                rel_perfcmd,
                f"load={safe_rt_save}\n# reload_rt\n",
                scratch_dir=scratch,
                local_name="perfcmd_reload.txt",
                allow_backup_overwrite=True,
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
            reloaded_state = playing_reloaded.get("state", {}) if playing_reloaded["ok"] else {}
            map_after = reloaded_state.get("map")
            ticks_after = reloaded_state.get("ticks")

            map_identity_ok = (
                playing_reloaded["ok"]
                and isinstance(map_after, dict)
                and map_after.get("sizeX") == map_at_save.get("sizeX")
                and map_after.get("sizeZ") == map_at_save.get("sizeZ")
                and map_after.get("index") == map_at_save.get("index")
                and map_after.get("label") == map_at_save.get("label")
                and map_after.get("date") == map_at_save.get("date")
            )
            ticks_identity_ok = (
                isinstance(ticks_at_save, int)
                and isinstance(ticks_after, int)
                and abs(ticks_after - ticks_at_save) <= 60
            )
            if not map_identity_ok or not ticks_identity_ok:
                substeps["save_load_roundtrip"] = {
                    "status": "BLOCKED",
                    "detail": (
                        f"Reloaded map/tick state did not match saved map identity "
                        f"(before_map={map_at_save}, after_map={map_after}, ticks_before={ticks_at_save}, ticks_after={ticks_after})."
                    ),
                }
                raise _RunAbortError("Round-trip save reload map/tick identity mismatch.")

            # Wait briefly if needed until Perf logs the second `scene set` after reload
            tl_deadline = clock_fn() + min(15.0, load_timeout_s)
            timeline_ok = False
            timeline_err: str | None = None
            while True:
                _health_check()
                raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
                tl = parse_perf_timeline_events(raw_log, expected_pid=run_pid)
                timeline_ok, timeline_err = _verify_smoke_timeline_sequence(
                    tl,
                    expected_seed_save=active_seed_name,
                    expected_rt_save=safe_rt_save,
                )
                if timeline_ok or clock_fn() >= tl_deadline:
                    break
                sleep_fn(min(max(0.05, poll_interval_s), 1.0))

            if not timeline_ok:
                substeps["save_load_roundtrip"] = {
                    "status": "BLOCKED",
                    "detail": timeline_err or "Round-trip Perf load/scene markers missing.",
                }
                raise _RunAbortError(timeline_err or "Round-trip Perf load/scene markers missing.")

            substeps["save_load_roundtrip"] = {
                "status": "LOCAL_VERIFIED",
                "detail": f"Verified save write ({save_write_ms} ms) and exact map/timeline reload ({save_load_ms} ms) of {safe_rt_save}.",
            }

            # Capture PID-scoped logs and positive stderr evidence while process is still alive
            raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
            stderr_local = private_dir / "stderr_raw.txt"
            pull_err = adb.pull_isolated_file(target_serial, remote_stderr, stderr_local, safe_pkg)
            if pull_err.returncode == 0 and stderr_local.is_file():
                stderr_pulled = True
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
        if run_pid is not None and pre_launch_ts is not None and not raw_log:
            try:
                raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
            except Exception:  # noqa: BLE001
                pass

        teardown_res = scope.teardown(agent_session=agent_session)
        cleanup_errors.extend(teardown_res["errors"])
        substeps["cleanup_teardown"] = {
            "status": "LOCAL_VERIFIED" if teardown_res["ok"] else "BLOCKED",
            "detail": (
                "All owned temporary lab files/forwards cleaned and backups restored."
                if teardown_res["ok"]
                else "; ".join(cleanup_errors)
            ),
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

    if run_pid is not None and pre_launch_ts is not None:
        exit_info = _poll_verified_exit_info(
            adb,
            serial=target_serial,
            package_id=safe_pkg,
            target_pid=run_pid,
            since_timestamp=pre_launch_ts,
            poll_interval_s=min(0.25, poll_interval_s),
            clock_fn=clock_fn,
            sleep_fn=sleep_fn,
        )
    else:
        exit_info = ExitInfoResult(None, None, None, verified=False, reason="Process did not start with verified timestamp.")

    startup_ms = parse_startup_ms(raw_log, expected_pid=run_pid) if run_pid is not None else None
    smoke_mod_info = parse_smoke_mod_markers(raw_log, expected_pid=run_pid) if run_pid is not None else {
        "mod_loaded": False,
        "game_finalize_init_observed": False,
        "game_finalize_init_count": 0,
        "rimworld_version": None,
    }

    if startup_ms is None and substeps["startup_and_main_menu"]["status"] == "LOCAL_VERIFIED":
        substeps["startup_and_main_menu"] = {
            "status": "BLOCKED",
            "detail": "Main menu startup marker '[mobile] main menu ... s' was missing from fresh PID-scoped logcat.",
        }
        blockers.append("Missing PID-scoped main-menu startup timing log.")

    if with_smoke_mod:
        rw_marker_ver = str(smoke_mod_info.get("rimworld_version") or "")
        ver_matches = bool(rw_marker_ver and (rw_marker_ver == imported_rw_full or rw_marker_ver.startswith(imported_rw_build)))
        if (
            smoke_mod_info["mod_loaded"]
            and smoke_mod_info["game_finalize_init_observed"]
            and smoke_mod_info["game_finalize_init_count"] >= 2
            and ver_matches
        ):
            substeps["smoke_mod_markers"] = {
                "status": "LOCAL_VERIFIED",
                "detail": "Observed [CA-SmokeTest] load (matching RimWorld build) and GameComponent.FinalizeInit across initial load and reload.",
            }
        else:
            substeps["smoke_mod_markers"] = {
                "status": "BLOCKED",
                "detail": f"Incomplete or version-mismatched [CA-SmokeTest] markers in PID {run_pid}: {smoke_mod_info}",
            }
            blockers.append("ColonyAutonomy.SmokeTest load/FinalizeInit/version markers were not verified in this run's PID.")
    else:
        if smoke_mod_info["mod_loaded"] or smoke_mod_info["game_finalize_init_observed"]:
            substeps["smoke_mod_markers"] = {
                "status": "BLOCKED",
                "detail": "Stock baseline run unexpectedly contained [CA-SmokeTest] markers.",
            }
            blockers.append("Stock baseline run was contaminated by smoke mod markers.")

    has_positive_process_logs = bool(run_pid is not None and raw_log.strip() and stderr_pulled)
    has_fatal_stderr = bool(FATAL_STDERR_RE.search(stderr_text)) or bool(FATAL_STDERR_RE.search(raw_log))
    if not has_positive_process_logs:
        substeps["clean_shutdown_and_stability"] = {
            "status": "NOT_TESTED" if run_pid is None else "BLOCKED",
            "detail": "Positive process logcat and logs/stderr.txt evidence could not be captured while process was live.",
        }
        blockers.append("Missing positive process logcat or logs/stderr.txt capture.")
    elif (
        exit_info.verified
        and exit_info.crash_count == 0
        and exit_info.anr_count == 0
        and not has_fatal_stderr
    ):
        substeps["clean_shutdown_and_stability"] = {
            "status": "LOCAL_VERIFIED",
            "detail": f"Verified 0 crashes, 0 ANRs, and clean stderr for current-run PID {run_pid}.",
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
        "apk_verification_and_install",
        "imported_game_setup_gate",
        "mod_configuration",
        "startup_and_main_menu",
        "save_load_roundtrip",
        "clean_shutdown_and_stability",
        "cleanup_teardown",
    ]
    if with_smoke_mod:
        required_substep_keys.append("smoke_mod_markers")

    all_substeps_ok = all(substeps[k]["status"] == "LOCAL_VERIFIED" for k in required_substep_keys)
    any_substep_blocked = any(v["status"] == "BLOCKED" for v in substeps.values())
    overall_ok = (
        all_substeps_ok
        and applied_mods_verified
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
        "installed_apk_sha256": installed_apk_info["apk_sha256"],
        "installed_signing_cert_sha256": installed_apk_info["signing_cert_sha256"],
        "imported_rimworld_version_full": imported_rw_full,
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
        "retained_backups": scope.retained_backups,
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
    active_dlcs: Sequence[str] = (),
    repeats: int = 3,
    warmup_seconds: float = 30.0,
    measurement_seconds: float = 120.0,
    simulation_speed: str = "3x",
    target_fps_cap: int = 60,
    port17_schedule_mode: str = "default",
    camera_size: float = 24.0,
    cooldown_timeout_s: float = 600.0,
    launch_timeout_s: float = 30.0,
    scene_ready_timeout_s: float = 180.0,
    poll_interval_s: float | None = None,
    expected_apk_sha256: str | None = None,
    trusted_signing_cert_sha256: str | None = None,
    apksigner_binary: Path | None = None,
    aapt2_binary: Path | None = None,
    serial: str | None = None,
    dry_run: bool = False,
    repo_root: Path = REPO_ROOT,
    clock_fn: Callable[[], float] = time.monotonic,
    sleep_fn: Callable[[float], None] = time.sleep,
) -> dict[str, Any]:
    """Execute or dry-run a multi-repeat controlled physical Android baseline with verified workload & APK binding."""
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

    safe_requested_save = validate_lab_save_name(save_name)
    run_nonce = secrets.token_hex(4)
    active_save_name = (
        f"ca_lab_bmk_{run_nonce}_t{population_tier}"
        if save_file is not None
        else safe_requested_save
    )
    speed_num = {"paused": 0, "1x": 1, "2x": 2, "3x": 3, "4x": 4}[simulation_speed]
    perftest_text = format_perftest_config(save_name=active_save_name, speed=speed_num, camera_size=camera_size)
    mobile_settings_text = format_mobile_settings_config(
        target_fps_cap=target_fps_cap,
        port17_schedule_mode=port17_schedule_mode,
    )

    if dry_run:
        dry_preview = format_perftest_config(save_name=safe_requested_save, speed=speed_num, camera_size=camera_size)
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "test_package": safe_pkg,
            "scenario_id": scenario_id,
            "scenario_category": scenario_category,
            "population_tier": population_tier,
            "save_name": safe_requested_save,
            "repeats": repeats,
            "warmup_seconds": warmup_seconds,
            "measurement_seconds": measurement_seconds,
            "simulation_speed": simulation_speed,
            "target_fps_cap": target_fps_cap,
            "port17_schedule_mode": port17_schedule_mode,
            "perftest_preview": dry_preview.strip().splitlines(),
            "mobile_txt_preview": mobile_settings_text.strip().splitlines(),
            "thermal_policy": {
                "max_start_temp_c": policy.max_start_temp_c,
                "max_run_temp_c": policy.max_run_temp_c,
                "severe_thermal_status": policy.severe_thermal_status,
            },
            "blockers": [] if (policy.authorize_device_writes and bool(serial)) else [
                "Live benchmark runs require explicit --serial, --authorize-device-writes, cryptographically verified installed lab APK, verified on-device PortSetup game import, locally staged RimWorld 1.7 save fixtures, and a physical ARM64 Android device."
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

    selection = adb.select_device(serial, require_explicit_serial=True)
    if not selection["ok"]:
        return {
            "ok": False,
            "dry_run": False,
            "status": selection["status"],
            "blockers": [selection["reason"]],
        }

    if save_file is not None:
        try:
            _verify_local_rws_xml_header(save_file)
        except ValueError as exc:
            return {
                "ok": False,
                "dry_run": False,
                "status": "LOCAL_REQUIRED",
                "blockers": [str(exc)],
            }

    sdk_tools = resolve_pinned_sdk_tools(lab_paths.deps_dir)
    eff_apksigner = apksigner_binary or sdk_tools["apksigner"]
    eff_aapt2 = aapt2_binary or sdk_tools["aapt2"]
    eff_jdk_home = sdk_tools["jdk_home"] or resolve_host_jdk_home(lab_paths.deps_dir)
    if eff_apksigner is None or not eff_apksigner.is_file() or eff_aapt2 is None or not eff_aapt2.is_file():
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "blockers": [
                "Pinned Android SDK build-tools 34.0.0 binaries (apksigner and aapt2) are required to verify the installed lab APK."
            ],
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

    lock = load_port17_lock(repo_root)
    expected_rw_full = str(
        lock.get("supported_rimworld_versions", {}).get("official_release_revision", "1.7.5028 rev893")
    ).strip()
    ca_git_info = _resolve_verified_ca_commit(repo_root, runner=adb.runner)

    default_manifest = lab_paths.build_manifest_path(safe_pkg)
    if not default_manifest.is_file() or default_manifest.is_symlink():
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "device": profile.to_dict(),
            "blockers": [
                f"Verified local build manifest ({default_manifest.name}) is missing; refusing to attribute "
                "pinned lockfile provenance to an external or unmanifested APK."
            ],
        }
    try:
        loaded_manifest = load_trusted_build_manifest(default_manifest)
    except (FileNotFoundError, ValueError) as exc:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "device": profile.to_dict(),
            "blockers": [f"Invalid local build manifest: {exc}"],
        }
    manifest_lock_ok, manifest_lock_errors = verify_build_manifest_against_lock(
        loaded_manifest, lock, expected_package_id=safe_pkg
    )
    if not manifest_lock_ok:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "device": profile.to_dict(),
            "blockers": manifest_lock_errors,
        }

    try:
        installed_apk_info = adb.verify_installed_lab_apk(
            target_serial,
            safe_pkg,
            build_manifest_path=default_manifest,
            expected_apk_sha256=expected_apk_sha256,
            trusted_signing_cert_sha256=trusted_signing_cert_sha256,
            apksigner_binary=eff_apksigner,
            aapt2_binary=eff_aapt2,
            jdk_home=eff_jdk_home,
            require_apksigner=True,
            require_aapt2=True,
            require_port_setup_asset=True,
        )
    except (FileNotFoundError, PermissionError, ValueError) as exc:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "device": profile.to_dict(),
            "blockers": [str(exc)],
        }

    try:
        setup_check = adb.verify_imported_game_setup(
            target_serial,
            safe_pkg,
            expected_rimworld_version_full=expected_rw_full,
            expected_port_setup_rules_hash=installed_apk_info["port_setup_rules_hash"],
            require_expected_rules_hash=True,
        )
    except (PermissionError, RuntimeError, ValueError) as exc:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "device": profile.to_dict(),
            "blockers": [str(exc)],
        }
    if not setup_check["ok"]:
        return {
            "ok": False,
            "dry_run": False,
            "status": setup_check["status"],
            "official_evidence_eligible": False,
            "device": profile.to_dict(),
            "blockers": setup_check["blockers"],
        }

    verified_rw_full = str(setup_check["imported_rimworld_version_full"])
    verified_rw_build = str(setup_check["imported_rimworld_build"])
    verified_artifact_sha = str(installed_apk_info["apk_sha256"])
    verified_signing_cert_sha = str(installed_apk_info["signing_cert_sha256"])
    verified_port_setup_rules_hash = str(installed_apk_info["port_setup_rules_hash"])
    verified_upstream_commit = str(loaded_manifest["upstream_commit"])
    verified_upstream_tree = str(loaded_manifest["upstream_tree"])
    verified_dotnet_version = str(loaded_manifest["dotnet_runtime_version"])
    verified_modprep_version = int(loaded_manifest["modprep_rules_version"])

    lab_paths.ensure_dirs()
    run_id = f"bench-{scenario_id}-t{population_tier}-{datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ')}-{run_nonce}"
    suite_dir = lab_paths.private_runs_dir / run_id
    backups_dir = suite_dir / "backups"
    suite_dir.mkdir(parents=True, exist_ok=True)

    rel_save = f"{RIMWORLD_DATA_REL}/Saves/{active_save_name}.rws"
    rel_perftest = "game/perftest.txt"
    rel_perfcmd = "game/perfcmd.txt"
    rel_mobile = "game/mobile.txt"
    rel_modsconfig = f"{RIMWORLD_DATA_REL}/Config/ModsConfig.xml"
    rel_mod_about = "game/Mods/ColonyAutonomy.SmokeTest/About/About.xml"
    rel_mod_dll = "game/Mods/ColonyAutonomy.SmokeTest/1.7/Assemblies/ColonyAutonomy.SmokeTest.dll"
    remote_save = f"/sdcard/Android/data/{safe_pkg}/files/{rel_save}"
    remote_modsconfig = f"/sdcard/Android/data/{safe_pkg}/files/{rel_modsconfig}"
    remote_stderr = f"/sdcard/Android/data/{safe_pkg}/files/logs/stderr.txt"
    remote_prefs = f"/sdcard/Android/data/{safe_pkg}/files/{RIMWORLD_DATA_REL}/Config/Prefs.xml"

    observed_display_px = adb.read_display_size(target_serial)
    expected_dlcs = list(active_dlcs)
    stock_mods_xml = build_isolated_mods_config_xml(
        rimworld_version=verified_rw_full,
        active_dlcs=expected_dlcs,
        with_smoke_mod=False,
    )

    eff_poll_s = poll_interval_s if poll_interval_s is not None else min(5.0, max(1.0, measurement_seconds / 10.0))
    min_expected_samples = max(1, int(measurement_seconds // 5.0) - 1) if measurement_seconds >= 5.0 else 1

    scope = OwnedDeviceMutationScope(
        adb,
        serial=target_serial,
        package_id=safe_pkg,
        backups_dir=backups_dir,
    )

    save_id_hash: str | None = None
    trial_results: list[dict[str, Any]] = []
    suite_aborted_for_thermal = False
    suite_cancelled = False
    suite_blockers: list[str] = []

    try:
        with tempfile.TemporaryDirectory(prefix="ca_bench_") as scratch_str:
            scratch = Path(scratch_str)
            scope.ensure_stopped(poll_interval_s=min(0.2, eff_poll_s), clock_fn=clock_fn, sleep_fn=sleep_fn)

            # Stage controlled save fixture under run-unique name OR verify pre-existing on-device save without deleting it
            if save_file is not None:
                save_id_hash = f"sha256:{sha256_file(save_file)}"
                scope.stage_local_file(rel_save, save_file, allow_backup_overwrite=False)
            else:
                sv_state = adb.probe_remote_path_state(target_serial, remote_save, safe_pkg)
                if sv_state != "file":
                    return {
                        "ok": False,
                        "dry_run": False,
                        "status": "LOCAL_REQUIRED",
                        "blockers": [
                            f"Controlled lab save '{active_save_name}.rws' was not found on device; supply --save-file to stage it safely."
                        ],
                    }
                pulled_save = scratch / "_verify_save.rws"
                pull_sv = adb.pull_isolated_file(target_serial, remote_save, pulled_save, safe_pkg)
                if pull_sv.returncode != 0 or not pulled_save.is_file() or pulled_save.stat().st_size < 32:
                    pulled_save.unlink(missing_ok=True)
                    raise _RunAbortError(f"Failed verifying on-device save '{active_save_name}.rws'.")
                _verify_local_rws_xml_header(pulled_save)
                save_id_hash = f"sha256:{sha256_file(pulled_save)}"
                pulled_save.unlink(missing_ok=True)

            # Enforce stock ModsConfig.xml and quarantine any pre-existing smoke mod with backup
            scope.temporarily_absent_file(rel_mod_about)
            scope.temporarily_absent_file(rel_mod_dll)
            scope.stage_text_file(
                rel_modsconfig,
                stock_mods_xml,
                scratch_dir=scratch,
                local_name="ModsConfig.xml",
                allow_backup_overwrite=True,
            )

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
                stderr_pulled = False
                prefs_text: str | None = None
                live_mods_parsed: dict[str, Any] | None = None
                aborted_reason: str | None = None
                aborted_for_thermal = False
                early_exit = False
                cancelled = False
                trial_stop_errors: list[str] = []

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

                    # 2. Ensure clean stopped state, obtain mandatory timestamp anchor, stage applied settings
                    scope.ensure_stopped(poll_interval_s=min(0.2, eff_poll_s), clock_fn=clock_fn, sleep_fn=sleep_fn)
                    pre_launch_ts = adb.read_device_logcat_time(target_serial)
                    if pre_launch_ts is None:
                        raise _RunAbortError(
                            "Failed to obtain verified Android device timestamp anchor (`adb shell date`); "
                            "refusing to read unscoped historical logcat."
                        )

                    scope.temporarily_absent_file(rel_perfcmd)
                    scope.stage_local_file(rel_mobile, trial_dir / "mobile.txt", allow_backup_overwrite=True)
                    scope.stage_local_file(rel_perftest, trial_dir / "perftest.txt", allow_backup_overwrite=True)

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
                                f"Benchmark scene '{active_save_name}' did not become ready within {scene_ready_timeout_s:.1f}s."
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

                    # 6. Capture meminfo, gfxinfo, live ModsConfig/Prefs, logcat, stderr, and thermal_end WHILE PROCESS IS RUNNING
                    meminfo = adb.read_meminfo(target_serial, safe_pkg, expected_pid=run_pid)
                    gfxinfo_probe = adb.probe_gfxinfo(target_serial, safe_pkg, expected_pid=run_pid)
                    raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)

                    prefs_local = scratch / f"Prefs_r{repeat_idx}.xml"
                    if adb.probe_remote_path_state(target_serial, remote_prefs, safe_pkg) == "file":
                        pr_res = adb.pull_isolated_file(target_serial, remote_prefs, prefs_local, safe_pkg)
                        if pr_res.returncode == 0 and prefs_local.is_file():
                            prefs_text = prefs_local.read_text(encoding="utf-8", errors="replace")
                        prefs_local.unlink(missing_ok=True)

                    mc_local = scratch / f"ModsConfig_r{repeat_idx}.xml"
                    mc_res = adb.pull_isolated_file(target_serial, remote_modsconfig, mc_local, safe_pkg)
                    if mc_res.returncode == 0 and mc_local.is_file():
                        live_mods_parsed = parse_mods_config_xml(mc_local.read_text(encoding="utf-8", errors="replace"))
                    mc_local.unlink(missing_ok=True)

                    stderr_file = trial_dir / "stderr_raw.txt"
                    pull_err = adb.pull_isolated_file(target_serial, remote_stderr, stderr_file, safe_pkg)
                    if pull_err.returncode == 0 and stderr_file.is_file():
                        stderr_pulled = True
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
                    if run_pid is not None and pre_launch_ts is not None and not raw_log:
                        try:
                            raw_log = adb.read_logcat_for_pid(target_serial, pid=run_pid, since_timestamp=pre_launch_ts)
                        except Exception:  # noqa: BLE001
                            pass
                    stop_res = execute_cleanup_plan(
                        [(f"force_stop:{safe_pkg}", lambda: adb.force_stop_test_app(target_serial, safe_pkg))]
                    )
                    trial_stop_errors.extend(stop_res["errors"])

                if thermal_end is None:
                    thermal_end = adb.read_thermal(target_serial)
                    thermal_history.record(thermal_end)
                if thermal_start is None:
                    thermal_start = thermal_end

                if run_pid is not None and pre_launch_ts is not None:
                    exit_info = _poll_verified_exit_info(
                        adb,
                        serial=target_serial,
                        package_id=safe_pkg,
                        target_pid=run_pid,
                        since_timestamp=pre_launch_ts,
                        poll_interval_s=min(0.25, eff_poll_s),
                        clock_fn=clock_fn,
                        sleep_fn=sleep_fn,
                    )

                (trial_dir / "logcat_port17.txt").write_text(raw_log, encoding="utf-8")
                (trial_dir / "logcat_redacted.txt").write_text(
                    redact_text(raw_log, serials=[target_serial]), encoding="utf-8"
                )

                samples = parse_perf_log_lines(raw_log, expected_pid=run_pid) if run_pid is not None else []
                scene_events = parse_scene_set_events(raw_log, expected_pid=run_pid) if run_pid is not None else []
                loaded_saves = parse_loaded_save_names(raw_log, expected_pid=run_pid) if run_pid is not None else []
                startup_ms = parse_startup_ms(raw_log, expected_pid=run_pid) if run_pid is not None else None
                smoke_markers = parse_smoke_mod_markers(raw_log, expected_pid=run_pid) if run_pid is not None else {"mod_loaded": False}
                observed_graphics = parse_applied_graphics_evidence(
                    raw_log + "\n" + stderr_text,
                    expected_pid=None,  # `raw_log` is already PID-scoped; `stderr_text` is process-direct stdout/stderr
                    prefs_xml_text=prefs_text,
                    wm_display_px=observed_display_px,
                ) if run_pid is not None else {
                    "render_resolution_px": None,
                    "ui_scale": None,
                    "plant_wind_sway": None,
                    "texture_compression_astc": None,
                    "camera_zoom_tier": None,
                }
                # Re-derive render/camera strictly from PID-filtered raw_log where threadtime prefixes exist
                pid_gfx = parse_applied_graphics_evidence(
                    raw_log,
                    expected_pid=run_pid,
                    prefs_xml_text=prefs_text,
                    wm_display_px=observed_display_px,
                ) if run_pid is not None else observed_graphics
                if pid_gfx["camera_zoom_tier"] is not None:
                    observed_graphics["camera_zoom_tier"] = pid_gfx["camera_zoom_tier"]
                else:
                    observed_graphics["camera_zoom_tier"] = None
                if pid_gfx["render_resolution_px"] is not None:
                    observed_graphics["render_resolution_px"] = pid_gfx["render_resolution_px"]

                perf_summary = aggregate_steady_state_samples(
                    samples,
                    warmup_seconds=warmup_seconds,
                    measurement_seconds=measurement_seconds,
                )

                validation_errors: list[str] = []
                if aborted_reason:
                    validation_errors.append(aborted_reason)
                if trial_stop_errors:
                    validation_errors.extend(trial_stop_errors)
                if not ca_git_info["worktree_clean"] or ca_git_info["ca_commit"] is None:
                    validation_errors.append(
                        "Local Colony Autonomy repository has uncommitted changes or invalid HEAD SHA; clean commit required for LOCAL_VERIFIED."
                    )
                if thermal_history.monitoring_failed:
                    validation_errors.append(thermal_history.failure_reason or "Thermal monitoring failed during run.")
                if active_save_name not in loaded_saves:
                    validation_errors.append(
                        f"PID-scoped log did not confirm loading expected save '{active_save_name}' (observed {loaded_saves})."
                    )
                if len(scene_events) != 1:
                    validation_errors.append(
                        f"Expected exactly 1 uninterrupted '[mobile] perf: scene set (...)' event in trial, observed {len(scene_events)}."
                    )
                else:
                    sc0 = scene_events[0]
                    if sc0.colonists_spawned != population_tier:
                        validation_errors.append(
                            f"Observed scene colonist count ({sc0.colonists_spawned}) did not match requested population_tier ({population_tier})."
                        )
                    if sc0.all_pawns_spawned < sc0.colonists_spawned:
                        validation_errors.append(
                            f"Inconsistent scene pawn counts (all_pawns={sc0.all_pawns_spawned} < colonists={sc0.colonists_spawned})."
                        )

                if (
                    live_mods_parsed is None
                    or not live_mods_parsed["valid"]
                    or live_mods_parsed["non_core_mods"] != []
                    or live_mods_parsed["active_dlcs"] != expected_dlcs
                ):
                    validation_errors.append(
                        f"Verified live ModsConfig.xml did not match stock baseline configuration (got {live_mods_parsed})."
                    )
                if smoke_markers.get("mod_loaded"):
                    validation_errors.append("Stock baseline run was contaminated by loaded [CA-SmokeTest] assembly.")

                for req_gfx_key in (
                    "render_resolution_px",
                    "ui_scale",
                    "plant_wind_sway",
                    "texture_compression_astc",
                    "camera_zoom_tier",
                ):
                    if observed_graphics.get(req_gfx_key) is None:
                        validation_errors.append(
                            f"Applied graphics setting '{req_gfx_key}' could not be verified from Port17 runtime logs / Prefs.xml."
                        )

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
                if not perf_summary["continuity_valid"]:
                    validation_errors.append(
                        f"Steady-state sample continuity failed (duplicates={perf_summary['duplicate_sample_count']}, "
                        f"gaps={perf_summary['gap_count']}, max_gap_s={perf_summary['max_interval_gap_s']})."
                    )
                if perf_summary["samples_steady_state"] < min_expected_samples:
                    validation_errors.append(
                        f"Captured {perf_summary['samples_steady_state']} steady-state samples "
                        f"(< minimum expected {min_expected_samples} for {measurement_seconds}s window)."
                    )
                min_expected_duration_s = max(4.0, measurement_seconds - 5.0)
                if float(perf_summary.get("observed_duration_s", 0.0)) < min_expected_duration_s:
                    validation_errors.append(
                        f"Observed contiguous steady-state duration {perf_summary.get('observed_duration_s')}s "
                        f"is shorter than required measurement window ({min_expected_duration_s:.1f}s)."
                    )
                if (
                    not meminfo.captured_while_running
                    or meminfo.captured_pid != run_pid
                    or meminfo.android_pss_mib is None
                ):
                    validation_errors.append(
                        f"Live in-process Android PSS memory measurement was not captured for PID {run_pid} "
                        f"(got captured_while_running={meminfo.captured_while_running}, captured_pid={meminfo.captured_pid})."
                    )
                if not stderr_pulled or not raw_log.strip():
                    validation_errors.append("Missing positive logs/stderr.txt or fresh PID-scoped logcat evidence.")
                if not exit_info.verified or (exit_info.crash_count or 0) > 0 or (exit_info.anr_count or 0) > 0:
                    validation_errors.append(
                        f"Process exit stability check failed (verified={exit_info.verified}, "
                        f"crash={exit_info.crash_count}, anr={exit_info.anr_count}, reason={exit_info.reason})."
                    )
                if FATAL_STDERR_RE.search(stderr_text) or FATAL_STDERR_RE.search(raw_log):
                    validation_errors.append("Fatal runtime or Scribe error observed in process logs.")

                trial_ok = len(validation_errors) == 0
                scene_first = scene_events[0] if len(scene_events) == 1 else None
                observed_non_colonist_pawns = (
                    max(0, scene_first.all_pawns_spawned - scene_first.colonists_spawned)
                    if scene_first is not None
                    else None
                )
                if scene_first is not None:
                    observed_animal_count, animal_count_source = parse_trusted_animal_count(
                        raw_log,
                        expected_pid=run_pid,
                        expected_all_pawns=scene_first.all_pawns_spawned,
                        expected_colonists=scene_first.colonists_spawned,
                    )
                else:
                    observed_animal_count, animal_count_source = None, "missing_scene"

                captured_evidence = {
                    "run_ok": trial_ok,
                    "official_evidence_eligible": True,
                    "manifest_provenance_verified": True,
                    "aborted": aborted_reason is not None,
                    "aborted_for_thermal": aborted_for_thermal,
                    "abort_reason": aborted_reason,
                    "cancelled": cancelled,
                    "early_exit_detected": early_exit,
                    "cleanup_ok": len(trial_stop_errors) == 0,
                    "cleanup_errors": trial_stop_errors,
                    "validation_errors": validation_errors,
                    "run_id": f"{run_id}-r{repeat_idx:02d}",
                    "suite_run_id": run_id,
                    "run_pid": run_pid,
                    "pre_launch_timestamp": pre_launch_ts,
                    "package_id": safe_pkg,
                    "apk_verified_on_device": True,
                    "artifact_sha256": verified_artifact_sha,
                    "signing_cert_sha256": verified_signing_cert_sha,
                    "port_setup_rules_hash": verified_port_setup_rules_hash,
                    "upstream_commit": verified_upstream_commit,
                    "upstream_tree": verified_upstream_tree,
                    "ca_commit": ca_git_info["ca_commit"],
                    "ca_worktree_clean": ca_git_info["worktree_clean"],
                    "rimworld_version": verified_rw_build,
                    "rimworld_version_full": verified_rw_full,
                    "dotnet_runtime_version": verified_dotnet_version,
                    "modprep_rules_version": verified_modprep_version,
                    "verified_active_dlcs": live_mods_parsed["active_dlcs"] if live_mods_parsed else None,
                    "verified_active_mods": live_mods_parsed["non_core_mods"] if live_mods_parsed else None,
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
                    "observed_non_colonist_pawns_spawned": observed_non_colonist_pawns,
                    "observed_animal_count": observed_animal_count,
                    "observed_animal_count_source": animal_count_source,
                    "observed_graphics": observed_graphics,
                    "stderr_pulled": stderr_pulled,
                    "startup_ms": startup_ms,
                    "save_write_ms": None,
                    "save_load_ms": None,
                    "save_corruption_count": None,
                    "save_roundtrip_verified": None,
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
                    "cleanup_errors": trial_stop_errors,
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
    except KeyboardInterrupt:
        suite_cancelled = True
        suite_blockers.append("Benchmark suite cancelled during staging/setup.")
    except _RunAbortError as exc:
        if exc.thermal_abort:
            suite_aborted_for_thermal = True
        suite_blockers.append(exc.reason)
    except Exception as exc:  # noqa: BLE001
        suite_blockers.append(f"Benchmark suite setup error: {exc}")
    finally:
        final_teardown = scope.teardown()
        if not final_teardown["ok"]:
            suite_blockers.extend(final_teardown["errors"])
            # Mark any previously written trial captured_evidence as cleanup_ok=False so tainted runs cannot export
            for rep_idx in range(1, len(trial_results) + 1):
                ev_file = suite_dir / f"repeat_{rep_idx:02d}" / "captured_evidence.json"
                if ev_file.is_file():
                    ev_data = json.loads(ev_file.read_text(encoding="utf-8"))
                    ev_data["cleanup_ok"] = False
                    ev_data["run_ok"] = False
                    ev_data.setdefault("cleanup_errors", []).extend(final_teardown["errors"])
                    ev_file.write_text(json.dumps(ev_data, indent=2, sort_keys=True) + "\n", encoding="utf-8")
                    trial_results[rep_idx - 1]["ok"] = False
                    trial_results[rep_idx - 1]["status"] = "BLOCKED"
                    trial_results[rep_idx - 1]["cleanup_errors"] = list(ev_data["cleanup_errors"])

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
        "installed_apk_sha256": verified_artifact_sha,
        "imported_rimworld_version_full": verified_rw_full,
        "save_id_hash": save_id_hash,
        "device": profile.to_dict(),
        "trials": trial_results,
        "retained_backups": scope.retained_backups,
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
    """Convert a verified private trial bundle into a validated schema-v1.1.0 public-safe JSON report.

    Strict evidence-binding contract (`CA-002-R1` & `CA-002-R2` Finding #4):
    - Requires `captured_evidence.json` and `logcat_port17.txt`; unbacked metadata is refused.
    - Derives ALL build, software, workload, graphics, memory, thermal, and stability fields strictly
      from captured run/build evidence; caller `metadata_file` may supply `report_id`, `adb_connection_mode`,
      `adb_version`, `generated_at_utc`, and `notes`, and any conflicting or unbacked caller field is rejected.
    - Verifies `meminfo.captured_pid == run_pid`, sample continuity (`continuity_valid == True`),
      colonist count (`colonists_spawned == population_tier`), and parent multi-repeat `run_summary.json`
      completion before allowing `LOCAL_VERIFIED`.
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

    if not isinstance(meta.get("report_id"), str) or not meta["report_id"].strip():
        errors.append("metadata_file must provide a valid 'report_id'.")

    run_pid = evidence.get("run_pid")
    if not isinstance(run_pid, int) or isinstance(run_pid, bool) or run_pid <= 0:
        errors.append("Captured evidence is missing a valid positive integer run_pid.")

    ev_repeat_count = evidence.get("repeat_count")
    if not isinstance(ev_repeat_count, int) or isinstance(ev_repeat_count, bool) or ev_repeat_count < 1:
        errors.append("Captured evidence is missing a valid repeat_count.")

    # Verify parent suite completion when exporting from a multi-repeat suite
    parent_summary_path = private_bundle_dir.parent / "run_summary.json"
    if verification_status == "LOCAL_VERIFIED":
        if isinstance(ev_repeat_count, int) and ev_repeat_count > 1:
            if not parent_summary_path.is_file():
                errors.append(
                    f"Multi-repeat trial (repeat_count={ev_repeat_count}) is missing parent suite run_summary.json; "
                    "refusing to export incomplete repeat suite as LOCAL_VERIFIED."
                )
            else:
                suite_data = json.loads(parent_summary_path.read_text(encoding="utf-8"))
                if (
                    suite_data.get("ok") is not True
                    or suite_data.get("repeats_completed") != suite_data.get("repeats_requested")
                    or suite_data.get("repeats_requested") != ev_repeat_count
                ):
                    errors.append(
                        f"Parent multi-repeat suite did not complete cleanly "
                        f"(ok={suite_data.get('ok')}, completed={suite_data.get('repeats_completed')}/{suite_data.get('repeats_requested')}); "
                        "refusing LOCAL_VERIFIED export."
                    )
        elif parent_summary_path.is_file():
            suite_data = json.loads(parent_summary_path.read_text(encoding="utf-8"))
            if suite_data.get("ok") is not True:
                errors.append("Parent suite run_summary.json indicates an unsuccessful run; refusing LOCAL_VERIFIED export.")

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
            errors.append("Refused LOCAL_VERIFIED export for run with cleanup/restore errors.")
        if evidence.get("thermal_monitoring_valid") is not True:
            errors.append("Refused LOCAL_VERIFIED export when thermal monitoring was unavailable or invalid.")
        if evidence.get("apk_verified_on_device") is not True:
            errors.append("Refused LOCAL_VERIFIED export without cryptographic verification of the installed on-device APK.")
        if evidence.get("official_evidence_eligible") is not True or evidence.get("manifest_provenance_verified") is not True:
            errors.append(
                "Refused LOCAL_VERIFIED export without verified keystore-bound build manifest provenance "
                "(dirty checkouts and external/unmanifested APKs are ineligible for official baseline qualification)."
            )

    # Require verified evidence provenance fields (never fall back to caller meta.json!)
    required_evidence_scalars = (
        "package_id",
        "artifact_sha256",
        "upstream_commit",
        "ca_commit",
        "rimworld_version",
        "dotnet_runtime_version",
        "modprep_rules_version",
        "scenario_id",
        "scenario_category",
        "population_tier",
        "save_id_hash",
        "simulation_speed",
        "target_fps_cap",
        "port17_schedule_mode",
        "warmup_seconds",
        "measurement_seconds",
        "repeat_index",
        "repeat_count",
    )
    for req_ev in required_evidence_scalars:
        if evidence.get(req_ev) is None:
            errors.append(f"Captured evidence is missing required verified field '{req_ev}'; caller metadata fallback is prohibited.")

    if verification_status == "LOCAL_VERIFIED" and evidence.get("ca_worktree_clean") is not True:
        errors.append("LOCAL_VERIFIED requires ca_worktree_clean == True at benchmark capture time.")

    ev_dlcs = evidence.get("verified_active_dlcs")
    ev_mods = evidence.get("verified_active_mods")
    if not isinstance(ev_dlcs, list) or not isinstance(ev_mods, list):
        errors.append("Captured evidence is missing verified_active_dlcs or verified_active_mods from live ModsConfig.xml.")
    elif verification_status == "LOCAL_VERIFIED" and ev_mods != []:
        errors.append(f"Baseline LOCAL_VERIFIED report requires 0 non-core active_mods, observed {ev_mods!r}.")

    # Cross-check ANY overlapping field supplied in caller `meta.json` against captured evidence
    bound_pairs = (
        ("package_id", "package_id"),
        ("artifact_sha256", "artifact_sha256"),
        ("upstream_commit", "upstream_commit"),
        ("ca_commit", "ca_commit"),
        ("rimworld_version", "rimworld_version"),
        ("dotnet_runtime_version", "dotnet_runtime_version"),
        ("modprep_rules_version", "modprep_rules_version"),
        ("active_dlcs", "verified_active_dlcs"),
        ("active_mods", "verified_active_mods"),
        ("scenario_id", "scenario_id"),
        ("scenario_category", "scenario_category"),
        ("population_tier", "population_tier"),
        ("animal_count", "observed_animal_count"),
        ("save_id_hash", "save_id_hash"),
        ("simulation_speed", "simulation_speed"),
        ("target_fps_cap", "target_fps_cap"),
        ("port17_schedule_mode", "port17_schedule_mode"),
        ("warmup_seconds", "warmup_seconds"),
        ("measurement_seconds", "measurement_seconds"),
        ("repeat_index", "repeat_index"),
        ("repeat_count", "repeat_count"),
        ("save_write_ms", "save_write_ms"),
        ("save_load_ms", "save_load_ms"),
        ("save_corruption_count", "save_corruption_count"),
        ("save_roundtrip_verified", "save_roundtrip_verified"),
    )
    for meta_key, ev_key in bound_pairs:
        if meta_key in meta and meta[meta_key] is not None:
            if meta[meta_key] != evidence.get(ev_key):
                errors.append(
                    f"Caller metadata '{meta_key}' ({meta[meta_key]!r}) disagrees with or is unbacked by "
                    f"captured evidence '{ev_key}' ({evidence.get(ev_key)!r})."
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
    errors.extend(validate_physical_device_profile(device))

    observed_scene = evidence.get("observed_scene")
    ev_pop_tier = evidence.get("population_tier")
    if isinstance(observed_scene, dict):
        obs_colonists = observed_scene.get("colonists_spawned")
        obs_map = observed_scene.get("map_size")
        if obs_colonists != ev_pop_tier:
            errors.append(
                f"Observed scene colonists ({obs_colonists!r}) does not match population_tier ({ev_pop_tier!r})."
            )
        if "map_size" in meta and meta["map_size"] is not None and meta["map_size"] != obs_map:
            errors.append(
                f"Metadata map_size ({meta['map_size']!r}) disagrees with observed scene map ({obs_map!r})."
            )
        if "pawn_count" in meta and meta["pawn_count"] is not None and int(meta["pawn_count"]) != int(obs_colonists):
            errors.append(
                f"Metadata pawn_count ({meta['pawn_count']!r}) disagrees with observed scene colonists ({obs_colonists!r})."
            )
    else:
        errors.append("Captured evidence is missing observed_scene verification (`[mobile] perf: scene set`).")

    observed_gfx = evidence.get("observed_graphics")
    if not isinstance(observed_gfx, dict):
        errors.append("Captured evidence is missing observed_graphics.")
        observed_gfx = {}
    required_gfx_keys = (
        "render_resolution_px",
        "ui_scale",
        "plant_wind_sway",
        "texture_compression_astc",
        "camera_zoom_tier",
    )
    for gk in required_gfx_keys:
        if observed_gfx.get(gk) is None:
            errors.append(
                f"Captured evidence is missing verified graphics_settings.{gk}; refusing to fill from unbacked user metadata."
            )
    meta_gfx = meta.get("graphics_settings")
    if isinstance(meta_gfx, dict):
        for gk in required_gfx_keys:
            if gk in meta_gfx and meta_gfx[gk] is not None and meta_gfx[gk] != observed_gfx.get(gk):
                errors.append(
                    f"Metadata graphics_settings.{gk} ({meta_gfx[gk]!r}) disagrees with "
                    f"observed graphics ({observed_gfx.get(gk)!r})."
                )

    observed_animal_count = evidence.get("observed_animal_count")
    if not isinstance(observed_animal_count, int) or isinstance(observed_animal_count, bool) or observed_animal_count < 0:
        non_col = evidence.get("observed_non_colonist_pawns_spawned")
        errors.append(
            f"Captured evidence lacks a measured animal_count (observed_non_colonist_pawns_spawned={non_col!r}); "
            "`all_pawns_spawned - colonists_spawned` includes non-colonist humans/mechanoids/entities and is never "
            "labeled animal_count. Measure animals with bounded trusted game-side telemetry or use a zero-non-colonist "
            "baseline fixture where all_pawns_spawned == colonists_spawned."
        )

    if errors:
        return {
            "ok": False,
            "written": False,
            "output_path": str(output_path),
            "errors": errors,
        }

    warmup = float(evidence["warmup_seconds"])
    meas_sec = float(evidence["measurement_seconds"])
    samples = parse_perf_log_lines(raw_log, expected_pid=run_pid if isinstance(run_pid, int) else None)
    perf_summary = aggregate_steady_state_samples(
        samples,
        warmup_seconds=warmup,
        measurement_seconds=meas_sec,
    )
    startup_ms = parse_startup_ms(raw_log, expected_pid=run_pid if isinstance(run_pid, int) else None)

    target_fps_cap = int(evidence["target_fps_cap"])
    schedule_mode = str(evidence["port17_schedule_mode"])
    sim_speed = str(evidence["simulation_speed"])
    min_expected_samples = max(1, int(meas_sec // 5.0) - 1) if meas_sec >= 5.0 else 1
    min_expected_duration_s = max(4.0, meas_sec - 5.0)

    if verification_status == "LOCAL_VERIFIED":
        if not perf_summary["continuity_valid"]:
            errors.append(
                f"LOCAL_VERIFIED requires gapless, duplicate-free steady-state samples "
                f"(duplicates={perf_summary['duplicate_sample_count']}, gaps={perf_summary['gap_count']})."
            )
        if perf_summary["samples_steady_state"] < min_expected_samples or perf_summary.get("actual_tps") is None:
            errors.append(
                f"LOCAL_VERIFIED requires >= {min_expected_samples} steady-state samples with measured actual_tps "
                f"(got {perf_summary['samples_steady_state']})."
            )
        if float(perf_summary.get("observed_duration_s", 0.0)) < min_expected_duration_s:
            errors.append(
                f"LOCAL_VERIFIED requires contiguous steady-state duration >= {min_expected_duration_s:.1f}s "
                f"(got {perf_summary.get('observed_duration_s')}s)."
            )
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
    if verification_status == "LOCAL_VERIFIED":
        if (
            not meminfo.captured_while_running
            or meminfo.captured_pid != run_pid
            or meminfo.android_pss_mib is None
        ):
            errors.append(
                f"LOCAL_VERIFIED requires Android PSS captured while PID {run_pid} was running "
                f"(captured_while_running={meminfo.captured_while_running}, captured_pid={meminfo.captured_pid})."
            )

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
        unexpected_reasons=list(exit_raw.get("unexpected_reasons") or []),
    )
    if verification_status == "LOCAL_VERIFIED":
        if (
            not exit_info.verified
            or exit_info.matched_pid != run_pid
            or exit_info.crash_count != 0
            or exit_info.anr_count != 0
        ):
            errors.append(
                f"LOCAL_VERIFIED requires verified current-run exit-info for PID {run_pid} with 0 crashes and 0 ANRs."
            )

    if errors:
        return {
            "ok": False,
            "written": False,
            "output_path": str(output_path),
            "errors": errors,
        }

    bundle_sha = hash_bundle_directory(private_bundle_dir)
    assert isinstance(observed_scene, dict) and isinstance(ev_dlcs, list) and isinstance(ev_mods, list)

    try:
        report = build_baseline_benchmark_report(
            report_id=str(meta["report_id"]),
            device=device,
            package_id=validate_test_package(str(evidence["package_id"])),
            artifact_sha256=normalize_sha256_digest(str(evidence["artifact_sha256"]), label="evidence.artifact_sha256"),
            upstream_commit=str(evidence["upstream_commit"]),
            ca_commit=str(evidence["ca_commit"]),
            rimworld_version=str(evidence["rimworld_version"]),
            dotnet_runtime_version=str(evidence["dotnet_runtime_version"]),
            active_dlcs=list(ev_dlcs),
            active_mods=list(ev_mods),
            scenario_id=str(evidence["scenario_id"]),
            scenario_category=str(evidence["scenario_category"]),
            population_tier=int(evidence["population_tier"]),
            pawn_count=int(observed_scene["colonists_spawned"]),
            animal_count=int(observed_animal_count),
            map_size=str(observed_scene["map_size"]),
            save_id_hash=str(evidence["save_id_hash"]),
            simulation_speed=sim_speed,
            target_fps_cap=target_fps_cap,
            port17_schedule_mode=schedule_mode,
            graphics_settings={
                "render_resolution_px": observed_gfx["render_resolution_px"],
                "ui_scale": observed_gfx["ui_scale"],
                "plant_wind_sway": observed_gfx["plant_wind_sway"],
                "texture_compression_astc": observed_gfx["texture_compression_astc"],
                "camera_zoom_tier": observed_gfx["camera_zoom_tier"],
            },
            warmup_seconds=warmup,
            measurement_seconds=meas_sec,
            repeat_index=int(evidence["repeat_index"]),
            repeat_count=int(evidence["repeat_count"]),
            adb_connection_mode=str(meta.get("adb_connection_mode", "usb")),
            adb_version=meta.get("adb_version"),
            raw_log_bundle_sha256=bundle_sha,
            perf_summary=perf_summary,
            meminfo=meminfo,
            thermal_start=thermal_start,
            thermal_end=thermal_end,
            peak_temp_celsius=float(peak_temp_c) if isinstance(peak_temp_c, (int, float)) else None,
            gfxinfo_probe=gfxinfo_probe,
            exit_info=exit_info,
            modprep_rules_version=int(evidence["modprep_rules_version"]),
            startup_ms=startup_ms,
            save_write_ms=evidence.get("save_write_ms"),
            save_load_ms=evidence.get("save_load_ms"),
            save_corruption_count=evidence.get("save_corruption_count"),
            save_roundtrip_verified=evidence.get("save_roundtrip_verified"),
            notes=str(meta.get("notes", "")),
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
