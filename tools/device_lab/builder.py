"""Reproducible local Port17 TEST_PACKAGE build and independent smoke mod staging."""

from __future__ import annotations

import json
import os
from pathlib import Path
import shutil
from typing import Any

from .apk_verify import (
    build_java_tool_env,
    extract_keystore_cert_sha256,
    resolve_host_jdk_home,
    resolve_pinned_roslyn_csc,
    resolve_pinned_sdk_tools,
    verify_apk_before_install,
)
from .command_runner import CommandRunner, SubprocessRunner
from .integrity import load_port17_lock, sha256_file, verify_port17_checkout, verify_rimworld_installation
from .models import (
    DEFAULT_BUILD_STEP_TIMEOUT_S,
    LabPaths,
    REPO_ROOT,
    SafetyPolicy,
    assert_outside_repo,
    validate_test_package,
)

# Exact ordered 10-step build graph from pinned Port17 `v2026.12.05` (`31b10332`, `host/build-all.sh`) + side-by-side TEST_PACKAGE
PORT17_BUILD_STEPS: tuple[tuple[str, list[str], dict[str, str]], ...] = (
    ("patch", ["bash", "patch/build.sh"], {}),
    ("hooks", ["bash", "hooks/build.sh"], {}),
    ("stage", ["bash", "host/stage.sh", "build"], {}),
    ("windowing", ["bash", "windowing/build.sh"], {}),
    ("mobile", ["bash", "mobile/build.sh"], {}),
    ("workshop", ["bash", "workshop/build.sh"], {}),
    ("setup", ["bash", "setup/build.sh"], {}),
    ("corelib", ["bash", "host/corelib.sh"], {}),
    ("native", ["bash", "native/build.sh"], {}),
    ("apk", ["bash", "host/build.sh"], {"PAYLOAD": "port"}),
)


def _find_git_bash() -> str | None:
    for cand in (
        r"C:\Program Files\Git\bin\bash.exe",
        r"C:\Program Files (x86)\Git\bin\bash.exe",
        shutil.which("bash"),
    ):
        if cand and Path(cand).is_file():
            return str(Path(cand))
    return None


def _cleanup_build_outputs(*paths: Path) -> None:
    for p in paths:
        try:
            p.unlink(missing_ok=True)
        except OSError:
            pass


