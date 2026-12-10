# Colony Autonomy — Engineering Roadmap

This roadmap defines the dependency-aware milestone sequence for **Colony Autonomy (CA)**. It preserves all 14 planned milestones (`CA-001` through `CA-014`) and incorporates concrete technical findings from the CA-001 source audit of **Port17** (`samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`) and RimWorld 1.7 (Waylith engine on `.NET 10`).

> [!IMPORTANT]
> No milestone may begin without explicit authorization from the project owner (`This-Is-Not-Flag`) or authorized architectural coordinator (`ChatGPT`) after review of the preceding milestone. Performance engineering and simulation correctness validation are continuous obligations across **every** milestone, not deferred to the end.

---

## 1. Milestone Dependency Graph

```mermaid
flowchart TD
    CA001["CA-001: Project Foundation & Technical Feasibility"]
    CA002["CA-002: Reproducible Build & Performance Baseline"]
    CA003["CA-003: Initial Verified Performance Improvements"]
    CA004["CA-004: Lightweight AI Core (.NET 10 Game-Independent)"]
    CA005["CA-005: Autonomous Survival (In-Game Adapter MVP)"]
    CA006["CA-006: Goal Registry & Strategic Planning"]
    CA007["CA-007: Autonomous Colony Development"]
    CA008["CA-008: Crisis Response & Defense"]
    CA009["CA-009: Observer Mode & Mobile Controls"]
    CA010["CA-010: DLC Capability Integration (5 DLCs)"]
    CA011["CA-011: Adaptive Performance & Thermal Profiles"]
    CA012["CA-012: Long-Duration Android Qualification"]
    CA013["CA-013: Stable Personal Preview"]
    CA014["CA-014: Artificial Society Research (Experimental)"]

    CA001 --> CA002
    CA001 --> CA004
    CA002 --> CA003
    CA002 --> CA005
    CA004 --> CA005
    CA003 --> CA006
    CA005 --> CA006
    CA006 --> CA007
    CA007 --> CA008
    CA006 --> CA009
    CA008 --> CA009
    CA007 --> CA010
    CA008 --> CA010
    CA003 --> CA011
    CA009 --> CA011
    CA010 --> CA012
    CA011 --> CA012
    CA012 --> CA013
    CA013 --> CA014
```

### Upstream-Driven Dependency Refinements Identified in CA-001

1. **Parallel Remote/Local Unblocking (`CA-002` and `CA-004`)**: Because Port17 runs RimWorld 1.7 on standard `.NET 10` CoreCLR (`android-arm64`) and prepares standard PC mod DLLs automatically via `ModPrep` (rules v14), the zero-game-dependency C# planning core (`CA-004`) can be built and unit-tested remotely on the VM's preinstalled `.NET 10.0.115` SDK without waiting for proprietary DLLs, while `CA-002` establishes the owner's local Port17 build (`1.7.4998` + `0Harmony.dll`), `CA Device Lab` MVP, and physical Android baseline. Both converge at `CA-005`.
2. **Reuse of Port17 Instrumentation (`CA-002` / `CA-003` / `CA-011`)**: Port17 already provides `PortMobile.Perf` (`perftest.txt` / `perfcmd.txt`), `PortMobile.FrameRate` (`30/60/90/120` FPS + `Default/Frames/Ticks` tick-cap transpiler), `PortMobile.Sched` (`jobBatches=8`, core capacity masks, Android perf hint sessions), and `PortMobile.Agent` (`127.0.0.1` token-guarded JSON-RPC). `CA-002`, `CA-003`, and `CA-011` must compose with these mechanisms rather than re-patching `TickManager.TickManagerUpdate` with conflicting transpilers.

---

## 2. Milestone Catalog

