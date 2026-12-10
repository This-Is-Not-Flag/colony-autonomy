using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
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
        "ColonyStateSnapshot workloads. Does NOT execute RimWorld 1.7 / Waylith / Vulkan and makes ZERO " +
        "physical Android FPS, <=5% TPS, or <=50 MiB in-game qualification claims.";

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

        // Part 1: Deterministic Fake-Clock Budget & Replay Invariance Verification
        FakeClockVerificationSummary fakeClockCheck = RunDeterministicFakeClockVerification();
        if (!fakeClockCheck.Passed)
        {
            Console.Error.WriteLine($"FAIL: Deterministic fake-clock budget check failed: {fakeClockCheck.Detail}");
            return 1;
        }

        // Part 2: Host Release Profiling across 3 / 10 / 30 / 50 / 100 / 200 pawn synthetic workloads
        var tierResults = new List<TierBenchmarkResult>(SyntheticScenarioHarness.StandardPopulationWorkloads.Count);
        bool allDeterministic = true;

        // Preallocate sample buffers once outside measured loops
        var allTickSamplesUs = new double[measuredTicks];
        var activeTickSamplesUs = new double[measuredTicks];

        foreach (SyntheticWorkloadDescriptor workload in SyntheticScenarioHarness.StandardPopulationWorkloads)
        {
            TierBenchmarkResult res = MeasurePopulationTier(
                workload,
                seed,
                warmupTicks,
                measuredTicks,
                repeats,
                allTickSamplesUs,
                activeTickSamplesUs);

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
            Seed: seed,
            WarmupTicks: warmupTicks,
            MeasuredTicksPerRepeat: measuredTicks,
            RepeatCount: repeats,
            FakeClockBudgetVerification: fakeClockCheck,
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

        return allDeterministic && fakeClockCheck.Passed ? 0 : 1;
    }

    private static FakeClockVerificationSummary RunDeterministicFakeClockVerification()
    {
        // Advance fake clock by 160 us on each read so a single tick stays under 250 us when idle,
        // while multi-tick frames (6 ticks/frame) exceed the 750 us per-frame ceiling on tick 3+!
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

        var engine = new ColonyPlannerEngine(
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
                world,
                map,
                new SnapshotGeneration((ulong)t),
                gameTick: t,
                livingColonists: 10,
                nutritionDays: 3.5f);
            TickStepSummary step = engine.StepTick(in snap, frameId: 1L);
            if (step.DeferredByWallClock)
            {
                deferredInFrame++;
            }
            else
            {
                executedInFrame++;
            }
        }

        bool ok = executedInFrame >= 1 && deferredInFrame >= 1 && engine.TotalWallClockDeferrals == deferredInFrame;
        return new FakeClockVerificationSummary(
            Passed: ok,
            ExecutedTicksInSixTickFrame: executedInFrame,
            DeferredTicksInSixTickFrame: deferredInFrame,
            Detail: $"Executed={executedInFrame}, DeferredByFrameCeiling={deferredInFrame} under deterministic 160us/read fake clock (750us frame cap).");
    }

    private static TierBenchmarkResult MeasurePopulationTier(
        SyntheticWorkloadDescriptor descriptor,
        uint seed,
        int warmupTicks,
        int measuredTicks,
        int repeats,
        double[] allTickSamplesUs,
        double[] activeTickSamplesUs)
    {
        var policy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var budget = PlannerBudgetConfig.CreateDeterministicDefault();
        var schedule = PlannerScheduleConfig.CreateDefault();

        // Warm-up engine & JIT/TieredPGO before timed repeats
        var warmupEngine = new ColonyPlannerEngine(initialPolicy: policy, schedule: schedule, budget: budget);
        _ = SyntheticScenarioHarness.RunDeterministicWorkload(warmupEngine, descriptor, warmupTicks, seed);

        var repeatMeansAllUs = new double[repeats];
        var repeatP50AllUs = new double[repeats];
        var repeatP95AllUs = new double[repeats];
        var repeatP99AllUs = new double[repeats];
        var repeatMaxAllUs = new double[repeats];

        var repeatP50ActiveUs = new double[repeats];
        var repeatP95ActiveUs = new double[repeats];
        var repeatP99ActiveUs = new double[repeats];
        var repeatMaxActiveUs = new double[repeats];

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
        int activeTicksCount = 0;
        int maxDecisionRing = 0;
        int maxBackoffCount = 0;
        int maxQueueCount = 0;

        PawnObservationSample[] templateRoster = SyntheticScenarioHarness.CreateDeterministicRoster(descriptor.PopulationTier, seed);

        for (int r = 0; r < repeats; r++)
        {
            var engine = new ColonyPlannerEngine(initialPolicy: policy, schedule: schedule, budget: budget);
            var observer = new IncrementalColonistObserver();
            var roster = (PawnObservationSample[])templateRoster.Clone();

            while (!observer.HasCompletedAtLeastOneCycle)
            {
                observer.ScanSlice(roster, budget.MaxEntitiesScannedPerSlice, currentTick: 0);
            }

            var worldId = new WorldId(1001UL);
            var mapId = new MapId(1U);
            engine.BindNewWorldOrMap(worldId, mapId);

            // Prime scratch paths for 32 ticks outside allocation counter, then reset engine to exact deterministic start
            engine.BindNewWorldOrMap(worldId, mapId);
            observer.Reset();
            while (!observer.HasCompletedAtLeastOneCycle)
            {
                observer.ScanSlice(roster, budget.MaxEntitiesScannedPerSlice, currentTick: 0);
            }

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
            int activeSampleIdx = 0;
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
                long t0 = Stopwatch.GetTimestamp();

                int scannedThisTick = 0;
                if ((tick % 15) == 0)
                {
                    scannedThisTick = observer.ScanSlice(roster, budget.MaxEntitiesScannedPerSlice, tick);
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

                TickStepSummary step = engine.StepTick(in snapshot, frameId: (tick - 1) / 6, observerAnalyticsRequested: (tick % 15_000) == 0);
                long t1 = Stopwatch.GetTimestamp();

                double stepUs = (t1 - t0) * tickToUs;
                allTickSamplesUs[tick - 1] = stepUs;
                if (step.ExecutedAnyTier || scannedThisTick > 0)
                {
                    activeTickSamplesUs[activeSampleIdx++] = stepUs;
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
                    ApplyInlineFeedback(engine, in cmd, tick, roster, ref nutritionDays, ref meals, ref rawFood, ref beds, ref materials, ref fires, ref threat, ref defense);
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

            if (activeSampleIdx > 0)
            {
                Array.Sort(activeTickSamplesUs, 0, activeSampleIdx);
                repeatP50ActiveUs[r] = PercentileSorted(activeTickSamplesUs.AsSpan(0, activeSampleIdx), 0.50);
                repeatP95ActiveUs[r] = PercentileSorted(activeTickSamplesUs.AsSpan(0, activeSampleIdx), 0.95);
                repeatP99ActiveUs[r] = PercentileSorted(activeTickSamplesUs.AsSpan(0, activeSampleIdx), 0.99);
                repeatMaxActiveUs[r] = activeTickSamplesUs[activeSampleIdx - 1];
            }

            if (r == 0)
            {
                expectedDigest = digest;
                obsProposals = runProposals;
                obsEvents = runEvents;
                obsDirectives = runDirectives;
                obsHtnNodes = runHtnNodes;
                obsCursorEntities = runCursorScanned;
                activeTicksCount = activeSampleIdx;
            }
            else if (digest != expectedDigest)
            {
                deterministic = false;
            }

            maxDecisionRing = Math.Max(maxDecisionRing, engine.DecisionLedger.Count);
            maxBackoffCount = Math.Max(maxBackoffCount, engine.BackoffTable.Count);
        }

        return new TierBenchmarkResult(
            ScenarioId: descriptor.ScenarioId,
            PopulationTier: descriptor.PopulationTier,
            DeterministicAcrossRepeats: deterministic,
            ReplayDigestHex: $"0x{expectedDigest:x16}",
            ActiveSliceTicksPerRun: activeTicksCount,
            TotalProposalsPerRun: obsProposals,
            TotalEventsDrainedPerRun: obsEvents,
            TotalDirectivesEvaluatedPerRun: obsDirectives,
            TotalHtnNodesExpandedPerRun: obsHtnNodes,
            TotalCursorEntitiesScannedPerRun: obsCursorEntities,
            MaxDecisionRingEntries: maxDecisionRing,
            MaxBackoffEntries: maxBackoffCount,
            MaxEventQueueEntries: maxQueueCount,
            MedianAllTicksMeanUs: Round3(Median(repeatMeansAllUs)),
            MedianAllTicksP50Us: Round3(Median(repeatP50AllUs)),
            MedianAllTicksP95Us: Round3(Median(repeatP95AllUs)),
            MedianAllTicksP99Us: Round3(Median(repeatP99AllUs)),
            MedianAllTicksMaxUs: Round3(Median(repeatMaxAllUs)),
            MedianActiveSliceP50Us: Round3(Median(repeatP50ActiveUs)),
            MedianActiveSliceP95Us: Round3(Median(repeatP95ActiveUs)),
            MedianActiveSliceP99Us: Round3(Median(repeatP99ActiveUs)),
            MedianActiveSliceMaxUs: Round3(Median(repeatMaxActiveUs)),
            MedianAllocatedBytesTotal: (long)Median(Array.ConvertAll(repeatTotalAllocBytes, static x => (double)x)),
            MedianAllocatedBytesPerTick: Round3(Median(repeatAllocBytesPerTick)),
            Gen0CollectionsAcrossRepeats: totalGen0,
            Gen1CollectionsAcrossRepeats: totalGen1,
            Gen2CollectionsAcrossRepeats: totalGen2);
    }

    private static void ApplyInlineFeedback(
        ColonyPlannerEngine engine,
        in ProposedCommand cmd,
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
        switch (cmd.Kind)
        {
            case CommandKind.PrioritizeMedicalTending:
                if (roster.Length > 0)
                {
                    roster[0] = roster[0] with { IsBleedingCritically = false, NeedsMedicalTending = false };
                }

                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                break;
            case CommandKind.ExtinguishCriticalFire:
                fires = 0;
                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                break;
            case CommandKind.DraftDefensiveReadiness:
            case CommandKind.RouteCiviliansToSafeArea:
                threat = Math.Max(0.0f, threat - 0.35f);
                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                break;
            case CommandKind.EnsureMealProductionBill:
                if (rawFood >= 4.0f)
                {
                    rawFood -= 4.0f;
                    meals += 6;
                    nutritionDays = Math.Min(18.0f, nutritionDays + 1.4f);
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                }
                else
                {
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.FailedMissingResources, tick));
                }

                break;
            case CommandKind.ExpandAgricultureTarget:
                rawFood += 14.0f;
                nutritionDays = Math.Min(18.0f, nutritionDays + 2.5f);
                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                break;
            case CommandKind.BuildBasicShelterBeds:
                if (materials >= 45)
                {
                    materials -= 45;
                    beds += 2;
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                }
                else
                {
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.FailedMissingResources, tick));
                }

                break;
            case CommandKind.BuildDefensivePerimeter:
                if (materials >= 45)
                {
                    materials -= 45;
                    defense = Math.Min(1.0f, defense + 0.12f);
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                }
                else
                {
                    engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.FailedMissingResources, tick));
                }

                break;
            case CommandKind.AdjustWorkPriorityFocus:
                if (cmd.WorkFocus == WorkFocusTarget.MaterialGathering)
                {
                    materials += 60;
                }

                engine.RecordCommandFeedback(new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.Succeeded, tick));
                break;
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
        Console.WriteLine("====================================================================================");
        Console.WriteLine("ColonyAutonomy.Core — Synthetic Host Algorithm Benchmark Report");
        Console.WriteLine(report.EpistemicScope);
        Console.WriteLine("====================================================================================");
        Console.WriteLine($"Build Configuration : {report.BuildConfiguration} (SmokeMode={report.SmokeMode})");
        Console.WriteLine($"Runtime / Arch      : {report.RuntimeFramework} | {report.ProcessArchitecture} | {report.LogicalCpuCount} vCPU");
        Console.WriteLine($"Host OS             : {report.OsDescription}");
        Console.WriteLine($"Stopwatch           : {report.StopwatchFrequencyHz} Hz (HighRes={report.StopwatchIsHighResolution})");
        Console.WriteLine($"Protocol            : seed={report.Seed}, warmup={report.WarmupTicks} ticks, measured={report.MeasuredTicksPerRepeat} ticks x {report.RepeatCount} repeats");
        Console.WriteLine($"Fake-Clock Check    : {(report.FakeClockBudgetVerification.Passed ? "PASS" : "FAIL")} ({report.FakeClockBudgetVerification.Detail})");
        Console.WriteLine($"Replay Determinism  : {(report.AllRepeatsBitIdentical ? "PASS (bit-identical across repeats)" : "FAIL")}");
        Console.WriteLine("------------------------------------------------------------------------------------");
        Console.WriteLine("Pawns | AllTicks mean/p50/p95/p99/max (us)      | ActiveSlice p50/p95/p99/max (us)   | Alloc B/tick | Proposals | HTN Nodes | Scanned | Digest");
        Console.WriteLine("------+-----------------------------------------+------------------------------------+--------------+-----------+-----------+---------+------------------");
        foreach (TierBenchmarkResult t in report.PopulationTiers)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{t.PopulationTier,5} | {t.MedianAllTicksMeanUs,5:F3} / {t.MedianAllTicksP50Us,5:F3} / {t.MedianAllTicksP95Us,5:F3} / {t.MedianAllTicksP99Us,5:F3} / {t.MedianAllTicksMaxUs,6:F3} | " +
                $"{t.MedianActiveSliceP50Us,5:F3} / {t.MedianActiveSliceP95Us,5:F3} / {t.MedianActiveSliceP99Us,5:F3} / {t.MedianActiveSliceMaxUs,6:F3} | " +
                $"{t.MedianAllocatedBytesPerTick,12:F3} | {t.TotalProposalsPerRun,9} | {t.TotalHtnNodesExpandedPerRun,9} | {t.TotalCursorEntitiesScannedPerRun,7} | {t.ReplayDigestHex}"));
        }

        Console.WriteLine("====================================================================================");
    }
}

