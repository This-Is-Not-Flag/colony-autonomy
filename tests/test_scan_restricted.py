from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT))

from tools.scan_restricted import scan_directory  # noqa: E402


def _git(cwd: Path, *args: str) -> None:
    subprocess.run(
        ["git", "-C", str(cwd), *args],
        check=True,
        capture_output=True,
        env={
            "PATH": "/usr/bin:/bin:/usr/local/bin",
            "GIT_AUTHOR_NAME": "Test",
            "GIT_AUTHOR_EMAIL": "test@example.com",
            "GIT_COMMITTER_NAME": "Test",
            "GIT_COMMITTER_EMAIL": "test@example.com",
        },
    )


class TestScanRestricted(unittest.TestCase):
    def test_repository_working_tree_and_git_history_are_clean(self) -> None:
        result = scan_directory(REPO_ROOT, scan_git_history=True)
        self.assertTrue(result["ok"], msg=f"Unexpected restricted findings: {result['findings']}")
        self.assertTrue(result["git_history_scanned"])
        self.assertEqual(result["finding_count"], 0)
        self.assertGreater(result["files_scanned"], 10)
        self.assertGreaterEqual(result["commits_scanned"], 3)

    def test_detects_prohibited_proprietary_extensions_filenames_and_separates_generated_binaries(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "Assembly-CSharp.dll").write_text("placeholder", encoding="utf-8")
            (root / "ColonyAutonomy.Core.dll").write_text("placeholder", encoding="utf-8")
            (root / "colony.rws").write_text("<savegame/>", encoding="utf-8")
            (root / "port17.keystore").write_text("keystore", encoding="utf-8")
            (root / "Assets.zip").write_bytes(b"PK\x03\x04" + (b"\x00" * 26))
            (root / "logs").mkdir()
            (root / "logs" / "memdump-after-load.txt").write_text("heap", encoding="utf-8")

            res = scan_directory(root)
            self.assertFalse(res["ok"])
            by_loc_kind = {(f["location"], f["kind"]) for f in res["findings"]}
            self.assertIn(("Assembly-CSharp.dll", "prohibited_proprietary_artifact"), by_loc_kind)
            self.assertIn(("ColonyAutonomy.Core.dll", "generated_or_archive_binary"), by_loc_kind)
            self.assertIn(("colony.rws", "prohibited_proprietary_artifact"), by_loc_kind)
            self.assertIn(("port17.keystore", "restricted_credential_or_trace"), by_loc_kind)
            self.assertIn(("Assets.zip", "prohibited_proprietary_artifact"), by_loc_kind)
            self.assertIn(("logs/memdump-after-load.txt", "restricted_diagnostic_or_secret_file"), by_loc_kind)

    def test_detects_pe_elf_macho_dex_sqlite_and_renamed_archives(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "disguised_pe.txt").write_bytes(b"MZ" + (b"\x00" * 80))
            (root / "disguised_elf.txt").write_bytes(b"\x7fELF" + (b"\x00" * 40))
            (root / "disguised_macho.txt").write_bytes(b"\xcf\xfa\xed\xfe" + (b"\x00" * 32))
            (root / "disguised_dex.txt").write_bytes(b"dex\n035\x00" + (b"\x00" * 32))
            (root / "disguised_zip.md").write_bytes(b"PK\x03\x04" + (b"\x00" * 32))
            (root / "disguised_gzip.md").write_bytes(b"\x1f\x8b\x08\x00" + (b"\x00" * 20))
            (root / "disguised_zstd.md").write_bytes(b"\x28\xb5\x2f\xfd" + (b"\x00" * 20))
            (root / "disguised_sqlite.cfg").write_bytes(b"SQLite format 3\x00" + (b"\x00" * 40))
            tar_block = bytearray(300)
            tar_block[257:262] = b"ustar"
            (root / "disguised_tar.log").write_bytes(bytes(tar_block))

            res = scan_directory(root)
            self.assertFalse(res["ok"])
            rules = {f["rule"] for f in res["findings"]}
            for expected_rule in (
                "pe_mz_header",
                "elf_header",
                "macho_or_class_header",
                "android_dex_header",
                "zip_archive_header",
                "gzip_archive_header",
                "zstd_archive_header",
                "sqlite3_header",
                "tar_archive_header",
            ):
                self.assertIn(expected_rule, rules)

    def test_detects_unexpected_binary_blobs_and_embedded_secrets_without_leaking_values(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            # Arbitrary NUL-containing binary data with no magic header
            (root / "mystery_blob.data").write_bytes(b"\x13\x37\x00\x42\x99\x00\xaa")
            # Invalid UTF-8 bytes without NUL
            (root / "invalid_utf8.txt").write_bytes(b"\xff\xfe\x80\x81")
            # Secret embedded after NUL bytes inside binary blob must STILL be detected & redacted
            secret_val = "ghp_" + ("Z8k3" * 10)
            (root / "embedded_secret.raw").write_bytes(b"\x00\x01HEADER\x00\n" + secret_val.encode("ascii") + b"\n")
            decompiler_banner = "// Decompiled with " + "JetBrains decompiler"
            (root / "Ripped.cs").write_text(f"{decompiler_banner}\nnamespace Verse {{}}\n", encoding="utf-8")

            res = scan_directory(root)
            self.assertFalse(res["ok"])
            rules = {f["rule"] for f in res["findings"]}
            self.assertIn("non_utf8_or_nul_binary_blob", rules)
            self.assertIn("github_classic_token", rules)
            self.assertIn("jetbrains_decompiler_header", rules)
            # Ensure actual secret value never appears anywhere in serialized findings
            serialized = json.dumps(res)
            self.assertNotIn(secret_val, serialized)

    def test_detects_symlinks_without_scanning_outside_root(self) -> None:
        with tempfile.TemporaryDirectory() as outside_tmp, tempfile.TemporaryDirectory() as repo_tmp:
            outside = Path(outside_tmp)
            outside_file = outside / "Assembly-CSharp.dll"
            outside_file.write_bytes(b"MZ" + (b"\x00" * 80))

            root = Path(repo_tmp)
            (root / "clean.md").write_text("# Clean\n", encoding="utf-8")
            (root / "external_link.txt").symlink_to(outside_file)
            (root / "external_dir_link").symlink_to(outside)

            res = scan_directory(root)
            self.assertFalse(res["ok"])
            rules = [f["rule"] for f in res["findings"]]
            self.assertEqual(rules.count("repository_symlink_prohibited"), 2)
            # Confirm we never dereferenced the symlink into scanning MZ / .dll content outside root
            self.assertNotIn("pe_mz_header", rules)

    def test_detects_historical_only_violation_with_quoted_special_filename_and_tracked_ignored_dir(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _git(root, "init")
            special_name = 'sub dir/sneaky "quoted" archive.dat'
            (root / "sub dir").mkdir()
            # Commit 1: disguised ZIP under a filename that standard git ls-tree would C-quote
            (root / special_name).write_bytes(b"PK\x03\x04" + (b"\x00" * 30))
            _git(root, "add", special_name)
            _git(root, "commit", "-m", "commit historical disguised archive")

            # Commit 2: remove historical violation, but force-track a file inside __pycache__/
            _git(root, "rm", special_name)
            (root / "__pycache__").mkdir()
            (root / "__pycache__" / "tracked_in_cache.txt").write_text("clean text but bad path\n", encoding="utf-8")
            _git(root, "add", "-f", "__pycache__/tracked_in_cache.txt")
            _git(root, "commit", "-m", "remove archive and force-track cache file")

            res = scan_directory(root, scan_git_history=True)
            self.assertFalse(res["ok"])
            self.assertTrue(res["git_history_scanned"])
            rules = {f["rule"] for f in res["findings"]}
            self.assertIn("zip_archive_header", rules)
            self.assertIn("tracked_file_in_ignored_cache_dir", rules)
            self.assertTrue(any("git:" in f["location"] and '"quoted"' in f["location"] for f in res["findings"]))

    def test_fails_closed_on_missing_git_empty_history_and_injected_git_failures(self) -> None:
        # 1. Plain directory without .git when scan_git_history=True
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "readme.md").write_text("hello\n", encoding="utf-8")
            no_git_res = scan_directory(root, scan_git_history=True)
            self.assertFalse(no_git_res["ok"])
            self.assertFalse(no_git_res["git_history_scanned"])
            self.assertIn("missing_git_repository", {f["rule"] for f in no_git_res["findings"]})

        # 2. Empty git init repository with zero commits when scan_git_history=True
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _git(root, "init")
            empty_git_res = scan_directory(root, scan_git_history=True)
            self.assertFalse(empty_git_res["ok"])
            self.assertIn("git_empty_history", {f["rule"] for f in empty_git_res["findings"]})

        # 3. Injected subprocess failures on rev-list, ls-tree, and cat-file
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _git(root, "init")
            (root / "ok.txt").write_text("ok\n", encoding="utf-8")
            _git(root, "add", "ok.txt")
            _git(root, "commit", "-m", "init")

            for failing_subcmd, expected_rule in (
                ("rev-list", "git_rev_list_failed"),
                ("ls-tree", "git_ls_tree_failed"),
                ("cat-file", "git_cat_file_failed"),
                ("ls-files", "git_ls_files_failed"),
            ):

                def _injected_runner(cmd: list[str], sub: str = failing_subcmd) -> subprocess.CompletedProcess[bytes]:
                    if sub in cmd:
                        return subprocess.CompletedProcess(cmd, returncode=128, stdout=b"", stderr=b"simulated failure")
                    return subprocess.run(cmd, capture_output=True, check=False)

                res = scan_directory(root, scan_git_history=True, git_runner=_injected_runner)
                self.assertFalse(res["ok"], msg=f"Scanner failed open when git {failing_subcmd} errored!")
                self.assertIn(expected_rule, {f["rule"] for f in res["findings"]})

    def test_detects_staged_prohibited_bytes_with_clean_worktree_and_unresolved_stages(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _git(root, "init")
            target = root / "doc.md"

            # 1. Clean staged & committed baseline passes
            target.write_text("# Clean baseline\n", encoding="utf-8")
            _git(root, "add", "doc.md")
            _git(root, "commit", "-m", "Add clean baseline")
            clean_res = scan_directory(root, scan_git_history=True)
            self.assertTrue(clean_res["ok"], msg=f"Clean repo failed: {clean_res['findings']}")

            # 2. Stage a secret + disguised archive, then overwrite worktree files with clean text
            staged_secret = "ghp_" + ("Q7m4" * 10)
            target.write_text(f"token={staged_secret}\n", encoding="utf-8")
            second = root / "notes.txt"
            second.write_bytes(b"PK\x03\x04" + (b"\x00" * 28))
            _git(root, "add", "doc.md", "notes.txt")

            # Overwrite both in working tree with completely benign UTF-8 content (unstaged!)
            target.write_text("# Benign worktree replacement\n", encoding="utf-8")
            second.write_text("Benign worktree notes\n", encoding="utf-8")

            staged_res = scan_directory(root, scan_git_history=True)
            self.assertFalse(staged_res["ok"])
            rules = {f["rule"] for f in staged_res["findings"]}
            self.assertIn("github_classic_token", rules)
            self.assertIn("zip_archive_header", rules)
            self.assertTrue(any(f["location"].startswith("git-index:doc.md") for f in staged_res["findings"]))
            self.assertTrue(any(f["location"].startswith("git-index:notes.txt") for f in staged_res["findings"]))
            self.assertNotIn(staged_secret, json.dumps(staged_res))

            # 3. Unresolved merge-conflict index stages (stage 1 & stage 2) must fail closed and scan stage blobs
            _git(root, "reset", "--hard", "HEAD")
            conflict_blob = (
                subprocess.check_output(
                    ["git", "-C", str(root), "hash-object", "-w", "--stdin"],
                    input=b"PK\x03\x04" + (b"\x00" * 28),
                )
                .decode("ascii")
                .strip()
            )
            clean_blob = subprocess.check_output(
                ["git", "-C", str(root), "rev-parse", "HEAD:doc.md"],
                text=True,
            ).strip()
            index_info = f"100644 {clean_blob} 1\tdoc.md\n100644 {conflict_blob} 2\tdoc.md\n"
            subprocess.run(
                ["git", "-C", str(root), "update-index", "--index-info"],
                input=index_info,
                text=True,
                check=True,
            )
            stage_res = scan_directory(root)
            self.assertFalse(stage_res["ok"])
            stage_rules = {f["rule"] for f in stage_res["findings"]}
            self.assertIn("git_unresolved_index_stage", stage_rules)
            self.assertIn("zip_archive_header", stage_rules)

    def test_fails_closed_on_shallow_git_history_and_traversal_errors(self) -> None:
        # 1. Shallow clone must fail closed when --scan-git-history is requested
        with tempfile.TemporaryDirectory() as src_tmp, tempfile.TemporaryDirectory() as dst_tmp:
            src = Path(src_tmp)
            _git(src, "init")
            (src / "a.txt").write_text("first\n", encoding="utf-8")
            _git(src, "add", "a.txt")
            _git(src, "commit", "-m", "First commit")
            (src / "a.txt").write_text("second\n", encoding="utf-8")
            _git(src, "add", "a.txt")
            _git(src, "commit", "-m", "Second commit")

            shallow_clone = Path(dst_tmp) / "shallow"
            subprocess.run(
                ["git", "clone", "--depth", "1", f"file://{src}", str(shallow_clone)],
                check=True,
                capture_output=True,
            )
            shallow_res = scan_directory(shallow_clone, scan_git_history=True)
            self.assertFalse(shallow_res["ok"])
            self.assertFalse(shallow_res["git_history_scanned"])
            self.assertIn("shallow_git_repository", {f["rule"] for f in shallow_res["findings"]})

        # 2. Unreadable directory during os.walk must fail closed
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            locked = root / "locked_subdir"
            locked.mkdir()
            (locked / "inside.txt").write_text("hidden\n", encoding="utf-8")
            locked.chmod(0o000)
            try:
                walk_res = scan_directory(root)
            finally:
                locked.chmod(0o755)
            self.assertFalse(walk_res["ok"])
            self.assertIn("worktree_traversal_failed", {f["rule"] for f in walk_res["findings"]})


if __name__ == "__main__":
    unittest.main()
