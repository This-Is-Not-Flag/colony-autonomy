# Colony Autonomy — System Architecture (`CA-001`)

- **Document Status**: Baseline Architecture Validated Against Port17 (`26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`) and RimWorld 1.7 (`.NET 10` / Waylith)
- **Related ADRs**: [`ADR-0001`](../decisions/ADR-0001-upstream-integration-strategy.md), [`ADR-0003`](../decisions/ADR-0003-runtime-and-mod-integration-boundary.md), [`ADR-0004`](../decisions/ADR-0004-lightweight-hybrid-ai-architecture.md)

---

## 1. Architectural Design Baseline Against Upstream Source (`Port17`)

The CA-001 source audit ([`PORT17_AUDIT.md`](../research/PORT17_AUDIT.md)) established three `[SOURCE-INSPECTED]` upstream properties (actual runtime execution of Colony Autonomy on RimWorld 1.7 and physical Android remains `NOT_TESTED` / `LOCAL_REQUIRED` until `CA-002`/`CA-005`):

1. **Standard `.NET 10` CoreCLR Runtime (`[SOURCE-INSPECTED]`)**: RimWorld 1.7 targets `.NET 10` (`Waylith.dll` + `Assembly-CSharp.dll`), and Port17's host (`host/host.c`) boots Microsoft's stock `.NET 10.0.12` CoreCLR (`android-arm64`) with **Harmony 3.0** (`0Harmony.dll`).
2. **On-Device PC Mod Rewriting via `ModPrep` (`[SOURCE-INSPECTED]`, Runtime Parity `NOT_TESTED` / `LOCAL_REQUIRED`)**: Port17's `PortHooks.LoadModAssembly` runs on-device IL transformation rules (`patch/ModPrep.cs`, rules v14) to adapt standard PC RimWorld 1.7 C# mod packages for Android CoreCLR without requiring a forked C/Java host (`libporthost.so`, `MainActivity.java`). Note that `ModPrep` rewrites specific IL patterns (rather than loading assembly bytes literally unchanged), and `hooks/WaylithClr.cs` stubs `MethodBodyUpdater` and `FieldInjection` as unsupported (`IsSupported => false`); end-to-end compilation and on-device loading of `ColonyAutonomy.Game` through `ModPrep` must be verified locally in `CA-002`/`CA-005`.
3. **Existing Upstream Scheduling & Telemetry Hooks (`[SOURCE-INSPECTED]`)**: Port17 implements `PortMobile.FrameRate` (`30/60/90/120` FPS + `Default/Frames/Ticks` tick-loop transpiler), `PortMobile.Sched` (`jobBatches=8`, core capacity masks), `PortMobile.MemTrim`, `PortMobile.ColdTextures`, `PortMobile.Perf`, and `PortMobile.Agent`. Colony Autonomy is designed to compose with these mechanisms rather than duplicating them.

---

## 2. Validated Modular Decomposition (Section 22)

To avoid premature over-abstraction or empty placeholder packages while keeping strict clean-room testability, the 18 conceptual domains from CA-001 Section 22 consolidate into **four clean, independently maintainable physical boundaries**:

