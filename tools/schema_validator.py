#!/usr/bin/env python3
"""Constrained JSON Schema subset and benchmark consistency/target validator for Colony Autonomy.

Scope & Limitations (CA-001-R1):
- Implements an explicitly enumerated subset of JSON Schema Draft 2020-12 keywords
  (see ``SUPPORTED_SCHEMA_KEYWORDS``) and fails closed if any unsupported schema keyword is present.
  It does NOT claim full JSON Schema Draft 2020-12 specification compliance.
- Enforces strict RFC 8259 JSON numeric rules (rejecting ``NaN``, ``Infinity``, and ``-Infinity``).
- ``validate_benchmark_semantics`` and ``evaluate_provisional_targets`` enforce cross-field structural
  and mathematical consistency checks (platform vs. qualification class, paired baseline/candidate
  delta computation, monotonic percentiles, and fail-closed ``NOT_MEASURED`` gates). Schema consistency
  checks cannot by themselves prove hardware authenticity without raw local diagnostic provenance.
"""

from __future__ import annotations

import json
import math
import re
from typing import Any

SUPPORTED_SCHEMA_KEYWORDS = frozenset(
    {
        "$schema",
        "$id",
        "$defs",
        "$ref",
        "title",
        "description",
        "const",
        "enum",
        "type",
        "minLength",
        "maxLength",
        "pattern",
        "minimum",
        "maximum",
        "exclusiveMinimum",
        "exclusiveMaximum",
        "minItems",
        "maxItems",
        "uniqueItems",
        "items",
        "required",
        "properties",
        "additionalProperties",
        "allOf",
        "anyOf",
        "oneOf",
    }
)

VALID_JSON_TYPES = frozenset({"null", "boolean", "integer", "number", "string", "array", "object"})

GATE_STATES = frozenset({"PASS", "FAIL", "NOT_MEASURED", "NOT_APPLICABLE"})

NOMINAL_TARGET_TPS_BY_SPEED: dict[str, float] = {
    "paused": 0.0,
    "1x": 60.0,
    "2x": 180.0,
    "3x": 360.0,
    "4x": 900.0,
}

PROVISIONAL_TPS_REGRESSION_LIMIT_PCT = 5.0
PROVISIONAL_MEMORY_DELTA_LIMIT_MIB = 50.0
DELTA_TOLERANCE = 0.05


def _reject_nonstandard_json_constant(token: str) -> Any:
    raise ValueError(f"Non-standard JSON numeric constant {token!r} is prohibited (strict RFC 8259 required)")


def parse_strict_json(raw_text: str) -> Any:
    """Parse JSON strictly per RFC 8259, rejecting NaN, Infinity, and -Infinity."""
    return json.loads(raw_text, parse_constant=_reject_nonstandard_json_constant)


def _is_finite_number(value: Any) -> bool:
    if isinstance(value, bool):
        return False
    if isinstance(value, int):
        return True
    if isinstance(value, float):
        return math.isfinite(value)
    return False


def _is_strict_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _matches_json_type(value: Any, expected_type: str) -> bool:
    if expected_type == "null":
        return value is None
    if expected_type == "boolean":
        return isinstance(value, bool)
    if expected_type == "integer":
        return _is_strict_int(value)
    if expected_type == "number":
        return _is_finite_number(value)
    if expected_type == "string":
        return isinstance(value, str)
    if expected_type == "array":
        return isinstance(value, list)
    if expected_type == "object":
        return isinstance(value, dict)
    return False


def _resolve_ref(root_schema: dict[str, Any], ref: str) -> dict[str, Any]:
    if not isinstance(ref, str) or not ref.startswith("#/"):
        raise ValueError(f"Unsupported or external $ref: {ref!r}")
    node: Any = root_schema
    for part in ref[2:].split("/"):
        key = part.replace("~1", "/").replace("~0", "~")
        if not isinstance(node, dict) or key not in node:
            raise ValueError(f"Unresolvable $ref {ref!r} at segment {key!r}")
        node = node[key]
    if not isinstance(node, dict):
        raise ValueError(f"Resolved $ref is not a schema object: {ref!r}")
    return node


