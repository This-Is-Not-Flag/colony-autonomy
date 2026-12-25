"""Local workstation and toolchain preflight auditor for CA Device Lab."""

from __future__ import annotations

import os
from pathlib import Path
import platform
import shutil
from typing import Any

from .apk_verify import (
    build_java_tool_env,
    resolve_host_jdk_home,
    resolve_pinned_roslyn_csc,
    resolve_pinned_sdk_tools,
)
from .command_runner import CommandRunner, SubprocessRunner
from .integrity import verify_port17_checkout, verify_rimworld_installation
from .models import DEFAULT_MIN_DISK_FREE_GIB, LabPaths, REPO_ROOT


def _probe_version(runner: CommandRunner, cmd: list[str], timeout: float = 5.0) -> str | None:
    res = runner.run(cmd, timeout=timeout)
    out = (res.stdout or res.stderr).strip()
    if res.returncode == 0 and out:
        return out.splitlines()[0].strip()
    return None


def _detect_git_bash() -> tuple[bool, bool]:
    bash_candidates = [
        shutil.which("bash"),
        r"C:\Program Files\Git\bin\bash.exe",
        r"C:\Program Files (x86)\Git\bin\bash.exe",
    ]
    cygpath_candidates = [
        shutil.which("cygpath"),
        r"C:\Program Files\Git\usr\bin\cygpath.exe",
        r"C:\Program Files (x86)\Git\usr\bin\cygpath.exe",
    ]
    has_bash = any(bool(p and Path(p).is_file()) for p in bash_candidates)
    has_cygpath = any(bool(p and Path(p).is_file()) for p in cygpath_candidates)
    return has_bash, has_cygpath


def _detect_adb_binary(deps_dir: Path) -> Path | None:
    candidates: list[str | Path | None] = [
        os.environ.get("ADB"),
        shutil.which("adb"),
        deps_dir / "android-sdk" / "platform-tools" / ("adb.exe" if os.name == "nt" else "adb"),
        Path(r"C:\workspace\platform-tools\adb.exe") if os.name == "nt" else None,
        Path(r"C:\Program Files (x86)\Android\android-sdk\platform-tools\adb.exe") if os.name == "nt" else None,
    ]
    for sdk_env in ("ANDROID_SDK", "ANDROID_HOME", "ANDROID_SDK_ROOT"):
        val = os.environ.get(sdk_env)
        if val:
            candidates.append(Path(val) / "platform-tools" / ("adb.exe" if os.name == "nt" else "adb"))
    for cand in candidates:
        if cand is None:
            continue
        path = Path(cand)
        if path.is_file():
            return path
    return None


def _detect_android_sdk_dirs(deps_dir: Path) -> dict[str, Any]:
    candidates = [
        os.environ.get("ANDROID_SDK"),
        os.environ.get("ANDROID_HOME"),
        os.environ.get("ANDROID_SDK_ROOT"),
        str(deps_dir / "android-sdk"),
        r"C:\Program Files (x86)\Android\android-sdk" if os.name == "nt" else None,
        "/opt/android-sdk" if os.name != "nt" else None,
    ]
    found_roots: list[Path] = []
    for cand in candidates:
        if cand and Path(cand).is_dir():
            resolved = Path(cand).resolve()
            if resolved not in found_roots:
                found_roots.append(resolved)

    platforms: set[str] = set()
    build_tools: set[str] = set()
    ndks: set[str] = set()

    for root in found_roots:
        for sub, target in (("platforms", platforms), ("build-tools", build_tools), ("ndk", ndks)):
            sub_dir = root / sub
            if sub_dir.is_dir():
                for child in sub_dir.iterdir():
                    if child.is_dir():
                        target.add(child.name)

    for ndk_dir in (
        os.environ.get("ANDROID_NDK"),
        os.environ.get("SLANG_NDK"),
        str(deps_dir / "android-ndk-r23b"),
        str(deps_dir / "android-ndk-r27c"),
    ):
        if ndk_dir and Path(ndk_dir).is_dir():
            props = Path(ndk_dir) / "source.properties"
            if props.is_file():
                for line in props.read_text(encoding="utf-8", errors="replace").splitlines():
                    if "Pkg.Revision" in line and "=" in line:
                        ndks.add(line.split("=", 1)[1].strip())

    return {
        "present": bool(found_roots),
        "platforms": sorted(platforms),
        "build_tools": sorted(build_tools),
        "ndk_versions": sorted(ndks),
        "has_android_34": "android-34" in platforms,
        "has_build_tools_34": "34.0.0" in build_tools,
        "has_ndk_r23b": "23.1.7779620" in ndks,
        "has_ndk_r27c": "27.2.12479018" in ndks,
    }


