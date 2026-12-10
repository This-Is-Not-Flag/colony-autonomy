using System;
using System.Threading;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Persistence;
using ColonyAutonomy.Core.Planning;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Scoring;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Engine;

/// <summary>Per-tick operation and monotonic-clock summary returned by <see cref="ColonyPlannerEngine.StepTick"/>.</summary>
public readonly record struct TickStepSummary(
    long GameTick,
    long FrameId,
    bool ExecutedAnyTier,
    int CriticalEventsDrained,
    int DirectivesEvaluated,
    int HtnNodesExpanded,
    int ProposalsEmitted,
    int LightweightMutationsProposed,
    int SpatialMutationsProposed,
    bool DeferredByBudget,
    bool DeferredByWallClock,
    bool Cancelled,
    double ElapsedMicroseconds,
    double FrameCumulativeMicroseconds,
    DecisionOutcome LastOutcome);

public readonly record struct SocialAnalyticsSummary(
    long ComputedAtTick,
    int LivingColonists,
    float MedianMoodNormalized,
    float RealizedToTargetTpsRatio,
    bool PopulationGrowthRecommended);

/// <summary>
/// Deterministic, zero-external-dependency colony-level planning engine (<c>ColonyAutonomy.Core</c>).
/// Coordinates T0..T4 multi-frequency scheduling, policy/permission gates, Utility AI scoring,
/// bounded shallow HTN decomposition, exponential failure backoff, and preallocated decision ring buffers.
/// </summary>
public sealed class ColonyPlannerEngine
{
    private readonly IMonotonicClock _clock;
    private readonly UtilityScorer _scorer;
    private readonly BoundedHtnDecomposer _decomposer;
    private readonly IStrategicDirectiveWeightProvider? _customWeightProvider;

    private readonly CriticalEventQueue _eventQueue;
    private readonly FailureBackoffTable _backoffTable;
    private readonly BoundedRingBuffer<DecisionRecord> _decisionLedger;
    private readonly BoundedRingBuffer<HistoricalMilestoneRecord> _milestoneLedger;

    // Preallocated scratch buffers ensuring 0 steady-state per-tick heap allocations
    private readonly ScoredDirectiveCandidate[] _scoredScratch = new ScoredDirectiveCandidate[UtilityScorer.DirectiveCount];
    private readonly ProposedCommand[] _htnProposalScratch = new ProposedCommand[16];
    private readonly ProposedCommand[] _emittedProposalsBuffer = new ProposedCommand[16];

    private ColonyPolicyConfig _policy;
    private ManualOverrideState _manualOverride = ManualOverrideState.None;
    private PlannerScheduleConfig _schedule;
    private PlannerBudgetConfig _budget;
    private HtnPlannerLimits _htnLimits;

    private WorldId _boundWorldId = WorldId.Invalid;
    private MapId _boundMapId = MapId.Invalid;
    private SnapshotGeneration _lastAcceptedGeneration = SnapshotGeneration.Zero;
    private long _lastProcessedTick = -1L;

    private ulong _nextCommandSequence;
    private ulong _nextDecisionSequence;

    private ActiveDirectiveCommitment _activeCommitment = ActiveDirectiveCommitment.None;
    private HtnResumeCursor _htnResumeCursor = HtnResumeCursor.None;
    private SocialAnalyticsSummary _latestAnalytics;

    private long _currentFrameId = -1L;
    private double _frameCumulativeMicroseconds;
    private int _emittedCountThisTick;
    private bool _contradictionLoggedForCurrentPolicy;

    public ColonyPolicyConfig Policy => _policy;
    public ManualOverrideState ManualOverride => _manualOverride;
    public PlannerScheduleConfig Schedule => _schedule;
    public PlannerBudgetConfig Budget => _budget;
    public HtnPlannerLimits HtnLimits => _htnLimits;

    public CriticalEventQueue EventQueue => _eventQueue;
    public FailureBackoffTable BackoffTable => _backoffTable;
    public BoundedRingBuffer<DecisionRecord> DecisionLedger => _decisionLedger;
    public BoundedRingBuffer<HistoricalMilestoneRecord> MilestoneLedger => _milestoneLedger;

    public ActiveDirectiveCommitment ActiveCommitment => _activeCommitment;
    public HtnResumeCursor HtnResumeCursor => _htnResumeCursor;
    public SocialAnalyticsSummary LatestAnalytics => _latestAnalytics;
    public long TotalWallClockDeferrals { get; private set; }
    public long TotalOperationCapDeferrals { get; private set; }

    public ReadOnlySpan<ProposedCommand> LastStepProposals =>
        _emittedProposalsBuffer.AsSpan(0, _emittedCountThisTick);