def build_port17_test_apk(
    *,
    lab_paths: LabPaths,
    policy: SafetyPolicy,
    rimworld_dir: Path | None,
    harmony_dll: Path | None,
    provenance_attested: bool = False,
    apksigner_binary: Path | None = None,
    aapt2_binary: Path | None = None,
    keytool_binary: Path | None = None,
    bash_binary: str | None = None,
    repo_root: Path = REPO_ROOT,
    dry_run: bool = False,
    runner: CommandRunner | None = None,
) -> dict[str, Any]:
    """Build or dry-run a reproducible side-by-side Port17 tester APK strictly outside tracked repo.

    Signing & provenance contract (`CA-002-R2` Findings #1 & #5):
    - Refuses any pre-existing `port17.keystore` inside `<LAB_HOME>/upstream/port17`.
    - Removes stale `<pkg>-port17-tester.apk` and `<pkg>-build-manifest.json` before starting so a
      failed build can NEVER leave a stale approved manifest behind.
    - Extracts the expected signer certificate SHA-256 directly from `<LAB_HOME>/keys/calab.keystore`
      via `keytool` (never self-attesting from the built APK) and verifies the output APK
      cryptographically with `apksigner verify --print-certs` and `aapt2 dump badging`.
    """
    safe_pkg = validate_test_package(policy.test_package)
    assert_outside_repo(lab_paths.lab_home, repo_root)
    cmd_runner = runner or SubprocessRunner()
    lock = load_port17_lock(repo_root)
    modprep_rules_version = int(lock.get("runtime_target", {}).get("modprep_rules_version", 16))

    expected_apk_rel = "build/port17-tester-test.apk"
    expected_apk_path = lab_paths.upstream_port17 / expected_apk_rel
    staged_apk_path = lab_paths.staged_apk_path(safe_pkg)
    manifest_path = lab_paths.build_manifest_path(safe_pkg)
    upstream_ks = lab_paths.upstream_port17 / "port17.keystore"

    port17_check = verify_port17_checkout(
        lab_paths.upstream_port17,
        repo_root=repo_root,
        allow_local_dirty=policy.allow_local_dirty,
        runner=cmd_runner,
    )
    game_check = verify_rimworld_installation(
        rimworld_dir,
        harmony_dll,
        repo_root=repo_root,
        provenance_attested=provenance_attested,
    )

    planned_steps = []
    for name, argv, extra_env in PORT17_BUILD_STEPS:
        step_env = dict(extra_env)
        if name == "apk":
            step_env["TEST_PACKAGE"] = safe_pkg
            step_env["TEST_LABEL"] = policy.test_label
        planned_steps.append({"step": name, "command": argv, "env_overrides": step_env})

    if dry_run:
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "official_evidence_eligible": bool(
                port17_check.get("official_evidence_eligible")
                and not port17_check.get("dirty", False)
                and game_check["ok"]
            ),
            "upstream_commit": lock["pinned_commit_sha"],
            "upstream_dirty": bool(port17_check.get("dirty", False)),
            "modprep_rules_version": modprep_rules_version,
            "test_package": safe_pkg,
            "test_label": policy.test_label,
            "upstream_verified": port17_check["ok"],
            "game_inputs_verified": game_check["ok"],
            "lawful_provenance_attested": game_check["lawful_provenance_attested"],
            "keystore_outside_repo": True,
            "keystore_present": lab_paths.keystore_path.is_file(),
            "planned_steps": planned_steps,
            "expected_apk_name": staged_apk_path.name,
            "apk_built": False,
            "apk_sha256": None,
            "signing_cert_sha256": None,
            "blockers": port17_check["errors"] + game_check["errors"],
        }

    # Remove stale staged APK / approved manifest BEFORE validation & build so failure never leaves stale trust
    _cleanup_build_outputs(staged_apk_path, manifest_path, expected_apk_path)

    if upstream_ks.exists() or upstream_ks.is_symlink():
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "upstream_commit": lock["pinned_commit_sha"],
            "modprep_rules_version": modprep_rules_version,
            "test_package": safe_pkg,
            "test_label": policy.test_label,
            "apk_built": False,
            "apk_sha256": None,
            "signing_cert_sha256": None,
            "step_results": [],
            "blockers": [
                "Refused pre-existing port17.keystore inside upstream Port17 checkout; "
                "dedicated <LAB_HOME>/keys/calab.keystore must be the sole signing authority."
            ],
        }

    sdk_tools = resolve_pinned_sdk_tools(lab_paths.deps_dir)
    eff_apksigner = apksigner_binary or sdk_tools["apksigner"]
    eff_aapt2 = aapt2_binary or sdk_tools["aapt2"]
    eff_keytool = keytool_binary or sdk_tools["keytool"]
    eff_jdk_home = sdk_tools["jdk_home"] or resolve_host_jdk_home(lab_paths.deps_dir)

    blockers: list[str] = []
    if not port17_check["ok"]:
        blockers.extend(port17_check["errors"])
    if not game_check["ok"]:
        blockers.extend(game_check["errors"])
    if not os.environ.get("PORT17_KS_PASS"):
        blockers.append(
            "PORT17_KS_PASS environment variable is unset (required to sign isolated TEST_PACKAGE APK without storing passwords on disk)."
        )
    if not lab_paths.keystore_path.is_file() and not policy.authorize_key_creation:
        blockers.append(
            "Dedicated lab signing keystore (<LAB_HOME>/keys/calab.keystore) does not exist; "
            "automatic signing key creation is refused without explicit --authorize-key-creation."
        )
    bash_exe = bash_binary or _find_git_bash()
    if bash_exe is None:
        blockers.append("Git Bash (bash.exe) was not found; Port17 build scripts require Git Bash.")
    if not (lab_paths.deps_dir / ".fetched").is_dir():
        blockers.append(
            "Port17 pinned dependencies directory is not initialized (run host/fetch-deps.sh with owner authorization)."
        )
    for tool_label, tool_bin in (("apksigner", eff_apksigner), ("aapt2", eff_aapt2), ("keytool", eff_keytool)):
        if tool_bin is None or not tool_bin.is_file() or tool_bin.is_symlink():
            blockers.append(
                f"Pinned SDK/JDK verification binary '{tool_label}' is missing from DEPS_DIR."
            )

    if blockers:
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "upstream_commit": lock["pinned_commit_sha"],
            "modprep_rules_version": modprep_rules_version,
            "test_package": safe_pkg,
            "test_label": policy.test_label,
            "apk_built": False,
            "apk_sha256": None,
            "signing_cert_sha256": None,
            "step_results": [],
            "blockers": blockers,
        }

    lab_paths.ensure_dirs()
    assert (
        rimworld_dir is not None
        and harmony_dll is not None
        and bash_exe is not None
        and eff_apksigner is not None
        and eff_aapt2 is not None
        and eff_keytool is not None
    )

    # Create dedicated lab keystore outside upstream checkout ONLY when explicitly authorized
    if not lab_paths.keystore_path.is_file():
        gen_res = cmd_runner.run(
            [
                str(eff_keytool),
                "-genkeypair",
                "-keystore",
                str(lab_paths.keystore_path),
                "-alias",
                "port",
                "-keyalg",
                "RSA",
                "-keysize",
                "2048",
                "-validity",
                "10000",
                "-storepass:env",
                "PORT17_KS_PASS",
                "-keypass:env",
                "PORT17_KS_PASS",
                "-dname",
                "CN=port17-calab",
            ],
            timeout=30.0,
            env=build_java_tool_env(eff_jdk_home),
        )
        if gen_res.returncode != 0 or not lab_paths.keystore_path.is_file():
            _cleanup_build_outputs(lab_paths.keystore_path)
            return {
                "ok": False,
                "dry_run": False,
                "status": "BLOCKED",
                "upstream_commit": lock["pinned_commit_sha"],
                "modprep_rules_version": modprep_rules_version,
                "test_package": safe_pkg,
                "test_label": policy.test_label,
                "apk_built": False,
                "apk_sha256": None,
                "signing_cert_sha256": None,
                "step_results": [],
                "blockers": [f"Dedicated lab keystore creation failed (exit {gen_res.returncode})."],
            }

    # Bind expected signing certificate SHA-256 directly from the dedicated lab keystore (no self-attestation)
    try:
        expected_keystore_cert_sha256 = extract_keystore_cert_sha256(
            lab_paths.keystore_path,
            keytool_binary=eff_keytool,
            jdk_home=eff_jdk_home,
            runner=cmd_runner,
        )
    except (FileNotFoundError, PermissionError, ValueError) as exc:
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "upstream_commit": lock["pinned_commit_sha"],
            "modprep_rules_version": modprep_rules_version,
            "test_package": safe_pkg,
            "test_label": policy.test_label,
            "apk_built": False,
            "apk_sha256": None,
            "signing_cert_sha256": None,
            "step_results": [],
            "blockers": [f"Failed inspecting dedicated lab keystore certificate: {exc}"],
        }

    base_env = dict(os.environ)
    if eff_jdk_home is not None:
        base_env["JAVA_HOME"] = str(eff_jdk_home)
    base_env["DEPS_DIR"] = lab_paths.deps_dir.as_posix()
    base_env["RIMWORLD_DIR"] = rimworld_dir.resolve().as_posix()
    base_env["HARMONY_DLL"] = harmony_dll.resolve().as_posix()

    step_results: list[dict[str, Any]] = []
    try:
        shutil.copy2(lab_paths.keystore_path, upstream_ks)
        for name, argv, extra_env in PORT17_BUILD_STEPS:
            step_env = dict(base_env)
            step_env.update(extra_env)
            if name == "apk":
                step_env["TEST_PACKAGE"] = safe_pkg
                step_env["TEST_LABEL"] = policy.test_label
            actual_cmd = [bash_exe, *argv[1:]]
            res = cmd_runner.run(
                actual_cmd,
                timeout=DEFAULT_BUILD_STEP_TIMEOUT_S,
                cwd=lab_paths.upstream_port17,
                env=step_env,
            )
            step_results.append(
                {
                    "step": name,
                    "command": argv,
                    "returncode": res.returncode,
                    "duration_s": res.duration_s,
                    "timed_out": res.timed_out,
                    "cancelled": res.cancelled,
                }
            )
            if res.returncode != 0:
                _cleanup_build_outputs(staged_apk_path, manifest_path, expected_apk_path)
                return {
                    "ok": False,
                    "dry_run": False,
                    "status": "BLOCKED",
                    "upstream_commit": lock["pinned_commit_sha"],
                    "modprep_rules_version": modprep_rules_version,
                    "test_package": safe_pkg,
                    "test_label": policy.test_label,
                    "apk_built": False,
                    "apk_sha256": None,
                    "signing_cert_sha256": None,
                    "failed_step": name,
                    "step_results": step_results,
                    "blockers": [f"Port17 build step '{name}' failed with exit code {res.returncode}."],
                }
    except BaseException:
        _cleanup_build_outputs(staged_apk_path, manifest_path, expected_apk_path)
        raise
    finally:
        # Never leave temporary keystore inside the pinned upstream checkout
        _cleanup_build_outputs(upstream_ks)

    if not expected_apk_path.is_file() or expected_apk_path.is_symlink():
        _cleanup_build_outputs(staged_apk_path, manifest_path)
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "upstream_commit": lock["pinned_commit_sha"],
            "modprep_rules_version": modprep_rules_version,
            "test_package": safe_pkg,
            "test_label": policy.test_label,
            "apk_built": False,
            "apk_sha256": None,
            "signing_cert_sha256": None,
            "step_results": step_results,
            "blockers": [f"Build completed without producing expected APK '{expected_apk_rel}'."],
        }

    shutil.copy2(expected_apk_path, staged_apk_path)
    _cleanup_build_outputs(expected_apk_path)
    apk_digest = f"sha256:{sha256_file(staged_apk_path)}"

    try:
        verified_apk = verify_apk_before_install(
            staged_apk_path,
            expected_package_id=safe_pkg,
            expected_apk_sha256=apk_digest,
            trusted_signing_cert_sha256=expected_keystore_cert_sha256,
            apksigner_binary=eff_apksigner,
            aapt2_binary=eff_aapt2,
            jdk_home=eff_jdk_home,
            require_apksigner=True,
            require_aapt2=True,
            require_port_setup_asset=True,
            runner=cmd_runner,
        )
    except (FileNotFoundError, PermissionError, ValueError) as exc:
        _cleanup_build_outputs(staged_apk_path, manifest_path)
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "official_evidence_eligible": False,
            "upstream_commit": lock["pinned_commit_sha"],
            "modprep_rules_version": modprep_rules_version,
            "test_package": safe_pkg,
            "test_label": policy.test_label,
            "apk_built": False,
            "apk_sha256": None,
            "signing_cert_sha256": None,
            "step_results": step_results,
            "blockers": [f"Built APK failed cryptographic/manifest verification against lab keystore: {exc}"],
        }

    official_eligible = bool(
        port17_check.get("official_evidence_eligible")
        and not port17_check.get("dirty", False)
        and game_check["ok"]
    )
    dotnet_runtime_version = str(lock.get("runtime_target", {}).get("dotnet_version", "10.0.12"))
    manifest = {
        "manifest_schema_version": "1.1.0",
        "official_evidence_eligible": official_eligible,
        "upstream_commit": port17_check.get("actual_commit_sha") or lock["pinned_commit_sha"],
        "upstream_tree": port17_check.get("actual_tree_sha") or lock.get("pinned_tree_sha"),
        "upstream_dirty": bool(port17_check.get("dirty", False)),
        "dotnet_runtime_version": dotnet_runtime_version,
        "modprep_rules_version": modprep_rules_version,
        "test_package": safe_pkg,
        "manifest_package_verified": verified_apk["package_id"],
        "apk_name": staged_apk_path.name,
        "apk_sha256": apk_digest,
        "signing_cert_sha256": expected_keystore_cert_sha256,
        "port_setup_rules_hash": verified_apk["port_setup_rules_hash"],
        "port_setup_target_build": verified_apk["port_setup_target_build"],
        "keystore_fingerprint_bound": True,
        "apksigner_verified": True,
        "aapt2_verified": True,
        "apk_size_bytes": staged_apk_path.stat().st_size,
        "rimworld_version": game_check["detected_version"],
        "rimworld_version_full": game_check["detected_version_full"],
        "harmony_version": game_check["harmony_version"],
        "harmony_assembly_name": game_check.get("harmony_assembly_name"),
        "harmony_assembly_version": game_check.get("harmony_assembly_version"),
        "lawful_provenance_attested": True,
        "input_digests": game_check["input_digests"],
        "step_results": step_results,
    }
    manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return {
        "ok": True,
        "dry_run": False,
        "status": "LOCAL_VERIFIED" if official_eligible else "NOT_TESTED",
        "official_evidence_eligible": official_eligible,
        "upstream_dirty": bool(port17_check.get("dirty", False)),
        "upstream_commit": manifest["upstream_commit"],
        "upstream_tree": manifest["upstream_tree"],
        "modprep_rules_version": modprep_rules_version,
        "test_package": safe_pkg,
        "test_label": policy.test_label,
        "apk_built": True,
        "apk_sha256": apk_digest,
        "signing_cert_sha256": expected_keystore_cert_sha256,
        "port_setup_rules_hash": verified_apk["port_setup_rules_hash"],
        "apk_size_bytes": staged_apk_path.stat().st_size,
        "step_results": step_results,
        "warnings": list(port17_check.get("warnings", [])),
        "blockers": [],
    }


