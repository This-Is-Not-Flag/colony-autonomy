using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Persistence;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Simulation;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Benchmarks;

public static class Program
{
    private const string EpistemicScopeBanner =
        "HOST_SYNTHETIC_ALGORITHM_BENCHMARK_ONLY — Measured on x86_64 .NET 10 host against synthetic " +
        "ColonyStateSnapshot workloads. Distinguishes cold-start vs. steady-state allocations, planner-only " +
        "active slices vs. O(N) full-roster observation cycles, and deterministic vs. cooperative clock modes. " +
        "Does NOT execute RimWorld 1.7 / Waylith / Vulkan and makes ZERO physical Android FPS, TPS, or memory compliance claims.";

    public static int Main(string[] args)
    {
        bool smokeMode = false;
        bool jsonOutput = false;
        uint seed = 20261210U;
        int warmupTicks = 2_000;
        int measuredTicks = 10_000;
        int repeats = 5;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--smoke":
                    smokeMode = true;
                    warmupTicks = 500;
                    measuredTicks = 2_500;
                    repeats = 2;
                    break;
                case "--json":
                    jsonOutput = true;
                    break;
                case "--seed" when i + 1 < args.Length:
                    seed = uint.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--warmup-ticks" when i + 1 < args.Length:
                    warmupTicks = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--ticks" when i + 1 < args.Length:
                    measuredTicks = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--repeats" when i + 1 < args.Length:
                    repeats = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
            }
        }

        if (warmupTicks < 100 || measuredTicks < 500 || repeats < 1)
        {
            Console.Error.WriteLine("Invalid benchmark arguments: require warmup>=100, ticks>=500, repeats>=1.");
            return 2;
        }

#if DEBUG
        const string buildConfig = "Debug";
#else
        const string buildConfig = "Release";