    public ColonyPlannerEngine(
        ColonyPolicyConfig? initialPolicy = null,
        PlannerScheduleConfig? schedule = null,
        PlannerBudgetConfig? budget = null,
        HtnPlannerLimits? htnLimits = null,
        IMonotonicClock? clock = null,
        HtnTaskNetwork? customHtnNetwork = null,
        IStrategicDirectiveWeightProvider? customWeightProvider = null,
        int eventQueueCapacity = 32,
        int backoffTableCapacity = 64,
        int decisionLedgerCapacity = 256,
        int milestoneLedgerCapacity = 128)
    {
        _policy = (initialPolicy ?? ColonyPolicyConfig.CreateConservativeObserverDefaults()).ValidateAndClamp();
        _schedule = (schedule ?? PlannerScheduleConfig.CreateDefault()).Validate();
        _budget = (budget ?? PlannerBudgetConfig.CreateDeterministicDefault()).Validate();
        _htnLimits = (htnLimits ?? HtnPlannerLimits.CreateDefault()).Validate();
        _clock = clock ?? SystemStopwatchClock.Instance;
        _scorer = new UtilityScorer();
        _decomposer = new BoundedHtnDecomposer(customHtnNetwork);
        _customWeightProvider = customWeightProvider;

        _eventQueue = new CriticalEventQueue(eventQueueCapacity);
        _backoffTable = new FailureBackoffTable(backoffTableCapacity);
        _decisionLedger = new BoundedRingBuffer<DecisionRecord>(decisionLedgerCapacity);
        _milestoneLedger = new BoundedRingBuffer<HistoricalMilestoneRecord>(milestoneLedgerCapacity);
    }

    public void UpdatePolicy(in ColonyPolicyConfig newPolicy, long currentTick = 0)
    {
        ColonyPolicyConfig validated = newPolicy.ValidateAndClamp();
        bool modeChanged = validated.Mode != _policy.Mode || validated.PrimaryProfile != _policy.PrimaryProfile;
        _policy = validated;
        _contradictionLoggedForCurrentPolicy = false;

        if (_policy.Mode == AutonomyOperatingMode.Classic)
        {
            _activeCommitment = ActiveDirectiveCommitment.None;
            _htnResumeCursor = HtnResumeCursor.None;
            _eventQueue.ClearAll();
        }

        if (modeChanged && currentTick >= 0)
        {
            _milestoneLedger.Append(new HistoricalMilestoneRecord(
                currentTick,
                HistoricalMilestoneKind.OperatingModeChanged,
                _policy.PrimaryProfile,
                _policy.TerminalObjective,
                "CA.Milestone.OperatingModeOrProfileChanged",
                (float)_policy.Mode));
        }
    }

    public void SetManualOverride(in ManualOverrideState overrideState)
    {
        _manualOverride = overrideState;
        if (overrideState.IsPausedByPlayer || overrideState.IsEmergencyStopped)
        {
            _htnResumeCursor = HtnResumeCursor.None;
        }
    }

    public void EngageEmergencyStop(bool clearPendingQueuesAndCommitments, long currentTick)
    {
        _manualOverride = new ManualOverrideState(
            IsPausedByPlayer: true,
            IsEmergencyStopped: true,
            OverriddenDomains: DirectiveDomainMask.All,
            OverrideExpiresAtTick: -1L);

        if (clearPendingQueuesAndCommitments)
        {
            _eventQueue.ClearAll();
            _activeCommitment = ActiveDirectiveCommitment.None;
            _htnResumeCursor = HtnResumeCursor.None;
        }

        _milestoneLedger.Append(new HistoricalMilestoneRecord(
            Math.Max(0L, currentTick),
            HistoricalMilestoneKind.EmergencyStopEngaged,
            _policy.PrimaryProfile,
            _policy.TerminalObjective,
            "CA.Milestone.EmergencyStopEngaged",
            clearPendingQueuesAndCommitments ? 1.0f : 0.0f));
    }

    public void ClearEmergencyStopAndResume() =>
        _manualOverride = ManualOverrideState.None;

    public bool EnqueueCriticalEvent(CriticalEventKind kind, int targetKey, float severityNormalized, long currentTick)
    {
        if (_policy.Mode == AutonomyOperatingMode.Classic)
        {
            return false;
        }

        ColonyCrisisFlags before = _eventQueue.ActiveCrisisFlags;
        bool queued = _eventQueue.Enqueue(kind, targetKey, severityNormalized, currentTick);
        ColonyCrisisFlags after = _eventQueue.ActiveCrisisFlags;
        if (after != before && currentTick >= 0)
        {
            _milestoneLedger.Append(new HistoricalMilestoneRecord(
                currentTick,
                HistoricalMilestoneKind.CrisisActivated,
                _policy.PrimaryProfile,
                _policy.TerminalObjective,
                "CA.Milestone.CrisisActivated",
                (float)after));
        }

        return queued;
    }

    public FailureBackoffEntry RecordCommandFeedback(in ActionExecutionFeedback feedback, int successCooldownTicks = 250) =>
        _backoffTable.RecordFeedback(in feedback, successCooldownTicks);