def _detect_dotnet(runner: CommandRunner) -> dict[str, Any]:
    dotnet_bin = shutil.which("dotnet")
    if not dotnet_bin:
        return {"present": False, "sdks": [], "runtimes_net8": [], "has_net8_runtime": False, "has_net10_sdk": False}
    sdk_res = runner.run([dotnet_bin, "--list-sdks"], timeout=5.0)
    sdks = [line.strip().split(" ", 1)[0] for line in sdk_res.stdout.splitlines() if line.strip()] if sdk_res.returncode == 0 else []
    rt_res = runner.run([dotnet_bin, "--list-runtimes"], timeout=5.0)
    net8_rts: list[str] = []
    if rt_res.returncode == 0:
        for line in rt_res.stdout.splitlines():
            parts = line.strip().split()
            if len(parts) >= 2 and parts[0] == "Microsoft.NETCore.App" and parts[1].startswith("8."):
                net8_rts.append(parts[1])
    return {
        "present": True,
        "sdks": sdks,
        "runtimes_net8": net8_rts,
        "has_net8_runtime": bool(net8_rts),
        "has_net10_sdk": any(v.startswith("10.") for v in sdks),
    }


def _detect_vs2022_msvc(runner: CommandRunner) -> dict[str, Any]:
    if os.name != "nt":
        return {"applicable": False, "present": False, "version": None, "has_cl": False, "has_cmake": False, "has_ninja": False}
    vswhere = Path(r"C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe")
    if not vswhere.is_file():
        return {"applicable": True, "present": False, "version": None, "has_cl": False, "has_cmake": False, "has_ninja": False}
    ver_res = runner.run([str(vswhere), "-latest", "-property", "installationVersion"], timeout=8.0)
    version = ver_res.stdout.strip() if ver_res.returncode == 0 and ver_res.stdout.strip() else None
    cl_res = runner.run([str(vswhere), "-latest", "-requiresAny", "-find", r"**\Hostx64\x64\cl.exe"], timeout=10.0)
    cmake_res = runner.run([str(vswhere), "-latest", "-requiresAny", "-find", r"**\cmake.exe"], timeout=10.0)
    ninja_res = runner.run([str(vswhere), "-latest", "-requiresAny", "-find", r"**\ninja.exe"], timeout=10.0)
    return {
        "applicable": True,
        "present": version is not None,
        "version": version,
        "has_cl": bool(cl_res.returncode == 0 and cl_res.stdout.strip()),
        "has_cmake": bool(cmake_res.returncode == 0 and cmake_res.stdout.strip()),
        "has_ninja": bool(ninja_res.returncode == 0 and ninja_res.stdout.strip()),
    }


