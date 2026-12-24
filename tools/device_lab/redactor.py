"""Privacy redaction pipeline and schema-v1.1.0 public-safe benchmark report emitter."""

from __future__ import annotations

from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import re
import sys
from typing import Any

from . import DEVICE_LAB_VERSION
from .adb import redact_serial
from .integrity import load_port17_lock
from .models import (
    DeviceProfile,
    ExitInfoResult,
    GfxinfoProbeResult,
    MeminfoSnapshot,
    REPO_ROOT,
    ThermalSnapshot,
    validate_physical_device_profile,
    validate_test_package,
)
from .parsers import nominal_target_tps

# Import foundation validators directly without modifying them
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))
from tools import scan_restricted, schema_validator  # noqa: E402

WIN_USER_PATH_RE = re.compile(r"[A-Za-z]:\\Users\\[^\\\s\"'<>|]+(?:\\[^\s\"'<>|]*)?")
UNIX_USER_PATH_RE = re.compile(r"/(?:home|Users)/[^/\s\"'<>|]+(?:/[^\s\"'<>|]*)?")
IPV4_RE = re.compile(r"\b(?!127\.0\.0\.1\b)(?:[0-9]{1,3}\.){3}[0-9]{1,3}\b")
MAC_ADDR_RE = re.compile(r"\b(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\b")
STEAM_ID64_RE = re.compile(r"\b7656119[0-9]{10}\b")
GH_TOKEN_RE = re.compile(r"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,255}\b|\bgithub_pat_[A-Za-z0-9_]{30,255}\b")
AGENT_TOKEN_LINE_RE = re.compile(r'("token"\s*:\s*")[^"]+(")')
SSID_RE = re.compile(r"(SSID\s*[:=]\s*)[^\s,;]+", re.IGNORECASE)
SAVE_RWS_RE = re.compile(r"[^\s/\\]+\.rws(?:\.old)?", re.IGNORECASE)


def redact_text(
    text: str,
    *,
    serials: list[str] | None = None,
    extra_secrets: list[str] | None = None,
) -> str:
    """Strip usernames, local paths, device serials, tokens, IPs, MACs, SSIDs, and save names."""
    out = text
    for serial in serials or []:
        if serial:
            out = out.replace(serial, redact_serial(serial))
    for secret in extra_secrets or []:
        if secret:
            out = out.replace(secret, "<REDACTED_SECRET>")
    out = GH_TOKEN_RE.sub("<REDACTED_TOKEN>", out)
    out = AGENT_TOKEN_LINE_RE.sub(r"\1<REDACTED_TOKEN>\2", out)
    out = WIN_USER_PATH_RE.sub("<LOCAL_USER_PATH>", out)
    out = UNIX_USER_PATH_RE.sub("<LOCAL_USER_PATH>", out)
    out = MAC_ADDR_RE.sub("<REDACTED_MAC>", out)
    out = IPV4_RE.sub("<REDACTED_IP>", out)
    out = STEAM_ID64_RE.sub("<REDACTED_STEAM_ID>", out)
    out = SSID_RE.sub(r"\1<REDACTED_SSID>", out)
    out = SAVE_RWS_RE.sub("<REDACTED_SAVE>.rws", out)
    return out


def hash_bundle_directory(bundle_dir: Path) -> str:
    """Compute a deterministic SHA-256 digest over all files inside a private raw log bundle."""
    digest = hashlib.sha256()
    files = sorted(p for p in bundle_dir.rglob("*") if p.is_file())
    if not files:
        raise ValueError(f"Cannot hash empty raw log bundle directory: {bundle_dir}")
    for path in files:
        rel = path.relative_to(bundle_dir).as_posix().encode("utf-8")
        digest.update(rel + b"\x00")
        with path.open("rb") as handle:
            for chunk in iter(lambda: handle.read(65536), b""):
                digest.update(chunk)
        digest.update(b"\x00")
    return f"sha256:{digest.hexdigest()}"


def _default_modprep_rules_version(repo_root: Path = REPO_ROOT) -> int:
    try:
        lock = load_port17_lock(repo_root)
        return int(lock.get("runtime_target", {}).get("modprep_rules_version", 14))
    except Exception:  # noqa: BLE001
        return 14