#endif

        // Part 1: Measure cold-path construction, first active slice, and persistence DTO export BEFORE warmup
        ColdPathMeasurementSummary coldPath = MeasureColdPathAndPersistenceAllocations(seed);

        // Part 2: Deterministic Fake-Clock, Queue Overflow, Cancellation & Sticky-Crisis Recovery Verification
        SchedulerAndCrisisVerificationSummary crisisAndBudgetCheck = RunSchedulerCrisisAndCancellationVerification();
        if (!crisisAndBudgetCheck.Passed)
        {
            Console.Error.WriteLine($"FAIL: Scheduler/crisis/budget verification failed: {crisisAndBudgetCheck.Detail}");
            return 1;
        }

        // Part 3: Host Profiling across 3 / 10 / 30 / 50 / 100 / 200 pawn synthetic workloads
        // in BOTH Deterministic Operation-Budget Mode and Cooperative Runtime Clock Mode
        var tierResults = new List<TierBenchmarkResult>(SyntheticScenarioHarness.StandardPopulationWorkloads.Count);
        bool allDeterministic = true;

        var allTickSamplesUs = new double[measuredTicks];
        var plannerActiveSliceSamplesUs = new double[measuredTicks];
        var observerSliceSamplesUs = new double[measuredTicks];
        var coopActiveSliceSamplesUs = new double[measuredTicks];

        foreach (SyntheticWorkloadDescriptor workload in SyntheticScenarioHarness.StandardPopulationWorkloads)
        {
            TierBenchmarkResult res = MeasurePopulationTier(
                workload,
                seed,
                warmupTicks,
                measuredTicks,
                repeats,
                allTickSamplesUs,
                plannerActiveSliceSamplesUs,
                observerSliceSamplesUs,
                coopActiveSliceSamplesUs);

            if (!res.DeterministicAcrossRepeats)
            {
                allDeterministic = false;
            }

            tierResults.Add(res);
        }

        var report = new HostBenchmarkReport(
            EpistemicScope: EpistemicScopeBanner,
            BuildConfiguration: buildConfig,
            SmokeMode: smokeMode,
            RuntimeFramework: RuntimeInformation.FrameworkDescription,
            OsDescription: RuntimeInformation.OSDescription,
            ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString(),
            LogicalCpuCount: Environment.ProcessorCount,
            StopwatchFrequencyHz: Stopwatch.Frequency,
            StopwatchIsHighResolution: Stopwatch.IsHighResolution,
            AllocationMeasurementMethod: "GC.GetAllocatedBytesForCurrentThread() around steady-state single-thread tick loop (excludes cold engine init and ExportPersistentState)",
            Seed: seed,
            WarmupTicks: warmupTicks,
            MeasuredTicksPerRepeat: measuredTicks,
            RepeatCount: repeats,
            ColdPathSummary: coldPath,
            SchedulerAndCrisisVerification: crisisAndBudgetCheck,
            AllRepeatsBitIdentical: allDeterministic,
            PopulationTiers: tierResults);

        if (jsonOutput)
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            Console.WriteLine(JsonSerializer.Serialize(report, opts));
        }
        else
        {
            PrintHumanReadableReport(report);
        }

        return allDeterministic && crisisAndBudgetCheck.Passed ? 0 : 1;
    }

    private static ColdPathMeasurementSummary MeasureColdPathAndPersistenceAllocations(uint seed)
    {
        double tickToUs = 1_000_000.0 / Stopwatch.Frequency;
        SyntheticWorkloadDescriptor tier30 = SyntheticScenarioHarness.StandardPopulationWorkloads[2];
        PawnObservationSample[] roster = SyntheticScenarioHarness.CreateDeterministicRoster(tier30.PopulationTier, seed);

        long allocBeforeInit = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();

        ColonyPolicyConfig policy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var engine = new ColonyPlannerEngine(initialPolicy: policy);
        var observer = new IncrementalColonistObserver();
        while (!observer.HasCompletedAtLeastOneCycle)
        {
            observer.ScanSlice(roster, engine.Budget.MaxEntitiesScannedPerSlice, currentTick: 0);
        }

        var worldId = new WorldId(1001UL);
        var mapId = new MapId(1U);
        engine.BindNewWorldOrMap(worldId, mapId);
        (PopulationMetrics pop, ObservedValue<int> bleed, ObservedValue<int> inj) = observer.GetPublishedMetrics(233);
        ColonyStateSnapshot firstActiveSnap = SyntheticScenarioHarness.CreateSnapshot(
            worldId, mapId, new SnapshotGeneration(1), gameTick: 233,
            livingColonists: tier30.PopulationTier, nutritionDays: 4.0f, enclosedBeds: tier30.InitialEnclosedBeds) with
        {
            Population = pop,
            Safety = new MedicalAndSafetyMetrics(
                bleed, inj, ObservedValue.Known(0, 233), ObservedValue.Known(0.0f, 233), ObservedValue.Known(0.65f, 233)),
        };

        TickStepSummary firstStep = engine.StepTick(in firstActiveSnap, frameId: 1);
        long t1 = Stopwatch.GetTimestamp();
        long allocAfterInit = GC.GetAllocatedBytesForCurrentThread();

        long allocBeforeExport = GC.GetAllocatedBytesForCurrentThread();
        long tExport0 = Stopwatch.GetTimestamp();
        PlannerPersistentStateDto exported = engine.ExportPersistentState();
        long tExport1 = Stopwatch.GetTimestamp();
        long allocAfterExport = GC.GetAllocatedBytesForCurrentThread();
        _ = exported;
        _ = firstStep;

        return new ColdPathMeasurementSummary(
            ColdEngineInitAndFirstActiveSliceUs: Round3((t1 - t0) * tickToUs),
            ColdEngineInitAndFirstActiveSliceAllocatedBytes: allocAfterInit - allocBeforeInit,
            PersistenceExportLatencyUs: Round3((tExport1 - tExport0) * tickToUs),
            PersistenceExportAllocatedBytes: allocAfterExport - allocBeforeExport);
    }

    private static SchedulerAndCrisisVerificationSummary RunSchedulerCrisisAndCancellationVerification()
    {
        // 1. Deterministic fake-clock multi-tick frame ceiling check
        var fakeClock = new DeterministicFakeClock(initialMicroseconds: 0, autoAdvanceMicrosecondsPerRead: 160);
        PlannerBudgetConfig coopBudget = PlannerBudgetConfig.CreateCooperativeRuntimeDefault() with
        {
            MaxTickSliceMicroseconds = 400.0,
            MaxCumulativeFrameMicroseconds = 750.0,
        };
        PlannerScheduleConfig everyTickSchedule = new(
            T0SafetyHeartbeatIntervalTicks: 60,
            T1OperationalIntervalTicks: 1,
            T1StaggerOffsetTicks: 0,
            T2StrategicIntervalTicks: 10,
            T2StaggerOffsetTicks: 0,
            T3AnalyticsIntervalTicks: 100,
            T3StaggerOffsetTicks: 0);

        var frameEngine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: everyTickSchedule,
            budget: coopBudget,
            clock: fakeClock);

        var world = new WorldId(99UL);
        var map = new MapId(1U);
        int executedInFrame = 0;
        int deferredInFrame = 0;

        for (int t = 1; t <= 6; t++)
        {
            ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
                world, map, new SnapshotGeneration((ulong)t), gameTick: t, livingColonists: 10, nutritionDays: 3.5f);
            TickStepSummary step = frameEngine.StepTick(in snap, frameId: 1L);
            if (step.DeferredByWallClock)
            {
                deferredInFrame++;
            }
            else
            {
                executedInFrame++;
            }
        }

        // 2. Crisis burst overflow (50 events into 32-slot queue) + cancellation + mutation-cap preservation + heartbeat rediscovery
        var crisisEngine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: PlannerScheduleConfig.CreateDefault(),
            budget: PlannerBudgetConfig.CreateDeterministicDefault(),
            eventQueueCapacity: 32);

        for (int i = 1; i <= 49; i++)
        {
            crisisEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 1_000 + i, severityNormalized: 0.9f, currentTick: 1);
        }

        // 50th event (IndoorFireDetected) overflows the 32-slot queue and raises sticky MassFireCrisis
        bool fireQueuedDirectly = crisisEngine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, targetKey: 9_999, severityNormalized: 0.98f, currentTick: 1);

        ColonyStateSnapshot crisisSnap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 2, livingColonists: 12, indoorFires: 2, hostileThreatRatio: 0.65f);

        // Pre-cancelled step must lose 0 queued events
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _ = crisisEngine.StepTick(in crisisSnap, frameId: 1, cancellationToken: cts.Token);
        int preservedAfterCancel = crisisEngine.EventQueue.Count;

        // Drain all 32 queued raid events across ticks 2..20 (2 lightweight mutations/tick => 16 ticks)
        int totalCrisisDrained = 0;
        for (int t = 2; t <= 20; t++)
        {
            ColonyStateSnapshot s = crisisSnap with { Header = crisisSnap.Header with { GameTick = t, Generation = new SnapshotGeneration((ulong)t) } };
            TickStepSummary st = crisisEngine.StepTick(in s, frameId: t);
            totalCrisisDrained += st.CriticalEventsDrained;
        }

        // Step T0 heartbeat at tick 60 while fires remain active -> must rediscover overflowed MassFireCrisis and emit ExtinguishCriticalFire!
        ColonyStateSnapshot hb60 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(60), gameTick: 60, livingColonists: 12, indoorFires: 2, hostileThreatRatio: 0.0f);
        _ = crisisEngine.StepTick(in hb60, frameId: 60);
        bool fireRecoveredByHeartbeat = false;
        foreach (ProposedCommand c in crisisEngine.LastStepProposals)
        {
            if (c.Kind == CommandKind.ExtinguishCriticalFire)
            {
                fireRecoveredByHeartbeat = true;
            }
        }

        bool ok =
            executedInFrame >= 1 &&
            deferredInFrame >= 1 &&
            frameEngine.TotalWallClockDeferrals == deferredInFrame &&
            !fireQueuedDirectly &&
            preservedAfterCancel == 32 &&
            totalCrisisDrained == 32 &&
            crisisEngine.EventQueue.Count == 0 &&
            fireRecoveredByHeartbeat;

        return new SchedulerAndCrisisVerificationSummary(
            Passed: ok,
            ExecutedTicksInSixTickFrame: executedInFrame,
            DeferredTicksInSixTickFrame: deferredInFrame,
            QueueCapacityTested: 32,
            BurstEventsSubmitted: 50,
            OverflowCountRecorded: crisisEngine.EventQueue.TotalOverflowCount,
            EventsPreservedAcrossCancellation: preservedAfterCancel,
            OverflowedFireRecoveredOnHeartbeat: fireRecoveredByHeartbeat,
            Detail: $"FrameCap(Executed={executedInFrame}, Deferred={deferredInFrame}); CrisisBurst(50->32 slots, Overflow={crisisEngine.EventQueue.TotalOverflowCount}, CancelPreserved={preservedAfterCancel}/32, HeartbeatRecovered={fireRecoveredByHeartbeat}).");
    }

    private static TierBenchmarkResult MeasurePopulationTier(
        SyntheticWorkloadDescriptor descriptor,
        uint seed,
        int warmupTicks,
        int measuredTicks,
        int repeats,
        double[] allTickSamplesUs,
        double[] plannerActiveSliceSamplesUs,
        double[] observerSliceSamplesUs,
        double[] coopActiveSliceSamplesUs)
    {
        ColonyPolicyConfig policy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        PlannerBudgetConfig detBudget = PlannerBudgetConfig.CreateDeterministicDefault();
        PlannerBudgetConfig coopBudget = PlannerBudgetConfig.CreateCooperativeRuntimeDefault();
        PlannerScheduleConfig schedule = PlannerScheduleConfig.CreateDefault();

        // Warm-up engine & JIT/TieredPGO (including failure-backoff branch for --smoke mode where warmup < 1,800 ticks)
        var warmupEngine = new ColonyPlannerEngine(initialPolicy: policy, schedule: schedule, budget: coopBudget);
        _ = SyntheticScenarioHarness.RunDeterministicWorkload(warmupEngine, descriptor, warmupTicks, seed);
        ColonyStateSnapshot warmFailSnap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1001UL), new MapId(1U), new SnapshotGeneration((ulong)(warmupTicks + 10)),
            warmupTicks + 250, descriptor.PopulationTier, nutritionDays: 2.0f, cookedMeals: 0);
        warmupEngine.EnqueueCriticalEvent(CriticalEventKind.CriticalStarvationAlert, 0, 0.95f, warmupTicks + 250);
        _ = warmupEngine.StepTick(in warmFailSnap, frameId: 999_999);
        if (!warmupEngine.LastStepProposals.IsEmpty)
        {
            ProposedCommand warmCmd = warmupEngine.LastStepProposals[0];
            _ = warmupEngine.TryConsumeProposalForExecution(in warmCmd, in warmFailSnap);
            _ = warmupEngine.RecordCommandFeedback(new ActionExecutionFeedback(
                warmCmd.Id, warmCmd.Signature, ActionFeedbackOutcome.FailedMissingResources, warmupTicks + 250));
        }

        var repeatMeansAllUs = new double[repeats];
        var repeatP50AllUs = new double[repeats];
        var repeatP95AllUs = new double[repeats];
        var repeatP99AllUs = new double[repeats];
        var repeatMaxAllUs = new double[repeats];

        var repeatP50PlannerActiveUs = new double[repeats];
        var repeatP95PlannerActiveUs = new double[repeats];
        var repeatP99PlannerActiveUs = new double[repeats];
        var repeatMaxPlannerActiveUs = new double[repeats];

        var repeatP50ObserverUs = new double[repeats];
        var repeatP95ObserverUs = new double[repeats];
        var repeatP99ObserverUs = new double[repeats];

        var repeatAllocBytesPerTick = new double[repeats];
        var repeatTotalAllocBytes = new long[repeats];
        int totalGen0 = 0;
        int totalGen1 = 0;
        int totalGen2 = 0;

        ulong expectedDigest = 0UL;
        bool deterministic = true;
        long obsProposals = 0;
        long obsEvents = 0;
        long obsDirectives = 0;
        long obsHtnNodes = 0;
        long obsCursorEntities = 0;
        long obsFailedExecutions = 0;
        long obsDetOpCapDeferrals = 0;
        int plannerActiveTicksCount = 0;
        int observerSlicesCount = 0;
        int maxDecisionRing = 0;
        int maxBackoffCount = 0;
        int maxQueueCount = 0;

        PawnObservationSample[] templateRoster = SyntheticScenarioHarness.CreateDeterministicRoster(descriptor.PopulationTier, seed);
        int slicesPerFullRefresh = IncrementalColonistObserver.ComputeSlicesForFullCycle(
            descriptor.PopulationTier,
            detBudget.MaxEntitiesScannedPerSlice);

        for (int r = 0; r < repeats; r++)
        {
            var engine = new ColonyPlannerEngine(initialPolicy: policy, schedule: schedule, budget: detBudget);
            var observer = new IncrementalColonistObserver();
            var roster = (PawnObservationSample[])templateRoster.Clone();

            while (!observer.HasCompletedAtLeastOneCycle)
            {
                observer.ScanSlice(roster, detBudget.MaxEntitiesScannedPerSlice, currentTick: 0);
            }

            var worldId = new WorldId(1001UL);
            var mapId = new MapId(1U);
            engine.BindNewWorldOrMap(worldId, mapId);

            ulong gen = 1UL;
            uint prng = seed ^ (uint)descriptor.PopulationTier;
            float nutritionDays = descriptor.InitialNutritionDays;
            int meals = descriptor.InitialMeals;
            float rawFood = descriptor.PopulationTier * 3.0f;
            int beds = descriptor.InitialEnclosedBeds;
            int materials = descriptor.InitialBuildingMaterials;
            int medicine = descriptor.InitialMedicineUnits;
            float defense = descriptor.InitialDefenseReadiness;
            int fires = 0;
            float threat = 0.0f;

            long runProposals = 0;
            long runEvents = 0;
            long runDirectives = 0;
            long runHtnNodes = 0;
            long runCursorScanned = 0;
            long runFailedExecutions = 0;
            int plannerActiveIdx = 0;
            int observerSliceIdx = 0;
            ulong digest = 14695981039346656037UL;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            int g0Before = GC.CollectionCount(0);
            int g1Before = GC.CollectionCount(1);
            int g2Before = GC.CollectionCount(2);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();

            double tickToUs = 1_000_000.0 / Stopwatch.Frequency;

            for (int tick = 1; tick <= measuredTicks; tick++)
            {
                long tLoopStart = Stopwatch.GetTimestamp();

                int scannedThisTick = 0;
                if ((tick % 15) == 0)
                {
                    long tObs0 = Stopwatch.GetTimestamp();
                    scannedThisTick = observer.ScanSlice(roster, detBudget.MaxEntitiesScannedPerSlice, tick);
                    long tObs1 = Stopwatch.GetTimestamp();
                    observerSliceSamplesUs[observerSliceIdx++] = (tObs1 - tObs0) * tickToUs;
                    runCursorScanned += scannedThisTick;
                    gen++;
                }

                nutritionDays = Math.Max(0.2f, nutritionDays - 0.0004f);
                if ((tick % 400) == 0 && meals > 0)
                {
                    meals--;
                }

                if ((tick % 1_800) == 0)
                {
                    prng ^= prng << 13;
                    prng ^= prng >> 17;
                    prng ^= prng << 5;
                    uint roll = prng % 4U;
                    if (roll == 0U && roster.Length > 0)
                    {
                        roster[0] = roster[0] with { IsBleedingCritically = true, NeedsMedicalTending = true };
                        engine.EnqueueCriticalEvent(CriticalEventKind.LifeThreateningInjury, 1, 0.95f, tick);
                    }
                    else if (roll == 1U)
                    {
                        fires = 2;
                        engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, 7, 0.90f, tick);
                    }
                    else if (roll == 2U)
                    {
                        threat = 0.55f;
                        engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, 2, 0.88f, tick);
                    }
                    else
                    {
                        nutritionDays = Math.Min(nutritionDays, 2.2f);
                        engine.EnqueueCriticalEvent(CriticalEventKind.CriticalStarvationAlert, 0, 0.92f, tick);
                    }
                }

                if (engine.EventQueue.Count > maxQueueCount)
                {
                    maxQueueCount = engine.EventQueue.Count;
                }

                (PopulationMetrics pop, ObservedValue<int> bleedObs, ObservedValue<int> injObs) = observer.GetPublishedMetrics(tick);
                var snapshot = new ColonyStateSnapshot(
                    Header: new SnapshotHeader(worldId, mapId, new SnapshotGeneration(gen), tick, MaxMetricStalenessTicks: 2_500L),
                    Capabilities: ColonyCapabilityFlags.BaseSurvivalDefault,
                    Population: pop,
                    Resources: new ResourceMetrics(
                        ObservedValue.Known(nutritionDays, tick),
                        ObservedValue.Known(meals, tick),
                        ObservedValue.Known(rawFood, tick),
                        ObservedValue.Known(medicine, tick),
                        ObservedValue.Known(materials, tick)),
                    Infrastructure: new InfrastructureMetrics(
                        ObservedValue.Known(beds, tick),
                        ObservedValue.Known(Math.Max(1, descriptor.PopulationTier / 15), tick),
                        ObservedValue.Known(1, tick),
                        ObservedValue.Known(16.0f, tick),
                        ObservedValue.Known(500.0f, tick)),
                    Safety: new MedicalAndSafetyMetrics(
                        bleedObs,
                        injObs,
                        ObservedValue.Known(fires, tick),
                        ObservedValue.Known(threat, tick),
                        ObservedValue.Known(defense, tick)),
                    LastCursorEntitiesScanned: scannedThisTick);

                long tPlan0 = Stopwatch.GetTimestamp();
                TickStepSummary step = engine.StepTick(in snapshot, frameId: (tick - 1) / 6, observerAnalyticsRequested: (tick % 15_000) == 0);
                long tPlan1 = Stopwatch.GetTimestamp();

                double plannerOnlyUs = (tPlan1 - tPlan0) * tickToUs;
                double combinedUs = (tPlan1 - tLoopStart) * tickToUs;
                allTickSamplesUs[tick - 1] = combinedUs;
                if (step.DirectivesEvaluated > 0 || step.CriticalEventsDrained > 0)
                {
                    plannerActiveSliceSamplesUs[plannerActiveIdx++] = plannerOnlyUs;
                }

                runProposals += step.ProposalsEmitted;
                runEvents += step.CriticalEventsDrained;
                runDirectives += step.DirectivesEvaluated;
                runHtnNodes += step.HtnNodesExpanded;

                ReadOnlySpan<ProposedCommand> proposals = engine.LastStepProposals;
                for (int p = 0; p < proposals.Length; p++)
                {
                    ref readonly ProposedCommand cmd = ref proposals[p];
                    digest = (digest ^ (ulong)tick) * 1099511628211UL;
                    digest = (digest ^ (ulong)cmd.Kind) * 1099511628211UL;
                    bool okExec = ApplyInlineFeedback(
                        engine, in cmd, in snapshot, tick, roster,
                        ref nutritionDays, ref meals, ref rawFood, ref beds, ref materials, ref fires, ref threat, ref defense);
                    if (!okExec)
                    {
                        runFailedExecutions++;
                    }
                }

                digest = (digest ^ (ulong)step.LastOutcome) * 1099511628211UL;
            }

            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            long allocDelta = allocAfter - allocBefore;
            totalGen0 += GC.CollectionCount(0) - g0Before;
            totalGen1 += GC.CollectionCount(1) - g1Before;
            totalGen2 += GC.CollectionCount(2) - g2Before;

            repeatTotalAllocBytes[r] = allocDelta;
            repeatAllocBytesPerTick[r] = (double)allocDelta / measuredTicks;

            Array.Sort(allTickSamplesUs, 0, measuredTicks);
            repeatMeansAllUs[r] = Mean(allTickSamplesUs.AsSpan(0, measuredTicks));
            repeatP50AllUs[r] = PercentileSorted(allTickSamplesUs.AsSpan(0, measuredTicks), 0.50);
            repeatP95AllUs[r] = PercentileSorted(allTickSamplesUs.AsSpan(0, measuredTicks), 0.95);
            repeatP99AllUs[r] = PercentileSorted(allTickSamplesUs.AsSpan(0, measuredTicks), 0.99);
            repeatMaxAllUs[r] = allTickSamplesUs[measuredTicks - 1];

            if (plannerActiveIdx > 0)
            {
                Array.Sort(plannerActiveSliceSamplesUs, 0, plannerActiveIdx);
                repeatP50PlannerActiveUs[r] = PercentileSorted(plannerActiveSliceSamplesUs.AsSpan(0, plannerActiveIdx), 0.50);
                repeatP95PlannerActiveUs[r] = PercentileSorted(plannerActiveSliceSamplesUs.AsSpan(0, plannerActiveIdx), 0.95);
                repeatP99PlannerActiveUs[r] = PercentileSorted(plannerActiveSliceSamplesUs.AsSpan(0, plannerActiveIdx), 0.99);
                repeatMaxPlannerActiveUs[r] = plannerActiveSliceSamplesUs[plannerActiveIdx - 1];
            }

            if (observerSliceIdx > 0)
            {
                Array.Sort(observerSliceSamplesUs, 0, observerSliceIdx);
                repeatP50ObserverUs[r] = PercentileSorted(observerSliceSamplesUs.AsSpan(0, observerSliceIdx), 0.50);
                repeatP95ObserverUs[r] = PercentileSorted(observerSliceSamplesUs.AsSpan(0, observerSliceIdx), 0.95);
                repeatP99ObserverUs[r] = PercentileSorted(observerSliceSamplesUs.AsSpan(0, observerSliceIdx), 0.99);
            }

            if (r == 0)
            {
                expectedDigest = digest;
                obsProposals = runProposals;
                obsEvents = runEvents;
                obsDirectives = runDirectives;
                obsHtnNodes = runHtnNodes;
                obsCursorEntities = runCursorScanned;
                obsFailedExecutions = runFailedExecutions;
                obsDetOpCapDeferrals = engine.TotalOperationCapDeferrals;
                plannerActiveTicksCount = plannerActiveIdx;
                observerSlicesCount = observerSliceIdx;
            }
            else if (digest != expectedDigest)
            {
                deterministic = false;
            }

            maxDecisionRing = Math.Max(maxDecisionRing, engine.DecisionLedger.Count);
            maxBackoffCount = Math.Max(maxBackoffCount, engine.BackoffTable.Count);
        }

        // Companion run in Cooperative Runtime Clock Mode (EnableWallClockDeferral = true, SystemStopwatchClock)
        CooperativeClockTrialSummary coopTrial = MeasureCooperativeClockRun(
            descriptor, seed, measuredTicks, policy, schedule, coopBudget, templateRoster, coopActiveSliceSamplesUs);

        return new TierBenchmarkResult(
            ScenarioId: descriptor.ScenarioId,
            PopulationTier: descriptor.PopulationTier,
            DeterministicAcrossRepeats: deterministic,
            ReplayDigestHex: $"0x{expectedDigest:x16}",
            PlannerActiveSliceTicksPerRun: plannerActiveTicksCount,
            ObserverSlicesPerRun: observerSlicesCount,
            SlicesPerFullRosterRefresh: slicesPerFullRefresh,
            FullRosterRefreshIntervalTicks: slicesPerFullRefresh * 15,
            TotalProposalsPerRun: obsProposals,
            TotalEventsDrainedPerRun: obsEvents,
            TotalDirectivesEvaluatedPerRun: obsDirectives,
            TotalHtnNodesExpandedPerRun: obsHtnNodes,
            TotalCursorEntitiesScannedPerRun: obsCursorEntities,
            ObservedFailedExecutionsPerRun: obsFailedExecutions,
            OperationCapDeferralsPerRun: obsDetOpCapDeferrals,
            MaxDecisionRingEntries: maxDecisionRing,
            MaxBackoffEntries: maxBackoffCount,
            MaxEventQueueEntries: maxQueueCount,
            MedianAllTicksMeanUs: Round3(Median(repeatMeansAllUs)),
            MedianAllTicksP50Us: Round3(Median(repeatP50AllUs)),
            MedianAllTicksP95Us: Round3(Median(repeatP95AllUs)),
            MedianAllTicksP99Us: Round3(Median(repeatP99AllUs)),
            MedianAllTicksMaxUs: Round3(Median(repeatMaxAllUs)),
            MedianPlannerActiveSliceP50Us: Round3(Median(repeatP50PlannerActiveUs)),
            MedianPlannerActiveSliceP95Us: Round3(Median(repeatP95PlannerActiveUs)),
            MedianPlannerActiveSliceP99Us: Round3(Median(repeatP99PlannerActiveUs)),
            MedianPlannerActiveSliceMaxUs: Round3(Median(repeatMaxPlannerActiveUs)),
            MedianObserverSliceP50Us: Round3(Median(repeatP50ObserverUs)),
            MedianObserverSliceP95Us: Round3(Median(repeatP95ObserverUs)),
            MedianObserverSliceP99Us: Round3(Median(repeatP99ObserverUs)),
            SteadyStateMedianAllocatedBytesTotal: (long)Median(Array.ConvertAll(repeatTotalAllocBytes, static x => (double)x)),
            SteadyStateMedianAllocatedBytesPerTick: Round3(Median(repeatAllocBytesPerTick)),
            Gen0CollectionsAcrossRepeats: totalGen0,
            Gen1CollectionsAcrossRepeats: totalGen1,
            Gen2CollectionsAcrossRepeats: totalGen2,
            CooperativeRuntimeTrial: coopTrial);
    }

    private static CooperativeClockTrialSummary MeasureCooperativeClockRun(
        SyntheticWorkloadDescriptor descriptor,
        uint seed,
        int measuredTicks,
        in ColonyPolicyConfig policy,
        in PlannerScheduleConfig schedule,
        in PlannerBudgetConfig coopBudget,
        PawnObservationSample[] templateRoster,
        double[] coopActiveSliceSamplesUs)
    {
        var engine = new ColonyPlannerEngine(initialPolicy: policy, schedule: schedule, budget: coopBudget);
        var observer = new IncrementalColonistObserver();
        var roster = (PawnObservationSample[])templateRoster.Clone();
        while (!observer.HasCompletedAtLeastOneCycle)
        {
            observer.ScanSlice(roster, coopBudget.MaxEntitiesScannedPerSlice, currentTick: 0);
        }

        var worldId = new WorldId(1001UL);
        var mapId = new MapId(1U);
        engine.BindNewWorldOrMap(worldId, mapId);

        ulong gen = 1UL;
        uint prng = seed ^ (uint)descriptor.PopulationTier;
        float nutritionDays = descriptor.InitialNutritionDays;
        int meals = descriptor.InitialMeals;
        float rawFood = descriptor.PopulationTier * 3.0f;
        int beds = descriptor.InitialEnclosedBeds;
        int materials = descriptor.InitialBuildingMaterials;
        int medicine = descriptor.InitialMedicineUnits;
        float defense = descriptor.InitialDefenseReadiness;
        int fires = 0;
        float threat = 0.0f;
        int activeIdx = 0;
        double tickToUs = 1_000_000.0 / Stopwatch.Frequency;

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int tick = 1; tick <= measuredTicks; tick++)
        {
            int scannedThisTick = 0;
            if ((tick % 15) == 0)
            {
                scannedThisTick = observer.ScanSlice(roster, coopBudget.MaxEntitiesScannedPerSlice, tick);
                gen++;
            }

            nutritionDays = Math.Max(0.2f, nutritionDays - 0.0004f);
            if ((tick % 400) == 0 && meals > 0)
            {
                meals--;
            }

            if ((tick % 1_800) == 0)
            {
                prng ^= prng << 13;
                prng ^= prng >> 17;
                prng ^= prng << 5;
                uint roll = prng % 4U;
                if (roll == 0U && roster.Length > 0)
                {
                    roster[0] = roster[0] with { IsBleedingCritically = true, NeedsMedicalTending = true };
                    engine.EnqueueCriticalEvent(CriticalEventKind.LifeThreateningInjury, 1, 0.95f, tick);
                }
                else if (roll == 1U)
                {
                    fires = 2;
                    engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, 7, 0.90f, tick);
                }
                else if (roll == 2U)
                {
                    threat = 0.55f;
                    engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, 2, 0.88f, tick);
                }
                else
                {
                    nutritionDays = Math.Min(nutritionDays, 2.2f);
                    engine.EnqueueCriticalEvent(CriticalEventKind.CriticalStarvationAlert, 0, 0.92f, tick);
                }
            }

            (PopulationMetrics pop, ObservedValue<int> bleedObs, ObservedValue<int> injObs) = observer.GetPublishedMetrics(tick);
            var snapshot = new ColonyStateSnapshot(
                Header: new SnapshotHeader(worldId, mapId, new SnapshotGeneration(gen), tick, MaxMetricStalenessTicks: 2_500L),
                Capabilities: ColonyCapabilityFlags.BaseSurvivalDefault,
                Population: pop,
                Resources: new ResourceMetrics(
                    ObservedValue.Known(nutritionDays, tick),
                    ObservedValue.Known(meals, tick),
                    ObservedValue.Known(rawFood, tick),
                    ObservedValue.Known(medicine, tick),
                    ObservedValue.Known(materials, tick)),
                Infrastructure: new InfrastructureMetrics(
                    ObservedValue.Known(beds, tick),
                    ObservedValue.Known(Math.Max(1, descriptor.PopulationTier / 15), tick),
                    ObservedValue.Known(1, tick),
                    ObservedValue.Known(16.0f, tick),
                    ObservedValue.Known(500.0f, tick)),
                Safety: new MedicalAndSafetyMetrics(
                    bleedObs,
                    injObs,
                    ObservedValue.Known(fires, tick),
                    ObservedValue.Known(threat, tick),
                    ObservedValue.Known(defense, tick)),
                LastCursorEntitiesScanned: scannedThisTick);

            long t0 = Stopwatch.GetTimestamp();
            TickStepSummary step = engine.StepTick(in snapshot, frameId: (tick - 1) / 6, observerAnalyticsRequested: (tick % 15_000) == 0);
            long t1 = Stopwatch.GetTimestamp();
            if (step.DirectivesEvaluated > 0 || step.CriticalEventsDrained > 0)
            {
                coopActiveSliceSamplesUs[activeIdx++] = (t1 - t0) * tickToUs;
            }

            ReadOnlySpan<ProposedCommand> proposals = engine.LastStepProposals;
            for (int p = 0; p < proposals.Length; p++)
            {
                _ = ApplyInlineFeedback(
                    engine, in proposals[p], in snapshot, tick, roster,
                    ref nutritionDays, ref meals, ref rawFood, ref beds, ref materials, ref fires, ref threat, ref defense);
            }
        }

        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        double p50 = 0.0;
        double p95 = 0.0;
        double p99 = 0.0;
        if (activeIdx > 0)
        {
            Array.Sort(coopActiveSliceSamplesUs, 0, activeIdx);
            p50 = PercentileSorted(coopActiveSliceSamplesUs.AsSpan(0, activeIdx), 0.50);
            p95 = PercentileSorted(coopActiveSliceSamplesUs.AsSpan(0, activeIdx), 0.95);
            p99 = PercentileSorted(coopActiveSliceSamplesUs.AsSpan(0, activeIdx), 0.99);
        }

        return new CooperativeClockTrialSummary(
            EnableWallClockDeferral: true,
            ActiveSliceP50Us: Round3(p50),
            ActiveSliceP95Us: Round3(p95),
            ActiveSliceP99Us: Round3(p99),
            WallClockDeferralsObserved: engine.TotalWallClockDeferrals,
            OperationCapDeferralsObserved: engine.TotalOperationCapDeferrals,
            SteadyStateAllocatedBytesTotal: allocDelta);
    }

    private static bool ApplyInlineFeedback(
        ColonyPlannerEngine engine,
        in ProposedCommand cmd,
        in ColonyStateSnapshot snapshot,
        long tick,
        PawnObservationSample[] roster,
        ref float nutritionDays,
        ref int meals,
        ref float rawFood,
        ref int beds,
        ref int materials,
        ref int fires,
        ref float threat,
        ref float defense)
    {
        if (!cmd.IsExecutableMutation)
        {
            return true;
        }

        PreconditionValidationStatus execCheck = engine.TryConsumeProposalForExecution(in cmd, in snapshot);
        if (execCheck != PreconditionValidationStatus.ValidForExecution)
        {
            engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.FailedStalePrecondition, tick));
            return false;
        }

        switch (cmd.Kind)
        {
            case CommandKind.PrioritizeMedicalTending:
                if (roster.Length > 0)
                {
                    roster[0] = roster[0] with { IsBleedingCritically = false, NeedsMedicalTending = false };
                }

                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                return true;
            case CommandKind.ExtinguishCriticalFire:
                fires = 0;
                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                return true;
            case CommandKind.DraftDefensiveReadiness:
            case CommandKind.RouteCiviliansToSafeArea:
                threat = Math.Max(0.0f, threat - 0.35f);
                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                return true;
            case CommandKind.EnsureMealProductionBill:
                if (rawFood >= 4.0f)
                {
                    rawFood -= 4.0f;
                    meals += 6;
                    nutritionDays = Math.Min(18.0f, nutritionDays + 1.4f);
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                    return true;
                }

                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.FailedMissingResources, tick));
                return false;
            case CommandKind.ExpandAgricultureTarget:
                rawFood += 14.0f;
                nutritionDays = Math.Min(18.0f, nutritionDays + 2.5f);
                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                return true;
            case CommandKind.BuildBasicShelterBeds:
                if (materials >= 45)
                {
                    materials -= 45;
                    beds += 2;
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                    return true;
                }

                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.FailedMissingResources, tick));
                return false;
            case CommandKind.BuildDefensivePerimeter:
                if (materials >= 45)
                {
                    materials -= 45;
                    defense = Math.Min(1.0f, defense + 0.12f);
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                    return true;
                }

                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.FailedMissingResources, tick));
                return false;
            case CommandKind.AdjustWorkPriorityFocus:
                if (cmd.WorkFocus == WorkFocusTarget.MaterialGathering)
                {
                    materials += 60;
                }

                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                return true;
            default:
                return true;
        }
    }

    private static double Mean(ReadOnlySpan<double> sorted)
    {
        if (sorted.IsEmpty)
        {
            return 0.0;
        }

        double sum = 0.0;
        for (int i = 0; i < sorted.Length; i++)
        {
            sum += sorted[i];
        }

        return sum / sorted.Length;
    }

    private static double PercentileSorted(ReadOnlySpan<double> sorted, double quantile)
    {
        if (sorted.IsEmpty)
        {
            return 0.0;
        }

        double pos = quantile * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos);
        int hi = (int)Math.Ceiling(pos);
        if (lo == hi)
        {
            return sorted[lo];
        }

        double frac = pos - lo;
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * frac);
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0)
        {
            return 0.0;
        }

        var copy = (double[])values.Clone();
        Array.Sort(copy);
        int mid = copy.Length / 2;
        return (copy.Length % 2) == 1 ? copy[mid] : ((copy[mid - 1] + copy[mid]) * 0.5);
    }

    private static double Round3(double v) => Math.Round(v, 3, MidpointRounding.AwayFromZero);

    private static void PrintHumanReadableReport(HostBenchmarkReport report)
    {
        Console.WriteLine("================================================================================================================");
        Console.WriteLine("ColonyAutonomy.Core — Synthetic Host Algorithm Benchmark Report");
        Console.WriteLine(report.EpistemicScope);
        Console.WriteLine("================================================================================================================");
        Console.WriteLine($"Build Configuration : {report.BuildConfiguration} (SmokeMode={report.SmokeMode})");
        Console.WriteLine($"Runtime / Arch      : {report.RuntimeFramework} | {report.ProcessArchitecture} | {report.LogicalCpuCount} vCPU");
        Console.WriteLine($"Host OS             : {report.OsDescription}");
        Console.WriteLine($"Stopwatch           : {report.StopwatchFrequencyHz} Hz (HighRes={report.StopwatchIsHighResolution})");
        Console.WriteLine($"Allocation Method   : {report.AllocationMeasurementMethod}");
        Console.WriteLine($"Protocol            : seed={report.Seed}, warmup={report.WarmupTicks} ticks, measured={report.MeasuredTicksPerRepeat} ticks x {report.RepeatCount} repeats");
        Console.WriteLine($"Cold-Path Init+1st  : {report.ColdPathSummary.ColdEngineInitAndFirstActiveSliceUs:F3} us | {report.ColdPathSummary.ColdEngineInitAndFirstActiveSliceAllocatedBytes} B allocated (ExportDTO: {report.ColdPathSummary.PersistenceExportLatencyUs:F3} us | {report.ColdPathSummary.PersistenceExportAllocatedBytes} B)");
        Console.WriteLine($"Crisis/Budget Gate  : {(report.SchedulerAndCrisisVerification.Passed ? "PASS" : "FAIL")} ({report.SchedulerAndCrisisVerification.Detail})");
        Console.WriteLine($"Replay Determinism  : {(report.AllRepeatsBitIdentical ? "PASS (bit-identical across repeats)" : "FAIL")}");
        Console.WriteLine("----------------------------------------------------------------------------------------------------------------");
        Console.WriteLine("Pawns | AllTicks p50/p95/p99 (us) | PlannerSlice p50/p95/p99/max (us) | CoopSlice p50/p95/p99 | SteadyAlloc | ObsCycle(slices/scanned) | Props/Fail/Defer | Digest");
        Console.WriteLine("------+---------------------------+-----------------------------------+-----------------------+-------------+--------------------------+------------------+------------------");
        foreach (TierBenchmarkResult t in report.PopulationTiers)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{t.PopulationTier,5} | {t.MedianAllTicksP50Us,5:F3}/{t.MedianAllTicksP95Us,5:F3}/{t.MedianAllTicksP99Us,5:F3}     | " +
                $"{t.MedianPlannerActiveSliceP50Us,5:F3} / {t.MedianPlannerActiveSliceP95Us,5:F3} / {t.MedianPlannerActiveSliceP99Us,6:F3} / {t.MedianPlannerActiveSliceMaxUs,6:F3} | " +
                $"{t.CooperativeRuntimeTrial.ActiveSliceP50Us,5:F3}/{t.CooperativeRuntimeTrial.ActiveSliceP95Us,5:F3}/{t.CooperativeRuntimeTrial.ActiveSliceP99Us,6:F3}  | " +
                $"{t.SteadyStateMedianAllocatedBytesPerTick,7:F3} B/t | " +
                $"{t.SlicesPerFullRosterRefresh,2}sl ({t.FullRosterRefreshIntervalTicks,3}t) / {t.TotalCursorEntitiesScannedPerRun,6} | " +
                $"{t.TotalProposalsPerRun,4}/{t.ObservedFailedExecutionsPerRun,2}/{t.OperationCapDeferralsPerRun,2}+{t.CooperativeRuntimeTrial.WallClockDeferralsObserved,2}w   | {t.ReplayDigestHex}"));
        }

        Console.WriteLine("================================================================================================================");
    }
}

