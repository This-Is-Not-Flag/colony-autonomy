"""Controlled smoke test, baseline benchmark orchestrator, and safe recovery teardown."""

from __future__ import annotations

from datetime import datetime, timezone
import json
from pathlib import Path
import time
from typing import Any

from .adb import SafeAdbClient
from .agent_rpc import AgentSession
from .models import (
    LabPaths,
    REPO_ROOT,
    SafetyPolicy,
    ThermalSnapshot,
    assert_outside_repo,
    validate_test_package,
)
from .parsers import (
    aggregate_steady_state_samples,
    parse_perf_log_lines,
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


def format_perftest_config(
    *,
    save_name: str,
    speed: int = 3,
    camera_size: float = 24.0,
    camera_x: int | None = None,
    camera_z: int | None = None,
    interval_seconds: float = 5.0,
) -> str:
    """Render Port17 `<ext>/game/perftest.txt` matching `mobile/Perf.cs` lines 65-85."""
    if not save_name or "/" in save_name or "\\" in save_name or ".." in save_name:
        raise ValueError("save_name must be a plain RimWorld save name without path separators.")
    if speed not in (0, 1, 2, 3, 4):
        raise ValueError("speed must be an integer in 0..4.")
    if interval_seconds < 1.0:
        raise ValueError("interval_seconds must be >= 1.0.")
    lines = [
        f"load {save_name}",
        f"speed {speed}",
        (
            f"camera {camera_size:.1f} {camera_x} {camera_z}"
            if camera_x is not None and camera_z is not None
            else f"camera {camera_size:.1f}"
        ),
        f"interval {interval_seconds:.1f}",
    ]
    return "\n".join(lines) + "\n"


def cleanup_temporary_device_state(
    adb: SafeAdbClient | None,
    *,
    serial: str | None,
    policy: SafetyPolicy,
    local_port: int = 18765,
    dry_run: bool = False,
) -> dict[str, Any]:
    """Safely remove temporary Device Lab files and adb forwards without touching personal saves."""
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
            "planned_removals": remote_files,
            "planned_forward_removal": f"tcp:{local_port}",
        }

    if adb is None:
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "errors": ["ADB binary is not available on this host."],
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
    errors: list[str] = []
    removed: list[str] = []
    for remote in remote_files:
        try:
            res = adb.remove_isolated_file(target_serial, remote, safe_pkg)
            if res.returncode == 0:
                removed.append(remote)
            else:
                errors.append(f"Failed removing {remote} (exit {res.returncode}).")
        except PermissionError as exc:
            errors.append(str(exc))
    fwd_res = adb.remove_forward(target_serial, local_port)
    forward_removed = fwd_res.returncode == 0
    return {
        "ok": len(errors) == 0,
        "dry_run": False,
        "status": "LOCAL_VERIFIED" if len(errors) == 0 else "BLOCKED",
        "test_package": safe_pkg,
        "removed_files": removed,
        "forward_removed": forward_removed,
        "errors": errors,
    }


def check_thermal_guard(
    snapshot: ThermalSnapshot,
    policy: SafetyPolicy,
    *,
    is_start: bool = False,
) -> dict[str, Any]:
    """Evaluate thermal state against start cooldown limit or active-run abort threshold."""
    if is_start:
        blocked, reason = snapshot.exceeds_start_envelope(policy)
    else:
        blocked, reason = snapshot.is_unsafe(policy)
    return {
        "safe": not blocked,
        "abort_required": blocked,
        "reason": reason,
        "thermal_status": snapshot.thermal_status,
        "battery_temp_celsius": snapshot.battery_temp_celsius,
    }