def stage_smoke_test_mod(
    *,
    lab_paths: LabPaths,
    rimworld_dir: Path | None,
    repo_root: Path = REPO_ROOT,
    dry_run: bool = False,
    runner: CommandRunner | None = None,
) -> dict[str, Any]:
    """Compile and stage the independent ColonyAutonomy.SmokeTest mod outside the tracked repo."""
    assert_outside_repo(lab_paths.lab_home, repo_root)
    mod_src_root = repo_root / "mods" / "ColonyAutonomy.SmokeTest"
    csproj = mod_src_root / "Source" / "ColonyAutonomy.SmokeTest.csproj"
    about_xml = mod_src_root / "About" / "About.xml"
    staged_mod_dir = lab_paths.staging_dir / "mods" / "ColonyAutonomy.SmokeTest"
    out_assemblies = staged_mod_dir / "1.7" / "Assemblies"
    out_dll = out_assemblies / "ColonyAutonomy.SmokeTest.dll"

    if not csproj.is_file() or not about_xml.is_file():
        return {
            "ok": False,
            "dry_run": dry_run,
            "status": "BLOCKED",
            "mod_built": False,
            "dll_sha256": None,
            "blockers": ["Smoke test mod source files under mods/ColonyAutonomy.SmokeTest/ are missing."],
        }

    dotnet_bin = shutil.which("dotnet")
    cmd = [
        dotnet_bin or "dotnet",
        "build",
        str(csproj),
        "-c",
        "Release",
        f"-p:RimWorldDir={rimworld_dir.resolve() if rimworld_dir else '<RIMWORLD_DIR>'}",
        f"-p:SmokeModOutputDir={out_assemblies}",
        f"-p:BaseIntermediateOutputPath={lab_paths.staging_dir / 'obj' / 'SmokeTest'}/",
    ]

    if dry_run:
        return {
            "ok": True,
            "dry_run": True,
            "status": "NOT_TESTED",
            "mod_built": False,
            "dll_sha256": None,
            "command": [
                "dotnet",
                "build",
                "mods/ColonyAutonomy.SmokeTest/Source/ColonyAutonomy.SmokeTest.csproj",
                "-c",
                "Release",
                "-p:RimWorldDir=<RIMWORLD_DIR>",
                "-p:SmokeModOutputDir=<LAB_STAGING>/mods/ColonyAutonomy.SmokeTest/1.7/Assemblies",
            ],
            "rimworld_dir_present": bool(rimworld_dir and rimworld_dir.is_dir()),
            "dotnet_present": bool(dotnet_bin),
            "blockers": [] if (rimworld_dir and rimworld_dir.is_dir() and dotnet_bin) else [
                "Compiling the smoke test mod requires local RimWorld 1.7 assemblies (RIMWORLD_DIR) and dotnet SDK."
            ],
        }

    blockers: list[str] = []
    if not dotnet_bin:
        blockers.append("dotnet CLI not found on PATH.")
    if rimworld_dir is None or not (rimworld_dir / "Assembly-CSharp.dll").is_file():
        blockers.append("RIMWORLD_DIR with legally owned RimWorld 1.7 Assembly-CSharp.dll is required.")
    if blockers:
        return {
            "ok": False,
            "dry_run": False,
            "status": "LOCAL_REQUIRED",
            "mod_built": False,
            "dll_sha256": None,
            "blockers": blockers,
        }

    lab_paths.ensure_dirs()
    _cleanup_build_outputs(out_dll)
    out_assemblies.mkdir(parents=True, exist_ok=True)
    (staged_mod_dir / "About").mkdir(parents=True, exist_ok=True)
    shutil.copy2(about_xml, staged_mod_dir / "About" / "About.xml")

    cmd_runner = runner or SubprocessRunner()
    res = cmd_runner.run(cmd, timeout=180.0)
    if (res.returncode != 0 or not out_dll.is_file()) and dotnet_bin and rimworld_dir is not None:
        # Fallback for Windows hosts with .NET 8/9 runtime + pinned Port17 Roslyn 4.11.0 & .NET 10.0.12 reference pack
        roslyn_csc = resolve_pinned_roslyn_csc(lab_paths.deps_dir)
        rt_dir = (
            lab_paths.deps_dir
            / "dotnet-android-coreclr"
            / "runtimes"
            / "android-arm64"
            / "lib"
            / "net10.0"
        )
        src_cs = mod_src_root / "Source" / "SmokeTestMod.cs"
        if roslyn_csc is not None and (rt_dir / "System.Runtime.dll").is_file() and src_cs.is_file():
            refs = [
                rt_dir / "System.Runtime.dll",
                rt_dir / "System.Private.CoreLib.dll",
                rt_dir / "System.Collections.dll",
                rt_dir / "netstandard.dll",
                rimworld_dir.resolve() / "Assembly-CSharp.dll",
            ]
            for opt_rw in ("UnityStubs.dll", "Waylith.UnityCompat.dll"):
                cand_rw = rimworld_dir.resolve() / opt_rw
                if cand_rw.is_file():
                    refs.append(cand_rw)
            csc_cmd = [
                dotnet_bin,
                str(roslyn_csc),
                "-nologo",
                "-target:library",
                "-optimize+",
                "-deterministic+",
                "-nullable:enable",
                "-nostdlib+",
                "-noconfig",
                f"-out:{out_dll}",
                *[f"-r:{r}" for r in refs if r.is_file()],
                str(src_cs),
            ]
            res = cmd_runner.run(csc_cmd, timeout=120.0)
    if res.returncode != 0 or not out_dll.is_file():
        _cleanup_build_outputs(out_dll)
        return {
            "ok": False,
            "dry_run": False,
            "status": "BLOCKED",
            "mod_built": False,
            "dll_sha256": None,
            "returncode": res.returncode,
            "blockers": [f"Smoke mod compilation failed (exit {res.returncode})."],
        }

    return {
        "ok": True,
        "dry_run": False,
        "status": "LOCAL_VERIFIED",
        "mod_built": True,
        "dll_sha256": f"sha256:{sha256_file(out_dll)}",
        "returncode": res.returncode,
        "blockers": [],
    }
