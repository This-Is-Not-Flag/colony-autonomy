# ColonyAutonomy.Core — Public Planner API & CA-005 Adapter Integration Contract (`CA-004`)

- **Document Status**: Implemented & Verified on Remote Clean-Room `.NET 10` Host (`REMOTE_VERIFIED`; RimWorld 1.7 / Android Runtime Execution Remains `LOCAL_REQUIRED` for `CA-005`)
- **Related Documents**: [`SYSTEM_ARCHITECTURE.md`](SYSTEM_ARCHITECTURE.md), [`ADR-0003`](../decisions/ADR-0003-runtime-and-mod-integration-boundary.md), [`ADR-0004`](../decisions/ADR-0004-lightweight-hybrid-ai-architecture.md), [`STRATEGIC_PROFILE_CATALOG.md`](../objectives/STRATEGIC_PROFILE_CATALOG.md), [`TERMINAL_OBJECTIVES.md`](../objectives/TERMINAL_OBJECTIVES.md), [`CA-004.md`](../reports/CA-004.md)

---

## 1. Boundary Scope & Pinned Toolchain

`ColonyAutonomy.Core` (`src/ColonyAutonomy.Core/ColonyAutonomy.Core.csproj`) is the game-independent `.NET 10` (`net10.0`) colony-level planning engine authorized by `CA-004` (`#4`).

- **Clean-Room Isolation**: Zero references to `Assembly-CSharp.dll`, `Waylith.dll`, `0Harmony.dll`, `Verse`, or `RimWorld`; zero LLM/ML runtimes; zero external inference APIs; zero mandatory network access.
- **Pinned Toolchain & Dependencies**:
  - [`global.json`](../../src/ColonyAutonomy.Core/global.json): `.NET SDK 10.0.100` (`rollForward: latestFeature`, `allowPrerelease: false`).
  - `ColonyAutonomy.Core` & `ColonyAutonomy.Core.Benchmarks`: **zero NuGet package dependencies** (standard `.NET 10` BCL only).
  - `ColonyAutonomy.Core.Tests`: pinned `Microsoft.NET.Test.Sdk` (`17.14.1`), `xunit` (`2.9.3`), and `xunit.runner.visualstudio` (`3.1.4`) with `RestorePackagesWithLockFile=true` and committed [`packages.lock.json`](../../tests/ColonyAutonomy.Core.Tests/packages.lock.json) verified via `dotnet restore --locked-mode`.
  - **Externalized Build Artifacts**: `Directory.Build.props` redirects all `bin/` and `obj/` outputs (`UseArtifactsOutput=true`) to `$RUNNER_TEMP/colony-autonomy-dotnet` (CI) or `/tmp/colony-autonomy-dotnet` (local/remote VM) so compiled `.dll`/`.pdb` binaries never pollute the clean-room Git working tree.

---

## 2. Public Namespace & Boundary Type Inventory

