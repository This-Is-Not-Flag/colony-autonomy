# Project Status — Colony Autonomy

> **Authoritative Human-Readable Project Checkpoint**
> Maintained pursuant to [`AGENTS.md`](AGENTS.md) Section 4. Read alongside GitHub Issues and Pull Requests at the start of every session.

---

## 1. Current Checkpoint Summary

- **Current Milestone**: `CA-001` — *Project Foundation, Upstream Audit, Performance Architecture and Technical Feasibility*
- **Current Status**: `BLOCKED` *(All in-scope technical research, architecture, ADRs, schemas, tooling, tests, and local Git branch commits are completed and `REMOTE_VERIFIED`, preserving implementation commit `04c8199e922ad69205b428f1edbd105435b83ced`; publication to GitHub is blocked on fine-grained PAT write scopes `BLK-GH-PAT-01` described below.)*
- **Active Branch**: `infra/ca-001-bootstrap` (branched from `develop` @ `770e51b94ffb3f4f9265042321a042028ab90346`)
- **Pull Request Reference**: Pending PAT write permissions (target: Draft PR `infra/ca-001-bootstrap` → `develop` on `https://github.com/This-Is-Not-Flag/colony-autonomy`)
- **Pinned Upstream Revision**: `https://github.com/samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` (`v2026.11.06`, [`upstream/port17.lock.json`](upstream/port17.lock.json))
- **Final Milestone Report**: [`docs/reports/CA-001.md`](docs/reports/CA-001.md)

---

## 2. Verified Capabilities (`REMOTE_VERIFIED`)

- **Upstream Port17 Source Audit**: All 186 tracked files of `samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` inspected directly (`MIT` license, RimWorld `1.7.4976`–`1.7.4998` Waylith engine, `.NET 10.0.12` CoreCLR `android-arm64`, Harmony `3.0`, `ModPrep` v14, Slang `2026.19`, Vulkan interposer, ASTC cache, `FrameRate`/`Sched`/`MemTrim`/`Perf`/`Agent`).
- **Legal & Clean-Room Audit**: Live RimWorld EULA (`https://rimworldgame.com/eula/`, April 7, 2022) and 36 Port17 third-party licenses verified; verbatim Ludeon disclaimer and clean-room scanner enforced.
- **AI & Game Integration Audit**: Audited `mushroomTW/RimAgent` (`d307366f`), `zorrobyte/rimagent` (`85cb050d` + `mod-steward`), `ilyvion/colony-manager-redux` (`a4dc8322`), and `paul-freeman/rimworld-freewill`; mapped verified RimWorld 1.7 C# APIs across all 28 required gameplay domains.
- **Remote VM Toolchain**: Verified Ubuntu `24.04.5 LTS` `x86_64`, Python `3.12.16`, `pytest 9.2.0`, `.NET SDK 10.0.115` & `8.0.134`, OpenJDK `21.0.13`, Gradle `8.8`, and Android SDK (`platforms/android-34..36`, `build-tools/33.0.2..35.0.0`).
- **Executable Validation Suite**: `tools/check_env.py`, `tools/scan_restricted.py`, `tools/validate_repo.py`, `tools/validate_benchmarks.py`, and full `tests/` unit suite executed with exit code `0`.

---

## 3. Capabilities Requiring Local Workstation / Physical Hardware (`LOCAL_REQUIRED` / `NOT_TESTED`)

- **Local Port17 APK Build (`LOCAL_REQUIRED`)**: Requires owner's Windows 10/11 Git Bash + VS 2022 (for Slang generators) + NDK `r23b`/`r27c` + legally owned Steam RimWorld `1.7` (`RIMWORLD_DIR`) + Workshop `0Harmony.dll` (`2009463077`).
- **In-Game Mod Compilation & Verification (`LOCAL_REQUIRED`)**: Deferred by roadmap to `CA-002` / `CA-005`.
- **Physical ARM64 Android Baseline & Thermal Qualification (`NOT_TESTED` / `LOCAL_REQUIRED`)**: Deferred by roadmap to `CA-002`; zero physical-device metrics are claimed in `CA-001`.
- **GitHub Actions Remote Workflow Run (`NOT_TESTED`)**: `.github/workflows/ci.yml` commands verified locally in Ubuntu 24.04 VM; remote GitHub runner execution awaits branch push.

