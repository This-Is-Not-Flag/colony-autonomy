# Contributing to Colony Autonomy

Thank you for your interest in **Colony Autonomy (CA)**. Because this project targets a resource-constrained mobile runtime (Android ARM64 / .NET 10 CoreCLR / Vulkan via Port17) alongside strict clean-room legal boundaries for RimWorld 1.7, all contributions follow an evidence-driven engineering workflow.

Before making changes, read [`AGENTS.md`](AGENTS.md), [`PROJECT_STATUS.md`](PROJECT_STATUS.md), and [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).

---

## 1. Clean-Room Legal and Security Rules

1. **Zero Proprietary Game Content**: Never commit, attach, or paste RimWorld binaries (`Assembly-CSharp.dll`, `Waylith.dll`, `Brutal.*.dll`), decompiled proprietary source code, game textures/audio, DLC files, or `.rws` save files.
2. **Zero Secrets or Keystores**: Never commit `*.keystore`, private keys, tokens, Steam credentials, or unredacted device logs containing device serial numbers or local filesystem usernames.
3. **License Compatibility**: Original code contributed to this repository is licensed under the [MIT License](LICENSE). Do not copy third-party GPL, AGPL, LGPL, or CC-BY-SA assets/code into MIT source modules.

---

## 2. Branching, Commit History, and Pull Request Conventions

### 2.1 Branch Naming
- `main`: Reviewed, accepted project checkpoints only.
- `develop`: Integration branch for all pull requests.
- Work branches: lowercase kebab-case `<category>/<descriptive-purpose>` branched off `develop` using one of the CI-monitored prefixes (`feature/`, `fix/`, `infra/`, `perf/`, `ai/`, `obs/`, `qa/`, `docs/`) — for example:
  - `infra/project-foundation`
  - `perf/android-performance-baseline`
  - `ai/lightweight-colony-planner`
  - `feature/autonomous-survival`
  - `feature/observer-goal-selection`
  - `fix/benchmark-validation`
- Do **not** use internal milestone codes (`CA-XXX`) in place of a descriptive branch slug (existing bootstrap branch `infra/ca-001-bootstrap` is preserved solely to avoid renaming an active published review branch).

### 2.2 Commit Messages and Pull Request / Issue Titles
- **Commit subjects**: Write short, imperative English subjects describing the concrete change and object (e.g., `Fix missing measurements passing performance gates`, `Add bounded colony decision scheduler`, `Document Android performance baseline`). Optional conventional prefixes such as `fix:` are allowed; avoid vague subjects (`update`, `changes`, `CA-001-R1`) or milestone-only subjects. Keep commits small and coherent, placing internal milestone references (`Refs: CA-001, #1`) in the commit body/footer.
- **PR and issue titles**: Use meaningful human-readable English titles (e.g., `Harden benchmark validation and repository safety checks`), keeping milestone codes (`CA-XXX`), labels, and commit links in the PR/issue body.
- **Review & history discipline**:
  - Keep each pull request scoped to its authorized task and targeted against `develop` (never directly against `main` unless performing an owner-authorized release promotion).
  - Never force-push, rewrite published commit messages, or delete/rename an active review branch.
  - Complete every section of [`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md), leading with what changed, why, verification commands/exit codes (`REMOTE_VERIFIED`, `LOCAL_VERIFIED`, `LOCAL_REQUIRED`, `NOT_TESTED`, `BLOCKED`, `NOT_APPLICABLE`), and remaining blockers.

---

## 3. Mandatory Pre-Push Local Checks

Run the full public-safe verification suite from the repository root (requires Python 3.11+ standard library; zero proprietary game files needed):

```bash
python3 tools/check_env.py --mode auto
python3 tools/scan_restricted.py --scan-git-history
python3 tools/validate_repo.py
python3 tools/validate_benchmarks.py
python3 -m unittest discover -s tests -v
```

All five commands must exit with code `0` before requesting review.

---

## 4. Performance and Gameplay Integrity Standards

- **Evidence before optimization**: Never label a game or port subsystem a "bottleneck" without profiling measurements. Substantial optimizations require baseline vs. post-change measurements under identical initial conditions, correctness validation, and a clean rollback toggle.
- **Legitimate mechanics only**: Autonomous AI logic must interact with RimWorld strictly through validated player-equivalent designations, bills, priorities, schedules, zones, and orders — never by spawning resources, bypassing prerequisites, or mutating simulation outcomes silently.