def _probe_apk_signing_and_java_tools(runner: CommandRunner, deps_dir: Path) -> dict[str, Any]:
    """Execute real host/pinned `keytool`, `apksigner` (with `JAVA_HOME` injection), and `aapt2` verification probes."""
    pinned = resolve_pinned_sdk_tools(deps_dir)
    resolved_jdk_home = resolve_host_jdk_home(deps_dir)
    java_env = build_java_tool_env(resolved_jdk_home)

    host_apksigner: Path | None = pinned["apksigner"]
    host_aapt2: Path | None = pinned["aapt2"]
    host_keytool: Path | None = pinned["keytool"]

    if host_keytool is None and resolved_jdk_home is not None:
        cand_kt = resolved_jdk_home / "bin" / ("keytool.exe" if os.name == "nt" else "keytool")
        if cand_kt.is_file():
            host_keytool = cand_kt

    if (host_apksigner is None or host_aapt2 is None) and os.name == "nt":
        sdk_root = Path(r"C:\Program Files (x86)\Android\android-sdk\build-tools")
        if sdk_root.is_dir():
            for bt_sub in sorted(sdk_root.iterdir(), reverse=True):
                if bt_sub.is_dir():
                    if host_apksigner is None and (bt_sub / "apksigner.bat").is_file():
                        host_apksigner = bt_sub / "apksigner.bat"
                    if host_aapt2 is None and (bt_sub / "aapt2.exe").is_file():
                        host_aapt2 = bt_sub / "aapt2.exe"

    apksigner_ver: str | None = None
    if host_apksigner is not None and host_apksigner.is_file():
        r_sig = runner.run([str(host_apksigner), "--version"], timeout=10.0, env=java_env)
        if r_sig.returncode == 0 and (r_sig.stdout or r_sig.stderr).strip():
            apksigner_ver = (r_sig.stdout or r_sig.stderr).strip().splitlines()[0].strip()

    aapt2_ver: str | None = None
    if host_aapt2 is not None and host_aapt2.is_file():
        r_aapt = runner.run([str(host_aapt2), "version"], timeout=10.0)
        if r_aapt.returncode == 0 and (r_aapt.stdout or r_aapt.stderr).strip():
            aapt2_ver = (r_aapt.stdout or r_aapt.stderr).strip().splitlines()[0].strip()

    keytool_ok = False
    if host_keytool is not None and host_keytool.is_file():
        r_kt = runner.run([str(host_keytool), "-help"], timeout=10.0, env=java_env)
        keytool_ok = r_kt.returncode == 0

    return {
        "java_home_env_set": bool(os.environ.get("JAVA_HOME", "").strip()),
        "java_home_resolved": resolved_jdk_home is not None,
        "pinned_deps_sdk_34_ready": bool(pinned["apksigner"] and pinned["aapt2"]),
        "pinned_deps_temurin_11_ready": bool(pinned["keytool"] and pinned["jdk_home"]),
        "apksigner_executable_verified": apksigner_ver is not None,
        "apksigner_version": apksigner_ver,
        "aapt2_executable_verified": aapt2_ver is not None,
        "aapt2_version": aapt2_ver,
        "keytool_executable_verified": keytool_ok,
    }


def _detect_jdk(runner: CommandRunner, deps_dir: Path) -> dict[str, Any]:
    temurin_11_javac = deps_dir / "jdk-11.0.14.1+1" / "bin" / ("javac.exe" if os.name == "nt" else "javac")
    candidates: list[Path] = []
    if temurin_11_javac.is_file():
        candidates.append(temurin_11_javac)
    path_javac = shutil.which("javac")
    if path_javac:
        candidates.append(Path(path_javac))
    if os.name == "nt":
        for p in (
            Path(r"C:\Program Files (x86)\Android\openjdk\jdk-17.0.14\bin\javac.exe"),
            Path(r"C:\Program Files\Android\jdk\jdk-8.0.302.8-hotspot\bin\javac.exe"),
        ):
            if p.is_file():
                candidates.append(p)
    versions: list[str] = []
    for javac in candidates:
        ver = _probe_version(runner, [str(javac), "-version"])
        if ver and ver not in versions:
            versions.append(ver)
    return {
        "present": bool(versions),
        "versions": versions,
        "has_pinned_temurin_11": temurin_11_javac.is_file() or any("11.0.14" in v for v in versions),
    }