public sealed record ColdPathMeasurementSummary(
    double ColdEngineInitAndFirstActiveSliceUs,
    long ColdEngineInitAndFirstActiveSliceAllocatedBytes,
    double PersistenceExportLatencyUs,
    long PersistenceExportAllocatedBytes);

public sealed record SchedulerAndCrisisVerificationSummary(
    bool Passed,
    int ExecutedTicksInSixTickFrame,
    int DeferredTicksInSixTickFrame,
    int QueueCapacityTested,
    int BurstEventsSubmitted,
    long OverflowCountRecorded,
    int EventsPreservedAcrossCancellation,
    bool OverflowedFireRecoveredOnHeartbeat,
    string Detail);

public sealed record CooperativeClockTrialSummary(
    bool EnableWallClockDeferral,
    double ActiveSliceP50Us,
    double ActiveSliceP95Us,
    double ActiveSliceP99Us,
    long WallClockDeferralsObserved,
    long OperationCapDeferralsObserved,
    long SteadyStateAllocatedBytesTotal);

public sealed record TierBenchmarkResult(
    string ScenarioId,
    int PopulationTier,
    bool DeterministicAcrossRepeats,
    string ReplayDigestHex,
    int PlannerActiveSliceTicksPerRun,
    int ObserverSlicesPerRun,
    int SlicesPerFullRosterRefresh,
    int FullRosterRefreshIntervalTicks,
    long TotalProposalsPerRun,
    long TotalEventsDrainedPerRun,
    long TotalDirectivesEvaluatedPerRun,
    long TotalHtnNodesExpandedPerRun,
    long TotalCursorEntitiesScannedPerRun,
    long ObservedFailedExecutionsPerRun,
    long OperationCapDeferralsPerRun,
    int MaxDecisionRingEntries,
    int MaxBackoffEntries,
    int MaxEventQueueEntries,
    double MedianAllTicksMeanUs,
    double MedianAllTicksP50Us,
    double MedianAllTicksP95Us,
    double MedianAllTicksP99Us,
    double MedianAllTicksMaxUs,
    double MedianPlannerActiveSliceP50Us,
    double MedianPlannerActiveSliceP95Us,
    double MedianPlannerActiveSliceP99Us,
    double MedianPlannerActiveSliceMaxUs,
    double MedianObserverSliceP50Us,
    double MedianObserverSliceP95Us,
    double MedianObserverSliceP99Us,
    long SteadyStateMedianAllocatedBytesTotal,
    double SteadyStateMedianAllocatedBytesPerTick,
    int Gen0CollectionsAcrossRepeats,
    int Gen1CollectionsAcrossRepeats,
    int Gen2CollectionsAcrossRepeats,
    CooperativeClockTrialSummary CooperativeRuntimeTrial);

public sealed record HostBenchmarkReport(
    string EpistemicScope,
    string BuildConfiguration,
    bool SmokeMode,
    string RuntimeFramework,
    string OsDescription,
    string ProcessArchitecture,
    int LogicalCpuCount,
    long StopwatchFrequencyHz,
    bool StopwatchIsHighResolution,
    string AllocationMeasurementMethod,
    uint Seed,
    int WarmupTicks,
    int MeasuredTicksPerRepeat,
    int RepeatCount,
    ColdPathMeasurementSummary ColdPathSummary,
    SchedulerAndCrisisVerificationSummary SchedulerAndCrisisVerification,
    bool AllRepeatsBitIdentical,
    IReadOnlyList<TierBenchmarkResult> PopulationTiers);
