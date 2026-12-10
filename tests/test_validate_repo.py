from __future__ import annotations

from pathlib import Path
import shutil
import sys
import tempfile
import unittest

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT))

from tools.validate_repo import (  # noqa: E402
    LIFECYCLE_STATUSES,
    REQUIRED_FILES,
    validate_project_status_lifecycle,
    validate_repository,
)


def _render_status_md(
    *,
    prev_status: str,
    curr_status: str,
    pr_ref: str = "[Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2)",
    coord_ref: str = "`CA-001-R1` (`cf43561be9640e7d2729c2aabbb3690b57750f46` — https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2#issuecomment-7599911064)",
    owner_ref: str = "`PENDING`",
) -> str:
    return f"""# Project Status

## 1. Current Checkpoint Summary
- **Current Milestone**: `CA-001`
- **Previous Status**: `{prev_status}`
- **Current Status**: `{curr_status}`
- **Active Branch**: `infra/ca-001-bootstrap`
- **Pull Request Reference**: {pr_ref}
- **Latest Coordinator Review Reference**: {coord_ref}
- **Owner Authorization / Acceptance Reference**: {owner_ref}

## 2. Verified Capabilities
- Done.

## 3. Known Blockers
- None.

## 4. Outstanding Reviews
- Pending.

## 5. Next Permitted Action
- Wait.
"""


