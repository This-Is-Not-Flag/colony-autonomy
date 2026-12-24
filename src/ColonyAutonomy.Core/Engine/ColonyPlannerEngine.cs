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
/// Coordinates T0..T4 multi-frequency scheduling, fail-closed policy/permission gates, Utility AI scoring,
/// bounded shallow HTN decomposition, exponential failure backoff, and preallocated decision ring buffers.
/// Inactive (<see cref="AutonomyOperatingMode.Classic"/>) by default until explicitly enabled by the observer.
/// </summary>
public sealed class ColonyPlannerEngine
{
    private const int ProposalAuditRingSize = 64;

    private readonly record struct IssuedProposalAuditEntry(
        ulong Sequence,
        ActionSignatureKey Signature,
        AuthorityEpoch Epoch,
        CommandDeliverySemantics DeliveryMode);

    private readonly record struct FeedbackAuditEntry(
        ulong Sequence,
        ActionFeedbackOutcome Outcome,
        long ReportedAtTick,
        FailureBackoffEntry ResultEntry);

    private readonly IMonotonicClock _clock;
    private readonly UtilityScorer _scorer;
    private readonly BoundedHtnDecomposer _decomposer;
    private readonly IStrategicDirectiveWeightProvider? _customWeightProvider;

    private readonly CriticalEventQueue _eventQueue;
    private readonly FailureBackoffTable _backoffTable;
    private readonly BoundedRingBuffer<DecisionRecord> _decisionLedger;
    private readonly BoundedRingBuffer<HistoricalMilestoneRecord> _milestoneLedger;

    // Preallocated scratch and replay-audit buffers ensuring 0 steady-state per-tick heap allocations
    private readonly ScoredDirectiveCandidate[] _scoredScratch = new ScoredDirectiveCandidate[UtilityScorer.DirectiveCount];
    private readonly ProposedCommand[] _htnProposalScratch = new ProposedCommand[16];
    private readonly ProposedCommand[] _emittedProposalsBuffer = new ProposedCommand[16];
    private readonly IssuedProposalAuditEntry[] _issuedProposalsRing = new IssuedProposalAuditEntry[ProposalAuditRingSize];
    private readonly ulong[] _consumedCommandIds = new ulong[ProposalAuditRingSize];
    private readonly FeedbackAuditEntry[] _feedbackAuditRing = new FeedbackAuditEntry[ProposalAuditRingSize];

    private int _issuedProposalsCursor;
    private int _consumedCursor;
    private int _feedbackCursor;

    private ColonyPolicyConfig _policy;
    private ManualOverrideState _manualOverride = ManualOverrideState.None;
    private PlannerScheduleConfig _schedule;
    private PlannerBudgetConfig _budget;
    private HtnPlannerLimits _htnLimits;

    private WorldId _boundWorldId = WorldId.Invalid;
    private MapId _boundMapId = MapId.Invalid;
    private SnapshotGeneration _lastAcceptedGeneration = SnapshotGeneration.Zero;
    private long _lastProcessedTick = -1L;

    private long _lastCompletedT0HeartbeatTick = -1L;
    private long _lastCompletedT1Tick = -1L;
    private long _lastCompletedT2Tick = -1L;
    private long _lastCompletedT3Tick = -1L;

    private AuthorityEpoch _authorityEpoch = AuthorityEpoch.Initial;
    private ulong _minimumValidCommandSequence = 1UL;
    private ulong _nextCommandSequence;
    private ulong _nextDecisionSequence;

    private ActiveDirectiveCommitment _activeCommitment = ActiveDirectiveCommitment.None;
    private HtnResumeCursor _htnResumeCursor = HtnResumeCursor.None;
    private bool _pendingDeferredPlanningRetry;
    private bool _pendingDeferredAllowSpatial;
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
    public AuthorityEpoch CurrentAuthorityEpoch => _authorityEpoch;
    public WorldId BoundWorldId => _boundWorldId;
    public MapId BoundMapId => _boundMapId;
    public SnapshotGeneration LastAcceptedGeneration => _lastAcceptedGeneration;

    public CriticalEventQueue EventQueue => _eventQueue;
    public FailureBackoffTable BackoffTable => _backoffTable;
    public BoundedRingBuffer<DecisionRecord> DecisionLedger => _decisionLedger;
    public BoundedRingBuffer<HistoricalMilestoneRecord> MilestoneLedger => _milestoneLedger;

    public ActiveDirectiveCommitment ActiveCommitment => _activeCommitment;
    public HtnResumeCursor HtnResumeCursor => _htnResumeCursor;
    public bool HasPendingDeferredPlanningWork => _pendingDeferredPlanningRetry || _htnResumeCursor.IsActive;
    public SocialAnalyticsSummary LatestAnalytics => _latestAnalytics;
    public long TotalWallClockDeferrals { get; private set; }
    public long TotalOperationCapDeferrals { get; private set; }

    public ReadOnlySpan<ProposedCommand> LastStepProposals =>
        _emittedProposalsBuffer.AsSpan(0, _emittedCountThisTick);

    /// <summary>
    /// Initializes a new <see cref="ColonyPlannerEngine"/>.
    /// Defaults to <see cref="AutonomyOperatingMode.Classic"/> (inactive until observer opt-in) and
    /// <see cref="PlannerBudgetConfig.CreateCooperativeRuntimeDefault"/> (cooperative runtime time budget enabled).
    /// </summary>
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
        _policy = (initialPolicy ?? ColonyPolicyConfig.CreateClassicDefaults()).ValidateAndClamp();
        _schedule = (schedule ?? PlannerScheduleConfig.CreateDefault()).Validate();
        _budget = (budget ?? PlannerBudgetConfig.CreateCooperativeRuntimeDefault()).Validate();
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
        bool modeOrProfileChanged =
            validated.Mode != _policy.Mode ||
            validated.PrimaryProfile != _policy.PrimaryProfile ||
            validated.SecondaryProfile != _policy.SecondaryProfile;