def build_baseline_benchmark_report(
    *,
    report_id: str,
    device: DeviceProfile,
    package_id: str,
    artifact_sha256: str,
    upstream_commit: str,
    ca_commit: str,
    rimworld_version: str,
    dotnet_runtime_version: str,
    active_dlcs: list[str],
    active_mods: list[str],
    scenario_id: str,
    scenario_category: str,
    population_tier: int,
    pawn_count: int,
    animal_count: int,
    map_size: str,
    save_id_hash: str,
    simulation_speed: str,
    target_fps_cap: int,
    port17_schedule_mode: str,
    graphics_settings: dict[str, Any],
    warmup_seconds: float,
    measurement_seconds: float,
    repeat_index: int,
    repeat_count: int,
    adb_connection_mode: str,
    adb_version: str | None,
    raw_log_bundle_sha256: str,
    perf_summary: dict[str, Any],
    meminfo: MeminfoSnapshot,
    thermal_start: ThermalSnapshot,
    thermal_end: ThermalSnapshot,
    gfxinfo_probe: GfxinfoProbeResult,
    exit_info: ExitInfoResult,
    peak_temp_celsius: float | None = None,
    modprep_rules_version: int | None = None,
    startup_ms: float | None = None,
    save_write_ms: float | None = None,
    save_load_ms: float | None = None,
    save_corruption_count: int | None = None,
    save_roundtrip_verified: bool | None = None,
    notes: str = "",
    generated_at_utc: str | None = None,
    verification_status: str = "LOCAL_VERIFIED",
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    """Assemble a redacted, schema-v1.1.0-compliant baseline-only physical Android benchmark report.

    Fail-closed contract: never substitutes fake `4096` MiB RAM or `'Unknown...'` hardware strings,
    and rejects non-ARM64, virtualized, or incomplete device profiles.
    """
    safe_pkg = validate_test_package(package_id)
    hw_errors = validate_physical_device_profile(device)
    if hw_errors:
        raise ValueError("Refused report generation with unverified/incomplete device hardware: " + "; ".join(hw_errors))

    assert (
        device.model is not None
        and device.soc is not None
        and device.ram_mib is not None
        and device.android_version is not None
        and device.cpu_abi == "arm64-v8a"
    )

    timestamp = generated_at_utc or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    eff_modprep_version = (
        modprep_rules_version if modprep_rules_version is not None else _default_modprep_rules_version(repo_root)
    )

    unmeasured: list[str] = list(perf_summary.get("unmeasured_reasons", []))
    unmeasured.append("Baseline-only CA-002 run: AI overhead delta and ai_budget fields are NOT_APPLICABLE (left null).")
    unmeasured.append("gpu_usage_pct is left null because non-root OEM Android restricts GPU busy sysfs counters.")

    if not gfxinfo_probe.supported:
        unmeasured.append(gfxinfo_probe.reason)

    battery_drain_mah: float | None = None
    avg_power_mw: float | None = None
    if adb_connection_mode == "wifi_unplugged":
        thermal_power_source = "adb_thermalservice_and_battery_unplugged"
        if (
            thermal_start.charge_counter_uah is not None
            and thermal_end.charge_counter_uah is not None
            and thermal_start.charge_counter_uah >= thermal_end.charge_counter_uah
        ):
            battery_drain_mah = round((thermal_start.charge_counter_uah - thermal_end.charge_counter_uah) / 1000.0, 3)
        else:
            unmeasured.append("battery_drain_mah unavailable from BatteryManager CHARGE_COUNTER delta.")
        unmeasured.append("avg_power_mw unavailable without calibrated battery voltage/current integration.")
    else:
        thermal_power_source = "adb_thermalservice_usb_powered"
        unmeasured.append("USB-powered ADB run: battery_drain_mah and avg_power_mw are intentionally null per protocol.")

    live_mem_ok = bool(meminfo.captured_while_running and meminfo.android_pss_mib is not None)
    if not live_mem_ok:
        unmeasured.append("memory_mib.android_pss unavailable while target process was running.")
    if not exit_info.verified:
        unmeasured.append(exit_info.reason or "stability crash/ANR counts could not be verified via exit-info.")
    if save_roundtrip_verified is None:
        unmeasured.append("save_roundtrip_verified was not executed in this run.")

    observed_temps = [
        t
        for t in (thermal_start.battery_temp_celsius, thermal_end.battery_temp_celsius, peak_temp_celsius)
        if t is not None
    ]
    resolved_peak_temp: float | None = max(observed_temps) if observed_temps else None

    steady_samples = int(perf_summary.get("samples_steady_state", 0))
    frame_source = "port17_perf_frametimes" if steady_samples > 0 else "not_measured"
    tps_source = "port17_perf_ticks_delta" if perf_summary.get("actual_tps") is not None else "not_measured"
    memory_source = "adb_dumpsys_meminfo_and_gc" if live_mem_ok else "not_measured"

    base_note = (
        notes.strip()
        or "CA-002 stock Port17 baseline measurement collected via CA Device Lab. Baseline-only AI delta is NOT_APPLICABLE."
    )
    interval_summary = perf_summary.get("interval_frame_time_summary_ms")
    if isinstance(interval_summary, dict) and int(interval_summary.get("interval_count", 0)) > 1:
        base_note += (
            f" 5s-interval PortMobile.Perf frame summary ({interval_summary['interval_count']} intervals, not pooled): "
            f"median_of_interval_p50={interval_summary['median_of_interval_p50_ms']} ms, "
            f"median_of_interval_p99={interval_summary['median_of_interval_p99_ms']} ms, "
            f"max_of_interval_p99={interval_summary['max_of_interval_p99_ms']} ms."
        )

    report: dict[str, Any] = {
        "schema_version": "1.1.0",
        "report_id": report_id,
        "generated_at_utc": timestamp,
        "benchmark_class": "controlled_overhead",
        "verification_status": verification_status,
        "is_synthetic_fixture": False,
        "metadata": {
            "execution_environment": {
                "platform_kind": "physical_android_arm64",
                "host_os": "android",
                "cpu_arch": device.cpu_abi,
            },
            "device": {
                "model": device.model,
                "soc": device.soc,
                "ram_mib": device.ram_mib,
                "android_version": device.android_version,
                "gpu_model": device.gpu_model,
                "gpu_driver_version": device.gpu_driver_version,
                "vulkan_api_version": device.vulkan_api_version,
                "device_alias_redacted": device.serial_redacted,
            },
            "build_artifact": {
                "artifact_kind": "port17_sideload_apk",
                "build_configuration": "Release",
                "package_id": safe_pkg,
                "artifact_sha256": artifact_sha256,
                "modprep_rules_version": eff_modprep_version,
            },
            "software": {
                "rimworld_version": rimworld_version,
                "upstream_repo": "https://github.com/samilry/rimworld-android-port",
                "upstream_commit": upstream_commit,
                "ca_commit": ca_commit,
                "dotnet_runtime_version": dotnet_runtime_version,
                "active_dlcs": active_dlcs,
                "active_mods": active_mods,
                "mod_count": len(active_mods),
            },
            "workload": {
                "scenario_id": scenario_id,
                "scenario_category": scenario_category,
                "population_tier": population_tier,
                "pawn_count": pawn_count,
                "animal_count": animal_count,
                "map_size": map_size,
                "save_id_hash": save_id_hash,
                "simulation_speed": simulation_speed,
                "target_fps_cap": target_fps_cap,
                "port17_schedule_mode": port17_schedule_mode,
                "ca_performance_profile": "balanced",
                "ca_autonomy_mode": "classic",
                "ca_strategic_profile": "NONE",
                "graphics_settings": graphics_settings,
            },
            "measurement_sources": {
                "frame_timing_source": frame_source,
                "tps_source": tps_source,
                "memory_source": memory_source,
                "thermal_power_source": thermal_power_source,
            },
            "protocol": {
                "thermal_start_celsius": thermal_start.battery_temp_celsius,
                "thermal_start_status": thermal_start.thermal_status,
                "warmup_seconds": warmup_seconds,
                "measurement_seconds": measurement_seconds,
                "repeat_index": repeat_index,
                "repeat_count": repeat_count,
                "aggregation_method": "single_run" if repeat_count == 1 else "interleaved_abab_median_iqr",
                "adb_connection_mode": adb_connection_mode,
                "tool_versions": {
                    "collector": f"ca-device-lab/{DEVICE_LAB_VERSION}",
                    "validator": "tools/schema_validator.py:1.1.0",
                    "adb": adb_version,
                    "perfetto": None,
                    "simpleperf": None,
                },
            },
            "evidence_provenance": {
                "collector_execution_host": "local_owner_workstation",
                "raw_log_bundle_sha256": raw_log_bundle_sha256,
                "port17_perf_samples_captured": steady_samples,
            },
        },
        "comparison": {
            "comparison_role": "baseline_only",
            "allowed_difference_scope": "none_baseline_only",
            "baseline_report_id": None,
            "baseline_verification_status": None,
            "baseline_is_synthetic_fixture": None,
            "baseline_device_alias_redacted": None,
            "baseline_gpu_driver_version": None,
            "baseline_ca_commit": None,
            "baseline_upstream_commit": None,
            "baseline_artifact_sha256": None,
            "baseline_build_configuration": None,
            "baseline_rimworld_version": None,
            "baseline_dotnet_runtime_version": None,
            "baseline_active_dlcs": None,
            "baseline_active_mods": None,
            "baseline_autonomy_mode": None,
            "workload_identity_matched": None,
            "baseline_scenario_id": None,
            "baseline_save_id_hash": None,
            "baseline_simulation_speed": None,
            "baseline_target_fps_cap": None,
            "baseline_port17_schedule_mode": None,
            "baseline_graphics_settings": None,
            "baseline_thermal_start_celsius": None,
            "baseline_measurement_seconds": None,
            "pairing_method": "none_baseline_only",
            "paired_repeat_count": repeat_count,
            "aggregation_statistic": "single_run" if repeat_count == 1 else "median",
            "memory_comparison_metric": "android_pss",
            "baseline_measurements": None,
        },
        "metrics": {
            "avg_fps": perf_summary.get("avg_fps"),
            "frame_time_ms": perf_summary["frame_time_ms"],
            "actual_tps": perf_summary.get("actual_tps"),
            "target_tps": nominal_target_tps(simulation_speed),
            "tick_duration_ms": {"mean": None, "p95": None, "p99": None},
            "cpu_usage_pct": perf_summary["cpu_usage_pct"],
            "gpu_usage_pct": None,
            "memory_mib": {
                "android_pss": meminfo.android_pss_mib if live_mem_ok else None,
                "process_rss": meminfo.process_rss_mib if live_mem_ok else None,
                "managed_heap": None,
                "native_heap": meminfo.native_heap_mib if live_mem_ok else None,
                "gpu_allocated": meminfo.gpu_allocated_mib if live_mem_ok else None,
                "steady_state_ai_delta": None,
            },
            "gc": perf_summary["gc"],
            "thermal_and_power": {
                "end_thermal_status": thermal_end.thermal_status,
                "start_temp_celsius": thermal_start.battery_temp_celsius,
                "peak_temp_celsius": resolved_peak_temp,
                "battery_drain_mah": battery_drain_mah,
                "avg_power_mw": avg_power_mw,
            },
            "lifecycle_durations_ms": {
                "startup": startup_ms,
                "def_and_mod_load": None,
                "save_write": save_write_ms,
                "save_load": save_load_ms,
            },
            "stability": {
                "crash_count": exit_info.crash_count if exit_info.verified else None,
                "anr_count": exit_info.anr_count if exit_info.verified else None,
                "save_corruption_count": save_corruption_count,
                "save_roundtrip_verified": save_roundtrip_verified,
            },
            "ai_budget": {
                "mean_tick_overhead_us": None,
                "p99_tick_overhead_us": None,
                "max_tick_overhead_us": None,
                "max_frame_cumulative_ai_us": None,
                "tps_regression_pct": None,
            },
        },
        "variance_and_limitations": {
            "redaction_applied": True,
            "unmeasured_metrics_reasons": unmeasured,
            "notes": redact_text(base_note),
        },
    }
    return report


def validate_and_export_public_report(
    report: dict[str, Any],
    output_path: Path,
    *,
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    """Validate report against schema v1.1.0 + restricted-content scan before writing public JSON."""
    schema_path = repo_root / "schemas" / "benchmark-report.schema.json"
    schema = schema_validator.parse_strict_json(schema_path.read_text(encoding="utf-8"))
    schema_errors = schema_validator.validate_json_schema(report, schema)
    semantic_errors = schema_validator.validate_benchmark_semantics(report) if not schema_errors else []
    gate_eval = schema_validator.evaluate_provisional_targets(report, schema=schema)

    serialized = json.dumps(report, indent=2, sort_keys=False) + "\n"
    path_findings = scan_restricted.check_relative_path(output_path.name)
    payload_findings = path_findings + scan_restricted.check_content_bytes(
        output_path.name, serialized.encode("utf-8")
    )

    all_errors = list(schema_errors) + list(semantic_errors)
    if payload_findings:
        all_errors.extend(f"restricted_content:{f['rule']}: {f['detail']}" for f in payload_findings)

    if all_errors:
        return {
            "ok": False,
            "written": False,
            "output_path": str(output_path),
            "errors": all_errors,
            "gate_evaluation": gate_eval,
        }

    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(serialized, encoding="utf-8")
    return {
        "ok": True,
        "written": True,
        "output_path": str(output_path),
        "errors": [],
        "gate_evaluation": gate_eval,
    }
