from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT))

from tools.scan_restricted import scan_directory  # noqa: E402


class TestScanRestricted(unittest.TestCase):
    def test_repository_working_tree_and_git_history_are_clean(self) -> None:
        result = scan_directory(REPO_ROOT, scan_git_history=True)
        self.assertTrue(result["ok"], msg=f"Unexpected restricted findings: {result['findings']}")
        self.assertEqual(result["finding_count"], 0)
        self.assertGreater(result["files_scanned"], 10)

    def test_detects_prohibited_proprietary_extensions_and_filenames(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "Assembly-CSharp.dll").write_bytes(b"fake-dll")
            (root / "colony.rws").write_text("<savegame/>", encoding="utf-8")
            (root / "port17.keystore").write_bytes(b"keystore")
            (root / "Assets.zip").write_bytes(b"PK\x03\x04")
            (root / "logs").mkdir()
            (root / "logs" / "memdump-after-load.txt").write_text("heap", encoding="utf-8")

            res = scan_directory(root)
            self.assertFalse(res["ok"])
            rules = {f["rule"] for f in res["findings"]}
            self.assertIn("extension:.dll", rules)
            self.assertIn("extension:.rws", rules)
            self.assertIn("extension:.keystore", rules)
            self.assertIn("filename:assets.zip", rules)
            self.assertIn("raw_memory_dump", rules)

    def test_detects_pe_and_elf_headers_even_with_renamed_extension(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "disguised_pe.dat").write_bytes(b"MZ" + (b"\x00" * 80))
            (root / "disguised_elf.dat").write_bytes(b"\x7fELF" + (b"\x00" * 40))

            res = scan_directory(root)
            self.assertFalse(res["ok"])
            rules = {f["rule"] for f in res["findings"]}
            self.assertIn("pe_mz_header", rules)
            self.assertIn("elf_header", rules)

    def test_detects_decompiled_csharp_and_secret_patterns(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            decompiler_banner = "// Decompiled with " + "JetBrains decompiler"
            (root / "Ripped.cs").write_text(f"{decompiler_banner}\nnamespace Verse {{}}\n", encoding="utf-8")

            pem_header = "-----BEGIN " + "RSA PRIVATE KEY-----"
            gh_tok = "ghp_" + ("x9A2" * 10)
            ks_secret = "PORT17_KS_" + "PASS=SuperSecretKeystore123"
            (root / "notes.txt").write_text(f"{pem_header}\n{gh_tok}\n{ks_secret}\n", encoding="utf-8")

            res = scan_directory(root)
            self.assertFalse(res["ok"])
            rules = {f["rule"] for f in res["findings"]}
            self.assertIn("jetbrains_decompiler_header", rules)
            self.assertIn("pem_private_key", rules)
            self.assertIn("github_classic_token", rules)
            self.assertIn("hardcoded_keystore_password", rules)


if __name__ == "__main__":
    unittest.main()
