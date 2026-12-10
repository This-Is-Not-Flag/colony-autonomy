"""Unit, dry-run, safety-guard, and failure-path tests for CA Device Lab (`tools/device_lab/`)."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest

REPO_ROOT = Path(__file__).resolve().parent.parent
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from tools.device_lab.adb import (
    SafeAdbClient,
    parse_adb_devices,
    parse_exit_info,
    parse_gfxinfo_framestats_probe,
    parse_meminfo,
    parse_thermal_and_battery,
    redact_serial,
)
from tools.device_lab.agent_rpc import (
    AgentRpcClient,
    AgentSession,
    format_agent_switch_file,
    generate_ephemeral_token,
)
from tools.device_lab.builder import build_port17_test_apk, stage_smoke_test_mod
from tools.device_lab.cli import main as cli_main
from tools.device_lab.command_runner import SubprocessRunner
from tools.device_lab.integrity import verify_port17_checkout, verify_rimworld_installation
from tools.device_lab.models import (
    CommandResult,
    DEFAULT_TEST_PACKAGE,
    LabPaths,
    SafetyPolicy,
    ThermalSnapshot,
    assert_outside_repo,
    validate_test_package,
)
from tools.device_lab.parsers import (
    aggregate_steady_state_samples,
    parse_perf_log_lines,
    parse_smoke_mod_markers,
    parse_startup_ms,
)
from tools.device_lab.redactor import hash_bundle_directory, redact_text
from tools.device_lab.runner import (
    check_thermal_guard,
    cleanup_temporary_device_state,
    format_perftest_config,
    redact_private_bundle_to_public_report,
    run_benchmark_workflow,
    run_smoke_workflow,
)


class FakeCommandRunner:
    """Deterministic stub CommandRunner recording every invocation without touching hardware."""

    def __init__(self, responses: dict[str, CommandResult] | None = None) -> None:
        self.responses = responses or {}
        self.calls: list[list[str]] = []

    def run(self, cmd, *, timeout=30.0, cwd=None, env=None) -> CommandResult:
        cmd_list = [str(c) for c in cmd]
        self.calls.append(cmd_list)
        joined = " ".join(cmd_list)
        for key, result in self.responses.items():
            if key in joined:
                return result
        return CommandResult(command=cmd_list, returncode=0, stdout="", stderr="", duration_s=0.01)


SAMPLE_PERF_LOG = """\
[mobile] main menu 14.8 s after the runtime started
[CA-SmokeTest] loaded version=0.1.0 runtime=10.0.12 rimworld=1.7.4998
[CA-SmokeTest] game_finalize_init program=Playing
[mobile] perf: 58.2 fps, 345 tps (Superfast), frame median 16.8 ms, 99% 21.4, longest 28; main 82% on cpu7 at 2800/3200, render 34% on cpu6 at 2400/2800, process 165%; gc 3/0/0 pause 6 ms, alloc 14.2 MB/s, gen0 at last gc 24.50 MB, promoted 1.10 MB; cap 60 default wait 1.2ms batches 8; scene 1 for 15.0 s
[mobile] perf: 59.4 fps, 358 tps (Superfast), frame median 16.6 ms, 99% 19.2, longest 24; main 84% on cpu7 at 2900/3200, render 32% on cpu6 at 2400/2800, process 162%; gc 4/1/0 pause 9 ms, alloc 12.8 MB/s, gen0 at last gc 28.00 MB, promoted 0.90 MB; cap 60 default wait 1.1ms batches 8; scene 1 for 35.0 s
[mobile] perf: 59.8 fps, 360 tps (Superfast), frame median 16.5 ms, 99% 18.8, longest 22; main 83% on cpu7 at 2900/3200, render 31% on cpu6 at 2400/2800, process 160%; gc 5/0/0 pause 8 ms, alloc 12.4 MB/s, gen0 at last gc 27.50 MB, promoted 0.85 MB; cap 60 default wait 1.0ms batches 8; scene 1 for 40.0 s
[mobile] perf: 59.6 fps, 359 tps (Superfast), frame median 16.7 ms, 99% 19.5, longest 25; main 85% on cpu7 at 2900/3200, render 33% on cpu6 at 2400/2800, process 164%; gc 4/0/1 pause 11 ms, alloc 13.0 MB/s, gen0 at last gc 28.10 MB, promoted 0.95 MB; cap 60 default wait 1.1ms batches 8; scene 1 for 45.0 s
"""


class TestDeviceLabSafetyAndModels(unittest.TestCase):
    def test_refuses_lab_home_inside_tracked_repo_and_protects_personal_package(self) -> None:
        with self.assertRaises(ValueError):
            assert_outside_repo(REPO_ROOT / ".device-lab", REPO_ROOT)
        with self.assertRaises(ValueError):
            validate_test_package("com.local.waylith.port")
        with self.assertRaises(ValueError):
            SafetyPolicy(test_package="com.local.waylith.port")
        self.assertEqual(validate_test_package(DEFAULT_TEST_PACKAGE), DEFAULT_TEST_PACKAGE)

    def test_command_runner_enforces_per_command_timeout(self) -> None:
        runner = SubprocessRunner()
        res = runner.run([sys.executable, "-c", "import time; time.sleep(5)"], timeout=0.4)
        self.assertTrue(res.timed_out)
        self.assertEqual(res.returncode, 124)

    def test_perftest_config_validates_inputs(self) -> None:
        rendered = format_perftest_config(save_name="ca002_tier10", speed=3, camera_size=24.0, camera_x=125, camera_z=125)
        self.assertIn("load ca002_tier10", rendered)
        self.assertIn("speed 3", rendered)
        self.assertIn("camera 24.0 125 125", rendered)
        with self.assertRaises(ValueError):
            format_perftest_config(save_name="../evil_save")
        with self.assertRaises(ValueError):
            format_perftest_config(save_name="ok", speed=9)


class TestDeviceLabIntegrity(unittest.TestCase):
    def test_verify_rimworld_installation_rejects_1_6_and_accepts_1_7(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            rw16 = base / "rw16"
            rw16.mkdir()
            (rw16 / "Version.txt").write_text("1.6.4400 rev100\n", encoding="utf-8")
            for f in ("Assembly-CSharp.dll", "Waylith.dll", "UnityStubs.dll"):
                (rw16 / f).write_bytes(b"placeholder-unit-test")
            harmony = base / "0Harmony.dll"
            harmony.write_bytes(b"placeholder-harmony")

            res16 = verify_rimworld_installation(rw16, harmony, repo_root=REPO_ROOT)
            self.assertFalse(res16["ok"])
            self.assertEqual(res16["status"], "LOCAL_REQUIRED")

            rw17 = base / "rw17"
            rw17.mkdir()
            (rw17 / "Version.txt").write_text("1.7.4998 rev312\n", encoding="utf-8")
            for f in ("Assembly-CSharp.dll", "Waylith.dll", "UnityStubs.dll"):
                (rw17 / f).write_bytes(b"placeholder-unit-test")

            res17 = verify_rimworld_installation(rw17, harmony, repo_root=REPO_ROOT)
            self.assertTrue(res17["ok"])
            self.assertEqual(res17["detected_version"], "1.7.4998")
            self.assertIn("0Harmony.dll", res17["input_digests"])

    def test_verify_port17_checkout_missing_and_dirty_policy(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            missing = Path(tmp) / "nonexistent-port17"
            res = verify_port17_checkout(missing, repo_root=REPO_ROOT)
            self.assertFalse(res["ok"])
            self.assertEqual(res["status"], "LOCAL_REQUIRED")
            self.assertFalse(res["official_evidence_eligible"])


class TestDeviceLabAdbAndTelemetry(unittest.TestCase):
    def test_device_selection_fail_closed_cases(self) -> None:
        # 0 devices -> LOCAL_REQUIRED
        adb_empty = SafeAdbClient("adb", runner=FakeCommandRunner({"devices -l": CommandResult(["adb"], 0, "List of devices attached\n\n", "", 0.01)}))
        sel_empty = adb_empty.select_device()
        self.assertFalse(sel_empty["ok"])
        self.assertEqual(sel_empty["status"], "LOCAL_REQUIRED")

        # Unauthorized device -> BLOCKED
        adb_unauth = SafeAdbClient(
            "adb",
            runner=FakeCommandRunner({"devices -l": CommandResult(["adb"], 0, "List of devices attached\nABC123 unauthorized transport_id:1\n", "", 0.01)}),
        )
        sel_unauth = adb_unauth.select_device()
        self.assertFalse(sel_unauth["ok"])
        self.assertEqual(sel_unauth["status"], "BLOCKED")

        # Multiple devices without --serial -> BLOCKED
        multi_out = "List of devices attached\nDEV1 device model:Pixel\nDEV2 device model:OnePlus\n"
        adb_multi = SafeAdbClient("adb", runner=FakeCommandRunner({"devices -l": CommandResult(["adb"], 0, multi_out, "", 0.01)}))
        sel_multi = adb_multi.select_device()
        self.assertFalse(sel_multi["ok"])
        self.assertEqual(sel_multi["status"], "BLOCKED")
        sel_explicit = adb_multi.select_device("DEV2")
        self.assertTrue(sel_explicit["ok"])
        self.assertEqual(sel_explicit["serial_redacted"], redact_serial("DEV2"))

    def test_protected_package_and_prohibited_mutations_are_blocked(self) -> None:
        adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=FakeCommandRunner())
        with self.assertRaises(ValueError):
            adb.install_test_apk("SER1", "test.apk", "com.local.waylith.port")
        with self.assertRaises(PermissionError):
            adb.push_isolated_file("SER1", "a.txt", "/sdcard/Android/data/com.local.waylith.port/files/a.txt", DEFAULT_TEST_PACKAGE)
        with self.assertRaises(PermissionError):
            adb.shell_read("SER1", "su -c id")
        with self.assertRaises(PermissionError):
            adb.shell_read("SER1", "settings put global airplane_mode_on 1")
        with self.assertRaises(PermissionError):
            adb.shell_read("SER1", "pm clear com.local.waylith.port")

        # Unapproved writes blocked even on isolated test package
        adb_ro = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=False), runner=FakeCommandRunner())
        with self.assertRaises(PermissionError):
            adb_ro.launch_test_app("SER1", DEFAULT_TEST_PACKAGE)

    def test_mali_g720_risk_detection_and_telemetry_parsers(self) -> None:
        responses = {
            "getprop ro.product.model": CommandResult([], 0, "TestPhone-MTK\n", "", 0.01),
            "getprop ro.product.manufacturer": CommandResult([], 0, "TestOEM\n", "", 0.01),
            "getprop ro.soc.model": CommandResult([], 0, "MT6989\n", "", 0.01),
            "getprop ro.product.cpu.abi": CommandResult([], 0, "arm64-v8a\n", "", 0.01),
            "getprop ro.product.cpu.abilist": CommandResult([], 0, "arm64-v8a,armeabi-v7a\n", "", 0.01),
            "getprop ro.build.version.release": CommandResult([], 0, "14\n", "", 0.01),
            "getprop ro.build.version.sdk": CommandResult([], 0, "34\n", "", 0.01),
            "cat /proc/meminfo": CommandResult([], 0, "MemTotal:       12288000 kB\n", "", 0.01),
            "df -k /sdcard": CommandResult([], 0, "Filesystem 1K-blocks Used Available Use%\n/dev/fuse 100000000 20000000 80000000 20%\n", "", 0.01),
            "dumpsys SurfaceFlinger": CommandResult([], 0, "GLES: ARM, Mali-G720-Immortalis MC12, OpenGL ES 3.2 v1.r47p0\n", "", 0.01),
            "pm list features": CommandResult([], 0, "feature:android.hardware.vulkan.version=4206592\n", "", 0.01),
        }
        adb = SafeAdbClient("adb", runner=FakeCommandRunner(responses))
        profile = adb.discover_device_profile("RAW_SERIAL_SECRET")
        self.assertTrue(profile.arm64_compatible)
        self.assertTrue(profile.sdk_compatible)
        self.assertTrue(profile.mali_g720_risk_detected)
        self.assertEqual(profile.vulkan_api_version, "1.3.0")
        self.assertNotIn("RAW_SERIAL_SECRET", profile.serial_redacted)

        # Vulkan empty gfxinfo framestats must fail closed to unsupported
        gfx_empty = parse_gfxinfo_framestats_probe("---PROFILEDATA---\nFlags,IntendedVsync,Vsync\n---PROFILEDATA---\n")
        self.assertFalse(gfx_empty.supported)
        self.assertEqual(gfx_empty.sample_rows, 0)

        # Meminfo, thermal, and exit-info parsers
        mem = parse_meminfo("  Native Heap   512000\n  Graphics   262144\nTOTAL PSS:   2048000   TOTAL RSS:   2560000\n")
        self.assertEqual(mem.android_pss_mib, 2000.0)
        self.assertEqual(mem.native_heap_mib, 500.0)
        self.assertEqual(mem.gpu_allocated_mib, 256.0)

        therm = parse_thermal_and_battery("Current Status: 3\n", "  USB powered: true\n  temperature: 438\n  Charge counter: 3200000\n")
        guard = check_thermal_guard(therm, SafetyPolicy(), is_start=False)
        self.assertTrue(guard["abort_required"])

        # Missing exit-info must remain None (never default to 0)
        exit_missing = parse_exit_info("", DEFAULT_TEST_PACKAGE)
        self.assertFalse(exit_missing.verified)
        self.assertIsNone(exit_missing.crash_count)
        self.assertIsNone(exit_missing.anr_count)

        exit_clean = parse_exit_info("ApplicationExitInfo #0: reason=USER_REQUESTED\n", DEFAULT_TEST_PACKAGE)
        self.assertTrue(exit_clean.verified)
        self.assertEqual(exit_clean.crash_count, 0)
        self.assertEqual(exit_clean.anr_count, 0)


class TestAgentRpcLoopbackAndCleanup(unittest.TestCase):
    def test_rejects_non_loopback_host_and_short_token(self) -> None:
        with self.assertRaises(ValueError):
            AgentRpcClient(host="0.0.0.0", port=18765, token=generate_ephemeral_token())
        with self.assertRaises(ValueError):
            AgentRpcClient(host="127.0.0.1", port=18765, token="short")
        with self.assertRaises(ValueError):
            format_agent_switch_file(18765, "too_short")

    def test_loopback_rpc_roundtrip_and_guaranteed_session_cleanup_on_error(self) -> None:
        token = generate_ephemeral_token()
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.bind(("127.0.0.1", 0))
        port = srv.getsockname()[1]
        srv.listen(2)

        def _serve_once() -> None:
            conn, _ = srv.accept()
            with conn:
                line = conn.recv(4096).decode("utf-8").strip()
                req = json.loads(line)
                if req.get("token") != token:
                    resp = {"ok": False, "error": "wrong token"}
                elif req.get("cmd") == "ping":
                    resp = {"ok": True, "program": "Playing", "loading": False, "frame": 42}
                else:
                    resp = {"ok": True, "saved": req.get("args", {}).get("name")}
                conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))

        t = threading.Thread(target=_serve_once, daemon=True)
        t.start()
        try:
            client = AgentRpcClient(host="127.0.0.1", port=port, token=token, timeout_s=3.0)
            resp = client.ping()
            self.assertTrue(resp["ok"])
            self.assertEqual(resp["program"], "Playing")
        finally:
            t.join(timeout=2.0)
            srv.close()

        # Verify AgentSession removes agent.txt and adb forward even when inner block raises
        fake_runner = FakeCommandRunner()
        adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=fake_runner)
        with self.assertRaises(RuntimeError):
            with AgentSession(adb, serial="SER1", package_id=DEFAULT_TEST_PACKAGE, local_port=18766, remote_port=18766):
                raise RuntimeError("simulated mid-session failure")

        joined_calls = [" ".join(c) for c in fake_runner.calls]
        self.assertTrue(any("rm -f /sdcard/Android/data/com.local.waylith.port.calab/files/game/agent.txt" in c for c in joined_calls))
        self.assertTrue(any("forward --remove tcp:18766" in c for c in joined_calls))


class TestPerfParsersAndRedactionPipeline(unittest.TestCase):
    def test_perf_and_smoke_parsers_and_public_report_validation(self) -> None:
        samples = parse_perf_log_lines(SAMPLE_PERF_LOG)
        self.assertEqual(len(samples), 4)
        self.assertEqual(parse_startup_ms(SAMPLE_PERF_LOG), 14800.0)

        smoke = parse_smoke_mod_markers(SAMPLE_PERF_LOG)
        self.assertTrue(smoke["mod_loaded"])
        self.assertTrue(smoke["game_finalize_init_observed"])
        self.assertEqual(smoke["rimworld_version"], "1.7.4998")

        agg = aggregate_steady_state_samples(samples, warmup_seconds=30.0)
        self.assertEqual(agg["samples_total"], 4)
        self.assertEqual(agg["samples_steady_state"], 3)
        self.assertEqual(agg["avg_fps"], 59.6)
        self.assertEqual(agg["actual_tps"], 359.0)
        # Stock PortMobile.Perf omits p95 and spike counts -> must remain explicit None
        self.assertIsNone(agg["frame_time_ms"]["p95"])
        self.assertIsNone(agg["frame_time_ms"]["spike_count_over_33ms"])
        self.assertIsNone(agg["gc"]["max_pause_ms"])

        # Privacy redaction strips usernames, serials, tokens, IPs, MACs, SteamIDs, saves
        synthetic_tok = "gh" + "p_" + ("a1b2c3d4" * 5)
        raw_sensitive = (
            r"Path C:\Users\alice\RimWorld\MyColony.rws serial=ZX998877 "
            f"ip=192.168.1.42 mac=AA:BB:CC:DD:EE:FF token={synthetic_tok} "
            "steam=76561198012345678"
        )
        redacted = redact_text(raw_sensitive, serials=["ZX998877"])
        for leak in ("alice", "ZX998877", "192.168.1.42", "AA:BB:CC:DD:EE:FF", synthetic_tok[:8], "76561198012345678", "MyColony.rws"):
            self.assertNotIn(leak, redacted)

        # Full private-bundle -> redacted schema v1.1.0 public JSON export
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            bundle = root / "private_run"
            bundle.mkdir()
            (bundle / "logcat_port17.txt").write_text(SAMPLE_PERF_LOG, encoding="utf-8")

            meta = {
                "report_id": "ca002-unit-test-baseline-10p",
                "generated_at_utc": "2026-12-11T00:00:00Z",
                "package_id": DEFAULT_TEST_PACKAGE,
                "artifact_sha256": "sha256:" + ("a" * 64),
                "upstream_commit": "26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac",
                "ca_commit": "35f21fbdbf10004aca201d5499a154e22d220b6f",
                "rimworld_version": "1.7.4998",
                "dotnet_runtime_version": "10.0.12",
                "active_dlcs": [],
                "active_mods": [],
                "scenario_id": "ca002-normal-10p",
                "scenario_category": "normal_operation",
                "population_tier": 10,
                "pawn_count": 10,
                "animal_count": 2,
                "map_size": "250x250",
                "save_id_hash": "sha256:" + ("b" * 64),
                "simulation_speed": "3x",
                "target_fps_cap": 60,
                "port17_schedule_mode": "default",
                "graphics_settings": {
                    "render_resolution_px": "2400x1080",
                    "ui_scale": 1.0,
                    "plant_wind_sway": True,
                    "texture_compression_astc": False,
                    "camera_zoom_tier": "middle",
                },
                "warmup_seconds": 30.0,
                "measurement_seconds": 120.0,
                "repeat_index": 1,
                "repeat_count": 1,
                "adb_connection_mode": "usb",
                "adb_version": "1.0.41",
                "device": {
                    "serial_redacted": redact_serial("UNIT_TEST_ONLY"),
                    "model": "UnitTest-ARM64",
                    "soc": "Snapdragon-Test",
                    "ram_mib": 12288,
                    "android_version": "14",
                    "gpu_model": "Adreno-Test",
                    "gpu_driver_version": "512.744.0",
                    "vulkan_api_version": "1.3.0",
                },
                "meminfo": {"android_pss_mib": 2150.5, "native_heap_mib": 420.0, "gpu_allocated_mib": 510.0, "process_rss_mib": 2610.0},
                "thermal_start": {"thermal_status": 0, "battery_temp_celsius": 30.5, "usb_powered": True, "charge_counter_uah": 4000000},
                "thermal_end": {"thermal_status": 0, "battery_temp_celsius": 34.0, "usb_powered": True, "charge_counter_uah": 4000000},
                "gfxinfo_probe": {"supported": False, "sample_rows": 0, "reason": "Empty Vulkan PROFILEDATA."},
                "exit_info": {"crash_count": 0, "anr_count": 0, "native_crash_count": 0, "verified": True},
                "save_corruption_count": 0,
                "save_roundtrip_verified": True,
            }
            meta_file = root / "meta.json"
            meta_file.write_text(json.dumps(meta), encoding="utf-8")
            out_file = root / "public" / "baseline.json"

            export_res = redact_private_bundle_to_public_report(
                private_bundle_dir=bundle,
                metadata_file=meta_file,
                output_path=out_file,
                repo_root=REPO_ROOT,
            )
            self.assertTrue(export_res["ok"], msg=f"Unexpected errors: {export_res['errors']}")
            self.assertTrue(export_res["written"])
            # Baseline-only report must never claim physical AI qualification
            self.assertFalse(export_res["gate_evaluation"]["qualifies_android_performance"])
            self.assertEqual(export_res["gate_evaluation"]["tps_regression_gate"], "NOT_APPLICABLE")
            self.assertEqual(export_res["gate_evaluation"]["memory_delta_gate"], "NOT_APPLICABLE")
            self.assertEqual(export_res["gate_evaluation"]["stability_gate"], "PASS")
            self.assertEqual(export_res["gate_evaluation"]["save_integrity_gate"], "PASS")

            emitted = json.loads(out_file.read_text(encoding="utf-8"))
            self.assertIsNone(emitted["metrics"]["thermal_and_power"]["battery_drain_mah"])
            self.assertEqual(emitted["metadata"]["evidence_provenance"]["raw_log_bundle_sha256"], hash_bundle_directory(bundle))


class TestDryRunAndFailurePathsWithoutHardware(unittest.TestCase):
    def test_build_smoke_benchmark_cleanup_dry_runs_and_thermal_abort(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            lab_paths = LabPaths(lab_home=Path(tmp) / "lab")
            policy = SafetyPolicy()

            b_res = build_port17_test_apk(
                lab_paths=lab_paths, policy=policy, rimworld_dir=None, harmony_dll=None, repo_root=REPO_ROOT, dry_run=True
            )
            self.assertTrue(b_res["ok"])
            self.assertEqual(b_res["status"], "NOT_TESTED")
            self.assertFalse(b_res["apk_built"])
            self.assertEqual(len(b_res["planned_steps"]), 9)

            b_live = build_port17_test_apk(
                lab_paths=lab_paths, policy=policy, rimworld_dir=None, harmony_dll=None, repo_root=REPO_ROOT, dry_run=False
            )
            self.assertFalse(b_live["ok"])
            self.assertEqual(b_live["status"], "LOCAL_REQUIRED")
            self.assertFalse(b_live["apk_built"])

            m_res = stage_smoke_test_mod(lab_paths=lab_paths, rimworld_dir=None, repo_root=REPO_ROOT, dry_run=True)
            self.assertTrue(m_res["ok"])
            self.assertFalse(m_res["mod_built"])

            s_dry = run_smoke_workflow(None, lab_paths=lab_paths, policy=policy, dry_run=True, repo_root=REPO_ROOT)
            self.assertTrue(s_dry["ok"])
            self.assertEqual(s_dry["status"], "NOT_TESTED")

            s_live = run_smoke_workflow(None, lab_paths=lab_paths, policy=policy, dry_run=False, repo_root=REPO_ROOT)
            self.assertFalse(s_live["ok"])
            self.assertEqual(s_live["status"], "LOCAL_REQUIRED")

            # Thermal abort at start before any write
            hot_responses = {
                "devices -l": CommandResult([], 0, "List of devices attached\nSER_HOT device\n", "", 0.01),
                "dumpsys thermalservice": CommandResult([], 0, "Current Status: 3\n", "", 0.01),
                "dumpsys battery": CommandResult([], 0, "  USB powered: true\n  temperature: 445\n", "", 0.01),
            }
            hot_adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=FakeCommandRunner(hot_responses))
            bench_hot = run_benchmark_workflow(
                hot_adb,
                lab_paths=lab_paths,
                policy=SafetyPolicy(authorize_device_writes=True),
                scenario_id="ca002-hot",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="hot_save",
                dry_run=False,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(bench_hot["ok"])
            self.assertEqual(bench_hot["status"], "BLOCKED")
            self.assertTrue(bench_hot["aborted_for_thermal"])

            c_dry = cleanup_temporary_device_state(None, serial=None, policy=policy, dry_run=True)
            self.assertTrue(c_dry["ok"])
            self.assertEqual(len(c_dry["planned_removals"]), 4)

    def test_cli_dry_run_and_personal_package_refusal_exit_codes(self) -> None:
        import contextlib
        import io

        with tempfile.TemporaryDirectory() as tmp:
            lab_home = str(Path(tmp) / "cli_lab")
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(cli_main(["--lab-home", lab_home, "preflight", "--public-safe", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "build", "--dry-run", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "smoke", "--dry-run", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "benchmark", "--dry-run", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "cleanup", "--dry-run", "--json"]), 0)
                # Refusing personal package must exit non-zero (2)
                self.assertEqual(
                    cli_main(["--lab-home", lab_home, "build", "--dry-run", "--test-package", "com.local.waylith.port"]),
                    2,
                )


if __name__ == "__main__":
    unittest.main()
