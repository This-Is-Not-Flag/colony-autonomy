using System;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Persistence;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Simulation;
using ColonyAutonomy.Core.State;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class SchedulingDeterminismPersistenceAndAllocationTests
{
    [Fact]
    public void CriticalEventQueue_CoalescesDuplicatesBoundsOverflowRaisesStickyCrisesAndDrainsCappedPerTick()
    {
        var observerPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var budget = PlannerBudgetConfig.CreateDeterministicDefault() with
        {
            MaxEventsProcessedPerTick = 4,
            MaxLightweightMutationsPerTick = 4,
        };
        var engine = new ColonyPlannerEngine(
            initialPolicy: observerPolicy,
            budget: budget,
            eventQueueCapacity: 8);

        // Coalescing: 5 identical fire events on target 42 occupy 1 slot with CoalescedCount == 5
        for (int i = 0; i < 5; i++)
        {
            Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, targetKey: 42, severityNormalized: 0.7f + (i * 0.05f), currentTick: 10 + i));
        }

        Assert.Equal(1, engine.EventQueue.Count);
        Assert.Equal(4, engine.EventQueue.TotalCoalescedCount);

        // Burst overflow: enqueue 50 distinct raid targets into capacity-8 queue
        for (int k = 1; k <= 50; k++)
        {
            engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 100 + k, severityNormalized: 0.9f, currentTick: 20);
        }

        Assert.Equal(8, engine.EventQueue.Count);
        Assert.True(engine.EventQueue.TotalOverflowCount >= 40);
        Assert.True((engine.EventQueue.ActiveCrisisFlags & (ColonyCrisisFlags.MassFireCrisis | ColonyCrisisFlags.ActiveRaidCrisis)) ==
                    (ColonyCrisisFlags.MassFireCrisis | ColonyCrisisFlags.ActiveRaidCrisis));

        // Draining is strictly capped at MaxEventsProcessedPerTick (4) with all 4 proposals preserved and emitted
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), gameTick: 25,
            livingColonists: 10, indoorFires: 2, hostileThreatRatio: 0.6f);
        TickStepSummary step1 = engine.StepTick(in snap);
        Assert.Equal(4, step1.CriticalEventsDrained);
        Assert.Equal(4, step1.ProposalsEmitted);
        Assert.Equal(4, engine.EventQueue.Count);

        // Drain remaining 4 events on next tick without losing a single queued event
        ColonyStateSnapshot snap2 = snap with { Header = snap.Header with { GameTick = 26, Generation = new SnapshotGeneration(2) } };
        TickStepSummary step2 = engine.StepTick(in snap2);
        Assert.Equal(4, step2.CriticalEventsDrained);
        Assert.Equal(4, step2.ProposalsEmitted);
        Assert.Equal(0, engine.EventQueue.Count);

        // Once threats and fires clear, T0 safety heartbeat (tick 60) clears sticky crisis flags
        ColonyStateSnapshot safeSnap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(3), gameTick: 60,
            livingColonists: 10, indoorFires: 0, hostileThreatRatio: 0.0f, nutritionDays: 12.0f, bleedingCount: 0);
        _ = engine.StepTick(in safeSnap);
        Assert.Equal(ColonyCrisisFlags.None, engine.EventQueue.ActiveCrisisFlags);
    }

    [Fact]
    public void DeterministicFakeClock_VerifiesPerTickAndMultiTickFrameCumulativeBudgetDeferral()
    {
        var fakeClock = new DeterministicFakeClock(initialMicroseconds: 0, autoAdvanceMicrosecondsPerRead: 200);
        PlannerBudgetConfig coopBudget = PlannerBudgetConfig.CreateCooperativeRuntimeDefault() with
        {
            MaxTickSliceMicroseconds = 500.0,
            MaxCumulativeFrameMicroseconds = 650.0,
        };
        var schedule = new PlannerScheduleConfig(60, T1OperationalIntervalTicks: 1, 0, 2500, 83, 15000, 197);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: coopBudget,
            clock: fakeClock);

        var world = new WorldId(5);
        var map = new MapId(1);

        // Frame 10, Tick 1 & Tick 2 execute (~400 us each); Tick 3 hits cumulative 650 us frame ceiling and defers!
        TickStepSummary s1 = engine.StepTick(SyntheticScenarioHarness.CreateSnapshot(world, map, new SnapshotGeneration(1), 1, 8, nutritionDays: 4.0f), frameId: 10);
        TickStepSummary s2 = engine.StepTick(SyntheticScenarioHarness.CreateSnapshot(world, map, new SnapshotGeneration(2), 2, 8, nutritionDays: 4.0f), frameId: 10);
        TickStepSummary s3 = engine.StepTick(SyntheticScenarioHarness.CreateSnapshot(world, map, new SnapshotGeneration(3), 3, 8, nutritionDays: 4.0f), frameId: 10);

        Assert.False(s1.DeferredByWallClock);
        Assert.True(s2.DeferredByWallClock || s3.DeferredByWallClock);
        Assert.True(engine.TotalWallClockDeferrals >= 1);

        // Advancing to Frame 11 resets frame cumulative budget so planning resumes immediately
        TickStepSummary s4NewFrame = engine.StepTick(SyntheticScenarioHarness.CreateSnapshot(world, map, new SnapshotGeneration(4), 4, 8, nutritionDays: 4.0f), frameId: 11);
        Assert.False(s4NewFrame.DeferredByWallClock);
    }

    [Fact]
    public void SocialAnalyticsT3_IsSkippedWhenObserverClosedAndDecisionRingPreservesOrderOnWrapAround()
    {
        var ring = new BoundedRingBuffer<int>(capacity: 4);
        for (int i = 1; i <= 7; i++)
        {
            ring.Append(in i);
        }

        Assert.Equal(4, ring.Count);
        Assert.Equal(3, ring.OverwrittenCount);
        Span<int> ordered = stackalloc int[4];
        Assert.Equal(4, ring.CopyChronologicalTo(ordered));
        Assert.Equal([4, 5, 6, 7], ordered.ToArray());

        // T3 analytics due at tick (15,000 - 197) = 14,803: skipped when observerAnalyticsRequested=false
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            budget: PlannerBudgetConfig.CreateDeterministicDefault());
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), gameTick: 14_803, livingColonists: 9);
        _ = engine.StepTick(in snap, observerAnalyticsRequested: false);
        Assert.Equal(0L, engine.LatestAnalytics.ComputedAtTick);

        ColonyStateSnapshot snapOpen = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(2), gameTick: 29_803, livingColonists: 9);
        _ = engine.StepTick(in snapOpen, observerAnalyticsRequested: true);
        Assert.Equal(29_803L, engine.LatestAnalytics.ComputedAtTick);
        Assert.Equal(9, engine.LatestAnalytics.LivingColonists);

        if (engine.DecisionLedger.Count > 0)
        {
            string formatted = DecisionExplanationFormatter.FormatCompactSummary(engine.DecisionLedger.Latest);
            Assert.Contains("directive=", formatted, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PersistentStateDto_RoundTripsDeterministicallyAndRejectsInvalidSchemas()
    {
        SyntheticWorkloadDescriptor workload = SyntheticScenarioHarness.StandardPopulationWorkloads[1]; // 10 pawns
        var observerPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var detBudget = PlannerBudgetConfig.CreateDeterministicDefault();
        var engineA = new ColonyPlannerEngine(initialPolicy: observerPolicy, budget: detBudget);
        var engineB = new ColonyPlannerEngine(initialPolicy: observerPolicy, budget: detBudget);

        // Run A cleanly for 3,000 ticks, export state at tick 1,500 in a split run, and verify restore matches continuous run!
        PawnObservationSample[] rosterFull = SyntheticScenarioHarness.CreateDeterministicRoster(10, 99U);
        PawnObservationSample[] rosterSplit = SyntheticScenarioHarness.CreateDeterministicRoster(10, 99U);

        var world = new WorldId(77);
        var map = new MapId(1);
        engineA.BindNewWorldOrMap(world, map);
        engineB.BindNewWorldOrMap(world, map);

        PlannerPersistentStateDto? checkpoint = null;
        int proposalsAfter1500A = 0;
        int proposalsAfter1500Restored = 0;
        var engineRestored = new ColonyPlannerEngine(budget: detBudget);

        for (int t = 1; t <= 3_000; t++)
        {
            float food = Math.Max(2.0f, 9.0f - (t * 0.002f));
            ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
                world, map, new SnapshotGeneration((ulong)t), t, livingColonists: 10, nutritionDays: food, enclosedBeds: 8);

            TickStepSummary stepA = engineA.StepTick(in snap);
            if (t <= 1_500)
            {
                _ = engineB.StepTick(in snap);
                if (t == 1_500)
                {
                    checkpoint = engineB.ExportPersistentState();
                    engineRestored.RestorePersistentState(checkpoint);
                }
            }
            else
            {
                proposalsAfter1500A += stepA.ProposalsEmitted;
                TickStepSummary stepR = engineRestored.StepTick(in snap);
                proposalsAfter1500Restored += stepR.ProposalsEmitted;
                Assert.Equal(stepA.LastOutcome, stepR.LastOutcome);
                Assert.Equal(stepA.ProposalsEmitted, stepR.ProposalsEmitted);
            }
        }

        Assert.NotNull(checkpoint);
        Assert.Equal(proposalsAfter1500A, proposalsAfter1500Restored);
        _ = rosterFull;
        _ = rosterSplit;
        _ = workload;

        // Invalid SchemaVersion rejected fail-closed
        PlannerPersistentStateDto badVersion = checkpoint! with { SchemaVersion = 999 };
        Assert.Throws<InvalidOperationException>(() => engineRestored.RestorePersistentState(badVersion));
    }

    [Fact]
    public void LongRun50000Ticks_AcrossAllPopulationTiers_IsBitIdenticalAndStrictlyBounded()
    {
        var observerPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var detBudget = PlannerBudgetConfig.CreateDeterministicDefault();

        // 1. 50,000-tick endurance & determinism check on 30-pawn colony
        SyntheticWorkloadDescriptor tier30 = SyntheticScenarioHarness.StandardPopulationWorkloads[2];
        var eng1 = new ColonyPlannerEngine(initialPolicy: observerPolicy, budget: detBudget, decisionLedgerCapacity: 256, milestoneLedgerCapacity: 128, backoffTableCapacity: 64, eventQueueCapacity: 32);
        var eng2 = new ColonyPlannerEngine(initialPolicy: observerPolicy, budget: detBudget, decisionLedgerCapacity: 256, milestoneLedgerCapacity: 128, backoffTableCapacity: 64, eventQueueCapacity: 32);

        SyntheticRunOutcome run1 = SyntheticScenarioHarness.RunDeterministicWorkload(eng1, tier30, totalTicks: 50_000, seed: 20261210U);
        SyntheticRunOutcome run2 = SyntheticScenarioHarness.RunDeterministicWorkload(eng2, tier30, totalTicks: 50_000, seed: 20261210U);

        Assert.Equal(run1.DeterministicDigestHash, run2.DeterministicDigestHash);
        Assert.Equal(run1.TotalProposalsEmitted, run2.TotalProposalsEmitted);
        Assert.True(run1.TotalProposalsEmitted > 0);
        Assert.InRange(run1.MaxDecisionBufferCount, 1, 256);
        Assert.InRange(run1.MaxMilestoneBufferCount, 0, 128);
        Assert.InRange(run1.MaxBackoffTableCount, 0, 64);
        Assert.InRange(run1.MaxEventQueueCount, 0, 32);

        // 2. Verify all 6 required population workload descriptors (3, 10, 30, 50, 100, 200 pawns) execute deterministically
        int[] expectedPops = [3, 10, 30, 50, 100, 200];
        Assert.Equal(expectedPops.Length, SyntheticScenarioHarness.StandardPopulationWorkloads.Count);

        for (int i = 0; i < expectedPops.Length; i++)
        {
            SyntheticWorkloadDescriptor desc = SyntheticScenarioHarness.StandardPopulationWorkloads[i];
            Assert.Equal(expectedPops[i], desc.PopulationTier);

            var eA = new ColonyPlannerEngine(initialPolicy: observerPolicy, budget: detBudget);
            var eB = new ColonyPlannerEngine(initialPolicy: observerPolicy, budget: detBudget);
            SyntheticRunOutcome rA = SyntheticScenarioHarness.RunDeterministicWorkload(eA, desc, totalTicks: 3_000, seed: 777U);
            SyntheticRunOutcome rB = SyntheticScenarioHarness.RunDeterministicWorkload(eB, desc, totalTicks: 3_000, seed: 777U);
            Assert.Equal(rA.DeterministicDigestHash, rB.DeterministicDigestHash);
            Assert.True(rA.TotalCursorEntitiesScanned > 0);
        }
    }

    [Fact]
    public void SteadyStateStepTick_AllocatesZeroManagedHeapBytesPerTick()
    {
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            budget: PlannerBudgetConfig.CreateDeterministicDefault());
        var world = new WorldId(1);
        var map = new MapId(1);
        engine.BindNewWorldOrMap(world, map);

        // Warm up JIT and touch all T0..T3 + consumption + feedback paths before measuring thread-local allocations
        for (int w = 1; w <= 600; w++)
        {
            if (w == 50)
            {
                engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, 1, 0.9f, w);
            }

            ColonyStateSnapshot warmSnap = SyntheticScenarioHarness.CreateSnapshot(
                world, map, new SnapshotGeneration((ulong)w), w, livingColonists: 12,
                nutritionDays: 5.0f, enclosedBeds: 10, indoorFires: w == 50 ? 1 : 0);
            _ = engine.StepTick(in warmSnap, frameId: w / 6, observerAnalyticsRequested: (w % 300) == 0);
            ReadOnlySpan<ProposedCommand> warmProps = engine.LastStepProposals;
            if (!warmProps.IsEmpty && warmProps[0].IsExecutableMutation)
            {
                _ = engine.TryConsumeProposalForExecution(in warmProps[0], in warmSnap);
                _ = engine.RecordCommandFeedback(new ActionExecutionFeedback(
                    warmProps[0].Id, warmProps[0].Signature, ActionFeedbackOutcome.Succeeded, w));
            }
        }

        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        const int MeasuredTicks = 5_000;
        int failedConsumptions = 0;

        for (int t = 601; t <= 600 + MeasuredTicks; t++)
        {
            if ((t % 1_000) == 0)
            {
                engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, 2, 0.85f, t);
            }

            ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
                world, map, new SnapshotGeneration((ulong)t), t, livingColonists: 12,
                nutritionDays: 6.0f, enclosedBeds: 10, hostileThreatRatio: (t % 1_000) == 0 ? 0.5f : 0.0f);

            TickStepSummary step = engine.StepTick(in snap, frameId: t / 6, observerAnalyticsRequested: (t % 15_000) == 0);
            ReadOnlySpan<ProposedCommand> proposals = engine.LastStepProposals;
            if (!proposals.IsEmpty && proposals[0].IsExecutableMutation)
            {
                if (engine.TryConsumeProposalForExecution(in proposals[0], in snap) != PreconditionValidationStatus.ValidForExecution)
                {
                    failedConsumptions++;
                }

                engine.RecordCommandFeedback(new ActionExecutionFeedback(
                    proposals[0].Id, proposals[0].Signature, ActionFeedbackOutcome.Succeeded, t));
            }

            _ = step;
        }

        long afterBytes = GC.GetAllocatedBytesForCurrentThread();
        long allocatedBytes = afterBytes - beforeBytes;

        // Zero steady-state managed heap allocations across 5,000 ticks (including T0, T1, T2, consumption, and feedback)!
        Assert.Equal(0, failedConsumptions);
        Assert.Equal(0L, allocatedBytes);
    }
}