        _policy = validated;
        _contradictionLoggedForCurrentPolicy = false;

        // Immediately invalidate outstanding LastStepProposals and prior-epoch proposals
        InvalidateOutstandingProposals(advanceAuthorityEpoch: true);
        _htnResumeCursor = HtnResumeCursor.None;
        _pendingDeferredPlanningRetry = false;
        _pendingDeferredAllowSpatial = false;

        if (modeOrProfileChanged || _policy.Mode == AutonomyOperatingMode.Classic)
        {
            _activeCommitment = ActiveDirectiveCommitment.None;
        }

        if (_policy.Mode == AutonomyOperatingMode.Classic)
        {
            _eventQueue.ClearAll();
        }

        if (modeOrProfileChanged && currentTick >= 0)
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
        ManualOverrideState validated = overrideState.Validate();
        _manualOverride = validated;

        InvalidateOutstandingProposals(advanceAuthorityEpoch: true);
        if (validated.IsPausedByPlayer || validated.IsEmergencyStopped)
        {
            _htnResumeCursor = HtnResumeCursor.None;
            _pendingDeferredPlanningRetry = false;
            _pendingDeferredAllowSpatial = false;
        }
        else if (_htnResumeCursor.IsActive &&
                 validated.IsDomainOverridden(_htnResumeCursor.Domain, Math.Max(0L, _lastProcessedTick)))
        {
            _htnResumeCursor = HtnResumeCursor.None;
        }
    }

    public void EngageEmergencyStop(bool clearPendingQueuesAndCommitments, long currentTick)
    {
        // Preserve user's existing IsPausedByPlayer, OverriddenDomains, and OverrideExpiresAtTick
        // so clearing ONLY emergency stop later does not erase independent manual overrides.
        _manualOverride = _manualOverride with
        {
            IsEmergencyStopped = true,
        };

        InvalidateOutstandingProposals(advanceAuthorityEpoch: true);
        _htnResumeCursor = HtnResumeCursor.None;
        _pendingDeferredPlanningRetry = false;
        _pendingDeferredAllowSpatial = false;

        if (clearPendingQueuesAndCommitments)
        {
            _eventQueue.ClearAll();
            _activeCommitment = ActiveDirectiveCommitment.None;
        }

        _milestoneLedger.Append(new HistoricalMilestoneRecord(
            Math.Max(0L, currentTick),
            HistoricalMilestoneKind.EmergencyStopEngaged,
            _policy.PrimaryProfile,
            _policy.TerminalObjective,
            "CA.Milestone.EmergencyStopEngaged",
            clearPendingQueuesAndCommitments ? 1.0f : 0.0f));
    }

    /// <summary>
    /// Clears only <see cref="ManualOverrideState.IsEmergencyStopped"/>, preserving any active player pause
    /// or per-domain manual overrides while advancing <see cref="CurrentAuthorityEpoch"/> so proposals emitted
    /// prior to emergency stop cannot become executable again after resume.
    /// </summary>
    public void ClearEmergencyStopAndResume()
    {
        _manualOverride = _manualOverride with
        {
            IsEmergencyStopped = false,
        };

        InvalidateOutstandingProposals(advanceAuthorityEpoch: true);
    }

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

    /// <summary>
    /// Validates an emitted <see cref="ProposedCommand"/> against the engine's live authority epoch,
    /// bound world/map/generation, single-consumption ledger, and canonical policy/risk gates without mutating consumption state.
    /// </summary>
    public PreconditionValidationStatus ValidateProposalForExecution(
        in ProposedCommand proposal,
        in ColonyStateSnapshot liveSnapshot)
    {
        if (!CommandPolicyRegistry.ValidateProposalEnvelope(in proposal, out _))
        {
            return PreconditionValidationStatus.MalformedProposalOrPolicy;
        }

        if (proposal.DeliveryMode == CommandDeliverySemantics.AdvisorySuggestionOnly)
        {
            return PreconditionValidationStatus.AdvisoryOnlyNotExecutable;
        }

        if (proposal.Id.Sequence > _nextCommandSequence)
        {
            return PreconditionValidationStatus.MalformedProposalOrPolicy;
        }

        if (IsCommandConsumed(proposal.Id.Sequence))
        {
            return PreconditionValidationStatus.AlreadyConsumedOrSuperseded;
        }

        if (proposal.Precondition.ExpectedAuthorityEpoch != _authorityEpoch)
        {
            return PreconditionValidationStatus.StaleAuthorityEpoch;
        }

        if (proposal.Id.Sequence < _minimumValidCommandSequence)
        {
            return PreconditionValidationStatus.StaleAuthorityEpoch;
        }

        if (TryFindIssuedProposalAudit(proposal.Id.Sequence, out IssuedProposalAuditEntry audit))
        {
            if (audit.Signature != proposal.Signature ||
                audit.DeliveryMode != proposal.DeliveryMode)
            {
                return PreconditionValidationStatus.MalformedProposalOrPolicy;
            }

            if (audit.Epoch != _authorityEpoch)
            {
                return PreconditionValidationStatus.StaleAuthorityEpoch;
            }
        }

        if (!liveSnapshot.HasValidIdentity)
        {
            return PreconditionValidationStatus.InvalidSnapshotIdentity;
        }

        if (_boundWorldId.IsValid && liveSnapshot.Header.WorldId != _boundWorldId)
        {
            return PreconditionValidationStatus.WorldMismatch;
        }

        if (_boundMapId.IsValid && liveSnapshot.Header.MapId != _boundMapId)
        {
            return PreconditionValidationStatus.MapMismatch;
        }

        if (_lastAcceptedGeneration.IsValid && liveSnapshot.Header.Generation.Value < _lastAcceptedGeneration.Value)
        {
            return PreconditionValidationStatus.StaleSnapshotGeneration;
        }

        return proposal.Precondition.ValidateAtExecutionBoundary(
            in proposal,
            in liveSnapshot,
            in _policy,
            in _manualOverride,
            _authorityEpoch);
    }

    /// <summary>
    /// Atomically validates and consumes a <see cref="ProposedCommand"/> for single-use main-thread execution,
    /// preventing same-tick duplicate execution and stale proposal replay.
    /// </summary>
    public PreconditionValidationStatus TryConsumeProposalForExecution(
        in ProposedCommand proposal,
        in ColonyStateSnapshot liveSnapshot)
    {
        PreconditionValidationStatus status = ValidateProposalForExecution(in proposal, in liveSnapshot);
        if (status == PreconditionValidationStatus.ValidForExecution)
        {
            MarkCommandConsumed(proposal.Id.Sequence);
        }

        return status;
    }

    public FailureBackoffEntry RecordCommandFeedback(in ActionExecutionFeedback feedback, int successCooldownTicks = 250)
    {
        if (!feedback.CommandId.IsValid || feedback.CommandId.Sequence > _nextCommandSequence)
        {
            throw new ArgumentOutOfRangeException(nameof(feedback), "Feedback CommandId must reference an issued non-zero CommandId.");
        }

        if (TryFindIssuedProposalAudit(feedback.CommandId.Sequence, out IssuedProposalAuditEntry audit) &&
            audit.Signature != feedback.Signature)
        {
            throw new ArgumentException("Feedback ActionSignatureKey does not match the emitted ProposedCommand signature.", nameof(feedback));
        }

        // Idempotency guard: suppress accidental duplicate feedback delivery for the exact same (CommandId, Outcome, ReportedAtTick)
        for (int i = 0; i < _feedbackAuditRing.Length; i++)
        {
            ref readonly FeedbackAuditEntry prev = ref _feedbackAuditRing[i];
            if (prev.Sequence == feedback.CommandId.Sequence &&
                prev.Outcome == feedback.Outcome &&
                prev.ReportedAtTick == feedback.ReportedAtTick)
            {
                return prev.ResultEntry;
            }
        }

        MarkCommandConsumed(feedback.CommandId.Sequence);
        FailureBackoffEntry entry = _backoffTable.RecordFeedback(in feedback, successCooldownTicks);
        _feedbackAuditRing[_feedbackCursor] = new FeedbackAuditEntry(
            feedback.CommandId.Sequence,
            feedback.Outcome,
            feedback.ReportedAtTick,
            entry);
        _feedbackCursor = (_feedbackCursor + 1) % _feedbackAuditRing.Length;
        return entry;
    }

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
        ClearStepOutputBuffer();

        if (frameId != _currentFrameId)
        {
            _currentFrameId = frameId;
            _frameCumulativeMicroseconds = 0.0;
        }

        long tick = snapshot.Header.GameTick;

        if (cancellationToken.IsCancellationRequested)
        {
            bool hadPending = _eventQueue.Count > 0 || _htnResumeCursor.IsActive || _pendingDeferredPlanningRetry;
            double elapsedCancel = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
            _frameCumulativeMicroseconds += elapsedCancel;
            return new TickStepSummary(
                tick, frameId, false, 0, 0, 0, 0, 0, 0, hadPending, false, true,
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
        if (!ValidateAndBindSnapshotIdentity(in snapshot, out bool isRepeatSameTick))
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

        bool t0HeartbeatDue = _schedule.IsTierDue(ScheduleTier.T0CriticalEvents, tick) && (_lastCompletedT0HeartbeatTick != tick);
        bool t2Scheduled = _schedule.IsTierDue(ScheduleTier.T2Strategic, tick) && (_lastCompletedT2Tick != tick);
        bool t1Scheduled = _schedule.IsTierDue(ScheduleTier.T1Operational, tick) && (_lastCompletedT1Tick != tick);
        bool deferredWorkDue = !isRepeatSameTick && (_htnResumeCursor.IsActive || _pendingDeferredPlanningRetry);
        bool t3Due = observerAnalyticsRequested && _schedule.IsTierDue(ScheduleTier.T3SocialAnalytics, tick) && (_lastCompletedT3Tick != tick);

        // Idempotent guard on repeated same-tick calls when no new T0 events or uncompleted tiers remain
        if (isRepeatSameTick && _eventQueue.Count == 0 && !t0HeartbeatDue && !t1Scheduled && !t2Scheduled && !t3Due)
        {
            double elapsedDup = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
            _frameCumulativeMicroseconds += elapsedDup;
            return new TickStepSummary(
                tick, frameId, false, 0, 0, 0, 0, 0, 0,
                _htnResumeCursor.IsActive || _pendingDeferredPlanningRetry,
                false, false, elapsedDup, _frameCumulativeMicroseconds, DecisionOutcome.NoOpHoldSteady);
        }

        int eventsDrained = 0;
        int directivesEvaluated = 0;
        int htnNodesExpanded = 0;
        int lightMutations = 0;
        int spatialMutations = 0;
        bool deferredByBudget = false;
        bool deferredByWallClock = false;
        bool executedAnyTier = false;
        DecisionOutcome lastOutcome = DecisionOutcome.NoOpHoldSteady;

        // 1. T0 Safety Heartbeat: clear genuinely resolved crisis flags AND rediscover still-active overflowed/persistent crises
        if (t0HeartbeatDue)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                double elapsedHbCancel = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
                _frameCumulativeMicroseconds += elapsedHbCancel;
                return new TickStepSummary(
                    tick, frameId, executedAnyTier, eventsDrained, directivesEvaluated, htnNodesExpanded,
                    _emittedCountThisTick, lightMutations, spatialMutations, true, deferredByWallClock, true,
                    elapsedHbCancel, _frameCumulativeMicroseconds, DecisionOutcome.DeferredByBudget);
            }

            if (_eventQueue.ActiveCrisisFlags != ColonyCrisisFlags.None && IsWallClockBudgetExhausted(startStamp))
            {
                deferredByBudget = true;
                deferredByWallClock = true;
                TotalWallClockDeferrals++;
                lastOutcome = DecisionOutcome.DeferredByBudget;
            }
            else
            {
                executedAnyTier = true;
                if (_eventQueue.ActiveCrisisFlags != ColonyCrisisFlags.None)
                {
                    ClearResolvedCrisisFlagsIfSafe(in snapshot);
                    RediscoverActiveCrisisEventsOnHeartbeat(in snapshot);
                }

                _lastCompletedT0HeartbeatTick = tick;
            }
        }

        // 2. T0 Critical Events Slice: peek BEFORE dequeueing so cancellation, wall-clock caps, or mutation caps NEVER drop events!
        if (_eventQueue.Count > 0)
        {
            while (_eventQueue.TryPeek(out CriticalEvent ev))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    double elapsedC = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
                    _frameCumulativeMicroseconds += elapsedC;
                    return new TickStepSummary(
                        tick, frameId, executedAnyTier, eventsDrained, directivesEvaluated, htnNodesExpanded,
                        _emittedCountThisTick, lightMutations, spatialMutations, true, deferredByWallClock, true,
                        elapsedC, _frameCumulativeMicroseconds, DecisionOutcome.DeferredByBudget);
                }

                if (IsWallClockBudgetExhausted(startStamp))
                {
                    deferredByBudget = true;
                    deferredByWallClock = true;
                    TotalWallClockDeferrals++;
                    if (lastOutcome == DecisionOutcome.NoOpHoldSteady)
                    {
                        lastOutcome = DecisionOutcome.DeferredByBudget;
                    }

                    break;
                }

                if (eventsDrained >= _budget.MaxEventsProcessedPerTick)
                {
                    deferredByBudget = true;
                    TotalOperationCapDeferrals++;
                    if (lastOutcome == DecisionOutcome.NoOpHoldSteady)
                    {
                        lastOutcome = DecisionOutcome.DeferredByBudget;
                    }

                    break;
                }

                TryProcessPeekedCriticalEvent(
                    in ev,
                    in snapshot,
                    ref lightMutations,
                    ref lastOutcome,
                    out bool mustPreserveInQueue);

                if (mustPreserveInQueue)
                {
                    deferredByBudget = true;
                    TotalOperationCapDeferrals++;
                    if (lastOutcome == DecisionOutcome.NoOpHoldSteady)
                    {
                        lastOutcome = DecisionOutcome.DeferredByBudget;
                    }

                    break;
                }

                _ = _eventQueue.TryDequeue(out _);
                eventsDrained++;
                executedAnyTier = true;

                // Clear synthetic non-metric temperature crisis flag once its recovery event has been handled without remaining temperature events
                if (ev.Kind == CriticalEventKind.ExtremeTemperatureHazard &&
                    (_eventQueue.ActiveCrisisFlags & ColonyCrisisFlags.ExtremeTemperatureCrisis) != 0 &&
                    !HasQueuedKind(CriticalEventKind.ExtremeTemperatureHazard))
                {
                    _eventQueue.ClearResolvedCrises(ColonyCrisisFlags.ExtremeTemperatureCrisis);
                }
            }
        }

        // 3. Determine whether T1 (Operational), T2 (Strategic), or deferred/resumable planning work is due
        bool allowSpatial =
            t2Scheduled ||
            (_htnResumeCursor.IsActive && _htnResumeCursor.AllowSpatialMutations) ||
            (_pendingDeferredPlanningRetry && _pendingDeferredAllowSpatial);
        bool runPlanningSlice = t1Scheduled || t2Scheduled || deferredWorkDue;

        if (runPlanningSlice)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _pendingDeferredPlanningRetry = true;
                _pendingDeferredAllowSpatial |= allowSpatial;
                double elapsedPlanCancel = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
                _frameCumulativeMicroseconds += elapsedPlanCancel;
                return new TickStepSummary(
                    tick, frameId, executedAnyTier, eventsDrained, directivesEvaluated, htnNodesExpanded,
                    _emittedCountThisTick, lightMutations, spatialMutations, true, deferredByWallClock, true,
                    elapsedPlanCancel, _frameCumulativeMicroseconds, DecisionOutcome.DeferredByBudget);
            }

            if (IsWallClockBudgetExhausted(startStamp))
            {
                deferredByBudget = true;
                deferredByWallClock = true;
                TotalWallClockDeferrals++;
                _pendingDeferredPlanningRetry = true;
                _pendingDeferredAllowSpatial |= allowSpatial;
                lastOutcome = DecisionOutcome.DeferredByBudget;
            }
            else
            {
                executedAnyTier = true;
                _pendingDeferredPlanningRetry = false;
                _pendingDeferredAllowSpatial = false;

                RunUtilityAndHtnPlanningSlice(
                    in snapshot,
                    startStamp,
                    allowSpatialMutations: allowSpatial,
                    ref directivesEvaluated,
                    ref htnNodesExpanded,
                    ref lightMutations,
                    ref spatialMutations,
                    ref deferredByBudget,
                    ref deferredByWallClock,
                    ref lastOutcome,
                    cancellationToken);

                if (!cancellationToken.IsCancellationRequested)
                {
                    if (t1Scheduled)
                    {
                        _lastCompletedT1Tick = tick;
                    }

                    if (t2Scheduled)
                    {
                        _lastCompletedT2Tick = tick;
                    }
                }
            }
        }

        // 4. T3 Social & Population Analytics (skipped completely when observer panel is closed)
        if (t3Due)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                double elapsedT3Cancel = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
                _frameCumulativeMicroseconds += elapsedT3Cancel;
                return new TickStepSummary(
                    tick, frameId, executedAnyTier, eventsDrained, directivesEvaluated, htnNodesExpanded,
                    _emittedCountThisTick, lightMutations, spatialMutations, true, deferredByWallClock, true,
                    elapsedT3Cancel, _frameCumulativeMicroseconds, DecisionOutcome.DeferredByBudget);
            }

            if (IsWallClockBudgetExhausted(startStamp))
            {
                deferredByBudget = true;
                deferredByWallClock = true;
                TotalWallClockDeferrals++;
                if (lastOutcome == DecisionOutcome.NoOpHoldSteady)
                {
                    lastOutcome = DecisionOutcome.DeferredByBudget;
                }
            }
            else
            {
                executedAnyTier = true;
                UpdateSocialAnalytics(in snapshot);
                _lastCompletedT3Tick = tick;
            }
        }

        double totalElapsedUs = _clock.ElapsedMicroseconds(startStamp, _clock.GetTimestampTicks());
        _frameCumulativeMicroseconds += totalElapsedUs;

        return new TickStepSummary(
            GameTick: tick,
            FrameId: frameId,
            ExecutedAnyTier: executedAnyTier,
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

        var pendingEvents = new CriticalEvent[_eventQueue.Count];
        _eventQueue.CopyPendingTo(pendingEvents);

        return new PlannerPersistentStateDto(
            SchemaVersion: PlannerPersistentStateDto.CurrentSchemaVersion,
            BoundWorldId: _boundWorldId,
            BoundMapId: _boundMapId,
            LastAcceptedGeneration: _lastAcceptedGeneration,
            LastProcessedTick: _lastProcessedTick,
            AuthorityEpoch: _authorityEpoch,
            NextCommandSequence: _nextCommandSequence,
            NextDecisionSequence: _nextDecisionSequence,
            Policy: _policy,
            ManualOverride: _manualOverride,
            ActiveCommitment: _activeCommitment,
            ActiveCrisisFlags: _eventQueue.ActiveCrisisFlags,
            BackoffEntries: backoffs,
            Milestones: milestones,
            PendingCriticalEvents: pendingEvents);
    }

    public void RestorePersistentState(PlannerPersistentStateDto state)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.ValidateForRestore();

        // Advance authority epoch past both the live engine's current epoch AND the persisted epoch
        // so NO proposal captured prior to RestorePersistentState can ever validate after restoration!
        ulong nextEpoch = Math.Max(
            checked(_authorityEpoch.Value + 1UL),
            checked(state.AuthorityEpoch.Value + 1UL));
        _authorityEpoch = new AuthorityEpoch(nextEpoch);

        InvalidateOutstandingProposals(advanceAuthorityEpoch: false);
        ClearAuditRings();

        _eventQueue.ClearAll();
        _decisionLedger.Clear();
        _milestoneLedger.Clear();
        _htnResumeCursor = HtnResumeCursor.None;
        _pendingDeferredPlanningRetry = false;
        _pendingDeferredAllowSpatial = false;
        _contradictionLoggedForCurrentPolicy = false;

        _boundWorldId = state.BoundWorldId;
        _boundMapId = state.BoundMapId;
        _lastAcceptedGeneration = state.LastAcceptedGeneration;
        _lastProcessedTick = state.LastProcessedTick;
        _lastCompletedT0HeartbeatTick = -1L;
        _lastCompletedT1Tick = -1L;
        _lastCompletedT2Tick = -1L;
        _lastCompletedT3Tick = -1L;

        _nextCommandSequence = state.NextCommandSequence;
        _minimumValidCommandSequence = checked(state.NextCommandSequence + 1UL);
        _nextDecisionSequence = state.NextDecisionSequence;
        _policy = state.Policy.ValidateAndClamp();
        _manualOverride = state.ManualOverride.Validate();
        _activeCommitment = state.ActiveCommitment;

        if (state.PendingCriticalEvents is { Length: > 0 })
        {
            _eventQueue.RestorePendingEvents(state.PendingCriticalEvents);
        }

        _eventQueue.RestoreCrisisFlags(_eventQueue.ActiveCrisisFlags | state.ActiveCrisisFlags);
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

        InvalidateOutstandingProposals(advanceAuthorityEpoch: true);
        ClearAuditRings();

        _boundWorldId = worldId;
        _boundMapId = mapId;
        _lastAcceptedGeneration = SnapshotGeneration.Zero;
        _lastProcessedTick = -1L;
        _lastCompletedT0HeartbeatTick = -1L;
        _lastCompletedT1Tick = -1L;
        _lastCompletedT2Tick = -1L;
        _lastCompletedT3Tick = -1L;

        _activeCommitment = ActiveDirectiveCommitment.None;
        _htnResumeCursor = HtnResumeCursor.None;
        _pendingDeferredPlanningRetry = false;
        _pendingDeferredAllowSpatial = false;
        _contradictionLoggedForCurrentPolicy = false;
        _eventQueue.ClearAll();
        _backoffTable.Clear();
    }

    private void ClearStepOutputBuffer()
    {
        if (_emittedCountThisTick > 0)
        {
            Array.Clear(_emittedProposalsBuffer, 0, _emittedCountThisTick);
            _emittedCountThisTick = 0;
        }
    }

    private void InvalidateOutstandingProposals(bool advanceAuthorityEpoch)
    {
        ClearStepOutputBuffer();
        if (advanceAuthorityEpoch)
        {
            _authorityEpoch = _authorityEpoch.Next();
            _minimumValidCommandSequence = checked(_nextCommandSequence + 1UL);
        }
    }

    private void ClearAuditRings()
    {
        Array.Clear(_issuedProposalsRing, 0, _issuedProposalsRing.Length);
        Array.Clear(_consumedCommandIds, 0, _consumedCommandIds.Length);
        Array.Clear(_feedbackAuditRing, 0, _feedbackAuditRing.Length);
        _issuedProposalsCursor = 0;
        _consumedCursor = 0;
        _feedbackCursor = 0;
    }

    private void RecordIssuedProposalAudit(in ProposedCommand proposal)
    {
        _issuedProposalsRing[_issuedProposalsCursor] = new IssuedProposalAuditEntry(
            proposal.Id.Sequence,
            proposal.Signature,
            _authorityEpoch,
            proposal.DeliveryMode);
        _issuedProposalsCursor = (_issuedProposalsCursor + 1) % _issuedProposalsRing.Length;
    }

    private bool TryFindIssuedProposalAudit(ulong sequence, out IssuedProposalAuditEntry entry)
    {
        for (int i = 0; i < _issuedProposalsRing.Length; i++)
        {
            if (_issuedProposalsRing[i].Sequence == sequence)
            {
                entry = _issuedProposalsRing[i];
                return true;
            }
        }

        entry = default;
        return false;
    }

    private bool IsCommandConsumed(ulong sequence)
    {
        for (int i = 0; i < _consumedCommandIds.Length; i++)
        {
            if (_consumedCommandIds[i] == sequence)
            {
                return true;
            }
        }

        return false;
    }

    private void MarkCommandConsumed(ulong sequence)
    {
        if (sequence == 0UL || IsCommandConsumed(sequence))
        {
            return;
        }

        _consumedCommandIds[_consumedCursor] = sequence;
        _consumedCursor = (_consumedCursor + 1) % _consumedCommandIds.Length;
    }

    private bool HasQueuedKind(CriticalEventKind kind)
    {
        if (_eventQueue.Count == 0)
        {
            return false;
        }

        Span<CriticalEvent> scratch = _eventQueue.Count <= 32
            ? stackalloc CriticalEvent[32]
            : new CriticalEvent[_eventQueue.Count];
        int copied = _eventQueue.CopyPendingTo(scratch);
        for (int i = 0; i < copied; i++)
        {
            if (scratch[i].Kind == kind)
            {
                return true;
            }
        }

        return false;
    }

    private bool ValidateAndBindSnapshotIdentity(in ColonyStateSnapshot snapshot, out bool isRepeatSameTick)
    {
        isRepeatSameTick = false;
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

        isRepeatSameTick = _lastProcessedTick >= 0 && snapshot.Header.GameTick == _lastProcessedTick;
        _lastAcceptedGeneration = snapshot.Header.Generation;
        _lastProcessedTick = snapshot.Header.GameTick;
        return true;
    }

    private void TryProcessPeekedCriticalEvent(
        in CriticalEvent ev,
        in ColonyStateSnapshot snapshot,
        ref int lightMutations,
        ref DecisionOutcome lastOutcome,
        out bool mustPreserveInQueue)
    {
        mustPreserveInQueue = false;

        DirectiveDomain domain;
        CommandKind cmdKind;
        WorkFocusTarget focus;
        ExpectedStateGuard guard = ExpectedStateGuard.None;
        string cmdLocKey;
        string reasonKey;

        switch (ev.Kind)
        {
            case CriticalEventKind.LifeThreateningInjury:
                domain = DirectiveDomain.MedicalCare;
                cmdKind = CommandKind.PrioritizeMedicalTending;
                focus = WorkFocusTarget.Doctoring;
                guard = new ExpectedStateGuard(StateGuardKind.BleedingOrInjuredAboveZero, 0.0f);
                cmdLocKey = "CA.Command.PrioritizeMedicalTending";
                reasonKey = "CA.Explain.Reason.EventBleedingEmergency";
                break;

            case CriticalEventKind.IndoorFireDetected:
                domain = DirectiveDomain.BasicSafetyAndDefense;
                cmdKind = CommandKind.ExtinguishCriticalFire;
                focus = WorkFocusTarget.Firefighting;
                guard = new ExpectedStateGuard(StateGuardKind.ActiveFireAboveZero, 0.0f);
                cmdLocKey = "CA.Command.ExtinguishCriticalFire";
                reasonKey = "CA.Explain.Reason.EventIndoorFire";
                break;

            case CriticalEventKind.HostileThreatDetected:
                domain = DirectiveDomain.BasicSafetyAndDefense;
                cmdKind = CommandKind.DraftDefensiveReadiness;
                focus = WorkFocusTarget.None;
                guard = new ExpectedStateGuard(StateGuardKind.HostileThreatAbove, 0.05f);
                cmdLocKey = "CA.Command.DraftDefensiveReadiness";
                reasonKey = "CA.Explain.Reason.EventHostileThreat";
                break;

            case CriticalEventKind.CriticalStarvationAlert:
                domain = DirectiveDomain.FoodSecurity;
                cmdKind = CommandKind.EnsureMealProductionBill;
                focus = WorkFocusTarget.Cooking;
                guard = new ExpectedStateGuard(StateGuardKind.NutritionDaysBelow, 15.0f);
                cmdLocKey = "CA.Command.EnsureMealProductionBill";
                reasonKey = "CA.Explain.Reason.EventCriticalStarvation";
                break;

            case CriticalEventKind.EvacuationRequested:
                // Relocation requires explicit Relocation + Expeditions permission — NEVER overridden by T0 emergency!
                domain = DirectiveDomain.BasicSafetyAndDefense;
                cmdKind = CommandKind.RelocateColonyEvacuation;
                focus = WorkFocusTarget.None;
                cmdLocKey = "CA.Command.RelocateColonyEvacuation";
                reasonKey = "CA.Explain.Reason.EventEvacuationRequested";
                break;

            case CriticalEventKind.EndgameActivationRequested:
                // Irreversible endgame hard gate — NEVER overridden by T0 emergency!
                domain = DirectiveDomain.EndgameActivation;
                cmdKind = CommandKind.TriggerIrreversibleEndgame;
                focus = WorkFocusTarget.None;
                cmdLocKey = "CA.Command.TriggerIrreversibleEndgame";
                reasonKey = "CA.Explain.Reason.EventEndgameRequested";
                break;

            case CriticalEventKind.ExtremeTemperatureHazard:
                domain = DirectiveDomain.BasicSafetyAndDefense;
                cmdKind = CommandKind.RouteCiviliansToSafeArea;
                focus = WorkFocusTarget.None;
                cmdLocKey = "CA.Command.RouteCiviliansToSafeArea";
                reasonKey = "CA.Explain.Reason.EventTemperatureHazard";
                break;

            default:
                lastOutcome = DecisionOutcome.BlockedByPermission;
                return;
        }

        if (!CommandPolicyRegistry.TryGetCanonicalSpec(cmdKind, focus, out CanonicalCommandSpec canonical))
        {
            lastOutcome = DecisionOutcome.BlockedByPermission;
            return;
        }

        PolicyGateVerdict gate = PolicyEvaluator.EvaluateActionGate(
            in _policy,
            in _manualOverride,
            in snapshot,
            domain,
            canonical.RequiredPermissions,
            canonical.RequiredCapabilities,
            canonical.IsIrreversibleEndgameAction,
            canonical.MinimumRiskLevel);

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

        // Preserve actionable T0 event in queue when per-tick mutation cap is exhausted rather than dropping it!
        if (lightMutations >= _budget.MaxLightweightMutationsPerTick ||
            _emittedCountThisTick >= _emittedProposalsBuffer.Length)
        {
            mustPreserveInQueue = true;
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
            CostClass: canonical.MinimumCostClass,
            DeliveryMode: delivery,
            RequiredPermissions: canonical.RequiredPermissions,
            RequiredCapabilities: canonical.RequiredCapabilities,
            IsIrreversibleEndgameAction: canonical.IsIrreversibleEndgameAction,
            ActionRiskLevel: canonical.MinimumRiskLevel,
            IsExperimentalSessionTagged: _policy.Mode == AutonomyOperatingMode.Experimenter,
            UtilityScore: Math.Clamp(ev.SeverityNormalized, 0.0f, 1.0f),
            LocalizationKey: cmdLocKey,
            Precondition: new CommandPrecondition(
                ExpectedWorldId: snapshot.Header.WorldId,
                ExpectedMapId: snapshot.Header.MapId,
                MinimumGeneration: snapshot.Header.Generation,
                MaximumGeneration: new SnapshotGeneration(snapshot.Header.Generation.Value + 2UL),
                ExpectedAuthorityEpoch: _authorityEpoch,
                ExpectedOperatingMode: _policy.Mode,
                ExpectedPrimaryProfile: _policy.PrimaryProfile,
                IssuedAtTick: snapshot.Header.GameTick,
                ExpiresAtTick: snapshot.Header.GameTick + 180L,
                Guard: guard));

        _emittedProposalsBuffer[_emittedCountThisTick++] = proposal;
        RecordIssuedProposalAudit(in proposal);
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
        long stepStartStamp,
        bool allowSpatialMutations,
        ref int directivesEvaluated,
        ref int htnNodesExpanded,
        ref int lightMutations,
        ref int spatialMutations,
        ref bool deferredByBudget,
        ref bool deferredByWallClock,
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
            _htnResumeCursor = HtnResumeCursor.None;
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
            _htnResumeCursor = HtnResumeCursor.None;
        }
        else if (_activeCommitment.Domain != winner.Domain)
        {
            DirectiveSpecification spec = UtilityScorer.GetSpecification(winner.Domain);
            _activeCommitment = new ActiveDirectiveCommitment(
                winner.Domain,
                snapshot.Header.GameTick,
                snapshot.Header.GameTick + spec.MinimumCommitmentTicks);
        }

        // Cooperative inter-stage check between Utility AI scoring and bounded HTN decomposition
        if (cancellationToken.IsCancellationRequested)
        {
            deferredByBudget = true;
            _pendingDeferredPlanningRetry = true;
            _pendingDeferredAllowSpatial |= allowSpatialMutations;
            lastOutcome = DecisionOutcome.DeferredByBudget;
            return;
        }

        if (IsWallClockBudgetExhausted(stepStartStamp))
        {
            deferredByBudget = true;
            deferredByWallClock = true;
            TotalWallClockDeferrals++;
            _pendingDeferredPlanningRetry = true;
            _pendingDeferredAllowSpatial |= allowSpatialMutations;
            lastOutcome = DecisionOutcome.DeferredByBudget;
            return;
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
            cancellationToken,
            _authorityEpoch,
            winner.PrimaryMetricValue,
            allowSpatialMutations);

        htnNodesExpanded += expanded;

        if (planOutcome != HtnPlanOutcome.PlanFound || planCount == 0)
        {
            lastOutcome = planOutcome switch
            {
                HtnPlanOutcome.BlockedByPermission => contradictionDetected
                    ? DecisionOutcome.ContradictionFallback
                    : DecisionOutcome.BlockedByPermission,
                HtnPlanOutcome.BlockedByCapability => DecisionOutcome.BlockedByMissingCapability,
                HtnPlanOutcome.BlockedByBackoff => DecisionOutcome.BlockedByBackoff,
                HtnPlanOutcome.DeferredNodeLimitReached or HtnPlanOutcome.Cancelled => DecisionOutcome.DeferredByBudget,
                _ => contradictionDetected ? DecisionOutcome.ContradictionFallback : DecisionOutcome.NoOpHoldSteady,
            };

            if (lastOutcome == DecisionOutcome.DeferredByBudget)
            {
                deferredByBudget = true;
                TotalOperationCapDeferrals++;
                _pendingDeferredPlanningRetry = true;
                _pendingDeferredAllowSpatial |= allowSpatialMutations;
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
        bool deferredPlanElementByMutationCap = false;
        CommandKind primaryChosenCmd = CommandKind.None;

        for (int i = 0; i < planCount; i++)
        {
            ref readonly ProposedCommand candidate = ref _htnProposalScratch[i];
            if (_emittedCountThisTick >= _emittedProposalsBuffer.Length)
            {
                deferredByBudget = true;
                deferredPlanElementByMutationCap = true;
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
                        deferredPlanElementByMutationCap = true;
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
                    deferredPlanElementByMutationCap = true;
                    TotalOperationCapDeferrals++;
                    continue;
                }

                lightMutations++;
            }

            _emittedProposalsBuffer[_emittedCountThisTick++] = candidate;
            RecordIssuedProposalAudit(in candidate);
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

        if (deferredPlanElementByMutationCap)
        {
            _pendingDeferredPlanningRetry = true;
            _pendingDeferredAllowSpatial |= allowSpatialMutations;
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

    /// <summary>
    /// Rediscovers and coalesces still-active crisis events during the T0 safety heartbeat whenever sticky
    /// <see cref="ColonyCrisisFlags"/> remain raised (for example after a 32-slot burst overflow or cooldown expiry).
    /// </summary>
    private void RediscoverActiveCrisisEventsOnHeartbeat(in ColonyStateSnapshot snapshot)
    {
        ColonyCrisisFlags active = _eventQueue.ActiveCrisisFlags;
        if (active == ColonyCrisisFlags.None)
        {
            return;
        }

        long tick = snapshot.Header.GameTick;
        long maxStale = snapshot.Header.MaxMetricStalenessTicks;

        if ((active & ColonyCrisisFlags.MassCasualtyCrisis) != 0 &&
            snapshot.Safety.LifeThreateningBleedingCount.TryGetFresh(tick, maxStale, out int bleed, out _) &&
            bleed > 0)
        {
            var sig = new ActionSignatureKey(CommandKind.PrioritizeMedicalTending, (int)DirectiveDomain.MedicalCare, 0);
            if (!_backoffTable.IsBackedOffOrCoolingDown(sig, tick, out _))
            {
                _eventQueue.Enqueue(CriticalEventKind.LifeThreateningInjury, targetKey: 0, severityNormalized: 1.0f, currentTick: tick);
            }
        }

        if ((active & ColonyCrisisFlags.MassFireCrisis) != 0 &&
            snapshot.Safety.ActiveIndoorFiresCount.TryGetFresh(tick, maxStale, out int fires, out _) &&
            fires > 0)
        {
            var sig = new ActionSignatureKey(CommandKind.ExtinguishCriticalFire, (int)DirectiveDomain.BasicSafetyAndDefense, 0);
            if (!_backoffTable.IsBackedOffOrCoolingDown(sig, tick, out _))
            {
                _eventQueue.Enqueue(CriticalEventKind.IndoorFireDetected, targetKey: 0, severityNormalized: 0.96f, currentTick: tick);
            }
        }

        if ((active & ColonyCrisisFlags.ActiveRaidCrisis) != 0 &&
            snapshot.Safety.ActiveHostileThreatRatio.TryGetFresh(tick, maxStale, out float threat, out _) &&
            threat > 0.05f)
        {
            var sig = new ActionSignatureKey(CommandKind.DraftDefensiveReadiness, (int)DirectiveDomain.BasicSafetyAndDefense, 0);
            if (!_backoffTable.IsBackedOffOrCoolingDown(sig, tick, out _))
            {
                _eventQueue.Enqueue(CriticalEventKind.HostileThreatDetected, targetKey: 0, severityNormalized: Math.Clamp(threat, 0.85f, 1.0f), currentTick: tick);
            }
        }

        if ((active & ColonyCrisisFlags.CriticalStarvationCrisis) != 0 &&
            snapshot.Resources.NutritionDaysRemaining.TryGetFresh(tick, maxStale, out float food, out _) &&
            food < 3.0f)
        {
            var sig = new ActionSignatureKey(CommandKind.EnsureMealProductionBill, (int)DirectiveDomain.FoodSecurity, 0);
            if (!_backoffTable.IsBackedOffOrCoolingDown(sig, tick, out _))
            {
                _eventQueue.Enqueue(CriticalEventKind.CriticalStarvationAlert, targetKey: 0, severityNormalized: 0.95f, currentTick: tick);
            }
        }

        if ((active & ColonyCrisisFlags.ExtremeTemperatureCrisis) != 0)
        {
            var sig = new ActionSignatureKey(CommandKind.RouteCiviliansToSafeArea, (int)DirectiveDomain.BasicSafetyAndDefense, 0);
            if (!_backoffTable.IsBackedOffOrCoolingDown(sig, tick, out _))
            {
                _eventQueue.Enqueue(CriticalEventKind.ExtremeTemperatureHazard, targetKey: 0, severityNormalized: 0.90f, currentTick: tick);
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