```mermaid
flowchart TB
    subgraph REMOTE_SAFE["1. ColonyAutonomy.Core (.NET 10, Zero Proprietary References — Remote & CI Testable)"]
        STATE["Colony State Snapshot & Bounded Caches"]
        GOALS["Strategic Goal Registry (CA-G01..G26) & Terminal Objectives"]
        POLICY["Policy, Risk & 9-Category Permission Engine"]
        SCORER["Utility AI Scorer + Bounded Shallow HTN Planner"]
        BUDGET["Multi-Frequency Scheduler, Failure Backoff & Work/Slice Caps"]
        EXPLAIN["Structured Decision Explanation Ring Buffer"]
        PORTS["Abstract Ports: IGameWorldReader, IGameCommandExecutor, IPerfBridge"]
    end

    subgraph GAME_MOD["2. ColonyAutonomy.Game (RimWorld 1.7 Mod Assembly — Local Build Against RIMWORLD_DIR)"]
        ADAPTER["Main-Thread Game Integration Adapter (Work, Bills, Blueprints, Zones, Defense, Trade, Quests, DLCs)"]
        VALIDATOR["Pre-Execution Legitimate Action Validator (godMode=false)"]
        OBS_UI["Mobile-Ready Observer UI (Classic / Assisted / Observer / Experimenter) + EN/RU Keyed Localization"]
        PERSIST["Scribe Persistence (GameComponent / MapComponent) + Clean Deactivation"]
        PERF_MOD["Reversible Harmony Performance Patches & PortMobile Reflection Bridge"]
    end

    subgraph UPSTREAM["3. External Pinned Upstream: Port17 (26f3d587) + RimWorld 1.7"]
        RW17["RimWorld 1.7 + Native Pawn AI (ThinkNode / JobGiver)"]
        PORT17["Port17 CoreCLR Host, ModPrep, FrameRate, Sched, Perf, Agent"]
    end

    subgraph TOOLING["4. Engineering, Validation & Device Lab Tooling (Python 3.12, Zero Proprietary Files)"]
        CI_TOOLS["Repo, License, Restricted-Content & Benchmark Schema Validators"]
        DEV_LAB["CA Device Lab (Future Local Build, ADB Runner, Redactor & Regression Detector)"]
    end

    STATE --> GOALS --> POLICY --> SCORER --> BUDGET --> EXPLAIN
    SCORER --> PORTS
    ADAPTER -.->|implements| PORTS
    ADAPTER --> VALIDATOR --> RW17
    OBS_UI --> POLICY
    OBS_UI --> EXPLAIN
    PERSIST --> STATE
    PERF_MOD --> PORT17
    PERF_MOD --> RW17
    DEV_LAB --> PORT17
    DEV_LAB --> CI_TOOLS
```

### Mapping of Section 22 Proposed Modules to Physical Boundaries

| Proposed Domain (Section 22) | Assigned Boundary | Design Rationale |
| :--- | :--- | :--- |
| Game-Independent AI Core, Colony State Model, Goal Registry, Policy Engine, Utility Scoring, Bounded Planner, Diagnostics (structured ledger) | **`ColonyAutonomy.Core`** (`CA-004`+) | Pure `.NET 10` C# with zero `Verse`/`RimWorld`/`Waylith` references. Compiles and runs unit tests + synthetic benchmarks in Remote Agents and public GitHub Actions. |
| Action Validation, Game Integration Adapter, Persistence (`Scribe`), Observer UI, Runtime Compatibility, Optional Optimization Patches, Performance Instrumentation | **`ColonyAutonomy.Game`** (`CA-002`/`CA-005`+) | Standard RimWorld 1.7 mod package (`Mods/ColonyAutonomy/1.7/Assemblies/`), targeting desktop PC RimWorld 1.7 and Android Port17 (`LOCAL_REQUIRED` verification in `CA-002`/`CA-005`). |
| Upstream Integration, Android Host Extensions | **`upstream/port17.lock.json`** + optional reflection bridge (`Port17Bridge`) | Zero upstream divergence by default (`ADR-0001`). Host C/Java patches are introduced only if physical Android profiling proves a host-level change is strictly necessary. |
| Benchmark Tooling, CA Device Lab | **`tools/`**, **`schemas/`**, **`fixtures/`** (`CA-001`..`CA-002`+) | Python 3.12 stdlib validators run remotely; `CA Device Lab` runs locally on the owner's workstation over ADB (`NOT_TESTED` specification in `CA-001`). |

---

## 3. Core Component 1: Performance Core & Performance Profiles

