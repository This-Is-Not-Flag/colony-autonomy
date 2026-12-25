#!/usr/bin/env python3
"""Command-line interface for CA Device Lab (`python3 -m tools.device_lab <command>`)."""

from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path
from typing import Any

from . import DEVICE_LAB_VERSION
from .adb import SafeAdbClient
from .apk_verify import load_trusted_build_manifest, resolve_host_jdk_home, resolve_pinned_sdk_tools, verify_build_manifest_against_lock
from .builder import build_port17_test_apk, stage_smoke_test_mod
from .integrity import load_port17_lock, verify_port17_checkout
from .models import (
    DEFAULT_MAX_RUN_TEMP_C,
    DEFAULT_MAX_START_TEMP_C,
    DEFAULT_TEST_LABEL,
    DEFAULT_TEST_PACKAGE,
    LabPaths,
    REPO_ROOT,
    SafetyPolicy,
    resolve_lab_home,
)
from .preflight import _detect_adb_binary, run_preflight
from .runner import (
    cleanup_temporary_device_state,
    redact_private_bundle_to_public_report,
    run_benchmark_workflow,
    run_smoke_workflow,
)


def _finite_float_arg(raw: str) -> float:
    """Parse a finite float CLI argument, rejecting NaN, Infinity, and -Infinity."""
    try:
        val = float(raw)
    except ValueError as exc:
        raise argparse.ArgumentTypeError(f"invalid numeric value {raw!r}") from exc
    if not math.isfinite(val):
        raise argparse.ArgumentTypeError(f"non-finite numeric value {raw!r} is prohibited")
    return val


def _emit(payload: dict[str, Any], as_json: bool) -> None:
    if as_json:
        print(json.dumps(payload, indent=2, sort_keys=True))
    else:
        status = payload.get("status", "OK" if payload.get("ok") else "ERROR")
        print(f"[ca-device-lab {DEVICE_LAB_VERSION}] status={status} ok={payload.get('ok', True)}")
        for key in ("test_package", "upstream_commit", "can_build_port17_apk", "apk_sha256", "raw_log_bundle_sha256"):
            if key in payload and payload[key] is not None:
                print(f"  {key}: {payload[key]}")
        for item in payload.get("blockers", []) or payload.get("errors", []):
            print(f"  BLOCKER/ERROR: {item}")
        for item in payload.get("missing_prerequisites", []):
            print(f"  MISSING [{item['status']}] {item['id']}: {item['detail']}")


def _build_policy(args: argparse.Namespace) -> SafetyPolicy:
    return SafetyPolicy(
        test_package=getattr(args, "test_package", DEFAULT_TEST_PACKAGE),
        test_label=getattr(args, "test_label", DEFAULT_TEST_LABEL),
        max_start_temp_c=getattr(args, "max_start_temp", DEFAULT_MAX_START_TEMP_C),
        max_run_temp_c=getattr(args, "max_run_temp", DEFAULT_MAX_RUN_TEMP_C),
        authorize_device_writes=bool(getattr(args, "authorize_device_writes", False)),
        authorize_downloads=bool(getattr(args, "authorize_downloads", False)),
        authorize_key_creation=bool(getattr(args, "authorize_key_creation", False)),
        allow_local_dirty=bool(getattr(args, "allow_local_dirty", False)),
    )


def _resolve_opt_path(raw: str | None, env_name: str | None = None) -> Path | None:
    val = raw or (os.environ.get(env_name, "").strip() if env_name else "")
    return Path(val) if val else None


