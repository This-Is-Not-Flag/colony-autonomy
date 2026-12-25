# ColonyAutonomy.Core — Public Planner API & CA-005 Adapter Integration Contract (`CA-004` / `CA-004-R1` / `CA-004-R2`)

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
| `ColonyAutonomy.Core.Primitives` | `WorldId`, `MapId`, `SnapshotGeneration`, `CommandId`, `AuthorityEpoch`, `ActionSignatureKey`, `ProfileId`, `ObjectiveId`, `DirectiveDomain`, `WorkFocusTarget`, `CommandKind`, `EnumValidation` | Strongly typed stable identifiers, authority epochs, canonical `CA-G01`..`CA-G26` / `CA-OBJ-*` codes, and zero-allocation enum range checks. |
| `ColonyAutonomy.Core.State` | `ObservedValue<T>`, `MetricState`, `ObservationIssue`, `ColonyCapabilityFlags`, `SnapshotHeader`, `ColonyStateSnapshot`, `PopulationMetrics`, `ResourceMetrics`, `InfrastructureMetrics`, `MedicalAndSafetyMetrics`, `PawnObservationSample`, `IncrementalColonistObserver` | Immutable value-type colony snapshot with explicit `Unknown`/`Unavailable`/staleness semantics, validated capability masks, and cursor-chunked colonist scanning (`MaxEntitiesScannedPerSlice`). |
| `ColonyAutonomy.Core.Policy` | `AutonomyOperatingMode`, `PermissionCategory`, `DirectiveDomainMask`, `ColonyPolicyConfig`, `ManualOverrideState`, `PolicyConstraintFlags`, `PolicyGateVerdict`, `PolicyEvaluator` | Operating modes (`Classic` inactive default, `Assisted`, `Observer`, `Experimenter`), 9-category conservative permission gates, fail-closed enum/mask/risk/opt-in validation, manual domain lockouts, and emergency stop controls. |
| `ColonyAutonomy.Core.Profiles` | `ProfileImplementationStatus`, `ProfileAvailabilityStatus`, `StrategicProfileMetadata`, `StrategicProfileWeights`, `StrategicProfileCatalog` | Preserves all 26 canonical `CA-G01`..`CA-G26` profile entries; provides operational weights ONLY for `CA-G01` (`Survival`) and illustrative `CA-G06` (`Military Power`), while explicitly marking and blocking the remaining 24 entries as `PlaceholderUnavailable` (`CA-006`/`CA-010`). |
| `ColonyAutonomy.Core.Scoring` | `ResponseCurveKind`, `ResponseCurve`, `DirectiveSpecification`, `ActiveDirectiveCommitment`, `ScoredDirectiveCandidate`, `UtilityScorer` | Finite normalized `[0.0, 1.0]` response curves, hysteresis enter/exit deadbands, minimum commitment windows, canonical directive risk floors, contradiction detection, and deterministic safety-rank tie-breaking. |
| `ColonyAutonomy.Core.Planning` | `HtnPlannerLimits`, `HtnPrimitiveSpec`, `HtnMethodSpec`, `HtnTaskNode`, `HtnTaskNetwork`, `HtnResumeCursor`, `HtnPlanOutcome`, `BoundedHtnDecomposer`, `FailureBackoffEntry`, `FailureBackoffTable` | Bounded shallow HTN task decomposition (`MaxDepth <= 3`, `MaxExpandedNodesPerSlice <= 32` safe defaults), stack-ancestry cycle pruning, canonical action floor enforcement, state-reconciled resumption cursor, cooldown-vs-failure sibling handling, and `250 -> 1,000 -> 5,000 -> 30,000` tick exponential failure backoff. |
| `ColonyAutonomy.Core.Commands` | `MutationCostClass`, `CommandDeliverySemantics`, `StateGuardKind`, `ExpectedStateGuard`, `CanonicalCommandSpec`, `CommandPolicyRegistry`, `PreconditionValidationStatus`, `CommandPrecondition`, `ProposedCommand`, `ActionFeedbackOutcome`, `FeedbackRejectionReason`, `ActionExecutionFeedback` | Typed, side-effect-free high-level command proposals, canonical command-kind risk/permission floors (`CommandPolicyRegistry`), fail-closed execution-boundary revalidation (`ValidateAtExecutionBoundary`), and single-use terminal feedback rejection reasons (`FeedbackRejectionReason`). |
| `ColonyAutonomy.Core.Scheduling` | `CriticalEventKind`, `ColonyCrisisFlags`, `CriticalEvent`, `CriticalEventQueue`, `ScheduleTier`, `PlannerScheduleConfig`, `PlannerBudgetConfig` | Staggered `T0`–`T5` multi-frequency scheduling, non-dropping `TryPeek` deduplicating `CriticalEventQueue` (`Capacity = 32` with sticky crisis overflow flags and T0 heartbeat rediscovery), and structural/monotonic-clock slice budgets. |
| `ColonyAutonomy.Core.Diagnostics` | `BoundedRingBuffer<T>`, `DecisionOutcome`, `DecisionRecord`, `HistoricalMilestoneKind`, `HistoricalMilestoneRecord`, `DecisionExplanationFormatter` | Zero-allocation steady-state structured decision (`256`) and milestone (`128`) ring buffers with lazy human-readable formatting (`DecisionExplanationFormatter`). |
| `ColonyAutonomy.Core.Persistence` | `PlannerPersistentStateDto` | Versioned (`SchemaVersion = 1`), game-save-independent DTO persistence contract preserving authority epoch, backoff entries, milestones, and pending `T0` critical events with fail-closed restore validation. |
| `ColonyAutonomy.Core.Abstractions` | `IMonotonicClock`, `SystemStopwatchClock`, `DeterministicFakeClock`, `IGameWorldReader`, `IGameCommandExecutor`, `IStrategicDirectiveWeightProvider` | Injectable clock and clean-room ports separating `ColonyAutonomy.Core` from `ColonyAutonomy.Game` (`CA-005`) and future `CA-014` research directive sources. |
| `ColonyAutonomy.Core.Engine` | `ColonyPlannerEngine`, `TickStepSummary`, `SocialAnalyticsSummary` | Top-level single-tick coordinator (`StepTick`), authority-epoch lifecycle manager, authoritative bounded proposal/feedback state table (`TryConsumeProposalForExecution`, `TryRecordCommandFeedback`), and per-game-tick accumulated budget tracker. |
| `ColonyAutonomy.Core.Simulation` | `SyntheticWorkloadDescriptor`, `SyntheticRunOutcome`, `SyntheticScenarioHarness` | Deterministic synthetic scenario generator and replay verifier across `3 / 10 / 30 / 50 / 100 / 200`-pawn descriptors. |

