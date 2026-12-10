#!/usr/bin/env python3
"""Validate Colony Autonomy benchmark JSON schema and synthetic valid/invalid benchmark fixtures."""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from tools.schema_validator import (  # noqa: E402
    evaluate_provisional_targets,
    validate_benchmark_semantics,
    validate_json_schema,
)


DEFAULT_SCHEMA_PATH = REPO_ROOT / "schemas" / "benchmark-report.schema.json"
DEFAULT_VALID_DIR = REPO_ROOT / "fixtures" / "benchmarks"
DEFAULT_INVALID_DIR = REPO_ROOT / "fixtures" / "benchmarks" / "invalid"


def validate_report_file(report_path: Path, schema: dict[str, Any]) -> dict[str, Any]:
    data = json.loads(report_path.read_text(encoding="utf-8"))
    schema_errors = validate_json_schema(data, schema)
    semantic_errors = validate_benchmark_semantics(data) if not schema_errors else validate_benchmark_semantics(data)
    all_errors = schema_errors + semantic_errors
    return {
        "file": str(report_path.relative_to(REPO_ROOT)) if report_path.is_relative_to(REPO_ROOT) else str(report_path),
        "valid": len(all_errors) == 0,
        "is_synthetic_fixture": data.get("is_synthetic_fixture"),
        "benchmark_class": data.get("benchmark_class"),
        "verification_status": data.get("verification_status"),
        "provisional_targets": evaluate_provisional_targets(data) if len(all_errors) == 0 else None,
        "errors": all_errors,
    }


def run_benchmark_validation(
    *,
    schema_path: Path = DEFAULT_SCHEMA_PATH,
    extra_files: list[Path] | None = None,
) -> dict[str, Any]:
    if not schema_path.is_file():
        return {
            "ok": False,
            "schema_path": str(schema_path),
            "errors": [f"Missing benchmark schema: {schema_path}"],
        }

    schema = json.loads(schema_path.read_text(encoding="utf-8"))
    schema_checks: list[str] = []
    if schema.get("$schema") != "https://json-schema.org/draft/2020-12/schema":
        schema_checks.append("Schema must declare Draft 2020-12 $schema URI.")
    if schema.get("properties", {}).get("schema_version", {}).get("const") != "1.0.0":
        schema_checks.append("Schema must pin schema_version const '1.0.0'.")

    valid_fixture_results: list[dict[str, Any]] = []
    invalid_fixture_results: list[dict[str, Any]] = []
    failures: list[str] = list(schema_checks)

    if extra_files:
        for fpath in sorted(extra_files):
            res = validate_report_file(fpath.resolve(), schema)
            valid_fixture_results.append(res)
            if not res["valid"]:
                failures.append(f"{res['file']} failed validation: {res['errors']}")
    else:
        valid_files = sorted(DEFAULT_VALID_DIR.glob("*.json"))
        if not valid_files:
            failures.append(f"No valid benchmark fixtures found in {DEFAULT_VALID_DIR}")
        for fpath in valid_files:
            res = validate_report_file(fpath, schema)
            valid_fixture_results.append(res)
            if not res["valid"]:
                failures.append(f"Expected valid fixture {res['file']} failed: {res['errors']}")

        invalid_files = sorted(DEFAULT_INVALID_DIR.glob("*.json"))
        if not invalid_files:
            failures.append(f"No negative benchmark fixtures found in {DEFAULT_INVALID_DIR}")
        for fpath in invalid_files:
            res = validate_report_file(fpath, schema)
            invalid_fixture_results.append(res)
            if res["valid"]:
                failures.append(f"Negative fixture {res['file']} unexpectedly passed validation!")

    return {
        "ok": len(failures) == 0,
        "schema": str(schema_path.relative_to(REPO_ROOT)) if schema_path.is_relative_to(REPO_ROOT) else str(schema_path),
        "valid_fixtures_checked": len(valid_fixture_results),
        "negative_fixtures_checked": len(invalid_fixture_results),
        "valid_fixtures": valid_fixture_results,
        "negative_fixtures_rejected": [
            {"file": r["file"], "rejected_as_expected": not r["valid"], "error_count": len(r["errors"])}
            for r in invalid_fixture_results
        ],
        "failures": failures,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Colony Autonomy benchmark schema and fixtures.")
    parser.add_argument("--schema", type=Path, default=DEFAULT_SCHEMA_PATH, help="Path to benchmark JSON schema.")
    parser.add_argument("--file", type=Path, action="append", help="Validate specific benchmark JSON file(s).")
    parser.add_argument("--json", action="store_true", help="Emit deterministic JSON report.")
    args = parser.parse_args(argv)

    summary = run_benchmark_validation(schema_path=args.schema.resolve(), extra_files=args.file)
    if args.json:
        print(json.dumps(summary, indent=2, sort_keys=True))
    else:
        status = "PASS" if summary["ok"] else "FAIL"
        print(f"[validate_benchmarks] {status}")
        print(f"  Schema: {summary.get('schema')}")
        print(f"  Valid fixtures verified: {summary.get('valid_fixtures_checked', 0)}")
        print(f"  Negative fixtures rejected: {summary.get('negative_fixtures_checked', 0)}")
        for err in summary.get("failures", []):
            print(f"  ERROR: {err}")

    return 0 if summary["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
