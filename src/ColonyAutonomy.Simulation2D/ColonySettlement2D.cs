using System;
using System.Collections.Generic;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Simulation2D;

/// <summary>
/// Original clean-room 2D settlement simulation implementing Colony Autonomy's real
/// <see cref="IGameWorldReader"/>, <see cref="IMainThreadActionSink"/>, <see cref="IPort17RuntimeBridge"/>,
/// and <see cref="ISaveStatePersistenceBridge"/> ports with obstacle-aware bounded A* pathfinding,
/// conserved discrete-portion inventory accounting, typed job reservations, and honest mortality.
/// </summary>
public sealed partial class ColonySettlement2D : IGameWorldReader, IMainThreadActionSink, IPort17RuntimeBridge, ISaveStatePersistenceBridge
{
    public const int DefaultWidth = SimulationCatalog.DefaultMapWidth;
    public const int DefaultHeight = SimulationCatalog.DefaultMapHeight;
    public const int ShelterCabinMaterialCost = 40;
    public const int WatchtowerMaterialCost = 45;
    public const int MaxActiveFires = 8;
    public const int MaxActiveRaiders = 6;
    public const int FloatingCueCapacity = 24;

    private readonly IncrementalColonistObserver _observer = new();
    private readonly Dictionary<string, string> _modPersistence = new(StringComparer.Ordinal);
    private readonly List<Inhabitant2D> _inhabitants = new(64);
    private readonly List<Structure2D> _structures = new(128);
    private readonly List<ResourceNode2D> _resourceNodes = new(96);
    private readonly List<FireHazard2D> _fires = new(MaxActiveFires);
    private readonly List<Raider2D> _raiders = new(MaxActiveRaiders);
    private readonly FloatingCue2D[] _floatingCues = new FloatingCue2D[FloatingCueCapacity];
    private readonly ColonyChronicle _chronicle = new();
    private readonly WorldNavigation2D _navigation = new();
    private readonly InventoryLedger _ledger = new();
    private readonly JobCoordinator2D _jobs = new();
    private readonly List<GridTile> _pathScratch = new(WorldNavigation2D.MaxPathWaypoints);
    private readonly List<JobCandidate> _jobCandidatesScratch = new(SimulationCatalog.MaxJobCandidatesPerEval);
    private int _routineAStarBudgetRemaining;

    private bool _foodUrgencyActive;
    private bool _foodShortageActive;

    private byte[] _terrain = new byte[DefaultWidth * DefaultHeight];
    private PawnObservationSample[] _rosterScratch = [];
    private int _cueCursor;
    private int _nextEntityId = 1;
    private uint _rngState = 0x5EED1234U;

    private WorldId _worldId;
    private MapId _mapId;
    private long _gameTick;
    private ulong _generationValue;
    private ColonyCapabilityFlags _capabilities;

    public int MapWidth { get; private set; } = DefaultWidth;
    public int MapHeight { get; private set; } = DefaultHeight;
    public int Seed { get; private set; }
    public SettlementPreset Preset { get; private set; }
    public int TerrainLayoutVersion { get; private set; }
    public ColonyChronicle Chronicle => _chronicle;
    public WorldNavigation2D Navigation => _navigation;
    public InventoryLedger Ledger => _ledger;
    public JobCoordinator2D Jobs => _jobs;
    public StartReachabilityReport LastStartReachability { get; private set; }