| Namespace | Key Public Types | Responsibility |
| :--- | :--- | :--- |
| `ColonyAutonomy.Core.Primitives` | `WorldId`, `MapId`, `SnapshotGeneration`, `CommandId`, `ActionSignatureKey`, `ProfileId`, `ObjectiveId`, `DirectiveDomain`, `DirectiveDomainMask`, `ColonyCapabilityFlags` | Strongly typed stable identifiers, capability/DLC bitmasks, and canonical `CA-G01`..`CA-G26` / `CA-OBJ-*` identifiers. |
| `ColonyAutonomy.Core.State` | `ObservedValue<T>`, `MetricState`, `ObservationIssue`, `SnapshotHeader`, `ColonyStateSnapshot`, `PopulationMetrics`, `ResourceMetrics`, `InfrastructureMetrics`, `SafetyMetrics`, `PawnObservationSample`, `IncrementalColonistObserver` | Immutable value-type colony snapshot with explicit `Unknown`/`Unavailable`/staleness semantics and `O(k)` cursor-bounded colonist scanning. |
| `ColonyAutonomy.Core.Policy` | `AutonomyOperatingMode`, `PermissionCategory`, `RiskToleranceLevel`, `ColonyPolicyConfig`, `ManualOverrideState`, `PolicyConstraintFlags`, `PolicyGateVerdict`, `PolicyEvaluator` | Operating modes (`Classic`, `Assisted`, `Observer`, `Experimenter`), 9-category conservative permission gates, manual domain lockouts, and emergency stop controls. |
| `ColonyAutonomy.Core.Profiles` | `StrategicProfileMetadata`, `StrategicProfileCatalog` | Preserves all 26 canonical `CA-G01`..`CA-G26` profile entries and metadata; provides concrete `CA-004` directive weight vectors for `CA-G01` (`Survival`) and illustrative `CA-G06` (`Military Power`), plus bounded secondary-profile blending (`0.0..0.45`). |
| `ColonyAutonomy.Core.Scoring` | `CurveShape`, `ResponseCurve`, `DirectiveSpecification`, `ActiveDirectiveCommitment`, `ScoredDirectiveCandidate`, `UtilityScorer` | Finite normalized `[0.0, 1.0]` response curves, hysteresis enter/exit deadbands, minimum commitment windows, contradiction detection, and deterministic safety-rank tie-breaking. |
| `ColonyAutonomy.Core.Planning` | `HtnPlannerLimits`, `HtnPrimitiveSpec`, `HtnMethodSpec`, `HtnTaskNode`, `HtnTaskNetwork`, `HtnResumeCursor`, `HtnPlanOutcome`, `BoundedHtnDecomposer`, `FailureBackoffEntry`, `FailureBackoffTable` | Bounded shallow HTN task decomposition (`MaxDepth <= 3`, `MaxExpandedNodesPerSlice <= 32` safe defaults), stack-ancestry cycle pruning, material-shortage fallbacks, cooperative cancellation, resumable root-method cursor, and `250 -> 1,000 -> 5,000 -> 30,000` tick exponential failure backoff. |
| `ColonyAutonomy.Core.Commands` | `CommandKind`, `WorkFocusTarget`, `MutationCostClass`, `CommandDeliverySemantics`, `StateGuardKind`, `ExpectedStateGuard`, `PreconditionValidationStatus`, `CommandPrecondition`, `ProposedCommand`, `ActionFeedbackOutcome`, `ActionExecutionFeedback` | Typed, side-effect-free high-level command proposals and fail-closed execution-boundary preconditions (`ValidateAtExecutionBoundary`). |
| `ColonyAutonomy.Core.Scheduling` | `CriticalEventKind`, `ColonyCrisisFlags`, `CriticalEvent`, `CriticalEventQueue`, `ScheduleTier`, `PlannerScheduleConfig`, `PlannerBudgetConfig` | Staggered `T0`–`T5` multi-frequency scheduling, bounded deduplicating `CriticalEventQueue` (`Capacity = 32` with sticky crisis overflow flags), and structural/monotonic-clock slice budgets. |
| `ColonyAutonomy.Core.Diagnostics` | `BoundedRingBuffer<T>`, `DecisionOutcome`, `DecisionRecord`, `HistoricalMilestoneKind`, `HistoricalMilestoneRecord`, `DecisionExplanationFormatter` | Zero-allocation hot-path structured decision (`256`) and milestone (`128`) ring buffers with lazy human-readable formatting (`DecisionExplanationFormatter`). |
| `ColonyAutonomy.Core.Persistence` | `PlannerPersistentStateDto` | Versioned (`SchemaVersion = 1`), game-save-independent JSON/DTO persistence contract for bounded planner state. |
| `ColonyAutonomy.Core.Abstractions` | `IMonotonicClock`, `SystemStopwatchClock`, `DeterministicFakeClock`, `IGameWorldReader`, `IGameCommandExecutor`, `IStrategicDirectiveWeightProvider` | Injectable clock and clean-room ports separating `ColonyAutonomy.Core` from `ColonyAutonomy.Game` (`CA-005`) and future `CA-014` research directive sources. |
| `ColonyAutonomy.Core.Engine` | `ColonyPlannerEngine`, `TickStepSummary`, `SocialAnalyticsSummary` | Top-level deterministic single-tick coordinator (`StepTick`) with preallocated scratch buffers (`0 B/tick` steady-state managed heap allocation). |
| `ColonyAutonomy.Core.Simulation` | `SyntheticWorkloadDescriptor`, `ScenarioRunMetrics`, `SyntheticScenarioHarness` | Deterministic synthetic scenario generator and replay verifier across `3 / 10 / 30 / 50 / 100 / 200`-pawn descriptors. |

