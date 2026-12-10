from __future__ import annotations

from pathlib import Path
import shutil
import sys
import tempfile
import unittest

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT))

from tools.validate_repo import REQUIRED_FILES, validate_repository  # noqa: E402


class TestValidateRepo(unittest.TestCase):
    def test_live_repository_passes_all_deliverable_and_link_checks(self) -> None:
        res = validate_repository(REPO_ROOT)
        self.assertTrue(res["ok"], msg=f"Repository validation errors: {res['errors']}")
        self.assertEqual(res["strategic_profiles_verified"], 26)
        self.assertGreaterEqual(res["adr_count"], 5)

    def _copy_minimal_repo(self, dst: Path) -> None:
        for rel in REQUIRED_FILES:
            src = REPO_ROOT / rel
            if src.is_file():
                target = dst / rel
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src, target)
        for adr in (REPO_ROOT / "docs" / "decisions").glob("ADR-*.md"):
            target = dst / "docs" / "decisions" / adr.name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(adr, target)
        for fixture in (REPO_ROOT / "fixtures").rglob("*.json"):
            rel_f = fixture.relative_to(REPO_ROOT)
            target = dst / rel_f
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(fixture, target)

    def test_detects_missing_ludeon_disclaimer_broken_link_and_self_accepted_status(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self._copy_minimal_repo(root)

            # 1. Remove Ludeon disclaimer from README.md and add a broken link
            (root / "README.md").write_text("# Broken\nSee [missing](docs/does_not_exist.md)\n", encoding="utf-8")

            # 2. Illegally mark CA-001 ACCEPTED in PROJECT_STATUS.md
            ps = (root / "PROJECT_STATUS.md").read_text(encoding="utf-8")
            ps_bad = ps + "\n- **Current Status**: `ACCEPTED`\n"
            (root / "PROJECT_STATUS.md").write_text(ps_bad, encoding="utf-8")

            # 3. Drop CA-G26 heading from STRATEGIC_PROFILE_CATALOG.md
            cat = (root / "docs" / "objectives" / "STRATEGIC_PROFILE_CATALOG.md").read_text(encoding="utf-8")
            (root / "docs" / "objectives" / "STRATEGIC_PROFILE_CATALOG.md").write_text(
                cat.replace("#### `CA-G26`", "#### RemovedProfile"), encoding="utf-8"
            )

            res = validate_repository(root)
            self.assertFalse(res["ok"])
            joined = "\n".join(res["errors"])
            self.assertIn("README.md is missing the verbatim Ludeon Studios EULA disclaimer", joined)
            self.assertIn("broken relative link", joined)
            self.assertIn("must NOT be self-marked ACCEPTED", joined)
            self.assertIn("CA-G26", joined)


if __name__ == "__main__":
    unittest.main()