### 3.1 Continuous Performance Engineering, Target vs. Realized TPS, and Non-Preemptible Call Caps
- **Provisional AI Overhead Acceptance Targets (Requiring Paired `LOCAL_VERIFIED` Measurement)**:
  - **TPS regression target**: `<= 5.0%` degradation in **realized wall-clock `actual_tps`** relative to paired `Classic Mode` baselines on identical controlled saves.
  - **Target TPS vs. Realized TPS & Why Nominal Microsecond Budgets Are Only Heuristics**:
    - RimWorld's `TimeSpeed` presets map to nominal `target_tps` values: `1x` (`Normal`) = `60 TPS` (`16.67 ms` nominal period), `2x` (`Fast`, `3×` multiplier) = `180 TPS` (`5.56 ms`), `3x` (`Superfast`, `6×` multiplier) = `360 TPS` (`2.78 ms`), and `4x` (`Ultrafast`, `15×` multiplier) = `900 TPS` (`1.11 ms`).
    - Taking `5%` of a nominal `360 TPS` tick period (`~139 µs`, or `~278 µs` at `180 TPS`) provides **only an illustrative initial CPU-slice design heuristic, NOT proof of a `<= 5%` throughput regression ceiling**. On CPU-saturated late-game colonies (`realized_tps < target_tps`) or multi-tick frames (`TicksPerFrame > 1` where `6` or more ticks run inside one `16.67 ms` render frame), cumulative per-frame AI time or extra cache/GC pressure can cause frame drops or exceed `5%` of actual tick execution time. Only paired baseline/candidate `actual_tps` and `frame_time_ms` measurements verify compliance.
  - **Cooperative Slicing Limitations & Discrete Structural Work Caps**:
    - Because `ColonyAutonomy.Game` executes synchronously on RimWorld's main thread, cooperative `Stopwatch.GetTimestamp()` checks **cannot preempt an already-invoked synchronous `Verse`/`RimWorld` API call** (such as `GenConstruct.CanPlaceBlueprintAt`, `Reachability.CanReach`, region flood-fills, or `BillStack` queries).
    - Consequently, bounded latency cannot rely on timestamp checks alone and must enforce **five discrete structural caps** (`NOT_TESTED` design targets to be validated in `CA-004`/`CA-005`):
      1. **Per-tick game mutation & spatial-query cap (`MaxMutationsPerTick`)**: At most `1` spatial placement/reachability check or `2` O(1) priority/bill updates in a single tick.
      2. **Bounded `T0` emergency/event queue draining (`MaxEventsProcessedPerTick`)**: Fixed-capacity deduplicating ring queue draining at most `4` critical events per tick; burst overflows (e.g., 50-pawn raids or chain explosions) coalesce into colony-wide crisis flags rather than triggering unbounded per-event work.
      3. **Cursor-based snapshot traversal (`MaxEntitiesScannedPerSlice`)**: Incremental index cursors scan bounded slices of pawns/buildings/things across ticks instead of full-map iterations.
      4. **Per-frame cumulative AI ceiling (`MaxCumulativeAiWorkPerFrameUs`)**: Tracks cumulative AI execution across all simulation ticks within the current rendered frame (`TicksPerFrame > 1`) and defers `T1`–`T3` slices once the per-frame budget is reached.
      5. **Worst-case latency gates**: Benchmark validation tracks `p99_tick_overhead_us`, `max_tick_overhead_us`, `max_frame_cumulative_ai_us`, and `frame_time_ms` (`p95`, `p99`, `>33 ms` / `>50 ms` spikes), not merely mean tick overhead.
  - **Memory overhead target**: `<= 50.0 MiB` additional steady-state Android PSS (on physical Android) or process RSS (on desktop/synthetic harnesses) computed from paired baseline/candidate runs, supported by fixed-capacity ring buffers, pooled structs/arrays, and avoiding LINQ allocations on hot tick paths (to be verified via `GC.GetAllocatedBytesForCurrentThread()` tests in `CA-004` and `dumpsys meminfo` in `CA-005`+).
  - **Zero external/heavy runtimes**: No mandatory network access, no paid inference APIs, no LLM, no GPU compute shaders for AI, and no ML runtime (`ONNX`/`TensorFlow`/`PyTorch`).

