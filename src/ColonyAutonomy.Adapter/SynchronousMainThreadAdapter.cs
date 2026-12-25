using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Persistence;
using ColonyAutonomy.Core.Planning;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Adapter;

/// <summary>
/// Versioned JSON envelope persisted via <see cref="ISaveStatePersistenceBridge"/> (and mapped to a single
/// clean-removable <c>Verse.Scribe</c> string value in RimWorld 1.7 so removing the mod never corrupts saves).
/// </summary>
public sealed record AdapterPersistentEnvelope(
    int EnvelopeSchemaVersion,
    string RimWorldTargetVersion,
    PlannerPersistentStateDto PlannerState)
{
    public const int CurrentEnvelopeVersion = 1;
    public const string DefaultPersistenceKey = "ColonyAutonomy.AdapterState.v1";
}

/// <summary>
/// Strictly synchronous, single-main-thread compatibility adapter bridging <see cref="ColonyPlannerEngine"/>
/// to either RimWorld 1.7 (<c>ColonyAutonomy.Game</c>) or <see cref="SyntheticColonyWorld"/>.
///
/// Enforces the mandatory CA-005 integration constraint from CA-004-R2 (issuecomment-8062666597):
/// - All proposal consumption, legitimate game execution, and terminal feedback run synchronously on the
///   bound simulation main thread; zero deferred callbacks are retained across authority, world, or save reloads.
/// - A live-session monotonic <see cref="CurrentSessionNonce"/> advances on every policy/override/stop/rebind/restore
///   transition and NEVER rolls back when restoring an older save, preventing delayed/replayed feedback from
///   colliding with a reissued <see cref="CommandId"/> sequence.
/// </summary>
public sealed class SynchronousMainThreadAdapter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            new JsonStringEnumConverter(),
            new ProfileIdJsonConverter(),
            new ObjectiveIdJsonConverter(),
        },
    };

    private sealed class ProfileIdJsonConverter : JsonConverter<ProfileId>
    {
        public override ProfileId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            string? raw = reader.GetString();
            return string.IsNullOrWhiteSpace(raw) ? ProfileId.None : new ProfileId(raw);
        }

        public override void Write(Utf8JsonWriter writer, ProfileId value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.IsWellFormed ? value.Value : ProfileId.None.Value);
    }

    private sealed class ObjectiveIdJsonConverter : JsonConverter<ObjectiveId>
    {
        public override ObjectiveId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            string? raw = reader.GetString();
            return string.IsNullOrWhiteSpace(raw) ? ObjectiveId.None : new ObjectiveId(raw);
        }

        public override void Write(Utf8JsonWriter writer, ObjectiveId value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.IsWellFormed ? value.Value : ObjectiveId.None.Value);
    }

    private readonly ColonyPlannerEngine _engine;
    private readonly IGameWorldReader _worldReader;
    private readonly IMainThreadActionSink _actionSink;
    private readonly HostRuntimeDescriptor _hostRuntime;
    private readonly int _boundMainThreadId;

    // Preallocated scratch buffers to keep steady-state ticks allocation-free
    private readonly ProposedCommand[] _stepProposalScratch = new ProposedCommand[16];
    private readonly ProposedCommand[] _advisoryProposalBuffer = new ProposedCommand[16];
    private int _advisoryCount;

    // Live-session monotonic nonce that NEVER resets when restoring an older save!
    private ulong _currentSessionNonce = 1UL;

    public ColonyPlannerEngine Engine => _engine;
    public HostRuntimeDescriptor HostRuntime => _hostRuntime;
    public CompatibilityCheckResult Compatibility { get; }
    public ulong CurrentSessionNonce => _currentSessionNonce;
    public AuthorityEpoch CurrentAuthorityEpoch => _engine.CurrentAuthorityEpoch;
    public int BoundMainThreadId => _boundMainThreadId;
    public long TotalSessionTransitions { get; private set; }
    public long TotalStaleSessionFeedbackRejections { get; private set; }
    public long TotalExecutedMutations { get; private set; }

    public ReadOnlySpan<ProposedCommand> LastAdvisoryProposals =>
        _advisoryProposalBuffer.AsSpan(0, _advisoryCount);

    public SynchronousMainThreadAdapter(
        ColonyPlannerEngine engine,
        IGameWorldReader worldReader,
        IMainThreadActionSink actionSink,
        HostRuntimeDescriptor hostRuntime,
        int? mainThreadId = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(worldReader);
        ArgumentNullException.ThrowIfNull(actionSink);

        CompatibilityCheckResult check = RimWorld17CompatibilityValidator.ValidateHostRuntime(in hostRuntime);
        if (!check.IsCompatible)
        {
            throw new InvalidOperationException(
                "Host runtime failed RimWorld 1.7 / Port17 compatibility validation: " +
                string.Join("; ", check.Errors));
        }

        _engine = engine;
        _worldReader = worldReader;
        _actionSink = actionSink;
        _hostRuntime = hostRuntime;
        Compatibility = check;
        _boundMainThreadId = mainThreadId ?? Environment.CurrentManagedThreadId;
    }

    public void UpdatePolicy(in ColonyPolicyConfig policy)
    {
        EnsureMainThread();
        AdvanceSessionAndFlushTransientState();
        _engine.UpdatePolicy(in policy);
    }

    public void SetManualOverride(in ManualOverrideState manualOverride)
    {
        EnsureMainThread();
        AdvanceSessionAndFlushTransientState();
        _engine.SetManualOverride(in manualOverride);
    }

    public void EngageEmergencyStop(long currentTick, bool clearPendingQueuesAndCommitments = true)
    {
        EnsureMainThread();
        AdvanceSessionAndFlushTransientState();
        _engine.EngageEmergencyStop(clearPendingQueuesAndCommitments, currentTick);
    }

    public void ClearEmergencyStopAndResume()
    {
        EnsureMainThread();
        AdvanceSessionAndFlushTransientState();
        _engine.ClearEmergencyStopAndResume();
    }

    public void BindNewWorldOrMap(WorldId worldId, MapId mapId)
    {
        EnsureMainThread();
        AdvanceSessionAndFlushTransientState();
        _engine.BindNewWorldOrMap(worldId, mapId);
    }

    public bool EnqueueCriticalEvent(CriticalEventKind kind, int targetKey, float severityNormalized, long currentTick)
    {
        EnsureMainThread();
        return _engine.EnqueueCriticalEvent(kind, targetKey, severityNormalized, currentTick);
    }

    /// <summary>
    /// Executes one bounded main-thread adapter tick:
    /// 1. In <see cref="AutonomyOperatingMode.Classic"/> mode, skips planning and executes zero mutations.
    /// 2. Otherwise captures a cursor-bounded snapshot slice, runs <see cref="ColonyPlannerEngine.StepTick"/>,
    ///    and synchronously consumes, executes, and reports feedback for every executable proposal within
    ///    discrete structural caps.
    /// </summary>
    public AdapterTickOutcome StepAndExecuteOnMainThread(
        long frameId = 0,
        bool observerPanelOpen = false,
        int maxEntitiesToScan = 16,
        CancellationToken cancellationToken = default)
    {
        EnsureMainThread();
        _advisoryCount = 0;

        if (_engine.Policy.Mode == AutonomyOperatingMode.Classic)
        {
            return new AdapterTickOutcome(
                GameTick: -1L,
                FrameId: frameId,
                SessionNonce: _currentSessionNonce,
                AuthorityEpoch: _engine.CurrentAuthorityEpoch,
                PlannerSummary: new TickStepSummary(
                    -1L, frameId, false, 0, 0, 0, 0, 0, 0, false, false, false, 0.0, 0.0, DecisionOutcome.NoOpHoldSteady),
                AdvisoryProposalsCaptured: 0,
                ExecutableProposalsAttempted: 0,
                ExecutableProposalsSucceeded: 0,
                ExecutableProposalsFailed: 0,
                ExecutableProposalsRejectedAtBoundary: 0,
                SkippedClassicInactive: true);
        }

        ColonyStateSnapshot snapshot = _worldReader.CaptureSnapshotSlice(maxEntitiesToScan);
        if (!snapshot.HasValidIdentity)
        {
            return new AdapterTickOutcome(
                GameTick: snapshot.Header.GameTick,
                FrameId: frameId,
                SessionNonce: _currentSessionNonce,
                AuthorityEpoch: _engine.CurrentAuthorityEpoch,
                PlannerSummary: new TickStepSummary(
                    snapshot.Header.GameTick, frameId, false, 0, 0, 0, 0, 0, 0, false, false, false, 0.0, 0.0, DecisionOutcome.BlockedByStaleOrUnknownState),
                AdvisoryProposalsCaptured: 0,
                ExecutableProposalsAttempted: 0,
                ExecutableProposalsSucceeded: 0,
                ExecutableProposalsFailed: 0,
                ExecutableProposalsRejectedAtBoundary: 0,
                SkippedClassicInactive: false);
        }

        // Bind world/map lazily on first valid snapshot if unbound
        if (!_engine.BoundWorldId.IsValid || !_engine.BoundMapId.IsValid)
        {
            BindNewWorldOrMap(snapshot.Header.WorldId, snapshot.Header.MapId);
        }

        TickStepSummary summary = _engine.StepTick(in snapshot, frameId, observerPanelOpen, cancellationToken);
        ReadOnlySpan<ProposedCommand> emitted = _engine.LastStepProposals;
        int emittedCount = Math.Min(emitted.Length, _stepProposalScratch.Length);
        for (int i = 0; i < emittedCount; i++)
        {
            _stepProposalScratch[i] = emitted[i];
        }

        int attempted = 0;
        int succeeded = 0;
        int failed = 0;
        int rejectedBoundary = 0;

        for (int i = 0; i < emittedCount; i++)
        {
            ref readonly ProposedCommand proposal = ref _stepProposalScratch[i];
            if (proposal.DeliveryMode == CommandDeliverySemantics.AdvisorySuggestionOnly)
            {
                if (_advisoryCount < _advisoryProposalBuffer.Length)
                {
                    _advisoryProposalBuffer[_advisoryCount++] = proposal;
                }

                continue;
            }

            if (proposal.CostClass == MutationCostClass.ZeroMutationNoOp)
            {
                continue;
            }

            attempted++;
            PreconditionValidationStatus consumeStatus = _engine.TryConsumeProposalForExecution(in proposal, in snapshot);
            if (consumeStatus != PreconditionValidationStatus.ValidForExecution)
            {
                rejectedBoundary++;
                continue;
            }

            var lease = new ExecutionLeaseToken(
                SessionNonce: _currentSessionNonce,
                AuthorityEpoch: _engine.CurrentAuthorityEpoch,
                WorldId: snapshot.Header.WorldId,
                MapId: snapshot.Header.MapId,
                CommandId: proposal.Id,
                Signature: proposal.Signature,
                ConsumedAtTick: snapshot.Header.GameTick);

            ActionFeedbackOutcome outcome = _actionSink.ExecuteLegitimateAction(in proposal, in snapshot, in lease);
            ScopedFeedbackStatus fbStatus = TryReportScopedFeedback(
                in lease,
                outcome,
                reportedAtTick: snapshot.Header.GameTick,
                out _,
                out _);

            if (fbStatus == ScopedFeedbackStatus.Accepted && outcome == ActionFeedbackOutcome.Succeeded)
            {
                succeeded++;
                TotalExecutedMutations++;
            }
            else if (fbStatus == ScopedFeedbackStatus.Accepted)
            {
                failed++;
            }
            else
            {
                rejectedBoundary++;
            }
        }

        return new AdapterTickOutcome(
            GameTick: snapshot.Header.GameTick,
            FrameId: frameId,
            SessionNonce: _currentSessionNonce,
            AuthorityEpoch: _engine.CurrentAuthorityEpoch,
            PlannerSummary: summary,
            AdvisoryProposalsCaptured: _advisoryCount,
            ExecutableProposalsAttempted: attempted,
            ExecutableProposalsSucceeded: succeeded,
            ExecutableProposalsFailed: failed,
            ExecutableProposalsRejectedAtBoundary: rejectedBoundary,
            SkippedClassicInactive: false);
    }

    /// <summary>
    /// Manually consumes a proposal on the main thread and issues a session-bound <see cref="ExecutionLeaseToken"/>
    /// (used by deterministic tests and explicit adapter hooks verifying older-save sequence reuse protection).
    /// </summary>
    public bool TryConsumeProposalWithLease(
        in ProposedCommand proposal,
        in ColonyStateSnapshot liveSnapshot,
        out ExecutionLeaseToken lease,
        out PreconditionValidationStatus validationStatus)
    {
        EnsureMainThread();
        validationStatus = _engine.TryConsumeProposalForExecution(in proposal, in liveSnapshot);
        if (validationStatus != PreconditionValidationStatus.ValidForExecution)
        {
            lease = default;
            return false;
        }

        lease = new ExecutionLeaseToken(
            SessionNonce: _currentSessionNonce,
            AuthorityEpoch: _engine.CurrentAuthorityEpoch,
            WorldId: liveSnapshot.Header.WorldId,
            MapId: liveSnapshot.Header.MapId,
            CommandId: proposal.Id,
            Signature: proposal.Signature,
            ConsumedAtTick: liveSnapshot.Header.GameTick);
        return true;
    }

    /// <summary>
    /// Reports terminal execution feedback strictly bound to an <see cref="ExecutionLeaseToken"/>.
    /// Rejects any delayed or replayed feedback captured prior to a policy change, emergency stop,
    /// world/map rebind, or older-save restoration — even if <see cref="CommandId.Sequence"/> and
    /// <see cref="ActionSignatureKey"/> were subsequently reissued after rolling back to an older save.
    /// </summary>
    public ScopedFeedbackStatus TryReportScopedFeedback(
        in ExecutionLeaseToken lease,
        ActionFeedbackOutcome outcome,
        long reportedAtTick,
        out FailureBackoffEntry resultEntry,
        out FeedbackRejectionReason coreRejectionReason,
        int successCooldownTicks = 250)
    {
        resultEntry = default;
        coreRejectionReason = FeedbackRejectionReason.None;

        if (Environment.CurrentManagedThreadId != _boundMainThreadId)
        {
            return ScopedFeedbackStatus.RejectedWrongThread;
        }

        if (!lease.IsValid || !ActionExecutionFeedback.IsDefinedOutcome(outcome) || reportedAtTick < 0)
        {
            return ScopedFeedbackStatus.RejectedMalformedLease;
        }

        if (lease.SessionNonce != _currentSessionNonce)
        {
            TotalStaleSessionFeedbackRejections++;
            return ScopedFeedbackStatus.RejectedStaleSessionOrSaveReload;
        }

        if (lease.AuthorityEpoch != _engine.CurrentAuthorityEpoch ||
            lease.WorldId != _engine.BoundWorldId ||
            lease.MapId != _engine.BoundMapId)
        {
            TotalStaleSessionFeedbackRejections++;
            return ScopedFeedbackStatus.RejectedStaleEpochOrWorld;
        }

        var feedback = new ActionExecutionFeedback(
            lease.CommandId,
            lease.Signature,
            outcome,
            reportedAtTick);

        if (!_engine.TryRecordCommandFeedback(in feedback, out resultEntry, out coreRejectionReason, successCooldownTicks))
        {
            return ScopedFeedbackStatus.RejectedByPlannerCore;
        }

        return ScopedFeedbackStatus.Accepted;
    }

    /// <summary>Serializes planner state to a clean-removable UTF-8 JSON envelope for Verse.Scribe or synthetic save slots.</summary>
    public string ExportPersistentEnvelopeJson()
    {
        EnsureMainThread();
        var envelope = new AdapterPersistentEnvelope(
            EnvelopeSchemaVersion: AdapterPersistentEnvelope.CurrentEnvelopeVersion,
            RimWorldTargetVersion: _hostRuntime.RimWorldVersionString,
            PlannerState: _engine.ExportPersistentState());
        return JsonSerializer.Serialize(envelope, SerializerOptions);
    }

    public void SaveToPersistence(ISaveStatePersistenceBridge persistence, string key = AdapterPersistentEnvelope.DefaultPersistenceKey)
    {
        EnsureMainThread();
        ArgumentNullException.ThrowIfNull(persistence);
        persistence.WriteSerializedState(key, ExportPersistentEnvelopeJson());
    }

    /// <summary>
    /// Restores planner state from a persisted JSON envelope, advancing <see cref="CurrentSessionNonce"/>
    /// monotonically and flushing all transient advisory/staged state so pre-restore leases can never replay
    /// even when restoring an older save that resets <c>NextCommandSequence</c>.
    /// </summary>
    public void ImportPersistentEnvelopeJson(string utf8Json)
    {
        EnsureMainThread();
        if (string.IsNullOrWhiteSpace(utf8Json))
        {
            throw new ArgumentException("Persisted adapter state JSON cannot be empty.", nameof(utf8Json));
        }

        AdapterPersistentEnvelope? envelope = JsonSerializer.Deserialize<AdapterPersistentEnvelope>(utf8Json, SerializerOptions);
        if (envelope is null || envelope.PlannerState is null)
        {
            throw new InvalidOperationException("Failed to deserialize AdapterPersistentEnvelope.");
        }

        if (envelope.EnvelopeSchemaVersion != AdapterPersistentEnvelope.CurrentEnvelopeVersion)
        {
            throw new InvalidOperationException(
                $"Unsupported AdapterPersistentEnvelope version {envelope.EnvelopeSchemaVersion} " +
                $"(expected {AdapterPersistentEnvelope.CurrentEnvelopeVersion}).");
        }

        // Validate planner payload strictly BEFORE advancing session nonce or flushing transient state!
        envelope.PlannerState.ValidateForRestore();

        AdvanceSessionAndFlushTransientState();
        _engine.RestorePersistentState(envelope.PlannerState);
    }

    public bool TryLoadFromPersistence(
        ISaveStatePersistenceBridge persistence,
        string key = AdapterPersistentEnvelope.DefaultPersistenceKey)
    {
        EnsureMainThread();
        ArgumentNullException.ThrowIfNull(persistence);
        if (!persistence.TryReadSerializedState(key, out string payload) || string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        ImportPersistentEnvelopeJson(payload);
        return true;
    }

    private void AdvanceSessionAndFlushTransientState()
    {
        _currentSessionNonce = checked(_currentSessionNonce + 1UL);
        TotalSessionTransitions++;
        _advisoryCount = 0;
        Array.Clear(_advisoryProposalBuffer, 0, _advisoryProposalBuffer.Length);
        Array.Clear(_stepProposalScratch, 0, _stepProposalScratch.Length);
    }

    private void EnsureMainThread()
    {
        if (Environment.CurrentManagedThreadId != _boundMainThreadId)
        {
            throw new InvalidOperationException(
                $"ColonyAutonomy adapter violation: main-thread-only API invoked on thread {Environment.CurrentManagedThreadId} " +
                $"(bound main thread: {_boundMainThreadId}).");
        }
    }
}