---

## 3. Core Architectural Invariants

### 3.1 Inactive Default, Unknown-vs-Zero Semantics & Bounded Incremental Observation
- **Safe Inactive Default**: Constructing `new ColonyPlannerEngine()` with no `initialPolicy` defaults to `AutonomyOperatingMode.Classic` (`ColonyPolicyConfig.CreateClassicDefaults()`). The planner emits zero proposals, rejects `EnqueueCriticalEvent`, and performs zero autonomous scoring until explicitly opted in by the observer (`Assisted`, `Observer`, or `Experimenter` with `ExplicitExperimenterOptIn = true`).
- **Unknown vs. Zero**: `default(ObservedValue<T>)` has `State == MetricState.Unknown` (`IsKnown == false`). `ObservedValue.Known` and `TryGetFresh` reject `Unknown`, `Unavailable`, undefined `MetricState` casts, `Stale`, `FutureTimestamp`, and `NaN`/`±Infinity` fail-closed. Missing survival metrics emit zero executable mutations (`DecisionOutcome.BlockedByStaleOrUnknownState`) rather than simulating `0.0` food.
- **Per-Slice Cap vs. Full-Cycle `O(N)` Observation Cost**: `IncrementalColonistObserver` scans at most `maxEntitiesPerSlice` pawns per slice (default `16`) and withholds partial aggregates until one full roster pass finishes. Per-slice observation work is bounded by `maxEntitiesPerSlice`, whereas **total observation work and refresh latency across a full population cycle scale linearly (`O(N)`, `ceil(N / 16)` slices)** up to `MaxMetricStalenessTicks`.

