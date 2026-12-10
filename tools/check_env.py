#!/usr/bin/env python3
"""Reproducible environment capability checker for Remote Agents, Public CI, and Local Workstations.

Safety rules (CA-001 Section 9):
- Never reads or prints secrets, credentials, token files, or private filesystem paths in --public-safe mode.
- Never invokes unconnected OAuth plugin CLIs (e.g., /opt/antigravity/bin/gh).
"""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
from typing import Any


def _run_version(cmd: list[str], timeout: float = 5.0) -> str | None:
    try:
        proc = subprocess.run(
            cmd,
            capture_output=True,
            text=True,
            timeout=timeout,
            check=False,
        )
        out = (proc.stdout or proc.stderr or "").strip()
        if proc.returncode == 0 and out:
            return out.splitlines()[0].strip()
    except (OSError, subprocess.TimeoutExpired):
        return None
    return None


def _detect_memory_mib() -> int | None:
    meminfo = Path("/proc/meminfo")
    if meminfo.is_file():
        for line in meminfo.read_text(encoding="utf-8", errors="replace").splitlines():
            if line.startswith("MemTotal:"):
                parts = line.split()
                if len(parts) >= 2 and parts[1].isdigit():
                    return int(parts[1]) // 1024
    return None


def _detect_dotnet_sdks() -> list[str]:
    dotnet = shutil.which("dotnet")
    if not dotnet:
        return []
    try:
        proc = subprocess.run(
            [dotnet, "--list-sdks"],
            capture_output=True,
            text=True,
            timeout=5.0,
            check=False,
        )
        if proc.returncode != 0:
            return []
        sdks: list[str] = []
        for line in proc.stdout.splitlines():
            token = line.strip().split(" ", 1)[0]
            if token:
                sdks.append(token)
        return sdks
    except (OSError, subprocess.TimeoutExpired):
        return []


def _detect_android_sdk() -> dict[str, Any]:
    candidates = [
        os.environ.get("ANDROID_SDK"),
        os.environ.get("ANDROID_HOME"),
        os.environ.get("ANDROID_SDK_ROOT"),
        "/opt/android-sdk",
    ]
    sdk_root: Path | None = None
    for c in candidates:
        if c and Path(c).is_dir():
            sdk_root = Path(c)
            break

    if sdk_root is None:
        return {
            "present": False,
            "platforms": [],
            "build_tools": [],
            "ndk_versions": [],
        }

    platforms_dir = sdk_root / "platforms"
    build_tools_dir = sdk_root / "build-tools"
    ndk_dir = sdk_root / "ndk"

    platforms = sorted(p.name for p in platforms_dir.iterdir() if p.is_dir()) if platforms_dir.is_dir() else []
    build_tools = sorted(p.name for p in build_tools_dir.iterdir() if p.is_dir()) if build_tools_dir.is_dir() else []
    ndks = sorted(p.name for p in ndk_dir.iterdir() if p.is_dir()) if ndk_dir.is_dir() else []

    explicit_ndk = os.environ.get("ANDROID_NDK") or os.environ.get("ANDROID_NDK_HOME")
    if explicit_ndk and Path(explicit_ndk).is_dir():
        props = Path(explicit_ndk) / "source.properties"
        if props.is_file():
            for line in props.read_text(encoding="utf-8", errors="replace").splitlines():
                if "Pkg.Revision" in line and "=" in line:
                    rev = line.split("=", 1)[1].strip()
                    if rev not in ndks:
                        ndks.append(rev)

    return {
        "present": True,
        "platforms": platforms,
        "build_tools": build_tools,
        "ndk_versions": sorted(ndks),
    }


