#!/usr/bin/env python3
"""Zero-dependency Draft 2020-12 JSON Schema subset and semantic validator for Colony Autonomy."""

from __future__ import annotations

import json
import re
from typing import Any


def _matches_json_type(value: Any, expected_type: str) -> bool:
    if expected_type == "null":
        return value is None
    if expected_type == "boolean":
        return isinstance(value, bool)
    if expected_type == "integer":
        return isinstance(value, int) and not isinstance(value, bool)
    if expected_type == "number":
        return isinstance(value, (int, float)) and not isinstance(value, bool)
    if expected_type == "string":
        return isinstance(value, str)
    if expected_type == "array":
        return isinstance(value, list)
    if expected_type == "object":
        return isinstance(value, dict)
    return False


def _resolve_ref(root_schema: dict[str, Any], ref: str) -> dict[str, Any]:
    if not ref.startswith("#/"):
        raise ValueError(f"Unsupported external $ref: {ref}")
    node: Any = root_schema
    for part in ref[2:].split("/"):
        key = part.replace("~1", "/").replace("~0", "~")
        node = node[key]
    if not isinstance(node, dict):
        raise ValueError(f"Resolved $ref is not a schema object: {ref}")
    return node


def validate_json_schema(
    instance: Any,
    schema: dict[str, Any],
    *,
    root_schema: dict[str, Any] | None = None,
    path: str = "$",
) -> list[str]:
    """Validate ``instance`` against a JSON Schema Draft 2020-12 subset. Returns a list of error strings."""
    root = root_schema if root_schema is not None else schema
    errors: list[str] = []

    if "$ref" in schema:
        target = _resolve_ref(root, schema["$ref"])
        errors.extend(validate_json_schema(instance, target, root_schema=root, path=path))

    if "const" in schema and instance != schema["const"]:
        errors.append(f"{path}: expected const {schema['const']!r}, got {instance!r}")

    if "enum" in schema and instance not in schema["enum"]:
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

    if isinstance(instance, (int, float)) and not isinstance(instance, bool):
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
            serialized = [json.dumps(item, sort_keys=True) for item in instance]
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


