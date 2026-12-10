#!/usr/bin/env python3
"""Scan working tree, Git index, and Git commit history for restricted artifacts and secrets.

Enforces CA-001 Section 5, Section 23, Section 25, and CA-001-R1 (R1-03) clean-room rules:
1. Separates prohibited proprietary/credential artifacts from generated build/archive binaries;
   both are barred from tracked repository sources (tracked sources follow a strict UTF-8 text-only,
   no-symlink, no-submodule policy).
2. Detects PE, ELF, Mach-O, Android DEX, ZIP/JAR/APK, gzip, zstd, xz, 7z, bzip2, RAR, tar,
   WebAssembly, SQLite 3, and Unity bundle signatures, and fails closed on any NUL-containing or
   non-UTF-8 binary payload while still scanning printable byte spans for secret patterns.
3. Uses null-delimited (``-z``) Git index and commit-tree parsing so paths containing spaces,
   quotes, tabs, backslashes, or non-ASCII characters never evade inspection, scans tracked files
   even inside ignored worktree cache directories, and fails closed if ``--scan-git-history`` is
   requested when Git metadata or any Git subprocess fails.

Scanner Limitations:
- This tool is a deterministic policy and pattern gate, NOT formal proof of the absence of all
  secrets, obfuscated credentials, or third-party intellectual property. Clean-room authoring
  discipline and human review remain mandatory.
- Secret values are never echoed or logged in findings.
- Never traverses outside ``--root`` or follows symlinks.
"""

from __future__ import annotations

import argparse
from collections.abc import Callable
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent

PROHIBITED_PROPRIETARY_FILENAMES = frozenset(
    {
        "assets.zip",
        "rimworldlinux",
        "rimworldwin64.exe",
        "rimworld.exe",
        "rimworld.dll",
        "assembly-csharp.dll",
        "assembly-csharp-firstpass.dll",
        "unitystubs.dll",
        "waylith.dll",
        "0harmony.dll",
        "player.log",
        "player-prev.log",
        "modsconfig.xml",
        "prefs.xml",
        "local.properties",
    }
)

PROHIBITED_PROPRIETARY_EXTENSIONS = frozenset(
    {
        ".rws",
        ".pck",
        ".spv-cache",
        ".astc",
        ".ktx",
        ".ktx2",
        ".dds",
        ".ogg",
        ".wav",
        ".bank",
    }
)

PROHIBITED_CREDENTIAL_AND_TRACE_EXTENSIONS = frozenset(
    {
        ".keystore",
        ".jks",
        ".p12",
        ".pfx",
        ".pem",
        ".key",
        ".der",
        ".crt",
        ".secret",
        ".perfetto-trace",
        ".pftrace",
        ".ctrace",
        ".hprof",
        ".etl",
    }
)

GENERATED_OR_ARCHIVE_BINARY_EXTENSIONS = frozenset(
    {
        ".apk",
        ".aab",
        ".ap_",
        ".dex",
        ".so",
        ".dylib",
        ".dll",
        ".exe",
        ".pdb",
        ".mdb",
        ".o",
        ".a",
        ".lib",
        ".obj",
        ".class",
        ".jar",
        ".wasm",
        ".nupkg",
        ".zip",
        ".tar",
        ".gz",
        ".tgz",
        ".bz2",
        ".xz",
        ".7z",
        ".rar",
        ".zst",
        ".sqlite",
        ".sqlite3",
        ".db",
        ".pyc",
        ".pyo",
    }
)

