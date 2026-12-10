from __future__ import annotations

import copy
import json
from pathlib import Path
import sys
import unittest

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT))

from tools.schema_validator import (  # noqa: E402
    evaluate_provisional_targets,
    validate_benchmark_semantics,
    validate_json_schema,
)
from tools.validate_benchmarks import run_benchmark_validation  # noqa: E402


class TestValidateBenchmarks(unittest.TestCase):
    def setUp(self) -> None:
        self.schema = json.loads(
            (REPO_ROOT / "schemas" / "benchmark-report.schema.json").read_text(encoding="utf-8")
        )
        self.valid_fixture = json.loads(
            (REPO_ROOT / "fixtures" / "benchmarks" / "synthetic_10pawn_normal_fixture.json").read_text(
                encoding="utf-8"
            )
        )

    def test_all_repository_benchmark_fixtures_pass_and_negatives_are_rejected(self) -> None:
        summary = run_benchmark_validation()
        self.assertTrue(summary["ok"], msg=f"Benchmark validation failures: {summary['failures']}")
        self.assertGreaterEqual(summary["valid_fixtures_checked"], 2)
        self.assertGreaterEqual(summary["negative_fixtures_checked"], 2)

    def test_boolean_is_not_accepted_as_integer_or_number(self) -> None:
        bad = copy.deepcopy(self.valid_fixture)
        bad["metadata"]["workload"]["pawn_count"] = True
        errors = validate_json_schema(bad, self.schema)
        self.assertTrue(any("pawn_count" in e for e in errors))

    def test_additional_unknown_property_is_rejected(self) -> None:
        bad = copy.deepcopy(self.valid_fixture)
        bad["unexpected_extra_field"] = 123
        errors = validate_json_schema(bad, self.schema)
        self.assertTrue(any("unexpected_extra_field" in e for e in errors))

    def test_synthetic_fixture_cannot_claim_local_verified_or_physical_qualification(self) -> None:
        bad = copy.deepcopy(self.valid_fixture)
        bad["verification_status"] = "LOCAL_VERIFIED"
        bad["benchmark_class"] = "physical_device_qualification"
        sem_errors = validate_benchmark_semantics(bad)
        self.assertGreaterEqual(len(sem_errors), 2)

    def test_provisional_budget_evaluator_flags_tps_and_memory_regressions(self) -> None:
        ok_eval = evaluate_provisional_targets(self.valid_fixture)
        self.assertTrue(ok_eval["all_provisional_targets_met"])

        regressed = copy.deepcopy(self.valid_fixture)
        regressed["metrics"]["ai_budget"]["tps_regression_pct"] = 7.4
        regressed["metrics"]["memory_mib"]["steady_state_ai_delta"] = 64.0
        bad_eval = evaluate_provisional_targets(regressed)
        self.assertFalse(bad_eval["within_provisional_tps_target_5pct"])
        self.assertFalse(bad_eval["within_provisional_memory_target_50mib"])
        self.assertFalse(bad_eval["all_provisional_targets_met"])


if __name__ == "__main__":
    unittest.main()
