using System;
using System.Collections.Generic;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Simulation;

/// <summary>
/// Synthetic population workload descriptor covering all CA-001/CA-004 benchmark categories (3, 10, 30, 50, 100, 200 pawns).
/// Exercises cursor-bounded observation and colony-level decision cost ONLY — never simulates RimWorld engine physics
/// and never implies physical Android FPS/TPS performance.
/// </summary>
public sealed record SyntheticWorkloadDescriptor(
    string ScenarioId,
    int PopulationTier,
    int InitialMeals,
    float InitialNutritionDays,
    int InitialEnclosedBeds,
    int InitialBuildingMaterials,
    int InitialMedicineUnits,
    float InitialDefenseReadiness);

public readonly record struct SyntheticRunOutcome(
    int TotalTicksSimulated,
    long TotalProposalsEmitted,
    long TotalEventsDrained,
    long TotalDirectivesEvaluated,
    long TotalHtnNodesExpanded,
    long TotalCursorEntitiesScanned,
    int MaxDecisionBufferCount,
    int MaxMilestoneBufferCount,
    int MaxBackoffTableCount,
    int MaxEventQueueCount,
    ulong DeterministicDigestHash);

/// <summary>
/// Deterministic synthetic scenario harness for automated regression testing and x86_64 host algorithm benchmarking.
/// </summary>
public static class SyntheticScenarioHarness
{
    public static readonly IReadOnlyList<SyntheticWorkloadDescriptor> StandardPopulationWorkloads =
    [
        new("syn-003pawn-early-survival", 3, InitialMeals: 4, InitialNutritionDays: 5.5f, InitialEnclosedBeds: 2, InitialBuildingMaterials: 90, InitialMedicineUnits: 6, InitialDefenseReadiness: 0.45f),
        new("syn-010pawn-midgame-colony", 10, InitialMeals: 12, InitialNutritionDays: 7.0f, InitialEnclosedBeds: 8, InitialBuildingMaterials: 140, InitialMedicineUnits: 14, InitialDefenseReadiness: 0.55f),
        new("syn-030pawn-established-colony", 30, InitialMeals: 36, InitialNutritionDays: 9.0f, InitialEnclosedBeds: 27, InitialBuildingMaterials: 220, InitialMedicineUnits: 30, InitialDefenseReadiness: 0.65f),
        new("syn-050pawn-heavy-colony", 50, InitialMeals: 55, InitialNutritionDays: 8.5f, InitialEnclosedBeds: 46, InitialBuildingMaterials: 260, InitialMedicineUnits: 45, InitialDefenseReadiness: 0.60f),
        new("syn-100pawn-reference-tier", 100, InitialMeals: 110, InitialNutritionDays: 10.0f, InitialEnclosedBeds: 96, InitialBuildingMaterials: 350, InitialMedicineUnits: 80, InitialDefenseReadiness: 0.70f),
        new("syn-200pawn-stress-tier", 200, InitialMeals: 210, InitialNutritionDays: 11.0f, InitialEnclosedBeds: 194, InitialBuildingMaterials: 500, InitialMedicineUnits: 120, InitialDefenseReadiness: 0.72f),
    ];

    public static PawnObservationSample[] CreateDeterministicRoster(int pawnCount, uint seed)
    {
        if (pawnCount < 0 || pawnCount > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(pawnCount));
        }

        var roster = new PawnObservationSample[pawnCount];
        uint state = seed == 0 ? 0x9E3779B9U : seed;

        for (int i = 0; i < pawnCount; i++)
        {
            state = NextXorShift32(state);
            float mood = 0.45f + ((state & 0xFFU) / 255.0f) * 0.50f;
            roster[i] = new PawnObservationSample(
                PawnId: i + 1,
                IsLivingColonist: true,
                IsBleedingCritically: false,
                NeedsMedicalTending: false,
                CanDoctor: (i % 4) == 0,
                CanCook: (i % 3) == 0,
                CanConstruct: (i % 2) == 0,
                CanGrow: (i % 2) == 1,
                CanFight: (i % 5) != 4,
                MoodNormalized: mood);
        }

