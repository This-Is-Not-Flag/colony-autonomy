# Project Status — Colony Autonomy

> **Authoritative Human-Readable Project Checkpoint**
> Maintained pursuant to [`AGENTS.md`](AGENTS.md) Section 4. Read alongside GitHub Issues and Pull Requests at the start of every session.

---

## 1. Current Checkpoint Summary

- **Current Milestone**: `CA-001` — *Project Foundation, Upstream Audit, Performance Architecture and Technical Feasibility*
- **Active Review Cycle**: `CA-001-R2`
- **Previous Status**: `CHANGES_REQUESTED`
- **Current Status**: `READY_FOR_REVIEW` *(All three focused `CA-001-R2` foundation re-review requirements — human-readable Git naming & CI branch-filter alignment, independent staged index blob / conflict-stage / traversal / shallow-clone scanning, and full paired benchmark comparability with provisional threshold vs. physical qualification separation — are resolved on `infra/ca-001-bootstrap`, preserving original implementation commit `04c8199e922ad69205b428f1edbd105435b83ced`.)*
- **Active Branch**: `infra/ca-001-bootstrap` (published to `origin/infra/ca-001-bootstrap`, branched from `origin/develop` @ `770e51b94ffb3f4f9265042321a042028ab90346`; preserved per review rule while subsequent branches follow `<category>/<descriptive-purpose>`)
- **GitHub Issue Reference**: [#1 — *Establish project foundation, Port17 audit, performance architecture, and safety tooling*](https://github.com/This-Is-Not-Flag/colony-autonomy/issues/1)
- **Pull Request Reference**: [Draft PR #2 — *Establish project foundation, Port17 audit, benchmark schema, and safety tooling*](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2) (`infra/ca-001-bootstrap` → `develop`)
- **Latest Coordinator Review Reference**: `CA-001-R2` (`CHANGES_REQUESTED` on commit `fefc789e67de4452a814207f7bb0b2532f6bde3a` — [PR #2 comment `7600792783`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2#issuecomment-7600792783), incorporating owner-authorized Git naming rules from [PR #2 comment `7600665395`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2#issuecomment-7600665395))
- **Owner Authorization / Acceptance Reference**: `PENDING` *(Owner authorized execution of `CA-001-R2` focused re-review corrections; milestone `ACCEPTED` decision awaits external re-review.)*
- **Pinned Upstream Revision**: `https://github.com/samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` (`v2026.11.06`, [`upstream/port17.lock.json`](upstream/port17.lock.json))
- **Final Milestone Report**: [`docs/reports/CA-001.md`](docs/reports/CA-001.md)

---

## 2. Verified Capabilities (`REMOTE_VERIFIED`)

- **Upstream Port17 Source Audit (`[SOURCE-INSPECTED]`)**: All 186 tracked files of `samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` inspected directly (`MIT` license, RimWorld `1.7.4976`–`1.7.4998` Waylith engine, `.NET 10.0.12` CoreCLR `android-arm64`, Harmony `3.0`, `ModPrep` v14 IL rewriter, Slang `2026.19`, Vulkan interposer, ASTC cache, `FrameRate`/`Sched`/`MemTrim`/`Perf`/`Agent`).
- **EULA & Third-Party License Engineering Audit**: Live RimWorld EULA (`https://rimworldgame.com/eula/`, April 7, 2022) and 36 Port17 third-party licenses audited as an evidence-based engineering policy; verbatim Ludeon disclaimer and clean-room tracked-source UTF-8 text-only policy enforced.
- **AI & Game Integration Audit (`[SOURCE-INSPECTED]`)**: Audited `mushroomTW/RimAgent` (`d307366f`), `zorrobyte/rimagent` (`85cb050d` + `mod-steward`), `ilyvion/colony-manager-redux` (`a4dc8322`), and `paul-freeman/rimworld-freewill`; mapped RimWorld 1.7 C# APIs across all 28 required gameplay domains (`LOCAL_REQUIRED` runtime verification in `CA-002`/`CA-005`).
- **Remote VM Toolchain**: Verified Ubuntu `24.04.5 LTS` `x86_64`, Python `3.12.16`, `pytest 9.2.0`, `.NET SDK 10.0.115` & `8.0.134`, OpenJDK `21.0.13`, Gradle `8.8`, and Android SDK (`platforms/android-34..36`, `build-tools/33.0.2..35.0.0`).
- **Hardened Executable Validation & Regression Suite (`CA-001-R1` / `CA-001-R2`)**: [`tools/check_env.py`](tools/check_env.py), fail-closed staged-blob/conflict-stage/traversal/shallow-clone/history [`tools/scan_restricted.py`](tools/scan_restricted.py), lifecycle- and Git-naming/CI-alignment-aware [`tools/validate_repo.py`](tools/validate_repo.py), strict RFC 8259 + full device/graphics/runtime comparability + provisional-vs-physical qualification separated [`tools/validate_benchmarks.py`](tools/validate_benchmarks.py) ([`schemas/benchmark-report.schema.json`](schemas/benchmark-report.schema.json) `v1.1.0`), and full `tests/` regression suite (`26/26` passed, `0` failed, `0` skipped) executed with exit code `0`.
- **GitHub Publication & GitHub Actions CI (`REMOTE_VERIFIED`)**: Published `origin/develop` (`770e51b94ffb3f4f9265042321a042028ab90346`) and `origin/infra/ca-001-bootstrap`, opened [Issue #1](https://github.com/This-Is-Not-Flag/colony-autonomy/issues/1) and [Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2), and verified live `Public Clean-Room CI` workflow execution on GitHub-hosted `ubuntu-24.04` runners ([Actions workflow runs](https://github.com/This-Is-Not-Flag/colony-autonomy/actions/workflows/ci.yml)).

---

## 3. Capabilities Requiring Local Workstation / Physical Hardware (`LOCAL_REQUIRED` / `NOT_TESTED`)

- **Local Port17 APK Build (`LOCAL_REQUIRED`)**: Requires owner's Windows 10/11 Git Bash + VS 2022 (for Slang generators) + NDK `r23b`/`r27c` + legally owned Steam RimWorld `1.7` (`RIMWORLD_DIR`) + Workshop `0Harmony.dll` (`2009463077`).
- **In-Game Mod Compilation, `ModPrep` v14 Loading & Save Round-Trip Verification (`NOT_TESTED` / `LOCAL_REQUIRED`)**: Deferred by roadmap to `CA-002` / `CA-005`.
- **Physical ARM64 Android Baseline, Vulkan Frame-Timing Source Validation (`PortMobile.Perf` vs. `gfxinfo`), & Thermal Qualification (`NOT_TESTED` / `LOCAL_REQUIRED`)**: Deferred by roadmap to `CA-002`; zero physical-device metrics are claimed in `CA-001`.

---

## 4. Known Blockers

- **Active `CA-001` Blockers**: **None.**
- **Downstream Roadmap Prerequisites & Watch Items (`CA-002`+)**:
  1. **`BLK-HW-RIM17-01` (Expected Roadmap Gate for `CA-002`, Not a `CA-001` Blocker)**:
     - Proprietary RimWorld 1.7 assemblies and physical ARM64 Android hardware are absent in the remote environment by design (`CA-001` Section 4.3).
  2. **`BLK-GPU-MALI-01` (Tracked Upstream Hardware Risk for `CA-002`/`CA-012`)**:
     - Port17 Open Issue #1 documents a `mali_gralloc usage not permitted` Vulkan swapchain init crash on MediaTek Dimensity 9300+ (`Mali-G720`). Must check owner's target device SoC in `CA-002`.

---

## 5. Outstanding Reviews

- **External Architectural Coordinator (`ChatGPT`)**: Re-review of `CA-001-R2` focused foundation corrections and resolution matrix on [Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2), benchmark schema `v1.1.0`, ADRs (`ADR-0001`..`ADR-0005`), and [`docs/reports/CA-001.md`](docs/reports/CA-001.md).
- **Project Owner (`This-Is-Not-Flag`)**: Final `CA-001` acceptance decision following `CA-001-R2` coordinator re-review, plus confirmation of local `CA-002` workstation/device parameters.

---

## 6. Next Permitted Action

1. **External Re-Review Boundary (`CA-001-R2`)**: Wait at the external re-review boundary for authorized review feedback or acceptance decision on [Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2) from `ChatGPT` and `This-Is-Not-Flag`.
2. **Prohibited Actions**: Do **not** merge [Draft PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2) into `develop` or `main`, do **not** self-mark `CA-001` as `ACCEPTED`, do **not** force-push, and do **not** start `CA-002` or `CA-004` until explicit post-review owner authorization is granted.
