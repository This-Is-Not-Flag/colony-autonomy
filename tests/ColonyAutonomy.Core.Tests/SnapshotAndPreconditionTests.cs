using System;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Simulation;
using ColonyAutonomy.Core.State;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class SnapshotAndPreconditionTests
{
    [Fact]
    public void ObservedValue_DefaultIsUnknown_NeverSilentlyTreatedAsZero_AndRejectsNonFiniteOrStale()
    {
        ObservedValue<float> uninitialized = default;
        Assert.Equal(MetricState.Unknown, uninitialized.State);
        Assert.False(uninitialized.IsKnown);
        Assert.False(uninitialized.TryGetFresh(currentTick: 100, maxStalenessTicks: 500, out float val, out ObservationIssue issue));
        Assert.Equal(ObservationIssue.Unknown, issue);
        Assert.Equal(0.0f, val);

        ObservedValue<int> unavailable = ObservedValue.Unavailable<int>(100);
        Assert.False(unavailable.TryGetFresh(100, 500, out _, out ObservationIssue unavailIssue));
        Assert.Equal(ObservationIssue.Unavailable, unavailIssue);

        // Stale metric rejected
        ObservedValue<float> staleFood = ObservedValue.Known(1.0f, observedAtTick: 10);
        Assert.False(staleFood.TryGetFresh(currentTick: 1_500, maxStalenessTicks: 500, out _, out ObservationIssue staleIssue));
        Assert.Equal(ObservationIssue.Stale, staleIssue);

        // Future timestamp rejected
        Assert.False(staleFood.TryGetFresh(currentTick: 5, maxStalenessTicks: 500, out _, out ObservationIssue futureIssue));
        Assert.Equal(ObservationIssue.FutureTimestamp, futureIssue);

        // NaN and Infinity prohibited at construction AND when crafted via raw struct constructor
        Assert.Throws<ArgumentOutOfRangeException>(() => ObservedValue.Known(float.NaN, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => ObservedValue.Known(float.PositiveInfinity, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => ObservedValue.Known(float.NegativeInfinity, 10));

        var rawNan = new ObservedValue<float>(float.NaN, MetricState.Valid, 10);
        Assert.False(rawNan.TryGetFresh(10, 100, out _, out ObservationIssue nanIssue));
        Assert.Equal(ObservationIssue.NonFinite, nanIssue);
    }

    [Fact]
    public void Planner_UnknownOrStaleCriticalMetrics_FailsClosedWithoutFalseStarvationPanic()
    {
        var schedule = new PlannerScheduleConfig(60, T1OperationalIntervalTicks: 1, 0, T2StrategicIntervalTicks: 1, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());

        // Default uninitialized ResourceMetrics / SafetyMetrics have MetricState.Unknown (NOT zero food!)
        var unknownSnap = new ColonyStateSnapshot(
            Header: new SnapshotHeader(new WorldId(1), new MapId(1), new SnapshotGeneration(1), GameTick: 10, MaxMetricStalenessTicks: 200),
            Capabilities: ColonyCapabilityFlags.BaseSurvivalDefault,
            Population: default,
            Resources: default,
            Infrastructure: default,
            Safety: default,
            LastCursorEntitiesScanned: 0);

        TickStepSummary step = engine.StepTick(in unknownSnap);
        Assert.Equal(0, step.ProposalsEmitted);
        Assert.Equal(DecisionOutcome.BlockedByStaleOrUnknownState, step.LastOutcome);
        Assert.Equal(DecisionOutcome.BlockedByStaleOrUnknownState, engine.DecisionLedger.Latest.Outcome);
    }

    [Fact]
    public void Planner_RejectsInvalidWorldMapMismatchAndRegressedSnapshotGenerations()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 10, 0, 1000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());

        // 1. Invalid WorldId (0)
        ColonyStateSnapshot invalidWorld = SyntheticScenarioHarness.CreateSnapshot(
            WorldId.Invalid, new MapId(1), new SnapshotGeneration(1), gameTick: 1, livingColonists: 5, nutritionDays: 3.0f);
        TickStepSummary s0 = engine.StepTick(in invalidWorld);
        Assert.Equal(0, s0.ProposalsEmitted);
        Assert.Equal(DecisionOutcome.BlockedByStaleOrUnknownState, s0.LastOutcome);

        // 2. Bind valid World(10) / Map(2), generation 5, tick 100
        ColonyStateSnapshot valid = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(10), new MapId(2), new SnapshotGeneration(5), gameTick: 100, livingColonists: 5, nutritionDays: 3.0f);
        TickStepSummary s1 = engine.StepTick(in valid);
        Assert.True(s1.ProposalsEmitted > 0);

        // 3. Different MapId without explicit BindNewWorldOrMap -> rejected
        ColonyStateSnapshot wrongMap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(10), new MapId(99), new SnapshotGeneration(6), gameTick: 101, livingColonists: 5, nutritionDays: 3.0f);
        Assert.Equal(DecisionOutcome.BlockedByStaleOrUnknownState, engine.StepTick(in wrongMap).LastOutcome);

        // 4. Regressed SnapshotGeneration (4 < 5) -> rejected
        ColonyStateSnapshot regressedGen = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(10), new MapId(2), new SnapshotGeneration(4), gameTick: 102, livingColonists: 5, nutritionDays: 3.0f);
        Assert.Equal(DecisionOutcome.BlockedByStaleOrUnknownState, engine.StepTick(in regressedGen).LastOutcome);

        // 5. Regressed GameTick (99 < 100) -> rejected
        ColonyStateSnapshot regressedTick = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(10), new MapId(2), new SnapshotGeneration(6), gameTick: 99, livingColonists: 5, nutritionDays: 3.0f);
        Assert.Equal(DecisionOutcome.BlockedByStaleOrUnknownState, engine.StepTick(in regressedTick).LastOutcome);
    }

    [Fact]
    public void IncrementalColonistObserver_ScansBoundedSlicesAcross200PawnsAndWithholdsPartialCounts()
    {
        PawnObservationSample[] roster = SyntheticScenarioHarness.CreateDeterministicRoster(200, seed: 42U);
        roster[199] = roster[199] with { IsBleedingCritically = true, NeedsMedicalTending = true };

        var observer = new IncrementalColonistObserver();
        int slices = 0;
        while (!observer.HasCompletedAtLeastOneCycle)
        {
            var prePub = observer.GetPublishedMetrics(fallbackObservedTick: slices);
            Assert.Equal(MetricState.Unknown, prePub.Population.LivingColonists.State);

            int scanned = observer.ScanSlice(roster, maxEntitiesPerSlice: 16, currentTick: 100 + slices);
            Assert.InRange(scanned, 1, 16);
            slices++;
        }

        // ceil(200 / 16) == 13 bounded slices
        Assert.Equal(13, slices);
        var published = observer.GetPublishedMetrics(200);
        Assert.True(published.Population.LivingColonists.TryGetFresh(200, 500, out int living, out _));
        Assert.Equal(200, living);
        Assert.True(published.BleedingCount.TryGetFresh(200, 500, out int bleeding, out _));
        Assert.Equal(1, bleeding);
    }

    [Fact]
    public void CommandPrecondition_BlocksStaleWorldMapExpiredCapabilityRevokedAndSatisfiedGuardsAtExecutionBoundary()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 1000, 0);
        var policy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var engine = new ColonyPlannerEngine(
            initialPolicy: policy,
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());

        var world = new WorldId(7);
        var map = new MapId(3);
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(10), gameTick: 500, livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2);

        _ = engine.StepTick(in snap);
        Assert.False(engine.LastStepProposals.IsEmpty);
        ProposedCommand cmd = engine.LastStepProposals[0];

        // 1. Valid on matching live snapshot
        Assert.Equal(
            PreconditionValidationStatus.ValidForExecution,
            cmd.Precondition.ValidateAtExecutionBoundary(in cmd, in snap, in policy, ManualOverrideState.None));

        // 2. World mismatch
        ColonyStateSnapshot otherWorld = snap with { Header = snap.Header with { WorldId = new WorldId(8) } };
        Assert.Equal(
            PreconditionValidationStatus.WorldMismatch,
            cmd.Precondition.ValidateAtExecutionBoundary(in cmd, in otherWorld, in policy, ManualOverrideState.None));

        // 3. Map mismatch
        ColonyStateSnapshot otherMap = snap with { Header = snap.Header with { MapId = new MapId(4) } };
        Assert.Equal(
            PreconditionValidationStatus.MapMismatch,
            cmd.Precondition.ValidateAtExecutionBoundary(in cmd, in otherMap, in policy, ManualOverrideState.None));

        // 4. Superseded snapshot generation (> MaximumGeneration)
        ColonyStateSnapshot farFutureGen = snap with { Header = snap.Header with { Generation = new SnapshotGeneration(99) } };
        Assert.Equal(
            PreconditionValidationStatus.StaleSnapshotGeneration,
            cmd.Precondition.ValidateAtExecutionBoundary(in cmd, in farFutureGen, in policy, ManualOverrideState.None));

        // 5. Expired tick window
        ColonyStateSnapshot expiredTick = snap with { Header = snap.Header with { GameTick = 5_000 } };
        Assert.Equal(
            PreconditionValidationStatus.ExpiredProposalWindow,
            cmd.Precondition.ValidateAtExecutionBoundary(in cmd, in expiredTick, in policy, ManualOverrideState.None));

        // 6. Player paused or switched to Classic before execution
        Assert.Equal(
            PreconditionValidationStatus.PolicyOrPermissionRevoked,
            cmd.Precondition.ValidateAtExecutionBoundary(in cmd, in snap, ColonyPolicyConfig.CreateClassicDefaults(), ManualOverrideState.None));

        // 7. Required capability lost
        ColonyStateSnapshot lostCap = snap with { Capabilities = ColonyCapabilityFlags.None };
        Assert.Equal(
            PreconditionValidationStatus.RequiredCapabilityLost,
            cmd.Precondition.ValidateAtExecutionBoundary(in cmd, in lostCap, in policy, ManualOverrideState.None));

        // 8. State guard already satisfied (food recovered to 20 days before execution)
        ColonyStateSnapshot abundantFood = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(11), gameTick: 510, livingColonists: 8, nutritionDays: 20.0f, cookedMeals: 40);
        Assert.Equal(
            PreconditionValidationStatus.StateGuardNoLongerHolds,
            cmd.Precondition.ValidateAtExecutionBoundary(in cmd, in abundantFood, in policy, ManualOverrideState.None));
    }
}