PROHIBITED_PATH_REGEXES: list[tuple[str, str, re.Pattern[str]]] = [
    (
        "prohibited_proprietary_artifact",
        "proprietary_waylith_or_brutal_binary",
        re.compile(r"(^|/)(?:waylith[^/]*|brutal\.[^/]*)\.(?:dll|so|dylib|pdb)$", re.IGNORECASE),
    ),
    (
        "prohibited_proprietary_artifact",
        "rimworld_data_expansion_tree",
        re.compile(r"(^|/)Data/(?:Core|Royalty|Ideology|Biotech|Anomaly|Odyssey)(/|$)", re.IGNORECASE),
    ),
    (
        "prohibited_proprietary_artifact",
        "rimworld_backup_save",
        re.compile(r"\.rws\.old$", re.IGNORECASE),
    ),
    (
        "restricted_diagnostic_or_secret_file",
        "raw_memory_dump",
        re.compile(r"(^|/)memdump-[^/]+\.txt$", re.IGNORECASE),
    ),
    (
        "restricted_diagnostic_or_secret_file",
        "android_tombstone",
        re.compile(r"(^|/)tombstone[_-]?[0-9]+", re.IGNORECASE),
    ),
    (
        "restricted_diagnostic_or_secret_file",
        "dotenv_secret_file",
        re.compile(r"(^|/)\.env(\..+)?$"),
    ),
    (
        "restricted_diagnostic_or_secret_file",
        "ephemeral_agent_token_file",
        re.compile(r"(^|/)agent(?:cmd)?\.txt$", re.IGNORECASE),
    ),
]

CSHARP_DECOMPILER_PATTERNS: list[tuple[str, re.Pattern[str]]] = [
    ("jetbrains_decompiler_header", re.compile(r"Decompiled with JetBrains decompiler", re.IGNORECASE)),
    ("ilspy_decompiler_header", re.compile(r"\bILSpy\b.*decompiler|//\s*ILSpy\s+version", re.IGNORECASE)),
    ("dnspy_decompiler_header", re.compile(r"Decompiled with dnSpy", re.IGNORECASE)),
]

SECRET_PATTERNS: list[tuple[str, re.Pattern[str]]] = [
    (
        "pem_private_key",
        re.compile(r"-----BEGIN " + r"(?:RSA |EC |DSA |OPENSSH |ENCRYPTED )?PRIVATE KEY-----"),
    ),
    ("github_classic_token", re.compile(r"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{36,255}\b")),
    ("github_fine_grained_pat", re.compile(r"\bgithub_pat_[A-Za-z0-9_]{50,255}\b")),
    ("aws_access_key_id", re.compile(r"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b")),
    ("google_api_key", re.compile(r"\bAIza[0-9A-Za-z\-_]{35}\b")),
    ("google_oauth_token", re.compile(r"\bya29\.[0-9A-Za-z\-_]{24,}\b")),
    ("llm_api_secret_key", re.compile(r"\bsk-(?:proj-|ant-)?[A-Za-z0-9\-_]{32,}\b")),
    ("slack_token", re.compile(r"\bxox[baprs]-[A-Za-z0-9\-]{20,}\b")),
    (
        "hardcoded_keystore_password",
        re.compile(r"\b(?:PORT17_KS_PASS|CA_KS_PASS)\s*=\s*[\"']?[A-Za-z0-9!@#$%^&*()_+=\-]{6,}"),
    ),
    ("steam_login_cookie", re.compile(r"steamLoginSecure\s*=\s*[A-Za-z0-9%|~._\-]{16,}")),
    ("steam_shared_secret", re.compile(r"\"shared_secret\"\s*:\s*\"[A-Za-z0-9+/=]{16,}\"")),
]

IGNORED_UNTRACKED_CACHE_DIRS = frozenset(
    {"__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache", ".venv", "venv"}
)

MACHO_MAGICS = frozenset(
    {
        b"\xfe\xed\xfa\xce",
        b"\xfe\xed\xfa\xcf",
        b"\xce\xfa\xed\xfe",
        b"\xcf\xfa\xed\xfe",
        b"\xca\xfe\xba\xbe",
    }
)

GitRunner = Callable[[list[str]], subprocess.CompletedProcess[bytes]]


def _default_git_runner(cmd: list[str]) -> subprocess.CompletedProcess[bytes]:
    return subprocess.run(cmd, capture_output=True, check=False)


def _safe_display_path(raw_path: str) -> str:
    return raw_path.encode("utf-8", errors="backslashreplace").decode("utf-8")