### 3.2 Performance Profiles and Rendering/Simulation Decoupling (Section 11.3)
`[SOURCE-INSPECTED]` Port17's `PortMobile.FrameRate` (`mobile/FrameRate.cs`) implements partial rendering/simulation decoupling in upstream code by controlling `Application.targetFrameRate` (`30/60/90/120`), Android compositor refresh hints (`glfwAndroidSetFrameRate`), and `TickManager.TickManagerUpdate` per-frame tick count (`TicksPerFrame`) and time budget (`TimeCapMs`: `Default = 45.45 ms`, `Frames = 1000/limit - otherMs`, `Ticks = 150 ms`). Actual physical-device behavior across Colony Autonomy workloads remains `NOT_TESTED` until `CA-002`/`CA-011`.

Colony Autonomy's five planned Performance Profiles (`CA-011`) coordinate Port17's `FrameRate` settings with CA's own AI/Observer cadence:

| Profile | Target FPS Cap | Port17 `schedule` Mode | AI & Observer Cadence Multiplier | Intended Envelope |
| :--- | :--- | :--- | :--- | :--- |
| **Economy Mode** | `30 FPS` | `Frames` (`1`) | `1.5×` slower non-critical operational/strategic intervals; Observer charts refresh at `1 Hz` | Battery conservation & low thermal output during passive observation. |
| **Balanced Mode** *(Default)* | `60 FPS` | `Default` (`0`) | `1.0×` baseline multi-frequency intervals | Default daily gameplay/observation on midrange and flagship ARM64 devices. |
| **Performance Mode** | `60` or `90/120 FPS` (device-dependent) | `Frames` (`1`) | `1.0×` AI intervals; strict per-frame UI budget | Maximum touch responsiveness and smooth panning during active intervention. |
| **Simulation Priority Mode** | `30 FPS` | `Ticks` (`2`, up to `150 ms` ticking/frame) | `1.0×` operational/strategic cadence | Fast multi-year autonomous progression at `3x` (`360` target TPS) where TPS outweighs render smoothness. |
| **Adaptive Mode** | Dynamic `60 → 30 FPS` | Dynamic `Default ↔ Frames` | Scales non-critical scans `1.0× → 2.0×` when thermal throttling or TPS drop (<85% target) is detected | Sustained multi-hour unattended observation under thermal load. |

### 3.3 Background / Headless Simulation Feasibility Note
- **`[SOURCE-INSPECTED]`** Port17 starts `GameService` (`foregroundServiceType="dataSync"`) so brief app switches do not immediately kill the process, **but** Android destroys the `ANativeWindow` Vulkan surface when `MainActivity` goes to the background, pausing swapchain presentation, and Android 14/15 imposes strict timeout/battery policies on `dataSync` foreground services.
- **Architectural Position**: Unattended observation targets **foreground low-power operation** (`Economy` / `Simulation Priority` at 30 FPS with dimmed screen / minimal UI redraws). True background/headless Vulkan-less ticking remains an optional post-`CA-011` research topic, never assumed in core milestones.

---

## 4. Core Component 2: Lightweight Autonomous Colony AI (Section 14)

### 4.1 Selection of AI Paradigm (`ADR-0004`)
We evaluated four candidate paradigms against mobile CPU/GC constraints and RimWorld's existing pawn AI:

