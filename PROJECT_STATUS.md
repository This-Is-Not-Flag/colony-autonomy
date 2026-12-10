# Project Status — Colony Autonomy

> **Authoritative Human-Readable Project Checkpoint**
> Maintained pursuant to [`AGENTS.md`](AGENTS.md) Section 4. Read alongside GitHub Issues and Pull Requests at the start of every session.

---

## 1. Current Checkpoint Summary

- **Current Milestone**: `CA-001` — *Project Foundation, Upstream Audit, Performance Architecture and Technical Feasibility*
- **Current Status**: `READY_FOR_REVIEW` *(All in-scope technical research, architecture, ADRs, schemas, tooling, tests, branch publications, GitHub Issue `#1`, Draft Pull Request `#2`, and live GitHub Actions CI runs are completed and `REMOTE_VERIFIED`, preserving original implementation commit `04c8199e922ad69205b428f1edbd105435b83ced`.)*
- **Active Branch**: `infra/ca-001-bootstrap` (published to `origin/infra/ca-001-bootstrap`, branched from `origin/develop` @ `770e51b94ffb3f4f9265042321a042028ab90346`; `origin/main` untouched)
- **GitHub Issue Reference**: [#1 — `[CA-001] Project Foundation, Upstream Audit, Performance Architecture and Technical Feasibility`](https://github.com/This-Is-Not-Flag/colony-autonomy/issues/1)
- **Pull Request Reference**: [Draft PR #2 — `[CA-001] Project Foundation, Upstream Audit, Performance Architecture and Technical Feasibility`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2) (`infra/ca-001-bootstrap` → `develop`)
- **Pinned Upstream Revision**: `https://github.com/samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` (`v2026.11.06`, [`upstream/port17.lock.json`](upstream/port17.lock.json))
- **Final Milestone Report**: [`docs/reports/CA-001.md`](docs/reports/CA-001.md)

---

## 2. Verified Capabilities (`REMOTE_VERIFIED`)

- **Upstream Port17 Source Audit**: All 186 tracked files of `samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` inspected directly (`MIT` license, RimWorld `1.7.4976`–`1.7.4998` Waylith engine, `.NET 10.0.12` CoreCLR `android-arm64`, Harmony `3.0`, `ModPrep` v14, Slang `2026.19`, Vulkan interposer, ASTC cache, `FrameRate`/`Sched`/`MemTrim`/`Perf`/`Agent`).
- **Legal & Clean-Room Audit**: Live RimWorld EULA (`https://rimworldgame.com/eula/`, April 7, 2022) and 36 Port17 third-party licenses verified; verbatim Ludeon disclaimer and clean-room scanner enforced.
- **AI & Game Integration Audit**: Audited `mushroomTW/RimAgent` (`d307366f`), `zorrobyte/rimagent` (`85cb050d` + `mod-steward`), `ilyvion/colony-manager-redux` (`a4dc8322`), and `paul-freeman/rimworld-freewill`; mapped verified RimWorld 1.7 C# APIs across all 28 required gameplay domains.
- **Remote VM Toolchain**: Verified Ubuntu `24.04.5 LTS` `x86_64`, Python `3.12.16`, `pytest 9.2.0`, `.NET SDK 10.0.115` & `8.0.134`, OpenJDK `21.0.13`, Gradle `8.8`, and Android SDK (`platforms/android-34..36`, `build-tools/33.0.2..35.0.0`).
- **Executable Validation Suite**: `tools/check_env.py`, `tools/scan_restricted.py`, `tools/validate_repo.py`, `tools/validate_benchmarks.py`, and full `tests/` unit suite (`13/13` passed, `0` failed, `0` skipped) executed with exit code `0`.
- **GitHub Publication & GitHub Actions CI (`REMOTE_VERIFIED`)**: Published `origin/develop` (`770e51b94ffb3f4f9265042321a042028ab90346`) and `origin/infra/ca-001-bootstrap` (preserving `04c8199e922ad69205b428f1edbd105435b83ced`), opened Issue `#1` and Draft PR `#2`, and verified live `Public Clean-Room CI` workflow execution on GitHub-hosted `ubuntu-24.04` runners ([run `48631169582`](https://github.com/This-Is-Not-Flag/colony-autonomy/actions/runs/48631169582) on `push` and [run `48631332117`](https://github.com/This-Is-Not-Flag/colony-autonomy/actions/runs/48631332117) on `pull_request`: `completed / success`).

---

## 3. Capabilities Requiring Local Workstation / Physical Hardware (`LOCAL_REQUIRED` / `NOT_TESTED`)

- **Local Port17 APK Build (`LOCAL_REQUIRED`)**: Requires owner's Windows 10/11 Git Bash + VS 2022 (for Slang generators) + NDK `r23b`/`r27c` + legally owned Steam RimWorld `1.7` (`RIMWORLD_DIR`) + Workshop `0Harmony.dll` (`2009463077`).
- **In-Game Mod Compilation & Verification (`LOCAL_REQUIRED`)**: Deferred by roadmap to `CA-002` / `CA-005`.
- **Physical ARM64 Android Baseline & Thermal Qualification (`NOT_TESTED` / `LOCAL_REQUIRED`)**: Deferred by roadmap to `CA-002`; zero physical-device metrics are claimed in `CA-001`.

---

## 4. Known Blockers

- **Active `CA-001` Blockers**: **None.** (`BLK-GH-PAT-01` / `BLK-GH-AUTH-01` was resolved via repository-scoped fine-grained PAT authentication on `GH_TOKEN`.)
- **Downstream Roadmap Prerequisites & Watch Items (`CA-002`+)**:
  1. **`BLK-HW-RIM17-01` (Expected Roadmap Gate for `CA-002`, Not a `CA-001` Blocker)**:
     - Proprietary RimWorld 1.7 assemblies and physical ARM64 Android hardware are absent in the remote environment by design (`CA-001` Section 4.3).
  2. **`BLK-GPU-MALI-01` (Tracked Upstream Hardware Risk for `CA-002`/`CA-012`)**:
     - Port17 Open Issue #1 documents a `mali_gralloc usage not permitted` Vulkan swapchain init crash on MediaTek Dimensity 9300+ (`Mali-G720`). Must check owner's target device SoC in `CA-002`.

---

## 5. Outstanding Reviews

- **Project Owner (`This-Is-Not-Flag`)**: Review [Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2), strategic profile catalog (`CA-G01`..`CA-G26`), and local `CA-002` workstation/device checklist.
- **External Architectural Coordinator (`ChatGPT`)**: Technical review of [Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2), ADRs (`ADR-0001`..`ADR-0005`), benchmark schema `v1.0.0`, and [`docs/reports/CA-001.md`](docs/reports/CA-001.md).

---

## 6. Next Permitted Action

1. **External Review Boundary (`CA-001`)**: Wait at the external review boundary for authorized review feedback or acceptance decision on [Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2) from `This-Is-Not-Flag` and `ChatGPT`. Address any authorized `CHANGES_REQUESTED` items on `infra/ca-001-bootstrap` if issued.
2. **Prohibited Actions**: Do **not** merge [Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2) into `develop` or `main`, do **not** self-mark `CA-001` as `ACCEPTED`, and do **not** start `CA-002` or `CA-004` until explicit post-review authorization is granted.