def validate_schema_definition(
    schema: Any,
    *,
    root_schema: dict[str, Any] | None = None,
    path: str = "$",
) -> list[str]:
    """Verify that ``schema`` uses only supported subset keywords and well-typed constraints."""
    if not isinstance(schema, dict):
        return [f"{path}: schema node must be a JSON object, got {type(schema).__name__}"]

    root = root_schema if root_schema is not None else schema
    errors: list[str] = []

    unsupported = sorted(set(schema.keys()) - SUPPORTED_SCHEMA_KEYWORDS)
    for kw in unsupported:
        errors.append(
            f"{path}: unsupported JSON Schema keyword {kw!r} (outside constrained validator subset)"
        )

    if "$ref" in schema:
        try:
            _resolve_ref(root, schema["$ref"])
        except ValueError as exc:
            errors.append(f"{path}.$ref: {exc}")

    if "type" in schema:
        ts = schema["type"]
        if isinstance(ts, str):
            if ts not in VALID_JSON_TYPES:
                errors.append(f"{path}.type: unknown JSON type {ts!r}")
        elif isinstance(ts, list) and ts and all(isinstance(t, str) for t in ts):
            for t in ts:
                if t not in VALID_JSON_TYPES:
                    errors.append(f"{path}.type: unknown JSON type {t!r}")
        else:
            errors.append(f"{path}.type: must be a valid type string or non-empty list of type strings")

    if "enum" in schema:
        if not isinstance(schema["enum"], list) or len(schema["enum"]) == 0:
            errors.append(f"{path}.enum: must be a non-empty list")

    if "pattern" in schema:
        pat = schema["pattern"]
        if not isinstance(pat, str):
            errors.append(f"{path}.pattern: must be a string")
        else:
            try:
                re.compile(pat)
            except re.error as exc:
                errors.append(f"{path}.pattern: invalid regular expression {pat!r} ({exc})")

    for num_kw in ("minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum"):
        if num_kw in schema and not _is_finite_number(schema[num_kw]):
            errors.append(f"{path}.{num_kw}: must be a finite number")

    for int_kw in ("minLength", "maxLength", "minItems", "maxItems"):
        if int_kw in schema and (not _is_strict_int(schema[int_kw]) or schema[int_kw] < 0):
            errors.append(f"{path}.{int_kw}: must be a non-negative integer")

    if "uniqueItems" in schema and not isinstance(schema["uniqueItems"], bool):
        errors.append(f"{path}.uniqueItems: must be a boolean")

    if "required" in schema:
        req = schema["required"]
        if not isinstance(req, list) or not all(isinstance(k, str) for k in req):
            errors.append(f"{path}.required: must be a list of property name strings")

    if "properties" in schema:
        props = schema["properties"]
        if not isinstance(props, dict):
            errors.append(f"{path}.properties: must be an object mapping property names to subschemas")
        else:
            for prop_name, subschema in props.items():
                errors.extend(
                    validate_schema_definition(
                        subschema, root_schema=root, path=f"{path}.properties.{prop_name}"
                    )
                )

    if "additionalProperties" in schema:
        add_props = schema["additionalProperties"]
        if isinstance(add_props, dict):
            errors.extend(
                validate_schema_definition(
                    add_props, root_schema=root, path=f"{path}.additionalProperties"
                )
            )
        elif not isinstance(add_props, bool):
            errors.append(f"{path}.additionalProperties: must be a boolean or schema object")

    if "items" in schema:
        items_schema = schema["items"]
        if not isinstance(items_schema, dict):
            errors.append(f"{path}.items: must be a schema object in constrained subset")
        else:
            errors.extend(validate_schema_definition(items_schema, root_schema=root, path=f"{path}.items"))

    if "$defs" in schema:
        defs = schema["$defs"]
        if not isinstance(defs, dict):
            errors.append(f"{path}.$defs: must be an object")
        else:
            for def_name, def_schema in defs.items():
                errors.extend(
                    validate_schema_definition(def_schema, root_schema=root, path=f"{path}.$defs.{def_name}")
                )

    for comb_kw in ("allOf", "anyOf", "oneOf"):
        if comb_kw in schema:
            subs = schema[comb_kw]
            if not isinstance(subs, list) or len(subs) == 0:
                errors.append(f"{path}.{comb_kw}: must be a non-empty list of subschemas")
            else:
                for idx, sub in enumerate(subs):
                    errors.extend(
                        validate_schema_definition(sub, root_schema=root, path=f"{path}.{comb_kw}[{idx}]")
                    )

    return errors