public sealed record FakeClockVerificationSummary(
    bool Passed,
    int ExecutedTicksInSixTickFrame,
    int DeferredTicksInSixTickFrame,
    string Detail);

public sealed record TierBenchmarkResult(
    string ScenarioId,
    int PopulationTier,
    bool DeterministicAcrossRepeats,
    string ReplayDigestHex,
    int ActiveSliceTicksPerRun,
    long TotalProposalsPerRun,
    long TotalEventsDrainedPerRun,
    long TotalDirectivesEvaluatedPerRun,
    long TotalHtnNodesExpandedPerRun,
    long TotalCursorEntitiesScannedPerRun,
    int MaxDecisionRingEntries,
    int MaxBackoffEntries,
    int MaxEventQueueEntries,
    double MedianAllTicksMeanUs,
    double MedianAllTicksP50Us,
    double MedianAllTicksP95Us,
    double MedianAllTicksP99Us,
    double MedianAllTicksMaxUs,
    double MedianActiveSliceP50Us,
    double MedianActiveSliceP95Us,
    double MedianActiveSliceP99Us,
    double MedianActiveSliceMaxUs,
    long MedianAllocatedBytesTotal,
    double MedianAllocatedBytesPerTick,
    int Gen0CollectionsAcrossRepeats,
    int Gen1CollectionsAcrossRepeats,
    int Gen2CollectionsAcrossRepeats);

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
    uint Seed,
    int WarmupTicks,
    int MeasuredTicksPerRepeat,
    int RepeatCount,
    FakeClockVerificationSummary FakeClockBudgetVerification,
    bool AllRepeatsBitIdentical,
    IReadOnlyList<TierBenchmarkResult> PopulationTiers);