    public WorldId WorldId => _worldId;
    public MapId MapId => _mapId;
    public long GameTick => _gameTick;
    public int ColonistCount => _inhabitants.Count;
    public int LivingColonistCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _inhabitants.Count; i++)
            {
                if (_inhabitants[i].IsLiving)
                {
                    count++;
                }
            }

            return count;
        }
    }

    // Settlement geometry anchors (adapt automatically between 48x40 new worlds and 32x24 legacy saves)
    public float SettlementCenterX => MapWidth <= 36 ? 15.0f : (MapWidth * 0.46f);
    public float SettlementCenterY => MapHeight <= 28 ? 11.5f : (MapHeight * 0.48f);

    public int GetCreekCenterTileX(int y)
    {
        if (MapWidth <= 36)
        {
            return 27 + (int)MathF.Round(MathF.Sin(y * 0.35f) * 1.4f);
        }

        float seedPhase = ((Seed & 31) * 0.14f);
        int baseX = MapWidth - 10;
        return Math.Clamp(baseX + (int)MathF.Round(MathF.Sin((y * 0.24f) + seedPhase) * 1.8f), MapWidth - 13, MapWidth - 6);
    }

    public (int MinX, int MinY, int MaxX, int MaxY) GetFertileZoneBounds()
    {
        if (MapWidth <= 36)
        {
            return (8, 13, 14, 18);
        }

        int cx = (int)MathF.Floor(SettlementCenterX);
        int cy = (int)MathF.Floor(SettlementCenterY);
        return (cx - 10, cy + 3, cx + 1, cy + 10);
    }

    // Conserved discrete inventory facades
    public int CookedMeals
    {
        get => _ledger.GetAvailable(ResourceKind.CookedMeal);
        set => _ledger.AdjustAvailableExplicit(ResourceKind.CookedMeal, value, _gameTick, "setter_cooked");
    }

    public int RawFoodPortions
    {
        get => _ledger.GetAvailable(ResourceKind.RawFood);
        set => _ledger.AdjustAvailableExplicit(ResourceKind.RawFood, value, _gameTick, "setter_raw");
    }

    public float RawFoodNutrition
    {
        get => _ledger.GetAvailable(ResourceKind.RawFood);
        set => _ledger.AdjustAvailableExplicit(ResourceKind.RawFood, Math.Max(0, (int)MathF.Round(value)), _gameTick, "setter_raw_compat");
    }

    public int MedicineUnits
    {
        get => _ledger.GetAvailable(ResourceKind.Medicine);
        set => _ledger.AdjustAvailableExplicit(ResourceKind.Medicine, value, _gameTick, "setter_med");
    }

    public int WoodStockpile
    {
        get => _ledger.GetAvailable(ResourceKind.Wood);
        set => _ledger.AdjustAvailableExplicit(ResourceKind.Wood, value, _gameTick, "setter_wood");
    }

    public int StoneStockpile
    {
        get => _ledger.GetAvailable(ResourceKind.Stone);
        set => _ledger.AdjustAvailableExplicit(ResourceKind.Stone, value, _gameTick, "setter_stone");
    }

    public int TotalBuildingMaterials => WoodStockpile + StoneStockpile;
    public int ActiveMealBills { get; set; }
    public bool FoodUrgencyActive => _foodUrgencyActive;
    public bool FoodShortageActive => _foodShortageActive;

    public bool CiviliansSheltered { get; private set; }
    public bool DefendersDrafted { get; private set; }
    public WorkFocusTarget ActiveWorkFocus { get; private set; } = WorkFocusTarget.None;
    public WorkDirectiveOverride ManualWorkDirective { get; set; } = WorkDirectiveOverride.Auto;

    public int TotalAcceptedActions { get; private set; }
    public int TotalRejectedActions { get; private set; }
    public int TotalFiresExtinguished { get; private set; }
    public int TotalWoundsTended { get; private set; }
    public int TotalStructuresBuilt { get; private set; }
    public int TotalRaidersRepelled { get; private set; }
    public int TotalResourcesGathered { get; private set; }
    public int TotalColonistDeaths { get; private set; }

    // Bridge properties (used by PerformanceProfileCoordinator)
    public bool IsPort17RuntimePresent { get; set; } = true;
    public int CurrentTargetFpsCap { get; private set; } = 60;
    public Port17ScheduleMode CurrentScheduleMode { get; private set; } = Port17ScheduleMode.Default;
    public int CurrentThermalStatus { get; set; }
    public float RealizedToTargetTpsRatio { get; set; } = 1.0f;

    public IReadOnlyList<Inhabitant2D> Inhabitants => _inhabitants;
    public IReadOnlyList<Structure2D> Structures => _structures;
    public IReadOnlyList<ResourceNode2D> ResourceNodes => _resourceNodes;
    public IReadOnlyList<FireHazard2D> Fires => _fires;
    public IReadOnlyList<Raider2D> Raiders => _raiders;
    public ReadOnlySpan<FloatingCue2D> FloatingCues => _floatingCues;

    public ColonySettlement2D(SettlementPreset preset = SettlementPreset.Starter6, int seed = 20261225)
    {
        InitializeNewColony(preset, seed);
    }

    public static int GetColonistCountForPreset(SettlementPreset preset) => preset switch
    {
        SettlementPreset.Starter6 => 6,
        SettlementPreset.Town15 => 15,
        SettlementPreset.Large30 => 30,
        SettlementPreset.Stress50 => 50,
        _ => 6,
    };

    public void InitializeNewColony(SettlementPreset preset, int seed)
    {
        Preset = preset;
        Seed = seed;
        _rngState = unchecked((uint)(seed == 0 ? 20261225 : seed));
        MapWidth = DefaultWidth;
        MapHeight = DefaultHeight;
        _terrain = new byte[MapWidth * MapHeight];

        _worldId = new WorldId(88000UL + (ulong)(uint)seed);
        _mapId = new MapId(1U);
        _gameTick = 0L;
        _generationValue = 0UL;
        _capabilities = ColonyCapabilityFlags.BaseSurvivalDefault |
                        ColonyCapabilityFlags.ResearchSelection |
                        ColonyCapabilityFlags.Trading |
                        ColonyCapabilityFlags.Diplomacy;
        _nextEntityId = 1;

        _inhabitants.Clear();
        _structures.Clear();
        _resourceNodes.Clear();
        _fires.Clear();
        _raiders.Clear();
        _jobs.Clear();
        Array.Clear(_floatingCues, 0, _floatingCues.Length);
        _modPersistence.Clear();

        TotalAcceptedActions = 0;
        TotalRejectedActions = 0;
        TotalFiresExtinguished = 0;
        TotalWoundsTended = 0;
        TotalStructuresBuilt = 0;
        TotalRaidersRepelled = 0;
        TotalResourcesGathered = 0;
        TotalColonistDeaths = 0;
        CiviliansSheltered = false;
        DefendersDrafted = false;
        ActiveWorkFocus = WorkFocusTarget.None;
        ManualWorkDirective = WorkDirectiveOverride.Auto;

        BuildValleyTerrain();

        int popCount = GetColonistCountForPreset(preset);
        int hubX = (int)MathF.Floor(SettlementCenterX);
        int hubY = (int)MathF.Floor(SettlementCenterY);

        // Core village hub structures with generous walking lanes between them
        AddStructure(StructureKind.StockpileDepot, hubX, hubY, isBlueprint: false);
        AddStructure(StructureKind.HearthKitchen, hubX - 3, hubY, isBlueprint: false);
        AddStructure(StructureKind.MedicalTent, hubX + 3, hubY, isBlueprint: false);

        // Additional hearths for larger stress presets (1 hearth handles ~6-9 villagers cleanly)
        int extraHearths = popCount <= 6 ? 0 : Math.Min(4, (popCount - 1) / 10);
        for (int h = 0; h < extraHearths; h++)
        {
            int hx = hubX - 5 - (h * 2);
            int hy = hubY - (h % 2 == 0 ? 0 : 2);
            if (hx >= 5 && !IsTileOccupied(hx, hy))
            {
                AddStructure(StructureKind.HearthKitchen, hx, hy, isBlueprint: false);
            }
        }

        // Renewable fertile crop plots (tidy 4x2 sunlit garden right below the hearth for Starter6; scales for larger presets)
        (int fMinX, int fMinY, int fMaxX, int fMaxY) = GetFertileZoneBounds();
        int desiredPlots = popCount <= 6
            ? SimulationCatalog.StarterCropPlotsFor6
            : Math.Min((fMaxX - fMinX + 1) * (fMaxY - fMinY + 1), (int)MathF.Ceiling(popCount * 1.35f));

        float[] starterStagger = [0.95f, 0.86f, 0.74f, 0.62f, 0.50f, 0.38f, 0.26f, 0.16f];
        int placedPlots = 0;
        int plotStartX = popCount <= 6 ? Math.Clamp(hubX - 5, fMinX, Math.Max(fMinX, fMaxX - 3)) : fMinX;
        int plotEndX = popCount <= 6 ? Math.Min(fMaxX, plotStartX + 3) : fMaxX;
        for (int py = fMinY; py <= fMaxY && placedPlots < desiredPlots; py++)
        {
            for (int px = plotStartX; px <= plotEndX && placedPlots < desiredPlots; px++)
            {
                if (IsTileOccupied(px, py) || GetTerrain(px, py) == TerrainKind.WaterCreek) continue;
                float g = placedPlots < starterStagger.Length
                    ? starterStagger[placedPlots]
                    : 0.14f + ((placedPlots % 8) * 0.11f);
                AddStructure(StructureKind.CropPlot, px, py, isBlueprint: false, initialGrowth: Math.Clamp(g, 0.12f, 0.96f), isSown: true);
                placedPlots++;
            }
        }

        // Starter shelter cabins (Starter6 starts with 1 cabin = 2/6 beds so shelter expansion starts immediately!)
        int starterCabins = popCount <= 6 ? 1 : Math.Max(2, (popCount / 3) - 1);
        int[,] cabinOffsets =
        {
            { -2, -4 }, { 2, -4 }, { 5, -4 }, { -5, -4 },
            { -2, -7 }, { 2, -7 }, { 5, -7 }, { -5, -7 },
            { 7, -1 }, { 7, 2 }, { 7, -4 }, { -7, -2 },
            { -7, 1 }, { 4, 4 }, { 7, 5 }, { 10, -2 },
            { 10, 1 }, { 10, 4 }, { -8, -6 }, { 8, -7 },
            { 0, -9 }, { -4, -9 }, { 4, -9 }, { 8, -10 },
        };
        int maxCabins = Math.Min(starterCabins, cabinOffsets.GetLength(0));
        for (int i = 0; i < maxCabins; i++)
        {
            int cx = hubX + cabinOffsets[i, 0];
            int cy = hubY + cabinOffsets[i, 1];
            if (cx >= 4 && cy >= 4 && cx < MapWidth - 12 && cy < MapHeight - 4 && !IsTileOccupied(cx, cy))
            {
                AddStructure(StructureKind.ShelterCabin, cx, cy, isBlueprint: false);
            }
        }

        // Initial north perimeter watchtower
        AddStructure(StructureKind.Watchtower, hubX, Math.Max(5, hubY - 7), isBlueprint: false);

        // Paint worn footpaths connecting central courtyard to starter cabins, farm edge, watchtower & creek ford
        PaintStarterPaths(hubX, hubY);

        // Initial expedition inventory (~3 days of normal food consumption + starting building supplies)
        int startWood = popCount <= 6 ? 48 : Math.Max(60, popCount * 9);
        int startStone = popCount <= 6 ? 24 : Math.Max(30, popCount * 5);
        int startCooked = popCount * SimulationCatalog.StarterCookedMealsPerColonist; // 24 for Starter6
        int startRaw = popCount * SimulationCatalog.StarterRawFoodPerColonist;        // 12 for Starter6 => 36 total
        int startMed = Math.Max(6, popCount + 2);
        _ledger.Reset(startWood, startStone, startRaw, startCooked, startMed, _gameTick);
        ActiveMealBills = 1;

        PopulateResourceNodes(hubX, hubY);
        RebuildNavigationGrid();
        SpawnInhabitants(popCount, hubX, hubY);

        // Guarantee valid walkable start reachability on every seed
        EnsureReachableStart(hubX, hubY);

        _rosterScratch = new PawnObservationSample[_inhabitants.Count];
        SyncRosterScratch();
        PrimeObserverFullCycle();

        _foodUrgencyActive = false;
        _foodShortageActive = false;
        TerrainLayoutVersion++;

        _chronicle.Clear();
        _chronicle.Record(
            0L,
            ChroniclePriority.Milestone,
            ChronicleEventKind.ColonyFounded,
            "CA.Chron.Founded",
            paramA: popCount,
            paramB: CountEnclosedBeds(),
            focusKind: InspectionTargetKind.Structure,
            focusEntityId: _structures[0].Id,
            focusX: hubX + 0.5f,
            focusY: hubY + 0.5f,
            cooldownTicks: 0L);
    }

    public TerrainKind GetTerrain(int x, int y)
    {
        if (x < 0 || y < 0 || x >= MapWidth || y >= MapHeight)
        {
            return TerrainKind.Meadow;
        }

        return (TerrainKind)_terrain[(y * MapWidth) + x];
    }

    /// <summary>Sets a tile's terrain (used by obstacle test fixtures and world editing) and invalidates navigation paths.</summary>
    public void SetTerrainTile(int x, int y, TerrainKind kind)
    {
        if (x < 0 || y < 0 || x >= MapWidth || y >= MapHeight) return;
        _terrain[(y * MapWidth) + x] = (byte)kind;
        RebuildNavigationGrid();
        TerrainLayoutVersion++;
    }

    public void RebuildNavigationGrid()
    {
        _navigation.RebuildFromWorld(MapWidth, MapHeight, _terrain, _structures, _resourceNodes);
    }

    public float ComputeUsableFoodReserveDays()
    {
        float usablePortions = CookedMeals + (RawFoodPortions * SimulationCatalog.RawFoodNutritionEquivalence);
        float dailyDemand = Math.Max(1, LivingColonistCount) * SimulationCatalog.MealsPerColonistPerDay;
        return usablePortions / dailyDemand;
    }

    public int CountEnclosedBeds(bool includeBlueprints = false)
    {
        int beds = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind == StructureKind.ShelterCabin && (!s.IsBlueprint || includeBlueprints))
            {
                beds += SimulationCatalog.GetStructureSpec(StructureKind.ShelterCabin).BedCapacity;
            }
        }

        return beds;
    }

    public int CountPendingBlueprints()
    {
        int count = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].IsBlueprint) count++;
        }

        return count;
    }

    public int CountCompletedWatchtowers()
    {
        int count = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind == StructureKind.Watchtower && !s.IsBlueprint) count++;
        }

        return count;
    }

    public int CountCompletedHearths()
    {
        int count = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind == StructureKind.HearthKitchen && !s.IsBlueprint) count++;
        }

        return count;
    }

    public int CountCropPlots()
    {
        int count = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].Kind == StructureKind.CropPlot) count++;
        }

        return count;
    }

    public float ComputePerimeterDefenseReadiness()
    {
        int towers = CountCompletedWatchtowers();
        float baseDef = 0.25f + (towers * 0.18f) + (DefendersDrafted ? 0.15f : 0.0f);
        return Math.Clamp(baseDef, 0.0f, 1.0f);
    }

    public float ComputeHostileThreatRatio()
    {
        if (_raiders.Count == 0) return 0.0f;

        float totalHealth = 0.0f;
        for (int i = 0; i < _raiders.Count; i++)
        {
            totalHealth += Math.Max(0.0f, _raiders[i].Health);
        }

        return Math.Clamp(totalHealth / Math.Max(2.0f, Math.Max(1, LivingColonistCount) * 0.35f), 0.15f, 1.0f);
    }

    public int CountBleedingColonists()
    {
        int count = 0;
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (p.IsLiving && p.IsBleedingCritically) count++;
        }

        return count;
    }

    public void PrimeObserverFullCycle(int maxEntitiesPerSlice = 16)
    {
        SyncRosterScratch();
        int slices = IncrementalColonistObserver.ComputeSlicesForFullCycle(_rosterScratch.Length, maxEntitiesPerSlice);
        for (int i = 0; i < slices; i++)
        {
            _observer.ScanSlice(_rosterScratch, maxEntitiesPerSlice, _gameTick, RealizedToTargetTpsRatio);
        }
    }

    public FireHazard2D TriggerFireHazard()
    {
        if (_fires.Count >= MaxActiveFires)
        {
            return _fires[0];
        }

        int hx = (int)MathF.Floor(SettlementCenterX);
        int hy = (int)MathF.Floor(SettlementCenterY);
        int[] offsetXs = [-1, 1, -2, 2, 0, 3, -3, 1];
        int[] offsetYs = [1, -1, 1, 2, 2, -1, -1, 1];
        int tx = hx - 1;
        int ty = hy + 1;
        for (int i = 0; i < offsetXs.Length; i++)
        {
            int idx = (i + (int)(_gameTick % offsetXs.Length)) % offsetXs.Length;
            int cx = Math.Clamp(hx + offsetXs[idx], 2, MapWidth - 4);
            int cy = Math.Clamp(hy + offsetYs[idx], 2, MapHeight - 4);
            if (!HasFireAt(cx, cy) && _navigation.IsWalkable(cx, cy))
            {
                tx = cx;
                ty = cy;
                break;
            }
        }

        var fire = new FireHazard2D
        {
            Id = _nextEntityId++,
            TileX = tx,
            TileY = ty,
            Intensity = 1.0f,
            AgeTicks = 0,
        };
        _fires.Add(fire);
        _chronicle.Record(
            _gameTick,
            ChroniclePriority.Critical,
            ChronicleEventKind.FireOutbreak,
            "CA.Chron.FireStart",
            focusKind: InspectionTargetKind.FireHazard,
            focusEntityId: fire.Id,
            focusX: fire.TileX + 0.5f,
            focusY: fire.TileY + 0.5f,
            cooldownTicks: 10L);
        return fire;
    }

    public int TriggerPerimeterRaid()
    {
        int hubX = (int)MathF.Floor(SettlementCenterX);
        int hubY = (int)MathF.Floor(SettlementCenterY);
        int toSpawn = Math.Min(3, MaxActiveRaiders - _raiders.Count);
        for (int i = 0; i < toSpawn; i++)
        {
            int spawnX = Math.Clamp(hubX - 12 + NextInt(3), 2, MapWidth - 4);
            int spawnY = Math.Clamp(hubY - 6 + (i * 5) + NextInt(2), 2, MapHeight - 3);
            GridTile safe = _navigation.FindNearestWalkableTile(spawnX + 0.5f, spawnY + 0.5f);
            _raiders.Add(new Raider2D
            {
                Id = _nextEntityId++,
                X = safe.X + 0.5f,
                Y = safe.Y + 0.5f,
                Health = 1.0f,
                TargetX = hubX + 0.5f,
                TargetY = hubY + 0.5f,
            });
        }

        // Wound one living non-bleeding inhabitant so medical triage visibly activates
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (p.IsLiving && !p.IsBleedingCritically)
            {
                p.IsBleedingCritically = true;
                p.NeedsMedicalTending = true;
                p.Health = Math.Min(p.Health, 0.58f);
                p.AppendPersonalHistory(_gameTick, "CA.History.Injured");
                _chronicle.Record(
                    _gameTick,
                    ChroniclePriority.Critical,
                    ChronicleEventKind.ColonistInjured,
                    "CA.Chron.Injured",
                    focusKind: InspectionTargetKind.Inhabitant,
                    focusEntityId: p.PawnId,
                    focusX: p.X,
                    focusY: p.Y,
                    cooldownTicks: 20L,
                    subjectNameEn: p.DisplayNameEn,
                    subjectNameRu: p.DisplayNameRu);
                break;
            }
        }

        if (toSpawn > 0)
        {
            Raider2D lead = _raiders[_raiders.Count - 1];
            _chronicle.Record(
                _gameTick,
                ChroniclePriority.Critical,
                ChronicleEventKind.RaidStarted,
                "CA.Chron.RaidStart",
                paramA: _raiders.Count,
                focusKind: InspectionTargetKind.Raider,
                focusEntityId: lead.Id,
                focusX: lead.X,
                focusY: lead.Y,
                cooldownTicks: 10L);
        }

        return toSpawn;
    }

    public bool TryPlaceManualBlueprint(StructureKind kind, out string statusLocalizationKey)
    {
        if (kind == StructureKind.CropPlot)
        {
            (int fMinX, int fMinY, _, _) = GetFertileZoneBounds();
            if (TryFindOpenTileNear(fMinX + 3, fMinY + 2, preferFertile: true, out int fx, out int fy))
            {
                AddStructure(StructureKind.CropPlot, fx, fy, isBlueprint: false, initialGrowth: 0.0f, isSown: false);
                RebuildNavigationGrid();
                TerrainLayoutVersion++;
                statusLocalizationKey = "CA.Demo.Status.BlueprintPlaced";
                return true;
            }

            statusLocalizationKey = "CA.Demo.Status.NoBuildSpace";
            return false;
        }

        return TryPlaceStructureBlueprint(kind, out _, out statusLocalizationKey);
    }

    public bool TryCancelBlueprint(int structureId)
    {
        Structure2D? bp = FindStructureById(structureId);
        if (bp is null || !bp.IsBlueprint)
        {
            return false;
        }

        // Cancel all active jobs targeting this blueprint cleanly
        for (int i = _inhabitants.Count - 1; i >= 0; i--)
        {
            Inhabitant2D p = _inhabitants[i];
            ActiveJob2D? job = _jobs.FindJobForPawn(p.PawnId);
            if (job is not null && job.TargetEntityId == bp.Id)
            {
                CancelPawnJob(p, unreachable: false, reason: "blueprint_cancelled");
            }
        }

        // Return all reserved & delivered materials back to Available (strict conservation!)
        if (bp.ReservedWood > 0)
        {
            _ledger.TryReleaseReservationToAvailable(ResourceKind.Wood, bp.ReservedWood, _gameTick, bp.Id, "cancel_bp_res_wood");
            bp.ReservedWood = 0;
        }

        if (bp.ReservedStone > 0)
        {
            _ledger.TryReleaseReservationToAvailable(ResourceKind.Stone, bp.ReservedStone, _gameTick, bp.Id, "cancel_bp_res_stone");
            bp.ReservedStone = 0;
        }

        if (bp.DeliveredWood > 0)
        {
            _ledger.TryReleaseInProgressToAvailable(ResourceKind.Wood, bp.DeliveredWood, _gameTick, bp.Id, "cancel_bp_del_wood");
            bp.DeliveredWood = 0;
        }

        if (bp.DeliveredStone > 0)
        {
            _ledger.TryReleaseInProgressToAvailable(ResourceKind.Stone, bp.DeliveredStone, _gameTick, bp.Id, "cancel_bp_del_stone");
            bp.DeliveredStone = 0;
        }

        float fx = bp.TileX + 0.5f;
        float fy = bp.TileY + 0.5f;
        _structures.Remove(bp);
        RebuildNavigationGrid();
        TerrainLayoutVersion++;

        _chronicle.Record(
            _gameTick,
            ChroniclePriority.Action,
            ChronicleEventKind.BlueprintCancelled,
            "CA.Chron.BpCancelled",
            focusX: fx,
            focusY: fy,
            cooldownTicks: 10L);
        return true;
    }

    public bool TrySetInhabitantManualOrder(int pawnId, InhabitantManualOrder order)
    {
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (p.PawnId == pawnId)
            {
                if (!p.IsLiving) return false;
                p.ManualOrder = order;
                CancelPawnJob(p, unreachable: false, reason: "manual_order_changed");
                return true;
            }
        }

        return false;
    }

    public void AdvanceTick(bool autonomyActive) =>
        AdvanceTick(autonomyActive ? AutonomyOperatingMode.Observer : AutonomyOperatingMode.Classic, isEmergencyStopped: false);

    public void AdvanceTick(AutonomyOperatingMode operatingMode, bool isEmergencyStopped)
    {
        _gameTick++;

        // 1. Decay visual floating cues
        for (int i = 0; i < _floatingCues.Length; i++)
        {
            if (_floatingCues[i].Active)
            {
                _floatingCues[i].RemainingTicks--;
                _floatingCues[i].WorldY -= 0.012f;
                if (_floatingCues[i].RemainingTicks <= 0)
                {
                    _floatingCues[i].Active = false;
                }
            }
        }

        // 2. Grow sown crops (fertility changes growth speed; unsown plots do not magically grow!)
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind == StructureKind.CropPlot && !s.IsBlueprint && s.IsSown && s.GrowthProgress < 1.0f)
            {
                float mult = GetTerrain(s.TileX, s.TileY) == TerrainKind.FertileSoil
                    ? 1.0f
                    : SimulationCatalog.CropNonFertileGrowthMultiplier;
                s.GrowthProgress = Math.Min(1.0f, s.GrowthProgress + (SimulationCatalog.CropGrowthRatePerTickFertile * mult));
            }
        }

        // 3. Explicit regrowth rules for renewable resource nodes (StoneBoulder is strictly FINITE!)
        bool navChanged = false;
        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            ResourceNode2D n = _resourceNodes[i];
            if (n.RemainingYield > 0 || n.Kind == ResourceNodeKind.StoneBoulder)
            {
                continue;
            }

            if (n.DepletedAtTick < 0L)
            {
                n.DepletedAtTick = _gameTick;
            }

            int delayTicks = n.Kind == ResourceNodeKind.TimberTree
                ? SimulationCatalog.TimberRegrowthDelayTicks
                : SimulationCatalog.WildBerryRegrowthDelayTicks;
            long elapsed = _gameTick - n.DepletedAtTick;
            n.RegrowthProgress = Math.Clamp((float)elapsed / delayTicks, 0.0f, 1.0f);
            if (elapsed >= delayTicks)
            {
                // Do not regrow a tree directly on top of a living villager or structure
                if (!HasStructureAt(n.TileX, n.TileY) && !HasInhabitantOnTile(n.TileX, n.TileY))
                {
                    n.RemainingYield = n.MaxYield;
                    n.DepletedAtTick = -1L;
                    n.RegrowthProgress = 0.0f;
                    if (n.Kind == ResourceNodeKind.TimberTree)
                    {
                        navChanged = true;
                    }
                }
            }
        }

        if (navChanged)
        {
            RebuildNavigationGrid();
        }

        // 4. Top up blueprint reservations if a previous haul was interrupted and returned to Available
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D bp = _structures[i];
            if (!bp.IsBlueprint) continue;
            TopUpBlueprintReservations(bp);
        }

        // 5. Fire progression (slow spread if left unattended)
        for (int i = 0; i < _fires.Count; i++)
        {
            FireHazard2D fire = _fires[i];
            fire.AgeTicks++;
            fire.Intensity = Math.Min(1.5f, fire.Intensity + 0.0004f);
            if (fire.AgeTicks % 600 == 0 && _fires.Count < MaxActiveFires)
            {
                int nx = Math.Clamp(fire.TileX + (NextInt(3) - 1), 2, MapWidth - 4);
                int ny = Math.Clamp(fire.TileY + (NextInt(3) - 1), 2, MapHeight - 3);
                if (!HasFireAt(nx, ny) && _navigation.IsWalkable(nx, ny))
                {
                    _fires.Add(new FireHazard2D
                    {
                        Id = _nextEntityId++,
                        TileX = nx,
                        TileY = ny,
                        Intensity = 0.75f,
                        AgeTicks = 0,
                    });
                }
            }
        }

        // 6. Advance perimeter raiders (respecting walkability around water/cliffs)
        for (int i = _raiders.Count - 1; i >= 0; i--)
        {
            Raider2D raider = _raiders[i];
            if (raider.Health <= 0.0f)
            {
                SpawnCue(raider.X, raider.Y, 0xFF66BB6A, "CA.Demo.Cue.Repelled", 1);
                float rx = raider.X;
                float ry = raider.Y;
                _raiders.RemoveAt(i);
                TotalRaidersRepelled++;
                if (_raiders.Count == 0)
                {
                    _chronicle.Record(
                        _gameTick,
                        ChroniclePriority.Milestone,
                        ChronicleEventKind.RaidRepelled,
                        "CA.Chron.RaidRepelled",
                        paramA: TotalRaidersRepelled,
                        focusX: rx,
                        focusY: ry,
                        cooldownTicks: 30L);
                }

                continue;
            }

            int completedTowers = CountCompletedWatchtowers();
            if (completedTowers > 0 && (_gameTick % 45 == 0))
            {
                raider.Health -= 0.08f * Math.Min(3, completedTowers);
            }

            MoveToward(raider.X, raider.Y, raider.TargetX, raider.TargetY, 0.038f, out float nx, out float ny);
            int ntx = Math.Clamp((int)MathF.Floor(nx), 0, MapWidth - 1);
            int nty = Math.Clamp((int)MathF.Floor(ny), 0, MapHeight - 1);
            if (_navigation.IsWalkable(ntx, nty))
            {
                raider.X = nx;
                raider.Y = ny;
            }
        }

        if (_raiders.Count == 0 && (DefendersDrafted || CiviliansSheltered))
        {
            DefendersDrafted = false;
            CiviliansSheltered = false;
        }

        // 7. Update food reserve hysteresis state (enter <= 2.0d, critical <= 1.0d, release >= 3.2d)
        UpdateFoodUrgencyHysteresis();

        // 8. Step every living inhabitant (metabolism, mortality, bounded A* budget, job reservation & execution)
        // Rotate starting index deterministically by tick so per-tick routine A* budget serves all pawns fairly without tick-1 spikes.
        _routineAStarBudgetRemaining = SimulationCatalog.MaxNewRoutineAStarSolvesPerTick;
        int pawnCount = _inhabitants.Count;
        int startIndex = pawnCount > 0 ? (int)(_gameTick % pawnCount) : 0;
        for (int offset = 0; offset < pawnCount; offset++)
        {
            Inhabitant2D pawn = _inhabitants[(startIndex + offset) % pawnCount];
            if (!pawn.IsLiving) continue;
            StepInhabitant(pawn, operatingMode, isEmergencyStopped);
        }
    }

    private void UpdateFoodUrgencyHysteresis()
    {
        int living = Math.Max(1, LivingColonistCount);
        float reserveDays = ComputeUsableFoodReserveDays();
        Structure2D? hearth = FindPrimaryStructureOrNull(StructureKind.HearthKitchen);
        float hx = hearth is not null ? hearth.TileX + 0.5f : SettlementCenterX;
        float hy = hearth is not null ? hearth.TileY + 0.5f : SettlementCenterY;
        int hearthId = hearth?.Id ?? -1;

        if (!_foodUrgencyActive && (reserveDays <= SimulationCatalog.FoodUrgencyEnterReserveDays || CookedMeals < living * 2))
        {
            _foodUrgencyActive = true;
        }
        else if (_foodUrgencyActive && reserveDays >= SimulationCatalog.FoodUrgencyExitReserveDays && CookedMeals >= living * 3)
        {
            _foodUrgencyActive = false;
        }

        if (!_foodShortageActive && (reserveDays <= SimulationCatalog.FoodCriticalReserveDays || CookedMeals <= living))
        {
            _foodShortageActive = true;
            _chronicle.Record(
                _gameTick,
                ChroniclePriority.Critical,
                ChronicleEventKind.FoodShortage,
                "CA.Chron.FoodLow",
                paramA: CookedMeals,
                paramB: RawFoodPortions,
                focusKind: hearth is not null ? InspectionTargetKind.Structure : InspectionTargetKind.None,
                focusEntityId: hearthId,
                focusX: hx,
                focusY: hy,
                cooldownTicks: 600L);
        }
        else if (_foodShortageActive && reserveDays >= SimulationCatalog.FoodUrgencyExitReserveDays && CookedMeals >= living * 2)
        {
            _foodShortageActive = false;
            _chronicle.Record(
                _gameTick,
                ChroniclePriority.Milestone,
                ChronicleEventKind.FoodRecovered,
                "CA.Chron.FoodRecovered",
                paramA: CookedMeals,
                paramB: RawFoodPortions,
                focusKind: hearth is not null ? InspectionTargetKind.Structure : InspectionTargetKind.None,
                focusEntityId: hearthId,
                focusX: hx,
                focusY: hy,
                cooldownTicks: 600L);
        }
    }

    public bool VerifySimulationInvariants(out string errorDetail)
    {
        if (!_ledger.VerifyInvariants(out errorDetail))
        {
            return false;
        }

        // Verify Carried buckets match exact sum of living inhabitants' CarriedAmount
        int[] carriedByKind = new int[InventoryLedger.ResourceCount];
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (!p.IsLiving)
            {
                if (p.CarriedAmount != 0 || p.ActiveJobId >= 0)
                {
                    errorDetail = $"Dead inhabitant {p.PawnId} still holds cargo ({p.CarriedAmount}) or job ({p.ActiveJobId}).";
                    return false;
                }

                continue;
            }

            if (p.CarriedCargo != CargoKind.None && p.CarriedAmount > 0)
            {
                carriedByKind[(int)InventoryLedger.CargoToResource(p.CarriedCargo)] += p.CarriedAmount;
            }

            int px = Math.Clamp((int)MathF.Floor(p.X), 0, MapWidth - 1);
            int py = Math.Clamp((int)MathF.Floor(p.Y), 0, MapHeight - 1);
            TerrainKind tile = GetTerrain(px, py);
            if (!SimulationCatalog.IsTerrainWalkable(tile) || !_navigation.IsWalkable(px, py))
            {
                errorDetail = $"Living inhabitant {p.PawnId} stands on impassable tile {tile} at ({px},{py}).";
                return false;
            }
        }

        for (int r = 0; r < InventoryLedger.ResourceCount; r++)
        {
            int ledgerCarried = _ledger.GetCarried((ResourceKind)r);
            if (carriedByKind[r] != ledgerCarried)
            {
                errorDetail = $"Carried mismatch for {(ResourceKind)r}: pawns={carriedByKind[r]}, ledger={ledgerCarried}.";
                return false;
            }
        }

        // Verify Blueprint Reserved/Delivered + ActiveJob Reserved/InProgress match Ledger
        int bpReservedWood = 0, bpReservedStone = 0, bpDeliveredWood = 0, bpDeliveredStone = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (!s.IsBlueprint) continue;
            bpReservedWood += s.ReservedWood;
            bpReservedStone += s.ReservedStone;
            bpDeliveredWood += s.DeliveredWood;
            bpDeliveredStone += s.DeliveredStone;
        }

        int[] jobReserved = new int[InventoryLedger.ResourceCount];
        int[] jobInProgress = new int[InventoryLedger.ResourceCount];
        for (int i = 0; i < _jobs.ActiveJobs.Count; i++)
        {
            ActiveJob2D job = _jobs.ActiveJobs[i];
            Inhabitant2D? owner = FindInhabitantById(job.PawnId);
            if (owner is null || !owner.IsLiving)
            {
                errorDetail = $"Active job {job.JobId} ({job.Kind}) references missing or dead pawn {job.PawnId}.";
                return false;
            }

            if (job.HasResourceReservation && job.ReservedResourceAmount > 0)
            {
                if (job.ReservedMovedToInProgress)
                {
                    jobInProgress[(int)job.ReservedResourceKind] += job.ReservedResourceAmount;
                }
                else
                {
                    jobReserved[(int)job.ReservedResourceKind] += job.ReservedResourceAmount;
                }
            }
        }

        if (bpReservedWood + jobReserved[(int)ResourceKind.Wood] != _ledger.GetReserved(ResourceKind.Wood) ||
            bpReservedStone + jobReserved[(int)ResourceKind.Stone] != _ledger.GetReserved(ResourceKind.Stone) ||
            jobReserved[(int)ResourceKind.RawFood] != _ledger.GetReserved(ResourceKind.RawFood) ||
            jobReserved[(int)ResourceKind.CookedMeal] != _ledger.GetReserved(ResourceKind.CookedMeal) ||
            jobReserved[(int)ResourceKind.Medicine] != _ledger.GetReserved(ResourceKind.Medicine))
        {
            errorDetail = "Reserved ledger buckets do not reconcile with active blueprints and jobs.";
            return false;
        }

        if (bpDeliveredWood != _ledger.GetInProgress(ResourceKind.Wood) ||
            bpDeliveredStone != _ledger.GetInProgress(ResourceKind.Stone) ||
            jobInProgress[(int)ResourceKind.RawFood] != _ledger.GetInProgress(ResourceKind.RawFood) ||
            jobInProgress[(int)ResourceKind.CookedMeal] != _ledger.GetInProgress(ResourceKind.CookedMeal) ||
            jobInProgress[(int)ResourceKind.Medicine] != _ledger.GetInProgress(ResourceKind.Medicine))
        {
            errorDetail = "InProgress ledger buckets do not reconcile with blueprints and cooking workstations.";
            return false;
        }

        errorDetail = string.Empty;
        return true;
    }

    public SettlementInspectionTarget HitTest(float worldTileX, float worldTileY)
    {
        // 1. Living inhabitants first (generous mobile touch radius)
        float bestDistSq = 1.15f * 1.15f;
        int bestPawnId = -1;
        float bestX = 0f;
        float bestY = 0f;
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (!p.IsLiving) continue;
            float dx = p.X - worldTileX;
            float dy = p.Y - worldTileY;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                bestPawnId = p.PawnId;
                bestX = p.X;
                bestY = p.Y;
            }
        }

        if (bestPawnId >= 0)
        {
            return new SettlementInspectionTarget(InspectionTargetKind.Inhabitant, bestPawnId, bestX, bestY);
        }

        // 2. Raiders
        for (int i = 0; i < _raiders.Count; i++)
        {
            Raider2D r = _raiders[i];
            float dx = r.X - worldTileX;
            float dy = r.Y - worldTileY;
            if ((dx * dx) + (dy * dy) <= 1.1f * 1.1f)
            {
                return new SettlementInspectionTarget(InspectionTargetKind.Raider, r.Id, r.X, r.Y);
            }
        }

        // 3. Fires
        for (int i = 0; i < _fires.Count; i++)
        {
            FireHazard2D f = _fires[i];
            float dx = (f.TileX + 0.5f) - worldTileX;
            float dy = (f.TileY + 0.5f) - worldTileY;
            if ((dx * dx) + (dy * dy) <= 1.0f)
            {
                return new SettlementInspectionTarget(InspectionTargetKind.FireHazard, f.Id, f.TileX + 0.5f, f.TileY + 0.5f);
            }
        }

        // 4. Structures
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            float dx = (s.TileX + 0.5f) - worldTileX;
            float dy = (s.TileY + 0.5f) - worldTileY;
            if ((dx * dx) + (dy * dy) <= 0.95f * 0.95f)
            {
                return new SettlementInspectionTarget(InspectionTargetKind.Structure, s.Id, s.TileX + 0.5f, s.TileY + 0.5f);
            }
        }

        // 5. Resource nodes (including depleted nodes so player can inspect regrowth or finite exhaustion!)
        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            ResourceNode2D n = _resourceNodes[i];
            float dx = (n.TileX + 0.5f) - worldTileX;
            float dy = (n.TileY + 0.5f) - worldTileY;
            if ((dx * dx) + (dy * dy) <= 0.95f * 0.95f)
            {
                return new SettlementInspectionTarget(InspectionTargetKind.ResourceNode, n.Id, n.TileX + 0.5f, n.TileY + 0.5f);
            }
        }

        return new SettlementInspectionTarget(InspectionTargetKind.None, -1, worldTileX, worldTileY);
    }

    public Inhabitant2D? FindInhabitantById(int pawnId)
    {
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            if (_inhabitants[i].PawnId == pawnId) return _inhabitants[i];
        }

        return null;
    }

    public Structure2D? FindStructureById(int id)
    {
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].Id == id) return _structures[i];
        }

        return null;
    }

    public ResourceNode2D? FindResourceNodeById(int id)
    {
        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            if (_resourceNodes[i].Id == id) return _resourceNodes[i];
        }

        return null;
    }

    public FireHazard2D? FindFireById(int id)
    {
        for (int i = 0; i < _fires.Count; i++)
        {
            if (_fires[i].Id == id) return _fires[i];
        }

        return null;
    }

    public Raider2D? FindRaiderById(int id)
    {
        for (int i = 0; i < _raiders.Count; i++)
        {
            if (_raiders[i].Id == id) return _raiders[i];
        }

        return null;
    }

    public Structure2D? FindPrimaryStructureOrNull(StructureKind kind)
    {
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].Kind == kind && !_structures[i].IsBlueprint)
            {
                return _structures[i];
            }
        }

        return null;
    }

    // ---- IGameWorldReader (feeds live 2D settlement metrics into ColonyPlannerEngine) ----
    public ColonyStateSnapshot CaptureSnapshotSlice(int maxEntitiesToScan)
    {
        SyncRosterScratch();
        // Complete a deterministic single-pass roster scan for settlement sizes <= 64 so continuous runs
        // and save/reload restores never diverge on IncrementalColonistObserver cursor phase.
        int effectiveSlice = _rosterScratch.Length <= 64 ? Math.Max(maxEntitiesToScan, _rosterScratch.Length) : maxEntitiesToScan;
        int scanned = _observer.ScanSlice(_rosterScratch, effectiveSlice, _gameTick, RealizedToTargetTpsRatio);
        if (!_observer.HasCompletedAtLeastOneCycle)
        {
            PrimeObserverFullCycle(effectiveSlice);
        }

        _generationValue = checked(_generationValue + 1UL);
        int living = Math.Max(1, LivingColonistCount);
        float nutritionDays = ComputeUsableFoodReserveDays();

        int cropTiles = 0;
        int cookingStations = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (!s.IsBlueprint)
            {
                if (s.Kind == StructureKind.CropPlot) cropTiles += 6;
                else if (s.Kind == StructureKind.HearthKitchen) cookingStations++;
            }
        }

        var header = new SnapshotHeader(
            _worldId,
            _mapId,
            new SnapshotGeneration(_generationValue),
            _gameTick,
            MaxMetricStalenessTicks: 2_500L);

        var resources = new ResourceMetrics(
            ObservedValue.Known(nutritionDays, _gameTick),
            ObservedValue.Known(CookedMeals, _gameTick),
            ObservedValue.Known((float)RawFoodPortions, _gameTick),
            ObservedValue.Known(MedicineUnits, _gameTick),
            ObservedValue.Known(TotalBuildingMaterials, _gameTick));

        var infra = new InfrastructureMetrics(
            ObservedValue.Known(CountEnclosedBeds(includeBlueprints: true), _gameTick),
            ObservedValue.Known(cookingStations, _gameTick),
            ObservedValue.Known(ActiveMealBills, _gameTick),
            ObservedValue.Known((float)cropTiles / living, _gameTick),
            ObservedValue.Known(500.0f, _gameTick));

        (PopulationMetrics publishedPop, ObservedValue<int> obsBleeding, ObservedValue<int> obsInjured) =
            _observer.GetPublishedMetrics(_gameTick);

        var safety = new MedicalAndSafetyMetrics(
            obsBleeding,
            obsInjured,
            ObservedValue.Known(_fires.Count, _gameTick),
            ObservedValue.Known(ComputeHostileThreatRatio(), _gameTick),
            ObservedValue.Known(ComputePerimeterDefenseReadiness(), _gameTick));

        return new ColonyStateSnapshot(
            header,
            _capabilities,
            publishedPop,
            resources,
            infra,
            safety,
            scanned);
    }

    // ---- IMainThreadActionSink (executes legitimate ColonyPlannerEngine proposals in the 2D settlement) ----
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
                ActiveMealBills = Math.Max(ActiveMealBills, 2);
                ActiveWorkFocus = WorkFocusTarget.Cooking;

                // Optional extra hearth only if population/load warrants a second station and materials/space permit
                int maxHearths = Math.Max(1, (LivingColonistCount + 5) / 6);
                if (CountCompletedHearths() < maxHearths && CountBlueprintsOfKind(StructureKind.HearthKitchen) == 0 &&
                    CookedMeals < LivingColonistCount && RawFoodPortions >= 12)
                {
                    TryPlaceStructureBlueprint(StructureKind.HearthKitchen, out _, out _);
                }

                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.ExpandAgricultureTarget:
            {
                // Cap bounded plot count proportionally to population so fertile valley stays coherent
                int maxPlots = Math.Max(SimulationCatalog.StarterCropPlotsFor6 + 4, (int)MathF.Ceiling(LivingColonistCount * 1.8f));
                if (CountCropPlots() >= maxPlots)
                {
                    ActiveWorkFocus = WorkFocusTarget.Growing;
                    TotalAcceptedActions++;
                    return ActionFeedbackOutcome.Succeeded;
                }

                (int fMinX, int fMinY, _, _) = GetFertileZoneBounds();
                int placed = 0;
                int lastCropId = -1;
                int lastFx = fMinX + 2, lastFy = fMinY + 2;
                for (int k = 0; k < 2 && CountCropPlots() < maxPlots; k++)
                {
                    if (TryFindOpenTileNear(fMinX + 3, fMinY + 2, preferFertile: true, out int fx, out int fy))
                    {
                        AddStructure(StructureKind.CropPlot, fx, fy, isBlueprint: false, initialGrowth: 0.0f, isSown: false);
                        lastCropId = _structures[_structures.Count - 1].Id;
                        lastFx = fx;
                        lastFy = fy;
                        placed++;
                    }
                }

                if (placed == 0)
                {
                    TotalRejectedActions++;
                    return ActionFeedbackOutcome.FailedNoValidPlacement;
                }

                RebuildNavigationGrid();
                TerrainLayoutVersion++;
                _chronicle.Record(
                    _gameTick,
                    ChroniclePriority.Action,
                    ChronicleEventKind.CropPlotExpanded,
                    "CA.Chron.CropExpanded",
                    paramA: CountCropPlots(),
                    focusKind: InspectionTargetKind.Structure,
                    focusEntityId: lastCropId,
                    focusX: lastFx + 0.5f,
                    focusY: lastFy + 0.5f);

                ActiveWorkFocus = WorkFocusTarget.Growing;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;
            }

            case CommandKind.BuildBasicShelterBeds:
            {
                if (CountBlueprintsOfKind(StructureKind.ShelterCabin) >= 2)
                {
                    ActiveWorkFocus = WorkFocusTarget.Construction;
                    TotalAcceptedActions++;
                    return ActionFeedbackOutcome.Succeeded;
                }

                if (!TryPlaceStructureBlueprint(StructureKind.ShelterCabin, out ActionFeedbackOutcome outcome, out _))
                {
                    TotalRejectedActions++;
                    return outcome;
                }

                ActiveWorkFocus = WorkFocusTarget.Construction;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;
            }

            case CommandKind.BuildDefensivePerimeter:
            {
                if (CountBlueprintsOfKind(StructureKind.Watchtower) >= 1)
                {
                    ActiveWorkFocus = WorkFocusTarget.Construction;
                    TotalAcceptedActions++;
                    return ActionFeedbackOutcome.Succeeded;
                }

                if (!TryPlaceStructureBlueprint(StructureKind.Watchtower, out ActionFeedbackOutcome outcome, out _))
                {
                    TotalRejectedActions++;
                    return outcome;
                }

                ActiveWorkFocus = WorkFocusTarget.Construction;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;
            }

            case CommandKind.PrioritizeMedicalTending:
                ActiveWorkFocus = WorkFocusTarget.Doctoring;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.ExtinguishCriticalFire:
                ActiveWorkFocus = WorkFocusTarget.Firefighting;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.RouteCiviliansToSafeArea:
                CiviliansSheltered = true;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.DraftDefensiveReadiness:
                DefendersDrafted = true;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.HoldSteadyRecovery:
                ActiveWorkFocus = WorkFocusTarget.None;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            default:
                TotalRejectedActions++;
                return ActionFeedbackOutcome.FailedRejectedByEngine;
        }
    }

    // ---- IPort17RuntimeBridge ----
    public bool TryApplyFrameRatePolicy(int targetFpsCap, Port17ScheduleMode scheduleMode)
    {
        if (!IsPort17RuntimePresent || targetFpsCap is not (30 or 60 or 90 or 120))
        {
            return false;
        }

        CurrentTargetFpsCap = targetFpsCap;
        CurrentScheduleMode = scheduleMode;
        return true;
    }

    // ---- ISaveStatePersistenceBridge ----
    public void WriteSerializedState(string key, string utf8Payload) => _modPersistence[key] = utf8Payload;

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

    // ---- Structure & Map Helpers ----
    private bool TryPlaceStructureBlueprint(
        StructureKind kind,
        out ActionFeedbackOutcome failureOutcome,
        out string statusLocalizationKey)
    {
        SimulationCatalog.StructureSpec spec = SimulationCatalog.GetStructureSpec(kind);
        if (WoodStockpile < spec.WoodCost || StoneStockpile < spec.StoneCost)
        {
            ActiveWorkFocus = WorkFocusTarget.MaterialGathering;
            _chronicle.Record(
                _gameTick,
                ChroniclePriority.Info,
                ChronicleEventKind.MaterialShortageBlocked,
                "CA.Chron.MatBlocked",
                paramA: TotalBuildingMaterials,
                paramB: spec.TotalMaterialCost,
                focusX: SettlementCenterX,
                focusY: SettlementCenterY,
                cooldownTicks: 600L);
            failureOutcome = ActionFeedbackOutcome.FailedMissingResources;
            statusLocalizationKey = "CA.Demo.Status.NotEnoughMaterials";
            return false;
        }

        int hubX = (int)MathF.Floor(SettlementCenterX);
        int hubY = (int)MathF.Floor(SettlementCenterY);
        int anchorX = kind == StructureKind.Watchtower ? hubX - 8 : hubX;
        int anchorY = kind == StructureKind.Watchtower ? hubY - 7 : hubY - 4;
        bool perimeter = kind == StructureKind.Watchtower;
        if (!TryFindBuildSlot(anchorX, anchorY, perimeter, out int bx, out int by))
        {
            failureOutcome = ActionFeedbackOutcome.FailedNoValidPlacement;
            statusLocalizationKey = "CA.Demo.Status.NoBuildSpace";
            return false;
        }

        // Reserve actual wood and stone in InventoryLedger (hauled physically to blueprint before construction!)
        if (!_ledger.TryReserveFromAvailable(ResourceKind.Wood, spec.WoodCost, _gameTick, -1, "bp_reserve_wood"))
        {
            failureOutcome = ActionFeedbackOutcome.FailedMissingResources;
            statusLocalizationKey = "CA.Demo.Status.NotEnoughMaterials";
            return false;
        }

        if (!_ledger.TryReserveFromAvailable(ResourceKind.Stone, spec.StoneCost, _gameTick, -1, "bp_reserve_stone"))
        {
            _ledger.TryReleaseReservationToAvailable(ResourceKind.Wood, spec.WoodCost, _gameTick, -1, "bp_rollback_wood");
            failureOutcome = ActionFeedbackOutcome.FailedMissingResources;
            statusLocalizationKey = "CA.Demo.Status.NotEnoughMaterials";
            return false;
        }

        var bp = new Structure2D
        {
            Id = _nextEntityId++,
            Kind = kind,
            TileX = bx,
            TileY = by,
            IsBlueprint = true,
            BuildProgress = 0.0f,
            Integrity = 1.0f,
            RequiredWood = spec.WoodCost,
            RequiredStone = spec.StoneCost,
            ReservedWood = spec.WoodCost,
            ReservedStone = spec.StoneCost,
            DeliveredWood = 0,
            DeliveredStone = 0,
        };
        _structures.Add(bp);
        RebuildNavigationGrid();
        TerrainLayoutVersion++;

        string chronKey = kind switch
        {
            StructureKind.Watchtower => "CA.Chron.BpTower",
            StructureKind.HearthKitchen => "CA.Chron.BpHearth",
            _ => "CA.Chron.BpCabin",
        };
        _chronicle.Record(
            _gameTick,
            ChroniclePriority.Action,
            ChronicleEventKind.BlueprintPlaced,
            chronKey,
            paramA: kind == StructureKind.Watchtower ? (int)MathF.Round(ComputePerimeterDefenseReadiness() * 100f) : CountEnclosedBeds(),
            paramB: LivingColonistCount,
            focusKind: InspectionTargetKind.Structure,
            focusEntityId: bp.Id,
            focusX: bx + 0.5f,
            focusY: by + 0.5f,
            cooldownTicks: 15L);

        failureOutcome = ActionFeedbackOutcome.Succeeded;
        statusLocalizationKey = "CA.Demo.Status.BlueprintPlaced";
        return true;
    }

    private void TopUpBlueprintReservations(Structure2D bp)
    {
        // Only count materials already picked up and carried in Deliver state (ReservedWood was already decremented on pickup).
        int woodCarried = _jobs.CountHaulCarriedForBlueprint(bp.Id, ResourceKind.Wood);
        int woodAccounted = bp.DeliveredWood + bp.ReservedWood + woodCarried;
        if (woodAccounted < bp.RequiredWood)
        {
            int deficit = bp.RequiredWood - woodAccounted;
            int grab = Math.Min(deficit, WoodStockpile);
            if (grab > 0 && _ledger.TryReserveFromAvailable(ResourceKind.Wood, grab, _gameTick, bp.Id, "bp_topup_wood"))
            {
                bp.ReservedWood += grab;
            }
        }

        int stoneCarried = _jobs.CountHaulCarriedForBlueprint(bp.Id, ResourceKind.Stone);
        int stoneAccounted = bp.DeliveredStone + bp.ReservedStone + stoneCarried;
        if (stoneAccounted < bp.RequiredStone)
        {
            int deficit = bp.RequiredStone - stoneAccounted;
            int grab = Math.Min(deficit, StoneStockpile);
            if (grab > 0 && _ledger.TryReserveFromAvailable(ResourceKind.Stone, grab, _gameTick, bp.Id, "bp_topup_stone"))
            {
                bp.ReservedStone += grab;
            }
        }
    }

    private int CountBlueprintsOfKind(StructureKind kind)
    {
        int count = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].IsBlueprint && _structures[i].Kind == kind) count++;
        }

        return count;
    }

    private void BuildValleyTerrain()
    {
        (int fMinX, int fMinY, int fMaxX, int fMaxY) = GetFertileZoneBounds();
        int hubX = (int)MathF.Floor(SettlementCenterX);
        int hubY = (int)MathF.Floor(SettlementCenterY);
        int fordY = hubY;

        for (int y = 0; y < MapHeight; y++)
        {
            int creekCenter = GetCreekCenterTileX(y);
            for (int x = 0; x < MapWidth; x++)
            {
                TerrainKind kind = TerrainKind.Meadow;
                if (Math.Abs(x - creekCenter) <= 1)
                {
                    kind = (y == fordY || y == fordY + 1) ? TerrainKind.ShallowFord : TerrainKind.WaterCreek;
                }
                else if (x >= fMinX && x <= fMaxX && y >= fMinY && y <= fMaxY)
                {
                    kind = TerrainKind.FertileSoil;
                }
                else if (x <= 11 && y <= 12)
                {
                    kind = TerrainKind.StoneRidge;
                }
                else if (x <= 8 || y <= 4 || y >= MapHeight - 6 || x >= creekCenter + 3)
                {
                    kind = TerrainKind.TimberGlade;
                }

                _terrain[(y * MapWidth) + x] = (byte)kind;
            }
        }

        // Central trampled camp earth around Depot, Hearth & Medical Tent
        for (int y = hubY - 1; y <= hubY + 1; y++)
        {
            for (int x = hubX - 4; x <= hubX + 4; x++)
            {
                if (x >= 1 && y >= 1 && x < MapWidth - 1 && y < MapHeight - 1 && GetTerrain(x, y) != TerrainKind.WaterCreek)
                {
                    _terrain[(y * MapWidth) + x] = (byte)TerrainKind.WorkedEarth;
                }
            }
        }
    }

    private void PaintStarterPaths(int hubX, int hubY)
    {
        // North lane to cabins and watchtower
        PaintLineTerrain(hubX, hubY - 1, hubX, Math.Max(5, hubY - 6), TerrainKind.WornPath);
        // Short spur from north lane to starter cabin #1
        PaintLineTerrain(hubX, hubY - 4, hubX - 2, hubY - 4, TerrainKind.WornPath);
        // South garden walk from Hearth toward the sunlit 4x2 crop garden
        PaintLineTerrain(hubX - 3, hubY + 1, hubX - 3, hubY + 2, TerrainKind.WornPath);
        // East lane toward shallow creek ford
        int creekAtHub = GetCreekCenterTileX(hubY);
        PaintLineTerrain(hubX + 4, hubY, creekAtHub - 2, hubY, TerrainKind.WornPath);
    }

    private void PaintLineTerrain(int x0, int y0, int x1, int y1, TerrainKind kind)
    {
        int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        if (steps <= 0) return;
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            int tx = (int)MathF.Round(x0 + ((x1 - x0) * t));
            int ty = (int)MathF.Round(y0 + ((y1 - y0) * t));
            if (tx < 1 || ty < 1 || tx >= MapWidth - 1 || ty >= MapHeight - 1) continue;
            TerrainKind cur = GetTerrain(tx, ty);
            if (cur is TerrainKind.Meadow or TerrainKind.TimberGlade)
            {
                _terrain[(ty * MapWidth) + tx] = (byte)kind;
            }
        }
    }

    private void PopulateResourceNodes(int hubX, int hubY)
    {
        // 1. Timber trees around wooded edges (west, north, south, and east of creek)
        int treesPlaced = 0;
        for (int attempt = 0; attempt < 220 && treesPlaced < 38; attempt++)
        {
            int x = 2 + NextInt(MapWidth - 5);
            int y = 2 + NextInt(MapHeight - 4);
            TerrainKind terrain = GetTerrain(x, y);
            if (terrain is TerrainKind.WaterCreek or TerrainKind.ShallowFord or TerrainKind.FertileSoil or TerrainKind.WorkedEarth or TerrainKind.WornPath) continue;
            if (IsInVillageCore(x, y, hubX, hubY) || IsTileOccupied(x, y)) continue;
            if (terrain == TerrainKind.TimberGlade || attempt > 90)
            {
                AddResourceNode(ResourceNodeKind.TimberTree, x, y, SimulationCatalog.TimberTreeMaxYield);
                treesPlaced++;
            }
        }

        // 2. Finite Stone boulders concentrated in north-west ridge + outer rock outcrops
        int stonesPlaced = 0;
        for (int attempt = 0; attempt < 180 && stonesPlaced < 16; attempt++)
        {
            int x = attempt < 120 ? (2 + NextInt(12)) : (2 + NextInt(MapWidth - 14));
            int y = attempt < 120 ? (2 + NextInt(13)) : (2 + NextInt(MapHeight - 4));
            TerrainKind terrain = GetTerrain(x, y);
            if (terrain is TerrainKind.WaterCreek or TerrainKind.ShallowFord or TerrainKind.FertileSoil or TerrainKind.WorkedEarth or TerrainKind.WornPath) continue;
            if (IsInVillageCore(x, y, hubX, hubY) || IsTileOccupied(x, y)) continue;
            AddResourceNode(ResourceNodeKind.StoneBoulder, x, y, SimulationCatalog.StoneBoulderMaxYield);
            stonesPlaced++;
        }

        // 3. Wild berry bushes near meadow borders and western creek bank
        int berriesPlaced = 0;
        for (int attempt = 0; attempt < 160 && berriesPlaced < 14; attempt++)
        {
            int x = 5 + NextInt(Math.Max(8, MapWidth - 16));
            int y = 3 + NextInt(MapHeight - 6);
            TerrainKind terrain = GetTerrain(x, y);
            if (terrain is TerrainKind.WaterCreek or TerrainKind.ShallowFord or TerrainKind.FertileSoil or TerrainKind.WorkedEarth or TerrainKind.WornPath) continue;
            if (IsInVillageCore(x, y, hubX, hubY) || IsTileOccupied(x, y)) continue;
            AddResourceNode(ResourceNodeKind.WildBerryBush, x, y, SimulationCatalog.WildBerryBushMaxYield);
            berriesPlaced++;
        }
    }

    private void SpawnInhabitants(int count, int hubX, int hubY)
    {
        for (int i = 0; i < count; i++)
        {
            SimulationCatalog.PioneerArchetypeSpec arch = SimulationCatalog.StarterSixArchetypes[i % SimulationCatalog.StarterSixArchetypes.Length];
            string en;
            string ru;
            bool isFemale;
            if (i < SimulationCatalog.StarterSixArchetypes.Length)
            {
                en = arch.NameEn;
                ru = arch.NameRu;
                isFemale = arch.IsFemale;
            }
            else
            {
                int extIdx = (i - SimulationCatalog.StarterSixArchetypes.Length) % SimulationCatalog.ExtendedPioneerNames.Length;
                int cohort = ((i - SimulationCatalog.StarterSixArchetypes.Length) / SimulationCatalog.ExtendedPioneerNames.Length) + 1;
                (string baseEn, string baseRu, bool extFemale) = SimulationCatalog.ExtendedPioneerNames[extIdx];
                en = cohort == 1 ? baseEn : $"{baseEn} {cohort}";
                ru = cohort == 1 ? baseRu : $"{baseRu} {cohort}";
                isFemale = extFemale;
            }

            float angle = (i / (float)Math.Max(1, count)) * 6.283185f;
            float radius = 1.6f + ((i % 3) * 0.85f);
            float rawX = hubX + 0.5f + (MathF.Cos(angle) * radius);
            float rawY = hubY + 0.5f + (MathF.Sin(angle) * radius);
            GridTile walkable = _navigation.FindNearestWalkableTile(rawX, rawY);

            var skills = new PioneerSkills
            {
                Gathering = arch.GatheringSkill,
                Farming = arch.FarmingSkill,
                Cooking = arch.CookingSkill,
                Construction = arch.ConstructionSkill,
                Medical = arch.MedicalSkill,
                Defense = arch.DefenseSkill,
            };

            var pawn = new Inhabitant2D
            {
                PawnId = 1000 + i,
                NameKey = $"pioneer_{i}",
                DisplayNameEn = en,
                DisplayNameRu = ru,
                IsFemale = isFemale,
                RoleTitleKey = arch.RoleTitleKey,
                RoleColorIndex = arch.RoleColorIndex,
                X = walkable.X + 0.5f,
                Y = walkable.Y + 0.5f,
                TargetX = walkable.X + 0.5f,
                TargetY = walkable.Y + 0.5f,
                IsLiving = true,
                CanDoctor = skills.Medical >= 5,
                CanCook = skills.Cooking >= 5,
                CanConstruct = skills.Construction >= 5,
                CanGrow = skills.Farming >= 5,
                CanFight = skills.Defense >= 4,
                Skills = skills,
                TraitPrimary = arch.TraitPrimary,
                TraitSecondary = arch.TraitSecondary,
                Health = 1.0f,
                Hunger = 0.72f + (NextFloat() * 0.22f),
                Energy = 0.78f + (NextFloat() * 0.18f),
                Mood = 0.74f + (NextFloat() * 0.14f),
                Social = 0.70f + (NextFloat() * 0.22f),
            };
            pawn.AppendPersonalHistory(0L, "CA.History.Founded");
            _inhabitants.Add(pawn);
        }
    }

    private void EnsureReachableStart(int hubX, int hubY)
    {
        GridTile origin = _navigation.FindNearestWalkableTile(hubX + 0.5f, hubY + 1.5f);
        StartReachabilityReport report = _navigation.ValidateStartReachability(origin, _inhabitants, _structures, _resourceNodes);
        if (!report.IsValid)
        {
            // Clear any randomly spawned blocking resource node directly adjacent to a starter structure
            for (int i = _resourceNodes.Count - 1; i >= 0; i--)
            {
                ResourceNode2D n = _resourceNodes[i];
                for (int s = 0; s < _structures.Count; s++)
                {
                    if (Math.Abs(n.TileX - _structures[s].TileX) <= 1 && Math.Abs(n.TileY - _structures[s].TileY) <= 1)
                    {
                        _resourceNodes.RemoveAt(i);
                        break;
                    }
                }
            }

            // Guarantee minimum reachable nodes near camp on west side of creek if sparse
            int safeX = Math.Max(4, hubX - 10);
            int safeY = Math.Max(4, hubY - 2);
            for (int k = 0; k < 6 && report.ReachableTimberNodes < 6; k++)
            {
                if (TryFindOpenTileNear(safeX, safeY + k, preferFertile: false, out int tx, out int ty))
                {
                    AddResourceNode(ResourceNodeKind.TimberTree, tx, ty, SimulationCatalog.TimberTreeMaxYield);
                }
            }

            for (int k = 0; k < 4 && report.ReachableStoneNodes < 4; k++)
            {
                if (TryFindOpenTileNear(safeX, Math.Max(4, hubY - 8 + k), preferFertile: false, out int sx, out int sy))
                {
                    AddResourceNode(ResourceNodeKind.StoneBoulder, sx, sy, SimulationCatalog.StoneBoulderMaxYield);
                }
            }

            for (int k = 0; k < 4 && report.ReachableBerryNodes < 3; k++)
            {
                if (TryFindOpenTileNear(hubX + 6, hubY + 3 + k, preferFertile: false, out int bx, out int by))
                {
                    AddResourceNode(ResourceNodeKind.WildBerryBush, bx, by, SimulationCatalog.WildBerryBushMaxYield);
                }
            }

            RebuildNavigationGrid();
            origin = _navigation.FindNearestWalkableTile(hubX + 0.5f, hubY + 1.5f);
            report = _navigation.ValidateStartReachability(origin, _inhabitants, _structures, _resourceNodes);
        }

        LastStartReachability = report;
    }

    private void SyncRosterScratch()
    {
        if (_rosterScratch.Length != _inhabitants.Count)
        {
            _rosterScratch = new PawnObservationSample[_inhabitants.Count];
        }

        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            _rosterScratch[i] = new PawnObservationSample(
                PawnId: p.PawnId,
                IsLivingColonist: p.IsLiving,
                IsBleedingCritically: p.IsBleedingCritically,
                NeedsMedicalTending: p.NeedsMedicalTending,
                CanDoctor: p.CanDoctor,
                CanCook: p.CanCook,
                CanConstruct: p.CanConstruct,
                CanGrow: p.CanGrow,
                CanFight: p.CanFight,
                MoodNormalized: p.Mood);
        }
    }

    private void AddStructure(StructureKind kind, int x, int y, bool isBlueprint, float initialGrowth = 0.0f, bool isSown = true)
    {
        _structures.Add(new Structure2D
        {
            Id = _nextEntityId++,
            Kind = kind,
            TileX = x,
            TileY = y,
            IsBlueprint = isBlueprint,
            BuildProgress = isBlueprint ? 0.0f : 1.0f,
            Integrity = 1.0f,
            GrowthProgress = initialGrowth,
            IsSown = isSown,
        });
    }

    private void AddResourceNode(ResourceNodeKind kind, int x, int y, int yieldAmount)
    {
        _resourceNodes.Add(new ResourceNode2D
        {
            Id = _nextEntityId++,
            Kind = kind,
            TileX = x,
            TileY = y,
            RemainingYield = yieldAmount,
            MaxYield = yieldAmount,
            DepletedAtTick = -1L,
        });
    }

    private void SpawnCue(float wx, float wy, uint colorArgb, string labelKey, int amount)
    {
        _floatingCues[_cueCursor] = new FloatingCue2D
        {
            Active = true,
            WorldX = wx,
            WorldY = wy,
            RemainingTicks = 42,
            ColorArgb = colorArgb,
            LabelKey = labelKey,
            NumericAmount = amount,
        };
        _cueCursor = (_cueCursor + 1) % _floatingCues.Length;
    }

    private bool IsInVillageCore(int x, int y, int hubX, int hubY) =>
        Math.Abs(x - hubX) <= 6 && Math.Abs(y - hubY) <= 5;

    private bool HasStructureAt(int x, int y)
    {
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].TileX == x && _structures[i].TileY == y) return true;
        }

        return false;
    }

    private bool HasInhabitantOnTile(int x, int y)
    {
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (!p.IsLiving) continue;
            if ((int)MathF.Floor(p.X) == x && (int)MathF.Floor(p.Y) == y) return true;
        }

        return false;
    }

    private bool IsTileOccupied(int x, int y)
    {
        if (HasStructureAt(x, y)) return true;
        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            if (_resourceNodes[i].TileX == x && _resourceNodes[i].TileY == y) return true;
        }

        return false;
    }

    private bool HasFireAt(int x, int y)
    {
        for (int i = 0; i < _fires.Count; i++)
        {
            if (_fires[i].TileX == x && _fires[i].TileY == y) return true;
        }

        return false;
    }

    private bool TryFindOpenTileNear(int anchorX, int anchorY, bool preferFertile, out int outX, out int outY)
    {
        int maxRadius = Math.Min(16, Math.Max(MapWidth, MapHeight) / 2);
        for (int radius = 1; radius <= maxRadius; radius++)
        {
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (Math.Abs(dx) != radius && Math.Abs(dy) != radius) continue;
                    int cx = anchorX + dx;
                    int cy = anchorY + dy;
                    if (cx < 3 || cy < 3 || cx >= MapWidth - 5 || cy >= MapHeight - 3) continue;

                    TerrainKind terrain = GetTerrain(cx, cy);
                    if (!SimulationCatalog.IsTerrainWalkable(terrain) || terrain == TerrainKind.ShallowFord || IsTileOccupied(cx, cy)) continue;
                    if (preferFertile && radius <= 6 && terrain != TerrainKind.FertileSoil) continue;
                    if (!preferFertile && terrain == TerrainKind.FertileSoil && radius <= 8) continue;
                    if (!preferFertile && terrain == TerrainKind.WornPath && radius <= 6) continue;

                    // Keep a 1-tile walking gap around solid non-crop structures so doors are never sealed shut
                    if (!preferFertile && HasAdjacentSolidStructure(cx, cy)) continue;

                    outX = cx;
                    outY = cy;
                    return true;
                }
            }
        }

        outX = anchorX;
        outY = anchorY;
        return false;
    }

    private bool HasAdjacentSolidStructure(int x, int y)
    {
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind == StructureKind.CropPlot) continue;
            if (Math.Abs(s.TileX - x) <= 1 && Math.Abs(s.TileY - y) <= 1) return true;
        }

        return false;
    }

    private bool TryFindBuildSlot(int anchorX, int anchorY, bool perimeter, out int outX, out int outY)
    {
        if (perimeter)
        {
            int hubX = (int)MathF.Floor(SettlementCenterX);
            int hubY = (int)MathF.Floor(SettlementCenterY);
            int[,] towerOffsets =
            {
                { -9, -8 }, { -9, 0 }, { -9, 8 }, { 0, 11 }, { 9, -8 }, { 9, 0 }, { 9, 8 }, { -4, -9 }, { 5, -9 },
            };
            for (int i = 0; i < towerOffsets.GetLength(0); i++)
            {
                int tx = Math.Clamp(hubX + towerOffsets[i, 0], 3, MapWidth - 6);
                int ty = Math.Clamp(hubY + towerOffsets[i, 1], 3, MapHeight - 4);
                TerrainKind t = GetTerrain(tx, ty);
                if (!IsTileOccupied(tx, ty) && SimulationCatalog.IsTerrainWalkable(t) && t != TerrainKind.ShallowFord && !HasAdjacentSolidStructure(tx, ty))
                {
                    outX = tx;
                    outY = ty;
                    return true;
                }
            }
        }

        return TryFindOpenTileNear(anchorX, anchorY, preferFertile: false, out outX, out outY);
    }

    private uint NextUInt()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x == 0 ? 0x12345678U : x;
        return _rngState;
    }

    private int NextInt(int exclusiveMax) => exclusiveMax <= 1 ? 0 : (int)(NextUInt() % (uint)exclusiveMax);
    private float NextFloat() => (NextUInt() & 0x00FFFFFFU) / 16777216.0f;

    private static void MoveToward(float x, float y, float tx, float ty, float step, out float nx, out float ny)
    {
        float dx = tx - x;
        float dy = ty - y;
        float distSq = (dx * dx) + (dy * dy);
        if (distSq <= step * step || distSq < 0.0001f)
        {
            nx = tx;
            ny = ty;
            return;
        }

        float inv = step / MathF.Sqrt(distSq);
        nx = x + (dx * inv);
        ny = y + (dy * inv);
    }

    private static float Distance(float ax, float ay, float bx, float by)
    {
        float dx = ax - bx;
        float dy = ay - by;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }
}
