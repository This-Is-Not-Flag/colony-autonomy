using System;
using ColonyAutonomy.Core.Primitives;

namespace ColonyAutonomy.Core.State;

/// <summary>Runtime subsystem and expansion capabilities exposed by the host game adapter.</summary>
[Flags]
public enum ColonyCapabilityFlags : ulong
{
    None = 0UL,
    WorkPriorities = 1UL << 0,
    Schedules = 1UL << 1,
    AllowedAreas = 1UL << 2,
    ProductionBills = 1UL << 3,
    AgricultureZones = 1UL << 4,
    ConstructionBlueprints = 1UL << 5,
    MedicalTending = 1UL << 6,
    BasicDefense = 1UL << 7,
    MaterialGathering = 1UL << 8,
    ResearchSelection = 1UL << 9,
    Trading = 1UL << 10,
    Diplomacy = 1UL << 11,
    Expeditions = 1UL << 12,
    Relocation = 1UL << 13,
    GeneticModification = 1UL << 14,
    IdeologyActions = 1UL << 15,
    EndgameTriggers = 1UL << 16,

    DlcRoyalty = 1UL << 24,
    DlcIdeology = 1UL << 25,
    DlcBiotech = 1UL << 26,
    DlcAnomaly = 1UL << 27,
    DlcOdyssey = 1UL << 28,

    BaseSurvivalDefault =
        WorkPriorities |
        Schedules |
        AllowedAreas |
        ProductionBills |
        AgricultureZones |
        ConstructionBlueprints |
        MedicalTending |
        BasicDefense |
        MaterialGathering,

    AllKnownCapabilities =
        BaseSurvivalDefault |
        ResearchSelection |
        Trading |
        Diplomacy |
        Expeditions |
        Relocation |
        GeneticModification |
        IdeologyActions |
        EndgameTriggers |
        DlcRoyalty |
        DlcIdeology |
        DlcBiotech |
        DlcAnomaly |
        DlcOdyssey,
}

public readonly record struct SnapshotHeader(
    WorldId WorldId,
    MapId MapId,
    SnapshotGeneration Generation,
    long GameTick,
    long MaxMetricStalenessTicks);

public readonly record struct PopulationMetrics(
    ObservedValue<int> LivingColonists,
    ObservedValue<int> CapableDoctors,
    ObservedValue<int> CapableCooks,
    ObservedValue<int> CapableBuilders,
    ObservedValue<int> CapableGrowers,
    ObservedValue<int> CapableFighters,
    ObservedValue<float> MedianMoodNormalized,
    ObservedValue<float> RealizedToTargetTpsRatio);

public readonly record struct ResourceMetrics(
    ObservedValue<float> NutritionDaysRemaining,
    ObservedValue<int> CookedMealsAvailable,
    ObservedValue<float> RawFoodNutritionAvailable,
    ObservedValue<int> MedicineUnitsAvailable,
    ObservedValue<int> BuildingMaterialsAvailable);

public readonly record struct InfrastructureMetrics(
    ObservedValue<int> EnclosedBedsCount,
    ObservedValue<int> FunctionalCookingStations,
    ObservedValue<int> ActiveMealBillsCount,
    ObservedValue<float> GrowingZoneTilesPerColonist,
    ObservedValue<float> NetPowerWatts);

public readonly record struct MedicalAndSafetyMetrics(
    ObservedValue<int> LifeThreateningBleedingCount,
    ObservedValue<int> UntreatedInjuredCount,
    ObservedValue<int> ActiveIndoorFiresCount,
    ObservedValue<float> ActiveHostileThreatRatio,
    ObservedValue<float> PerimeterDefenseReadiness);