def check_relative_path(rel_posix: str) -> list[dict[str, Any]]:
    findings: list[dict[str, Any]] = []
    display_loc = _safe_display_path(rel_posix)
    p = Path(rel_posix)
    name_lower = p.name.lower()
    suffix_lower = p.suffix.lower()

    if name_lower in PROHIBITED_PROPRIETARY_FILENAMES:
        findings.append(
            {
                "kind": "prohibited_proprietary_artifact",
                "rule": f"filename:{name_lower}",
                "location": display_loc,
                "detail": f"Prohibited proprietary or local-only runtime file '{_safe_display_path(p.name)}'.",
            }
        )

    if suffix_lower in PROHIBITED_PROPRIETARY_EXTENSIONS:
        findings.append(
            {
                "kind": "prohibited_proprietary_artifact",
                "rule": f"extension:{suffix_lower}",
                "location": display_loc,
                "detail": f"Prohibited proprietary game/asset/save extension '{suffix_lower}'.",
            }
        )
    elif suffix_lower in PROHIBITED_CREDENTIAL_AND_TRACE_EXTENSIONS:
        findings.append(
            {
                "kind": "restricted_credential_or_trace",
                "rule": f"extension:{suffix_lower}",
                "location": display_loc,
                "detail": f"Prohibited signing credential or unredacted trace extension '{suffix_lower}'.",
            }
        )
    elif suffix_lower in GENERATED_OR_ARCHIVE_BINARY_EXTENSIONS:
        findings.append(
            {
                "kind": "generated_or_archive_binary",
                "rule": f"extension:{suffix_lower}",
                "location": display_loc,
                "detail": (
                    f"Generated build output or archive extension '{suffix_lower}' is barred from tracked sources."
                ),
            }
        )

    for kind, rule_name, rx in PROHIBITED_PATH_REGEXES:
        if rx.search(rel_posix):
            findings.append(
                {
                    "kind": kind,
                    "rule": rule_name,
                    "location": display_loc,
                    "detail": f"Path matched restricted policy pattern '{rule_name}'.",
                }
            )

    return findings


def _detect_binary_or_archive_signature(raw: bytes) -> tuple[str, str, str] | None:
    if raw.startswith(b"MZ") and (
        b"\x00" in raw[:512] or (len(raw) >= 64 and b"PE\x00\x00" in raw[:4096])
    ):
        return ("binary_executable_signature", "pe_mz_header", "Windows/CLR PE binary header ('MZ') detected.")
    if raw.startswith(b"\x7fELF"):
        return ("binary_executable_signature", "elf_header", "ELF native binary header detected.")
    if len(raw) >= 4 and raw[:4] in MACHO_MAGICS:
        return (
            "binary_executable_signature",
            "macho_or_class_header",
            "Mach-O native binary or Java classfile magic header detected.",
        )
    if raw.startswith((b"dex\n", b"dey\n")):
        return ("binary_executable_signature", "android_dex_header", "Android DEX bytecode header detected.")
    if raw.startswith(b"\x00asm"):
        return ("binary_executable_signature", "wasm_header", "WebAssembly binary header detected.")
    if raw.startswith((b"PK\x03\x04", b"PK\x05\x06", b"PK\x07\x08")):
        return (
            "archive_or_container_signature",
            "zip_archive_header",
            "ZIP/APK/JAR/NUPKG archive signature ('PK') detected.",
        )
    if raw.startswith(b"\x1f\x8b"):
        return ("archive_or_container_signature", "gzip_archive_header", "Gzip compressed stream detected.")
    if raw.startswith(b"\x28\xb5\x2f\xfd"):
        return ("archive_or_container_signature", "zstd_archive_header", "Zstandard compressed stream detected.")
    if raw.startswith(b"\xfd7zXZ\x00"):
        return ("archive_or_container_signature", "xz_archive_header", "XZ compressed archive detected.")
    if raw.startswith(b"7z\xbc\xaf\x27\x1c"):
        return ("archive_or_container_signature", "sevenzip_archive_header", "7-Zip archive header detected.")
    if raw.startswith(b"Rar!\x1a\x07"):
        return ("archive_or_container_signature", "rar_archive_header", "RAR archive header detected.")
    if len(raw) >= 10 and raw[:3] == b"BZh" and 49 <= raw[3] <= 57 and raw[4:10] == b"\x31\x41\x59\x26\x53\x59":
        return ("archive_or_container_signature", "bzip2_archive_header", "Bzip2 compressed stream detected.")
    if len(raw) >= 262 and raw[257:262] == b"ustar":
        return ("archive_or_container_signature", "tar_archive_header", "POSIX tar archive header detected.")
    if raw.startswith(b"SQLite format 3\x00"):
        return ("database_binary_signature", "sqlite3_header", "SQLite 3 binary database header detected.")
    if raw.startswith((b"UnityFS\x00", b"UnityWeb\x00")):
        return (
            "prohibited_proprietary_artifact",
            "unity_asset_bundle_header",
            "Engine asset bundle signature detected.",
        )
    return None


