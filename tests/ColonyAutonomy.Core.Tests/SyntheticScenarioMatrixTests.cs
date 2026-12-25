using System;
using System.Collections.Generic;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Planning;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Simulation;
using ColonyAutonomy.Core.State;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class SyntheticScenarioMatrixTests
{
    private sealed class FakeCleanRoomAdapter : IGameWorldReader, IGameCommandExecutor
    {
        private ColonyStateSnapshot _liveSnapshot;
        private readonly HashSet<ulong> _consumedSequences = [];
        public List<ProposedCommand> ExecutedCommands { get; } = [];
        public List<ProposedCommand> AdvisoryCommands { get; } = [];

        public FakeCleanRoomAdapter(ColonyStateSnapshot initialSnapshot)
        {
            _liveSnapshot = initialSnapshot;
        }

        public void UpdateLiveSnapshot(in ColonyStateSnapshot next) => _liveSnapshot = next;

        public ColonyStateSnapshot CaptureSnapshotSlice(int maxEntitiesToScan)
        {
            Assert.True(maxEntitiesToScan > 0);
            return _liveSnapshot;
        }

        public ActionExecutionFeedback ValidateAndExecuteOnMainThread(
            in ProposedCommand proposal,
            in ColonyStateSnapshot liveSnapshot,
            in ColonyPolicyConfig livePolicy,
            in ManualOverrideState liveOverride,
            AuthorityEpoch liveAuthorityEpoch = default)
        {
            if (proposal.DeliveryMode == CommandDeliverySemantics.AdvisorySuggestionOnly)
            {
                AdvisoryCommands.Add(proposal);
                return new ActionExecutionFeedback(
                    proposal.Id,
                    proposal.Signature,
                    ActionFeedbackOutcome.Succeeded,
                    liveSnapshot.Header.GameTick);
            }

            if (_consumedSequences.Contains(proposal.Id.Sequence))
            {
                return new ActionExecutionFeedback(
                    proposal.Id,
                    proposal.Signature,
                    ActionFeedbackOutcome.FailedStalePrecondition,
                    liveSnapshot.Header.GameTick);
            }

            PreconditionValidationStatus check = proposal.Precondition.ValidateAtExecutionBoundary(
                in proposal,
                in liveSnapshot,
                in livePolicy,
                in liveOverride,
                liveAuthorityEpoch);

            if (check != PreconditionValidationStatus.ValidForExecution)
            {
                return new ActionExecutionFeedback(
                    proposal.Id,
                    proposal.Signature,
                    ActionFeedbackOutcome.FailedStalePrecondition,
                    liveSnapshot.Header.GameTick);
            }

            _consumedSequences.Add(proposal.Id.Sequence);
            ExecutedCommands.Add(proposal);
            return new ActionExecutionFeedback(
                proposal.Id,
                proposal.Signature,
                ActionFeedbackOutcome.Succeeded,
                liveSnapshot.Header.GameTick);
        }
    }

    private sealed class CustomShelterBoostWeightProvider : IStrategicDirectiveWeightProvider
    {
        public float GetDomainWeight(DirectiveDomain domain, in ColonyPolicyConfig policy, in ColonyStateSnapshot snapshot) =>
            domain == DirectiveDomain.ShelterAndBeds ? 1.85f : 0.50f;
    }

    [Fact]
    public void BoundaryPorts_IGameWorldReader_IGameCommandExecutor_And_IStrategicDirectiveWeightProvider_IntegrateCleanly()
    {
        var world = new WorldId(101);
        var map = new MapId(1);
        ColonyStateSnapshot initial = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 50,
            livingColonists: 10, nutritionDays: 7.0f, enclosedBeds: 5, buildingMaterials: 150);

        var adapter = new FakeCleanRoomAdapter(initial);
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault(),
            customWeightProvider: new CustomShelterBoostWeightProvider());

        ColonyStateSnapshot captured = adapter.CaptureSnapshotSlice(maxEntitiesToScan: 16);
        Assert.True(captured.HasValidIdentity);
        TickStepSummary summary = engine.StepTick(in captured);
        Assert.True(summary.ProposalsEmitted > 0);
        Assert.Equal(DirectiveDomain.ShelterAndBeds, engine.LastStepProposals[0].SourceDirective);

        foreach (ProposedCommand cmd in engine.LastStepProposals)
        {
            Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.TryConsumeProposalForExecution(in cmd, in captured));
            ActionExecutionFeedback fb = adapter.ValidateAndExecuteOnMainThread(
                in cmd,
                in captured,
                engine.Policy,
                engine.ManualOverride,
                engine.CurrentAuthorityEpoch);
            Assert.Equal(ActionFeedbackOutcome.Succeeded, fb.Outcome);
            engine.RecordCommandFeedback(in fb);
        }

        Assert.NotEmpty(adapter.ExecutedCommands);

        // If the live world moved to another map before execution, ValidateAndExecuteOnMainThread rejects stale proposal fail-closed
        ProposedCommand staleProposal = adapter.ExecutedCommands[0];
        ColonyStateSnapshot movedMap = captured with { Header = captured.Header with { MapId = new MapId(2) } };
        ActionExecutionFeedback rejected = adapter.ValidateAndExecuteOnMainThread(
            in staleProposal,
            in movedMap,
            engine.Policy,
            engine.ManualOverride,
            engine.CurrentAuthorityEpoch);
        Assert.Equal(ActionFeedbackOutcome.FailedStalePrecondition, rejected.Outcome);
    }

    [Fact]
    public void ConflictingPriorities_BleedingInjuryPreemptsFoodShortageAndShelterDeficit()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());

        // Simultaneous crisis: food low (3.5 days), bed deficit (4/10 beds), AND 2 bleeding colonists!
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), gameTick: 30,
            livingColonists: 10, nutritionDays: 3.5f, enclosedBeds: 4, bleedingCount: 2, injuredCount: 2);

        TickStepSummary step = engine.StepTick(in snap);
        Assert.True(step.ProposalsEmitted > 0);
        Assert.Equal(DirectiveDomain.MedicalCare, engine.LastStepProposals[0].SourceDirective);
        Assert.Equal(DirectiveDomain.MedicalCare, engine.DecisionLedger.Latest.SelectedDirective);
        Assert.NotEqual(DirectiveDomain.None, engine.DecisionLedger.Latest.TopRejectedDirective);
        Assert.True(engine.DecisionLedger.Latest.TopRejectedScore > 0.0f);
    }

    [Fact]
    public void DisabledRuntimeCapabilities_BlockUnsupportedDirectivesAndEventsCleanly()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());

        // MedicalTending and WorkPriorities are BOTH disabled on this runtime adapter
        ColonyStateSnapshot noMedicalCap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), gameTick: 15,
            livingColonists: 6, bleedingCount: 2, injuredCount: 2,
            capabilities: ColonyCapabilityFlags.None);

        engine.EnqueueCriticalEvent(CriticalEventKind.LifeThreateningInjury, targetKey: 7, severityNormalized: 1.0f, currentTick: 15);
        TickStepSummary step = engine.StepTick(in noMedicalCap);

        // Zero executable mutations emitted; T0 event recorded BlockedByMissingCapability
        foreach (ProposedCommand cmd in engine.LastStepProposals)
        {
            Assert.False(cmd.IsExecutableMutation);
        }

        Span<DecisionRecord> records = new DecisionRecord[8];
        int count = engine.DecisionLedger.CopyChronologicalTo(records);
        Assert.True(count >= 1);
        Assert.Equal(DecisionOutcome.BlockedByMissingCapability, records[0].Outcome);
        Assert.True((records[0].ActiveConstraints & PolicyConstraintFlags.MissingRuntimeCapability) != 0);
    }

    [Fact]
    public void BoundedHtnDecomposer_HandlesDirectSelfCycleAndMissingChildTaskIdsSafely()
    {
        // Direct self-cycle: 100 -> 100, followed by branch referencing non-existent TaskId 499
        HtnTaskNode selfCyclic = HtnTaskNode.CreateCompound(
            100,
            "DirectSelfCycleRoot",
            new HtnMethodSpec("SelfLoop", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [100]),
            new HtnMethodSpec("MissingChild", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [499]));

        var net = new HtnTaskNetwork(
            [selfCyclic],
            new Dictionary<DirectiveDomain, int> { [DirectiveDomain.FoodSecurity] = 100 });
        var decomposer = new BoundedHtnDecomposer(net);
        var backoff = new FailureBackoffTable();
        ulong seq = 0;
        HtnResumeCursor cursor = HtnResumeCursor.None;
        Span<ProposedCommand> buf = new ProposedCommand[4];
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), 10, livingColonists: 5);

        HtnPlanOutcome outcome = decomposer.Decompose(
            DirectiveDomain.FoodSecurity, 0.8f, in snap,
            ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            ManualOverrideState.None, HtnPlannerLimits.CreateDefault(),
            backoff, ref seq, ref cursor, buf, out int emitted, out _);

        Assert.Equal(HtnPlanOutcome.CyclePrunedNoPlan, outcome);
        Assert.Equal(0, emitted);
    }

    [Fact]
    public void ScheduleTiers_T1SuppressesSpatialMutationsWhileT2AllowsBoundedSpatialMutations()
    {
        // T1 due at tick 10, T2 NOT due until tick 1000
        var schedule = new PlannerScheduleConfig(
            T0SafetyHeartbeatIntervalTicks: 60,
            T1OperationalIntervalTicks: 10,
            T1StaggerOffsetTicks: 0,
            T2StrategicIntervalTicks: 1_000,
            T2StaggerOffsetTicks: 0,
            T3AnalyticsIntervalTicks: 15_000,
            T3StaggerOffsetTicks: 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());
        var world = new WorldId(1);
        var map = new MapId(1);

        // Shelter deficit with ample materials -> HTN produces [FocusConstruction (Lightweight), BuildBasicShelterBeds (Spatial)]
        ColonyStateSnapshot t1Snap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10,
            livingColonists: 10, nutritionDays: 16.0f, enclosedBeds: 4, buildingMaterials: 150);
        TickStepSummary s1 = engine.StepTick(in t1Snap);
        Assert.Equal(1, s1.LightweightMutationsProposed);
        Assert.Equal(0, s1.SpatialMutationsProposed);
        Assert.Equal(CommandKind.AdjustWorkPriorityFocus, engine.LastStepProposals[0].Kind);

        // At tick 1,000 (T2 Strategic due, after 120-tick cooldown), spatial BuildBasicShelterBeds IS permitted!
        ColonyStateSnapshot t2Snap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(2), gameTick: 1_000,
            livingColonists: 10, nutritionDays: 16.0f, enclosedBeds: 4, buildingMaterials: 150);
        TickStepSummary s2 = engine.StepTick(in t2Snap);
        Assert.Equal(1, s2.SpatialMutationsProposed);
        Assert.Contains(engine.LastStepProposals.ToArray(), c => c.Kind == CommandKind.BuildBasicShelterBeds);
    }

    [Fact]
    public void DecisionAndMilestoneRingBuffers_StayStrictlyBoundedUnderHeavyChurn()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());
        Assert.Equal(256, engine.DecisionLedger.Capacity);
        Assert.Equal(128, engine.MilestoneLedger.Capacity);
        var world = new WorldId(1);
        var map = new MapId(1);

        for (int i = 1; i <= 400; i++)
        {
            // Toggle operating mode to emit historical milestones while stepping decisions
            AutonomyOperatingMode mode = (i % 2 == 0) ? AutonomyOperatingMode.Observer : AutonomyOperatingMode.Assisted;
            engine.UpdatePolicy(engine.Policy with { Mode = mode }, currentTick: i);

            ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
                world, map, new SnapshotGeneration((ulong)i), gameTick: i,
                livingColonists: 8, nutritionDays: 3.0f);
            _ = engine.StepTick(in snap);
        }

        Assert.Equal(256, engine.DecisionLedger.Count);
        Assert.True(engine.DecisionLedger.OverwrittenCount > 100);
        Assert.Equal(128, engine.MilestoneLedger.Count);
        Assert.True(engine.MilestoneLedger.OverwrittenCount > 200);

        // Verify strictly increasing SequenceId order across wrapped 256-entry decision ring
        Span<DecisionRecord> decisions = new DecisionRecord[256];
        int copied = engine.DecisionLedger.CopyChronologicalTo(decisions);
        Assert.Equal(256, copied);
        for (int i = 1; i < copied; i++)
        {
            Assert.True(decisions[i].SequenceId > decisions[i - 1].SequenceId);
        }
    }

    [Fact]
    public void BindNewWorldOrMap_ClearsStaleCommitmentsQueuesAndBackoffsForCleanMapTransition()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());

        ColonyStateSnapshot map1Snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(5), gameTick: 100,
            livingColonists: 8, nutritionDays: 3.0f);
        _ = engine.StepTick(in map1Snap);
        engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, 1, 1.0f, 100);
        Assert.True(engine.ActiveCommitment.IsActive);
        Assert.True(engine.EventQueue.Count > 0);
        Assert.True(engine.BackoffTable.Count > 0);

        engine.BindNewWorldOrMap(new WorldId(2), new MapId(9));
        Assert.False(engine.ActiveCommitment.IsActive);
        Assert.Equal(0, engine.EventQueue.Count);
        Assert.Equal(0, engine.BackoffTable.Count);

        ColonyStateSnapshot map2Snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(2), new MapId(9), new SnapshotGeneration(1), gameTick: 10,
            livingColonists: 6, nutritionDays: 3.0f);
        Assert.True(engine.StepTick(in map2Snap).ProposalsEmitted > 0);
    }
}