/// <summary>
/// Immutable colony-level state snapshot consumed by <see cref="ColonyAutonomy.Core"/>.
/// Holds zero mutable references to game objects and treats missing measurements as <see cref="MetricState.Unknown"/>.
/// </summary>
public readonly record struct ColonyStateSnapshot(
    SnapshotHeader Header,
    ColonyCapabilityFlags Capabilities,
    PopulationMetrics Population,
    ResourceMetrics Resources,
    InfrastructureMetrics Infrastructure,
    MedicalAndSafetyMetrics Safety,
    int LastCursorEntitiesScanned)
{
    public bool HasValidCapabilityMask =>
        (Capabilities & ~ColonyCapabilityFlags.AllKnownCapabilities) == 0UL;

    public bool HasValidIdentity =>
        Header.WorldId.IsValid &&
        Header.MapId.IsValid &&
        Header.Generation.IsValid &&
        Header.GameTick >= 0 &&
        Header.MaxMetricStalenessTicks >= 0 &&
        HasValidCapabilityMask;

    public bool HasCapabilities(ColonyCapabilityFlags required) =>
        HasValidCapabilityMask &&
        (required & ~ColonyCapabilityFlags.AllKnownCapabilities) == 0UL &&
        (Capabilities & required) == required;
}

/// <summary>Compact value summary of a single colonist for cursor-chunked incremental observation.</summary>
public readonly record struct PawnObservationSample(
    int PawnId,
    bool IsLivingColonist,
    bool IsBleedingCritically,
    bool NeedsMedicalTending,
    bool CanDoctor,
    bool CanCook,
    bool CanConstruct,
    bool CanGrow,
    bool CanFight,
    float MoodNormalized);

/// <summary>
/// Bounded cursor-based incremental snapshot builder verifying that large populations (50..200 pawns)
/// can be observed in fixed-size slices (<c>MaxEntitiesScannedPerSlice</c>) without full-colony per-tick scans.
/// Full-roster cycle refresh work scales linearly with population (<c>ceil(N / maxEntitiesPerSlice)</c> slices),
/// while individual slice work is strictly bounded by <c>maxEntitiesPerSlice</c>.
/// </summary>
public sealed class IncrementalColonistObserver
{
    private int _cursorIndex;
    private int _accLiving;
    private int _accBleeding;
    private int _accInjured;
    private int _accDoctors;
    private int _accCooks;
    private int _accBuilders;
    private int _accGrowers;
    private int _accFighters;
    private float _accMoodSum;
    private int _cycleTotalScanned;
    private long _totalEntitiesScanned;

    private bool _hasCompletedCycle;
    private PopulationMetrics _latestPopulation;
    private int _latestBleeding;
    private int _latestInjured;

    public int CurrentCursorIndex => _cursorIndex;
    public bool HasCompletedAtLeastOneCycle => _hasCompletedCycle;
    public long TotalEntitiesScanned => _totalEntitiesScanned;

    public static int ComputeSlicesForFullCycle(int populationCount, int maxEntitiesPerSlice)
    {
        if (populationCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(populationCount));
        }