### 3.2 Fail-Closed Policy Validation, Canonical Command Floors & Non-Bypassable Emergency Gates
- **Fail-Closed Validation**: Both `ColonyPolicyConfig.ValidateAndClamp()` and direct `PolicyEvaluator.EvaluateActionGate(...)` calls reject undefined `AutonomyOperatingMode`, `DirectiveDomain`, `PermissionCategory`, `DirectiveDomainMask`, or `ColonyCapabilityFlags` values, uninitialized `ProfileId`/`ObjectiveId` structs, non-finite or out-of-range `RiskTolerance` (`[0.0, 1.0]`), non-finite or out-of-range `SecondaryProfileBlendWeight` (`[0.0, 0.5]`), non-finite or out-of-range `actionRiskLevel` (`[0.0, 1.0]`), and `Experimenter` mode without `ExplicitExperimenterOptIn = true`.
- **Canonical Action Registry (`CommandPolicyRegistry`)**: Every `CommandKind` (+ `WorkFocusTarget`) has a non-downgradable `CanonicalCommandSpec` defining minimum required permissions, capabilities, cost class, irreversible-endgame status, and `MinimumRiskLevel` (e.g., `0.05..0.15` for baseline survival/defense commands, `0.55` for `LaunchOffensiveExpedition`, `0.65` for `RelocateColonyEvacuation`, `0.75` for `TriggerIrreversibleEndgame`). Both proposal generation and execution-boundary validation enforce canonical floors and reject tampered proposals with downgraded permissions or risk (`MalformedProposalOrPolicy`).
- **Placeholder Strategic Profile Gating**: All 26 `CA-G01`..`CA-G26` identifiers are preserved, but only `CA-G01` (`Survival`, `OperationalCoreMvp`) and `CA-G06` (`Military Power`, `IllustrativeCoreMvp`) are operational in `CA-004`. Selecting any of the remaining 24 `PlaceholderUnavailable` profiles fails closed with `PolicyConstraintFlags.UnimplementedProfileUnavailable` and `DecisionOutcome.ContradictionFallback` (zero executable mutations, never silently impersonating `Survival`).
- **Non-Bypassable Emergency Gates**: `T0` critical events always pass through `PolicyEvaluator.EvaluateActionGate` with their canonical permissions and risk levels; emergencies **never** override observer permission denials, manual domain overrides, emergency stop, missing capabilities, or `IrreversibleEndgameHardGate`.

### 3.3 Authority Epochs, Authoritative Proposal/Feedback Ledger, Non-Dropping Queues & Per-Tick Budgets
- **Immediate Invalidation & Authority Epochs**: `UpdatePolicy`, `SetManualOverride`, `EngageEmergencyStop`, `ClearEmergencyStopAndResume`, `BindNewWorldOrMap`, and `RestorePersistentState` immediately clear `LastStepProposals` and advance `CurrentAuthorityEpoch` (`AuthorityEpoch`). Any proposal captured before a stop, mode/profile change, override, rebind, or restore is permanently rejected (`StaleAuthorityEpoch`), even if the engine later resumes or reverts to the earlier policy.
- **Authoritative Bounded Proposal & Single-Use Terminal Feedback Table (`DefaultProposalLedgerCapacity = 64`, `DefaultMaxFeedbackLatencyTicks = 600`)**:
  - Every genuinely emitted `ProposedCommand` is recorded in a preallocated fixed-capacity 64-entry lifecycle state table (`Issued -> ConsumedAwaitingFeedback -> TerminalFeedbackRecorded`) storing its exact emitted fields, `WorldId`, `MapId`, and `AuthorityEpoch`.
  - Unissued sequence numbers (`<= NextCommandSequence` allocated inside HTN before mutation-cap or branch filtering) fail closed with `MalformedProposalOrPolicy` (`FeedbackRejectionReason.UnknownOrUnissuedCommand`), and proposals evicted after `64` newer emissions fail closed with `AlreadyConsumedOrSuperseded` (`FeedbackRejectionReason.EvictedFromBoundedLedger`) — **never resurrected**, even if their standalone `CommandPrecondition` tick/generation window has not yet expired.
  - `TryRecordCommandFeedback` / `RecordCommandFeedback` accepts terminal execution feedback **at most once** per legitimately consumed (`ConsumedAwaitingFeedback`) current-world, current-map, current-epoch proposal still resident in the 64-entry table and reported within `[ConsumedAtTick, ConsumedAtTick + 600]` ticks (and while `LastProcessedTick <= ConsumedAtTick + 600`). Unconsumed commands, late feedback after stop/resume/policy-change/rebind/restore, expired feedback, and any second feedback report (whether identical or differing in tick/outcome) are rejected fail-closed without mutating `FailureBackoffTable`.
