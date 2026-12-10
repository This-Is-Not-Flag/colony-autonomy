# ADR-0004: Hybrid Utility AI + Bounded Shallow HTN + Multi-Frequency Tick Scheduler

- **Status**: Accepted (`CA-001` / `CA-001-R3`)
- **Date**: `2026-12-10`
- **Milestone**: `CA-001`

## Decision

Adopt a **three-layer in-process deterministic AI architecture** operating strictly at the **colony-management altitude** (reusing RimWorld's built-in `ThinkNode`/`JobGiver` pawn AI for individual pawn behavior):

1. **Event-Driven Reflex Interrupts (`T0`)** for immediate crises (raids, indoor fires, life-threatening bleeding).
2. **Data-Driven Utility AI Scorer (`T1`/`T2`)** evaluating continuous colony state metrics through parameterized response curves defined by the active **Strategic Profile** (`CA-G01`..`CA-G26`) and **Terminal Objective**.
3. **Bounded Shallow HTN Task Decomposer (`depth <= 3`, `nodes <= 32`)** translating the highest-utility directive into validated player-equivalent game actions, governed by a **multi-frequency staggered tick scheduler**, **exponential failure backoff**, and a **hard microsecond slice budget**.

## Context

Colony Autonomy must support 26 distinct civilization development strategies (`CA-G01`..`CA-G26`), composable primary/secondary profiles, separate terminal objectives, genuine adaptation (including failure and recovery), and compact structured explanations — targeting `<= 5.0%` realized TPS regression and `<= 50.0 MiB` steady-state memory delta on mobile ARM64 CPUs, with **no LLM, no cloud API, and no ML runtime**. *(Note: `5%` of a nominal `3x` [`360` target TPS] tick interval is `~139 µs`, or `~278 µs` at `2x` [`180` target TPS], which serves only as an illustrative initial CPU-slice design heuristic rather than proof of a `<= 5%` realized TPS ceiling when tick-bound or running multiple ticks per frame.)*

## Alternatives Considered

1. **LLM / Small On-Device Language Model (`mushroomTW/RimAgent` / `zorrobyte/rimagent` pattern)**: Violates Section 11.1 (`<= 50 MiB` RAM ceiling makes even quantized 0.5B–1B SLMs infeasible; multi-second latency breaks real-time fast-forward simulation).
2. **26 Separate Procedural Strategy Scripts / State Machines**: Violates Section 17 (*"All strategic profiles should share the same lightweight planning core. Do not create 26 independent AI implementations"*), explodes maintenance cost, and makes primary + secondary profile blending impossible.
3. **Full GOAP / Unbounded HTN Search**: Arbitrary state-space search over RimWorld grid coordinates and item combinations risks worst-case frame-time spikes (`> 16.67 ms`) on 50–100 pawn colonies.
4. **Pure Utility AI Without Hierarchical Task Decomposition**: Scores desires well (e.g., *"Need Power = 0.92"*), but lacks multi-step prerequisite chaining (e.g., *Need Power → Check Research/Materials → Place Wind Turbine + Clear Wind Zone + Connect Conduit*). Combining Utility AI *selection* with a shallow, depth-bounded HTN *decomposer* bounds tree expansion (`depth <= 3`, `nodes <= 32`) with fixed preallocated working memory.

## Evidence

- Reference audit ([`AI_INTEGRATION_AUDIT.md`](../research/AI_INTEGRATION_AUDIT.md), `[SOURCE-INSPECTED]`):
  - `paul-freeman/rimworld-freewill` & `zorrobyte/rimagent/mod-steward` provide source-inspected precedent for periodic synchronous C# utility-scored work priorities and threshold-hysteresis stock rules (actual overhead under Colony Autonomy remains `NOT_TESTED` until measured).
  - `PortMobile.FrameRate` & `PortMobile.Perf` ([`PORT17_AUDIT.md`](../research/PORT17_AUDIT.md), `[AUTHOR-MEASURED]` upstream notes) report that main-thread single-core cycles dominate late-game 100-pawn `3x` simulation (`~1.82–1.93M cycles/tick`), motivating amortized staggered scheduling rather than per-tick world scans.

## Consequences

- **Single shared planning engine**: All 26 profiles (`CA-G01`..`CA-G26`) are declarative weight/policy/constraint definitions evaluated by one deterministic C# core.
- **Explicit discrete + cumulative work caps (`NOT_TESTED` design targets)**: Because cooperative `Stopwatch.GetTimestamp()` checks cannot preempt a synchronous main-thread RimWorld API call once invoked, the scheduler enforces discrete caps on per-tick game mutations (`MaxMutationsPerTick`), `T0` emergency event queue draining (`MaxEventsProcessedPerTick`), cursor-chunked snapshot traversal (`MaxEntitiesScannedPerSlice`), and per-frame cumulative AI execution (`MaxCumulativeAiWorkPerFrameUs` when `TicksPerFrame > 1`), validated against measured `p99`/`max` tick and frame latencies in `CA-004`/`CA-005`.
- **Preallocated structured explainability**: Decisions record `(SelectedDirective, UtilityScore, TopConstraint, TopRejectedAlternative, RejectedScore, Outcome)` into a fixed-capacity ring buffer, targeting zero steady-state heap allocations on hot tick paths (to be verified via `.NET 10` allocation assertions in `CA-004`).

## Risks

- A single expensive synchronous RimWorld call (e.g., `CanPlaceBlueprintAt` or `CanReach` on complex maps) could exceed a microsecond slice heuristic even when called once. *Mitigation*: Cap spatial queries to `<= 1` candidate placement check per strategic slice, pre-filter cells cheaply before invoking engine reachability, and gate `CA-005` on measured `p99_tick_overhead_us` / `max_tick_overhead_us` and `frame_time_ms` spike counts.
- Poorly tuned utility curves can cause oscillation ("thrashing" priorities or bills back and forth). *Mitigation*: Mandatory hysteresis deadbands, minimum commitment cooldowns on priorities/research, and `TargetCount` pause/unpause thresholds (e.g., pause at `100%`, resume at `70%`) tested via synthetic oscillation suites in `CA-004`.

## Reversibility

**High.** Response curves, profile weight vectors, HTN method tables, discrete work caps, and tick intervals are data-driven and independently tunable without altering `ColonyAutonomy.Game` adapters or save schemas.