        if (maxEntitiesPerSlice <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntitiesPerSlice));
        }

        return populationCount == 0 ? 1 : ((populationCount + maxEntitiesPerSlice - 1) / maxEntitiesPerSlice);
    }

    public int ScanSlice(
        ReadOnlySpan<PawnObservationSample> roster,
        int maxEntitiesPerSlice,
        long currentTick,
        float realizedToTargetTpsRatio = 1.0f)
    {
        if (maxEntitiesPerSlice <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntitiesPerSlice), "Slice scan cap must be >= 1.");
        }

        if (roster.IsEmpty)
        {
            ResetAccumulators();
            _latestPopulation = new PopulationMetrics(
                ObservedValue.Known(0, currentTick),
                ObservedValue.Known(0, currentTick),
                ObservedValue.Known(0, currentTick),
                ObservedValue.Known(0, currentTick),
                ObservedValue.Known(0, currentTick),
                ObservedValue.Known(0, currentTick),
                ObservedValue.Known(1.0f, currentTick),
                ObservedValue.Known(Math.Clamp(realizedToTargetTpsRatio, 0.0f, 2.0f), currentTick));
            _latestBleeding = 0;
            _latestInjured = 0;
            _hasCompletedCycle = true;
            return 0;
        }

        if (_cursorIndex >= roster.Length)
        {
            ResetAccumulators();
        }

        int remaining = roster.Length - _cursorIndex;
        int toScan = remaining < maxEntitiesPerSlice ? remaining : maxEntitiesPerSlice;
        int end = _cursorIndex + toScan;

        for (int i = _cursorIndex; i < end; i++)
        {
            ref readonly PawnObservationSample p = ref roster[i];
            if (!p.IsLivingColonist)
            {
                continue;
            }

            _accLiving++;
            if (p.IsBleedingCritically)
            {
                _accBleeding++;
            }

            if (p.NeedsMedicalTending || p.IsBleedingCritically)
            {
                _accInjured++;
            }

            if (p.CanDoctor)
            {
                _accDoctors++;
            }

            if (p.CanCook)
            {
                _accCooks++;
            }

            if (p.CanConstruct)
            {
                _accBuilders++;
            }

            if (p.CanGrow)
            {
                _accGrowers++;
            }

            if (p.CanFight)
            {
                _accFighters++;
            }

            float clampedMood = float.IsFinite(p.MoodNormalized) ? Math.Clamp(p.MoodNormalized, 0.0f, 1.0f) : 0.5f;
            _accMoodSum += clampedMood;
        }

        _cursorIndex = end;
        _cycleTotalScanned += toScan;
        _totalEntitiesScanned += toScan;

        if (_cursorIndex >= roster.Length)
        {
            float meanMood = _accLiving > 0 ? (_accMoodSum / _accLiving) : 1.0f;
            float clampedTpsRatio = float.IsFinite(realizedToTargetTpsRatio)
                ? Math.Clamp(realizedToTargetTpsRatio, 0.0f, 2.0f)
                : 1.0f;
            _latestPopulation = new PopulationMetrics(
                ObservedValue.Known(_accLiving, currentTick),
                ObservedValue.Known(_accDoctors, currentTick),
                ObservedValue.Known(_accCooks, currentTick),
                ObservedValue.Known(_accBuilders, currentTick),
                ObservedValue.Known(_accGrowers, currentTick),
                ObservedValue.Known(_accFighters, currentTick),
                ObservedValue.Known(meanMood, currentTick),
                ObservedValue.Known(clampedTpsRatio, currentTick));
            _latestBleeding = _accBleeding;
            _latestInjured = _accInjured;
            _hasCompletedCycle = true;
            ResetAccumulators();
        }

        return toScan;
    }

    public (PopulationMetrics Population, ObservedValue<int> BleedingCount, ObservedValue<int> InjuredCount) GetPublishedMetrics(long fallbackObservedTick)
    {
        if (!_hasCompletedCycle)
        {
            return (default, ObservedValue.Unknown<int>(), ObservedValue.Unknown<int>());
        }

        long observedTick = _latestPopulation.LivingColonists.ObservedAtTick;
        if (observedTick < 0)
        {
            observedTick = fallbackObservedTick;
        }

        return (
            _latestPopulation,
            ObservedValue.Known(_latestBleeding, observedTick),
            ObservedValue.Known(_latestInjured, observedTick));
    }

    public void Reset()
    {
        ResetAccumulators();
        _totalEntitiesScanned = 0;
        _hasCompletedCycle = false;
        _latestPopulation = default;
        _latestBleeding = 0;
        _latestInjured = 0;
    }

    private void ResetAccumulators()
    {
        _cursorIndex = 0;
        _accLiving = 0;
        _accBleeding = 0;
        _accInjured = 0;
        _accDoctors = 0;
        _accCooks = 0;
        _accBuilders = 0;
        _accGrowers = 0;
        _accFighters = 0;
        _accMoodSum = 0.0f;
        _cycleTotalScanned = 0;
    }
}