- **Manual Override Preservation Across Emergency Stop**: `EngageEmergencyStop` sets `IsEmergencyStopped = true` without overwriting `IsPausedByPlayer`, `OverriddenDomains`, or `OverrideExpiresAtTick`; `ClearEmergencyStopAndResume()` clears only `IsEmergencyStopped`, keeping active player pauses and per-domain lockouts intact.
- **Lossless Bounded `T0` Queue & Sticky-Crisis Heartbeat Recovery**: `StepTick` inspects queued `T0` events via `CriticalEventQueue.TryPeek` and checks `CancellationToken`, cooperative wall-clock budgets, `MaxEventsProcessedPerTick`, and `MaxLightweightMutationsPerTick` *before* dequeuing so deferred urgent events remain queued for deterministic retry. If a burst exceeds the 32-slot queue, sticky `ColonyCrisisFlags` remain raised and the `T0` safety heartbeat (`60` ticks) actively rediscovers and re-queues still-active crises until fresh snapshot metrics confirm resolution.
- **Accumulated Per-Game-Tick Operation & Cooperative Wall-Clock Budgets**:
  - `ColonyPlannerEngine` defaults `budget` to `PlannerBudgetConfig.CreateCooperativeRuntimeDefault()` (`EnableWallClockDeferral = true`, `250 us` tick slice / `750 us` cumulative `frameId` ceiling), while deterministic replay harnesses pass `PlannerBudgetConfig.CreateDeterministicDefault()` (`EnableWallClockDeferral = false`).
  - Consumed per-game-tick counters (`CurrentTickEventsDrained`, `CurrentTickLightweightMutations`, `CurrentTickSpatialMutations`, `CurrentTickHtnNodesExpanded`, `CurrentTickProposalsEmitted`, and `CurrentTickCumulativeMicroseconds`) accumulate across repeated same-tick `StepTick` invocations (such as mid-tick `T0` event drains) **independently of `frameId` transitions** and reset **only** at validated tick transitions, `BindNewWorldOrMap`, or `RestorePersistentState` (rejected snapshots and mid-tick stop/resume transitions cannot reset the active tick's consumed budgets). `TickStepSummary` reports per-invocation deltas while `CurrentTick*` exposes per-tick cumulative totals.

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

// 1. Engine starts inactive (Classic) until observer explicitly opts into Observer policy
var planner = new ColonyPlannerEngine();
ColonyPolicyConfig policy = ColonyPolicyConfig.CreateConservativeObserverDefaults(
    primaryProfile: ProfileId.Survival,
    terminalObjective: ObjectiveId.IndefiniteDevelopment);
planner.UpdatePolicy(in policy, currentTick: 0);

// 2. Capture immutable main-thread snapshot (or synthetic snapshot in tests)
ColonyStateSnapshot snapshot = SyntheticScenarioHarness.CreateSnapshot(
    worldId: new WorldId(1),
    mapId: new MapId(1),
    generation: new SnapshotGeneration(1),
    gameTick: 233, // T1 operational slice due ((233 + 17) % 250 == 0)
    livingColonists: 8,
    nutritionDays: 2.5f,
    enclosedBeds: 8);

// 3. Step one simulation tick (0 B/tick steady-state managed heap allocation)
TickStepSummary summary = planner.StepTick(in snapshot, frameId: 100);

// 4. Consume, revalidate, and dispatch proposals once on the main game thread
ReadOnlySpan<ProposedCommand> proposals = planner.LastStepProposals;
for (int i = 0; i < proposals.Length; i++)
{
    ProposedCommand proposal = proposals[i];
    if (!proposal.IsExecutableMutation)
    {
        // Assisted mode advisory suggestion only — render in UI, never mutate game state
        continue;
    }

    // Atomically checks AuthorityEpoch, WorldId/MapId/Generation, canonical risk/permissions,
    // state guard, AND marks proposal.Id consumed so duplicate/stale replay is impossible.
    PreconditionValidationStatus check = planner.TryConsumeProposalForExecution(in proposal, in snapshot);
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

## 5. Mandatory `CA-005` Game Adapter Execution-Boundary & Idempotency Contract (`ColonyAutonomy.Game`)

When implementing `IGameWorldReader` and `IGameCommandExecutor` in `ColonyAutonomy.Game` (`CA-005`), the game integration adapter **must** enforce all seven rules below:

1. **Single-Threaded Main-Thread Affinity**: Both `IGameWorldReader.CaptureSnapshotSlice` and `IGameCommandExecutor.ValidateAndExecuteOnMainThread` must execute exclusively on RimWorld's main simulation thread (`MapComponent.MapComponentTick` / `GameComponent.GameComponentTick`).
2. **Atomic Single-Consumption & Authority-Epoch Revalidation**: Before invoking any mutating RimWorld API for a `ProposedCommand`, the adapter **must** call `planner.TryConsumeProposalForExecution(in proposal, in liveSnapshot)` (which verifies `CommandPolicyRegistry` canonical floors, `CurrentAuthorityEpoch`, bound `WorldId`/`MapId`/`LastAcceptedGeneration`, `Policy`, `ManualOverride`, and `ExpectedStateGuard`, and atomically marks `proposal.Id` consumed). If the status is anything other than `PreconditionValidationStatus.ValidForExecution` (including `AlreadyConsumedOrSuperseded`, `StaleAuthorityEpoch`, `PolicyOrPermissionRevoked`, or `MalformedProposalOrPolicy`), drop the proposal without mutating game state.
3. **Trusted Proposal Origin & No Field Downgrading**: Adapters must only consume `ProposedCommand` values emitted by the bound `ColonyPlannerEngine` instance in the current authority epoch and must never synthesize or downgrade `RequiredPermissions`, `RequiredCapabilities`, `IsIrreversibleEndgameAction`, or `ActionRiskLevel`.
4. **Advisory Isolation (`Assisted` Mode)**: Proposals with `DeliveryMode == CommandDeliverySemantics.AdvisorySuggestionOnly` (`proposal.IsExecutableMutation == false`) must **never** be dispatched to mutating RimWorld APIs.
5. **Legitimate Gameplay Mechanics Only (`DebugSettings.godMode == false`)**: Map `CommandKind` proposals exclusively onto legitimate player-equivalent designations, work priorities (`Pawn_WorkSettings.SetPriority`), bills (`BillStack`), zones (`Zone_Growing`), blueprints (`GenConstruct.PlaceBlueprintForBuild`), and drafting/area assignments.
6. **Single-Use Bound Feedback Identity Loop**: Report terminal execution outcomes at most once per consumed proposal via `planner.TryRecordCommandFeedback(...)` or `planner.RecordCommandFeedback(new ActionExecutionFeedback(proposal.Id, proposal.Signature, outcome, currentTick))` using the exact `proposal.Id` and `proposal.Signature` emitted by the planner within `DefaultMaxFeedbackLatencyTicks` (`600` ticks) while the entry remains resident in the `64`-slot proposal ledger. Unissued, evicted, unconsumed, post-stop/post-rebind/post-restore, signature-mismatched, expired, or duplicate feedback reports fail closed without mutating `FailureBackoffTable`.
7. **World / Map Transition & Scribe Persistence**:
   - Call `planner.BindNewWorldOrMap(worldId, mapId)` whenever the active colony map or loaded save changes so prior epochs, commitments, resume cursors, queued events, and cooldowns are invalidated immediately.
   - Persist `planner.ExportPersistentState()` (`PlannerPersistentStateDto`, `SchemaVersion = 1`) inside a `GameComponent.ExposeData()` block; calling `planner.RestorePersistentState(dto)` advances `CurrentAuthorityEpoch` so pre-load in-memory proposals cannot replay after load.

---

## 6. Extension Path for `CA-006`..`CA-014`

- **`CA-006` (Goal Registry & Full Strategic Catalog)**: Implement declarative weight vectors, terminal objective progress evaluators, and conflict-resolution rules for the remaining base-game catalog entries (`CA-G02`..`CA-G05`, `CA-G07`..`CA-G10`) in `StrategicProfileCatalog`, transitioning them from `ProfileImplementationStatus.PlaceholderUnavailable` to operational status without duplicating `UtilityScorer` or `BoundedHtnDecomposer`.
- **`CA-007`..`CA-010` (Expanded Colony Domains & DLC Strategies)**: Register additional `DirectiveDomain`, `CommandKind` (`CommandPolicyRegistry`), and declarative `HtnTaskNode` subtrees gated by `ColonyCapabilityFlags` (`DlcRoyalty`, `DlcIdeology`, `DlcBiotech`, `DlcAnomaly`, `DlcOdyssey`) while preserving `MaxDepth <= 3` and `MaxExpandedNodesPerSlice <= 32`.
- **`CA-014` (Artificial Society Research)**: Inject experimental decentralized/emergent utility weights through `IStrategicDirectiveWeightProvider` without altering `PolicyEvaluator`, `CommandPolicyRegistry`, `CommandPrecondition`, or main-thread execution safety.