def check_content_bytes(rel_posix: str, raw: bytes) -> list[dict[str, Any]]:
    findings: list[dict[str, Any]] = []
    display_loc = _safe_display_path(rel_posix)

    sig = _detect_binary_or_archive_signature(raw)
    if sig is not None:
        kind, rule, detail = sig
        findings.append(
            {
                "kind": kind,
                "rule": rule,
                "location": display_loc,
                "detail": detail,
            }
        )

    has_nul = b"\x00" in raw
    decoded_utf8: str | None = None
    if not has_nul:
        try:
            decoded_utf8 = raw.decode("utf-8")
        except UnicodeDecodeError:
            decoded_utf8 = None

    if sig is None and (has_nul or decoded_utf8 is None):
        findings.append(
            {
                "kind": "unexpected_binary_content",
                "rule": "non_utf8_or_nul_binary_blob",
                "location": display_loc,
                "detail": (
                    "NUL byte or non-UTF-8 binary data detected; repository enforces a strict UTF-8 text-only policy."
                ),
            }
        )

    # Always scan decoded printable text for secrets/decompiler banners even inside binary blobs,
    # never echoing matched values.
    text = decoded_utf8 if decoded_utf8 is not None else raw.decode("utf-8", errors="replace")
    is_cs = rel_posix.lower().endswith(".cs")

    for line_no, line in enumerate(text.splitlines(), start=1):
        for rule_name, rx in SECRET_PATTERNS:
            if rx.search(line):
                findings.append(
                    {
                        "kind": "secret_pattern",
                        "rule": rule_name,
                        "location": f"{display_loc}:{line_no}",
                        "detail": f"Matched secret/credential pattern '{rule_name}' (value redacted).",
                    }
                )
        if is_cs:
            for rule_name, rx in CSHARP_DECOMPILER_PATTERNS:
                if rx.search(line):
                    findings.append(
                        {
                            "kind": "decompiled_proprietary_code",
                            "rule": rule_name,
                            "location": f"{display_loc}:{line_no}",
                            "detail": f"Matched decompiler signature '{rule_name}' in C# source.",
                        }
                    )

    return findings


def _run_git(
    git_runner: GitRunner,
    root: Path,
    args: list[str],
) -> tuple[subprocess.CompletedProcess[bytes] | None, str | None]:
    try:
        proc = git_runner(["git", "-C", str(root), *args])
    except OSError as exc:
        return None, f"Failed to execute git {' '.join(args)}: {exc}"
    if proc.returncode != 0:
        stderr_msg = proc.stderr.decode("utf-8", errors="replace").strip().splitlines()
        summary = stderr_msg[0] if stderr_msg else f"exit code {proc.returncode}"
        return None, f"git {' '.join(args)} failed ({summary})"
    return proc, None


def _decode_git_z_path(path_bytes: bytes) -> tuple[str, bool]:
    try:
        return path_bytes.decode("utf-8"), True
    except UnicodeDecodeError:
        return path_bytes.decode("utf-8", errors="surrogateescape"), False


