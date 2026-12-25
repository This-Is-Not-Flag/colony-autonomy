using System;
using System.Collections.Generic;
using System.Threading;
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

public sealed class BoundedHtnAndBackoffTests
{
    [Fact]
    public void HtnPlannerLimits_RejectsOutOfBoundsDepthAndNodeConfigurations()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HtnPlannerLimits(0, 32, 3, 600).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new HtnPlannerLimits(99, 32, 3, 600).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new HtnPlannerLimits(3, 0, 3, 600).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new HtnPlannerLimits(3, 500, 3, 600).Validate());
    }

    [Fact]
    public void BoundedHtnDecomposer_DetectsDirectAndIndirectCyclesWithoutInfiniteRecursion()
    {
        // Indirect cycle: Root(100) -> Sub(50) -> Root(100)
        HtnTaskNode rootCyclic = HtnTaskNode.CreateCompound(
            100,
            "CyclicRoot",
            new HtnMethodSpec("ToSub", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [50]));
        HtnTaskNode subCyclic = HtnTaskNode.CreateCompound(
            50,
            "CyclicSub",
            new HtnMethodSpec("BackToRoot", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [100]));

        var cyclicNetwork = new HtnTaskNetwork(
            [rootCyclic, subCyclic],
            new Dictionary<DirectiveDomain, int> { [DirectiveDomain.FoodSecurity] = 100 });

        var decomposer = new BoundedHtnDecomposer(cyclicNetwork);
        var backoff = new FailureBackoffTable();
        ulong seq = 0;
        HtnResumeCursor cursor = HtnResumeCursor.None;
        Span<ProposedCommand> outBuf = new ProposedCommand[4];
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), 100, livingColonists: 5);

        HtnPlanOutcome outcome = decomposer.Decompose(
            DirectiveDomain.FoodSecurity,
            0.8f,
            in snap,
            ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            ManualOverrideState.None,
            HtnPlannerLimits.CreateDefault(),
            backoff,
            ref seq,
            ref cursor,
            outBuf,
            out int emitted,
            out int expanded);

        Assert.Equal(HtnPlanOutcome.CyclePrunedNoPlan, outcome);
        Assert.Equal(0, emitted);
        Assert.True(expanded <= 5);
    }

    [Fact]
    public void BoundedHtnDecomposer_EnforcesMaxDepthAndResumableNodeLimitAndCancellation()
    {
        // Depth 4 chain: 100 -> 50 -> 51 -> 52 -> Prim(1) exceeds MaxDepth=3
        var prim = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            1, CommandKind.EnsureMealProductionBill, WorkFocusTarget.Cooking, 4,
            MutationCostClass.LightweightO1Update, PermissionCategory.None, ColonyCapabilityFlags.None,
            false, ExpectedStateGuard.None, "CA.Command.EnsureMealProductionBill"));
        var c52 = HtnTaskNode.CreateCompound(52, "C52", new HtnMethodSpec("M52", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [1]));
        var c51 = HtnTaskNode.CreateCompound(51, "C51", new HtnMethodSpec("M51", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [52]));
        var c50 = HtnTaskNode.CreateCompound(50, "C50", new HtnMethodSpec("M50", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [51]));
        var rootDeep = HtnTaskNode.CreateCompound(
            100,
            "RootDeep",
            new HtnMethodSpec("TooDeepBranch", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [50]),
            new HtnMethodSpec("ShallowValidBranch", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [1]));

        var net = new HtnTaskNetwork(
            [prim, c52, c51, c50, rootDeep],
            new Dictionary<DirectiveDomain, int> { [DirectiveDomain.FoodSecurity] = 100 });
        var decomposer = new BoundedHtnDecomposer(net);
        var backoff = new FailureBackoffTable();
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), 100, livingColonists: 5);
        ColonyPolicyConfig policy = ColonyPolicyConfig.CreateConservativeObserverDefaults();

        // 1. Pre-cancelled token exits immediately
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        ulong seq = 0;
        HtnResumeCursor cursor = HtnResumeCursor.None;
        Span<ProposedCommand> buf = new ProposedCommand[4];
        Assert.Equal(
            HtnPlanOutcome.Cancelled,
            decomposer.Decompose(
                DirectiveDomain.FoodSecurity, 0.7f, in snap, in policy, ManualOverrideState.None,
                HtnPlannerLimits.CreateDefault(), backoff, ref seq, ref cursor, buf, out _, out _, cts.Token));

        // 2. Tight node cap (MaxExpandedNodesPerSlice = 3) defers mid-search and records HtnResumeCursor,
        // then resumes cleanly on the next slice to find ShallowValidBranch!
        HtnPlannerLimits tightLimits = new HtnPlannerLimits(MaxDepth: 3, MaxExpandedNodesPerSlice: 3, MaxProposalsPerPlan: 2, ProposalValidityHorizonTicks: 600).Validate();
        HtnPlanOutcome slice1 = decomposer.Decompose(
            DirectiveDomain.FoodSecurity, 0.7f, in snap, in policy, ManualOverrideState.None,
            in tightLimits, backoff, ref seq, ref cursor, buf, out int emitted1, out int expanded1);

        Assert.Equal(HtnPlanOutcome.DeferredNodeLimitReached, slice1);
        Assert.Equal(0, emitted1);
        Assert.Equal(3, expanded1);
        Assert.True(cursor.IsActive);
        Assert.Equal(1, cursor.NextRootMethodIndex);

        ColonyStateSnapshot snapNext = snap with { Header = snap.Header with { GameTick = 105, Generation = new SnapshotGeneration(2) } };
        HtnPlanOutcome slice2 = decomposer.Decompose(
            DirectiveDomain.FoodSecurity, 0.7f, in snapNext, in policy, ManualOverrideState.None,
            in tightLimits, backoff, ref seq, ref cursor, buf, out int emitted2, out _);

        Assert.Equal(HtnPlanOutcome.PlanFound, slice2);
        Assert.Equal(1, emitted2);
        Assert.Equal(CommandKind.EnsureMealProductionBill, buf[0].Kind);
        Assert.False(cursor.IsActive);
    }

    [Fact]
    public void BlockedConstructionAndMaterialShortage_FallsBackToMaterialGatheringAndExponentialBackoffRecovers()
    {
        var schedule = new PlannerScheduleConfig(60, T1OperationalIntervalTicks: 10, 0, T2StrategicIntervalTicks: 10, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());
        var world = new WorldId(1);
        var map = new MapId(1);

        // 1. Bed deficit (10 colonists, 5 beds) with ZERO building materials -> skips BuildBasicShelterBeds,
        // falls back to MaterialGathering work focus!
        ColonyStateSnapshot noMats = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10,
            livingColonists: 10, nutritionDays: 16.0f, enclosedBeds: 5, buildingMaterials: 0);
        _ = engine.StepTick(in noMats);
        Assert.Equal(1, engine.LastStepProposals.Length);
        Assert.Equal(CommandKind.AdjustWorkPriorityFocus, engine.LastStepProposals[0].Kind);
        Assert.Equal(WorkFocusTarget.MaterialGathering, engine.LastStepProposals[0].WorkFocus);

        // 2. Materials arrive (100 wood/stone) at tick 200 -> proposes FocusConstruction + BuildBasicShelterBeds
        ColonyStateSnapshot withMats = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(2), gameTick: 200,
            livingColonists: 10, nutritionDays: 16.0f, enclosedBeds: 5, buildingMaterials: 100);
        _ = engine.StepTick(in withMats);
        bool sawBuildBeds = false;
        ProposedCommand bedCmd = default;
        foreach (ProposedCommand c in engine.LastStepProposals)
        {
            if (c.Kind == CommandKind.BuildBasicShelterBeds)
            {
                sawBuildBeds = true;
                bedCmd = c;
            }
        }

        Assert.True(sawBuildBeds);

        // 3. Simulate repeated placement failures across retry windows -> verify exact 250 -> 1,000 -> 5,000 -> 30,000 exponential backoff!
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.TryConsumeProposalForExecution(in bedCmd, in withMats));
        FailureBackoffEntry f1 = engine.RecordCommandFeedback(new ActionExecutionFeedback(bedCmd.Id, bedCmd.Signature, ActionFeedbackOutcome.FailedNoValidPlacement, 200));
        Assert.Equal(1, f1.ConsecutiveFailures);
        Assert.Equal(450L, f1.NextRetryTick);

        // During backoff window (tick 350 < 450), planner does NOT retry BuildBasicShelterBeds; uses fallback instead
        ColonyStateSnapshot duringBackoff = withMats with { Header = withMats.Header with { GameTick = 350, Generation = new SnapshotGeneration(3) } };
        _ = engine.StepTick(in duringBackoff);
        foreach (ProposedCommand c in engine.LastStepProposals)
        {
            Assert.NotEqual(CommandKind.BuildBasicShelterBeds, c.Kind);
        }

        // Retry #2 at tick 500 (>= 450): consume newly emitted proposal and report failure -> 1,000-tick backoff
        ColonyStateSnapshot retry500 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(4), gameTick: 500,
            livingColonists: 10, nutritionDays: 16.0f, enclosedBeds: 5, buildingMaterials: 100);
        _ = engine.StepTick(in retry500);
        ProposedCommand bedCmd2 = Assert.Single(engine.LastStepProposals.ToArray(), c => c.Kind == CommandKind.BuildBasicShelterBeds);
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.TryConsumeProposalForExecution(in bedCmd2, in retry500));
        FailureBackoffEntry f2 = engine.RecordCommandFeedback(new ActionExecutionFeedback(bedCmd2.Id, bedCmd2.Signature, ActionFeedbackOutcome.FailedNoValidPlacement, 500));
        Assert.Equal(2, f2.ConsecutiveFailures);
        Assert.Equal(1_500L, f2.NextRetryTick);

        // Retry #3 at tick 1,600 (>= 1,500): consume newly emitted proposal and report failure -> 5,000-tick backoff
        ColonyStateSnapshot retry1600 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(5), gameTick: 1_600,
            livingColonists: 10, nutritionDays: 16.0f, enclosedBeds: 5, buildingMaterials: 100);
        _ = engine.StepTick(in retry1600);
        ProposedCommand bedCmd3 = Assert.Single(engine.LastStepProposals.ToArray(), c => c.Kind == CommandKind.BuildBasicShelterBeds);
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.TryConsumeProposalForExecution(in bedCmd3, in retry1600));
        FailureBackoffEntry f3 = engine.RecordCommandFeedback(new ActionExecutionFeedback(bedCmd3.Id, bedCmd3.Signature, ActionFeedbackOutcome.FailedNoValidPlacement, 1_600));
        Assert.Equal(3, f3.ConsecutiveFailures);
        Assert.Equal(6_600L, f3.NextRetryTick);

        // Retry #4 at tick 7,000 (>= 6,600): consume newly emitted proposal and report failure -> 30,000-tick backoff
        ColonyStateSnapshot retry7000 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(6), gameTick: 7_000,
            livingColonists: 10, nutritionDays: 16.0f, enclosedBeds: 5, buildingMaterials: 100);
        _ = engine.StepTick(in retry7000);
        ProposedCommand bedCmd4 = Assert.Single(engine.LastStepProposals.ToArray(), c => c.Kind == CommandKind.BuildBasicShelterBeds);
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.TryConsumeProposalForExecution(in bedCmd4, in retry7000));
        FailureBackoffEntry f4 = engine.RecordCommandFeedback(new ActionExecutionFeedback(bedCmd4.Id, bedCmd4.Signature, ActionFeedbackOutcome.FailedNoValidPlacement, 7_000));
        Assert.Equal(4, f4.ConsecutiveFailures);
        Assert.Equal(37_000L, f4.NextRetryTick);

        // 4. Recovery after NextRetryTick (tick 37,500) with fresh observations + Succeeded resets ConsecutiveFailures to 0!
        ColonyStateSnapshot recoveredSnap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(7), gameTick: 37_500,
            livingColonists: 10, nutritionDays: 16.0f, enclosedBeds: 5, buildingMaterials: 100);
        _ = engine.StepTick(in recoveredSnap);
        ProposedCommand bedCmd5 = Assert.Single(engine.LastStepProposals.ToArray(), c => c.Kind == CommandKind.BuildBasicShelterBeds);
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.TryConsumeProposalForExecution(in bedCmd5, in recoveredSnap));
        FailureBackoffEntry ok = engine.RecordCommandFeedback(new ActionExecutionFeedback(bedCmd5.Id, bedCmd5.Signature, ActionFeedbackOutcome.Succeeded, 37_500));
        Assert.Equal(0, ok.ConsecutiveFailures);
    }

    [Fact]
    public void FailureBackoffTable_EnforcesFixedCapacityAndDeterministicOldestEviction()
    {
        var table = new FailureBackoffTable(capacity: 4);
        for (int i = 1; i <= 10; i++)
        {
            var sig = new ActionSignatureKey(CommandKind.EnsureMealProductionBill, 1, i);
            table.RecordFeedback(new ActionExecutionFeedback(new CommandId((ulong)i), sig, ActionFeedbackOutcome.FailedMissingResources, ReportedAtTick: i * 10));
        }

        Assert.Equal(4, table.Count);
        Assert.Equal(6, table.TotalEvictions);
        // Oldest keys 1..6 were evicted; keys 7..10 remain active
        Assert.False(table.IsBackedOffOrCoolingDown(new ActionSignatureKey(CommandKind.EnsureMealProductionBill, 1, 1), 110, out _));
        Assert.True(table.IsBackedOffOrCoolingDown(new ActionSignatureKey(CommandKind.EnsureMealProductionBill, 1, 10), 110, out _));
    }
}
