"""Upstream Port17 lockfile integrity and proprietary game input verification.

Provenance & integrity note (`CA-002-R2` Finding #5):
- File existence, PE/JSON format checks, and SHA-256 digests validate **technical build-input
  compatibility only**. They do NOT cryptographically prove legal purchase or ownership.
- `verify_rimworld_installation` requires explicit project-owner lawful provenance attestation
  (`provenance_attested=True`) for a verified, legally acquired local RimWorld installation, and
  permanently refuses archive paths (`.zip`, `.7z`, `.rar`, etc.) without extracting or executing them.
"""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import re
import struct
from typing import Any

from .command_runner import CommandRunner, SubprocessRunner
from .models import REPO_ROOT

LOCKFILE_REL_PATH = Path("upstream") / "port17.lock.json"

# Complete union of RimWorld 1.7 files read by Port17 v2026.12.05 (`hooks/build.sh`, `host/stage.sh`,
# `windowing/build.sh`, `mobile/build.sh`, `native/build.sh`, and `setup/Setup.cs`).
REQUIRED_RIMWORLD_17_BASE_FILES: tuple[str, ...] = (
    "Version.txt",
    "RimWorld.runtimeconfig.json",
    "RimWorld.deps.json",
    "Assets.zip",
    "Assembly-CSharp.dll",
    "RimWorld.dll",
    "UnityStubs.dll",
    "Waylith.dll",
    "Waylith.UnityCompat.dll",
    "Brutal.Core.Common.dll",
    "Brutal.Core.Numerics.dll",
    "Brutal.ImGui.dll",
    "Brutal.Vulkan.dll",
    "Brutal.Vulkan.Abstractions.dll",
    "Brutal.Vulkan.Vma.dll",
    "System.IO.Hashing.dll",
    "imgui.dll",
)
WINDOWING_ASSEMBLY_NAME = "Waylith.Windowing.dll"
REQUIRED_RIMWORLD_DATA_MARKER = Path("Data") / "Core" / "About" / "About.xml"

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

FULL_VERSION_LINE_RE = re.compile(r"^(?P<build>[0-9]+\.[0-9]+\.[0-9]+)(?:\s+rev(?P<rev>[0-9]+))?$")
ZIP_LOCAL_HEADER_MAGIC = b"PK\x03\x04"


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


def _verify_pe_dll_signature(path: Path) -> tuple[bool, str | None]:
    """Verify minimal PE (`MZ` + `PE\\0\\0`) binary structure without executing code."""
    try:
        data = path.read_bytes()
    except OSError as exc:
        return False, f"Failed reading {path.name}: {exc}"
    if len(data) < 128 or data[:2] != b"MZ":
        return False, f"{path.name} is not a valid PE assembly (missing MZ header)."
    (pe_offset,) = struct.unpack_from("<I", data, 0x3C)
    if pe_offset < 0x40 or pe_offset + 4 > len(data) or data[pe_offset : pe_offset + 4] != b"PE\x00\x00":
        return False, f"{path.name} has an invalid PE header signature."
    return True, None


