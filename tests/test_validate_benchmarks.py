from __future__ import annotations

import copy
from pathlib import Path
import sys
import tempfile
from typing import Any
import unittest
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT))

from tools import validate_benchmarks as vb_mod  # noqa: E402
from tools.schema_validator import (  # noqa: E402
    SUPPORTED_SCHEMA_KEYWORDS,
    evaluate_provisional_targets,
    parse_strict_json,
    validate_benchmark_semantics,
    validate_json_schema,
    validate_schema_definition,
)
from tools.validate_benchmarks import run_benchmark_validation, validate_report_file  # noqa: E402


def _collect_keywords_used(node: Any) -> set[str]:
    used: set[str] = set()
    if isinstance(node, dict):
        for k, v in node.items():
            used.add(k)
            if k == "properties" and isinstance(v, dict):
                for sub in v.values():
                    used.update(_collect_keywords_used(sub))
            elif k == "$defs" and isinstance(v, dict):
                for sub in v.values():
                    used.update(_collect_keywords_used(sub))
            elif k in ("items", "additionalProperties") and isinstance(v, dict):
                used.update(_collect_keywords_used(v))
            elif k in ("allOf", "anyOf", "oneOf") and isinstance(v, list):
                for sub in v:
                    used.update(_collect_keywords_used(sub))
    return used