---

## 3. Core Architectural Invariants

### 3.1 Unknown vs. Zero Metric Semantics & Bounded Observation
- Default `default(ObservedValue<T>)` has `State == MetricState.Unknown` (`IsKnown == false`). `ObservedValue.Known(float, long)` rejects `NaN` and `±Infinity` at construction, and `TryGetFresh(currentTick, maxStalenessTicks, out value, out issue)` rejects `Unknown`, `Unavailable`, `Stale`, `FutureTimestamp`, and `NonFinite` samples fail-closed.
- If critical survival metrics (`NutritionDaysRemaining`, `LivingColonists`, safety counts) are `Unknown` or `Stale`, `ColonyPlannerEngine` emits **zero** executable mutations and records `DecisionOutcome.BlockedByStaleOrUnknownState` instead of treating missing data as `0.0` food and triggering false starvation actions.
- `IncrementalColonistObserver` scans at most `maxEntitiesPerSlice` pawns per slice (default `16`) using a persistent cursor and withholds partial aggregates (`MetricState.Unknown`) until at least one complete roster pass finishes, keeping per-slice work `O(1)` with respect to total colony population (`3` to `200+` pawns).

### 3.2 Operating Modes, Conservative Permissions & Non-Bypassable Emergency Gates
- **`Classic`**: Fast-exits immediately in `StepTick` with zero scoring, zero queued events, and zero proposals.
- **`Assisted`**: Runs scoring and HTN decomposition but marks every emitted proposal `CommandDeliverySemantics.AdvisorySuggestionOnly` (`IsExecutableMutation == false`).
- **`Observer`**: Emits `ExecutableInObserverMode` proposals strictly within active `PermissionCategory` grants and runtime `ColonyCapabilityFlags`. Conservative defaults (`ColonyPolicyConfig.CreateConservativeObserverDefaults()`) deny `Recruitment`, `Trade`, `Diplomacy`, `Expeditions`, `OffensiveOperations`, `GeneticModification`, `IdeologicalChanges`, `Relocation`, and `IrreversibleEndgameEvents`.
- **`Experimenter`**: Identical legitimate-mechanics validation as `Observer` (zero resource spawning or instant-completion cheats) while tagging proposals and `DecisionRecord` entries with `IsExperimentalSessionTagged = true`.
- **Hard Safety Invariant**: `T0` critical events (`EvacuationRequested`, `EndgameActivationRequested`, `HostileThreatDetected`, `LifeThreateningInjury`, `IndoorFireDetected`) pass through `PolicyEvaluator.EvaluateActionGate`. An emergency **never** overrides an explicit user permission denial, manual domain override, emergency stop, missing runtime capability, or the `IrreversibleEndgameHardGate`.