class TestValidateRepo(unittest.TestCase):
    def test_live_repository_passes_all_deliverable_lifecycle_and_link_checks(self) -> None:
        res = validate_repository(REPO_ROOT)
        self.assertTrue(res["ok"], msg=f"Repository validation errors: {res['errors']}")
        self.assertEqual(res["strategic_profiles_verified"], 26)
        self.assertGreaterEqual(res["adr_count"], 5)
        self.assertIn(res["lifecycle"]["current_status"], LIFECYCLE_STATUSES)
        self.assertIn(res["lifecycle"]["previous_status"], ("NONE", *LIFECYCLE_STATUSES))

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

    def test_lifecycle_supports_ready_for_review_changes_requested_and_authorized_accepted_closed(self) -> None:
        accepted_sha = "d" * 40
        owner_decision = (
            f"Accepted commit `{accepted_sha}` after `CA-001-R1` — "
            "https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2#issuecomment-7599999999"
        )
        coord_ok = (
            f"`CA-001-R1` (`{accepted_sha}` — "
            "https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2#issuecomment-7599911064)"
        )

        # 1. IN_PROGRESS -> READY_FOR_REVIEW
        _, errs = validate_project_status_lifecycle(
            _render_status_md(prev_status="IN_PROGRESS", curr_status="READY_FOR_REVIEW", coord_ref="`NONE`")
        )
        self.assertEqual(errs, [])

        # 2. READY_FOR_REVIEW -> CHANGES_REQUESTED
        _, errs = validate_project_status_lifecycle(
            _render_status_md(prev_status="READY_FOR_REVIEW", curr_status="CHANGES_REQUESTED")
        )
        self.assertEqual(errs, [])

        # 3. CHANGES_REQUESTED -> READY_FOR_REVIEW
        _, errs = validate_project_status_lifecycle(
            _render_status_md(prev_status="CHANGES_REQUESTED", curr_status="READY_FOR_REVIEW")
        )
        self.assertEqual(errs, [])

        # 4. Legitimate owner-authorized READY_FOR_REVIEW -> ACCEPTED
        _, errs = validate_project_status_lifecycle(
            _render_status_md(
                prev_status="READY_FOR_REVIEW",
                curr_status="ACCEPTED",
                coord_ref=coord_ok,
                owner_ref=owner_decision,
            )
        )
        self.assertEqual(errs, [])

        # 5. Legitimate owner-authorized ACCEPTED -> CLOSED
        _, errs = validate_project_status_lifecycle(
            _render_status_md(
                prev_status="ACCEPTED",
                curr_status="CLOSED",
                coord_ref=coord_ok,
                owner_ref=owner_decision,
            )
        )
        self.assertEqual(errs, [])

    def test_lifecycle_rejects_invalid_transitions_and_unreferenced_acceptance(self) -> None:
        # 1. Premature jump IN_PROGRESS -> ACCEPTED or CHANGES_REQUESTED -> ACCEPTED
        for illegal_prev in ("PLANNED", "IN_PROGRESS", "BLOCKED", "CHANGES_REQUESTED"):
            _, errs = validate_project_status_lifecycle(
                _render_status_md(
                    prev_status=illegal_prev,
                    curr_status="ACCEPTED",
                    owner_ref="Accepted " + ("e" * 40) + " https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2#1",
                )
            )
            self.assertTrue(any("invalid lifecycle transition" in e for e in errs), msg=f"Allowed {illegal_prev}->ACCEPTED")

        # 2. READY_FOR_REVIEW -> ACCEPTED without Owner Authorization / Acceptance Reference (PENDING)
        _, errs_pending = validate_project_status_lifecycle(
            _render_status_md(prev_status="READY_FOR_REVIEW", curr_status="ACCEPTED", owner_ref="`PENDING`")
        )
        self.assertTrue(any("Owner Authorization / Acceptance Reference" in e for e in errs_pending))

        # 3. CLOSED -> IN_PROGRESS
        _, errs_closed = validate_project_status_lifecycle(
            _render_status_md(prev_status="CLOSED", curr_status="IN_PROGRESS")
        )
        self.assertTrue(any("invalid lifecycle transition" in e for e in errs_closed))

        # 4. CHANGES_REQUESTED without coordinator review SHA/URL
        _, errs_no_coord = validate_project_status_lifecycle(
            _render_status_md(prev_status="READY_FOR_REVIEW", curr_status="CHANGES_REQUESTED", coord_ref="`NONE`")
        )
        self.assertTrue(any("Latest Coordinator Review Reference" in e for e in errs_no_coord))

    def test_detects_missing_ludeon_disclaimer_broken_link_duplicate_status_and_missing_profile(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self._copy_minimal_repo(root)

            # 1. Remove Ludeon disclaimer from README.md and add a broken link
            (root / "README.md").write_text("# Broken\nSee [missing](docs/does_not_exist.md)\n", encoding="utf-8")

            # 2. Add duplicate Current Status line in PROJECT_STATUS.md
            ps = (root / "PROJECT_STATUS.md").read_text(encoding="utf-8")
            (root / "PROJECT_STATUS.md").write_text(ps + "\n- **Current Status**: `ACCEPTED`\n", encoding="utf-8")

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
            self.assertIn("duplicate checkpoint field 'Current Status'", joined)
            self.assertIn("CA-G26", joined)

    def test_enforces_human_readable_git_naming_and_ci_branch_filter_alignment(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self._copy_minimal_repo(root)

            # 1. Silently drop feature/** from .github/workflows/ci.yml
            ci_file = root / ".github" / "workflows" / "ci.yml"
            ci_file.write_text(
                ci_file.read_text(encoding="utf-8").replace('      - "feature/**"\n', ""),
                encoding="utf-8",
            )

            # 2. Re-introduce bracketed [CA-XXX] code prefix into milestone_task.yml
            tpl_file = root / ".github" / "ISSUE_TEMPLATE" / "milestone_task.yml"
            tpl_file.write_text(
                tpl_file.read_text(encoding="utf-8").replace('title: ""', 'title: "[CA-XXX] "'),
                encoding="utf-8",
            )

            res = validate_repository(root)
            self.assertFalse(res["ok"])
            joined = "\n".join(res["errors"])
            self.assertIn(".github/workflows/ci.yml: missing 'feature/**' push branch filter", joined)
            self.assertIn("milestone_task.yml: default title must use human-readable English", joined)


if __name__ == "__main__":
    unittest.main()