def validate_json_schema(
    instance: Any,
    schema: dict[str, Any],
    *,
    root_schema: dict[str, Any] | None = None,
    path: str = "$",
) -> list[str]:
    """Validate ``instance`` against a constrained JSON Schema subset. Fails closed on unsupported keywords."""
    if not isinstance(schema, dict):
        return [f"{path}: invalid schema node (expected dict, got {type(schema).__name__})"]

    root = root_schema if root_schema is not None else schema
    errors: list[str] = []

    if root_schema is None:
        def_errors = validate_schema_definition(schema, root_schema=root, path="$")
        if def_errors:
            return def_errors
    else:
        unsupported = sorted(set(schema.keys()) - SUPPORTED_SCHEMA_KEYWORDS)
        if unsupported:
            return [f"{path}: unsupported JSON Schema keyword(s): {unsupported}"]

    # Reject non-finite Python floats anywhere before comparisons
    if isinstance(instance, float) and not math.isfinite(instance):
        errors.append(f"{path}: non-finite numeric value {instance!r} is prohibited")
        return errors

    if "$ref" in schema:
        try:
            target = _resolve_ref(root, schema["$ref"])
        except ValueError as exc:
            errors.append(f"{path}: {exc}")
            return errors
        errors.extend(validate_json_schema(instance, target, root_schema=root, path=path))

    if "const" in schema:
        expected_const = schema["const"]
        if instance != expected_const or type(instance) is not type(expected_const):
            errors.append(f"{path}: expected const {expected_const!r}, got {instance!r}")

    if "enum" in schema:
        if not any(instance == candidate and type(instance) is type(candidate) for candidate in schema["enum"]):
            errors.append(f"{path}: value {instance!r} not in enum {schema['enum']!r}")

    if "type" in schema:
        type_spec = schema["type"]
        allowed_types = [type_spec] if isinstance(type_spec, str) else list(type_spec)
        if not any(_matches_json_type(instance, t) for t in allowed_types):
            errors.append(f"{path}: value {instance!r} does not match expected type(s) {allowed_types}")
            return errors

    if isinstance(instance, str):
        if "minLength" in schema and len(instance) < schema["minLength"]:
            errors.append(f"{path}: string length {len(instance)} < minLength {schema['minLength']}")
        if "maxLength" in schema and len(instance) > schema["maxLength"]:
            errors.append(f"{path}: string length {len(instance)} > maxLength {schema['maxLength']}")
        if "pattern" in schema and re.search(schema["pattern"], instance) is None:
            errors.append(f"{path}: string {instance!r} does not match pattern {schema['pattern']!r}")

    if _is_finite_number(instance):
        if "minimum" in schema and instance < schema["minimum"]:
            errors.append(f"{path}: number {instance} < minimum {schema['minimum']}")
        if "maximum" in schema and instance > schema["maximum"]:
            errors.append(f"{path}: number {instance} > maximum {schema['maximum']}")
        if "exclusiveMinimum" in schema and instance <= schema["exclusiveMinimum"]:
            errors.append(f"{path}: number {instance} <= exclusiveMinimum {schema['exclusiveMinimum']}")
        if "exclusiveMaximum" in schema and instance >= schema["exclusiveMaximum"]:
            errors.append(f"{path}: number {instance} >= exclusiveMaximum {schema['exclusiveMaximum']}")

    if isinstance(instance, list):
        if "minItems" in schema and len(instance) < schema["minItems"]:
            errors.append(f"{path}: array length {len(instance)} < minItems {schema['minItems']}")
        if "maxItems" in schema and len(instance) > schema["maxItems"]:
            errors.append(f"{path}: array length {len(instance)} > maxItems {schema['maxItems']}")
        if schema.get("uniqueItems"):
            try:
                serialized = [json.dumps(item, sort_keys=True, allow_nan=False) for item in instance]
            except ValueError as exc:
                errors.append(f"{path}: non-serializable or non-finite array item ({exc})")
                return errors
            if len(serialized) != len(set(serialized)):
                errors.append(f"{path}: array items must be unique")
        if "items" in schema and isinstance(schema["items"], dict):
            for idx, elem in enumerate(instance):
                errors.extend(
                    validate_json_schema(elem, schema["items"], root_schema=root, path=f"{path}[{idx}]")
                )

    if isinstance(instance, dict):
        required = schema.get("required", [])
        for req_key in required:
            if req_key not in instance:
                errors.append(f"{path}: missing required property {req_key!r}")
        props = schema.get("properties", {})
        additional = schema.get("additionalProperties", True)
        for key, val in instance.items():
            child_path = f"{path}.{key}"
            if key in props:
                errors.extend(validate_json_schema(val, props[key], root_schema=root, path=child_path))
            elif additional is False:
                errors.append(f"{path}: unexpected additional property {key!r}")
            elif isinstance(additional, dict):
                errors.extend(validate_json_schema(val, additional, root_schema=root, path=child_path))

    for keyword in ("allOf", "anyOf", "oneOf"):
        if keyword in schema:
            subschemas = schema[keyword]
            sub_results = [
                validate_json_schema(instance, sub, root_schema=root, path=path) for sub in subschemas
            ]
            passing = sum(1 for r in sub_results if not r)
            if keyword == "allOf" and passing != len(subschemas):
                for r in sub_results:
                    errors.extend(r)
            elif keyword == "anyOf" and passing == 0:
                errors.append(f"{path}: failed all subschemas in anyOf")
            elif keyword == "oneOf" and passing != 1:
                errors.append(f"{path}: matched {passing} subschemas in oneOf (expected exactly 1)")

    return errors


def _contains_any_null_metric(metrics: dict[str, Any]) -> bool:
    for val in metrics.values():
        if val is None:
            return True
        if isinstance(val, dict):
            if any(sub_val is None for sub_val in val.values()):
                return True
    return False