def run_preflight(
    *,
    lab_paths: LabPaths,
    repo_root: Path = REPO_ROOT,
    rimworld_dir: Path | None = None,
    harmony_dll: Path | None = None,
    provenance_attested: bool = False,
    public_safe: bool = True,
    runner: CommandRunner | None = None,
) -> dict[str, Any]:
    """Run non-destructive preflight audit of host prerequisites and game inputs."""
    cmd_runner = runner or SubprocessRunner()
    disk = shutil.disk_usage(lab_paths.lab_home if lab_paths.lab_home.exists() else repo_root)
    disk_free_gib = round(disk.free / (1024**3), 2)

    git_bin = shutil.which("git")
    node_bin = shutil.which("node")
    has_bash, has_cygpath = _detect_git_bash()
    adb_bin = _detect_adb_binary(lab_paths.deps_dir)
    android = _detect_android_sdk_dirs(lab_paths.deps_dir)
    dotnet = _detect_dotnet(cmd_runner)
    vs2022 = _detect_vs2022_msvc(cmd_runner)
    jdk = _detect_jdk(cmd_runner, lab_paths.deps_dir)
    apk_java_tools = _probe_apk_signing_and_java_tools(cmd_runner, lab_paths.deps_dir)
    roslyn_csc = resolve_pinned_roslyn_csc(lab_paths.deps_dir)
    net10_rt_dir = lab_paths.deps_dir / "dotnet-android-coreclr" / "runtimes" / "android-arm64" / "lib" / "net10.0"
    has_net10_rt_pack = (net10_rt_dir / "System.Runtime.dll").is_file()
    roslyn_ver: str | None = None
    dotnet_bin = shutil.which("dotnet")
    if roslyn_csc is not None and dotnet_bin:
        roslyn_ver = _probe_version(cmd_runner, [dotnet_bin, str(roslyn_csc), "-version"], timeout=10.0)
    smoke_mod_compiler = {
        "has_net10_sdk": bool(dotnet["has_net10_sdk"]),
        "has_pinned_roslyn_4_11": roslyn_csc is not None,
        "has_pinned_net10_runtime_pack": has_net10_rt_pack,
        "roslyn_version": roslyn_ver,
        "ready": bool(
            dotnet["has_net10_sdk"]
            or (dotnet["has_net8_runtime"] and roslyn_csc is not None and has_net10_rt_pack)
        ),
    }

    resolved_rw = rimworld_dir
    if resolved_rw is None and os.environ.get("RIMWORLD_DIR"):
        resolved_rw = Path(os.environ["RIMWORLD_DIR"])
    resolved_harmony = harmony_dll
    if resolved_harmony is None and os.environ.get("HARMONY_DLL"):
        resolved_harmony = Path(os.environ["HARMONY_DLL"])
    elif resolved_harmony is None and os.environ.get("WORKSHOP_DIR"):
        resolved_harmony = Path(os.environ["WORKSHOP_DIR"]) / "2009463077" / "1.7" / "Assemblies" / "0Harmony.dll"

    port17_check = verify_port17_checkout(lab_paths.upstream_port17, repo_root=repo_root, runner=cmd_runner)
    game_check = verify_rimworld_installation(
        resolved_rw,
        resolved_harmony,
        repo_root=repo_root,
        provenance_attested=provenance_attested,
    )

    missing_prerequisites: list[dict[str, str]] = []
    if disk_free_gib < DEFAULT_MIN_DISK_FREE_GIB:
        missing_prerequisites.append(
            {
                "id": "disk_space",
                "status": "BLOCKED",
                "detail": f"Free disk space {disk_free_gib} GiB is below {DEFAULT_MIN_DISK_FREE_GIB} GiB recommended for Port17 build.",
            }
        )
    if not port17_check["ok"]:
        missing_prerequisites.append(
            {
                "id": "pinned_port17_checkout",
                "status": port17_check["status"],
                "detail": "; ".join(port17_check["errors"]),
            }
        )
    if not game_check["rimworld_dir_present"] or not game_check["version_compatible"] or not game_check["technical_inputs_valid"]:
        missing_prerequisites.append(
            {
                "id": "rimworld_17_installation",
                "status": "LOCAL_REQUIRED",
                "detail": (
                    f"Verified, legally acquired local RimWorld '{game_check['expected_version_full']}' directory "
                    "(including Waylith.Windowing.dll, Assets.zip, runtimeconfig/deps JSON, Data/Core) must be provided via RIMWORLD_DIR."
                ),
            }
        )
    elif not game_check["lawful_provenance_attested"]:
        missing_prerequisites.append(
            {
                "id": "rimworld_lawful_provenance_attestation",
                "status": "LOCAL_REQUIRED",
                "detail": "Explicit project-owner provenance attestation (--attest-lawful-local-install) is required before building.",
            }
        )
    if not game_check["harmony_verified"]:
        missing_prerequisites.append(
            {
                "id": "workshop_harmony_dll",
                "status": "LOCAL_REQUIRED",
                "detail": "Verified Steam Workshop Harmony 3.0.4 (2009463077/1.7/Assemblies/0Harmony.dll) must be provided via HARMONY_DLL or WORKSHOP_DIR.",
            }
        )
    if not (android["has_ndk_r23b"] and android["has_ndk_r27c"] and android["has_build_tools_34"] and jdk["has_pinned_temurin_11"]):
        missing_prerequisites.append(
            {
                "id": "port17_pinned_build_deps",
                "status": "LOCAL_REQUIRED",
                "detail": (
                    "Port17 pinned build dependencies (NDK r23b 23.1.7779620, NDK r27c 27.2.12479018, "
                    "SDK build-tools 34.0.0, Temurin JDK 11.0.14.1+1, .NET 10.0.12 android-arm64 runtime pack) "
                    "are not yet fetched into DEPS_DIR via host/fetch-deps.sh."
                ),
            }
        )

    can_build_port17 = (
        port17_check["ok"]
        and game_check["ok"]
        and has_bash
        and has_cygpath
        and dotnet["has_net8_runtime"]
        and bool(node_bin)
        and android["has_ndk_r23b"]
        and android["has_ndk_r27c"]
        and android["has_build_tools_34"]
        and android["has_android_34"]
        and jdk["has_pinned_temurin_11"]
        and (not vs2022["applicable"] or (vs2022["present"] and vs2022["has_cl"] and vs2022["has_cmake"] and vs2022["has_ninja"]))
    )

    report: dict[str, Any] = {
        "public_safe": public_safe,
        "status": "LOCAL_VERIFIED" if can_build_port17 else "LOCAL_REQUIRED",
        "os": {
            "system": platform.system(),
            "release": platform.release(),
            "machine": platform.machine(),
            "python_version": platform.python_version(),
        },
        "resources": {
            "logical_cpus": os.cpu_count() or 1,
            "disk_free_gib": disk_free_gib,
            "disk_sufficient_for_build": disk_free_gib >= DEFAULT_MIN_DISK_FREE_GIB,
        },
        "toolchains": {
            "git": {"present": bool(git_bin), "version": _probe_version(cmd_runner, [git_bin, "--version"]) if git_bin else None},
            "git_bash": {"bash_present": has_bash, "cygpath_present": has_cygpath},
            "node": {"present": bool(node_bin), "version": _probe_version(cmd_runner, [node_bin, "-v"]) if node_bin else None},
            "dotnet": dotnet,
            "visual_studio_2022": vs2022,
            "jdk": jdk,
            "apk_signing_and_java_tools": apk_java_tools,
            "smoke_mod_compiler": smoke_mod_compiler,
            "android_sdk": android,
            "adb": {
                "present": adb_bin is not None,
                "version": _probe_version(cmd_runner, [str(adb_bin), "version"]) if adb_bin else None,
            },
        },
        "upstream_port17": port17_check,
        "proprietary_game_inputs": game_check,
        "on_device_import_gate": {
            "payload_mode": "port",
            "requires_owner_first_launch_import": True,
            "verification_command": "python -m tools.device_lab verify-device-setup --serial <SERIAL> --json",
            "note": (
                "Port17 PAYLOAD=port APKs embed zero proprietary game files. After APK installation and BEFORE "
                "any smoke/benchmark pre-launch config writes, the owner must launch 'Port17 CA Lab' once on the "
                "device, complete on-device game import (PortSetup -> setup/result.txt == 'ok'), and verify setup."
            ),
        },
        "can_build_port17_apk": can_build_port17,
        "missing_prerequisites": missing_prerequisites,
    }

    if not public_safe:
        report["local_paths_debug"] = {
            "lab_home": str(lab_paths.lab_home),
            "adb_binary": str(adb_bin) if adb_bin else None,
        }

    return report