def collect_environment_report(mode: str = "auto", public_safe: bool = True) -> dict[str, Any]:
    if mode == "auto":
        if os.environ.get("GITHUB_ACTIONS") == "true":
            resolved_mode = "ci"
        elif Path("/opt/antigravity").is_dir():
            resolved_mode = "remote"
        else:
            resolved_mode = "local"
    else:
        resolved_mode = mode

    disk = shutil.disk_usage(Path.cwd())
    dotnet_sdks = _detect_dotnet_sdks()
    has_net8 = any(v.startswith("8.") for v in dotnet_sdks)
    has_net10 = any(v.startswith("10.") for v in dotnet_sdks)
    android = _detect_android_sdk()

    git_bin = shutil.which("git")
    gh_bin = shutil.which("gh")
    # Never invoke /opt/antigravity/bin/gh passively; report binary presence, PAT env presence & CI context safely.
    is_antigravity_plugin_gh = bool(gh_bin and "/opt/antigravity/" in gh_bin)
    pat_env_configured = bool(os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN"))
    gh_actions = os.environ.get("GITHUB_ACTIONS") == "true"

    rimworld_dir = os.environ.get("RIMWORLD_DIR", "")
    harmony_dll = os.environ.get("HARMONY_DLL", "")
    rimworld_present = bool(rimworld_dir and Path(rimworld_dir).is_dir())
    harmony_present = bool(harmony_dll and Path(harmony_dll).is_file())

    adb_bin = shutil.which("adb")
    emulator_bin = shutil.which("emulator")
    kvm_present = Path("/dev/kvm").exists()
    cygpath_bin = shutil.which("cygpath")

    capabilities = {
        "repo_validation_and_unit_tests": "REMOTE_VERIFIED" if sys.version_info >= (3, 11) else "BLOCKED",
        "pure_csharp_net10_ai_core_build": "REMOTE_VERIFIED" if has_net10 else "LOCAL_REQUIRED",
        "port17_full_apk_build": (
            "LOCAL_VERIFIED"
            if (rimworld_present and harmony_present and android["ndk_versions"] and cygpath_bin)
            else "LOCAL_REQUIRED"
        ),
        "physical_android_qualification": "LOCAL_REQUIRED" if resolved_mode in ("remote", "ci") else "NOT_TESTED",
    }

    report: dict[str, Any] = {
        "checker_version": "1.0.0",
        "mode": resolved_mode,
        "public_safe": public_safe,
        "os": {
            "system": platform.system(),
            "release": platform.release(),
            "machine": platform.machine(),
            "python_version": platform.python_version(),
        },
        "resources": {
            "logical_cpus": os.cpu_count() or 1,
            "memory_total_mib": _detect_memory_mib(),
            "disk_free_gib": round(disk.free / (1024**3), 2),
        },
        "toolchains": {
            "git": {"present": bool(git_bin), "version": _run_version([git_bin, "--version"]) if git_bin else None},
            "github_integration": {
                "gh_cli_on_path": bool(gh_bin),
                "is_managed_plugin_cli": is_antigravity_plugin_gh,
                "pat_env_configured": pat_env_configured,
                "running_in_github_actions": gh_actions,
            },
            "python": {
                "present": True,
                "version": platform.python_version(),
                "pytest_present": bool(shutil.which("pytest")),
            },
            "dotnet": {
                "present": bool(dotnet_sdks),
                "sdks": dotnet_sdks,
                "has_net8": has_net8,
                "has_net10": has_net10,
            },
            "jdk": {
                "javac_present": bool(shutil.which("javac")),
                "javac_version": _run_version(["javac", "-version"]) if shutil.which("javac") else None,
            },
            "gradle": {
                "present": bool(shutil.which("gradle")),
            },
            "android_sdk": android,
            "adb": {"binary_present": bool(adb_bin)},
            "emulator": {"binary_present": bool(emulator_bin), "kvm_present": kvm_present},
            "native_build_helpers": {
                "cmake_present": bool(shutil.which("cmake")),
                "ninja_present": bool(shutil.which("ninja")),
                "clang_present": bool(shutil.which("clang")),
                "node_present": bool(shutil.which("node")),
                "cygpath_present": bool(cygpath_bin),
            },
        },
        "local_proprietary_inputs": {
            "rimworld_17_dir_configured_and_present": rimworld_present,
            "harmony_dll_configured_and_present": harmony_present,
        },
        "capability_classifications": capabilities,
    }

    if not public_safe:
        report["local_paths_debug"] = {
            "cwd": str(Path.cwd()),
        }

    return report


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Audit Colony Autonomy execution environment capabilities.")
    parser.add_argument(
        "--mode",
        choices=("auto", "remote", "local", "ci"),
        default="auto",
        help="Execution environment profile to evaluate.",
    )
    parser.add_argument(
        "--public-safe",
        action="store_true",
        default=True,
        help="Omit all local filesystem paths and sensitive host identifiers (default: true).",
    )
    parser.add_argument("--json", action="store_true", help="Output machine-readable JSON.")
    args = parser.parse_args(argv)

    report = collect_environment_report(mode=args.mode, public_safe=args.public_safe)
    if args.json:
        print(json.dumps(report, indent=2, sort_keys=True))
    else:
        print(f"[check_env] Mode: {report['mode']} | OS: {report['os']['system']} {report['os']['machine']}")
        print(
            f"  Resources: {report['resources']['logical_cpus']} vCPU, "
            f"{report['resources']['memory_total_mib']} MiB RAM, "
            f"{report['resources']['disk_free_gib']} GiB free disk"
        )
        print(f"  Python: {report['toolchains']['python']['version']} (pytest={report['toolchains']['python']['pytest_present']})")
        print(f"  .NET SDKs: {', '.join(report['toolchains']['dotnet']['sdks']) or 'none'}")
        print(
            f"  Android SDK: present={report['toolchains']['android_sdk']['present']} "
            f"platforms={report['toolchains']['android_sdk']['platforms']} "
            f"ndk={report['toolchains']['android_sdk']['ndk_versions']}"
        )
        print(
            f"  Proprietary local inputs: RIMWORLD_DIR={report['local_proprietary_inputs']['rimworld_17_dir_configured_and_present']}, "
            f"HARMONY_DLL={report['local_proprietary_inputs']['harmony_dll_configured_and_present']}"
        )
        for cap, status in sorted(report["capability_classifications"].items()):
            print(f"  Capability [{cap}]: {status}")

    return 0 if sys.version_info >= (3, 11) else 1


if __name__ == "__main__":
    raise SystemExit(main())