def validate_benchmark_semantics(report: dict[str, Any]) -> list[str]:
    """Enforce domain-specific anti-fabrication, redaction, and statistical ordering invariants."""
    errors: list[str] = []

    is_synthetic = report.get("is_synthetic_fixture")
    b_class = report.get("benchmark_class")
    v_status = report.get("verification_status")
    variance = report.get("variance_and_limitations", {})
    redacted = variance.get("redaction_applied")

    # 1. Anti-fabrication rules (CA-001 Sections 4.3 & 12)
    if is_synthetic is True:
        if v_status == "LOCAL_VERIFIED":
            errors.append(
                "$.verification_status: synthetic fixture (is_synthetic_fixture=true) must NEVER claim LOCAL_VERIFIED"
            )
        if b_class == "physical_device_qualification":
            errors.append(
                "$.benchmark_class: synthetic fixture (is_synthetic_fixture=true) must NEVER claim physical_device_qualification"
            )

    if b_class == "physical_device_qualification" or v_status == "LOCAL_VERIFIED":
        if is_synthetic is not False:
            errors.append("$.is_synthetic_fixture: must be false for LOCAL_VERIFIED or physical_device_qualification")
        if redacted is not True:
            errors.append(
                "$.variance_and_limitations.redaction_applied: must be true for LOCAL_VERIFIED or physical_device_qualification"
            )
        ca_commit = report.get("metadata", {}).get("software", {}).get("ca_commit", "")
        if ca_commit == "UNCOMMITTED_FIXTURE":
            errors.append("$.metadata.software.ca_commit: real qualification reports must record a 40-hex commit SHA")

    # 2. Metadata consistency
    meta = report.get("metadata", {})
    software = meta.get("software", {})
    active_mods = software.get("active_mods")
    mod_count = software.get("mod_count")
    if isinstance(active_mods, list) and isinstance(mod_count, int) and mod_count != len(active_mods):
        errors.append(
            f"$.metadata.software.mod_count: mod_count ({mod_count}) != len(active_mods) ({len(active_mods)})"
        )

    protocol = meta.get("protocol", {})
    rep_idx = protocol.get("repeat_index")
    rep_cnt = protocol.get("repeat_count")
    if isinstance(rep_idx, int) and isinstance(rep_cnt, int) and rep_idx > rep_cnt:
        errors.append(f"$.metadata.protocol: repeat_index ({rep_idx}) > repeat_count ({rep_cnt})")

    # 3. Monotonic statistical invariants
    metrics = report.get("metrics", {})
    ft = metrics.get("frame_time_ms", {})
    ft_chain = [("p50", ft.get("p50")), ("p95", ft.get("p95")), ("p99", ft.get("p99")), ("max", ft.get("max"))]
    present_ft = [(name, val) for name, val in ft_chain if isinstance(val, (int, float))]
    for (n1, v1), (n2, v2) in zip(present_ft, present_ft[1:]):
        if v1 > v2:
            errors.append(f"$.metrics.frame_time_ms: monotonic percentile violation {n1} ({v1}) > {n2} ({v2})")

    s33 = ft.get("spike_count_over_33ms")
    s50 = ft.get("spike_count_over_50ms")
    if isinstance(s33, int) and isinstance(s50, int) and s50 > s33:
        errors.append(
            f"$.metrics.frame_time_ms: spike_count_over_50ms ({s50}) > spike_count_over_33ms ({s33})"
        )

    td = metrics.get("tick_duration_ms", {})
    if (
        isinstance(td.get("p95"), (int, float))
        and isinstance(td.get("p99"), (int, float))
        and td["p95"] > td["p99"]
    ):
        errors.append(f"$.metrics.tick_duration_ms: p95 ({td['p95']}) > p99 ({td['p99']})")

    ai = metrics.get("ai_budget", {})
    if (
        isinstance(ai.get("mean_tick_overhead_us"), (int, float))
        and isinstance(ai.get("max_tick_overhead_us"), (int, float))
        and ai["mean_tick_overhead_us"] > ai["max_tick_overhead_us"]
    ):
        errors.append(
            f"$.metrics.ai_budget: mean_tick_overhead_us ({ai['mean_tick_overhead_us']}) > max_tick_overhead_us ({ai['max_tick_overhead_us']})"
        )

    tp = metrics.get("thermal_and_power", {})
    if (
        isinstance(tp.get("start_temp_celsius"), (int, float))
        and isinstance(tp.get("peak_temp_celsius"), (int, float))
        and tp["start_temp_celsius"] > tp["peak_temp_celsius"]
    ):
        errors.append(
            f"$.metrics.thermal_and_power: start_temp_celsius ({tp['start_temp_celsius']}) > peak_temp_celsius ({tp['peak_temp_celsius']})"
        )

    return errors


def evaluate_provisional_targets(report: dict[str, Any]) -> dict[str, Any]:
    """Evaluate CA-001 Section 11.1 provisional AI overhead targets without mutating report data."""
    metrics = report.get("metrics", {})
    tps_reg = metrics.get("ai_budget", {}).get("tps_regression_pct")
    mem_delta = metrics.get("memory_mib", {}).get("steady_state_ai_delta")
    stability = metrics.get("stability", {})

    tps_ok = True if tps_reg is None else (tps_reg <= 5.0)
    mem_ok = True if mem_delta is None else (mem_delta <= 50.0)
    stability_ok = (stability.get("crash_count", 0) == 0) and (stability.get("anr_count", 0) == 0)

    return {
        "within_provisional_tps_target_5pct": tps_ok,
        "within_provisional_memory_target_50mib": mem_ok,
        "zero_crashes_and_anrs": stability_ok,
        "all_provisional_targets_met": tps_ok and mem_ok and stability_ok,
    }
