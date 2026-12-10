# ADR-0004: Hybrid Utility AI + Bounded Shallow HTN + Multi-Frequency Tick Scheduler

- **Status**: Proposed (`CA-001` Review)
- **Date**: `2026-12-10`
- **Milestone**: `CA-001`

## Decision

Adopt a **three-layer in-process deterministic AI architecture** operating strictly at the **colony-management altitude** (reusing RimWorld's built-in `ThinkNode`/`JobGiver` pawn AI for individual pawn behavior):

1. **Event-Driven Reflex Interrupts (`T0`)** for immediate crises (raids, indoor fires, life-threatening bleeding).
2. **Data-Driven Utility AI Scorer (`T1`/`T2`)** evaluating continuous colony state metrics through parameterized response curves defined by the active **Strategic Profile** (`CA-G01`..`CA-G26`) and **Terminal Objective**.
3. **Bounded Shallow HTN Task Decomposer (`depth <= 3`, `nodes <= 32`)** translating the highest-utility directive into validated player-equivalent game actions, governed by a **multi-frequency staggered tick scheduler**, **exponential failure backoff**, and a **hard microsecond slice budget**.

## Context

Colony Autonomy must support 26 distinct civilization development strategies (`CA-G01`..`CA-G26`), composable primary/secondary profiles, separate terminal objectives, genuine adaptation (including failure and recovery), and compact structured explanations — all within `<= 5%` TPS overhead (`~138 µs/tick` budget at 360 TPS) and `<= 50 MiB` memory on mobile ARM64 CPUs, with **no LLM, no cloud API, and no ML runtime**.

## Alternatives Considered

1. **LLM / Small On-Device Language Model (`mushroomTW/RimAgent` / `zorrobyte/rimagent` pattern)**: Violates Section 11.1 (`<= 50 MiB` RAM ceiling makes even quantized 0.5B–1B SLMs infeasible; multi-second latency breaks real-time 3× speed simulation).
2. **26 Separate Procedural Strategy Scripts / State Machines**: Violates Section 17 (*"All strategic profiles should share the same lightweight planning core. Do not create 26 independent AI implementations"*), explodes maintenance cost, and makes primary + secondary profile blending impossible.
3. **Full GOAP / Unbounded HTN Search**: Arbitrary state-space search over RimWorld grid coordinates and item combinations risks worst-case frame-time spikes (`> 16 ms`) on 50–100 pawn colonies.
4. **Pure Utility AI Without Hierarchical Task Decomposition**: Scores desires well (e.g., *"Need Power = 0.92"*), but lacks multi-step prerequisite chaining (e.g., *Need Power → Check Research/Materials → Place Wind Turbine + Clear Wind Zone + Connect Conduit*). Combining Utility AI *selection* with a shallow, depth-bounded HTN *decomposer* solves prerequisite chaining in microseconds with `O(1)` bounded memory.

## Evidence

- Reference audit ([`AI_INTEGRATION_AUDIT.md`](../research/AI_INTEGRATION_AUDIT.md)):
  - `paul-freeman/rimworld-freewill` & `zorrobyte/rimagent/mod-steward` demonstrate that utility-scored work priorities + threshold-hysteresis stock rules run synchronously in C# with negligible TPS impact.
  - `PortMobile.FrameRate` & `PortMobile.Perf` ([`PORT17_AUDIT.md`](../research/PORT17_AUDIT.md)) confirm main-thread single-core cycles dominate late-game 100-pawn 3× simulation (`~1.82–1.93M cycles/tick`), requiring amortized staggered scheduling rather than per-tick world scans.

## Consequences

- **Single shared planning engine**: All 26 profiles (`CA-G01`..`CA-G26`) are declarative weight/policy/constraint definitions evaluated by one deterministic C# core.
- **Guaranteed bounded latency**: `O(directives)` utility scoring + `<= 32`-node HTN expansion + cooperative slice yielding prevents AI-induced frame-time spikes.
- **Zero-allocation structured explainability**: Every decision naturally emits `(SelectedDirective, UtilityScore, TopConstraint, TopRejectedAlternative, RejectedScore, Outcome)` into a fixed ring buffer without verbose natural-language generation.

## Risks

- Poorly tuned utility curves can cause oscillation ("thrashing" priorities or bills back and forth). *Mitigation*: Mandatory hysteresis deadbands, minimum commitment cooldowns on priorities/research, and `TargetCount` pause/unpause thresholds (e.g., pause at `100%`, resume at `70%`) tested via synthetic oscillation suites in `CA-004`.

## Reversibility

**High.** Response curves, profile weight vectors, HTN method tables, and tick intervals are data-driven and independently tunable without altering `ColonyAutonomy.Game` adapters or save schemas.
