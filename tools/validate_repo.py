#!/usr/bin/env python3
"""Validate Colony Autonomy repository structure, governance, lifecycle transitions, licenses, profiles, ADRs, and links.

Note on Lifecycle Validation (CA-001-R1 / R1-04):
- ``validate_project_status_lifecycle`` verifies structural milestone lifecycle transitions
  (``Previous Status`` -> ``Current Status``) and required review/owner decision references in
  ``PROJECT_STATUS.md`` (supporting ``READY_FOR_REVIEW``, ``CHANGES_REQUESTED``, and legitimate
  owner-authorized ``ACCEPTED`` / ``CLOSED`` states while rejecting invalid transitions or
  unreferenced acceptances).
- Static Markdown validation checks metadata completeness and transition rules; it does NOT
  cryptographically authenticate actor identity.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import sys
from typing import Any
from urllib.parse import unquote

REPO_ROOT = Path(__file__).resolve().parent.parent

LUDEON_VERBATIM_DISCLAIMER = (
    "Portions of the materials used to create this content/mod are trademarks and/or copyrighted works "
    "of Ludeon Studios Inc. All rights reserved by Ludeon. This content/mod is not official and is not "
    "endorsed by Ludeon."
)

REQUIRED_FILES = (
    "AGENTS.md",
    "README.md",
    "LICENSE",
    "THIRD_PARTY_NOTICES.md",
    "CONTRIBUTING.md",
    "SECURITY.md",
    "ROADMAP.md",
    "PROJECT_STATUS.md",
    ".gitignore",
    ".editorconfig",
    ".gitattributes",
    ".github/PULL_REQUEST_TEMPLATE.md",
    ".github/ISSUE_TEMPLATE/config.yml",
    ".github/ISSUE_TEMPLATE/milestone_task.yml",
    ".github/ISSUE_TEMPLATE/performance_regression.yml",
    ".github/ISSUE_TEMPLATE/bug_report.yml",
    ".github/workflows/ci.yml",
    "upstream/port17.lock.json",
    "schemas/benchmark-report.schema.json",
    "docs/research/PORT17_AUDIT.md",
    "docs/research/AI_INTEGRATION_AUDIT.md",
    "docs/research/LICENSE_AND_DISTRIBUTION.md",
    "docs/research/ENVIRONMENT_CAPABILITIES.md",
    "docs/architecture/SYSTEM_ARCHITECTURE.md",
    "docs/architecture/REMOTE_LOCAL_WORKFLOW.md",
    "docs/architecture/DEVICE_LAB_SPECIFICATION.md",
    "docs/performance/BENCHMARK_PROTOCOL.md",
    "docs/performance/OPTIMIZATION_BACKLOG.md",
    "docs/objectives/STRATEGIC_PROFILE_CATALOG.md",
    "docs/objectives/TERMINAL_OBJECTIVES.md",
    "docs/decisions/README.md",
    "docs/reports/CA-001.md",
    "tools/check_env.py",
    "tools/scan_restricted.py",
    "tools/validate_repo.py",
    "tools/validate_benchmarks.py",
    "tools/schema_validator.py",
)

LIFECYCLE_STATUSES = (
    "PLANNED",
    "IN_PROGRESS",
    "BLOCKED",
    "READY_FOR_REVIEW",
    "CHANGES_REQUESTED",
    "ACCEPTED",
    "CLOSED",
)

ALLOWED_LIFECYCLE_TRANSITIONS: dict[str, frozenset[str]] = {
    "NONE": frozenset({"PLANNED", "IN_PROGRESS"}),
    "PLANNED": frozenset({"IN_PROGRESS", "BLOCKED"}),
    "IN_PROGRESS": frozenset({"BLOCKED", "READY_FOR_REVIEW"}),
    "BLOCKED": frozenset({"IN_PROGRESS", "READY_FOR_REVIEW"}),
    "READY_FOR_REVIEW": frozenset({"CHANGES_REQUESTED", "ACCEPTED", "BLOCKED"}),
    "CHANGES_REQUESTED": frozenset({"IN_PROGRESS", "READY_FOR_REVIEW", "BLOCKED"}),
    "ACCEPTED": frozenset({"CLOSED", "CHANGES_REQUESTED"}),
    "CLOSED": frozenset(),
}

VERIFICATION_STATUSES = (
    "REMOTE_VERIFIED",
    "LOCAL_VERIFIED",
    "LOCAL_REQUIRED",
    "NOT_TESTED",
    "BLOCKED",
    "NOT_APPLICABLE",
)

DOCUMENTED_BRANCH_CATEGORIES = (
    "feature",
    "fix",
    "infra",
    "perf",
    "ai",
    "obs",
    "qa",
    "docs",
)

ADR_REQUIRED_HEADINGS = (
    "## Decision",
    "## Context",
    "## Alternatives",
    "## Evidence",
    "## Consequences",
    "## Risks",
    "## Reversibility",
)

MARKDOWN_LINK_RE = re.compile(r"!?\[[^\]]*\]\(([^)]+)\)")
FENCED_CODE_RE = re.compile(r"```.*?```", re.DOTALL)
CHECKPOINT_BULLET_RE = re.compile(r"^-\s+\*\*(?P<label>[^*]+)\*\*:\s*(?P<value>.+?)\s*$")
GITHUB_PR_URL_RE = re.compile(r"https://github\.com/This-Is-Not-Flag/colony-autonomy/pull/[0-9]+")
GITHUB_REPO_URL_RE = re.compile(
    r"https://github\.com/This-Is-Not-Flag/colony-autonomy/(?:pull|issues|commit)/[0-9a-fA-F#\-_]+"
)
REVIEW_ID_RE = re.compile(r"\bCA-[0-9]{3}(?:-R[0-9]+)?\b")
HEX40_RE = re.compile(r"\b[0-9a-f]{40}\b")


def _strip_code_fences(md_text: str) -> str:
    return FENCED_CODE_RE.sub("", md_text)


def _check_markdown_links(root: Path) -> tuple[int, list[str]]:
    errors: list[str] = []
    checked = 0
    for md_file in sorted(root.rglob("*.md")):
        if ".git" in md_file.parts:
            continue
        cleaned = _strip_code_fences(md_file.read_text(encoding="utf-8"))
        for match in MARKDOWN_LINK_RE.finditer(cleaned):
            raw_target = match.group(1).strip()
            if not raw_target:
                continue
            target = raw_target.split()[0]
            if target.startswith(("http://", "https://", "mailto:", "steam://", "#")):
                continue
            path_part = unquote(target.split("#", 1)[0])
            if not path_part:
                continue
            checked += 1
            resolved = (md_file.parent / path_part).resolve()
            if not resolved.exists():
                rel_src = md_file.relative_to(root).as_posix()
                errors.append(f"{rel_src}: broken relative link '{raw_target}'")
    return checked, errors


def validate_project_status_lifecycle(ps_text: str) -> tuple[dict[str, Any], list[str]]:
    """Validate structured milestone lifecycle transition and decision metadata in PROJECT_STATUS.md."""
    errors: list[str] = []
    fields: dict[str, list[str]] = {}
    for line in _strip_code_fences(ps_text).splitlines():
        m = CHECKPOINT_BULLET_RE.match(line.strip())
        if m:
            label = m.group("label").strip()
            fields.setdefault(label, []).append(m.group("value").strip())

    required_checkpoint_bullets = (
        "Current Milestone",
        "Current Status",
        "Previous Status",
        "Active Branch",
        "Pull Request Reference",
        "Latest Coordinator Review Reference",
        "Owner Authorization / Acceptance Reference",
    )
    for label in required_checkpoint_bullets:
        if label not in fields:
            errors.append(f"PROJECT_STATUS.md: missing required checkpoint field '{label}'.")
        elif len(fields[label]) > 1:
            errors.append(f"PROJECT_STATUS.md: duplicate checkpoint field '{label}' ({len(fields[label])} entries).")

    for section_label in (
        "Verified Capabilities",
        "Known Blockers",
        "Outstanding Reviews",
        "Next Permitted Action",
    ):
        if section_label.lower() not in ps_text.lower():
            errors.append(f"PROJECT_STATUS.md: missing required checkpoint section '{section_label}'.")

    def _extract_token(label: str) -> str | None:
        vals = fields.get(label)
        if not vals or len(vals) != 1:
            return None
        m_tok = re.match(r"^`([A-Z_]+)`", vals[0])
        return m_tok.group(1) if m_tok else None

    curr_status = _extract_token("Current Status")
    prev_status = _extract_token("Previous Status")

    if "Current Status" in fields and len(fields["Current Status"]) == 1:
        if curr_status not in LIFECYCLE_STATUSES:
            errors.append(
                f"PROJECT_STATUS.md: Current Status must start with a valid backticked status in {LIFECYCLE_STATUSES}."
            )

    valid_prev_statuses = ("NONE", *LIFECYCLE_STATUSES)
    if "Previous Status" in fields and len(fields["Previous Status"]) == 1:
        if prev_status not in valid_prev_statuses:
            errors.append(
                f"PROJECT_STATUS.md: Previous Status must start with `NONE` or a valid status in {LIFECYCLE_STATUSES}."
            )

    if curr_status in LIFECYCLE_STATUSES and prev_status in valid_prev_statuses:
        allowed_next = ALLOWED_LIFECYCLE_TRANSITIONS.get(prev_status, frozenset())
        if curr_status not in allowed_next:
            errors.append(
                f"PROJECT_STATUS.md: invalid lifecycle transition `{prev_status}` -> `{curr_status}` "
                f"(allowed from `{prev_status}`: {sorted(allowed_next)})."
            )

        pr_ref = fields.get("Pull Request Reference", [""])[0]
        coord_ref = fields.get("Latest Coordinator Review Reference", [""])[0]
        owner_ref = fields.get("Owner Authorization / Acceptance Reference", [""])[0]

        if curr_status in ("READY_FOR_REVIEW", "CHANGES_REQUESTED", "ACCEPTED", "CLOSED"):
            if not GITHUB_PR_URL_RE.search(pr_ref):
                errors.append(
                    f"PROJECT_STATUS.md: status `{curr_status}` requires a concrete GitHub Pull Request URL in 'Pull Request Reference'."
                )

        if curr_status == "CHANGES_REQUESTED" or prev_status == "CHANGES_REQUESTED":
            if (
                not REVIEW_ID_RE.search(coord_ref)
                or not HEX40_RE.search(coord_ref)
                or not GITHUB_REPO_URL_RE.search(coord_ref)
            ):
                errors.append(
                    "PROJECT_STATUS.md: `CHANGES_REQUESTED` lifecycle history requires 'Latest Coordinator Review Reference' "
                    "to record Review ID (CA-XXX-Rn), reviewed 40-hex commit SHA, and GitHub review comment URL."
                )

        if curr_status in ("ACCEPTED", "CLOSED"):
            if (
                not REVIEW_ID_RE.search(coord_ref)
                or not HEX40_RE.search(coord_ref)
                or not GITHUB_REPO_URL_RE.search(coord_ref)
            ):
                errors.append(
                    f"PROJECT_STATUS.md: status `{curr_status}` requires 'Latest Coordinator Review Reference' "
                    "with Review ID, reviewed 40-hex commit SHA, and GitHub review URL."
                )
            if (
                owner_ref.startswith(("`PENDING`", "PENDING", "`NONE`", "NONE"))
                or not HEX40_RE.search(owner_ref)
                or not GITHUB_REPO_URL_RE.search(owner_ref)
            ):
                errors.append(
                    f"PROJECT_STATUS.md: status `{curr_status}` requires an explicit 'Owner Authorization / Acceptance Reference' "
                    "recording the accepted 40-hex commit SHA and GitHub decision URL (not PENDING/NONE)."
                )

    info = {
        "current_status": curr_status,
        "previous_status": prev_status,
    }
    return info, errors


def validate_repository(root: Path = REPO_ROOT) -> dict[str, Any]:
    root = root.resolve()
    errors: list[str] = []

    # 1. Required files check
    for rel in REQUIRED_FILES:
        fpath = root / rel
        if not fpath.is_file():
            errors.append(f"Missing required deliverable file: {rel}")
        elif fpath.stat().st_size == 0:
            errors.append(f"Required deliverable file is empty: {rel}")

    # 2. License & verbatim Ludeon EULA disclaimer check
    license_file = root / "LICENSE"
    if license_file.is_file():
        lic_text = license_file.read_text(encoding="utf-8")
        if "MIT License" not in lic_text or "Permission is hereby granted, free of charge" not in lic_text:
            errors.append("LICENSE must contain full MIT License text.")

    for notice_target in ("README.md", "THIRD_PARTY_NOTICES.md"):
        nt_path = root / notice_target
        if nt_path.is_file():
            nt_text = nt_path.read_text(encoding="utf-8")
            if LUDEON_VERBATIM_DISCLAIMER not in nt_text:
                errors.append(f"{notice_target} is missing the verbatim Ludeon Studios EULA disclaimer.")

    # 3. Upstream lockfile check
    lock_path = root / "upstream" / "port17.lock.json"
    if lock_path.is_file():
        try:
            lock = json.loads(lock_path.read_text(encoding="utf-8"))
            if lock.get("upstream_url") != "https://github.com/samilry/rimworld-android-port":
                errors.append("upstream/port17.lock.json: unexpected upstream_url.")
            sha = lock.get("pinned_commit_sha", "")
            if not re.fullmatch(r"[0-9a-f]{40}", sha):
                errors.append("upstream/port17.lock.json: pinned_commit_sha must be a 40-hex commit SHA.")
            if lock.get("spdx_license") != "MIT":
                errors.append("upstream/port17.lock.json: spdx_license must be 'MIT'.")
            hashes = lock.get("verified_file_sha256", {})
            if not isinstance(hashes, dict) or len(hashes) < 5:
                errors.append("upstream/port17.lock.json: verified_file_sha256 must record audited file digests.")
            else:
                for fname, digest in hashes.items():
                    if not re.fullmatch(r"[0-9a-f]{64}", str(digest)):
                        errors.append(f"upstream/port17.lock.json: invalid SHA-256 digest for {fname}.")
        except json.JSONDecodeError as exc:
            errors.append(f"upstream/port17.lock.json: invalid JSON ({exc}).")

    # 4. Strategic Profile Catalog completeness (CA-G01 through CA-G26)
    catalog_path = root / "docs" / "objectives" / "STRATEGIC_PROFILE_CATALOG.md"
    expected_profiles = [f"CA-G{i:02d}" for i in range(1, 27)]
    found_profiles: list[str] = []
    if catalog_path.is_file():
        cat_text = catalog_path.read_text(encoding="utf-8")
        for pid in expected_profiles:
            if re.search(rf"^###+\s+`?{pid}`?\b", cat_text, flags=re.MULTILINE):
                found_profiles.append(pid)
            else:
                errors.append(f"STRATEGIC_PROFILE_CATALOG.md: missing dedicated section heading for {pid}.")

    # 5. Roadmap completeness (CA-001 through CA-014)
    roadmap_path = root / "ROADMAP.md"
    expected_milestones = [f"CA-{i:03d}" for i in range(1, 15)]
    if roadmap_path.is_file():
        rm_text = roadmap_path.read_text(encoding="utf-8")
        for mid in expected_milestones:
            if mid not in rm_text:
                errors.append(f"ROADMAP.md: missing milestone {mid}.")

    # 6. AGENTS.md, CONTRIBUTING.md, CI branch filters & issue template naming alignment check
    agents_path = root / "AGENTS.md"
    if agents_path.is_file():
        ag_text = agents_path.read_text(encoding="utf-8")
        for st in LIFECYCLE_STATUSES:
            if f"`{st}`" not in ag_text:
                errors.append(f"AGENTS.md: missing lifecycle status `{st}`.")
        for vs in VERIFICATION_STATUSES:
            if f"`{vs}`" not in ag_text:
                errors.append(f"AGENTS.md: missing verification status `{vs}`.")
        if "GitHub Reviewer Synchronization" not in ag_text:
            errors.append("AGENTS.md: missing Mandatory GitHub Reviewer Synchronization section.")
        if "Human-Readable Git" not in ag_text:
            errors.append("AGENTS.md: missing Human-Readable Git naming conventions section.")
        for cat in DOCUMENTED_BRANCH_CATEGORIES:
            if f"`{cat}/" not in ag_text:
                errors.append(f"AGENTS.md: missing documented branch category `{cat}/`.")

    contrib_path = root / "CONTRIBUTING.md"
    if contrib_path.is_file():
        contrib_text = contrib_path.read_text(encoding="utf-8")
        for cat in DOCUMENTED_BRANCH_CATEGORIES:
            if f"`{cat}/" not in contrib_text:
                errors.append(f"CONTRIBUTING.md: missing documented branch category `{cat}/`.")

    ci_path = root / ".github" / "workflows" / "ci.yml"
    if ci_path.is_file():
        ci_text = ci_path.read_text(encoding="utf-8")
        for base_branch in ("main", "develop"):
            if not re.search(rf"^\s*-\s*[\"']?{base_branch}[\"']?\s*$", ci_text, flags=re.MULTILINE):
                errors.append(f".github/workflows/ci.yml: missing '{base_branch}' in branch filters.")
        for cat in DOCUMENTED_BRANCH_CATEGORIES:
            if not re.search(rf"^\s*-\s*[\"']?{cat}/\*\*[\"']?\s*$", ci_text, flags=re.MULTILINE):
                errors.append(
                    f".github/workflows/ci.yml: missing '{cat}/**' push branch filter aligned with documented categories."
                )

    issue_tpl_dir = root / ".github" / "ISSUE_TEMPLATE"
    if issue_tpl_dir.is_dir():
        for tpl_file in sorted(issue_tpl_dir.glob("*.yml")):
            if tpl_file.name == "config.yml":
                continue
            tpl_text = tpl_file.read_text(encoding="utf-8")
            if re.search(r"^\s*title:\s*[\"']\s*\[[^\]]+\]", tpl_text, flags=re.MULTILINE):
                errors.append(
                    f".github/ISSUE_TEMPLATE/{tpl_file.name}: default title must use human-readable English, not bracketed code prefixes."
                )

    # 7. PROJECT_STATUS.md lifecycle & decision reference validation
    lifecycle_info: dict[str, Any] = {}
    status_path = root / "PROJECT_STATUS.md"
    if status_path.is_file():
        ps_text = status_path.read_text(encoding="utf-8")
        lifecycle_info, lc_errors = validate_project_status_lifecycle(ps_text)
        errors.extend(lc_errors)

    # 8. ADR completeness check
    decisions_dir = root / "docs" / "decisions"
    adr_files = sorted(decisions_dir.glob("ADR-*.md")) if decisions_dir.is_dir() else []
    if len(adr_files) < 3:
        errors.append("docs/decisions/: expected at least 3 Architectural Decision Records (ADR-*.md).")
    for adr in adr_files:
        adr_text = adr.read_text(encoding="utf-8")
        for heading_prefix in ADR_REQUIRED_HEADINGS:
            if not any(line.startswith(heading_prefix) for line in adr_text.splitlines()):
                errors.append(
                    f"{adr.relative_to(root).as_posix()}: missing required ADR section '{heading_prefix}'."
                )

    # 9. Internal relative markdown link check
    links_checked, link_errors = _check_markdown_links(root)
    errors.extend(link_errors)

    return {
        "ok": len(errors) == 0,
        "required_files_checked": len(REQUIRED_FILES),
        "strategic_profiles_verified": len(found_profiles),
        "adr_count": len(adr_files),
        "markdown_links_checked": links_checked,
        "lifecycle": lifecycle_info,
        "error_count": len(errors),
        "errors": errors,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Colony Autonomy repository structure and deliverables.")
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="Repository root directory.")
    parser.add_argument("--json", action="store_true", help="Emit deterministic JSON output.")
    args = parser.parse_args(argv)

    result = validate_repository(args.root)
    if args.json:
        print(json.dumps(result, indent=2, sort_keys=True))
    else:
        status = "PASS" if result["ok"] else "FAIL"
        print(
            f"[validate_repo] {status} — {result['required_files_checked']} required files, "
            f"{result['strategic_profiles_verified']}/26 strategic profiles, "
            f"{result['adr_count']} ADRs, {result['markdown_links_checked']} internal links verified"
        )
        for err in result["errors"]:
            print(f"  ERROR: {err}")

    return 0 if result["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
