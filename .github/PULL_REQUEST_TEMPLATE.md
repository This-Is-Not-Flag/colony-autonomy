## Milestone and Summary

- **Milestone ID**: `CA-XXX`
- **Issue Reference**: Closes #... (or Relates to #...)
- **Target Branch**: `develop`
- **Active Role(s)**: `CA-ARCH` / `CA-PERF` / `CA-AI` / `CA-OBS` / `CA-QA` / `CA-DEVICE`

### Summary of Changes

- 

---

## Verification Evidence

Record exact commands executed, exit codes, and verification classifications (`REMOTE_VERIFIED`, `LOCAL_VERIFIED`, `LOCAL_REQUIRED`, `NOT_TESTED`, `BLOCKED`, `NOT_APPLICABLE`). Never mark skipped or mocked checks as physical Android verification.

| Check / Capability | Command Executed | Exit Code | Classification | Notes |
| :--- | :--- | :--- | :--- | :--- |
| Environment capability check | `python3 tools/check_env.py --mode auto` | | | |
| Restricted artifact & secret scan | `python3 tools/scan_restricted.py --scan-git-history` | | | |
| Repository & governance validation | `python3 tools/validate_repo.py` | | | |
| Benchmark schema & fixtures | `python3 tools/validate_benchmarks.py` | | | |
| Automated test suite | `python3 -m unittest discover -s tests -v` | | | |
| Physical Android / Game test | | | `LOCAL_REQUIRED` / `LOCAL_VERIFIED` | |

---

## Clean-Room, Security, and Gameplay Integrity Checklist

- [ ] Read [`AGENTS.md`](../AGENTS.md) and [`PROJECT_STATUS.md`](../PROJECT_STATUS.md) and completed the 10-step GitHub synchronization check.
- [ ] Zero proprietary RimWorld assemblies, executables, decompiled sources, assets, audio, DLC content, or `.rws` saves are included.
- [ ] Zero signing keystores, private keys, tokens, credentials, or unredacted personal/device logs are included.
- [ ] Ludeon Studios EULA disclaimer and third-party notices remain intact.
- [ ] Gameplay integrity preserved (no hidden cheats, resource spawning, instant completion, or unpermitted irreversible endgame triggers).
- [ ] Milestone status is NOT self-marked `ACCEPTED` and PR is NOT auto-merged.

---

## Unresolved Limitations, Blockers, and Required Owner Input

- **Open Blockers**:
- **Unverified Assumptions / `LOCAL_REQUIRED` Items**:
- **Required Owner Input**:
