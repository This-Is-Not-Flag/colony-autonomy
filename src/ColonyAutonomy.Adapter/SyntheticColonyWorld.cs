using System;
using System.Collections.Generic;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Adapter;

/// <summary>Serializable snapshot of a <see cref="SyntheticColonyWorld"/> for deterministic save/load and older-save rollback tests.</summary>
public sealed record SyntheticWorldSaveSlot(
    WorldId WorldId,
    MapId MapId,
    long GameTick,
    ulong GenerationValue,
    ColonyCapabilityFlags Capabilities,
    PawnObservationSample[] Roster,
    int CookedMeals,
    float RawFoodNutrition,
    int MedicineUnits,
    int BuildingMaterials,
    int EnclosedBeds,
    int PendingBedBlueprints,
    int FunctionalCookingStations,
    int ActiveMealBills,
    float GrowingZoneTiles,
    float NetPowerWatts,
    int ActiveIndoorFires,
    float HostileThreatRatio,
    float PerimeterDefenseReadiness,
    bool CiviliansShelteredInSafeArea,
    bool DefensiveReadinessDrafted,
    WorkFocusTarget ActiveWorkFocus,
    int ThermalStatus,
    float RealizedToTargetTpsRatio,
    Dictionary<string, string> ModPersistenceMap);

/// <summary>
/// Deterministic, legitimate-gameplay-only synthetic RimWorld 1.7 colony simulator supporting 3..100+ pawns,
/// incremental cursor observation, crisis injection, work-driven resource production &amp; construction
/// (never spawning free resources or instant completions), Port17 FrameRate bridge state, and full
/// save/load + older-save rollback slots.
/// </summary>
public sealed class SyntheticColonyWorld : IGameWorldReader, IMainThreadActionSink, IPort17RuntimeBridge, ISaveStatePersistenceBridge
{
    private readonly IncrementalColonistObserver _observer = new();
    private readonly Dictionary<string, string> _modPersistence = new(StringComparer.Ordinal);
    private PawnObservationSample[] _roster;

    private WorldId _worldId;
    private MapId _mapId;
    private long _gameTick;
    private ulong _generationValue;
    private ColonyCapabilityFlags _capabilities;

    public WorldId WorldId => _worldId;
    public MapId MapId => _mapId;
    public long GameTick => _gameTick;
    public int ColonistCount => _roster.Length;
    public ColonyCapabilityFlags Capabilities
    {
        get => _capabilities;
        set => _capabilities = value;
    }

    public int CookedMeals { get; set; }
    public float RawFoodNutrition { get; set; }
    public int MedicineUnits { get; set; }
    public int BuildingMaterials { get; set; }
    public int EnclosedBeds { get; set; }
    public int PendingBedBlueprints { get; private set; }
    public int FunctionalCookingStations { get; set; }
    public int ActiveMealBills { get; set; }
    public float GrowingZoneTiles { get; set; }
    public float NetPowerWatts { get; set; }

    public int ActiveIndoorFires { get; set; }
    public float HostileThreatRatio { get; set; }
    public float PerimeterDefenseReadiness { get; set; }
    public bool CiviliansShelteredInSafeArea { get; private set; }
    public bool DefensiveReadinessDrafted { get; private set; }
    public WorkFocusTarget ActiveWorkFocus { get; private set; }

    // Port17 bridge state
    public bool IsPort17RuntimePresent { get; set; } = true;
    public int CurrentTargetFpsCap { get; private set; } = 60;
    public Port17ScheduleMode CurrentScheduleMode { get; private set; } = Port17ScheduleMode.Default;
    public int CurrentThermalStatus { get; set; }
    public float RealizedToTargetTpsRatio { get; set; } = 1.0f;

    public int TotalAcceptedActions { get; private set; }
    public int TotalRejectedActions { get; private set; }
    public int TotalFiresExtinguished { get; private set; }
    public int TotalBleedingPawnsTended { get; private set; }
    public int TotalBedsBuilt { get; private set; }

    private int _cookWorkProgressTicks;
    private int _growWorkProgressTicks;
    private int _gatherWorkProgressTicks;
    private int _constructWorkProgressTicks;
    private int _fireWorkProgressTicks;
    private int _doctorWorkProgressTicks;
    private int _consumptionAccumulatorTicks;

    public SyntheticColonyWorld(
        int colonistCount,
        int seed = 20261225,
        WorldId? worldId = null,
        MapId? mapId = null,
        ColonyCapabilityFlags capabilities = ColonyCapabilityFlags.BaseSurvivalDefault | ColonyCapabilityFlags.ResearchSelection | ColonyCapabilityFlags.Trading | ColonyCapabilityFlags.Diplomacy)
    {
        if (colonistCount < 1 || colonistCount > 250)
        {
            throw new ArgumentOutOfRangeException(nameof(colonistCount), "SyntheticColonyWorld supports 1..250 colonists.");
        }

        _worldId = worldId ?? new WorldId(71001UL);
        _mapId = mapId ?? new MapId(1U);
        _capabilities = capabilities;
        _roster = BuildDeterministicRoster(colonistCount, seed);

        CookedMeals = Math.Max(4, colonistCount * 2);
        RawFoodNutrition = colonistCount * 3.0f;
        MedicineUnits = Math.Max(6, colonistCount);
        BuildingMaterials = Math.Max(40, colonistCount * 15);
        EnclosedBeds = colonistCount;
        FunctionalCookingStations = Math.Max(1, (colonistCount + 14) / 15);
        ActiveMealBills = 1;
        GrowingZoneTiles = colonistCount * 10.0f;
        NetPowerWatts = 600.0f;
        PerimeterDefenseReadiness = 0.65f;
    }

    public void InjectBleedingColonists(int count)
    {
        int remaining = Math.Min(count, _roster.Length);
        for (int i = 0; i < remaining; i++)
        {
            _roster[i] = _roster[i] with { IsBleedingCritically = true, NeedsMedicalTending = true };
        }
    }

    public int CountBleedingColonists()
    {
        int count = 0;
        for (int i = 0; i < _roster.Length; i++)
        {
            if (_roster[i].IsLivingColonist && _roster[i].IsBleedingCritically)
            {
                count++;
            }
        }

        return count;
    }

    public void PrimeObserverFullCycle(int maxEntitiesPerSlice = 16)
    {
        int slices = IncrementalColonistObserver.ComputeSlicesForFullCycle(_roster.Length, maxEntitiesPerSlice);
        for (int i = 0; i < slices; i++)
        {
            _observer.ScanSlice(_roster, maxEntitiesPerSlice, _gameTick, RealizedToTargetTpsRatio);
        }
    }

    /// <summary>
    /// Advances synthetic colony simulation by <paramref name="ticks"/> using strictly legitimate mechanics:
    /// food drains over time; work priorities, bills, and placed blueprints gradually yield meals, materials,
    /// built beds, tended wounds, and extinguished fires — zero instant cheats.
    /// </summary>
    public void AdvanceSimulationTick(int ticks = 1)
    {
        if (ticks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ticks));
        }

        for (int step = 0; step < ticks; step++)
        {
            _gameTick++;

            // 1. Legitimate food consumption (1 meal per colonist every 300 ticks in accelerated synthetic timescale)
            _consumptionAccumulatorTicks++;
            if (_consumptionAccumulatorTicks >= 300)
            {
                _consumptionAccumulatorTicks = 0;
                int neededMeals = Math.Max(1, (_roster.Length + 2) / 3);
                if (CookedMeals >= neededMeals)
                {
                    CookedMeals -= neededMeals;
                }
                else
                {
                    int deficit = neededMeals - CookedMeals;
                    CookedMeals = 0;
                    RawFoodNutrition = Math.Max(0.0f, RawFoodNutrition - (deficit * 0.9f));
                }
            }

            // 2. Legitimate agriculture harvest proportional to growing tiles & grower focus
            int growRate = ActiveWorkFocus == WorkFocusTarget.Growing ? 3 : 1;
            _growWorkProgressTicks += growRate;
            if (_growWorkProgressTicks >= 150 && GrowingZoneTiles > 0.0f)
            {
                _growWorkProgressTicks = 0;
                RawFoodNutrition += Math.Max(1.0f, GrowingZoneTiles * 0.08f);
            }

            // 3. Legitimate meal cooking when active meal bills and raw food exist
            if (ActiveMealBills > 0 && FunctionalCookingStations > 0 && RawFoodNutrition >= 0.5f)
            {
                int cookRate = ActiveWorkFocus == WorkFocusTarget.Cooking ? 4 : 2;
                _cookWorkProgressTicks += cookRate;
                if (_cookWorkProgressTicks >= 120)
                {
                    _cookWorkProgressTicks = 0;
                    int mealsToCook = Math.Min(Math.Max(2, _roster.Length / 2), (int)(RawFoodNutrition / 0.5f));
                    if (mealsToCook > 0)
                    {
                        RawFoodNutrition = Math.Max(0.0f, RawFoodNutrition - (mealsToCook * 0.5f));
                        CookedMeals += mealsToCook;
                    }
                }
            }

            // 4. Legitimate material gathering when focused on MaterialGathering
            if (ActiveWorkFocus == WorkFocusTarget.MaterialGathering)
            {
                _gatherWorkProgressTicks += 3;
                if (_gatherWorkProgressTicks >= 150)
                {
                    _gatherWorkProgressTicks = 0;
                    BuildingMaterials += Math.Max(20, _roster.Length * 5);
                }
            }

            // 5. Legitimate blueprint construction completion over time (consumes zero extra materials beyond blueprint reservation)
            if (PendingBedBlueprints > 0)
            {
                int buildRate = ActiveWorkFocus == WorkFocusTarget.Construction ? 4 : 2;
                _constructWorkProgressTicks += buildRate;
                if (_constructWorkProgressTicks >= 160)
                {
                    _constructWorkProgressTicks = 0;
                    PendingBedBlueprints--;
                    EnclosedBeds++;
                    TotalBedsBuilt++;
                }
            }

            // 6. Legitimate firefighting work
            if (ActiveIndoorFires > 0 && ActiveWorkFocus == WorkFocusTarget.Firefighting)
            {
                _fireWorkProgressTicks += 4;
                if (_fireWorkProgressTicks >= 60)
                {
                    _fireWorkProgressTicks = 0;
                    ActiveIndoorFires--;
                    TotalFiresExtinguished++;
                }
            }

            // 7. Legitimate medical tending work
            if (ActiveWorkFocus == WorkFocusTarget.Doctoring && CountBleedingColonists() > 0)
            {
                _doctorWorkProgressTicks += 4;
                if (_doctorWorkProgressTicks >= 60)
                {
                    _doctorWorkProgressTicks = 0;
                    for (int i = 0; i < _roster.Length; i++)
                    {
                        if (_roster[i].IsBleedingCritically)
                        {
                            _roster[i] = _roster[i] with { IsBleedingCritically = false, NeedsMedicalTending = false };
                            if (MedicineUnits > 0)
                            {
                                MedicineUnits--;
                            }

                            TotalBleedingPawnsTended++;
                            break;
                        }
                    }
                }
            }

            // 8. Defensive readiness reduces active hostile threat over time
            if (HostileThreatRatio > 0.0f && DefensiveReadinessDrafted)
            {
                HostileThreatRatio = Math.Max(0.0f, HostileThreatRatio - 0.01f);
                if (HostileThreatRatio <= 0.01f)
                {
                    HostileThreatRatio = 0.0f;
                    DefensiveReadinessDrafted = false;
                    CiviliansShelteredInSafeArea = false;
                }
            }
        }
    }

    public ColonyStateSnapshot CaptureSnapshotSlice(int maxEntitiesToScan)
    {
        int scanned = _observer.ScanSlice(_roster, maxEntitiesToScan, _gameTick, RealizedToTargetTpsRatio);
        if (!_observer.HasCompletedAtLeastOneCycle)
        {
            PrimeObserverFullCycle(maxEntitiesToScan);
        }

        _generationValue = checked(_generationValue + 1UL);
        float totalNutrition = (CookedMeals * 0.9f) + RawFoodNutrition;
        float nutritionDays = _roster.Length > 0 ? totalNutrition / (_roster.Length * 1.6f) : 0.0f;

        var header = new SnapshotHeader(
            _worldId,
            _mapId,
            new SnapshotGeneration(_generationValue),
            _gameTick,
            MaxMetricStalenessTicks: 2_500L);

        var resources = new ResourceMetrics(
            ObservedValue.Known(nutritionDays, _gameTick),
            ObservedValue.Known(CookedMeals, _gameTick),
            ObservedValue.Known(RawFoodNutrition, _gameTick),
            ObservedValue.Known(MedicineUnits, _gameTick),
            ObservedValue.Known(BuildingMaterials, _gameTick));

        float tilesPerColonist = _roster.Length > 0 ? GrowingZoneTiles / _roster.Length : 0.0f;
        var infra = new InfrastructureMetrics(
            ObservedValue.Known(EnclosedBeds + PendingBedBlueprints, _gameTick),
            ObservedValue.Known(FunctionalCookingStations, _gameTick),
            ObservedValue.Known(ActiveMealBills, _gameTick),
            ObservedValue.Known(tilesPerColonist, _gameTick),
            ObservedValue.Known(NetPowerWatts, _gameTick));

        (PopulationMetrics publishedPop, ObservedValue<int> obsBleeding, ObservedValue<int> obsInjured) =
            _observer.GetPublishedMetrics(_gameTick);

        var safety = new MedicalAndSafetyMetrics(
            obsBleeding,
            obsInjured,
            ObservedValue.Known(ActiveIndoorFires, _gameTick),
            ObservedValue.Known(HostileThreatRatio, _gameTick),
            ObservedValue.Known(PerimeterDefenseReadiness, _gameTick));

        return new ColonyStateSnapshot(
            header,
            _capabilities,
            publishedPop,
            resources,
            infra,
            safety,
            scanned);
    }

    public ActionFeedbackOutcome ExecuteLegitimateAction(
        in ProposedCommand proposal,
        in ColonyStateSnapshot liveSnapshot,
        in ExecutionLeaseToken lease)
    {
        if (!lease.IsValid || !liveSnapshot.HasCapabilities(proposal.RequiredCapabilities))
        {
            TotalRejectedActions++;
            return ActionFeedbackOutcome.FailedCapabilityUnavailable;
        }

        switch (proposal.Kind)
        {
            case CommandKind.AdjustWorkPriorityFocus:
                ActiveWorkFocus = proposal.WorkFocus;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.EnsureMealProductionBill:
                if (FunctionalCookingStations <= 0)
                {
                    TotalRejectedActions++;
                    return ActionFeedbackOutcome.FailedNoValidPlacement;
                }

                ActiveMealBills = Math.Max(ActiveMealBills, Math.Max(1, proposal.TargetQuantity > 0 ? 2 : 1));
                ActiveWorkFocus = WorkFocusTarget.Cooking;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.ExpandAgricultureTarget:
                GrowingZoneTiles += Math.Max(16.0f, _roster.Length * 6.0f);
                ActiveWorkFocus = WorkFocusTarget.Growing;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.BuildBasicShelterBeds:
                const int BedMaterialCost = 45;
                if (BuildingMaterials < BedMaterialCost)
                {
                    TotalRejectedActions++;
                    return ActionFeedbackOutcome.FailedMissingResources;
                }

                BuildingMaterials -= BedMaterialCost;
                PendingBedBlueprints++;
                ActiveWorkFocus = WorkFocusTarget.Construction;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.PrioritizeMedicalTending:
                ActiveWorkFocus = WorkFocusTarget.Doctoring;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.ExtinguishCriticalFire:
                ActiveWorkFocus = WorkFocusTarget.Firefighting;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.RouteCiviliansToSafeArea:
                CiviliansShelteredInSafeArea = true;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.DraftDefensiveReadiness:
                DefensiveReadinessDrafted = true;
                PerimeterDefenseReadiness = Math.Min(1.0f, PerimeterDefenseReadiness + 0.15f);
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.BuildDefensivePerimeter:
                const int TurretOrBarricadeCost = 50;
                if (BuildingMaterials < TurretOrBarricadeCost)
                {
                    TotalRejectedActions++;
                    return ActionFeedbackOutcome.FailedMissingResources;
                }

                BuildingMaterials -= TurretOrBarricadeCost;
                PerimeterDefenseReadiness = Math.Min(1.0f, PerimeterDefenseReadiness + 0.20f);
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.HoldSteadyRecovery:
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            default:
                TotalRejectedActions++;
                return ActionFeedbackOutcome.FailedRejectedByEngine;
        }
    }

    public bool TryApplyFrameRatePolicy(int targetFpsCap, Port17ScheduleMode scheduleMode)
    {
        if (!IsPort17RuntimePresent)
        {
            return false;
        }

        if (targetFpsCap is not (30 or 60 or 90 or 120))
        {
            return false;
        }

        CurrentTargetFpsCap = targetFpsCap;
        CurrentScheduleMode = scheduleMode;
        return true;
    }

    public void WriteSerializedState(string key, string utf8Payload)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Persistence key cannot be empty.", nameof(key));
        }

        _modPersistence[key] = utf8Payload;
    }

    public bool TryReadSerializedState(string key, out string utf8Payload)
    {
        if (_modPersistence.TryGetValue(key, out string? found) && found is not null)
        {
            utf8Payload = found;
            return true;
        }

        utf8Payload = string.Empty;
        return false;
    }

    public void ClearSerializedState(string key) => _modPersistence.Remove(key);

    public SyntheticWorldSaveSlot CaptureWorldSaveSlot() =>
        new(
            WorldId: _worldId,
            MapId: _mapId,
            GameTick: _gameTick,
            GenerationValue: _generationValue,
            Capabilities: _capabilities,
            Roster: (PawnObservationSample[])_roster.Clone(),
            CookedMeals: CookedMeals,
            RawFoodNutrition: RawFoodNutrition,
            MedicineUnits: MedicineUnits,
            BuildingMaterials: BuildingMaterials,
            EnclosedBeds: EnclosedBeds,
            PendingBedBlueprints: PendingBedBlueprints,
            FunctionalCookingStations: FunctionalCookingStations,
            ActiveMealBills: ActiveMealBills,
            GrowingZoneTiles: GrowingZoneTiles,
            NetPowerWatts: NetPowerWatts,
            ActiveIndoorFires: ActiveIndoorFires,
            HostileThreatRatio: HostileThreatRatio,
            PerimeterDefenseReadiness: PerimeterDefenseReadiness,
            CiviliansShelteredInSafeArea: CiviliansShelteredInSafeArea,
            DefensiveReadinessDrafted: DefensiveReadinessDrafted,
            ActiveWorkFocus: ActiveWorkFocus,
            ThermalStatus: CurrentThermalStatus,
            RealizedToTargetTpsRatio: RealizedToTargetTpsRatio,
            ModPersistenceMap: new Dictionary<string, string>(_modPersistence, StringComparer.Ordinal));

    public void RestoreWorldSaveSlot(SyntheticWorldSaveSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        _worldId = slot.WorldId;
        _mapId = slot.MapId;
        _gameTick = slot.GameTick;
        _generationValue = slot.GenerationValue;
        _capabilities = slot.Capabilities;
        _roster = (PawnObservationSample[])slot.Roster.Clone();
        CookedMeals = slot.CookedMeals;
        RawFoodNutrition = slot.RawFoodNutrition;
        MedicineUnits = slot.MedicineUnits;
        BuildingMaterials = slot.BuildingMaterials;
        EnclosedBeds = slot.EnclosedBeds;
        PendingBedBlueprints = slot.PendingBedBlueprints;
        FunctionalCookingStations = slot.FunctionalCookingStations;
        ActiveMealBills = slot.ActiveMealBills;
        GrowingZoneTiles = slot.GrowingZoneTiles;
        NetPowerWatts = slot.NetPowerWatts;
        ActiveIndoorFires = slot.ActiveIndoorFires;
        HostileThreatRatio = slot.HostileThreatRatio;
        PerimeterDefenseReadiness = slot.PerimeterDefenseReadiness;
        CiviliansShelteredInSafeArea = slot.CiviliansShelteredInSafeArea;
        DefensiveReadinessDrafted = slot.DefensiveReadinessDrafted;
        ActiveWorkFocus = slot.ActiveWorkFocus;
        CurrentThermalStatus = slot.ThermalStatus;
        RealizedToTargetTpsRatio = slot.RealizedToTargetTpsRatio;
        _modPersistence.Clear();
        foreach (KeyValuePair<string, string> kv in slot.ModPersistenceMap)
        {
            _modPersistence[kv.Key] = kv.Value;
        }

        PrimeObserverFullCycle();
    }

    private static PawnObservationSample[] BuildDeterministicRoster(int count, int seed)
    {
        var rng = new Random(seed);
        var roster = new PawnObservationSample[count];
        for (int i = 0; i < count; i++)
        {
            roster[i] = new PawnObservationSample(
                PawnId: 1000 + i,
                IsLivingColonist: true,
                IsBleedingCritically: false,
                NeedsMedicalTending: false,
                CanDoctor: i == 0 || rng.NextDouble() < 0.35,
                CanCook: i == 0 || i == 1 || rng.NextDouble() < 0.40,
                CanConstruct: i == 0 || rng.NextDouble() < 0.55,
                CanGrow: i == 0 || rng.NextDouble() < 0.50,
                CanFight: rng.NextDouble() < 0.80,
                MoodNormalized: 0.65f + (float)(rng.NextDouble() * 0.20));
        }

        return roster;
    }
}
