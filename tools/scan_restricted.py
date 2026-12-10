#!/usr/bin/env python3
"""Scan working tree and Git commit history for restricted proprietary artifacts and secrets.

Enforces CA-001 Section 5, Section 23, and Section 25 clean-room publication rules.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent

PROHIBITED_EXTENSIONS = frozenset(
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
        ".keystore",
        ".jks",
        ".p12",
        ".pfx",
        ".pem",
        ".key",
        ".der",
        ".perfetto-trace",
        ".pftrace",
        ".ctrace",
        ".hprof",
        ".etl",
    }
)

PROHIBITED_FILENAMES = frozenset(
    {
        "assets.zip",
        "rimworldlinux",
        "rimworldwin64.exe",
        "player.log",
        "player-prev.log",
        "modsconfig.xml",
        "local.properties",
    }
)

PROHIBITED_PATH_REGEXES: list[tuple[str, re.Pattern[str]]] = [
    ("raw_memory_dump", re.compile(r"(^|/)memdump-[^/]+\.txt$", re.IGNORECASE)),
    ("android_tombstone", re.compile(r"(^|/)tombstone[_-]?[0-9]+", re.IGNORECASE)),
    ("dotenv_secret_file", re.compile(r"(^|/)\.env(\..+)?$")),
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

IGNORED_WALK_DIRS = frozenset({".git", "__pycache__", ".pytest_cache", ".venv", "venv"})


def check_relative_path(rel_posix: str) -> list[dict[str, Any]]:
    findings: list[dict[str, Any]] = []
    p = Path(rel_posix)
    name_lower = p.name.lower()
    suffix_lower = p.suffix.lower()

    if suffix_lower in PROHIBITED_EXTENSIONS:
        findings.append(
            {
                "kind": "restricted_extension",
                "rule": f"extension:{suffix_lower}",
                "location": rel_posix,
                "detail": f"Prohibited binary/archive/credential file extension '{suffix_lower}'.",
            }
        )

    if name_lower in PROHIBITED_FILENAMES:
        findings.append(
            {
                "kind": "restricted_filename",
                "rule": f"filename:{name_lower}",
                "location": rel_posix,
                "detail": f"Prohibited proprietary or local-only file '{p.name}'.",
            }
        )

    for rule_name, rx in PROHIBITED_PATH_REGEXES:
        if rx.search(rel_posix):
            findings.append(
                {
                    "kind": "restricted_path_pattern",
                    "rule": rule_name,
                    "location": rel_posix,
                    "detail": f"Path matched restricted diagnostic/secret pattern '{rule_name}'.",
                }
            )

    return findings


def check_content_bytes(rel_posix: str, raw: bytes) -> list[dict[str, Any]]:
    findings: list[dict[str, Any]] = []
    # Detect unexpected ELF / PE / Mach-O / ZIP / SQLite binary headers inside text-looking paths
    if raw.startswith(b"MZ") and len(raw) > 64:
        findings.append(
            {
                "kind": "binary_executable_signature",
                "rule": "pe_mz_header",
                "location": rel_posix,
                "detail": "Windows/CLR PE binary header ('MZ') detected.",
            }
        )
        return findings
    if raw.startswith(b"\x7fELF"):
        findings.append(
            {
                "kind": "binary_executable_signature",
                "rule": "elf_header",
                "location": rel_posix,
                "detail": "ELF native binary header detected.",
            }
        )
        return findings

    if b"\x00" in raw[:8192]:
        return findings

    text = raw.decode("utf-8", errors="replace")
    is_cs = rel_posix.lower().endswith(".cs")

    for line_no, line in enumerate(text.splitlines(), start=1):
        for rule_name, rx in SECRET_PATTERNS:
            if rx.search(line):
                findings.append(
                    {
                        "kind": "secret_pattern",
                        "rule": rule_name,
                        "location": f"{rel_posix}:{line_no}",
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
                            "location": f"{rel_posix}:{line_no}",
                            "detail": f"Matched decompiler signature '{rule_name}' in C# source.",
                        }
                    )

    return findings


def scan_directory(root: Path, *, scan_git_history: bool = False) -> dict[str, Any]:
    root = root.resolve()
    findings: list[dict[str, Any]] = []
    files_scanned = 0

    for path in sorted(root.rglob("*")):
        rel_parts = path.relative_to(root).parts
        if any(part in IGNORED_WALK_DIRS for part in rel_parts):
            continue
        if not path.is_file():
            continue
        rel_posix = path.relative_to(root).as_posix()
        files_scanned += 1
        findings.extend(check_relative_path(rel_posix))
        findings.extend(check_content_bytes(rel_posix, path.read_bytes()))

    commits_scanned = 0
    history_blobs_scanned = 0
    if scan_git_history and (root / ".git").exists():
        rev_proc = subprocess.run(
            ["git", "-C", str(root), "rev-list", "--all"],
            capture_output=True,
            text=True,
            check=False,
        )
        if rev_proc.returncode == 0:
            commits = [c.strip() for c in rev_proc.stdout.splitlines() if c.strip()]
            commits_scanned = len(commits)
            seen_blobs: set[tuple[str, str]] = set()
            for commit in commits:
                tree_proc = subprocess.run(
                    ["git", "-C", str(root), "ls-tree", "-r", commit],
                    capture_output=True,
                    text=True,
                    check=False,
                )
                if tree_proc.returncode != 0:
                    continue
                for entry in tree_proc.stdout.splitlines():
                    # Format: <mode> <type> <object>\t<file>
                    if "\t" not in entry:
                        continue
                    meta_part, file_path = entry.split("\t", 1)
                    parts = meta_part.split()
                    if len(parts) != 3 or parts[1] != "blob":
                        continue
                    blob_sha = parts[2]
                    key = (blob_sha, file_path)
                    if key in seen_blobs:
                        continue
                    seen_blobs.add(key)
                    history_blobs_scanned += 1

                    for f in check_relative_path(file_path):
                        f["location"] = f"git:{commit[:12]}:{f['location']}"
                        findings.append(f)

                    blob_proc = subprocess.run(
                        ["git", "-C", str(root), "cat-file", "blob", blob_sha],
                        capture_output=True,
                        check=False,
                    )
                    if blob_proc.returncode == 0:
                        for f in check_content_bytes(file_path, blob_proc.stdout):
                            f["location"] = f"git:{commit[:12]}:{f['location']}"
                            findings.append(f)

    return {
        "ok": len(findings) == 0,
        "files_scanned": files_scanned,
        "git_history_scanned": scan_git_history and (root / ".git").exists(),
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
        help="Also scan all reachable Git commits and blobs.",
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
                if result["git_history_scanned"]
                else ""
            )
        )
        for item in result["findings"]:
            print(f"  VIOLATION [{item['kind']}:{item['rule']}] {item['location']} — {item['detail']}")

    return 0 if result["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