def build_parser() -> argparse.ArgumentParser:
    common = argparse.ArgumentParser(add_help=False)
    common.add_argument(
        "--lab-home",
        type=Path,
        default=argparse.SUPPRESS,
        help="External lab storage root strictly outside the tracked Git repository.",
    )
    common.add_argument(
        "--json",
        action="store_true",
        default=argparse.SUPPRESS,
        help="Emit deterministic machine-readable JSON.",
    )

    parser = argparse.ArgumentParser(
        prog="ca-device-lab",
        description="CA Device Lab — Safe local build, ADB telemetry, redaction, and baseline CLI.",
        parents=[common],
    )
    parser.set_defaults(lab_home=None, json=False)

    sub = parser.add_subparsers(dest="command", required=True)

    p_pre = sub.add_parser("preflight", parents=[common], help="Audit local workstation toolchains and RimWorld 1.7 prerequisites.")
    p_pre.add_argument("--rimworld-dir", default=None, help="Path to verified, legally acquired local RimWorld 1.7 directory.")
    p_pre.add_argument("--harmony-dll", default=None, help="Path to Workshop 1.7 0Harmony.dll.")
    p_pre.add_argument(
        "--attest-lawful-local-install",
        action="store_true",
        help="Explicit project-owner attestation that RIMWORLD_DIR is a verified, legally acquired local installation.",
    )
    p_pre.add_argument("--public-safe", action="store_true", default=True, help="Omit local filesystem paths.")

    p_up = sub.add_parser("verify-upstream", parents=[common], help="Verify local Port17 checkout against upstream/port17.lock.json.")
    p_up.add_argument("--port17-dir", type=Path, default=None, help="Path to local Port17 checkout.")
    p_up.add_argument("--allow-local-dirty", action="store_true", help="Allow dirty Port17 checkout (marks ineligible for official evidence).")

    p_dev = sub.add_parser("discover-devices", parents=[common], help="Inspect authorized physical Android devices via read-only ADB.")
    p_dev.add_argument("--serial", default=None, help="Explicit ADB device serial.")

    p_vds = sub.add_parser(
        "verify-device-setup",
        parents=[common],
        help="Read-only verify installed isolated lab APK signature/hash and on-device PortSetup game import gate.",
    )
    p_vds.add_argument("--serial", required=True, help="Explicit ADB device serial.")
    p_vds.add_argument("--test-package", default=DEFAULT_TEST_PACKAGE)
    p_vds.add_argument("--expected-apk-sha256", default=None)
    p_vds.add_argument("--trusted-signing-cert-sha256", default=None)

    p_bld = sub.add_parser("build", parents=[common], help="Build (or dry-run) isolated side-by-side Port17 TEST_PACKAGE APK.")
    p_bld.add_argument("--test-package", default=DEFAULT_TEST_PACKAGE)
    p_bld.add_argument("--test-label", default=DEFAULT_TEST_LABEL)
    p_bld.add_argument("--rimworld-dir", default=None)
    p_bld.add_argument("--harmony-dll", default=None)
    p_bld.add_argument("--attest-lawful-local-install", action="store_true")
    p_bld.add_argument("--authorize-key-creation", action="store_true")
    p_bld.add_argument("--allow-local-dirty", action="store_true")
    p_bld.add_argument("--dry-run", action="store_true")

    p_mod = sub.add_parser("stage-smoke-mod", parents=[common], help="Compile/stage independent ColonyAutonomy.SmokeTest mod outside repo.")
    p_mod.add_argument("--rimworld-dir", default=None)
    p_mod.add_argument("--dry-run", action="store_true")

    p_smk = sub.add_parser("smoke", parents=[common], help="Run (or dry-run) isolated TEST_PACKAGE startup, RPC, and save round-trip smoke test.")
    p_smk.add_argument("--serial", default=None)
    p_smk.add_argument("--test-package", default=DEFAULT_TEST_PACKAGE)
    p_smk.add_argument("--apk", type=Path, default=None)
    p_smk.add_argument("--expected-apk-sha256", default=None)
    p_smk.add_argument("--trusted-signing-cert-sha256", default=None)
    p_smk.add_argument("--seed-save-file", type=Path, default=None)
    p_smk.add_argument("--seed-save-name", default=None)
    p_smk.add_argument("--roundtrip-save-name", default=None)
    p_smk.add_argument("--with-smoke-mod", action="store_true")
    p_smk.add_argument("--authorize-device-writes", action="store_true")
    p_smk.add_argument("--dry-run", action="store_true")

    p_bmk = sub.add_parser("benchmark", parents=[common], help="Run (or dry-run) controlled physical Android baseline scenario.")
    p_bmk.add_argument("--serial", default=None)
    p_bmk.add_argument("--test-package", default=DEFAULT_TEST_PACKAGE)
    p_bmk.add_argument("--scenario-id", default="ca002-baseline-normal")
    p_bmk.add_argument("--scenario-category", default="normal_operation")
    p_bmk.add_argument("--tier", type=int, default=10, choices=(3, 10, 30, 50, 100, 200))
    p_bmk.add_argument("--save-name", default="ca_lab_baseline_10p")
    p_bmk.add_argument("--save-file", type=Path, default=None)
    p_bmk.add_argument("--repeats", type=int, default=3)
    p_bmk.add_argument("--warmup", type=_finite_float_arg, default=30.0)
    p_bmk.add_argument("--duration", type=_finite_float_arg, default=120.0)
    p_bmk.add_argument("--speed", default="3x", choices=("paused", "1x", "2x", "3x", "4x"))
    p_bmk.add_argument("--fps-cap", type=int, default=60, choices=(30, 60, 90, 120))
    p_bmk.add_argument("--schedule-mode", default="default", choices=("default", "frames", "ticks"))
    p_bmk.add_argument("--max-start-temp", type=_finite_float_arg, default=DEFAULT_MAX_START_TEMP_C)
    p_bmk.add_argument("--max-run-temp", type=_finite_float_arg, default=DEFAULT_MAX_RUN_TEMP_C)
    p_bmk.add_argument("--authorize-device-writes", action="store_true")
    p_bmk.add_argument("--dry-run", action="store_true")

    p_red = sub.add_parser("redact-report", parents=[common], help="Redact private log bundle into schema-v1.1.0 public-safe JSON.")
    p_red.add_argument("--bundle-dir", type=Path, required=True)
    p_red.add_argument("--metadata", type=Path, required=True)
    p_red.add_argument("--output", type=Path, required=True)

    p_cln = sub.add_parser("cleanup", parents=[common], help="Remove temporary agent.txt, perftest.txt, and owned adb forwards safely.")
    p_cln.add_argument("--serial", default=None)
    p_cln.add_argument("--test-package", default=DEFAULT_TEST_PACKAGE)
    p_cln.add_argument("--authorize-device-writes", action="store_true")
    p_cln.add_argument("--dry-run", action="store_true")

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    try:
        args = parser.parse_args(argv)
    except SystemExit as exc:
        return int(exc.code) if isinstance(exc.code, int) else 2

    try:
        lab_home = resolve_lab_home(args.lab_home, repo_root=REPO_ROOT)
        lab_paths = LabPaths(lab_home=lab_home)
    except ValueError as exc:
        _emit({"ok": False, "status": "BLOCKED", "errors": [str(exc)]}, args.json)
        return 2

    if args.command == "preflight":
        res = run_preflight(
            lab_paths=lab_paths,
            repo_root=REPO_ROOT,
            rimworld_dir=_resolve_opt_path(args.rimworld_dir, "RIMWORLD_DIR"),
            harmony_dll=_resolve_opt_path(args.harmony_dll, "HARMONY_DLL"),
            provenance_attested=bool(args.attest_lawful_local_install),
            public_safe=args.public_safe,
        )
        _emit(res, args.json)
        return 0

    if args.command == "verify-upstream":
        target_dir = args.port17_dir or lab_paths.upstream_port17
        res = verify_port17_checkout(target_dir, repo_root=REPO_ROOT, allow_local_dirty=args.allow_local_dirty)
        _emit(res, args.json)
        return 0 if res["ok"] else 1

    if args.command == "discover-devices":
        adb_bin = _detect_adb_binary(lab_paths.deps_dir)
        if adb_bin is None:
            res = {"ok": False, "status": "LOCAL_REQUIRED", "errors": ["ADB binary not found on workstation."]}
            _emit(res, args.json)
            return 1
        adb = SafeAdbClient(str(adb_bin), owned_forwards_file=lab_paths.owned_forwards_file)
        sel = adb.select_device(args.serial)
        if not sel["ok"]:
            _emit({"ok": False, "status": sel["status"], "errors": [sel["reason"]]}, args.json)
            return 1
        profile = adb.discover_device_profile(sel["serial"])
        thermal = adb.read_thermal(sel["serial"])
        valid_thermal, thermal_reason = thermal.monitoring_valid()
        ok = profile.is_physical_device and valid_thermal
        res = {
            "ok": ok,
            "status": "LOCAL_VERIFIED" if ok else "BLOCKED",
            "device": profile.to_dict(),
            "thermal": thermal.to_dict(),
            "errors": ([] if profile.is_physical_device else profile.warnings)
            + ([] if valid_thermal else [thermal_reason or "Thermal monitoring unavailable."]),
        }
        _emit(res, args.json)
        return 0 if ok else 1

    try:
        policy = _build_policy(args)
    except ValueError as exc:
        _emit({"ok": False, "status": "BLOCKED", "errors": [str(exc)]}, args.json)
        return 2

    if args.command == "verify-device-setup":
        adb_bin = _detect_adb_binary(lab_paths.deps_dir)
        if adb_bin is None:
            _emit({"ok": False, "status": "LOCAL_REQUIRED", "errors": ["ADB binary not found on workstation."]}, args.json)
            return 1
        adb = SafeAdbClient(str(adb_bin), policy=policy, owned_forwards_file=lab_paths.owned_forwards_file)
        sel = adb.select_device(args.serial, require_explicit_serial=True)
        if not sel["ok"]:
            _emit({"ok": False, "status": sel["status"], "errors": [sel["reason"]]}, args.json)
            return 1
        sdk_tools = resolve_pinned_sdk_tools(lab_paths.deps_dir)
        eff_jdk_home = sdk_tools["jdk_home"] or resolve_host_jdk_home(lab_paths.deps_dir)
        manifest_path = lab_paths.build_manifest_path(policy.test_package)
        lock = load_port17_lock(REPO_ROOT)
        expected_rw_full = str(lock.get("supported_rimworld_versions", {}).get("official_release_revision", "1.7.5028 rev893"))
        if not manifest_path.is_file() or manifest_path.is_symlink():
            _emit(
                {
                    "ok": False,
                    "status": "BLOCKED",
                    "official_evidence_eligible": False,
                    "errors": [
                        f"Verified local build manifest ({manifest_path.name}) is missing; official device setup verification requires keystore-bound build manifest provenance."
                    ],
                },
                args.json,
            )
            return 1
        try:
            loaded_manifest = load_trusted_build_manifest(manifest_path)
            manifest_ok, manifest_errs = verify_build_manifest_against_lock(
                loaded_manifest, lock, expected_package_id=policy.test_package
            )
            if not manifest_ok:
                _emit(
                    {
                        "ok": False,
                        "status": "BLOCKED",
                        "official_evidence_eligible": False,
                        "errors": manifest_errs,
                    },
                    args.json,
                )
                return 1
            apk_ver = adb.verify_installed_lab_apk(
                sel["serial"],
                policy.test_package,
                build_manifest_path=manifest_path,
                expected_apk_sha256=args.expected_apk_sha256,
                trusted_signing_cert_sha256=args.trusted_signing_cert_sha256,
                apksigner_binary=sdk_tools["apksigner"],
                aapt2_binary=sdk_tools["aapt2"],
                jdk_home=eff_jdk_home,
                require_apksigner=True,
                require_aapt2=True,
                require_port_setup_asset=True,
            )
            setup_ver = adb.verify_imported_game_setup(
                sel["serial"],
                policy.test_package,
                expected_rimworld_version_full=expected_rw_full,
                expected_port_setup_rules_hash=apk_ver["port_setup_rules_hash"],
                require_expected_rules_hash=True,
            )
        except (FileNotFoundError, PermissionError, RuntimeError, ValueError) as exc:
            _emit({"ok": False, "status": "BLOCKED", "official_evidence_eligible": False, "errors": [str(exc)]}, args.json)
            return 1
        overall_ok = bool(apk_ver["verified"] and setup_ver["ok"])
        out = {
            "ok": overall_ok,
            "status": "LOCAL_VERIFIED" if overall_ok else setup_ver["status"],
            "official_evidence_eligible": overall_ok,
            "installed_apk": apk_ver,
            "imported_game_setup": setup_ver,
            "blockers": setup_ver["blockers"],
        }
        _emit(out, args.json)
        return 0 if overall_ok else 1

    if args.command == "build":
        res = build_port17_test_apk(
            lab_paths=lab_paths,
            policy=policy,
            rimworld_dir=_resolve_opt_path(args.rimworld_dir, "RIMWORLD_DIR"),
            harmony_dll=_resolve_opt_path(args.harmony_dll, "HARMONY_DLL"),
            provenance_attested=bool(args.attest_lawful_local_install),
            repo_root=REPO_ROOT,
            dry_run=args.dry_run,
        )
        _emit(res, args.json)
        return 0 if res["ok"] else 1

    if args.command == "stage-smoke-mod":
        res = stage_smoke_test_mod(
            lab_paths=lab_paths,
            rimworld_dir=_resolve_opt_path(args.rimworld_dir, "RIMWORLD_DIR"),
            repo_root=REPO_ROOT,
            dry_run=args.dry_run,
        )
        _emit(res, args.json)
        return 0 if res["ok"] else 1

    adb_bin = _detect_adb_binary(lab_paths.deps_dir)
    adb_client = (
        SafeAdbClient(str(adb_bin), policy=policy, owned_forwards_file=lab_paths.owned_forwards_file)
        if adb_bin
        else None
    )

    if args.command == "smoke":
        try:
            res = run_smoke_workflow(
                adb_client,
                lab_paths=lab_paths,
                policy=policy,
                serial=args.serial,
                apk_path=args.apk,
                expected_apk_sha256=args.expected_apk_sha256,
                trusted_signing_cert_sha256=args.trusted_signing_cert_sha256,
                with_smoke_mod=args.with_smoke_mod,
                seed_save_file=args.seed_save_file,
                seed_save_name=args.seed_save_name,
                save_roundtrip_name=args.roundtrip_save_name,
                dry_run=args.dry_run,
                repo_root=REPO_ROOT,
            )
        except ValueError as exc:
            _emit({"ok": False, "status": "BLOCKED", "errors": [str(exc)]}, args.json)
            return 2
        _emit(res, args.json)
        return 0 if res["ok"] else 1

    if args.command == "benchmark":
        try:
            res = run_benchmark_workflow(
                adb_client,
                lab_paths=lab_paths,
                policy=policy,
                scenario_id=args.scenario_id,
                scenario_category=args.scenario_category,
                population_tier=args.tier,
                save_name=args.save_name,
                save_file=args.save_file,
                repeats=args.repeats,
                warmup_seconds=args.warmup,
                measurement_seconds=args.duration,
                simulation_speed=args.speed,
                target_fps_cap=args.fps_cap,
                port17_schedule_mode=args.schedule_mode,
                serial=args.serial,
                dry_run=args.dry_run,
                repo_root=REPO_ROOT,
            )
        except ValueError as exc:
            _emit({"ok": False, "status": "BLOCKED", "errors": [str(exc)]}, args.json)
            return 2
        _emit(res, args.json)
        return 0 if res["ok"] else 1

    if args.command == "redact-report":
        res = redact_private_bundle_to_public_report(
            private_bundle_dir=args.bundle_dir,
            metadata_file=args.metadata,
            output_path=args.output,
            repo_root=REPO_ROOT,
        )
        _emit(res, args.json)
        return 0 if res["ok"] else 1

    if args.command == "cleanup":
        res = cleanup_temporary_device_state(
            adb_client,
            serial=args.serial,
            policy=policy,
            dry_run=args.dry_run,
        )
        _emit(res, args.json)
        return 0 if res["ok"] else 1

    return 2


if __name__ == "__main__":
    raise SystemExit(main())