def verify_harmony_assembly(
    harmony_dll: Path | None,
    *,
    expected_harmony_version: str = "3.0.4",
) -> dict[str, Any]:
    """Validate `0Harmony.dll` filename, PE header, HarmonyLib identity, and expected version marker."""
    errors: list[str] = []
    if harmony_dll is None:
        return {
            "present": False,
            "verified": False,
            "detected_version": None,
            "sha256": None,
            "errors": [
                "HARMONY_DLL (Workshop 2009463077 1.7/Assemblies/0Harmony.dll) is not configured."
            ],
        }
    if any(harmony_dll.name.lower().endswith(sfx) for sfx in FORBIDDEN_ARCHIVE_SUFFIXES):
        return {
            "present": False,
            "verified": False,
            "detected_version": None,
            "sha256": None,
            "errors": ["Refused archive file for HARMONY_DLL; provide unpacked 0Harmony.dll from verified Workshop install."],
        }
    if not harmony_dll.is_file() or harmony_dll.is_symlink():
        return {
            "present": False,
            "verified": False,
            "detected_version": None,
            "sha256": None,
            "errors": ["HARMONY_DLL file does not exist or is a symlink."],
        }
    if harmony_dll.name != "0Harmony.dll":
        errors.append(f"HARMONY_DLL filename must be '0Harmony.dll', got '{harmony_dll.name}'.")

    pe_ok, pe_err = _verify_pe_dll_signature(harmony_dll)
    if not pe_ok and pe_err:
        errors.append(pe_err)

    data = harmony_dll.read_bytes()
    has_identity = (
        b"0Harmony" in data
        or b"HarmonyLib" in data
        or "0Harmony".encode("utf-16le") in data
    )
    if not has_identity:
        errors.append("0Harmony.dll binary lacks 0Harmony / HarmonyLib assembly metadata markers.")

    ver_ascii = expected_harmony_version.encode("ascii")
    ver_utf16 = expected_harmony_version.encode("utf-16le")
    has_expected_version = ver_ascii in data or ver_utf16 in data
    if not has_expected_version:
        errors.append(
            f"0Harmony.dll did not match expected Harmony version '{expected_harmony_version}' required by pinned Port17."
        )

    digest = f"sha256:{sha256_file(harmony_dll)}"
    return {
        "present": True,
        "verified": len(errors) == 0,
        "detected_version": expected_harmony_version if has_expected_version else None,
        "sha256": digest,
        "errors": errors,
    }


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
    provenance_attested: bool = False,
) -> dict[str, Any]:
    """Validate RimWorld 1.7.5028 build inputs, exact revision, Harmony 3.0.4 identity, and owner provenance attestation."""
    lock = load_port17_lock(repo_root)
    supported = lock.get("supported_rimworld_versions", {})
    runtime_target = lock.get("runtime_target", {})
    latest_adapted = str(supported.get("latest_adapted_build", "1.7.5028"))
    official_release_revision = str(supported.get("official_release_revision", latest_adapted)).strip()
    expected_harmony_version = str(runtime_target.get("harmony_version", "3.0.4")).strip()
    requires_windowing_dll = _version_tuple(latest_adapted) >= (1, 7, 5028)

    errors: list[str] = []
    warnings: list[str] = []
    detected_version: str | None = None
    detected_version_full: str | None = None
    version_compatible = False
    input_digests: dict[str, str] = {}

    required_files = list(REQUIRED_RIMWORLD_17_BASE_FILES)
    if requires_windowing_dll:
        required_files.append(WINDOWING_ASSEMBLY_NAME)

    if rimworld_dir is None:
        errors.append("RIMWORLD_DIR is not configured (verified, legally acquired local RimWorld 1.7 directory required).")
    elif any(rimworld_dir.name.lower().endswith(sfx) for sfx in FORBIDDEN_ARCHIVE_SUFFIXES) or rimworld_dir.is_file():
        errors.append(
            "Archive or file path refused for RIMWORLD_DIR: CA Device Lab never extracts, imports, or executes "
            "unverified game archives. Supply a verified, legally acquired local RimWorld 1.7 installation directory."
        )
    elif rimworld_dir.is_symlink() or not rimworld_dir.is_dir():
        errors.append("RIMWORLD_DIR directory does not exist or is a symlink.")
    else:
        missing_files = [
            name
            for name in required_files
            if not (rimworld_dir / name).is_file() or (rimworld_dir / name).is_symlink()
        ]
        if not (rimworld_dir / REQUIRED_RIMWORLD_DATA_MARKER).is_file():
            missing_files.append(REQUIRED_RIMWORLD_DATA_MARKER.as_posix())
        if missing_files:
            errors.append(
                f"RIMWORLD_DIR is missing required Port17 build inputs ({len(missing_files)}): {', '.join(missing_files[:8])}."
            )

        # Guard against empty or malformed Version.txt and require exact audited build + revision
        version_file = rimworld_dir / "Version.txt"
        if version_file.is_file() and not version_file.is_symlink():
            non_empty_lines = [
                ln.strip()
                for ln in version_file.read_text(encoding="utf-8", errors="replace").splitlines()
                if ln.strip()
            ]
            if not non_empty_lines:
                errors.append("RIMWORLD_DIR/Version.txt is empty; exact RimWorld version and revision required.")
            else:
                raw_line = non_empty_lines[0]
                detected_version_full = raw_line
                m_ver = FULL_VERSION_LINE_RE.fullmatch(raw_line)
                if not m_ver:
                    detected_version = raw_line
                    errors.append(
                        f"Malformed RimWorld Version.txt '{raw_line}'; expected exact '{official_release_revision}'."
                    )
                else:
                    detected_version = m_ver.group("build")
                    if raw_line != official_release_revision:
                        errors.append(
                            f"Unsupported or unaudited RimWorld build/revision '{raw_line}'; "
                            f"pinned Port17 lockfile requires exact '{official_release_revision}'."
                        )
                    else:
                        version_compatible = True

        # Validate JSON config files and Assets.zip header without extracting proprietary content
        for json_name in ("RimWorld.runtimeconfig.json", "RimWorld.deps.json"):
            jpath = rimworld_dir / json_name
            if jpath.is_file() and not jpath.is_symlink():
                try:
                    parsed_j = json.loads(jpath.read_text(encoding="utf-8"))
                    if not isinstance(parsed_j, dict) or not parsed_j:
                        errors.append(f"{json_name} must be a non-empty JSON object.")
                except (OSError, ValueError) as exc:
                    errors.append(f"{json_name} is not valid JSON: {exc}")

        assets_zip = rimworld_dir / "Assets.zip"
        if assets_zip.is_file() and not assets_zip.is_symlink():
            try:
                with assets_zip.open("rb") as fh:
                    magic = fh.read(4)
                if magic != ZIP_LOCAL_HEADER_MAGIC:
                    errors.append("Assets.zip does not have a valid ZIP file header.")
            except OSError as exc:
                errors.append(f"Failed reading Assets.zip header: {exc}")

        for fname in required_files:
            fpath = rimworld_dir / fname
            if fpath.is_file() and not fpath.is_symlink():
                if fname.endswith(".dll"):
                    pe_ok, pe_err = _verify_pe_dll_signature(fpath)
                    if not pe_ok and pe_err:
                        errors.append(pe_err)
                # Hash small/assembly files; for multi-hundred-MB Assets.zip record size + header check or digest
                input_digests[fname] = f"sha256:{sha256_file(fpath)}"

    harmony_check = verify_harmony_assembly(harmony_dll, expected_harmony_version=expected_harmony_version)
    if not harmony_check["verified"]:
        errors.extend(harmony_check["errors"])
    elif harmony_check["sha256"] is not None:
        input_digests["0Harmony.dll"] = harmony_check["sha256"]

    technical_inputs_valid = len(errors) == 0
    if not provenance_attested:
        errors.append(
            "Owner lawful installation provenance attestation is not set (--attest-lawful-local-install required; "
            "file hashes and directory shape verify technical inputs only and never prove lawful provenance)."
        )

    ok = technical_inputs_valid and bool(provenance_attested)
    return {
        "ok": ok,
        "status": "LOCAL_VERIFIED" if ok else "LOCAL_REQUIRED",
        "technical_inputs_valid": technical_inputs_valid,
        "lawful_provenance_attested": bool(provenance_attested),
        "provenance_note": (
            "File presence, PE headers, and SHA-256 digests validate technical build compatibility only; "
            "lawful provenance relies on explicit project-owner verification and attestation."
        ),
        "rimworld_dir_present": bool(rimworld_dir is not None and rimworld_dir.is_dir() and not rimworld_dir.is_symlink()),
        "detected_version": detected_version,
        "detected_version_full": detected_version_full,
        "expected_version_full": official_release_revision,
        "version_compatible": version_compatible,
        "harmony_dll_present": harmony_check["present"],
        "harmony_verified": harmony_check["verified"],
        "harmony_version": harmony_check["detected_version"],
        "input_digests": input_digests,
        "errors": errors,
        "warnings": warnings,
    }