---

## 4. Known Blockers

1. **`BLK-GH-PAT-01` (Active — Fine-Grained PAT Missing Repository Write Scopes & Network Secret Configuration)**:
   - Authenticated `GET` requests to `https://api.github.com/repos/This-Is-Not-Flag/colony-autonomy` (`/issues`, `/pulls`, `/actions/runs`, `/branches`) succeed (`HTTP 200`, proxy substitution verified on `api.github.com`), **but** all write operations fail:
     - `POST /git/refs` & `POST /git/blobs` → `HTTP 403 Resource not accessible by personal access token` (requires fine-grained repository permissions **`Contents: Read and write`** and **`Workflows: Read and write`** for `.github/workflows/ci.yml`).
     - `POST /issues` → `HTTP 403 Resource not accessible by personal access token` (requires **`Issues: Read and write`**).
     - `POST /pulls` → `HTTP 403 Resource not accessible by personal access token` (requires **`Pull requests: Read and write`**).
     - `git push` over Smart HTTP to `https://github.com/This-Is-Not-Flag/colony-autonomy.git` → `HTTP 401` because `github.com` is not yet included alongside `api.github.com` in the Network Secret's `allowed-hosts`, and the secret's environment variable name should be set to the literal name `GITHUB_TOKEN`.
2. **`BLK-HW-RIM17-01` (Expected Roadmap Gate for `CA-002`, Not a `CA-001` Blocker)**:
   - Proprietary RimWorld 1.7 assemblies and physical ARM64 Android hardware are absent in the remote environment by design (`CA-001` Section 4.3).
3. **`BLK-GPU-MALI-01` (Tracked Upstream Hardware Risk for `CA-002`/`CA-012`)**:
   - Port17 Open Issue #1 documents a `mali_gralloc usage not permitted` Vulkan swapchain init crash on MediaTek Dimensity 9300+ (`Mali-G720`). Must check owner's target device SoC in `CA-002`.

---

## 5. Outstanding Reviews

- **Project Owner (`This-Is-Not-Flag`)**: Rotate and save a repository-scoped fine-grained PAT under `GITHUB_TOKEN` (`allowed-hosts="api.github.com,github.com"`) with `Contents: Read and write`, `Workflows: Read and write`, `Issues: Read and write`, `Pull requests: Read and write`, and `Actions: Read-only` so branches, Issue, and Draft PR can be published; review strategic profile catalog and local `CA-002` workstation checklist.
- **External Architectural Coordinator (`ChatGPT`)**: Technical review of `CA-001` deliverables, ADRs (`ADR-0001`..`ADR-0005`), benchmark schema `v1.0.0`, and [`docs/reports/CA-001.md`](docs/reports/CA-001.md) once published to GitHub.

---

## 6. Next Permitted Action

1. **Immediate (`CA-001` Publication Completion)**: Once the fine-grained PAT with write scopes (`contents`, `workflows`, `issues`, `pull_requests`) is saved under `GITHUB_TOKEN` (`allowed-hosts="api.github.com,github.com"`), push `develop` and `infra/ca-001-bootstrap` (without force-pushing or modifying `main`), create the `CA-001` GitHub Issue and Draft Pull Request (`infra/ca-001-bootstrap` → `develop`), verify actual GitHub Actions CI results, post the public-safe `CA-001` summary on the PR, update `PROJECT_STATUS.md` to `READY_FOR_REVIEW`, and stop at the external review boundary.
2. **Prohibited Actions**: Do **not** merge the `CA-001` PR into `develop` or `main`, do **not** mark `CA-001` as `ACCEPTED`, and do **not** start `CA-002` or `CA-004` until explicit post-review authorization is granted.