1. **LLM / Neural Agent**: Rejected (violates Section 11.1 offline/memory/latency constraints).
2. **Deep Classical HTN / GOAP Per-Pawn Planner**: Rejected (duplicates RimWorld's built-in `ThinkNode`/`JobGiver` pawn AI and causes combinatorial branching spikes on 50–100 pawns).
3. **Monolithic Behavior Tree**: Rejected as sole top-level controller (poor at continuous trade-off balancing across 26 strategic profiles without duplicating trees).
4. **Selected Architecture — Hybrid Colony-Level Utility AI + Bounded Shallow HTN Task Decomposer + Event-Driven Critical Interrupts**:
   - **RimWorld's native Pawn AI** retains 100% control over per-pawn pathfinding, job reservation, hauling, building, cooking, tending, and tactical shooting.
   - **Utility AI Scorer** evaluates normalized `[0.0 .. 1.0]` need/opportunity curves weighted by the active **Strategic Profile** (`CA-G01`..`CA-G26`) and **Terminal Objective** to select top colony-level directives (e.g., *Expand Food Buffer*, *Stabilize Power Deficit*, *Advance Research Prerequisite*, *Upgrade Perimeter Defense*).
   - **Bounded Shallow HTN Decomposer** expands the winning directive (depth `<= 3`, max nodes evaluated per slice `<= 32`) into concrete, player-equivalent game actions (adjusting `Pawn_WorkSettings`, updating `Bill_Production` target counts, placing validated `GenConstruct` blueprints, or setting research).
   - **Event-Driven Reflex Layer** enqueues urgent interrupts (raids, fires, life-threatening bleeding, predator attacks) into a bounded deduplicating ring queue for capped `T0` processing without waiting for the strategic planner cycle.

### 4.2 The 12-Stage Pipeline

1. **Game State Observation**: Cursor-bounded incremental readers pull delta metrics from `Map.resourceCounter`, `mapPawns`, `listerBuildings`, `powerNetManager`, `ResearchManager`, and Harmony incident hooks (`<= MaxEntitiesScannedPerSlice` per slice; never full-map `250×250` cell scans in a single tick).
2. **Cached Colony State**: Preallocated `ColonyStateSnapshot` holds rolling summaries (nutrition days remaining, net power W, free beds, mood quartiles, wealth-to-defense ratio, untreated bleed count, medicine stock) tagged with staleness ticks.
3. **Strategic Goal Registry**: Data-driven catalog (`CA-G01`..`CA-G26` + terminal objectives) supplying utility weight vectors, target ratios, and capability prerequisites.
4. **Policy & Permission System**: Filters candidate domains against active mode (`Classic` / `Assisted` / `Observer` / `Experimenter`), risk tolerance, population cap, and the 9 observer permissions.
5. **Utility-Based Decision Scoring**: Deterministic response curves (linear, logistic, piecewise threshold with hysteresis) compute utility scores for each permitted domain.
6. **Bounded Hierarchical Planning**: Decomposes the top-scoring unmet directive into concrete preconditions and primitive commands within strict node (`<= 32`) and slice caps.
7. **Emergency Response**: Bounded `T0` queue (`<= MaxEventsProcessedPerTick`) + priority-preempting crisis flags overriding routine expansion during raids, fires, starvation (`< 1.0` day food), extreme temperature, or mass medical emergencies.
8. **Action Validation**: Dry-run checks (`GenConstruct.CanPlaceBlueprintAt(..., godMode: false)`, `recipe.AvailableOnNow`, `WorkTypeIsDisabled`, reachability, permission gates) capped per tick before any mutation.
9. **Game Action Execution**: Main-thread adapter applies at most `MaxMutationsPerTick` validated mutations per operational slice through public `Verse`/`RimWorld` APIs.
10. **Decision Explanation**: Appends a compact value record (`DecisionRecord`) to a fixed-capacity ring buffer (256 recent decisions + 128 significant milestones) using localization keys + numeric parameters — targeting zero steady-state per-tick string allocations (to be verified in `CA-004`).
11. **Persistence**: `ColonyAutonomyGameComponent` / `MapComponent` persists mode, active profiles, permissions, objective progress, backoff table, and compact history via `Verse.Scribe`, verified via round-trip save/load integrity checks (`CA-005`+).
12. **Performance Budgeting**: Enforces discrete per-tick entity/event/mutation caps plus per-tick and **per-frame cumulative** `Stopwatch.GetTimestamp()` ceilings, deferring unfinished `T1`–`T3` work across subsequent frames and recording worst-case `p99`/`max` latency telemetry.

### 4.3 Multi-Frequency Scheduling Model (Section 14.1)

*Note: Exact tick intervals and microsecond targets below are provisional design defaults (`60 ticks = 1 game second at 1x [60 TPS]`, `2,500 ticks = 1 game hour`, `60,000 ticks = 1 game day`; `NOT_TESTED`) to be calibrated via `CA-004`/`CA-005` benchmarking, staggered via modulo offsets, and gated by `MaxCumulativeAiWorkPerFrameUs` when `TicksPerFrame > 1`.*

| Tier | Trigger / Provisional Cadence | Responsibilities | Provisional Per-Slice & Structural Caps |
| :--- | :--- | :--- | :--- |
| **T0 — Critical Events** | Bounded deduplicating queue fed by Harmony event hooks + lightweight `60-tick` safety heartbeat | Draft/shelter on raid, rescue/tend bleeding pawns, extinguish indoor fires, halt forbidden suicide hauling | `<= 4` events/tick; target `<= 150 µs` (`p99` monitored) |
| **T1 — Operational Management** | Staggered `250–500 ticks` (~4.2–8.3 s at `1x` [60 TPS]; ~1.4–2.8 s at `2x` [180 TPS]; ~0.7–1.4 s at `3x` [360 TPS] if sustained) | Work priority rebalancing, production/cooking bill thresholds, medical care levels, prisoner/animal upkeep, unforbidding safe resources | `<= 2` mutations/tick; target `<= 100 µs` per slice |
| **T2 — Strategic Planning** | Staggered `2,500–5,000 ticks` (1–2 in-game hours) | Room/building expansion blueprints, research project selection, trade/caravan readiness, strategic phase transitions, terminal objective check | `<= 32` HTN nodes & `<= 1` spatial placement/tick; target `<= 500 µs` amortized |
| **T3 — Social & Analytics** | `15,000 ticks` (6 in-game hours) or on-demand when Observer panel opens | Mood trend aggregation, social/genealogy snapshot, wealth/defense curve | Cursor-chunked; target `<= 300 µs` (skipped if Observer closed & not needed) |
| **T4 — Historical Records** | Significant events only (births, deaths, raids, research completions, phase shifts) | Append compact event struct to bounded timeline | Fixed ring append; target `<= 50 µs` on event |
| **T5 — Observer Visualization** | **Only while Observer window is open** (throttled to `2–4 Hz` data refresh) | Format localized `DecisionRecord` strings and render charts | `0 µs` when closed |

### 4.4 Failure Handling, Backoff, and Explainability (Sections 14.2 & 14.3)
- **Failure & Stuck-State Prevention**: Every action template keys a bounded `FailureBackoffTable` (`(ActionKind, TargetKey) -> (FailCount, NextRetryTick, LastFailureCode)`). Rejected actions back off exponentially (`250 → 1,000 → 5,000 → 30,000` ticks) and trigger alternative decomposition (e.g., if `PlaceBlueprint(SolarGenerator)` fails for missing `ComponentIndustrial`, spawn an upstream *Acquire/Craft Components* subgoal or switch to wood/wind fallback rather than retrying every cycle).
- **Contradiction Detection**: The Goal Registry detects conflicting profile/permission pairs (e.g., `CA-G17 Raider Society` selected while `Offensive operations` permission is `DENIED`) and surfaces an explicit structured constraint notice in the Decision Inspector while falling back safely to defensive survival.
- **Compact Structured `DecisionRecord`**:
  - Fields: `Tick`, `ObjectiveId`, `ProfileId`, `TriggerConditionCode`, `ChosenActionCode`, `TargetSummary`, `UtilityScore` (`float`), `ActiveConstraintsMask`, `TopRejectedAlternativeCode`, `TopRejectedScore`, `ExecutionOutcome` (`Applied`, `BlockedByPermission`, `BlockedByResource`, `ValidationFailed`).
  - Formatted into human-readable English or Russian prose **lazily at UI render time** only when inspected.

---

## 5. Core Component 3: Observer Mode, Permissions, and Localization (Section 19)

### 5.1 Four Operating Modes
1. **Classic Mode**: Autonomous Colony controller completely inactive (`0` AI tick work); standard manual RimWorld gameplay.
2. **Assisted Mode**: Player retains strategic direction; AI manages only player-checked operational subsystems (e.g., work priorities, bills, medical triage, agriculture).
3. **Observer Mode**: Colony runs autonomously under a selected **Primary Strategic Profile** (`CA-G01`..`CA-G26`), optional **Secondary Profile**, and **Terminal Objective**; player observes and may intervene or pause/override at any tick.
4. **Experimenter Mode**: Explicitly opt-in sandbox mode permitting scenario/condition injections; clearly tagged in UI and save metadata (`isExperimentalSession = true`) so experimental runs are never confused with legitimate autonomous gameplay.

### 5.2 Conservative 9-Category Permission Matrix
High-impact and irreversible capabilities default to **`DENIED` (`false`)** or conservative bounds until explicitly authorized by the observer:

| Permission Category | Default in `Observer Mode` | Rationale |
| :--- | :--- | :--- |
| `Recruitment` | `ALLOWED` (up to `PopulationTarget` & device cap) | Essential for colony continuity, bounded by sustainability cap. |
| `Trade` | `ALLOWED` (visitor/orbital within reserve floors) | Legitimate economy; pauses if player opens `TradeSession` manually. |
| `Diplomacy` | `CONSERVATIVE` (defensive/goodwill gifts allowed; declaring war `DENIED`) | Prevents unprompted faction hostility spirals. |
| `Expeditions` | `DENIED` by default (opt-in; auto-requested by nomadic/odyssey profiles) | Splitting pawns off-map carries high wipe risk without explicit consent. |
| `Offensive operations` | `DENIED` by default | Raiding external settlements requires explicit observer authorization. |
| `Genetic modification` | `DENIED` by default (opt-in for `CA-G19`/`CA-G21`) | Irreversible xenogerm/gene implantation on colonists. |
| `Ideological changes` | `DENIED` by default (fluid reform requires opt-in) | Prevents unintended rewriting of player-crafted ideoligions. |
| `Relocation` | `DENIED` by default | Abandoning a home map / gravship permanent departure is high-impact. |
| `Irreversible endgame events` | **`DENIED` (Hard Gate — Always Requires Explicit Confirmation)** | Ship launch, Royal Ascent, Archonexus sale, Void Awakening, Mechhive destruction. |

### 5.3 Mobile Touch UI & Localization
- **Mobile UI Ergonomics**: Designed for Port17's fixed-scale window fitter (`mobile/Fit.cs`) and `TapAssist.cs`: minimum touch control height `>= 36 px` (`>= 5.5 mm` physical), kinetic-scroll lists, zero hover-only tooltips, and camera-cutout-safe margins.
- **Localization**: All UI labels, profile titles, terminal objectives, and decision explanation templates use RimWorld `Languages/English/Keyed/` and `Languages/Russian/Keyed/` XML keys (`CA.Mode.*`, `CA.Profile.*`, `CA.Objective.*`, `CA.Explain.*`) rather than hardcoded C# strings.

---

## 6. Long-Term Research Isolation: Artificial Society (`CA-014`, Section 20)

To ensure `CA-001`..`CA-013` architectural choices do not block `CA-014` (`Artificial Society`) while protecting core mobile performance:

1. **Decision Source Abstraction**: `ColonyAutonomy.Core` treats the active `StrategicDirectiveProvider` as an interface. In `CA-004`..`CA-013`, directives come from the observer-selected `StrategicProfile`. In `CA-014`, an experimental `EmergentSocietyDirectiveProvider` can compute collective directives from aggregated colonist trait/ideology/relationship weights and leadership roles without rewriting validation or game adapters.
2. **Strict Fidelity Boundary**: Local colony maps simulate individual colonists via RimWorld's pawn engine; **off-map world settlements must never be simulated at pawn-level fidelity** (any future multi-settlement experimentation must use low-frequency abstract macro-state updates).