    /// <summary>
    /// Advances the colony planner by one game tick.
    /// Emitted proposals are exposed via <see cref="LastStepProposals"/> with zero steady-state heap allocations.
    /// </summary>
    public TickStepSummary StepTick(
        in ColonyStateSnapshot snapshot,
        long frameId = 0,
        bool observerAnalyticsRequested = false,
        CancellationToken cancellationToken = default)
    {
        long startStamp = _clock.GetTimestampTicks();
        _emittedCountThisTick = 0;

        if (frameId != _currentFrameId)
        {
            _currentFrameId = frameId;
            _frameCumulativeMicroseconds = 0.0;
        }

        long tick = snapshot.Header.GameTick;

        if (cancellationToken.IsCancellationRequested)
        {
            double elapsedCancel = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
            _frameCumulativeMicroseconds += elapsedCancel;
            return new TickStepSummary(
                tick, frameId, false, 0, 0, 0, 0, 0, 0, false, false, true,
                elapsedCancel, _frameCumulativeMicroseconds, DecisionOutcome.DeferredByBudget);
        }

        // Classic Mode fast-exit: zero proposals, zero scoring, zero mutations
        if (_policy.Mode == AutonomyOperatingMode.Classic)
        {
            double elapsedClassic = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
            _frameCumulativeMicroseconds += elapsedClassic;
            return new TickStepSummary(
                tick, frameId, false, 0, 0, 0, 0, 0, 0, false, false, false,
                elapsedClassic, _frameCumulativeMicroseconds, DecisionOutcome.NoOpHoldSteady);
        }

        // Manual pause or emergency stop fast-exit
        if (_manualOverride.IsPausedByPlayer || _manualOverride.IsEmergencyStopped)
        {
            double elapsedPaused = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
            _frameCumulativeMicroseconds += elapsedPaused;
            return new TickStepSummary(
                tick, frameId, false, 0, 0, 0, 0, 0, 0, false, false, false,
                elapsedPaused, _frameCumulativeMicroseconds, DecisionOutcome.BlockedByManualOverride);
        }

        // Validate snapshot identity, world/map continuity, and generation monotonicity fail-closed
        if (!ValidateAndBindSnapshotIdentity(in snapshot))
        {
            AppendDecision(
                in snapshot,
                DirectiveDomain.None,
                CommandKind.None,
                0.0f,
                0.0f,
                PolicyConstraintFlags.None,
                DirectiveDomain.None,
                0.0f,
                DecisionOutcome.BlockedByStaleOrUnknownState,
                "CA.Explain.Reason.StaleOrMismatchedSnapshotIdentity");

            double elapsedBadSnap = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
            _frameCumulativeMicroseconds += elapsedBadSnap;
            return new TickStepSummary(
                tick, frameId, true, 0, 0, 0, 0, 0, 0, false, false, false,
                elapsedBadSnap, _frameCumulativeMicroseconds, DecisionOutcome.BlockedByStaleOrUnknownState);
        }

        int eventsDrained = 0;
        int directivesEvaluated = 0;
        int htnNodesExpanded = 0;
        int lightMutations = 0;
        int spatialMutations = 0;
        bool deferredByBudget = false;
        bool deferredByWallClock = false;
        DecisionOutcome lastOutcome = DecisionOutcome.NoOpHoldSteady;

        // 1. T0 Critical Events Slice (drains at most MaxEventsProcessedPerTick; never bypasses permissions!)
        bool hasQueuedEvents = _eventQueue.Count > 0;
        bool t0HeartbeatDue = _schedule.IsTierDue(ScheduleTier.T0CriticalEvents, tick);
        if (hasQueuedEvents)
        {
            while (eventsDrained < _budget.MaxEventsProcessedPerTick && _eventQueue.TryDequeue(out CriticalEvent ev))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    double elapsedC = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
                    _frameCumulativeMicroseconds += elapsedC;
                    return new TickStepSummary(
                        tick, frameId, true, eventsDrained, directivesEvaluated, htnNodesExpanded,
                        _emittedCountThisTick, lightMutations, spatialMutations, deferredByBudget, deferredByWallClock, true,
                        elapsedC, _frameCumulativeMicroseconds, DecisionOutcome.DeferredByBudget);
                }

                eventsDrained++;
                ProcessCriticalEvent(
                    in ev,
                    in snapshot,
                    ref lightMutations,
                    ref spatialMutations,
                    ref deferredByBudget,
                    ref lastOutcome);
            }
        }
        else if (t0HeartbeatDue && _eventQueue.ActiveCrisisFlags != ColonyCrisisFlags.None)
        {
            ClearResolvedCrisisFlagsIfSafe(in snapshot);
        }

        // 2. Determine whether T1 (Operational) or T2 (Strategic) or HtnResumeCursor is due
        bool t2Due = _schedule.IsTierDue(ScheduleTier.T2Strategic, tick) || _htnResumeCursor.IsActive;
        bool t1Due = _schedule.IsTierDue(ScheduleTier.T1Operational, tick);
        bool t3Due = observerAnalyticsRequested && _schedule.IsTierDue(ScheduleTier.T3SocialAnalytics, tick);

        if (t1Due || t2Due)
        {
            if (IsWallClockBudgetExhausted(startStamp))
            {
                deferredByBudget = true;
                deferredByWallClock = true;
                TotalWallClockDeferrals++;
                lastOutcome = DecisionOutcome.DeferredByBudget;
            }
            else
            {
                RunUtilityAndHtnPlanningSlice(
                    in snapshot,
                    allowSpatialMutations: t2Due,
                    ref directivesEvaluated,
                    ref htnNodesExpanded,
                    ref lightMutations,
                    ref spatialMutations,
                    ref deferredByBudget,
                    ref lastOutcome,
                    cancellationToken);
            }
        }

        // 3. T3 Social & Population Analytics (skipped completely when observer panel is closed)
        if (t3Due && !cancellationToken.IsCancellationRequested && !IsWallClockBudgetExhausted(startStamp))
        {
            UpdateSocialAnalytics(in snapshot);
        }

        double totalElapsedUs = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
        _frameCumulativeMicroseconds += totalElapsedUs;

        return new TickStepSummary(
            GameTick: tick,
            FrameId: frameId,
            ExecutedAnyTier: hasQueuedEvents || t0HeartbeatDue || t1Due || t2Due || t3Due,
            CriticalEventsDrained: eventsDrained,
            DirectivesEvaluated: directivesEvaluated,
            HtnNodesExpanded: htnNodesExpanded,
            ProposalsEmitted: _emittedCountThisTick,
            LightweightMutationsProposed: lightMutations,
            SpatialMutationsProposed: spatialMutations,
            DeferredByBudget: deferredByBudget,
            DeferredByWallClock: deferredByWallClock,
            Cancelled: cancellationToken.IsCancellationRequested,
            ElapsedMicroseconds: totalElapsedUs,
            FrameCumulativeMicroseconds: _frameCumulativeMicroseconds,
            LastOutcome: lastOutcome);
    }

    public PlannerPersistentStateDto ExportPersistentState()
    {
        var backoffs = new FailureBackoffEntry[_backoffTable.Count];
        _backoffTable.CopyActiveEntriesTo(backoffs);

        var milestones = new HistoricalMilestoneRecord[_milestoneLedger.Count];
        _milestoneLedger.CopyChronologicalTo(milestones);

        return new PlannerPersistentStateDto(
            SchemaVersion: PlannerPersistentStateDto.CurrentSchemaVersion,
            BoundWorldId: _boundWorldId,
            BoundMapId: _boundMapId,
            LastAcceptedGeneration: _lastAcceptedGeneration,
            LastProcessedTick: _lastProcessedTick,
            NextCommandSequence: _nextCommandSequence,
            NextDecisionSequence: _nextDecisionSequence,
            Policy: _policy,
            ManualOverride: _manualOverride,
            ActiveCommitment: _activeCommitment,
            ActiveCrisisFlags: _eventQueue.ActiveCrisisFlags,
            BackoffEntries: backoffs,
            Milestones: milestones);
    }

    public void RestorePersistentState(PlannerPersistentStateDto state)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.ValidateForRestore();

        _eventQueue.ClearAll();
        _decisionLedger.Clear();
        _milestoneLedger.Clear();
        _htnResumeCursor = HtnResumeCursor.None;
        _emittedCountThisTick = 0;

        _boundWorldId = state.BoundWorldId;
        _boundMapId = state.BoundMapId;
        _lastAcceptedGeneration = state.LastAcceptedGeneration;
        _lastProcessedTick = state.LastProcessedTick;
        _nextCommandSequence = state.NextCommandSequence;
        _nextDecisionSequence = state.NextDecisionSequence;
        _policy = state.Policy.ValidateAndClamp();
        _manualOverride = state.ManualOverride;
        _activeCommitment = state.ActiveCommitment;
        _eventQueue.RestoreCrisisFlags(state.ActiveCrisisFlags);
        _backoffTable.RestoreEntries(state.BackoffEntries);

        for (int i = 0; i < state.Milestones.Length; i++)
        {
            _milestoneLedger.Append(in state.Milestones[i]);
        }
    }

    public void BindNewWorldOrMap(WorldId worldId, MapId mapId)
    {
        if (!worldId.IsValid || !mapId.IsValid)
        {
            throw new ArgumentException("WorldId and MapId must both be valid non-zero identifiers.");
        }

        _boundWorldId = worldId;
        _boundMapId = mapId;
        _lastAcceptedGeneration = SnapshotGeneration.Zero;
        _lastProcessedTick = -1L;
        _activeCommitment = ActiveDirectiveCommitment.None;
        _htnResumeCursor = HtnResumeCursor.None;
        _eventQueue.ClearAll();
        _backoffTable.Clear();
    }

    private bool ValidateAndBindSnapshotIdentity(in ColonyStateSnapshot snapshot)
    {
        if (!snapshot.HasValidIdentity)
        {
            return false;
        }

        if (!_boundWorldId.IsValid && !_boundMapId.IsValid)
        {
            _boundWorldId = snapshot.Header.WorldId;
            _boundMapId = snapshot.Header.MapId;
        }
        else if (snapshot.Header.WorldId != _boundWorldId || snapshot.Header.MapId != _boundMapId)
        {
            return false;
        }

        if (snapshot.Header.Generation.Value < _lastAcceptedGeneration.Value)
        {
            return false;
        }

        if (_lastProcessedTick >= 0 && snapshot.Header.GameTick < _lastProcessedTick)
        {
            return false;
        }

        _lastAcceptedGeneration = snapshot.Header.Generation;
        _lastProcessedTick = snapshot.Header.GameTick;
        return true;
    }

    private void ProcessCriticalEvent(
        in CriticalEvent ev,
        in ColonyStateSnapshot snapshot,
        ref int lightMutations,
        ref int spatialMutations,
        ref bool deferredByBudget,
        ref DecisionOutcome lastOutcome)
    {
        DirectiveDomain domain;
        CommandKind cmdKind;
        WorkFocusTarget focus;
        PermissionCategory reqPerm = PermissionCategory.None;
        ColonyCapabilityFlags reqCap;
        bool isEndgame = false;
        ExpectedStateGuard guard = ExpectedStateGuard.None;
        string cmdLocKey;
        string reasonKey;

        switch (ev.Kind)
        {
            case CriticalEventKind.LifeThreateningInjury:
                domain = DirectiveDomain.MedicalCare;
                cmdKind = CommandKind.PrioritizeMedicalTending;
                focus = WorkFocusTarget.Doctoring;
                reqCap = ColonyCapabilityFlags.MedicalTending;
                guard = new ExpectedStateGuard(StateGuardKind.BleedingOrInjuredAboveZero, 0.0f);
                cmdLocKey = "CA.Command.PrioritizeMedicalTending";
                reasonKey = "CA.Explain.Reason.EventBleedingEmergency";
                break;

            case CriticalEventKind.IndoorFireDetected:
                domain = DirectiveDomain.BasicSafetyAndDefense;
                cmdKind = CommandKind.ExtinguishCriticalFire;
                focus = WorkFocusTarget.Firefighting;
                reqCap = ColonyCapabilityFlags.BasicDefense;
                guard = new ExpectedStateGuard(StateGuardKind.ActiveFireAboveZero, 0.0f);
                cmdLocKey = "CA.Command.ExtinguishCriticalFire";
                reasonKey = "CA.Explain.Reason.EventIndoorFire";
                break;

            case CriticalEventKind.HostileThreatDetected:
                domain = DirectiveDomain.BasicSafetyAndDefense;
                cmdKind = CommandKind.DraftDefensiveReadiness;
                focus = WorkFocusTarget.None;
                reqCap = ColonyCapabilityFlags.BasicDefense;
                guard = new ExpectedStateGuard(StateGuardKind.HostileThreatAbove, 0.05f);
                cmdLocKey = "CA.Command.DraftDefensiveReadiness";
                reasonKey = "CA.Explain.Reason.EventHostileThreat";
                break;

            case CriticalEventKind.CriticalStarvationAlert:
                domain = DirectiveDomain.FoodSecurity;
                cmdKind = CommandKind.EnsureMealProductionBill;
                focus = WorkFocusTarget.Cooking;
                reqCap = ColonyCapabilityFlags.ProductionBills;
                guard = new ExpectedStateGuard(StateGuardKind.NutritionDaysBelow, 15.0f);
                cmdLocKey = "CA.Command.EnsureMealProductionBill";
                reasonKey = "CA.Explain.Reason.EventCriticalStarvation";
                break;

            case CriticalEventKind.EvacuationRequested:
                // Relocation requires explicit Relocation + Expeditions permission — NEVER overridden by T0 emergency!
                domain = DirectiveDomain.BasicSafetyAndDefense;
                cmdKind = CommandKind.RelocateColonyEvacuation;
                focus = WorkFocusTarget.None;
                reqPerm = PermissionCategory.Relocation | PermissionCategory.Expeditions;
                reqCap = ColonyCapabilityFlags.Relocation | ColonyCapabilityFlags.Expeditions;
                cmdLocKey = "CA.Command.RelocateColonyEvacuation";
                reasonKey = "CA.Explain.Reason.EventEvacuationRequested";
                break;

            case CriticalEventKind.EndgameActivationRequested:
                // Irreversible endgame hard gate — NEVER overridden by T0 emergency!
                domain = DirectiveDomain.EndgameActivation;
                cmdKind = CommandKind.TriggerIrreversibleEndgame;
                focus = WorkFocusTarget.None;
                reqPerm = PermissionCategory.IrreversibleEndgameEvents;
                reqCap = ColonyCapabilityFlags.EndgameTriggers;
                isEndgame = true;
                cmdLocKey = "CA.Command.TriggerIrreversibleEndgame";
                reasonKey = "CA.Explain.Reason.EventEndgameRequested";
                break;

            case CriticalEventKind.ExtremeTemperatureHazard:
            default:
                domain = DirectiveDomain.BasicSafetyAndDefense;
                cmdKind = CommandKind.RouteCiviliansToSafeArea;
                focus = WorkFocusTarget.None;
                reqCap = ColonyCapabilityFlags.AllowedAreas;
                cmdLocKey = "CA.Command.RouteCiviliansToSafeArea";
                reasonKey = "CA.Explain.Reason.EventTemperatureHazard";
                break;
        }

        PolicyGateVerdict gate = PolicyEvaluator.EvaluateActionGate(
            in _policy,
            in _manualOverride,
            in snapshot,
            domain,
            reqPerm,
            reqCap,
            isEndgame);

        if (!gate.Allowed)
        {
            DecisionOutcome blockedOutcome = MapConstraintsToBlockedOutcome(gate.Constraints);
            lastOutcome = blockedOutcome;
            AppendDecision(
                in snapshot,
                domain,
                cmdKind,
                ev.SeverityNormalized,
                ev.SeverityNormalized,
                gate.Constraints,
                DirectiveDomain.None,
                0.0f,
                blockedOutcome,
                reasonKey);
            return;
        }

        var sig = new ActionSignatureKey(cmdKind, (int)domain, ev.TargetKey);
        if (_backoffTable.IsBackedOffOrCoolingDown(sig, snapshot.Header.GameTick, out _))
        {
            lastOutcome = DecisionOutcome.BlockedByBackoff;
            AppendDecision(
                in snapshot,
                domain,
                cmdKind,
                ev.SeverityNormalized,
                ev.SeverityNormalized,
                gate.Constraints,
                DirectiveDomain.None,
                0.0f,
                DecisionOutcome.BlockedByBackoff,
                reasonKey);
            return;
        }

        if (lightMutations >= _budget.MaxLightweightMutationsPerTick ||
            _emittedCountThisTick >= _emittedProposalsBuffer.Length)
        {
            deferredByBudget = true;
            TotalOperationCapDeferrals++;
            lastOutcome = DecisionOutcome.DeferredByBudget;
            return;
        }

        _nextCommandSequence = checked(_nextCommandSequence + 1UL);
        CommandDeliverySemantics delivery = gate.AdvisoryOnly
            ? CommandDeliverySemantics.AdvisorySuggestionOnly
            : CommandDeliverySemantics.ExecutableInObserverMode;

        var proposal = new ProposedCommand(
            Id: new CommandId(_nextCommandSequence),
            Signature: sig,
            SourceDirective: domain,
            Kind: cmdKind,
            WorkFocus: focus,
            TargetQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            DeliveryMode: delivery,
            RequiredPermissions: reqPerm,
            RequiredCapabilities: reqCap,
            IsIrreversibleEndgameAction: isEndgame,
            IsExperimentalSessionTagged: _policy.Mode == AutonomyOperatingMode.Experimenter,
            UtilityScore: ev.SeverityNormalized,
            LocalizationKey: cmdLocKey,
            Precondition: new CommandPrecondition(
                ExpectedWorldId: snapshot.Header.WorldId,
                ExpectedMapId: snapshot.Header.MapId,
                MinimumGeneration: snapshot.Header.Generation,
                MaximumGeneration: new SnapshotGeneration(snapshot.Header.Generation.Value + 2UL),
                IssuedAtTick: snapshot.Header.GameTick,
                ExpiresAtTick: snapshot.Header.GameTick + 180L,
                Guard: guard));

        _emittedProposalsBuffer[_emittedCountThisTick++] = proposal;
        lightMutations++;
        if (proposal.IsExecutableMutation)
        {
            _backoffTable.RecordProposalCooldown(sig, snapshot.Header.GameTick, cooldownTicks: 60);
        }

        lastOutcome = gate.AdvisoryOnly ? DecisionOutcome.ProposedAdvisoryOnly : DecisionOutcome.ProposedExecutable;
        AppendDecision(
            in snapshot,
            domain,
            cmdKind,
            ev.SeverityNormalized,
            ev.SeverityNormalized,
            gate.Constraints,
            DirectiveDomain.None,
            0.0f,
            lastOutcome,
            reasonKey);
    }

    private void RunUtilityAndHtnPlanningSlice(
        in ColonyStateSnapshot snapshot,
        bool allowSpatialMutations,
        ref int directivesEvaluated,
        ref int htnNodesExpanded,
        ref int lightMutations,
        ref int spatialMutations,
        ref bool deferredByBudget,
        ref DecisionOutcome lastOutcome,
        CancellationToken cancellationToken)
    {
        _scorer.EvaluateDirectives(
            in snapshot,
            in _policy,
            in _manualOverride,
            _eventQueue.ActiveCrisisFlags,
            in _activeCommitment,
            _customWeightProvider,
            _scoredScratch,
            out ScoredDirectiveCandidate winner,
            out ScoredDirectiveCandidate topRejected,
            out bool contradictionDetected,
            out bool staleOrUnknownSeen);

        directivesEvaluated += UtilityScorer.DirectiveCount;

        if (contradictionDetected && !_contradictionLoggedForCurrentPolicy)
        {
            _contradictionLoggedForCurrentPolicy = true;
            _milestoneLedger.Append(new HistoricalMilestoneRecord(
                snapshot.Header.GameTick,
                HistoricalMilestoneKind.PolicyContradictionDetected,
                _policy.PrimaryProfile,
                _policy.TerminalObjective,
                "CA.Milestone.PolicyContradictionDetected",
                topRejected.EffectiveUtilityScore));
        }

        // If critical metrics are Unknown or Stale and no non-idle directive could be safely verified,
        // fail closed with BlockedByStaleOrUnknownState rather than pretending the colony is healthy.
        if (winner.Domain == DirectiveDomain.IdleAndRecovery && staleOrUnknownSeen && !contradictionDetected)
        {
            lastOutcome = DecisionOutcome.BlockedByStaleOrUnknownState;
            AppendDecision(
                in snapshot,
                DirectiveDomain.None,
                CommandKind.None,
                0.0f,
                0.0f,
                winner.Constraints,
                topRejected.Domain,
                topRejected.EffectiveUtilityScore,
                DecisionOutcome.BlockedByStaleOrUnknownState,
                "CA.Explain.Reason.MetricUnknownOrStale");
            return;
        }

        // Update active commitment window when choosing a non-idle directive
        if (winner.Domain == DirectiveDomain.IdleAndRecovery)
        {
            _activeCommitment = ActiveDirectiveCommitment.None;
        }
        else if (_activeCommitment.Domain != winner.Domain)
        {
            DirectiveSpecification spec = UtilityScorer.GetSpecification(winner.Domain);
            _activeCommitment = new ActiveDirectiveCommitment(
                winner.Domain,
                snapshot.Header.GameTick,
                snapshot.Header.GameTick + spec.MinimumCommitmentTicks);
        }

        int sliceNodeLimit = Math.Min(_htnLimits.MaxExpandedNodesPerSlice, _budget.MaxHtnNodesPerSlice);
        HtnPlannerLimits effectiveLimits = _htnLimits with { MaxExpandedNodesPerSlice = sliceNodeLimit };

        HtnPlanOutcome planOutcome = _decomposer.Decompose(
            winner.Domain,
            winner.EffectiveUtilityScore,
            in snapshot,
            in _policy,
            in _manualOverride,
            in effectiveLimits,
            _backoffTable,
            ref _nextCommandSequence,
            ref _htnResumeCursor,
            _htnProposalScratch,
            out int planCount,
            out int expanded,
            cancellationToken);

        htnNodesExpanded += expanded;

        if (planOutcome != HtnPlanOutcome.PlanFound || planCount == 0)
        {
            lastOutcome = planOutcome switch
            {
                HtnPlanOutcome.BlockedByPermission => DecisionOutcome.BlockedByPermission,
                HtnPlanOutcome.BlockedByCapability => DecisionOutcome.BlockedByMissingCapability,
                HtnPlanOutcome.BlockedByBackoff => DecisionOutcome.BlockedByBackoff,
                HtnPlanOutcome.DeferredNodeLimitReached or HtnPlanOutcome.Cancelled => DecisionOutcome.DeferredByBudget,
                _ => contradictionDetected ? DecisionOutcome.ContradictionFallback : DecisionOutcome.NoOpHoldSteady,
            };

            if (lastOutcome == DecisionOutcome.DeferredByBudget)
            {
                deferredByBudget = true;
                TotalOperationCapDeferrals++;
            }

            AppendDecision(
                in snapshot,
                winner.Domain,
                CommandKind.None,
                winner.PrimaryMetricValue,
                winner.EffectiveUtilityScore,
                winner.Constraints | topRejected.Constraints,
                topRejected.Domain,
                topRejected.EffectiveUtilityScore,
                lastOutcome,
                winner.ReasonLocalizationKey);
            return;
        }

        int acceptedFromPlan = 0;
        CommandKind primaryChosenCmd = CommandKind.None;

        for (int i = 0; i < planCount; i++)
        {
            ref readonly ProposedCommand candidate = ref _htnProposalScratch[i];
            if (_emittedCountThisTick >= _emittedProposalsBuffer.Length)
            {
                deferredByBudget = true;
                TotalOperationCapDeferrals++;
                break;
            }

            if (candidate.CostClass == MutationCostClass.SpatialOrReachabilityQuery)
            {
                if (!allowSpatialMutations || spatialMutations >= _budget.MaxSpatialMutationsPerTick)
                {
                    if (allowSpatialMutations)
                    {
                        deferredByBudget = true;
                        TotalOperationCapDeferrals++;
                    }

                    continue;
                }

                spatialMutations++;
            }
            else if (candidate.CostClass == MutationCostClass.LightweightO1Update)
            {
                if (lightMutations >= _budget.MaxLightweightMutationsPerTick)
                {
                    deferredByBudget = true;
                    TotalOperationCapDeferrals++;
                    continue;
                }

                lightMutations++;
            }

            _emittedProposalsBuffer[_emittedCountThisTick++] = candidate;
            acceptedFromPlan++;
            if (primaryChosenCmd == CommandKind.None)
            {
                primaryChosenCmd = candidate.Kind;
            }

            if (candidate.IsExecutableMutation)
            {
                _backoffTable.RecordProposalCooldown(candidate.Signature, snapshot.Header.GameTick, cooldownTicks: 120);
            }
        }

        if (acceptedFromPlan == 0)
        {
            lastOutcome = deferredByBudget ? DecisionOutcome.DeferredByBudget : DecisionOutcome.NoOpHoldSteady;
        }
        else if (contradictionDetected && winner.Domain == DirectiveDomain.IdleAndRecovery)
        {
            lastOutcome = DecisionOutcome.ContradictionFallback;
        }
        else if (primaryChosenCmd == CommandKind.HoldSteadyRecovery)
        {
            lastOutcome = contradictionDetected ? DecisionOutcome.ContradictionFallback : DecisionOutcome.NoOpHoldSteady;
        }
        else
        {
            lastOutcome = _policy.Mode == AutonomyOperatingMode.Assisted
                ? DecisionOutcome.ProposedAdvisoryOnly
                : DecisionOutcome.ProposedExecutable;
        }

        AppendDecision(
            in snapshot,
            winner.Domain,
            primaryChosenCmd,
            winner.PrimaryMetricValue,
            winner.EffectiveUtilityScore,
            winner.Constraints | topRejected.Constraints,
            topRejected.Domain,
            topRejected.EffectiveUtilityScore,
            lastOutcome,
            winner.ReasonLocalizationKey);
    }

    private void UpdateSocialAnalytics(in ColonyStateSnapshot snapshot)
    {
        long tick = snapshot.Header.GameTick;
        long maxStale = snapshot.Header.MaxMetricStalenessTicks;
        int living = snapshot.Population.LivingColonists.TryGetFresh(tick, maxStale, out int l, out _) ? l : 0;
        float mood = snapshot.Population.MedianMoodNormalized.TryGetFresh(tick, maxStale, out float m, out _) ? m : 0.5f;
        float tpsRatio = snapshot.Population.RealizedToTargetTpsRatio.TryGetFresh(tick, maxStale, out float r, out _) ? r : 1.0f;
        float foodDays = snapshot.Resources.NutritionDaysRemaining.TryGetFresh(tick, maxStale, out float f, out _) ? f : 0.0f;

        bool canGrowPop =
            _policy.HasPermission(PermissionCategory.Recruitment) &&
            living < Math.Min(_policy.TargetPopulation, _policy.DeviceSafePopulationCap) &&
            tpsRatio >= 0.85f &&
            foodDays >= 8.0f &&
            mood >= 0.55f;

        _latestAnalytics = new SocialAnalyticsSummary(tick, living, mood, tpsRatio, canGrowPop);
    }

    private void ClearResolvedCrisisFlagsIfSafe(in ColonyStateSnapshot snapshot)
    {
        long tick = snapshot.Header.GameTick;
        long maxStale = snapshot.Header.MaxMetricStalenessTicks;
        ColonyCrisisFlags toClear = ColonyCrisisFlags.None;

        if (snapshot.Safety.ActiveHostileThreatRatio.TryGetFresh(tick, maxStale, out float threat, out _) && threat <= 0.01f)
        {
            toClear |= ColonyCrisisFlags.ActiveRaidCrisis;
        }

        if (snapshot.Safety.ActiveIndoorFiresCount.TryGetFresh(tick, maxStale, out int fires, out _) && fires == 0)
        {
            toClear |= ColonyCrisisFlags.MassFireCrisis;
        }

        if (snapshot.Safety.LifeThreateningBleedingCount.TryGetFresh(tick, maxStale, out int bleed, out _) && bleed == 0)
        {
            toClear |= ColonyCrisisFlags.MassCasualtyCrisis;
        }

        if (snapshot.Resources.NutritionDaysRemaining.TryGetFresh(tick, maxStale, out float food, out _) && food >= 3.0f)
        {
            toClear |= ColonyCrisisFlags.CriticalStarvationCrisis;
        }

        ColonyCrisisFlags before = _eventQueue.ActiveCrisisFlags;
        if (toClear != ColonyCrisisFlags.None)
        {
            _eventQueue.ClearResolvedCrises(toClear);
            if (_eventQueue.ActiveCrisisFlags != before && _eventQueue.ActiveCrisisFlags == ColonyCrisisFlags.None)
            {
                _milestoneLedger.Append(new HistoricalMilestoneRecord(
                    tick,
                    HistoricalMilestoneKind.CrisisResolved,
                    _policy.PrimaryProfile,
                    _policy.TerminalObjective,
                    "CA.Milestone.CrisisResolved",
                    0.0f));
            }
        }
    }

    private bool IsWallClockBudgetExhausted(long stepStartStamp)
    {
        if (!_budget.EnableWallClockDeferral)
        {
            return false;
        }

        double stepElapsed = _clock.ElapsedMicroseconds(stepStartStamp, _clock.GetTimestampTicks());
        return stepElapsed >= _budget.MaxTickSliceMicroseconds ||
               (_frameCumulativeMicroseconds + stepElapsed) >= _budget.MaxCumulativeFrameMicroseconds;
    }

    private void AppendDecision(
        in ColonyStateSnapshot snapshot,
        DirectiveDomain selectedDirective,
        CommandKind chosenCommand,
        float primaryMetric,
        float selectedUtility,
        PolicyConstraintFlags constraints,
        DirectiveDomain rejectedDirective,
        float rejectedScore,
        DecisionOutcome outcome,
        string reasonKey)
    {
        _nextDecisionSequence = checked(_nextDecisionSequence + 1UL);
        var record = new DecisionRecord(
            SequenceId: _nextDecisionSequence,
            GameTick: snapshot.Header.GameTick,
            SnapshotGeneration: snapshot.Header.Generation,
            ActiveProfile: _policy.PrimaryProfile,
            ActiveObjective: _policy.TerminalObjective,
            OperatingMode: _policy.Mode,
            SelectedDirective: selectedDirective,
            ChosenCommand: chosenCommand,
            PrimaryMetricValue: primaryMetric,
            SelectedUtilityScore: selectedUtility,
            ActiveConstraints: constraints,
            TopRejectedDirective: rejectedDirective,
            TopRejectedScore: rejectedScore,
            Outcome: outcome,
            ReasonLocalizationKey: reasonKey,
            IsExperimentalSession: _policy.Mode == AutonomyOperatingMode.Experimenter);

        _decisionLedger.Append(in record);
    }

    private static DecisionOutcome MapConstraintsToBlockedOutcome(PolicyConstraintFlags flags)
    {
        if ((flags & (PolicyConstraintFlags.PausedOrEmergencyStopped | PolicyConstraintFlags.ManualDomainOverrideActive)) != 0)
        {
            return DecisionOutcome.BlockedByManualOverride;
        }

        if ((flags & PolicyConstraintFlags.MissingRuntimeCapability) != 0)
        {
            return DecisionOutcome.BlockedByMissingCapability;
        }

        return DecisionOutcome.BlockedByPermission;
    }
}
