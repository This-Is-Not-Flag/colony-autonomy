# Project Status — Colony Autonomy

> **Authoritative Human-Readable Project Checkpoint**
> Maintained pursuant to [`AGENTS.md`](AGENTS.md) Section 4. Read alongside GitHub Issues and Pull Requests at the start of every session.

---

## 1. Current Checkpoint Summary

- **Current Milestone**: `CA-004` — *Lightweight AI Core (`ColonyAutonomy.Core`)*
- **Active Review Cycle**: `CA-004-R2`
- **Previous Status**: `ACCEPTED`
- **Current Status**: `CLOSED` *(Reviewed clean-room core MVP revision `13443352ec6140c71e67e34fe7045391601a3e8e` passed final coordinator review `CA-004-R2`, was explicitly accepted by project owner `This-Is-Not-Flag`, and is closed for history-preserving integration into `develop` via [PR #6](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6), preserving implementation commits `9885fe5c7d471a8dabfd5a57b5b2ff58c6d249b1`, `57cda3e490208390516942476d3b47eb18d88870`, and `13443352ec6140c71e67e34fe7045391601a3e8e`. Prior accepted foundation milestone `CA-001` remains `CLOSED` on `develop` @ `35f21fbdbf10004aca201d5499a154e22d220b6f`.)*
- **Active Branch**: `develop` *(integrating `ai/lightweight-colony-planner` via [PR #6](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6); `perf/android-performance-baseline` remains active separately on [Draft PR #5](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/5); `main` untouched)*
- **GitHub Issue Reference**: [#4 — *Implement the lightweight colony decision planner*](https://github.com/This-Is-Not-Flag/colony-autonomy/issues/4)
- **Pull Request Reference**: [PR #6 — *Implement lightweight colony decision planner core and host benchmarks*](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6) (`ai/lightweight-colony-planner` → `develop`)
- **Latest Coordinator Review Reference**: `CA-004-R2` (`TECHNICAL REVIEW PASSED / RECOMMENDED FOR OWNER ACCEPTANCE` on reviewed head `13443352ec6140c71e67e34fe7045391601a3e8e`, push runs `51763448245` & `51763448248`, PR runs `51763452732` & `51763452671` — [PR #6 comment `8062666597`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6#issuecomment-8062666597))
- **Owner Authorization / Acceptance Reference**: Project owner (`This-Is-Not-Flag`) explicitly accepted reviewed `CA-004` revision `13443352ec6140c71e67e34fe7045391601a3e8e` after `CA-004-R2` ([PR #6 comment `8062666597`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6#issuecomment-8062666597)) and authorized lifecycle closure, history-preserving merge of [PR #6](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6) into `develop`, and closure of [Issue #4](https://github.com/This-Is-Not-Flag/colony-autonomy/issues/4) (`main` untouched).
- **Pinned Upstream Revision**: `https://github.com/samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` (`v2026.11.06` on `develop`, [`upstream/port17.lock.json`](upstream/port17.lock.json); `v2026.12.05` candidate under active `CA-002` review on [Draft PR #5](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/5))
- **Final Milestone Reports**: [`docs/reports/CA-001.md`](docs/reports/CA-001.md) (`CLOSED`), [`docs/reports/CA-004.md`](docs/reports/CA-004.md) (`CLOSED`)

---

## 2. Verified Capabilities (`REMOTE_VERIFIED`)

- **Accepted Foundation (`CA-001`, `CLOSED` via [PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2))**:
  - Upstream Port17 source audit (`[SOURCE-INSPECTED]`), EULA & 36 third-party license audit, AI & game integration audit (`[SOURCE-INSPECTED]`), benchmark schema `v1.1.0` ([`schemas/benchmark-report.schema.json`](schemas/benchmark-report.schema.json)), hardened validators ([`tools/scan_restricted.py`](tools/scan_restricted.py), [`tools/validate_repo.py`](tools/validate_repo.py), [`tools/validate_benchmarks.py`](tools/validate_benchmarks.py)), and `26/26` foundation Python regression tests.
- **Accepted Lightweight Colony Planner Core MVP (`CA-004`, `CLOSED` via [PR #6](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6))**:
  - Clean-room `.NET 10` (`net10.0`) game-independent library [`src/ColonyAutonomy.Core/`](src/ColonyAutonomy.Core/ColonyAutonomy.Core.csproj) with zero proprietary RimWorld/`Waylith`/`0Harmony` references, zero runtime NuGet packages, and externalized MSBuild artifacts (`ArtifactsPath` outside repo).
  - Fail-closed inactive `Classic` startup default, canonical `CommandPolicyRegistry` risk/permission floors, non-bypassable permissions and `IrreversibleEndgameHardGate`, monotonic `AuthorityEpoch` with immediate proposal invalidation, fixed-capacity (`64`-entry) authoritative proposal lifecycle state table rejecting skipped/unissued/evicted IDs and duplicate or late terminal feedback, per-game-tick accumulated operation and cooperative wall-clock budgets across repeated same-tick `StepTick` invocations, lossless `T0` `TryPeek` event preservation + heartbeat crisis rediscovery, `CA-G01` (`Survival`) + illustrative `CA-G06` (`Military Power`) profiles with all 24 placeholder profiles blocked fail-closed, and versioned `PlannerPersistentStateDto`.
  - Locked `Debug` & `Release` `.NET 10` compilation (`0` warnings/errors), **`43/43` xUnit regression tests**, and reproducible `x86_64` `Release` synthetic host benchmarks (`HOST_SYNTHETIC_ALGORITHM_BENCHMARK_ONLY`: `0.000 B/tick` steady-state hot-loop allocation after `53,184 B` cold init, `272 B` on `ExportPersistentState()`, `O(N)` amortized full roster refresh over `ceil(N/16)` slices), verified across all 4 GitHub Actions CI runs (`51763448245`, `51763448248`, `51763452732`, `51763452671`).
  - Documented `CA-005` main-thread adapter integration contract in [`docs/architecture/CORE_PLANNER_API.md`](docs/architecture/CORE_PLANNER_API.md).

---

## 3. Capabilities Requiring Local Workstation / Physical Hardware (`LOCAL_REQUIRED` / `NOT_TESTED`)

- **Local Port17 APK Build & `CA-002` Host Preparation (`LOCAL_REQUIRED`)**: Active separately on `perf/android-performance-baseline` ([Draft PR #5](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/5)); requires checksum-pinned `DEPS_DIR`, dedicated external lab keystore, and verified legally acquired local RimWorld `1.7.5028 rev893` (`RIMWORLD_DIR`) + official Steam Workshop `0Harmony.dll` (`3.0.4`).
- **In-Game Mod Compilation, `ModPrep` Loading, RimWorld 1.7 Adapter & Save Round-Trip Verification (`NOT_TESTED` / `LOCAL_REQUIRED`)**: Deferred by roadmap to `CA-002` / `CA-005`.
- **Physical ARM64 Android Baseline, Vulkan Frame-Timing Source Validation (`PortMobile.Perf` vs. `gfxinfo`), & Thermal Qualification (`NOT_TESTED` / `LOCAL_REQUIRED`)**: Active in `CA-002`; zero physical-device metrics or Android FPS/TPS/PSS claims are made by `CA-001` or `CA-004`.

---

## 4. Known Blockers & Mandatory Downstream Integration Constraints

- **Active `CA-004` Blockers**: **None** (`CA-004` accepted and closed).
- **Mandatory `CA-005` Downstream Integration Constraint (from `CA-004-R2` Final Review [`issuecomment-8062666597`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6#issuecomment-8062666597))**:
  - `CA-005` (`ColonyAutonomy.Game` adapter) must keep proposal consumption and execution feedback **synchronous on the main thread** without retaining callbacks across authority/world/save-load transitions. Because restoring an *older* save resets `NextCommandSequence` to the saved value while `ActionExecutionFeedback` lacks an epoch field, `CA-005` must bind feedback to its captured authority epoch/session (or preserve monotonic non-reused identity within the live session), flush stale callbacks/queues on authority/world/save transitions, and add an older-save/reissued-ID regression test before mutating adapter execution is enabled.
- **Downstream Roadmap Prerequisites & Watch Items (`CA-002`+)**:
  1. **`BLK-HW-RIM17-01` (Expected Local Gate for `CA-002`)**: Verified legally acquired local RimWorld `1.7.5028 rev893` installation, official Steam Workshop Harmony `3.0.4`, and physical ARM64 Android hardware are required locally in `CA-002`.
  2. **`BLK-GPU-MALI-01` (Tracked Upstream Hardware Risk for `CA-002`/`CA-012`)**: Port17 Open Issue #1 documents a `mali_gralloc usage not permitted` Vulkan swapchain init crash on MediaTek Dimensity 9300+ (`Mali-G720`). Must check owner's target device SoC in `CA-002`.

---

## 5. Outstanding Reviews

- **None for `CA-001` or `CA-004`**:
  - `CA-001` passed `CA-001-R3` ([PR #2 comment `7601882203`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2#issuecomment-7601882203)) and is `CLOSED`.
  - `CA-004` passed `CA-004-R2` ([PR #6 comment `8062666597`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/6#issuecomment-8062666597)) on `13443352ec6140c71e67e34fe7045391601a3e8e`, received explicit owner acceptance, and is `CLOSED`.
- **Active Parallel Track (`CA-002`)**: [Draft PR #5](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/5) (`perf/android-performance-baseline`) is at `CONDITIONAL / HOST_PREPARATION_READY` ([PR #5 comment `8061144742`](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/5#issuecomment-8061144742)) and proceeding through owner-authorized local host preparation.

---

## 6. Next Permitted Action

1. **Proceed with Owner-Authorized `CA-002` Host Preparation (`perf/android-performance-baseline`, [Draft PR #5](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/5))**:
   - Complete checksum-pinned public dependency preparation (`host/fetch-deps.sh` outside repo), validate required local RimWorld `1.7.5028 rev893` and official Harmony `3.0.4` paths, and publish sanitized host build evidence or exact missing-input blockers.
   - Keep **`CA-005` strictly gated** until **`CA-002`** is also accepted (both `CA-002` and `CA-004` are prerequisites for `CA-005`).
2. **Prohibited Actions**: Do **not** modify `main`, do **not** force-push, do **not** upload proprietary RimWorld files or secrets to GitHub or cloud environments, do **not** perform physical Android device writes without separate authorization, and do **not** start `CA-005` or any subsequent milestone before its prerequisites are accepted.