class TestValidateBenchmarks(unittest.TestCase):
    def setUp(self) -> None:
        self.schema = parse_strict_json(
            (REPO_ROOT / "schemas" / "benchmark-report.schema.json").read_text(encoding="utf-8")
        )
        self.valid_fixture = parse_strict_json(
            (REPO_ROOT / "fixtures" / "benchmarks" / "synthetic_10pawn_normal_fixture.json").read_text(
                encoding="utf-8"
            )
        )
        self.unmeasured_template = parse_strict_json(
            (
                REPO_ROOT / "fixtures" / "benchmarks" / "synthetic_100pawn_controlled_overhead_fixture.json"
            ).read_text(encoding="utf-8")
        )

    def _make_physical_android_pair(self) -> tuple[dict[str, Any], dict[str, Any]]:
        sha_a = "a" * 40
        sha_b = "b" * 40
        digest_apk_a = "sha256:" + ("1" * 64)
        digest_apk_b = "sha256:" + ("2" * 64)
        digest_save = "sha256:" + ("3" * 64)
        digest_logs_a = "sha256:" + ("4" * 64)
        digest_logs_b = "sha256:" + ("5" * 64)

        baseline = copy.deepcopy(self.valid_fixture)
        baseline["report_id"] = "android-30pawn-classic-baseline-r1"
        baseline["benchmark_class"] = "controlled_overhead"
        baseline["verification_status"] = "LOCAL_VERIFIED"
        baseline["is_synthetic_fixture"] = False
        baseline["metadata"]["execution_environment"] = {
            "platform_kind": "physical_android_arm64",
            "host_os": "android",
            "cpu_arch": "arm64-v8a",
        }
        baseline["metadata"]["device"] = {
            "model": "Pixel 8 Pro",
            "soc": "Google Tensor G3",
            "ram_mib": 12288,
            "android_version": "15",
            "gpu_model": "Immortalis-G715s MC10",
            "gpu_driver_version": "r49p1",
            "vulkan_api_version": "1.3.274",
            "device_alias_redacted": "device-a1b2c3d4",
        }
        baseline["metadata"]["build_artifact"] = {
            "artifact_kind": "port17_sideload_apk",
            "build_configuration": "Release",
            "package_id": "com.local.waylith.port.calab",
            "artifact_sha256": digest_apk_a,
            "modprep_rules_version": 14,
        }
        baseline["metadata"]["software"]["ca_commit"] = sha_a
        baseline["metadata"]["workload"].update(
            {
                "scenario_id": "ctrl-30pawn-normal-01",
                "population_tier": 30,
                "pawn_count": 30,
                "save_id_hash": digest_save,
                "simulation_speed": "3x",
                "target_fps_cap": 60,
                "port17_schedule_mode": "default",
                "ca_autonomy_mode": "classic",
                "ca_strategic_profile": "NONE",
                "graphics_settings": {
                    "render_resolution_px": "2400x1080",
                    "ui_scale": 1.25,
                    "plant_wind_sway": False,
                    "texture_compression_astc": True,
                    "camera_zoom_tier": "middle",
                },
            }
        )
        baseline["metadata"]["measurement_sources"] = {
            "frame_timing_source": "port17_perf_frametimes",
            "tps_source": "port17_perf_ticks_delta",
            "memory_source": "adb_dumpsys_meminfo_and_gc",
            "thermal_power_source": "adb_thermalservice_and_battery_unplugged",
        }
        baseline["metadata"]["protocol"].update(
            {
                "thermal_start_celsius": 31.5,
                "thermal_start_status": 0,
                "warmup_seconds": 30.0,
                "measurement_seconds": 120.0,
                "repeat_index": 3,
                "repeat_count": 3,
                "aggregation_method": "interleaved_abab_median_iqr",
                "adb_connection_mode": "wifi_unplugged",
            }
        )
        baseline["metadata"]["evidence_provenance"] = {
            "collector_execution_host": "local_owner_workstation",
            "raw_log_bundle_sha256": digest_logs_a,
            "port17_perf_samples_captured": 24,
        }
        baseline["comparison"] = None
        baseline["metrics"].update(
            {
                "avg_fps": 58.5,
                "frame_time_ms": {
                    "p50": 16.7,
                    "p95": 18.2,
                    "p99": 21.0,
                    "max": 27.5,
                    "spike_count_over_33ms": 0,
                    "spike_count_over_50ms": 0,
                },
                "actual_tps": 350.0,
                "target_tps": 360.0,
                "memory_mib": {
                    "android_pss": 1820.0,
                    "process_rss": 1910.0,
                    "managed_heap": 240.0,
                    "native_heap": 520.0,
                    "gpu_allocated": 890.0,
                    "steady_state_ai_delta": None,
                },
                "stability": {
                    "crash_count": 0,
                    "anr_count": 0,
                    "save_corruption_count": 0,
                    "save_roundtrip_verified": True,
                },
                "ai_budget": {
                    "mean_tick_overhead_us": 0.0,
                    "p99_tick_overhead_us": 0.0,
                    "max_tick_overhead_us": 0.0,
                    "max_frame_cumulative_ai_us": 0.0,
                    "tps_regression_pct": None,
                },
            }
        )
        baseline["variance_and_limitations"]["unmeasured_metrics_reasons"] = [
            "GPU busy sysfs unreadable on non-root Android 15; startup/load timings omitted in steady-state slice."
        ]

        candidate = copy.deepcopy(baseline)
        candidate["report_id"] = "android-30pawn-observer-candidate-r1"
        candidate["benchmark_class"] = "physical_device_qualification"
        candidate["metadata"]["build_artifact"]["artifact_sha256"] = digest_apk_b
        candidate["metadata"]["software"]["ca_commit"] = sha_b
        candidate["metadata"]["workload"]["ca_autonomy_mode"] = "observer"
        candidate["metadata"]["workload"]["ca_strategic_profile"] = "CA-G01"
        candidate["metadata"]["evidence_provenance"]["raw_log_bundle_sha256"] = digest_logs_b
        # 350.0 -> 343.0 TPS = 2.0% regression; 1820.0 -> 1844.5 MiB PSS = +24.5 MiB delta
        candidate["metrics"]["actual_tps"] = 343.0
        candidate["metrics"]["memory_mib"]["android_pss"] = 1844.5
        candidate["metrics"]["memory_mib"]["steady_state_ai_delta"] = 24.5
        candidate["metrics"]["ai_budget"] = {
            "mean_tick_overhead_us": 58.0,
            "p99_tick_overhead_us": 140.0,
            "max_tick_overhead_us": 210.0,
            "max_frame_cumulative_ai_us": 490.0,
            "tps_regression_pct": 2.0,
        }
        candidate["comparison"] = {
            "comparison_role": "candidate_vs_baseline",
            "baseline_report_id": baseline["report_id"],
            "baseline_ca_commit": sha_a,
            "baseline_upstream_commit": baseline["metadata"]["software"]["upstream_commit"],
            "baseline_artifact_sha256": digest_apk_a,
            "baseline_build_configuration": "Release",
            "baseline_autonomy_mode": "classic",
            "workload_identity_matched": True,
            "baseline_scenario_id": "ctrl-30pawn-normal-01",
            "baseline_save_id_hash": digest_save,
            "baseline_simulation_speed": "3x",
            "baseline_target_fps_cap": 60,
            "baseline_port17_schedule_mode": "default",
            "pairing_method": "interleaved_abab_same_device",
            "paired_repeat_count": 3,
            "aggregation_statistic": "median",
            "memory_comparison_metric": "android_pss",
            "baseline_measurements": {
                "actual_tps": 350.0,
                "memory_steady_state_mib": 1820.0,
            },
        }
        return baseline, candidate

    def test_all_repository_benchmark_fixtures_pass_and_negatives_are_rejected(self) -> None:
        summary = run_benchmark_validation()
        self.assertTrue(summary["ok"], msg=f"Benchmark validation failures: {summary['failures']}")
        self.assertEqual(summary["valid_fixtures_checked"], 2)
        self.assertGreaterEqual(summary["negative_fixtures_checked"], 3)
        by_file = {item["file"]: item for item in summary["valid_fixtures"]}
        unmeasured = by_file["fixtures/benchmarks/synthetic_100pawn_controlled_overhead_fixture.json"]
        self.assertEqual(unmeasured["provisional_targets"]["aggregate_target_status"], "NOT_MEASURED")
        self.assertFalse(unmeasured["provisional_targets"]["qualifies_android_performance"])
        paired_syn = by_file["fixtures/benchmarks/synthetic_10pawn_normal_fixture.json"]
        self.assertEqual(paired_syn["provisional_targets"]["aggregate_target_status"], "PASS")
        self.assertEqual(paired_syn["provisional_targets"]["android_qualification_status"], "NOT_APPLICABLE")
        self.assertFalse(paired_syn["provisional_targets"]["qualifies_android_performance"])

    def test_schema_subset_conformance_and_fail_closed_unsupported_keywords(self) -> None:
        self.assertEqual(validate_schema_definition(self.schema), [])
        used_keywords = _collect_keywords_used(self.schema)
        self.assertTrue(used_keywords.issubset(SUPPORTED_SCHEMA_KEYWORDS))

        for unsupported_kw, bad_val in (
            ("patternProperties", {"^x_": {"type": "string"}}),
            ("multipleOf", 5),
            ("format", "date-time"),
            ("if", {"properties": {"x": {"const": 1}}}),
        ):
            bad_schema = {"type": "object", unsupported_kw: bad_val}
            def_errors = validate_schema_definition(bad_schema)
            self.assertTrue(any(unsupported_kw in e for e in def_errors), msg=f"Missed {unsupported_kw}")
            inst_errors = validate_json_schema({}, bad_schema)
            self.assertTrue(any(unsupported_kw in e for e in inst_errors), msg=f"Missed {unsupported_kw}")

        # Exercise $defs/$ref, oneOf, anyOf, allOf, exclusiveMaximum, minItems/maxItems
        combo_schema = {
            "$defs": {
                "boundedInt": {"type": "integer", "minimum": 1, "exclusiveMaximum": 10},
            },
            "type": "object",
            "required": ["arr", "choice"],
            "properties": {
                "arr": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": 2,
                    "uniqueItems": True,
                    "items": {"$ref": "#/$defs/boundedInt"},
                },
                "choice": {
                    "oneOf": [
                        {"type": "string", "minLength": 2, "maxLength": 4},
                        {"type": "null"},
                    ]
                },
            },
            "allOf": [{"anyOf": [{"required": ["arr"]}]}],
        }
        self.assertEqual(validate_json_schema({"arr": [1, 9], "choice": "ok"}, combo_schema), [])
        self.assertTrue(validate_json_schema({"arr": [1, 10], "choice": "too_long"}, combo_schema))

    def test_rejects_nan_and_infinity_in_json_and_in_memory(self) -> None:
        for token in ("NaN", "Infinity", "-Infinity"):
            with self.assertRaises(ValueError):
                parse_strict_json(f'{{"x": {token}}}')

        for bad_float in (float("nan"), float("inf"), float("-inf")):
            bad = copy.deepcopy(self.valid_fixture)
            bad["metrics"]["actual_tps"] = bad_float
            errors = validate_json_schema(bad, self.schema)
            self.assertTrue(errors, msg=f"Expected rejection for {bad_float!r}")

            eval_res = evaluate_provisional_targets(bad)
            self.assertEqual(eval_res["tps_regression_gate"], "FAIL")
            self.assertFalse(eval_res["qualifies_android_performance"])

    def test_malformed_json_non_dict_roots_and_wrong_nested_types_do_not_throw_or_run_semantics(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tdir = Path(tmp)
            cases = [
                ("truncated.json", '{"schema_version": "1.1.0"'),
                ("array_root.json", "[1, 2, 3]"),
                ("scalar_root.json", "42"),
                ("null_root.json", "null"),
                ("nan_file.json", '{"schema_version": "1.1.0", "v": Infinity}'),
                ("wrong_nested.json", '{"schema_version": "1.1.0", "metadata": "not-an-object", "metrics": []}'),
            ]
            for name, content in cases:
                fpath = tdir / name
                fpath.write_text(content, encoding="utf-8")
                with mock.patch.object(vb_mod, "validate_benchmark_semantics") as sem_spy:
                    res = validate_report_file(fpath, self.schema)
                    self.assertFalse(res["valid"], msg=f"{name} should fail validation")
                    self.assertTrue(res["errors"])
                    self.assertIsNone(res["provisional_targets"])
                    sem_spy.assert_not_called()

    def test_boolean_and_additional_properties_are_rejected(self) -> None:
        bad = copy.deepcopy(self.valid_fixture)
        bad["metadata"]["workload"]["pawn_count"] = True
        bad["unexpected_extra_field"] = 123
        errors = validate_json_schema(bad, self.schema)
        self.assertTrue(any("pawn_count" in e for e in errors))
        self.assertTrue(any("unexpected_extra_field" in e for e in errors))

    def test_null_or_missing_metrics_fail_closed_to_not_measured(self) -> None:
        res = evaluate_provisional_targets(self.unmeasured_template)
        self.assertEqual(res["tps_regression_gate"], "NOT_MEASURED")
        self.assertEqual(res["memory_delta_gate"], "NOT_MEASURED")
        self.assertEqual(res["stability_gate"], "NOT_MEASURED")
        self.assertEqual(res["aggregate_target_status"], "NOT_MEASURED")
        self.assertFalse(res["qualifies_android_performance"])

        # Missing stability counts on physical Android must NEVER default to 0 / PASS
        _, android_cand = self._make_physical_android_pair()
        android_cand["metrics"]["stability"]["anr_count"] = None
        res_no_anr = evaluate_provisional_targets(android_cand)
        self.assertEqual(res_no_anr["stability_gate"], "NOT_MEASURED")
        self.assertEqual(res_no_anr["aggregate_target_status"], "NOT_MEASURED")
        self.assertEqual(res_no_anr["android_qualification_status"], "NOT_MEASURED")
        self.assertFalse(res_no_anr["qualifies_android_performance"])

    def test_synthetic_and_pc_local_runs_never_qualify_android_performance(self) -> None:
        syn_eval = evaluate_provisional_targets(self.valid_fixture)
        self.assertEqual(syn_eval["aggregate_target_status"], "PASS")
        self.assertEqual(syn_eval["android_qualification_status"], "NOT_APPLICABLE")
        self.assertFalse(syn_eval["qualifies_android_performance"])

        # Local PC RimWorld 1.7 run
        _, pc_run = self._make_physical_android_pair()
        pc_run["benchmark_class"] = "controlled_overhead"
        pc_run["metadata"]["execution_environment"] = {
            "platform_kind": "local_pc_rimworld",
            "host_os": "windows",
            "cpu_arch": "x86_64",
        }
        pc_run["metadata"]["device"]["android_version"] = None
        pc_run["metadata"]["device"]["device_alias_redacted"] = "pc-host-abcdef12"
        pc_run["metadata"]["build_artifact"]["artifact_kind"] = "pc_mod_assembly"
        pc_run["metadata"]["build_artifact"]["package_id"] = None
        pc_run["comparison"]["memory_comparison_metric"] = "process_rss"
        pc_run["comparison"]["baseline_measurements"]["memory_steady_state_mib"] = 1890.0
        pc_run["metrics"]["memory_mib"]["steady_state_ai_delta"] = 20.0
        self.assertEqual(validate_json_schema(pc_run, self.schema), [])
        self.assertEqual(validate_benchmark_semantics(pc_run), [])

        pc_eval = evaluate_provisional_targets(pc_run)
        self.assertEqual(pc_eval["aggregate_target_status"], "PASS")
        self.assertEqual(pc_eval["android_qualification_status"], "NOT_APPLICABLE")
        self.assertFalse(pc_eval["qualifies_android_performance"])

        # PC run attempting to claim physical_device_qualification must be rejected semantically
        pc_claiming_android = copy.deepcopy(pc_run)
        pc_claiming_android["benchmark_class"] = "physical_device_qualification"
        self.assertTrue(validate_benchmark_semantics(pc_claiming_android))

    def test_paired_physical_android_evidence_computes_deltas_and_detects_regressions(self) -> None:
        baseline, candidate = self._make_physical_android_pair()
        self.assertEqual(validate_json_schema(baseline, self.schema), [])
        self.assertEqual(validate_benchmark_semantics(baseline), [])
        self.assertEqual(validate_json_schema(candidate, self.schema), [])
        self.assertEqual(validate_benchmark_semantics(candidate), [])

        # Classic baseline alone -> AI gates NOT_APPLICABLE, does not qualify autonomous Android AI
        base_eval = evaluate_provisional_targets(baseline)
        self.assertEqual(base_eval["tps_regression_gate"], "NOT_APPLICABLE")
        self.assertEqual(base_eval["memory_delta_gate"], "NOT_APPLICABLE")
        self.assertFalse(base_eval["qualifies_android_performance"])

        # Candidate evaluated via embedded comparison provenance
        cand_eval = evaluate_provisional_targets(candidate)
        self.assertEqual(cand_eval["tps_regression_gate"], "PASS")
        self.assertEqual(cand_eval["memory_delta_gate"], "PASS")
        self.assertEqual(cand_eval["stability_gate"], "PASS")
        self.assertEqual(cand_eval["save_integrity_gate"], "PASS")
        self.assertEqual(cand_eval["aggregate_target_status"], "PASS")
        self.assertEqual(cand_eval["android_qualification_status"], "PASS")
        self.assertTrue(cand_eval["qualifies_android_performance"])
        self.assertAlmostEqual(cand_eval["computed_tps_regression_pct"], 2.0)
        self.assertAlmostEqual(cand_eval["computed_memory_delta_mib"], 24.5)

        # Candidate evaluated directly against separate baseline_report object (ignoring submitted pct)
        cand_untrusted_pct = copy.deepcopy(candidate)
        cand_untrusted_pct["metrics"]["ai_budget"]["tps_regression_pct"] = 0.1  # doctored claim!
        # Semantic validator catches doctored percentage:
        sem_errs = validate_benchmark_semantics(cand_untrusted_pct)
        self.assertTrue(any("disagrees with paired calculation" in e for e in sem_errs))

        # And if actual TPS regresses > 5% (350 -> 320 = 8.57% regression), target evaluator computes FAIL
        # even if submitted tps_regression_pct falsely claimed 1.0%!
        regressed = copy.deepcopy(candidate)
        regressed["metrics"]["actual_tps"] = 320.0
        regressed["metrics"]["ai_budget"]["tps_regression_pct"] = 1.0
        reg_eval = evaluate_provisional_targets(regressed, baseline_report=baseline)
        self.assertEqual(reg_eval["tps_regression_gate"], "FAIL")
        self.assertEqual(reg_eval["aggregate_target_status"], "FAIL")
        self.assertEqual(reg_eval["android_qualification_status"], "FAIL")
        self.assertFalse(reg_eval["qualifies_android_performance"])

        # Save corruption must fail qualification
        save_corrupt = copy.deepcopy(candidate)
        save_corrupt["metrics"]["stability"]["save_corruption_count"] = 1
        save_corrupt["metrics"]["stability"]["save_roundtrip_verified"] = False
        sc_eval = evaluate_provisional_targets(save_corrupt)
        self.assertEqual(sc_eval["save_integrity_gate"], "FAIL")
        self.assertEqual(sc_eval["aggregate_target_status"], "FAIL")
        self.assertFalse(sc_eval["qualifies_android_performance"])

    def test_zero_denominator_and_mismatched_comparator_fail_closed(self) -> None:
        _, candidate = self._make_physical_android_pair()

        # Zero-denominator baseline TPS
        zero_base = copy.deepcopy(candidate)
        zero_base["comparison"]["baseline_measurements"]["actual_tps"] = 0.0
        self.assertTrue(validate_benchmark_semantics(zero_base))
        zb_eval = evaluate_provisional_targets(zero_base)
        self.assertEqual(zb_eval["tps_regression_gate"], "FAIL")
        self.assertFalse(zb_eval["qualifies_android_performance"])

        # Mismatched save_id_hash between baseline and candidate
        mismatch = copy.deepcopy(candidate)
        mismatch["comparison"]["baseline_save_id_hash"] = "sha256:" + ("9" * 64)
        self.assertTrue(validate_benchmark_semantics(mismatch))
        mm_eval = evaluate_provisional_targets(mismatch)
        self.assertEqual(mm_eval["tps_regression_gate"], "FAIL")
        self.assertEqual(mm_eval["memory_delta_gate"], "FAIL")
        self.assertFalse(mm_eval["qualifies_android_performance"])

        # Speed vs nominal target_tps mismatch (2x Fast is 180 TPS, not 360 TPS)
        bad_speed = copy.deepcopy(candidate)
        bad_speed["metadata"]["workload"]["simulation_speed"] = "2x"
        bad_speed["comparison"]["baseline_simulation_speed"] = "2x"
        speed_errs = validate_benchmark_semantics(bad_speed)
        self.assertTrue(any("nominal target TPS 180.0" in e for e in speed_errs))


if __name__ == "__main__":
    unittest.main()
