# Contributing to Colony Autonomy

Thank you for your interest in **Colony Autonomy (CA)**. Because this project targets a resource-constrained mobile runtime (Android ARM64 / .NET 10 CoreCLR / Vulkan via Port17) alongside strict clean-room legal boundaries for RimWorld 1.7, all contributions follow an evidence-driven engineering workflow.

Before making changes, read [`AGENTS.md`](AGENTS.md), [`PROJECT_STATUS.md`](PROJECT_STATUS.md), and [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).

---

## 1. Clean-Room Legal and Security Rules

1. **Zero Proprietary Game Content**: Never commit, attach, or paste RimWorld binaries (`Assembly-CSharp.dll`, `Waylith.dll`, `Brutal.*.dll`), decompiled proprietary source code, game textures/audio, DLC files, or `.rws` save files.
2. **Zero Secrets or Keystores**: Never commit `*.keystore`, private keys, tokens, Steam credentials, or unredacted device logs containing device serial numbers or local filesystem usernames.
3. **License Compatibility**: Original code contributed to this repository is licensed under the [MIT License](LICENSE). Do not copy third-party GPL, AGPL, LGPL, or CC-BY-SA assets/code into MIT source modules.

---

## 2. Branching and Pull Request Workflow

- `main`: Reviewed, accepted milestone checkpoints only.
- `develop`: Integration branch for all milestone pull requests.
- Task/milestone branches: `<category>/ca-XXX-<short-slug>` branched off `develop` (for example, `infra/ca-001-bootstrap`, `perf/ca-003-tick-allocations`, `ai/ca-004-planning-core`).

Rules:
- Keep each pull request scoped to its authorized milestone (`CA-XXX`).
- Open milestone PRs against `develop` (never directly against `main` unless performing an owner-authorized release promotion).
- Do not force-push or rewrite published review history.
- Complete every section of [`.github/PULL_REQUEST_TEMPLATE.md`](.github/PULL_REQUEST_TEMPLATE.md), including exact verification commands, exit codes, and verification classification (`REMOTE_VERIFIED`, `LOCAL_VERIFIED`, `LOCAL_REQUIRED`, `NOT_TESTED`, `BLOCKED`, `NOT_APPLICABLE`).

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