def scan_directory(
    root: Path,
    *,
    scan_git_history: bool = False,
    git_runner: GitRunner | None = None,
) -> dict[str, Any]:
    root = root.resolve()
    runner = git_runner or _default_git_runner
    findings: list[dict[str, Any]] = []
    files_scanned = 0

    if not root.is_dir():
        findings.append(
            {
                "kind": "scanner_execution_error",
                "rule": "missing_root_directory",
                "location": str(root),
                "detail": "Target scan root directory does not exist.",
            }
        )
        return {
            "ok": False,
            "files_scanned": 0,
            "git_history_scanned": False,
            "commits_scanned": 0,
            "history_blobs_scanned": 0,
            "finding_count": len(findings),
            "findings": findings,
        }

    has_git_dir = (root / ".git").exists()
    tracked_index_records: list[tuple[str, str, str, str]] = []
    tracked_index_paths: set[str] = set()

    # 1. Inspect Git index via null-delimited `git ls-files -z --stage` when inside a Git repository.
    #    Captures all index stages (rejecting unresolved conflict stages != 0), quoted/special paths,
    #    symlinks/gitlinks, and files force-tracked inside ignored cache directories.
    if has_git_dir:
        idx_proc, idx_err = _run_git(runner, root, ["ls-files", "-z", "--stage"])
        if idx_err is not None or idx_proc is None:
            findings.append(
                {
                    "kind": "git_scan_error",
                    "rule": "git_ls_files_failed",
                    "location": ".git/index",
                    "detail": idx_err or "git ls-files failed",
                }
            )
        else:
            for record in idx_proc.stdout.split(b"\x00"):
                if not record:
                    continue
                if b"\t" not in record:
                    findings.append(
                        {
                            "kind": "git_scan_error",
                            "rule": "git_ls_files_parse_error",
                            "location": ".git/index",
                            "detail": "Malformed record in git ls-files -z --stage output.",
                        }
                    )
                    continue
                meta_bytes, path_bytes = record.split(b"\t", 1)
                rel_path, valid_utf8_name = _decode_git_z_path(path_bytes)
                meta_parts = meta_bytes.decode("ascii", errors="replace").split()
                if len(meta_parts) != 3:
                    findings.append(
                        {
                            "kind": "git_scan_error",
                            "rule": "git_ls_files_parse_error",
                            "location": _safe_display_path(rel_path),
                            "detail": "Unexpected metadata field count in git ls-files --stage.",
                        }
                    )
                    continue
                mode, blob_sha, stage = meta_parts
                tracked_index_records.append((rel_path, mode, blob_sha, stage))
                tracked_index_paths.add(rel_path)

                if stage != "0":
                    findings.append(
                        {
                            "kind": "git_scan_error",
                            "rule": "git_unresolved_index_stage",
                            "location": f"git-index:stage-{stage}:{_safe_display_path(rel_path)}",
                            "detail": (
                                f"Unresolved Git index stage '{stage}' detected; resolve merge conflicts before scanning."
                            ),
                        }
                    )
                if not valid_utf8_name:
                    findings.append(
                        {
                            "kind": "unexpected_binary_content",
                            "rule": "non_utf8_filename",
                            "location": _safe_display_path(rel_path),
                            "detail": "Tracked Git path is not valid UTF-8.",
                        }
                    )
                if mode == "120000":
                    findings.append(
                        {
                            "kind": "unexpected_symlink",
                            "rule": "repository_symlink_prohibited",
                            "location": f"git-index:{_safe_display_path(rel_path)}",
                            "detail": "Tracked Git symlink (mode 120000) is prohibited.",
                        }
                    )
                elif mode == "160000":
                    findings.append(
                        {
                            "kind": "unexpected_gitlink",
                            "rule": "git_submodule_prohibited",
                            "location": f"git-index:{_safe_display_path(rel_path)}",
                            "detail": "Git submodule/gitlink entry (mode 160000) is prohibited (ADR-0001).",
                        }
                    )

                rel_parts = Path(rel_path).parts
                if any(part in IGNORED_UNTRACKED_CACHE_DIRS for part in rel_parts):
                    findings.append(
                        {
                            "kind": "tracked_ignored_directory_artifact",
                            "rule": "tracked_file_in_ignored_cache_dir",
                            "location": _safe_display_path(rel_path),
                            "detail": "File is tracked in Git inside an ephemeral cache/virtualenv directory.",
                        }
                    )

    scanned_worktree_paths: set[str] = set()
    verified_worktree_blobs: set[tuple[str, str]] = set()
    use_sha256_oids = any(len(sha) == 64 for _p, _m, sha, _s in tracked_index_records)

    def _on_walk_error(exc: OSError) -> None:
        err_loc = exc.filename if isinstance(exc.filename, str) else str(root)
        try:
            rel_err = Path(err_loc).resolve().relative_to(root).as_posix()
        except (OSError, ValueError):
            rel_err = Path(err_loc).name or "."
        findings.append(
            {
                "kind": "scanner_execution_error",
                "rule": "worktree_traversal_failed",
                "location": _safe_display_path(rel_err),
                "detail": f"Directory traversal failed ({exc.__class__.__name__}).",
            }
        )

    # 2. Walk worktree without following symlinks (failing closed on traversal errors)
    for dirpath_str, dirnames, filenames in os.walk(
        root, topdown=True, onerror=_on_walk_error, followlinks=False
    ):
        dirpath = Path(dirpath_str)
        dirnames.sort()
        filenames.sort()

        kept_dirs: list[str] = []
        for dname in dirnames:
            if dname == ".git":
                continue
            dpath = dirpath / dname
            rel_dir = dpath.relative_to(root).as_posix()
            if dpath.is_symlink():
                findings.append(
                    {
                        "kind": "unexpected_symlink",
                        "rule": "repository_symlink_prohibited",
                        "location": _safe_display_path(rel_dir),
                        "detail": "Directory symlink inside repository worktree is prohibited.",
                    }
                )
                continue
            if dname in IGNORED_UNTRACKED_CACHE_DIRS:
                prefix = f"{rel_dir}/"
                has_tracked_descendant = any(tp.startswith(prefix) for tp in tracked_index_paths)
                if not has_tracked_descendant:
                    continue
            kept_dirs.append(dname)
        dirnames[:] = kept_dirs

        for fname in filenames:
            if dirpath == root and fname == ".git":
                continue
            fpath = dirpath / fname
            rel_posix = fpath.relative_to(root).as_posix()
            if fpath.is_symlink():
                findings.append(
                    {
                        "kind": "unexpected_symlink",
                        "rule": "repository_symlink_prohibited",
                        "location": _safe_display_path(rel_posix),
                        "detail": "File symlink inside repository worktree is prohibited.",
                    }
                )
                continue
            if not fpath.is_file():
                findings.append(
                    {
                        "kind": "unexpected_special_file",
                        "rule": "non_regular_file_prohibited",
                        "location": _safe_display_path(rel_posix),
                        "detail": "Non-regular special file (FIFO/socket/device) is prohibited.",
                    }
                )
                continue

            scanned_worktree_paths.add(rel_posix)
            files_scanned += 1
            findings.extend(check_relative_path(rel_posix))
            try:
                raw_bytes = fpath.read_bytes()
            except OSError as exc:
                findings.append(
                    {
                        "kind": "scanner_execution_error",
                        "rule": "worktree_file_read_failed",
                        "location": _safe_display_path(rel_posix),
                        "detail": f"Unable to read worktree file: {exc.__class__.__name__}",
                    }
                )
                continue
            findings.extend(check_content_bytes(rel_posix, raw_bytes))
            blob_header = f"blob {len(raw_bytes)}\x00".encode("ascii")
            sha1_oid = hashlib.sha1(blob_header + raw_bytes).hexdigest()
            verified_worktree_blobs.add((sha1_oid, rel_posix))
            if use_sha256_oids:
                sha256_oid = hashlib.sha256(blob_header + raw_bytes).hexdigest()
                verified_worktree_blobs.add((sha256_oid, rel_posix))

    # 3. Independently verify all staged Git index objects, deduplicating strictly by verified (blob_sha, rel_path).
    #    Catches staged prohibited payloads even if the working-tree file at the same path was later overwritten
    #    with clean bytes before commit/publication.
    checked_index_paths: set[str] = set()
    scanned_index_blobs: set[tuple[str, str]] = set()
    for rel_path, mode, blob_sha, stage in tracked_index_records:
        if rel_path not in scanned_worktree_paths and rel_path not in checked_index_paths:
            checked_index_paths.add(rel_path)
            if mode not in ("120000", "160000"):
                files_scanned += 1
            for f in check_relative_path(rel_path):
                f["location"] = f"git-index:{f['location']}"
                findings.append(f)

        if mode in ("120000", "160000"):
            continue

        blob_key = (blob_sha, rel_path)
        if blob_key in verified_worktree_blobs or blob_key in scanned_index_blobs:
            continue
        scanned_index_blobs.add(blob_key)

        loc_prefix = "git-index" if stage == "0" else f"git-index:stage-{stage}"
        blob_proc, blob_err = _run_git(runner, root, ["cat-file", "blob", blob_sha])
        if blob_err is not None or blob_proc is None:
            findings.append(
                {
                    "kind": "git_scan_error",
                    "rule": "git_cat_file_failed",
                    "location": f"{loc_prefix}:{_safe_display_path(rel_path)}",
                    "detail": blob_err or f"Unable to read staged index blob {blob_sha[:12]}",
                }
            )
        else:
            for f in check_content_bytes(rel_path, blob_proc.stdout):
                f["location"] = f"{loc_prefix}:{f['location']}"
                findings.append(f)

    # 4. Fail-closed Git commit history scan when requested (including shallow-clone rejection)
    commits_scanned = 0
    history_blobs_scanned = 0
    git_history_completed = False

    if scan_git_history:
        if not has_git_dir:
            findings.append(
                {
                    "kind": "git_history_scan_error",
                    "rule": "missing_git_repository",
                    "location": str(root),
                    "detail": "--scan-git-history requested, but target root has no .git repository.",
                }
            )
        else:
            shallow_file_exists = (root / ".git" / "shallow").exists()
            shallow_proc, shallow_err = _run_git(runner, root, ["rev-parse", "--is-shallow-repository"])
            is_shallow = shallow_file_exists or (
                shallow_proc is not None
                and shallow_proc.stdout.decode("ascii", errors="replace").strip().lower() == "true"
            )
            if shallow_err is not None or shallow_proc is None:
                findings.append(
                    {
                        "kind": "git_history_scan_error",
                        "rule": "git_rev_parse_failed",
                        "location": ".git",
                        "detail": shallow_err or "git rev-parse --is-shallow-repository failed.",
                    }
                )
            elif is_shallow:
                findings.append(
                    {
                        "kind": "git_history_scan_error",
                        "rule": "shallow_git_repository",
                        "location": ".git/shallow",
                        "detail": (
                            "Full Git history scan requested, but repository is a shallow clone; "
                            "fetch complete history (fetch-depth: 0 / git fetch --unshallow) first."
                        ),
                    }
                )
            else:
                rev_proc, rev_err = _run_git(runner, root, ["rev-list", "--all"])
                if rev_err is not None or rev_proc is None:
                    findings.append(
                        {
                            "kind": "git_history_scan_error",
                            "rule": "git_rev_list_failed",
                            "location": ".git",
                            "detail": rev_err or "git rev-list --all failed.",
                        }
                    )
                else:
                    commits = [
                        c.strip()
                        for c in rev_proc.stdout.decode("ascii", errors="replace").splitlines()
                        if c.strip()
                    ]
                    if not commits:
                        findings.append(
                            {
                                "kind": "git_history_scan_error",
                                "rule": "git_empty_history",
                                "location": ".git",
                                "detail": "--scan-git-history requested, but repository has zero reachable commits.",
                            }
                        )
                    else:
                        commits_scanned = len(commits)
                        seen_blobs: set[tuple[str, str]] = set()
                        history_error_occurred = False

                        for commit in commits:
                            tree_proc, tree_err = _run_git(
                                runner, root, ["ls-tree", "-r", "-z", "--full-tree", commit]
                            )
                            if tree_err is not None or tree_proc is None:
                                history_error_occurred = True
                                findings.append(
                                    {
                                        "kind": "git_history_scan_error",
                                        "rule": "git_ls_tree_failed",
                                        "location": f"git:{commit[:12]}",
                                        "detail": tree_err or f"git ls-tree failed for commit {commit[:12]}",
                                    }
                                )
                                continue

                            for entry in tree_proc.stdout.split(b"\x00"):
                                if not entry:
                                    continue
                                if b"\t" not in entry:
                                    history_error_occurred = True
                                    findings.append(
                                        {
                                            "kind": "git_history_scan_error",
                                            "rule": "git_ls_tree_parse_error",
                                            "location": f"git:{commit[:12]}",
                                            "detail": "Malformed record in git ls-tree -z output.",
                                        }
                                    )
                                    continue

                                meta_bytes, path_bytes = entry.split(b"\t", 1)
                                file_path, valid_utf8_name = _decode_git_z_path(path_bytes)
                                parts = meta_bytes.decode("ascii", errors="replace").split()
                                if len(parts) != 3:
                                    history_error_occurred = True
                                    findings.append(
                                        {
                                            "kind": "git_history_scan_error",
                                            "rule": "git_ls_tree_parse_error",
                                            "location": f"git:{commit[:12]}:{_safe_display_path(file_path)}",
                                            "detail": "Unexpected metadata token count in git ls-tree -z output.",
                                        }
                                    )
                                    continue

                                mode, obj_type, obj_sha = parts
                                if not valid_utf8_name:
                                    findings.append(
                                        {
                                            "kind": "unexpected_binary_content",
                                            "rule": "non_utf8_filename",
                                            "location": f"git:{commit[:12]}:{_safe_display_path(file_path)}",
                                            "detail": "Historical Git path is not valid UTF-8.",
                                        }
                                    )

                                if mode == "120000":
                                    findings.append(
                                        {
                                            "kind": "unexpected_symlink",
                                            "rule": "repository_symlink_prohibited",
                                            "location": f"git:{commit[:12]}:{_safe_display_path(file_path)}",
                                            "detail": "Historical Git symlink (mode 120000) is prohibited.",
                                        }
                                    )
                                    continue
                                if mode == "160000" or obj_type == "commit":
                                    findings.append(
                                        {
                                            "kind": "unexpected_gitlink",
                                            "rule": "git_submodule_prohibited",
                                            "location": f"git:{commit[:12]}:{_safe_display_path(file_path)}",
                                            "detail": "Historical Git submodule/gitlink (mode 160000) is prohibited.",
                                        }
                                    )
                                    continue
                                if obj_type != "blob":
                                    continue

                                key = (obj_sha, file_path)
                                if key in seen_blobs:
                                    continue
                                seen_blobs.add(key)
                                history_blobs_scanned += 1

                                for f in check_relative_path(file_path):
                                    f["location"] = f"git:{commit[:12]}:{f['location']}"
                                    findings.append(f)

                                blob_proc, blob_err = _run_git(runner, root, ["cat-file", "blob", obj_sha])
                                if blob_err is not None or blob_proc is None:
                                    history_error_occurred = True
                                    findings.append(
                                        {
                                            "kind": "git_history_scan_error",
                                            "rule": "git_cat_file_failed",
                                            "location": f"git:{commit[:12]}:{_safe_display_path(file_path)}",
                                            "detail": blob_err or f"git cat-file failed for blob {obj_sha[:12]}",
                                        }
                                    )
                                    continue

                                for f in check_content_bytes(file_path, blob_proc.stdout):
                                    f["location"] = f"git:{commit[:12]}:{f['location']}"
                                    findings.append(f)

                        git_history_completed = not history_error_occurred

    return {
        "ok": len(findings) == 0,
        "files_scanned": files_scanned,
        "git_history_scanned": git_history_completed,
        "commits_scanned": commits_scanned,
        "history_blobs_scanned": history_blobs_scanned,
        "finding_count": len(findings),
        "findings": findings,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Scan Colony Autonomy workspace and Git history for restricted content and secrets."
    )
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="Repository root to scan.")
    parser.add_argument(
        "--scan-git-history",
        action="store_true",
        help="Also scan all reachable Git commits and blobs (fails closed on missing/broken Git history).",
    )
    parser.add_argument("--json", action="store_true", help="Emit deterministic JSON output.")
    args = parser.parse_args(argv)

    result = scan_directory(args.root, scan_git_history=args.scan_git_history)
    if args.json:
        print(json.dumps(result, indent=2, sort_keys=True))
    else:
        status = "PASS" if result["ok"] else "FAIL"
        print(
            f"[scan_restricted] {status} — {result['files_scanned']} files scanned"
            + (
                f", {result['commits_scanned']} commits / {result['history_blobs_scanned']} blobs scanned"
                if args.scan_git_history
                else ""
            )
        )
        for item in result["findings"]:
            print(f"  VIOLATION [{item['kind']}:{item['rule']}] {item['location']} — {item['detail']}")

    return 0 if result["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
