#!/usr/bin/env python3
"""Validate Colony Autonomy benchmark JSON schema v1.1.0 and synthetic valid/invalid benchmark fixtures."""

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
    parse_strict_json,
    validate_benchmark_semantics,
    validate_json_schema,
    validate_schema_definition,
)

EXPECTED_SCHEMA_VERSION = "1.1.0"
DEFAULT_SCHEMA_PATH = REPO_ROOT / "schemas" / "benchmark-report.schema.json"
DEFAULT_VALID_DIR = REPO_ROOT / "fixtures" / "benchmarks"
DEFAULT_INVALID_DIR = REPO_ROOT / "fixtures" / "benchmarks" / "invalid"


def _rel_display(path: Path) -> str:
    return str(path.relative_to(REPO_ROOT)) if path.is_relative_to(REPO_ROOT) else str(path)


def validate_report_file(report_path: Path, schema: dict[str, Any]) -> dict[str, Any]:
    """Validate a single benchmark report file deterministically without throwing on malformed input."""
    file_label = _rel_display(report_path)
    try:
        raw_text = report_path.read_text(encoding="utf-8")
        data = parse_strict_json(raw_text)
    except (OSError, UnicodeDecodeError, json.JSONDecodeError, ValueError) as exc:
        return {
            "file": file_label,
            "valid": False,
            "is_synthetic_fixture": None,
            "benchmark_class": None,
            "verification_status": None,
            "provisional_targets": None,
            "errors": [f"JSON parse error: {exc}"],
        }

    schema_errors = validate_json_schema(data, schema)
    if not schema_errors and isinstance(data, dict):
        semantic_errors = validate_benchmark_semantics(data)
    else:
        semantic_errors = []

    all_errors = schema_errors + semantic_errors
    is_dict = isinstance(data, dict)
    return {
        "file": file_label,
        "valid": len(all_errors) == 0,
        "is_synthetic_fixture": data.get("is_synthetic_fixture") if is_dict else None,
        "benchmark_class": data.get("benchmark_class") if is_dict else None,
        "verification_status": data.get("verification_status") if is_dict else None,
        "provisional_targets": evaluate_provisional_targets(data) if (len(all_errors) == 0 and is_dict) else None,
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
            "schema": _rel_display(schema_path),
            "errors": [f"Missing benchmark schema: {schema_path}"],
            "failures": [f"Missing benchmark schema: {schema_path}"],
        }

    try:
        schema = parse_strict_json(schema_path.read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, json.JSONDecodeError, ValueError) as exc:
        msg = f"Invalid benchmark schema JSON ({exc})"
        return {
            "ok": False,
            "schema": _rel_display(schema_path),
            "errors": [msg],
            "failures": [msg],
        }

    if not isinstance(schema, dict):
        msg = "Benchmark schema root must be a JSON object."
        return {
            "ok": False,
            "schema": _rel_display(schema_path),
            "errors": [msg],
            "failures": [msg],
        }

    schema_checks: list[str] = validate_schema_definition(schema)
    if schema.get("$schema") != "https://json-schema.org/draft/2020-12/schema":
        schema_checks.append("Schema must declare Draft 2020-12 $schema URI.")
    if schema.get("properties", {}).get("schema_version", {}).get("const") != EXPECTED_SCHEMA_VERSION:
        schema_checks.append(f"Schema must pin schema_version const {EXPECTED_SCHEMA_VERSION!r}.")

    valid_fixture_results: list[dict[str, Any]] = []
    invalid_fixture_results: list[dict[str, Any]] = []
    failures: list[str] = list(schema_checks)

    if schema_checks:
        return {
            "ok": False,
            "schema": _rel_display(schema_path),
            "valid_fixtures_checked": 0,
            "negative_fixtures_checked": 0,
            "valid_fixtures": [],
            "negative_fixtures_rejected": [],
            "failures": failures,
        }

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
        "schema": _rel_display(schema_path),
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
        print(json.dumps(summary, indent=2, sort_keys=True, allow_nan=False))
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