def _extract_paired_comparison(
    report: dict[str, Any],
    baseline_report: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """Validate paired baseline/candidate provenance and compute TPS & memory deltas from raw measurements."""
    errors: list[str] = []
    meta = report.get("metadata") if isinstance(report.get("metadata"), dict) else {}
    exec_env = meta.get("execution_environment") if isinstance(meta.get("execution_environment"), dict) else {}
    build_art = meta.get("build_artifact") if isinstance(meta.get("build_artifact"), dict) else {}
    software = meta.get("software") if isinstance(meta.get("software"), dict) else {}
    workload = meta.get("workload") if isinstance(meta.get("workload"), dict) else {}
    metrics = report.get("metrics") if isinstance(report.get("metrics"), dict) else {}
    mem_mib = metrics.get("memory_mib") if isinstance(metrics.get("memory_mib"), dict) else {}

    platform_kind = exec_env.get("platform_kind")
    comp = report.get("comparison")

    if baseline_report is not None:
        if not isinstance(baseline_report, dict):
            return {
                "has_paired_baseline": True,
                "comparable": False,
                "errors": ["baseline_report must be a dictionary"],
                "computed_tps_regression_pct": None,
                "computed_memory_delta_mib": None,
                "memory_comparison_metric": None,
                "paired_repeat_count": 0,
            }
        b_meta = baseline_report.get("metadata") if isinstance(baseline_report.get("metadata"), dict) else {}
        b_env = b_meta.get("execution_environment") if isinstance(b_meta.get("execution_environment"), dict) else {}
        b_art = b_meta.get("build_artifact") if isinstance(b_meta.get("build_artifact"), dict) else {}
        b_soft = b_meta.get("software") if isinstance(b_meta.get("software"), dict) else {}
        b_work = b_meta.get("workload") if isinstance(b_meta.get("workload"), dict) else {}
        b_proto = b_meta.get("protocol") if isinstance(b_meta.get("protocol"), dict) else {}
        b_metrics = baseline_report.get("metrics") if isinstance(baseline_report.get("metrics"), dict) else {}
        b_mem = b_metrics.get("memory_mib") if isinstance(b_metrics.get("memory_mib"), dict) else {}

        if baseline_report.get("report_id") == report.get("report_id"):
            errors.append("baseline_report.report_id must differ from candidate report_id")
        if b_env.get("platform_kind") != platform_kind:
            errors.append("baseline_report platform_kind does not match candidate platform_kind")
        if b_soft.get("upstream_commit") != software.get("upstream_commit"):
            errors.append("baseline_report upstream_commit does not match candidate upstream_commit")
        if b_art.get("build_configuration") != build_art.get("build_configuration"):
            errors.append("baseline_report build_configuration does not match candidate build_configuration")
        for w_key in (
            "scenario_id",
            "save_id_hash",
            "simulation_speed",
            "target_fps_cap",
            "port17_schedule_mode",
        ):
            if b_work.get(w_key) != workload.get(w_key):
                errors.append(f"baseline_report workload.{w_key} does not match candidate workload.{w_key}")

        mem_metric = "android_pss" if platform_kind == "physical_android_arm64" else "process_rss"
        if isinstance(comp, dict) and isinstance(comp.get("memory_comparison_metric"), str):
            mem_metric = comp["memory_comparison_metric"]
        if platform_kind == "physical_android_arm64" and mem_metric != "android_pss":
            errors.append("physical_android_arm64 comparison must use memory_comparison_metric='android_pss'")

        base_tps = b_metrics.get("actual_tps")
        base_mem_val = b_mem.get(mem_metric)
        rep_cnt = b_proto.get("repeat_count") if _is_strict_int(b_proto.get("repeat_count")) else 1
    else:
        if comp is None:
            return {
                "has_paired_baseline": False,
                "comparable": False,
                "errors": [],
                "computed_tps_regression_pct": None,
                "computed_memory_delta_mib": None,
                "memory_comparison_metric": None,
                "paired_repeat_count": 0,
            }
        if not isinstance(comp, dict):
            return {
                "has_paired_baseline": True,
                "comparable": False,
                "errors": ["$.comparison: must be an object or null"],
                "computed_tps_regression_pct": None,
                "computed_memory_delta_mib": None,
                "memory_comparison_metric": None,
                "paired_repeat_count": 0,
            }
        if comp.get("comparison_role") == "baseline_only":
            return {
                "has_paired_baseline": False,
                "comparable": True,
                "errors": [],
                "computed_tps_regression_pct": None,
                "computed_memory_delta_mib": None,
                "memory_comparison_metric": comp.get("memory_comparison_metric"),
                "paired_repeat_count": comp.get("paired_repeat_count", 0),
            }

        if not comp.get("baseline_report_id") or comp.get("baseline_report_id") == report.get("report_id"):
            errors.append("$.comparison.baseline_report_id: must be non-null and distinct from report_id")
        if comp.get("pairing_method") == "none_baseline_only":
            errors.append("$.comparison.pairing_method: candidate_vs_baseline cannot use none_baseline_only")
        if comp.get("workload_identity_matched") is not True:
            errors.append("$.comparison.workload_identity_matched: must be true for comparable paired runs")
        if comp.get("baseline_upstream_commit") != software.get("upstream_commit"):
            errors.append("$.comparison.baseline_upstream_commit: must match $.metadata.software.upstream_commit")
        if comp.get("baseline_build_configuration") != build_art.get("build_configuration"):
            errors.append(
                "$.comparison.baseline_build_configuration: must match $.metadata.build_artifact.build_configuration"
            )

        field_pairs = (
            ("baseline_scenario_id", "scenario_id"),
            ("baseline_save_id_hash", "save_id_hash"),
            ("baseline_simulation_speed", "simulation_speed"),
            ("baseline_target_fps_cap", "target_fps_cap"),
            ("baseline_port17_schedule_mode", "port17_schedule_mode"),
        )
        for comp_field, work_field in field_pairs:
            if comp.get(comp_field) != workload.get(work_field):
                errors.append(
                    f"$.comparison.{comp_field} ({comp.get(comp_field)!r}) != $.metadata.workload.{work_field} ({workload.get(work_field)!r})"
                )

        mem_metric = comp.get("memory_comparison_metric")
        if (
            platform_kind == "physical_android_arm64"
            and report.get("is_synthetic_fixture") is False
            and mem_metric != "android_pss"
        ):
            errors.append(
                "$.comparison.memory_comparison_metric: physical Android comparisons must use 'android_pss'"
            )

        base_meas = comp.get("baseline_measurements")
        if not isinstance(base_meas, dict):
            errors.append("$.comparison.baseline_measurements: required object for candidate_vs_baseline")
            base_tps = None
            base_mem_val = None
        else:
            base_tps = base_meas.get("actual_tps")
            base_mem_val = base_meas.get("memory_steady_state_mib")
        rep_cnt = comp.get("paired_repeat_count") if _is_strict_int(comp.get("paired_repeat_count")) else 0

    cand_tps = metrics.get("actual_tps")
    cand_mem_val = mem_mib.get(mem_metric) if isinstance(mem_metric, str) else None

    computed_tps_reg: float | None = None
    if base_tps is not None and cand_tps is not None:
        if not _is_finite_number(base_tps) or not _is_finite_number(cand_tps) or base_tps <= 0 or cand_tps < 0:
            errors.append(
                f"$.comparison.baseline_measurements.actual_tps: invalid or zero-denominator TPS ({base_tps!r}, candidate={cand_tps!r})"
            )
        else:
            computed_tps_reg = ((float(base_tps) - float(cand_tps)) / float(base_tps)) * 100.0

    computed_mem_delta: float | None = None
    if base_mem_val is not None and cand_mem_val is not None:
        if (
            not _is_finite_number(base_mem_val)
            or not _is_finite_number(cand_mem_val)
            or base_mem_val < 0
            or cand_mem_val < 0
        ):
            errors.append(
                f"$.comparison.baseline_measurements.memory_steady_state_mib: invalid memory value ({base_mem_val!r}, candidate={cand_mem_val!r})"
            )
        else:
            computed_mem_delta = float(cand_mem_val) - float(base_mem_val)

    return {
        "has_paired_baseline": True,
        "comparable": len(errors) == 0,
        "errors": errors,
        "base_tps": base_tps,
        "cand_tps": cand_tps,
        "base_mem": base_mem_val,
        "cand_mem": cand_mem_val,
        "computed_tps_regression_pct": computed_tps_reg,
        "computed_memory_delta_mib": computed_mem_delta,
        "memory_comparison_metric": mem_metric,
        "paired_repeat_count": rep_cnt,
    }


def validate_benchmark_semantics(report: Any) -> list[str]:
    """Enforce domain cross-field consistency, provenance, paired-delta math, and percentile invariants."""
    if not isinstance(report, dict):
        return [f"$: benchmark report root must be a JSON object, got {type(report).__name__}"]

    errors: list[str] = []

    is_synthetic = report.get("is_synthetic_fixture")
    b_class = report.get("benchmark_class")
    v_status = report.get("verification_status")

    meta = report.get("metadata")
    metrics = report.get("metrics")
    variance = report.get("variance_and_limitations")
    if not isinstance(meta, dict) or not isinstance(metrics, dict) or not isinstance(variance, dict):
        return ["$: metadata, metrics, and variance_and_limitations must all be JSON objects"]

    exec_env = meta.get("execution_environment") if isinstance(meta.get("execution_environment"), dict) else {}
    device = meta.get("device") if isinstance(meta.get("device"), dict) else {}
    build_art = meta.get("build_artifact") if isinstance(meta.get("build_artifact"), dict) else {}
    software = meta.get("software") if isinstance(meta.get("software"), dict) else {}
    workload = meta.get("workload") if isinstance(meta.get("workload"), dict) else {}
    sources = meta.get("measurement_sources") if isinstance(meta.get("measurement_sources"), dict) else {}
    protocol = meta.get("protocol") if isinstance(meta.get("protocol"), dict) else {}
    provenance = meta.get("evidence_provenance") if isinstance(meta.get("evidence_provenance"), dict) else {}

    platform_kind = exec_env.get("platform_kind")
    host_os = exec_env.get("host_os")
    cpu_arch = exec_env.get("cpu_arch")
    redacted = variance.get("redaction_applied")

    # 1. Synthetic vs. Local PC vs. Physical Android platform separation
    if is_synthetic is True:
        if platform_kind != "synthetic_host":
            errors.append(
                f"$.metadata.execution_environment.platform_kind: synthetic fixtures must declare 'synthetic_host', got {platform_kind!r}"
            )
        if v_status == "LOCAL_VERIFIED":
            errors.append(
                "$.verification_status: synthetic fixture (is_synthetic_fixture=true) must NEVER claim LOCAL_VERIFIED"
            )
        if b_class == "physical_device_qualification":
            errors.append(
                "$.benchmark_class: synthetic fixture (is_synthetic_fixture=true) must NEVER claim physical_device_qualification"
            )

    if platform_kind == "synthetic_host" and is_synthetic is not True:
        errors.append("$.is_synthetic_fixture: must be true when platform_kind is 'synthetic_host'")

    if platform_kind == "local_pc_rimworld":
        if b_class == "physical_device_qualification":
            errors.append(
                "$.benchmark_class: local_pc_rimworld runs must NEVER claim physical_device_qualification"
            )
        if host_os not in ("windows", "linux", "macos"):
            errors.append(
                f"$.metadata.execution_environment.host_os: local_pc_rimworld requires windows/linux/macos, got {host_os!r}"
            )
        if build_art.get("artifact_kind") != "pc_mod_assembly":
            errors.append(
                "$.metadata.build_artifact.artifact_kind: local_pc_rimworld requires 'pc_mod_assembly'"
            )

    if b_class == "physical_device_qualification":
        if platform_kind != "physical_android_arm64":
            errors.append(
                "$.metadata.execution_environment.platform_kind: physical_device_qualification requires 'physical_android_arm64'"
            )
        if is_synthetic is not False:
            errors.append("$.is_synthetic_fixture: must be false for physical_device_qualification")

    if platform_kind == "physical_android_arm64" and is_synthetic is False:
        if host_os != "android" or cpu_arch != "arm64-v8a":
            errors.append(
                "$.metadata.execution_environment: physical_android_arm64 requires host_os='android' and cpu_arch='arm64-v8a'"
            )
        for dev_key in ("android_version", "gpu_model", "gpu_driver_version", "vulkan_api_version"):
            val = device.get(dev_key)
            if not isinstance(val, str) or val.upper() == "NOT_APPLICABLE":
                errors.append(
                    f"$.metadata.device.{dev_key}: physical Android reports require non-null hardware/OS identity"
                )
        alias = device.get("device_alias_redacted", "")
        if not isinstance(alias, str) or not alias.startswith("device-") or alias == "device-000000":
            errors.append(
                "$.metadata.device.device_alias_redacted: physical Android reports require a salted 'device-<hex>' alias"
            )
        if build_art.get("artifact_kind") != "port17_sideload_apk":
            errors.append(
                "$.metadata.build_artifact.artifact_kind: physical Android reports require 'port17_sideload_apk'"
            )
        if build_art.get("build_configuration") not in ("Debug", "Release"):
            errors.append(
                "$.metadata.build_artifact.build_configuration: physical Android reports require 'Debug' or 'Release'"
            )
        if not build_art.get("package_id"):
            errors.append("$.metadata.build_artifact.package_id: required for physical Android APK runs")
        gfx = workload.get("graphics_settings") if isinstance(workload.get("graphics_settings"), dict) else {}
        for gfx_key in ("render_resolution_px", "ui_scale", "camera_zoom_tier"):
            if gfx.get(gfx_key) is None:
                errors.append(
                    f"$.metadata.workload.graphics_settings.{gfx_key}: required for physical Android runs"
                )

    if v_status == "LOCAL_VERIFIED" or b_class == "physical_device_qualification":
        if is_synthetic is not False:
            errors.append("$.is_synthetic_fixture: must be false for LOCAL_VERIFIED or physical_device_qualification")
        if redacted is not True:
            errors.append(
                "$.variance_and_limitations.redaction_applied: must be true for LOCAL_VERIFIED or physical_device_qualification"
            )
        if software.get("ca_commit") == "UNCOMMITTED_FIXTURE":
            errors.append("$.metadata.software.ca_commit: LOCAL_VERIFIED reports must record a 40-hex commit SHA")
        save_hash = workload.get("save_id_hash", "")
        if isinstance(save_hash, str) and save_hash.startswith("synthetic-seed-"):
            errors.append("$.metadata.workload.save_id_hash: LOCAL_VERIFIED reports must record a sha256:<hex> save digest")
        if provenance.get("collector_execution_host") != "local_owner_workstation":
            errors.append(
                "$.metadata.evidence_provenance.collector_execution_host: LOCAL_VERIFIED requires 'local_owner_workstation'"
            )
        if not build_art.get("artifact_sha256"):
            errors.append("$.metadata.build_artifact.artifact_sha256: LOCAL_VERIFIED requires sha256 artifact digest")
        if not provenance.get("raw_log_bundle_sha256"):
            errors.append(
                "$.metadata.evidence_provenance.raw_log_bundle_sha256: LOCAL_VERIFIED requires local raw log bundle digest"
            )
        if platform_kind == "physical_android_arm64":
            if provenance.get("port17_perf_samples_captured", 0) < 1:
                errors.append(
                    "$.metadata.evidence_provenance.port17_perf_samples_captured: must be >= 1 for LOCAL_VERIFIED Android runs"
                )
            if sources.get("frame_timing_source") == "not_measured":
                errors.append(
                    "$.metadata.measurement_sources.frame_timing_source: must be measured for LOCAL_VERIFIED Android runs"
                )

    # 2. Metadata & speed/target_tps consistency
    active_mods = software.get("active_mods")
    mod_count = software.get("mod_count")
    if isinstance(active_mods, list) and _is_strict_int(mod_count) and mod_count != len(active_mods):
        errors.append(
            f"$.metadata.software.mod_count: mod_count ({mod_count}) != len(active_mods) ({len(active_mods)})"
        )

    rep_idx = protocol.get("repeat_index")
    rep_cnt = protocol.get("repeat_count")
    if _is_strict_int(rep_idx) and _is_strict_int(rep_cnt) and rep_idx > rep_cnt:
        errors.append(f"$.metadata.protocol: repeat_index ({rep_idx}) > repeat_count ({rep_cnt})")

    sim_speed = workload.get("simulation_speed")
    target_tps = metrics.get("target_tps")
    if isinstance(sim_speed, str) and sim_speed in NOMINAL_TARGET_TPS_BY_SPEED and _is_finite_number(target_tps):
        expected_nominal_tps = NOMINAL_TARGET_TPS_BY_SPEED[sim_speed]
        if abs(float(target_tps) - expected_nominal_tps) > 1e-6:
            errors.append(
                f"$.metrics.target_tps: {target_tps} does not match RimWorld nominal target TPS "
                f"{expected_nominal_tps} for simulation_speed={sim_speed!r}"
            )

    # 3. Paired comparison & computed delta verification (never trust unbacked percentages)
    ai = metrics.get("ai_budget") if isinstance(metrics.get("ai_budget"), dict) else {}
    mem = metrics.get("memory_mib") if isinstance(metrics.get("memory_mib"), dict) else {}
    submitted_tps_reg = ai.get("tps_regression_pct")
    submitted_mem_delta = mem.get("steady_state_ai_delta")

    comp_eval = _extract_paired_comparison(report)
    errors.extend(comp_eval["errors"])

    if submitted_tps_reg is not None:
        if not comp_eval["has_paired_baseline"]:
            errors.append(
                "$.metrics.ai_budget.tps_regression_pct: must be null when $.comparison has no paired baseline"
            )
        elif comp_eval["computed_tps_regression_pct"] is None:
            errors.append(
                "$.metrics.ai_budget.tps_regression_pct: cannot report percentage when baseline or candidate actual_tps is null/invalid"
            )
        elif abs(float(submitted_tps_reg) - comp_eval["computed_tps_regression_pct"]) > DELTA_TOLERANCE:
            errors.append(
                f"$.metrics.ai_budget.tps_regression_pct: submitted {submitted_tps_reg} disagrees with "
                f"paired calculation {comp_eval['computed_tps_regression_pct']:.4f}"
            )

    if submitted_mem_delta is not None:
        if not comp_eval["has_paired_baseline"]:
            errors.append(
                "$.metrics.memory_mib.steady_state_ai_delta: must be null when $.comparison has no paired baseline"
            )
        elif comp_eval["computed_memory_delta_mib"] is None:
            errors.append(
                "$.metrics.memory_mib.steady_state_ai_delta: cannot report delta when baseline or candidate memory metric is null/invalid"
            )
        elif abs(float(submitted_mem_delta) - comp_eval["computed_memory_delta_mib"]) > DELTA_TOLERANCE:
            errors.append(
                f"$.metrics.memory_mib.steady_state_ai_delta: submitted {submitted_mem_delta} disagrees with "
                f"paired calculation {comp_eval['computed_memory_delta_mib']:.4f}"
            )

    # 4. Monotonic statistical invariants & explicit unmeasured reason tracking
    ft = metrics.get("frame_time_ms") if isinstance(metrics.get("frame_time_ms"), dict) else {}
    ft_chain = [("p50", ft.get("p50")), ("p95", ft.get("p95")), ("p99", ft.get("p99")), ("max", ft.get("max"))]
    present_ft = [(name, val) for name, val in ft_chain if _is_finite_number(val)]
    for (n1, v1), (n2, v2) in zip(present_ft, present_ft[1:]):
        if v1 > v2:
            errors.append(f"$.metrics.frame_time_ms: monotonic percentile violation {n1} ({v1}) > {n2} ({v2})")

    s33 = ft.get("spike_count_over_33ms")
    s50 = ft.get("spike_count_over_50ms")
    if _is_strict_int(s33) and _is_strict_int(s50) and s50 > s33:
        errors.append(
            f"$.metrics.frame_time_ms: spike_count_over_50ms ({s50}) > spike_count_over_33ms ({s33})"
        )

    td = metrics.get("tick_duration_ms") if isinstance(metrics.get("tick_duration_ms"), dict) else {}
    if _is_finite_number(td.get("p95")) and _is_finite_number(td.get("p99")) and td["p95"] > td["p99"]:
        errors.append(f"$.metrics.tick_duration_ms: p95 ({td['p95']}) > p99 ({td['p99']})")

    ai_chain = [
        ("mean_tick_overhead_us", ai.get("mean_tick_overhead_us")),
        ("p99_tick_overhead_us", ai.get("p99_tick_overhead_us")),
        ("max_tick_overhead_us", ai.get("max_tick_overhead_us")),
    ]
    present_ai = [(name, val) for name, val in ai_chain if _is_finite_number(val)]
    for (n1, v1), (n2, v2) in zip(present_ai, present_ai[1:]):
        if v1 > v2:
            errors.append(f"$.metrics.ai_budget: monotonic violation {n1} ({v1}) > {n2} ({v2})")

    if (
        _is_finite_number(ai.get("max_tick_overhead_us"))
        and _is_finite_number(ai.get("max_frame_cumulative_ai_us"))
        and ai["max_tick_overhead_us"] > ai["max_frame_cumulative_ai_us"]
    ):
        errors.append(
            f"$.metrics.ai_budget: max_tick_overhead_us ({ai['max_tick_overhead_us']}) > "
            f"max_frame_cumulative_ai_us ({ai['max_frame_cumulative_ai_us']})"
        )

    tp = metrics.get("thermal_and_power") if isinstance(metrics.get("thermal_and_power"), dict) else {}
    if (
        _is_finite_number(tp.get("start_temp_celsius"))
        and _is_finite_number(tp.get("peak_temp_celsius"))
        and tp["start_temp_celsius"] > tp["peak_temp_celsius"]
    ):
        errors.append(
            f"$.metrics.thermal_and_power: start_temp_celsius ({tp['start_temp_celsius']}) > peak_temp_celsius ({tp['peak_temp_celsius']})"
        )

    stability = metrics.get("stability") if isinstance(metrics.get("stability"), dict) else {}
    if _is_strict_int(stability.get("save_corruption_count")) and stability["save_corruption_count"] > 0:
        if stability.get("save_roundtrip_verified") is True:
            errors.append(
                "$.metrics.stability: save_roundtrip_verified cannot be true when save_corruption_count > 0"
            )

    reasons = variance.get("unmeasured_metrics_reasons")
    if _contains_any_null_metric(metrics) and (not isinstance(reasons, list) or len(reasons) == 0):
        errors.append(
            "$.variance_and_limitations.unmeasured_metrics_reasons: must explain all null/unavailable metrics"
        )

    return errors


def evaluate_provisional_targets(
    report: Any,
    *,
    baseline_report: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """Fail-closed evaluation of CA-001 Section 11.1 provisional targets using paired measurements.

    Every metric gate and aggregate status evaluates strictly to one of:
    ``PASS``, ``FAIL``, ``NOT_MEASURED``, or ``NOT_APPLICABLE``.
    Missing, synthetic, PC-local, non-comparable, or unverified reports NEVER qualify Android performance.
    """
    if not isinstance(report, dict):
        return {
            "tps_regression_gate": "FAIL",
            "memory_delta_gate": "FAIL",
            "stability_gate": "FAIL",
            "save_integrity_gate": "FAIL",
            "aggregate_target_status": "FAIL",
            "android_qualification_status": "FAIL",
            "qualifies_android_performance": False,
            "computed_tps_regression_pct": None,
            "computed_memory_delta_mib": None,
        }

    meta = report.get("metadata") if isinstance(report.get("metadata"), dict) else {}
    exec_env = meta.get("execution_environment") if isinstance(meta.get("execution_environment"), dict) else {}
    build_art = meta.get("build_artifact") if isinstance(meta.get("build_artifact"), dict) else {}
    workload = meta.get("workload") if isinstance(meta.get("workload"), dict) else {}
    provenance = meta.get("evidence_provenance") if isinstance(meta.get("evidence_provenance"), dict) else {}
    metrics = report.get("metrics") if isinstance(report.get("metrics"), dict) else {}
    stability = metrics.get("stability") if isinstance(metrics.get("stability"), dict) else {}
    comp = report.get("comparison")

    platform_kind = exec_env.get("platform_kind")
    is_synthetic = report.get("is_synthetic_fixture")
    v_status = report.get("verification_status")
    b_class = report.get("benchmark_class")
    autonomy_mode = workload.get("ca_autonomy_mode")

    is_classic_baseline = autonomy_mode == "classic" and (
        comp is None or (isinstance(comp, dict) and comp.get("comparison_role") == "baseline_only")
    )

    comp_eval = _extract_paired_comparison(report, baseline_report=baseline_report)
    computed_tps_reg = comp_eval["computed_tps_regression_pct"]
    computed_mem_delta = comp_eval["computed_memory_delta_mib"]

    # 1. TPS regression & steady-state memory delta gates (computed strictly from paired measurements)
    if is_classic_baseline and baseline_report is None:
        tps_gate = "NOT_APPLICABLE"
        mem_gate = "NOT_APPLICABLE"
    elif not comp_eval["has_paired_baseline"]:
        tps_gate = "NOT_MEASURED"
        mem_gate = "NOT_MEASURED"
    elif not comp_eval["comparable"]:
        tps_gate = "FAIL"
        mem_gate = "FAIL"
    else:
        base_tps = comp_eval.get("base_tps")
        cand_tps = comp_eval.get("cand_tps")
        if base_tps is None or cand_tps is None:
            tps_gate = "NOT_MEASURED"
        elif computed_tps_reg is None:
            tps_gate = "FAIL"
        else:
            tps_gate = "PASS" if computed_tps_reg <= PROVISIONAL_TPS_REGRESSION_LIMIT_PCT else "FAIL"

        base_mem = comp_eval.get("base_mem")
        cand_mem = comp_eval.get("cand_mem")
        if base_mem is None or cand_mem is None:
            mem_gate = "NOT_MEASURED"
        elif computed_mem_delta is None:
            mem_gate = "FAIL"
        else:
            mem_gate = "PASS" if computed_mem_delta <= PROVISIONAL_MEMORY_DELTA_LIMIT_MIB else "FAIL"

    # 2. Stability gate (never coerce missing/null counts to zero!)
    crash_count = stability.get("crash_count")
    anr_count = stability.get("anr_count")
    crash_invalid = crash_count is not None and (not _is_strict_int(crash_count) or crash_count < 0)
    anr_invalid = anr_count is not None and (not _is_strict_int(anr_count) or anr_count < 0)
    if crash_invalid or anr_invalid:
        stability_gate = "FAIL"
    elif (_is_strict_int(crash_count) and crash_count > 0) or (_is_strict_int(anr_count) and anr_count > 0):
        stability_gate = "FAIL"
    elif platform_kind == "physical_android_arm64":
        if crash_count is None or anr_count is None:
            stability_gate = "NOT_MEASURED"
        else:
            stability_gate = "PASS"
    else:
        if crash_count is None:
            stability_gate = "NOT_MEASURED"
        else:
            stability_gate = "PASS"

    # 3. Save integrity gate
    save_corr = stability.get("save_corruption_count")
    save_rt = stability.get("save_roundtrip_verified")
    corr_invalid = save_corr is not None and (not _is_strict_int(save_corr) or save_corr < 0)
    rt_invalid = save_rt is not None and not isinstance(save_rt, bool)
    if corr_invalid or rt_invalid:
        save_gate = "FAIL"
    elif (_is_strict_int(save_corr) and save_corr > 0) or save_rt is False:
        save_gate = "FAIL"
    elif platform_kind == "synthetic_host" and save_corr is None and save_rt is None:
        save_gate = "NOT_APPLICABLE"
    elif save_corr is None or save_rt is None:
        save_gate = "NOT_MEASURED"
    else:
        save_gate = "PASS"

    # 4. Aggregate target evaluation
    all_gates = (tps_gate, mem_gate, stability_gate, save_gate)
    if "FAIL" in all_gates:
        aggregate_status = "FAIL"
    elif is_classic_baseline and baseline_report is None:
        aggregate_status = "NOT_APPLICABLE"
    elif tps_gate == "NOT_MEASURED" or mem_gate == "NOT_MEASURED" or stability_gate == "NOT_MEASURED":
        aggregate_status = "NOT_MEASURED"
    elif platform_kind == "physical_android_arm64" and save_gate != "PASS":
        aggregate_status = "NOT_MEASURED"
    elif tps_gate == "PASS" and mem_gate == "PASS" and stability_gate == "PASS":
        aggregate_status = "PASS"
    else:
        aggregate_status = "NOT_MEASURED"

    # 5. Physical Android qualification gate (fail-closed)
    if is_synthetic is not False or platform_kind != "physical_android_arm64":
        android_qual_status = "NOT_APPLICABLE"
        qualifies_android = False
    elif aggregate_status == "FAIL":
        android_qual_status = "FAIL"
        qualifies_android = False
    elif (
        v_status == "LOCAL_VERIFIED"
        and b_class in ("controlled_overhead", "physical_device_qualification")
        and tps_gate == "PASS"
        and mem_gate == "PASS"
        and stability_gate == "PASS"
        and save_gate == "PASS"
        and comp_eval["memory_comparison_metric"] == "android_pss"
        and comp_eval["paired_repeat_count"] >= 3
        and provenance.get("collector_execution_host") == "local_owner_workstation"
        and bool(provenance.get("raw_log_bundle_sha256"))
        and _is_strict_int(provenance.get("port17_perf_samples_captured"))
        and provenance["port17_perf_samples_captured"] >= 1
        and bool(build_art.get("artifact_sha256"))
    ):
        android_qual_status = "PASS"
        qualifies_android = True
    else:
        android_qual_status = "NOT_MEASURED"
        qualifies_android = False

    return {
        "tps_regression_gate": tps_gate,
        "memory_delta_gate": mem_gate,
        "stability_gate": stability_gate,
        "save_integrity_gate": save_gate,
        "aggregate_target_status": aggregate_status,
        "android_qualification_status": android_qual_status,
        "qualifies_android_performance": qualifies_android,
        "computed_tps_regression_pct": round(computed_tps_reg, 4) if computed_tps_reg is not None else None,
        "computed_memory_delta_mib": round(computed_mem_delta, 4) if computed_mem_delta is not None else None,
    }
