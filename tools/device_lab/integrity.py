"""Upstream Port17 lockfile integrity and proprietary game input verification."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import re
from typing import Any

from .command_runner import CommandRunner, SubprocessRunner
from .models import REPO_ROOT

LOCKFILE_REL_PATH = Path("upstream") / "port17.lock.json"

REQUIRED_RIMWORLD_17_FILES = (
    "Version.txt",
    "Assembly-CSharp.dll",
    "Waylith.dll",
    "UnityStubs.dll",
)
WINDOWING_ASSEMBLY_NAME = "Waylith.Windowing.dll"
FORBIDDEN_ARCHIVE_SUFFIXES: tuple[str, ...] = (
    ".zip",
    ".7z",
    ".rar",
    ".tar",
    ".gz",
    ".tgz",
    ".xz",
    ".zst",
    ".iso",
)

VERSION_RE = re.compile(r"^([0-9]+\.[0-9]+(?:\.[0-9]+)?)")


def _version_tuple(raw: str) -> tuple[int, ...]:
    parts: list[int] = []
    for seg in raw.split("."):
        if seg.isdigit():
            parts.append(int(seg))
        else:
            break
    return tuple(parts)


def sha256_file(path: Path) -> str:
    """Compute lowercase hex SHA-256 of a file in streaming chunks."""
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return digest.hexdigest()


def load_port17_lock(repo_root: Path = REPO_ROOT) -> dict[str, Any]:
    lock_path = repo_root / LOCKFILE_REL_PATH
    if not lock_path.is_file():
        raise FileNotFoundError(f"Missing pinned upstream lockfile: {LOCKFILE_REL_PATH.as_posix()}")
    data = json.loads(lock_path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError("upstream/port17.lock.json must contain a JSON object.")
    return data


def verify_port17_checkout(
    port17_dir: Path,
    *,
    repo_root: Path = REPO_ROOT,
    allow_local_dirty: bool = False,
    runner: CommandRunner | None = None,
) -> dict[str, Any]:
    """Verify local Port17 checkout against upstream/port17.lock.json."""
    lock = load_port17_lock(repo_root)
    cmd_runner = runner or SubprocessRunner()
    errors: list[str] = []
    warnings: list[str] = []

    expected_commit = str(lock.get("pinned_commit_sha", ""))
    expected_tree = str(lock.get("pinned_tree_sha", ""))
    verified_hashes = lock.get("verified_file_sha256", {})

    if not port17_dir.is_dir():
        return {
            "ok": False,
            "status": "LOCAL_REQUIRED",
            "official_evidence_eligible": False,
            "pinned_commit_sha": expected_commit,
            "actual_commit_sha": None,
            "pinned_tree_sha": expected_tree,
            "actual_tree_sha": None,
            "dirty": None,
            "files_checked": 0,
            "files_matched": 0,
            "mismatched_files": [],
            "missing_files": [],
            "errors": ["Pinned Port17 checkout directory is not present locally."],
            "warnings": [],
        }

    head_res = cmd_runner.run(["git", "-C", str(port17_dir), "rev-parse", "HEAD"], timeout=10.0)
    actual_commit = head_res.stdout.strip() if head_res.returncode == 0 else None
    if head_res.returncode != 0 or not actual_commit:
        errors.append("Failed to resolve Git HEAD commit of Port17 checkout.")
    elif actual_commit != expected_commit:
        errors.append(
            f"Port17 HEAD commit mismatch: got {actual_commit}, expected pinned {expected_commit}."
        )

    tree_res = cmd_runner.run(["git", "-C", str(port17_dir), "rev-parse", "HEAD^{tree}"], timeout=10.0)
    actual_tree = tree_res.stdout.strip() if tree_res.returncode == 0 else None
    if tree_res.returncode != 0 or not actual_tree:
        errors.append("Failed to resolve Git tree SHA of Port17 checkout.")
    elif expected_tree and actual_tree != expected_tree:
        errors.append(
            f"Port17 tree SHA mismatch: got {actual_tree}, expected pinned {expected_tree}."
        )

    status_res = cmd_runner.run(["git", "-C", str(port17_dir), "status", "--porcelain"], timeout=10.0)
    dirty = bool(status_res.stdout.strip()) if status_res.returncode == 0 else True
    if status_res.returncode != 0:
        errors.append("Failed to query git status on Port17 checkout.")
    elif dirty:
        if allow_local_dirty:
            warnings.append(
                "Port17 checkout is dirty (--allow-local-dirty enabled); outputs are NOT eligible for official LOCAL_VERIFIED qualification."
            )
        else:
            errors.append(
                "Port17 checkout has uncommitted modifications or untracked files; clean checkout required unless --allow-local-dirty is set."
            )

    matched = 0
    mismatched: list[str] = []
    missing: list[str] = []
    for rel_path, expected_sha in sorted(verified_hashes.items()):
        target = port17_dir / rel_path
        if not target.is_file():
            missing.append(rel_path)
            continue
        actual_sha = sha256_file(target)
        if actual_sha == expected_sha:
            matched += 1
        else:
            mismatched.append(rel_path)

    if missing:
        errors.append(f"Missing pinned Port17 files ({len(missing)}): {', '.join(missing[:5])}")
    if mismatched:
        errors.append(f"SHA-256 mismatch on pinned Port17 files ({len(mismatched)}): {', '.join(mismatched[:5])}")

    ok = len(errors) == 0
    return {
        "ok": ok,
        "status": "LOCAL_VERIFIED" if ok and not dirty else ("BLOCKED" if not ok else "NOT_TESTED"),
        "official_evidence_eligible": ok and not dirty,
        "pinned_commit_sha": expected_commit,
        "actual_commit_sha": actual_commit,
        "pinned_tree_sha": expected_tree,
        "actual_tree_sha": actual_tree,
        "dirty": dirty,
        "files_checked": len(verified_hashes),
        "files_matched": matched,
        "mismatched_files": mismatched,
        "missing_files": missing,
        "errors": errors,
        "warnings": warnings,
    }


def verify_rimworld_installation(
    rimworld_dir: Path | None,
    harmony_dll: Path | None,
    *,
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    """Verify legally owned RimWorld 1.7 directory and 0Harmony.dll without copying proprietary data."""
    lock = load_port17_lock(repo_root)
    supported = lock.get("supported_rimworld_versions", {})
    expected_major_minor = str(supported.get("major_minor", "1.7"))
    latest_adapted = str(supported.get("latest_adapted_build", "1.7.4998"))
    requires_windowing_dll = _version_tuple(latest_adapted) >= (1, 7, 5028)
    historical = set(supported.get("historical_range", []))

    errors: list[str] = []
    warnings: list[str] = []
    detected_version: str | None = None
    version_compatible = False
    input_digests: dict[str, str] = {}

    required_files = list(REQUIRED_RIMWORLD_17_FILES)
    if requires_windowing_dll:
        required_files.append(WINDOWING_ASSEMBLY_NAME)

    if rimworld_dir is None:
        errors.append("RIMWORLD_DIR is not configured or directory does not exist (legally owned RimWorld 1.7 required).")
    elif any(rimworld_dir.name.lower().endswith(sfx) for sfx in FORBIDDEN_ARCHIVE_SUFFIXES) or rimworld_dir.is_file():
        errors.append(
            "Archive or file path refused for RIMWORLD_DIR: CA Device Lab never extracts or executes unverified game "
            "archives. Supply a verified, legally acquired local RimWorld 1.7 installation directory."
        )
    elif not rimworld_dir.is_dir():
        errors.append("RIMWORLD_DIR directory does not exist (legally owned RimWorld 1.7 required).")
    else:
        missing_files = [name for name in required_files if not (rimworld_dir / name).is_file()]
        if missing_files:
            errors.append(
                f"RIMWORLD_DIR is missing required RimWorld 1.7 Waylith files: {', '.join(missing_files)}."
            )
        version_file = rimworld_dir / "Version.txt"
        if version_file.is_file():
            raw_line = version_file.read_text(encoding="utf-8", errors="replace").splitlines()[0].strip()
            match = VERSION_RE.match(raw_line)
            detected_version = match.group(1) if match else raw_line
            if detected_version.startswith(f"{expected_major_minor}."):
                if requires_windowing_dll and _version_tuple(detected_version) < (1, 7, 5028):
                    errors.append(
                        f"RimWorld build '{detected_version}' predates 1.7.5028; Port17 v2026.12.05 windowing/build.sh "
                        "requires RimWorld 1.7.5028+ (Waylith.Windowing.dll) at APK compile time."
                    )
                else:
                    version_compatible = True
                    if historical and detected_version not in historical:
                        warnings.append(
                            f"RimWorld version {detected_version} is newer/different from audited Port17 range {sorted(historical)[-1]}; verify compatibility."
                        )
            else:
                errors.append(
                    f"Unsupported RimWorld version '{detected_version}'; Port17 requires RimWorld {expected_major_minor}.x (Waylith)."
                )
        for fname in required_files:
            fpath = rimworld_dir / fname
            if fpath.is_file():
                input_digests[fname] = f"sha256:{sha256_file(fpath)}"

    harmony_present = bool(harmony_dll is not None and harmony_dll.is_file())
    if not harmony_present:
        errors.append(
            "HARMONY_DLL (Workshop 2009463077 1.7/Assemblies/0Harmony.dll) is not configured or file does not exist."
        )
    elif harmony_dll is not None:
        input_digests["0Harmony.dll"] = f"sha256:{sha256_file(harmony_dll)}"

    ok = len(errors) == 0
    return {
        "ok": ok,
        "status": "LOCAL_VERIFIED" if ok else "LOCAL_REQUIRED",
        "rimworld_dir_present": bool(rimworld_dir is not None and rimworld_dir.is_dir()),
        "detected_version": detected_version,
        "version_compatible": version_compatible,
        "harmony_dll_present": harmony_present,
        "input_digests": input_digests,
        "errors": errors,
        "warnings": warnings,
    }