### 3.3 Deterministic Operation Budgets vs. Cooperative Wall-Clock Budgets
- **Deterministic Operation Mode (`EnableWallClockDeferral = false`, default for replay and tests)**: Every slice is bounded exclusively by deterministic structural counters (`MaxEventsProcessedPerTick = 4`, `MaxEntitiesScannedPerSlice = 16`, `MaxHtnNodesPerSlice = 32`, `MaxLightweightMutationsPerTick = 2`, `MaxSpatialMutationsPerTick = 1`). Identical snapshot/event streams produce bit-identical `ProposedCommand` and `DecisionRecord` sequences regardless of host CPU speed.
- **Cooperative Runtime Mode (`EnableWallClockDeferral = true`)**: Before executing non-critical `T1`..`T3` slices, `ColonyPlannerEngine` checks `IMonotonicClock` against `MaxTickSliceMicroseconds` (default `250 us`) and `MaxCumulativeFrameMicroseconds` across multiple ticks sharing the same `frameId` (default `750 us` at 3x simulation speed).
- **Explicit Wall-Clock Limitation**: Because wall-clock readings depend on hardware speed and OS scheduling jitter, enabling `EnableWallClockDeferral = true` can shift *which tick* executes a deferred `T1`..`T3` slice (`DeferredByWallClock = true`), altering tick-exact replay alignment while preserving all safety preconditions. Furthermore, cooperative slicing **cannot** hard-preempt a synchronous RimWorld engine method once invoked on the main thread; spatial/reachability work is bounded structurally by capping `SpatialOrReachabilityQuery` proposals to `<= 1` on `T2` strategic ticks only (`0` on `T1` operational ticks).

---

## 4. Concrete C# Usage Example

```csharp
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Simulation;
using ColonyAutonomy.Core.State;

// 1. Configure conservative Observer policy under CA-G01 (Survival)
ColonyPolicyConfig policy = ColonyPolicyConfig.CreateConservativeObserverDefaults(
    primaryProfile: ProfileId.Survival,
    terminalObjective: ObjectiveId.IndefiniteDevelopment);

var planner = new ColonyPlannerEngine(initialPolicy: policy);

// 2. Capture immutable main-thread snapshot (or synthetic snapshot in tests)
ColonyStateSnapshot snapshot = SyntheticScenarioHarness.CreateSnapshot(
    worldId: new WorldId(1),
    mapId: new MapId(1),
    generation: new SnapshotGeneration(1),
    gameTick: 233, // T1 operational slice due ((233 + 17) % 250 == 0)
    livingColonists: 8,
    nutritionDays: 2.5f,
    enclosedBeds: 8);

// 3. Step one simulation tick (zero steady-state heap allocations)
TickStepSummary summary = planner.StepTick(in snapshot, frameId: 100);

// 4. Revalidate and dispatch proposals on the main game thread
foreach (ref readonly ProposedCommand proposal in planner.LastStepProposals)
{
    if (!proposal.IsExecutableMutation)
    {
        // Assisted mode advisory suggestion only — render in UI, do not mutate game state
        continue;
    }

    PreconditionValidationStatus check = proposal.Precondition.ValidateAtExecutionBoundary(
        in proposal,
        in snapshot,
        planner.Policy,
        planner.ManualOverride);

    if (check == PreconditionValidationStatus.ValidForExecution)
    {
        // Execute legitimate RimWorld action (godMode == false) in ColonyAutonomy.Game (CA-005)
        planner.RecordCommandFeedback(new ActionExecutionFeedback(
            proposal.Id,
            proposal.Signature,
            ActionFeedbackOutcome.Succeeded,
            snapshot.Header.GameTick));
    }
}

// 5. Lazy formatting only when Observer Decision Inspector UI is open
if (planner.DecisionLedger.Count > 0)
{
    string inspectorLine = DecisionExplanationFormatter.FormatCompactSummary(planner.DecisionLedger.Latest);
}
```

---

## 5. Mandatory `CA-005` Game Adapter Execution-Boundary Contract (`ColonyAutonomy.Game`)

When implementing `IGameWorldReader` and `IGameCommandExecutor` in `ColonyAutonomy.Game` (`CA-005`), the game integration adapter **must** enforce all six rules below:

1. **Single-Threaded Main-Thread Affinity**: Both `IGameWorldReader.CaptureSnapshotSlice` and `IGameCommandExecutor.ValidateAndExecuteOnMainThread` must execute exclusively on RimWorld's main simulation thread (`MapComponent.MapComponentTick` / `GameComponent.GameComponentTick`). Never read or mutate `Map`, `Pawn`, `Thing`, `ListerThings`, `Designator`, `ReservationManager`, or `ResearchManager` from background threads.
2. **Mandatory Execution-Boundary Revalidation**: Before invoking any RimWorld API for a `ProposedCommand`, the adapter **must** call `proposal.Precondition.ValidateAtExecutionBoundary(in proposal, in liveSnapshot, in livePolicy, in liveOverride)` against the *current* tick's `WorldId`, `MapId`, `SnapshotGeneration`, `ColonyCapabilityFlags`, `ColonyPolicyConfig`, and `ManualOverrideState`. If it returns anything other than `PreconditionValidationStatus.ValidForExecution`, drop the proposal without mutating game state and report `ActionFeedbackOutcome.FailedStalePrecondition` (or `FailedPermissionDenied` / `FailedCapabilityUnavailable`).
3. **Advisory Isolation (`Assisted` Mode)**: Proposals with `DeliveryMode == CommandDeliverySemantics.AdvisorySuggestionOnly` (`proposal.IsExecutableMutation == false`) must **never** be dispatched to mutating RimWorld APIs.
4. **Legitimate Gameplay Mechanics Only (`DebugSettings.godMode == false`)**: Map `CommandKind` proposals exclusively onto legitimate player-equivalent designations, work priorities (`Pawn_WorkSettings.SetPriority`), bills (`BillStack`), zones (`Zone_Growing`), blueprints (`GenConstruct.PlaceBlueprintForBuild`), and drafting/area assignments. Never spawn items, complete construction/research instantaneously, or bypass prerequisites.
5. **Failure Feedback Loop**: Report every rejected placement, missing material/skill prerequisite, or engine rejection back via `ColonyPlannerEngine.RecordCommandFeedback(...)` so `FailureBackoffTable` escalates `250 -> 1,000 -> 5,000 -> 30,000` tick backoff instead of retrying impossible actions.
6. **World / Map Transition & Scribe Persistence**:
   - Call `planner.BindNewWorldOrMap(worldId, mapId)` whenever the active colony map or loaded save changes so stale commitments, resume cursors, queued events, and cooldowns cannot leak across maps or saves.
   - Persist `planner.ExportPersistentState()` (`PlannerPersistentStateDto`, `SchemaVersion = 1`) inside a `GameComponent.ExposeData()` block (or clean sidecar fields) so disabling/removing the mod leaves vanilla RimWorld saves intact.

---

## 6. Extension Path for `CA-006`..`CA-014`

- **`CA-006` (Goal Registry & Full Strategic Catalog)**: Populate data-driven directive weight vectors, terminal objective progress evaluators, and conflict-resolution rules for the remaining catalog entries (`CA-G02`..`CA-G05`, `CA-G07`..`CA-G26`) in `StrategicProfileCatalog` without duplicating `UtilityScorer` or `BoundedHtnDecomposer`.
- **`CA-007`..`CA-010` (Expanded Colony Domains & DLC Strategies)**: Register additional `DirectiveDomain`, `CommandKind`, and declarative `HtnTaskNode` subtrees gated by `ColonyCapabilityFlags` (`DlcRoyalty`, `DlcIdeology`, `DlcBiotech`, `DlcAnomaly`, `DlcOdyssey`) while preserving `MaxDepth <= 3` and `MaxExpandedNodesPerSlice <= 32`.
- **`CA-014` (Artificial Society Research)**: Inject experimental decentralized/emergent utility weights through `IStrategicDirectiveWeightProvider` without altering `PolicyEvaluator`, `CommandPrecondition`, or main-thread execution safety.