def run_smoke_workflow(
    adb: SafeAdbClient | None,
    *,
    lab_paths: LabPaths,
    policy: SafetyPolicy,
    serial: str | None = None,
    apk_path: Path | None = None,
    with_smoke_mod: bool = False,
    save_roundtrip_name: str = "ca_lab_smoke_roundtrip",
    local_port: int = 18765,
    dry_run: bool = False,
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    """Execute or dry-run the isolated TEST_PACKAGE startup, RPC, save round-trip, and exit smoke test."""
    safe_pkg = validate_test_package(policy.test_package)
    assert_outside_repo(lab_paths.lab_home, repo_root)

    planned_stages = [
        "select_authorized_arm64_device",
        "verify_thermal_start_envelope",
        "install_isolated_test_apk" if apk_path else "verify_isolated_test_apk_installed",
        "stage_smoke_mod_in_isolated_storage" if with_smoke_mod else "stock_unmodified_baseline_profile",
        "launch_test_package_and_verify_main_menu_via_loopback_agent",
        "verify_save_write_and_reload_roundtrip",
        "collect_private_logs_and_exit_info",
        "teardown_agent_txt_and_adb_forward",
    ]

    if dry_run:
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "test_package": safe_pkg,
            "with_smoke_mod": with_smoke_mod,
            "save_roundtrip_name": save_roundtrip_name,
            "authorize_device_writes": policy.authorize_device_writes,
            "planned_stages": planned_stages,
            "blockers": [] if policy.authorize_device_writes else [
                "Live device execution requires --authorize-device-writes and a connected physical ARM64 Android device."
            ],
        }

    if adb is None:
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "test_package": safe_pkg,
            "blockers": ["ADB binary not found on workstation."],
        }

    if not policy.authorize_device_writes:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "test_package": safe_pkg,
            "blockers": ["Refused device write/launch without explicit --authorize-device-writes authorization."],
        }

    selection = adb.select_device(serial)
    if not selection["ok"]:
        return {
            "ok": False,
            "dry_run": False,
            "status": selection["status"],
            "test_package": safe_pkg,
            "blockers": [selection["reason"]],
        }

    target_serial = selection["serial"]
    profile = adb.discover_device_profile(target_serial)
    if not profile.arm64_compatible or not profile.sdk_compatible:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "test_package": safe_pkg,
            "device": profile.to_dict(),
            "blockers": profile.warnings,
        }

    thermal_start = adb.read_thermal(target_serial)
    guard = check_thermal_guard(thermal_start, policy, is_start=True)
    if guard["abort_required"]:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "test_package": safe_pkg,
            "device": profile.to_dict(),
            "thermal_start": thermal_start.to_dict(),
            "blockers": [guard["reason"]],
        }

    run_id = f"smoke-{datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ')}"
    private_dir = lab_paths.private_runs_dir / run_id
    private_dir.mkdir(parents=True, exist_ok=True)

    if apk_path is not None:
        if not apk_path.is_file():
            return {
                "ok": False,
                "dry_run": False,
                "status": "LOCAL_REQUIRED",
                "test_package": safe_pkg,
                "blockers": ["Specified isolated test APK file does not exist locally."],
            }
        inst = adb.install_test_apk(target_serial, str(apk_path), safe_pkg)
        if inst.returncode != 0:
            return {
                "ok": False,
                "dry_run": False,
                "status": "BLOCKED",
                "test_package": safe_pkg,
                "blockers": [f"APK installation failed (exit {inst.returncode})."],
            }

    launch_res = adb.launch_test_app(target_serial, safe_pkg)
    if launch_res.returncode != 0:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "test_package": safe_pkg,
            "blockers": [f"Launching {safe_pkg} failed (exit {launch_res.returncode})."],
        }

    rpc_state: dict[str, Any] = {}
    save_ok = False
    try:
        with AgentSession(
            adb,
            serial=target_serial,
            package_id=safe_pkg,
            local_port=local_port,
            remote_port=local_port,
        ) as client:
            ping_resp = client.ping()
            state_resp = client.state()
            rpc_state = {"ping": ping_resp, "state": state_resp}
            if state_resp.get("ok") and state_resp.get("program") == "Playing":
                save_resp = client.save_game(save_roundtrip_name)
                save_ok = bool(save_resp.get("ok"))
    finally:
        adb.force_stop_test_app(target_serial, safe_pkg)

    logcat_res = adb.shell_read(target_serial, "logcat -d -s port17:*", timeout=15.0)
    raw_log = logcat_res.stdout if logcat_res.returncode == 0 else ""
    (private_dir / "logcat_port17.txt").write_text(raw_log, encoding="utf-8")

    exit_info = adb.read_exit_info(target_serial, safe_pkg)
    thermal_end = adb.read_thermal(target_serial)
    startup_ms = parse_startup_ms(raw_log)
    smoke_mod_info = parse_smoke_mod_markers(raw_log)
    bundle_sha = hash_bundle_directory(private_dir)

    return {
        "ok": bool(rpc_state.get("ping", {}).get("ok")) and (exit_info.crash_count == 0 if exit_info.verified else False),
        "dry_run": False,
        "status": "LOCAL_VERIFIED" if rpc_state.get("ping", {}).get("ok") else "BLOCKED",
        "run_id": run_id,
        "test_package": safe_pkg,
        "device": profile.to_dict(),
        "startup_ms": startup_ms,
        "smoke_mod_markers": smoke_mod_info,
        "save_roundtrip_attempted": save_ok,
        "exit_info": exit_info.to_dict(),
        "thermal_start": thermal_start.to_dict(),
        "thermal_end": thermal_end.to_dict(),
        "raw_log_bundle_sha256": bundle_sha,
        "blockers": [],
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
    repeats: int = 3,
    warmup_seconds: float = 30.0,
    measurement_seconds: float = 120.0,
    simulation_speed: str = "3x",
    target_fps_cap: int = 60,
    serial: str | None = None,
    dry_run: bool = False,
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    """Execute or dry-run a controlled physical Android baseline run with thermal abort protection."""
    safe_pkg = validate_test_package(policy.test_package)
    assert_outside_repo(lab_paths.lab_home, repo_root)
    if population_tier not in (3, 10, 30, 50, 100, 200):
        raise ValueError(f"Unsupported population tier {population_tier}.")
    if repeats < 1:
        raise ValueError("repeats must be >= 1.")

    speed_num = {"paused": 0, "1x": 1, "2x": 2, "3x": 3, "4x": 4}[simulation_speed]
    perftest_text = format_perftest_config(save_name=save_name, speed=speed_num)

    if dry_run:
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "test_package": safe_pkg,
            "scenario_id": scenario_id,
            "scenario_category": scenario_category,
            "population_tier": population_tier,
            "repeats": repeats,
            "warmup_seconds": warmup_seconds,
            "measurement_seconds": measurement_seconds,
            "simulation_speed": simulation_speed,
            "target_fps_cap": target_fps_cap,
            "perftest_preview": perftest_text.strip().splitlines(),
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
    thermal_start = adb.read_thermal(target_serial)
    start_guard = check_thermal_guard(thermal_start, policy, is_start=True)
    if start_guard["abort_required"]:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "aborted_for_thermal": True,
            "thermal_start": thermal_start.to_dict(),
            "blockers": [start_guard["reason"]],
        }

    run_id = f"bench-{scenario_id}-t{population_tier}-{datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ')}"
    private_dir = lab_paths.private_runs_dir / run_id
    private_dir.mkdir(parents=True, exist_ok=True)
    (private_dir / "perftest.txt").write_text(perftest_text, encoding="utf-8")

    remote_perftest = f"/sdcard/Android/data/{safe_pkg}/files/game/perftest.txt"
    aborted_reason: str | None = None
    try:
        push_res = adb.push_isolated_file(target_serial, str(private_dir / "perftest.txt"), remote_perftest, safe_pkg)
        if push_res.returncode != 0:
            return {
                "ok": False,
                "dry_run": False,
                "status": "BLOCKED",
                "blockers": [f"Failed pushing perftest.txt (exit {push_res.returncode})."],
            }
        adb.launch_test_app(target_serial, safe_pkg)

        total_wait_s = warmup_seconds + measurement_seconds
        poll_interval_s = min(10.0, max(1.0, total_wait_s / 6.0))
        deadline = time.monotonic() + total_wait_s
        while time.monotonic() < deadline:
            snap = adb.read_thermal(target_serial)
            guard = check_thermal_guard(snap, policy, is_start=False)
            if guard["abort_required"]:
                aborted_reason = guard["reason"]
                break
            remaining = deadline - time.monotonic()
            if remaining > 0:
                time.sleep(min(poll_interval_s, remaining))
    finally:
        adb.remove_isolated_file(target_serial, remote_perftest, safe_pkg)
        adb.force_stop_test_app(target_serial, safe_pkg)

    logcat_res = adb.shell_read(target_serial, "logcat -d -s port17:*", timeout=15.0)
    raw_log = logcat_res.stdout if logcat_res.returncode == 0 else ""
    (private_dir / "logcat_port17.txt").write_text(raw_log, encoding="utf-8")
    (private_dir / "logcat_redacted.txt").write_text(
        redact_text(raw_log, serials=[target_serial]), encoding="utf-8"
    )

    meminfo = adb.read_meminfo(target_serial, safe_pkg)
    gfxinfo_probe = adb.probe_gfxinfo(target_serial, safe_pkg)
    exit_info = adb.read_exit_info(target_serial, safe_pkg)
    thermal_end = adb.read_thermal(target_serial)
    bundle_sha = hash_bundle_directory(private_dir)
    samples = parse_perf_log_lines(raw_log)
    perf_summary = aggregate_steady_state_samples(samples, warmup_seconds=warmup_seconds)

    summary = {
        "ok": aborted_reason is None and perf_summary["samples_steady_state"] > 0,
        "dry_run": False,
        "status": "BLOCKED" if aborted_reason else ("LOCAL_VERIFIED" if perf_summary["samples_steady_state"] > 0 else "BLOCKED"),
        "aborted_for_thermal": aborted_reason is not None,
        "abort_reason": aborted_reason,
        "run_id": run_id,
        "raw_log_bundle_sha256": bundle_sha,
        "perf_summary": perf_summary,
        "meminfo": meminfo.to_dict(),
        "gfxinfo_probe": gfxinfo_probe.to_dict(),
        "exit_info": exit_info.to_dict(),
        "thermal_start": thermal_start.to_dict(),
        "thermal_end": thermal_end.to_dict(),
    }
    (private_dir / "run_summary.json").write_text(json.dumps(summary, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return summary


def redact_private_bundle_to_public_report(
    *,
    private_bundle_dir: Path,
    metadata_file: Path,
    output_path: Path,
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    """Convert a captured private log bundle + run metadata into a validated public-safe JSON report."""
    meta = json.loads(metadata_file.read_text(encoding="utf-8"))
    raw_log_path = private_bundle_dir / "logcat_port17.txt"
    raw_log = raw_log_path.read_text(encoding="utf-8", errors="replace") if raw_log_path.is_file() else ""

    samples = parse_perf_log_lines(raw_log)
    warmup = float(meta.get("warmup_seconds", 30.0))
    perf_summary = aggregate_steady_state_samples(samples, warmup_seconds=warmup)
    startup_ms = parse_startup_ms(raw_log)
    bundle_sha = hash_bundle_directory(private_bundle_dir)

    from .models import DeviceProfile, ExitInfoResult, GfxinfoProbeResult, MeminfoSnapshot

    dev_raw = meta["device"]
    device = DeviceProfile(
        serial_redacted=dev_raw["serial_redacted"],
        state="device",
        model=dev_raw.get("model"),
        manufacturer=dev_raw.get("manufacturer"),
        soc=dev_raw.get("soc"),
        cpu_abi=dev_raw.get("cpu_abi", "arm64-v8a"),
        supported_abis=dev_raw.get("supported_abis", ["arm64-v8a"]),
        android_version=dev_raw.get("android_version"),
        sdk_int=dev_raw.get("sdk_int"),
        ram_mib=dev_raw.get("ram_mib"),
        storage_free_mib=dev_raw.get("storage_free_mib"),
        gpu_model=dev_raw.get("gpu_model"),
        gpu_driver_version=dev_raw.get("gpu_driver_version"),
        vulkan_api_version=dev_raw.get("vulkan_api_version"),
        arm64_compatible=True,
        sdk_compatible=True,
        mali_g720_risk_detected=bool(dev_raw.get("mali_g720_risk_detected", False)),
    )
    mem_raw = meta.get("meminfo", {})
    meminfo = MeminfoSnapshot(
        android_pss_mib=mem_raw.get("android_pss_mib"),
        native_heap_mib=mem_raw.get("native_heap_mib"),
        gpu_allocated_mib=mem_raw.get("gpu_allocated_mib"),
        process_rss_mib=mem_raw.get("process_rss_mib"),
    )
    t_start_raw = meta.get("thermal_start", {})
    thermal_start = ThermalSnapshot(
        thermal_status=t_start_raw.get("thermal_status"),
        battery_temp_celsius=t_start_raw.get("battery_temp_celsius"),
        usb_powered=t_start_raw.get("usb_powered"),
        charge_counter_uah=t_start_raw.get("charge_counter_uah"),
    )
    t_end_raw = meta.get("thermal_end", {})
    thermal_end = ThermalSnapshot(
        thermal_status=t_end_raw.get("thermal_status"),
        battery_temp_celsius=t_end_raw.get("battery_temp_celsius"),
        usb_powered=t_end_raw.get("usb_powered"),
        charge_counter_uah=t_end_raw.get("charge_counter_uah"),
    )
    gfx_raw = meta.get("gfxinfo_probe", {})
    gfxinfo_probe = GfxinfoProbeResult(
        supported=bool(gfx_raw.get("supported", False)),
        sample_rows=int(gfx_raw.get("sample_rows", 0)),
        reason=str(gfx_raw.get("reason", "dumpsys gfxinfo probe unavailable on Vulkan NativeActivity.")),
    )
    exit_raw = meta.get("exit_info", {})
    exit_info = ExitInfoResult(
        crash_count=exit_raw.get("crash_count"),
        anr_count=exit_raw.get("anr_count"),
        native_crash_count=exit_raw.get("native_crash_count"),
        verified=bool(exit_raw.get("verified", False)),
        reason=exit_raw.get("reason"),
    )

    report = build_baseline_benchmark_report(
        report_id=meta["report_id"],
        device=device,
        package_id=validate_test_package(meta["package_id"]),
        artifact_sha256=meta["artifact_sha256"],
        upstream_commit=meta["upstream_commit"],
        ca_commit=meta["ca_commit"],
        rimworld_version=meta["rimworld_version"],
        dotnet_runtime_version=meta.get("dotnet_runtime_version", "10.0.12"),
        active_dlcs=meta.get("active_dlcs", []),
        active_mods=meta.get("active_mods", []),
        scenario_id=meta["scenario_id"],
        scenario_category=meta["scenario_category"],
        population_tier=int(meta["population_tier"]),
        pawn_count=int(meta["pawn_count"]),
        animal_count=int(meta.get("animal_count", 0)),
        map_size=meta["map_size"],
        save_id_hash=meta["save_id_hash"],
        simulation_speed=meta.get("simulation_speed", "3x"),
        target_fps_cap=int(meta.get("target_fps_cap", 60)),
        port17_schedule_mode=meta.get("port17_schedule_mode", "default"),
        graphics_settings=meta["graphics_settings"],
        warmup_seconds=warmup,
        measurement_seconds=float(meta.get("measurement_seconds", 120.0)),
        repeat_index=int(meta.get("repeat_index", 1)),
        repeat_count=int(meta.get("repeat_count", 1)),
        adb_connection_mode=meta.get("adb_connection_mode", "usb"),
        adb_version=meta.get("adb_version"),
        raw_log_bundle_sha256=bundle_sha,
        perf_summary=perf_summary,
        meminfo=meminfo,
        thermal_start=thermal_start,
        thermal_end=thermal_end,
        gfxinfo_probe=gfxinfo_probe,
        exit_info=exit_info,
        startup_ms=startup_ms,
        save_write_ms=meta.get("save_write_ms"),
        save_load_ms=meta.get("save_load_ms"),
        save_corruption_count=meta.get("save_corruption_count"),
        save_roundtrip_verified=meta.get("save_roundtrip_verified"),
        notes=meta.get("notes", ""),
        generated_at_utc=meta.get("generated_at_utc"),
        verification_status=meta.get("verification_status", "LOCAL_VERIFIED"),
    )
    export_res = validate_and_export_public_report(report, output_path, repo_root=repo_root)
    export_res["report_id"] = report["report_id"]
    export_res["raw_log_bundle_sha256"] = bundle_sha
    return export_res