        return roster;
    }

    public static ColonyStateSnapshot CreateSnapshot(
        WorldId worldId,
        MapId mapId,
        SnapshotGeneration generation,
        long gameTick,
        int livingColonists,
        float nutritionDays = 14.0f,
        int cookedMeals = 30,
        float rawFood = 40.0f,
        int medicine = 20,
        int buildingMaterials = 120,
        int enclosedBeds = 12,
        int stoves = 2,
        int bleedingCount = 0,
        int injuredCount = 0,
        int indoorFires = 0,
        float hostileThreatRatio = 0.0f,
        float defenseReadiness = 0.85f,
        ColonyCapabilityFlags capabilities = ColonyCapabilityFlags.BaseSurvivalDefault,
        long maxMetricStalenessTicks = 1_000L)
    {
        return new ColonyStateSnapshot(
            Header: new SnapshotHeader(worldId, mapId, generation, gameTick, maxMetricStalenessTicks),
            Capabilities: capabilities,
            Population: new PopulationMetrics(
                LivingColonists: ObservedValue.Known(livingColonists, gameTick),
                CapableDoctors: ObservedValue.Known(Math.Max(1, livingColonists / 3), gameTick),
                CapableCooks: ObservedValue.Known(Math.Max(1, livingColonists / 3), gameTick),
                CapableBuilders: ObservedValue.Known(Math.Max(1, livingColonists / 2), gameTick),
                CapableGrowers: ObservedValue.Known(Math.Max(1, livingColonists / 2), gameTick),
                CapableFighters: ObservedValue.Known(Math.Max(1, (livingColonists * 3) / 4), gameTick),
                MedianMoodNormalized: ObservedValue.Known(0.72f, gameTick),
                RealizedToTargetTpsRatio: ObservedValue.Known(0.98f, gameTick)),
            Resources: new ResourceMetrics(
                NutritionDaysRemaining: ObservedValue.Known(nutritionDays, gameTick),
                CookedMealsAvailable: ObservedValue.Known(cookedMeals, gameTick),
                RawFoodNutritionAvailable: ObservedValue.Known(rawFood, gameTick),
                MedicineUnitsAvailable: ObservedValue.Known(medicine, gameTick),
                BuildingMaterialsAvailable: ObservedValue.Known(buildingMaterials, gameTick)),
            Infrastructure: new InfrastructureMetrics(
                EnclosedBedsCount: ObservedValue.Known(enclosedBeds, gameTick),
                FunctionalCookingStations: ObservedValue.Known(stoves, gameTick),
                ActiveMealBillsCount: ObservedValue.Known(1, gameTick),
                GrowingZoneTilesPerColonist: ObservedValue.Known(18.0f, gameTick),
                NetPowerWatts: ObservedValue.Known(650.0f, gameTick)),
            Safety: new MedicalAndSafetyMetrics(
                LifeThreateningBleedingCount: ObservedValue.Known(bleedingCount, gameTick),
                UntreatedInjuredCount: ObservedValue.Known(injuredCount, gameTick),
                ActiveIndoorFiresCount: ObservedValue.Known(indoorFires, gameTick),
                ActiveHostileThreatRatio: ObservedValue.Known(hostileThreatRatio, gameTick),
                PerimeterDefenseReadiness: ObservedValue.Known(defenseReadiness, gameTick)),
            LastCursorEntitiesScanned: 0);
    }

    /// <summary>
    /// Runs a deterministic closed-loop synthetic workload simulation across <paramref name="totalTicks"/>
    /// with pinned PRNG seed, cursor-chunked pawn observation, periodic crises, and bounded state tracking.
    /// </summary>
    public static SyntheticRunOutcome RunDeterministicWorkload(
        ColonyPlannerEngine engine,
        SyntheticWorkloadDescriptor descriptor,
        int totalTicks,
        uint seed = 20261210U,
        int ticksPerSimulatedFrame = 6)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(descriptor);
        if (totalTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(totalTicks));
        }

        PawnObservationSample[] roster = CreateDeterministicRoster(descriptor.PopulationTier, seed);
        var observer = new IncrementalColonistObserver();
        // Prime one initial cursor cycle before tick 0 so initial population observations are Valid, not Unknown
        while (!observer.HasCompletedAtLeastOneCycle)
        {
            observer.ScanSlice(roster, engine.Budget.MaxEntitiesScannedPerSlice, currentTick: 0);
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

        long totalProposals = 0;
        long totalEvents = 0;
        long totalDirectives = 0;
        long totalHtnNodes = 0;
        long totalCursorScanned = 0;

        int maxDecisionCount = 0;
        int maxMilestoneCount = 0;
        int maxBackoffCount = 0;
        int maxQueueCount = 0;

        // FNV-1a 64-bit deterministic digest of emitted proposals & outcomes
        ulong digest = 14695981039346656037UL;

        for (int tick = 1; tick <= totalTicks; tick++)
        {
            // Cursor-bounded observation slice every 15 ticks
            int scannedThisTick = 0;
            if ((tick % 15) == 0)
            {
                scannedThisTick = observer.ScanSlice(roster, engine.Budget.MaxEntitiesScannedPerSlice, tick);
                totalCursorScanned += scannedThisTick;
                gen++;
            }

            // Deterministic synthetic environment dynamics & periodic crisis injections
            nutritionDays = Math.Max(0.2f, nutritionDays - 0.0004f);
            if ((tick % 400) == 0 && meals > 0)
            {
                meals--;
            }

            if ((tick % 1_800) == 0)
            {
                prng = NextXorShift32(prng);
                uint roll = prng % 4U;
                if (roll == 0U && roster.Length > 0)
                {
                    roster[0] = roster[0] with { IsBleedingCritically = true, NeedsMedicalTending = true };
                    engine.EnqueueCriticalEvent(CriticalEventKind.LifeThreateningInjury, targetKey: 1, severityNormalized: 0.95f, currentTick: tick);
                }
                else if (roll == 1U)
                {
                    fires = 2;
                    engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, targetKey: 7, severityNormalized: 0.90f, currentTick: tick);
                }
                else if (roll == 2U)
                {
                    threat = 0.55f;
                    engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 2, severityNormalized: 0.88f, currentTick: tick);
                }
                else
                {
                    nutritionDays = Math.Min(nutritionDays, 2.2f);
                    engine.EnqueueCriticalEvent(CriticalEventKind.CriticalStarvationAlert, targetKey: 0, severityNormalized: 0.92f, currentTick: tick);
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
                    NutritionDaysRemaining: ObservedValue.Known(nutritionDays, tick),
                    CookedMealsAvailable: ObservedValue.Known(meals, tick),
                    RawFoodNutritionAvailable: ObservedValue.Known(rawFood, tick),
                    MedicineUnitsAvailable: ObservedValue.Known(medicine, tick),
                    BuildingMaterialsAvailable: ObservedValue.Known(materials, tick)),
                Infrastructure: new InfrastructureMetrics(
                    EnclosedBedsCount: ObservedValue.Known(beds, tick),
                    FunctionalCookingStations: ObservedValue.Known(Math.Max(1, descriptor.PopulationTier / 15), tick),
                    ActiveMealBillsCount: ObservedValue.Known(1, tick),
                    GrowingZoneTilesPerColonist: ObservedValue.Known(16.0f, tick),
                    NetPowerWatts: ObservedValue.Known(500.0f, tick)),
                Safety: new MedicalAndSafetyMetrics(
                    LifeThreateningBleedingCount: bleedObs,
                    UntreatedInjuredCount: injObs,
                    ActiveIndoorFiresCount: ObservedValue.Known(fires, tick),
                    ActiveHostileThreatRatio: ObservedValue.Known(threat, tick),
                    PerimeterDefenseReadiness: ObservedValue.Known(defense, tick)),
                LastCursorEntitiesScanned: scannedThisTick);

            long frameId = (tick - 1) / Math.Max(1, ticksPerSimulatedFrame);
            TickStepSummary step = engine.StepTick(in snapshot, frameId: frameId, observerAnalyticsRequested: (tick % 15_000) == 0);

            totalProposals += step.ProposalsEmitted;
            totalEvents += step.CriticalEventsDrained;
            totalDirectives += step.DirectivesEvaluated;
            totalHtnNodes += step.HtnNodesExpanded;

            ReadOnlySpan<ProposedCommand> proposals = engine.LastStepProposals;
            for (int p = 0; p < proposals.Length; p++)
            {
                ref readonly ProposedCommand cmd = ref proposals[p];
                digest = MixFnv1a(digest, (ulong)tick);
                digest = MixFnv1a(digest, (ulong)cmd.Kind);
                digest = MixFnv1a(digest, (ulong)cmd.SourceDirective);
                digest = MixFnv1a(digest, (ulong)cmd.WorkFocus);

                // Apply bounded synthetic world feedback after mandatory execution-boundary consumption check
                ApplySyntheticWorldEffect(
                    engine,
                    in cmd,
                    in snapshot,
                    tick,
                    roster,
                    ref nutritionDays,
                    ref meals,
                    ref rawFood,
                    ref beds,
                    ref materials,
                    ref fires,
                    ref threat,
                    ref defense);
            }

            digest = MixFnv1a(digest, (ulong)step.LastOutcome);

            if (engine.DecisionLedger.Count > maxDecisionCount)
            {
                maxDecisionCount = engine.DecisionLedger.Count;
            }

            if (engine.MilestoneLedger.Count > maxMilestoneCount)
            {
                maxMilestoneCount = engine.MilestoneLedger.Count;
            }

            if (engine.BackoffTable.Count > maxBackoffCount)
            {
                maxBackoffCount = engine.BackoffTable.Count;
            }
        }

        return new SyntheticRunOutcome(
            TotalTicksSimulated: totalTicks,
            TotalProposalsEmitted: totalProposals,
            TotalEventsDrained: totalEvents,
            TotalDirectivesEvaluated: totalDirectives,
            TotalHtnNodesExpanded: totalHtnNodes,
            TotalCursorEntitiesScanned: totalCursorScanned,
            MaxDecisionBufferCount: maxDecisionCount,
            MaxMilestoneBufferCount: maxMilestoneCount,
            MaxBackoffTableCount: maxBackoffCount,
            MaxEventQueueCount: maxQueueCount,
            DeterministicDigestHash: digest);
    }

    private static void ApplySyntheticWorldEffect(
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
            return;
        }

        PreconditionValidationStatus validation = engine.TryConsumeProposalForExecution(in cmd, in snapshot);
        if (validation != PreconditionValidationStatus.ValidForExecution)
        {
            engine.RecordCommandFeedback(new ActionExecutionFeedback(
                cmd.Id,
                cmd.Signature,
                ActionFeedbackOutcome.FailedStalePrecondition,
                tick));
            return;
        }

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

    private static uint NextXorShift32(uint x)
    {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        return x;
    }

    private static ulong MixFnv1a(ulong hash, ulong value)
    {
        hash ^= value;
        hash *= 1099511628211UL;
        return hash;
    }
}