### CA-001 — Project Foundation and Technical Feasibility
- **Status**: `CLOSED` (`ACCEPTED` at `f5445d4eb3efba3423c1f56b2420e134cbaade71` per `CA-001-R3` and merged into `develop` via [PR #2](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/2)).
- **Execution Mode**: Remote (`REMOTE_VERIFIED` for audits, architecture, schemas, and validation tools).
- **Scope**: Repository governance (`AGENTS.md`, `PROJECT_STATUS.md`, human-readable Git naming & CI alignment), Port17 source audit (`26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`), RimWorld EULA and third-party license audit, AI reference audit, modular system architecture, 26 strategic profiles (`CA-G01`..`CA-G26`), terminal objectives specification, benchmark protocol and JSON schema v1.1.0, synthetic benchmark fixtures, `CA Device Lab` specification, public-safe CI workflow, and fail-closed executable validation tooling.
- **Exit Gate**: Clean local checks, restricted-content scan pass, `CA-001-R3` technical review pass, and owner acceptance.

### CA-002 — Reproducible Build and Performance Baseline
- **Status**: `PLANNED` (Recommended parallel branch from accepted `develop`: `perf/android-performance-baseline`; requires separate explicit owner authorization).
- **Execution Mode**: Hybrid (Remote-safe `CA Device Lab` harness & parser scripts + Local Windows/Linux Port17 build & physical ARM64 Android execution).
- **Prerequisites**: `CA-001` accepted; owner's local RimWorld 1.7 (`1.7.4995` / `1.7.4998`), Workshop `0Harmony.dll` (`2009463077`), and physical ARM64 Vulkan Android device.
- **Scope**: Reproducible local Port17 APK build verification against `upstream/port17.lock.json`, minimal C# RimWorld 1.7 mod skeleton (`ColonyAutonomy.Mod`) loaded cleanly via Port17 `ModPrep`, `CA Device Lab` CLI foundation (build, install, `perftest.txt`/`Agent` runner, redactor, JSON schema emitter), and initial `LOCAL_VERIFIED` baseline measurements across 3/10/30/50/100-pawn controlled saves. Maintain disjoint file ownership when executed in parallel with `CA-004`.

### CA-003 — Initial Verified Performance Improvements
- **Execution Mode**: Hybrid (Remote analysis & reversible Harmony/adapter patches + Local `CA Device Lab` profiling & A/B benchmarks).
- **Prerequisites**: `CA-002` baseline reports and profiling traces (`simpleperf` + `DOTNET_PerfMapEnabled=3`, `MemDiag`, `Perfetto`).
- **Scope**: Profile actual RimWorld 1.7 + Port17 workloads from `docs/performance/OPTIMIZATION_BACKLOG.md`; implement only measured, reversible, semantics-preserving optimizations with baseline vs. post-change evidence and rollback switches.

### CA-004 — Lightweight AI Core
- **Status**: `PLANNED` (Recommended parallel branch from accepted `develop`: `ai/lightweight-colony-planner`; requires separate explicit owner authorization).
- **Execution Mode**: Remote-first (`REMOTE_VERIFIED` on `.NET 10` SDK with xUnit/NUnit and synthetic colony state fixtures; synthetic core tests never claim Android hardware performance).
- **Prerequisites**: `CA-001` accepted (`ADR-0003`, `ADR-0004`).
- **Scope**: Pure `.NET 10` `ColonyAutonomy.Core` library with zero proprietary assembly references: immutable/cached `ColonyStateSnapshot` contract, multi-frequency tick scheduler, hard per-tick microsecond budgeter, policy & permission gate engine, data-driven Utility AI scorer, bounded shallow HTN task decomposer, failure/backoff tracker, compact structured `DecisionExplanation` ring buffer, and deterministic synthetic algorithm benchmarks. Maintain disjoint file ownership when executed in parallel with `CA-002`.

### CA-005 — Autonomous Survival
- **Execution Mode**: Hybrid (Remote C# adapter logic against verified stub contracts + Local RimWorld 1.7 & Android verification).
- **Prerequisites**: **Both** `CA-002` and `CA-004` accepted.
- **Scope**: `ColonyAutonomy.Game` main-thread `GameComponent`/`MapComponent` integration, `Scribe` save/load persistence with clean deactivation, and end-to-end `CA-G01 — Survival` execution covering legitimate work priorities, schedules, food/growing/hunting/cooking bills, basic shelter/beds, medical tending priorities, and immediate fire/bleeding emergency interrupts within `<= 5%` TPS and `<= 50 MiB` memory overhead targets.

### CA-006 — Goal Registry and Strategic Planning
- **Execution Mode**: Hybrid.
- **Prerequisites**: `CA-003` and `CA-005` accepted.
- **Scope**: Data-driven Strategic Goal Registry and Terminal Objective evaluator supporting primary + secondary profile composition, contradiction detection, dynamic phase transitions, progress telemetry, and full schema loading for `CA-G01` through `CA-G10` base-game profiles.

### CA-007 — Autonomous Colony Development
- **Execution Mode**: Hybrid.
- **Prerequisites**: `CA-006` accepted.
- **Scope**: Expand validated game action adapters for room/zone/blueprint layout planning, power grid balancing, production supply-chain bills (`TargetCount` with hysteresis), research tree traversal toward strategic prerequisites, apparel/equipment policies, recruitment/prisoner policies, livestock management, and visitor/orbital trading.

### CA-008 — Crisis Response and Defense
- **Execution Mode**: Hybrid.
- **Prerequisites**: `CA-007` accepted.
- **Scope**: Event-driven emergency interrupt layer for raids, mechanoid clusters, infestations, toxic fallout/solar flares/cold snaps, disease outbreaks, starvation spirals, and mental break prevention, including allowed-area civilian shelter routing, defensive drafting/undrafting, post-combat triage, and stuck-state recovery.

### CA-009 — Observer Mode
- **Execution Mode**: Hybrid.
- **Prerequisites**: `CA-006` and `CA-008` accepted.
- **Scope**: Touch-friendly mobile Observer UI (`Classic`, `Assisted`, `Observer`, and isolated `Experimenter` modes) compatible with Port17's fixed-scale window fitting and `TapAssist` (>= 5.2 mm touch targets), profile/objective selector, granular permission toggles, Decision Inspector, bounded colony timeline/statistics (zero background UI work when closed), manual intervention override, and English + Russian (`Keyed`/`DefInjected`) localization.

### CA-010 — DLC Capability Integration
- **Execution Mode**: Hybrid.
- **Prerequisites**: `CA-007` and `CA-008` accepted; owner's local DLC ownership for each tested expansion.
- **Scope**: Modular, capability-gated adapters and profile activation for Royalty (`CA-G11`..`CA-G12`), Ideology (`CA-G13`..`CA-G17`), Biotech (`CA-G18`..`CA-G21`), Anomaly (`CA-G22`..`CA-G23`), and Odyssey (`CA-G24`..`CA-G26`), degrading gracefully when any DLC is inactive.

### CA-011 — Adaptive Performance
- **Execution Mode**: Hybrid (heavy `CA Device Lab` thermal/battery validation).
- **Prerequisites**: `CA-003` and `CA-009` accepted.
- **Scope**: Validated runtime performance profiles (`Economy`, `Balanced`, `Performance`, `Simulation Priority`, `Adaptive`) coordinating Port17's `FrameRate` (`30/60/90/120` FPS + `Default/Frames/Ticks` schedule) with AI planner cadence scaling and Android thermal-throttling awareness.

### CA-012 — Long-Duration Qualification
- **Execution Mode**: Local physical Android qualification (`CA Device Lab` + remote analysis).
- **Prerequisites**: `CA-010` and `CA-011` accepted.
- **Scope**: Multi-hour autonomous multi-year colony runs on physical ARM64 devices, steady-state memory leak verification, GC pause stability, thermal sustainability, save/load round-trip and clean mod-removal compatibility across base game and active DLCs, and 50/100-pawn stress envelope characterization.

### CA-013 — Stable Personal Preview
- **Execution Mode**: Hybrid.
- **Prerequisites**: `CA-012` accepted.
- **Scope**: Reproducible, clean-room, legally compliant packaging scripts, finalized user/observer documentation (EN/RU), upgrade migration verification, and full license/restricted-content audit for the owner's personal Android preview build (containing zero proprietary RimWorld files).

### CA-014 — Artificial Society Research
- **Execution Mode**: Experimental branch / isolated research module.
- **Prerequisites**: `CA-013` accepted.
- **Scope**: Optional, strictly isolated experimental investigation of decentralized colonist preferences, emergent leadership/factions, collective goal negotiation, cultural drift, and lightweight online experience adaptation — gated behind an explicit experimental mode so primary product stability and TPS budgets are never compromised.
