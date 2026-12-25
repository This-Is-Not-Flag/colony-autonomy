using System;
using System.Collections.Generic;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Simulation2D;

/// <summary>
/// Original clean-room 2D settlement simulation implementing Colony Autonomy's real
/// <see cref="IGameWorldReader"/>, <see cref="IMainThreadActionSink"/>, <see cref="IPort17RuntimeBridge"/>,
/// and <see cref="ISaveStatePersistenceBridge"/> ports so the standalone Android prototype runs directly on
/// <see cref="ColonyAutonomy.Core"/>, <see cref="ColonyAutonomy.Adapter"/>, and <see cref="ColonyAutonomy.Observer"/>.
/// </summary>
public sealed class ColonySettlement2D : IGameWorldReader, IMainThreadActionSink, IPort17RuntimeBridge, ISaveStatePersistenceBridge
{
    public const int DefaultWidth = 32;
    public const int DefaultHeight = 24;
    public const int ShelterCabinMaterialCost = 40;
    public const int WatchtowerMaterialCost = 45;
    public const int MaxActiveFires = 8;
    public const int MaxActiveRaiders = 6;
    public const int FloatingCueCapacity = 24;

    private static readonly (string En, string Ru)[] PioneerNames =
    [
        ("Elena", "Елена"),
        ("Tarek", "Тарек"),
        ("Nora", "Нора"),
        ("Bram", "Брам"),
        ("Mila", "Мила"),
        ("Soren", "Сорен"),
        ("Anya", "Аня"),
        ("Kael", "Каэль"),
        ("Vera", "Вера"),
        ("Orin", "Орин"),
        ("Lina", "Лина"),
        ("Dax", "Дакс"),
        ("Iris", "Ирис"),
        ("Marek", "Марек"),
        ("Tessa", "Тесса"),
        ("Lukas", "Лукас"),
    ];

    private readonly IncrementalColonistObserver _observer = new();
    private readonly Dictionary<string, string> _modPersistence = new(StringComparer.Ordinal);
    private readonly List<Inhabitant2D> _inhabitants = new(64);
    private readonly List<Structure2D> _structures = new(96);
    private readonly List<ResourceNode2D> _resourceNodes = new(64);
    private readonly List<FireHazard2D> _fires = new(MaxActiveFires);
    private readonly List<Raider2D> _raiders = new(MaxActiveRaiders);
    private readonly FloatingCue2D[] _floatingCues = new FloatingCue2D[FloatingCueCapacity];
    private readonly ColonyChronicle _chronicle = new();
    private bool _foodShortageActive;

    private byte[] _terrain = new byte[DefaultWidth * DefaultHeight];
    private PawnObservationSample[] _rosterScratch = [];
    private int _cueCursor;
    private int _nextEntityId = 1;
    private int _regrowCounterTicks;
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

    public int CookedMeals { get; set; }
    public float RawFoodNutrition { get; set; }
    public int MedicineUnits { get; set; }
    public int WoodStockpile { get; set; }
    public int StoneStockpile { get; set; }
    public int TotalBuildingMaterials => WoodStockpile + StoneStockpile;
    public int ActiveMealBills { get; set; }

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
        _regrowCounterTicks = 0;

        _inhabitants.Clear();
        _structures.Clear();
        _resourceNodes.Clear();
        _fires.Clear();
        _raiders.Clear();
        Array.Clear(_floatingCues, 0, _floatingCues.Length);
        _modPersistence.Clear();

        TotalAcceptedActions = 0;
        TotalRejectedActions = 0;
        TotalFiresExtinguished = 0;
        TotalWoundsTended = 0;
        TotalStructuresBuilt = 0;
        TotalRaidersRepelled = 0;
        TotalResourcesGathered = 0;
        CiviliansSheltered = false;
        DefendersDrafted = false;
        ActiveWorkFocus = WorkFocusTarget.None;
        ManualWorkDirective = WorkDirectiveOverride.Auto;

        BuildTerrain();
        int popCount = GetColonistCountForPreset(preset);

        // Core settlement hub structures
        AddStructure(StructureKind.StockpileDepot, 15, 11, isBlueprint: false);
        AddStructure(StructureKind.HearthKitchen, 13, 11, isBlueprint: false);
        AddStructure(StructureKind.MedicalTent, 17, 11, isBlueprint: false);

        // Initial fertile crop plots south-west of hearth
        AddStructure(StructureKind.CropPlot, 10, 14, isBlueprint: false, initialGrowth: 0.45f);
        AddStructure(StructureKind.CropPlot, 11, 14, isBlueprint: false, initialGrowth: 0.70f);
        AddStructure(StructureKind.CropPlot, 12, 14, isBlueprint: false, initialGrowth: 0.25f);
        if (popCount >= 15)
        {
            AddStructure(StructureKind.CropPlot, 10, 15, isBlueprint: false, initialGrowth: 0.55f);
            AddStructure(StructureKind.CropPlot, 11, 15, isBlueprint: false, initialGrowth: 0.35f);
            AddStructure(StructureKind.CropPlot, 12, 15, isBlueprint: false, initialGrowth: 0.60f);
        }

        // Starter shelter cabins (deliberately below bed capacity so autonomous construction activates visibly!)
        int starterCabins = popCount <= 6 ? 1 : Math.Max(2, (popCount / 3) - 1);
        int[,] cabinSlots =
        {
            { 12, 8 }, { 15, 8 }, { 18, 8 }, { 12, 6 }, { 15, 6 }, { 18, 6 },
            { 20, 8 }, { 20, 11 }, { 20, 14 }, { 9, 8 }, { 9, 11 }, { 14, 15 },
            { 16, 15 }, { 18, 15 }, { 22, 8 }, { 22, 11 }, { 22, 14 }, { 7, 8 },
            { 7, 11 }, { 7, 14 }, { 10, 6 }, { 20, 6 }, { 12, 17 }, { 15, 17 },
        };
        int maxCabinsToPlace = Math.Min(starterCabins, cabinSlots.GetLength(0));
        for (int i = 0; i < maxCabinsToPlace; i++)
        {
            AddStructure(StructureKind.ShelterCabin, cabinSlots[i, 0], cabinSlots[i, 1], isBlueprint: false);
        }

        // One initial perimeter watchtower on the north approach
        AddStructure(StructureKind.Watchtower, 15, 4, isBlueprint: false);

        // Initial resource stockpiles (legitimate starting expedition supplies: ~7.5 days of rations so shelter construction leads)
        WoodStockpile = Math.Max(60, popCount * 8);
        StoneStockpile = Math.Max(30, popCount * 4);
        CookedMeals = Math.Max(28, popCount * 6);
        RawFoodNutrition = Math.Max(36.0f, popCount * 6.0f);
        MedicineUnits = Math.Max(6, popCount);
        ActiveMealBills = 1;

        PopulateResourceNodes();
        SpawnInhabitants(popCount);

        _rosterScratch = new PawnObservationSample[_inhabitants.Count];
        SyncRosterScratch();
        PrimeObserverFullCycle();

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
            focusX: 15.5f,
            focusY: 11.5f,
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

    public int CountEnclosedBeds(bool includeBlueprints = false)
    {
        int beds = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind == StructureKind.ShelterCabin && (!s.IsBlueprint || includeBlueprints))
            {
                beds += 2;
            }
        }

        return beds;
    }

    public int CountPendingBlueprints()
    {
        int count = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].IsBlueprint)
            {
                count++;
            }
        }

        return count;
    }

    public int CountCompletedWatchtowers()
    {
        int count = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind == StructureKind.Watchtower && !s.IsBlueprint)
            {
                count++;
            }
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
        if (_raiders.Count == 0)
        {
            return 0.0f;
        }

        float totalHealth = 0.0f;
        for (int i = 0; i < _raiders.Count; i++)
        {
            totalHealth += Math.Max(0.0f, _raiders[i].Health);
        }

        return Math.Clamp(totalHealth / Math.Max(2.0f, _inhabitants.Count * 0.35f), 0.15f, 1.0f);
    }

    public int CountBleedingColonists()
    {
        int count = 0;
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (p.IsLiving && p.IsBleedingCritically)
            {
                count++;
            }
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

    /// <summary>Triggers a real fire outbreak inside the settlement (legitimate crisis test for observer autonomy).</summary>
    public FireHazard2D TriggerFireHazard()
    {
        if (_fires.Count >= MaxActiveFires)
        {
            return _fires[0];
        }

        // Prefer a tile near hearth or cabins so the player sees firefighters respond quickly
        int[] candidateXs = [14, 16, 13, 15, 11, 18, 12, 17];
        int[] candidateYs = [12, 10, 9, 13, 12, 10, 10, 13];
        int tx = 14;
        int ty = 12;
        for (int i = 0; i < candidateXs.Length; i++)
        {
            int cx = candidateXs[(i + (int)(_gameTick % candidateXs.Length)) % candidateXs.Length];
            int cy = candidateYs[(i + (int)(_gameTick % candidateYs.Length)) % candidateYs.Length];
            if (!HasFireAt(cx, cy) && GetTerrain(cx, cy) != TerrainKind.WaterCreek)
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

    /// <summary>Spawns perimeter raiders and wounds one inhabitant so defense, sheltering, and doctoring visibly activate.</summary>
    public int TriggerPerimeterRaid()
    {
        int toSpawn = Math.Min(3, MaxActiveRaiders - _raiders.Count);
        for (int i = 0; i < toSpawn; i++)
        {
            float rx = 2.0f + (NextFloat() * 3.0f);
            float ry = 4.0f + (i * 6.5f) + (NextFloat() * 2.0f);
            _raiders.Add(new Raider2D
            {
                Id = _nextEntityId++,
                X = rx,
                Y = Math.Clamp(ry, 2.0f, MapHeight - 3.0f),
                Health = 1.0f,
                TargetX = 15.0f,
                TargetY = 11.0f,
            });
        }

        // Wound one living non-bleeding inhabitant so medical triage visibly runs alongside perimeter defense
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (p.IsLiving && !p.IsBleedingCritically)
            {
                p.IsBleedingCritically = true;
                p.NeedsMedicalTending = true;
                p.Health = Math.Min(p.Health, 0.58f);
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

    /// <summary>Places a legitimate material-costing manual blueprint (used by Observer/Assisted controls).</summary>
    public bool TryPlaceManualBlueprint(StructureKind kind, out string statusLocalizationKey)
    {
        if (kind == StructureKind.CropPlot)
        {
            if (TryFindOpenTileNear(11, 14, preferFertile: true, out int fx, out int fy))
            {
                AddStructure(StructureKind.CropPlot, fx, fy, isBlueprint: false, initialGrowth: 0.05f);
                statusLocalizationKey = "CA.Demo.Status.BlueprintPlaced";
                return true;
            }

            statusLocalizationKey = "CA.Demo.Status.NoBuildSpace";
            return false;
        }

        int cost = kind == StructureKind.Watchtower ? WatchtowerMaterialCost : ShelterCabinMaterialCost;
        if (TotalBuildingMaterials < cost)
        {
            statusLocalizationKey = "CA.Demo.Status.NotEnoughMaterials";
            return false;
        }

        int anchorX = kind == StructureKind.Watchtower ? 8 : 15;
        int anchorY = kind == StructureKind.Watchtower ? 6 : 9;
        bool perimeter = kind == StructureKind.Watchtower;
        if (!TryFindBuildSlot(anchorX, anchorY, perimeter, out int bx, out int by))
        {
            statusLocalizationKey = "CA.Demo.Status.NoBuildSpace";
            return false;
        }

        ConsumeBuildingMaterials(cost);
        AddStructure(kind, bx, by, isBlueprint: true);
        Structure2D placedManual = _structures[_structures.Count - 1];
        _chronicle.Record(
            _gameTick,
            ChroniclePriority.Action,
            ChronicleEventKind.BlueprintPlaced,
            kind == StructureKind.Watchtower ? "CA.Chron.BpTower" : "CA.Chron.BpCabin",
            paramA: kind == StructureKind.Watchtower ? (int)MathF.Round(ComputePerimeterDefenseReadiness() * 100f) : CountEnclosedBeds(),
            paramB: LivingColonistCount,
            focusKind: InspectionTargetKind.Structure,
            focusEntityId: placedManual.Id,
            focusX: bx + 0.5f,
            focusY: by + 0.5f,
            cooldownTicks: 15L);
        statusLocalizationKey = "CA.Demo.Status.BlueprintPlaced";
        return true;
    }

    public bool TrySetInhabitantManualOrder(int pawnId, InhabitantManualOrder order)
    {
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            if (_inhabitants[i].PawnId == pawnId)
            {
                _inhabitants[i].ManualOrder = order;
                _inhabitants[i].AssignedEntityId = -1;
                _inhabitants[i].TaskProgress = 0.0f;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Advances the 2D settlement by one deterministic simulation tick (30 Hz baseline at 1x speed).
    /// When <paramref name="autonomyActive"/> is false (Classic Mode or Emergency Stop), inhabitants only
    /// execute basic personal rest/eating or explicit per-inhabitant manual orders.
    /// </summary>
    public void AdvanceTick(bool autonomyActive)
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

        // 2. Grow crops gently on active CropPlots
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind == StructureKind.CropPlot && !s.IsBlueprint && s.GrowthProgress < 1.0f)
            {
                float rate = GetTerrain(s.TileX, s.TileY) == TerrainKind.FertileSoil ? 0.0022f : 0.0014f;
                s.GrowthProgress = Math.Min(1.0f, s.GrowthProgress + rate);
            }
        }

        // 3. Fire progression (slow spread if left unattended)
        for (int i = 0; i < _fires.Count; i++)
        {
            FireHazard2D fire = _fires[i];
            fire.AgeTicks++;
            fire.Intensity = Math.Min(1.5f, fire.Intensity + 0.0005f);
            if (fire.AgeTicks % 480 == 0 && _fires.Count < MaxActiveFires)
            {
                int nx = Math.Clamp(fire.TileX + (NextInt(3) - 1), 3, MapWidth - 5);
                int ny = Math.Clamp(fire.TileY + (NextInt(3) - 1), 3, MapHeight - 4);
                if (!HasFireAt(nx, ny) && GetTerrain(nx, ny) != TerrainKind.WaterCreek)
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

        // 4. Advance perimeter raiders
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

            // Watchtower arrow defense fires gently if raider enters perimeter
            int completedTowers = CountCompletedWatchtowers();
            if (completedTowers > 0 && (_gameTick % 45 == 0))
            {
                raider.Health -= 0.08f * Math.Min(3, completedTowers);
            }

            MoveToward(raider.X, raider.Y, raider.TargetX, raider.TargetY, 0.042f, out float nx, out float ny);
            raider.X = nx;
            raider.Y = ny;
        }

        if (_raiders.Count == 0 && (DefendersDrafted || CiviliansSheltered))
        {
            DefendersDrafted = false;
            CiviliansSheltered = false;
        }

        // 5. Slow natural regrowth of outer timber/berries so long sessions remain sustainable
        _regrowCounterTicks++;
        if (_regrowCounterTicks >= 900)
        {
            _regrowCounterTicks = 0;
            RegrowDepletedResourceNodeIfNeeded();
        }

        // 6. Step every inhabitant (movement, personal needs, autonomous or manual tasks)
        Structure2D depot = FindPrimaryStructure(StructureKind.StockpileDepot);
        Structure2D hearth = FindPrimaryStructure(StructureKind.HearthKitchen);
        Structure2D medTent = FindPrimaryStructure(StructureKind.MedicalTent);

        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D pawn = _inhabitants[i];
            if (!pawn.IsLiving)
            {
                continue;
            }

            StepInhabitant(pawn, autonomyActive, depot, hearth, medTent);
        }

        // 7. Track genuine food shortage / recovery state transitions for the Chronicle
        int lowMealsThreshold = Math.Max(4, _inhabitants.Count);
        int recoveredMealsThreshold = Math.Max(10, _inhabitants.Count * 2);
        if (!_foodShortageActive && CookedMeals <= lowMealsThreshold)
        {
            _foodShortageActive = true;
            _chronicle.Record(
                _gameTick,
                ChroniclePriority.Critical,
                ChronicleEventKind.FoodShortage,
                "CA.Chron.FoodLow",
                paramA: CookedMeals,
                focusKind: InspectionTargetKind.Structure,
                focusEntityId: hearth.Id,
                focusX: hearth.TileX + 0.5f,
                focusY: hearth.TileY + 0.5f,
                cooldownTicks: 300L);
        }
        else if (_foodShortageActive && CookedMeals >= recoveredMealsThreshold)
        {
            _foodShortageActive = false;
            _chronicle.Record(
                _gameTick,
                ChroniclePriority.Milestone,
                ChronicleEventKind.FoodRecovered,
                "CA.Chron.FoodRecovered",
                paramA: CookedMeals,
                focusKind: InspectionTargetKind.Structure,
                focusEntityId: hearth.Id,
                focusX: hearth.TileX + 0.5f,
                focusY: hearth.TileY + 0.5f,
                cooldownTicks: 300L);
        }
    }

    public SettlementInspectionTarget HitTest(float worldTileX, float worldTileY)
    {
        // 1. Inhabitants first (generous mobile touch hit radius)
        float bestDistSq = 1.15f * 1.15f;
        int bestPawnId = -1;
        float bestX = 0f;
        float bestY = 0f;
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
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

        // 5. Resource nodes
        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            ResourceNode2D n = _resourceNodes[i];
            if (n.RemainingYield <= 0)
            {
                continue;
            }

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
            if (_inhabitants[i].PawnId == pawnId)
            {
                return _inhabitants[i];
            }
        }

        return null;
    }

    public Structure2D? FindStructureById(int id)
    {
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].Id == id)
            {
                return _structures[i];
            }
        }

        return null;
    }

    public ResourceNode2D? FindResourceNodeById(int id)
    {
        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            if (_resourceNodes[i].Id == id)
            {
                return _resourceNodes[i];
            }
        }

        return null;
    }

    public FireHazard2D? FindFireById(int id)
    {
        for (int i = 0; i < _fires.Count; i++)
        {
            if (_fires[i].Id == id)
            {
                return _fires[i];
            }
        }

        return null;
    }

    public Raider2D? FindRaiderById(int id)
    {
        for (int i = 0; i < _raiders.Count; i++)
        {
            if (_raiders[i].Id == id)
            {
                return _raiders[i];
            }
        }

        return null;
    }

    // ---- IGameWorldReader (feeds live 2D settlement metrics into ColonyPlannerEngine!) ----
    public ColonyStateSnapshot CaptureSnapshotSlice(int maxEntitiesToScan)
    {
        SyncRosterScratch();
        int scanned = _observer.ScanSlice(_rosterScratch, maxEntitiesToScan, _gameTick, RealizedToTargetTpsRatio);
        if (!_observer.HasCompletedAtLeastOneCycle)
        {
            PrimeObserverFullCycle(maxEntitiesToScan);
        }

        _generationValue = checked(_generationValue + 1UL);
        int living = Math.Max(1, LivingColonistCount);
        float totalNutrition = (CookedMeals * 0.9f) + RawFoodNutrition;
        float nutritionDays = totalNutrition / (living * 1.6f);

        int cropTiles = 0;
        int cookingStations = 0;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (!s.IsBlueprint)
            {
                if (s.Kind == StructureKind.CropPlot)
                {
                    cropTiles += 6;
                }
                else if (s.Kind == StructureKind.HearthKitchen)
                {
                    cookingStations++;
                }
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
            ObservedValue.Known(RawFoodNutrition, _gameTick),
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

    // ---- IMainThreadActionSink (executes legitimate ColonyPlannerEngine proposals in the 2D settlement!) ----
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
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.ExpandAgricultureTarget:
                int placed = 0;
                int lastCropId = -1;
                int lastFx = 11, lastFy = 14;
                for (int k = 0; k < 2; k++)
                {
                    if (TryFindOpenTileNear(11, 14, preferFertile: true, out int fx, out int fy))
                    {
                        AddStructure(StructureKind.CropPlot, fx, fy, isBlueprint: false, initialGrowth: 0.05f);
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

                TerrainLayoutVersion++;
                int totalCrops = 0;
                for (int i = 0; i < _structures.Count; i++)
                {
                    if (_structures[i].Kind == StructureKind.CropPlot) totalCrops++;
                }

                _chronicle.Record(
                    _gameTick,
                    ChroniclePriority.Action,
                    ChronicleEventKind.CropPlotExpanded,
                    "CA.Chron.CropExpanded",
                    paramA: totalCrops,
                    focusKind: InspectionTargetKind.Structure,
                    focusEntityId: lastCropId,
                    focusX: lastFx + 0.5f,
                    focusY: lastFy + 0.5f);

                ActiveWorkFocus = WorkFocusTarget.Growing;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.BuildBasicShelterBeds:
                if (TotalBuildingMaterials < ShelterCabinMaterialCost)
                {
                    ActiveWorkFocus = WorkFocusTarget.MaterialGathering;
                    _chronicle.Record(
                        _gameTick,
                        ChroniclePriority.Info,
                        ChronicleEventKind.MaterialShortageBlocked,
                        "CA.Chron.MatBlocked",
                        paramA: TotalBuildingMaterials,
                        paramB: ShelterCabinMaterialCost,
                        focusX: 15.5f,
                        focusY: 11.5f,
                        cooldownTicks: 300L);
                    TotalRejectedActions++;
                    return ActionFeedbackOutcome.FailedMissingResources;
                }

                if (!TryFindBuildSlot(15, 9, perimeter: false, out int cx, out int cy))
                {
                    TotalRejectedActions++;
                    return ActionFeedbackOutcome.FailedNoValidPlacement;
                }

                ConsumeBuildingMaterials(ShelterCabinMaterialCost);
                AddStructure(StructureKind.ShelterCabin, cx, cy, isBlueprint: true);
                Structure2D cabinBp = _structures[_structures.Count - 1];
                _chronicle.Record(
                    _gameTick,
                    ChroniclePriority.Action,
                    ChronicleEventKind.BlueprintPlaced,
                    "CA.Chron.BpCabin",
                    paramA: CountEnclosedBeds(),
                    paramB: LivingColonistCount,
                    focusKind: InspectionTargetKind.Structure,
                    focusEntityId: cabinBp.Id,
                    focusX: cx + 0.5f,
                    focusY: cy + 0.5f);
                ActiveWorkFocus = WorkFocusTarget.Construction;
                TotalAcceptedActions++;
                return ActionFeedbackOutcome.Succeeded;

            case CommandKind.BuildDefensivePerimeter:
                if (TotalBuildingMaterials < WatchtowerMaterialCost)
                {
                    ActiveWorkFocus = WorkFocusTarget.MaterialGathering;
                    _chronicle.Record(
                        _gameTick,
                        ChroniclePriority.Info,
                        ChronicleEventKind.MaterialShortageBlocked,
                        "CA.Chron.MatBlocked",
                        paramA: TotalBuildingMaterials,
                        paramB: WatchtowerMaterialCost,
                        focusX: 15.5f,
                        focusY: 11.5f,
                        cooldownTicks: 300L);
                    TotalRejectedActions++;
                    return ActionFeedbackOutcome.FailedMissingResources;
                }

                if (!TryFindBuildSlot(8, 7, perimeter: true, out int tx, out int ty))
                {
                    TotalRejectedActions++;
                    return ActionFeedbackOutcome.FailedNoValidPlacement;
                }

                ConsumeBuildingMaterials(WatchtowerMaterialCost);
                AddStructure(StructureKind.Watchtower, tx, ty, isBlueprint: true);
                Structure2D towerBp = _structures[_structures.Count - 1];
                _chronicle.Record(
                    _gameTick,
                    ChroniclePriority.Action,
                    ChronicleEventKind.BlueprintPlaced,
                    "CA.Chron.BpTower",
                    paramA: (int)MathF.Round(ComputePerimeterDefenseReadiness() * 100f),
                    focusKind: InspectionTargetKind.Structure,
                    focusEntityId: towerBp.Id,
                    focusX: tx + 0.5f,
                    focusY: ty + 0.5f);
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

    // ---- Save / Load Serialization Helpers ----
    public void PopulateSaveDocument(SettlementSaveDocument doc)
    {
        doc.Seed = Seed;
        doc.Preset = Preset;
        doc.WorldId = _worldId.Value;
        doc.MapId = _mapId.Value;
        doc.GameTick = _gameTick;
        doc.GenerationValue = _generationValue;
        doc.MapWidth = MapWidth;
        doc.MapHeight = MapHeight;
        doc.Terrain = (byte[])_terrain.Clone();
        doc.CookedMeals = CookedMeals;
        doc.RawFoodNutrition = RawFoodNutrition;
        doc.MedicineUnits = MedicineUnits;
        doc.WoodStockpile = WoodStockpile;
        doc.StoneStockpile = StoneStockpile;
        doc.ActiveMealBills = ActiveMealBills;
        doc.CiviliansSheltered = CiviliansSheltered;
        doc.DefendersDrafted = DefendersDrafted;
        doc.ActiveWorkFocus = ActiveWorkFocus;
        doc.ManualWorkDirective = ManualWorkDirective;
        doc.TotalFiresExtinguished = TotalFiresExtinguished;
        doc.TotalWoundsTended = TotalWoundsTended;
        doc.TotalStructuresBuilt = TotalStructuresBuilt;
        doc.TotalRaidersRepelled = TotalRaidersRepelled;
        doc.TotalResourcesGathered = TotalResourcesGathered;
        doc.NextEntityId = _nextEntityId;

        doc.Inhabitants = CloneInhabitants(_inhabitants);
        doc.Structures = CloneStructures(_structures);
        doc.ResourceNodes = CloneResourceNodes(_resourceNodes);
        doc.Fires = CloneFires(_fires);
        doc.Raiders = CloneRaiders(_raiders);
        doc.ChronicleEntries = _chronicle.ExportSnapshot();
    }

    public void RestoreFromSaveDocument(SettlementSaveDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.MapWidth < 8 || doc.MapHeight < 8 || doc.Terrain.Length != doc.MapWidth * doc.MapHeight)
        {
            throw new InvalidOperationException("Corrupted or invalid terrain dimensions in SettlementSaveDocument.");
        }

        Seed = doc.Seed;
        Preset = doc.Preset;
        _worldId = new WorldId(doc.WorldId);
        _mapId = new MapId(doc.MapId);
        _gameTick = doc.GameTick;
        _generationValue = doc.GenerationValue;
        MapWidth = doc.MapWidth;
        MapHeight = doc.MapHeight;
        _terrain = (byte[])doc.Terrain.Clone();
        CookedMeals = doc.CookedMeals;
        RawFoodNutrition = doc.RawFoodNutrition;
        MedicineUnits = doc.MedicineUnits;
        WoodStockpile = doc.WoodStockpile;
        StoneStockpile = doc.StoneStockpile;
        ActiveMealBills = doc.ActiveMealBills;
        CiviliansSheltered = doc.CiviliansSheltered;
        DefendersDrafted = doc.DefendersDrafted;
        ActiveWorkFocus = doc.ActiveWorkFocus;
        ManualWorkDirective = doc.ManualWorkDirective;
        TotalFiresExtinguished = doc.TotalFiresExtinguished;
        TotalWoundsTended = doc.TotalWoundsTended;
        TotalStructuresBuilt = doc.TotalStructuresBuilt;
        TotalRaidersRepelled = doc.TotalRaidersRepelled;
        TotalResourcesGathered = doc.TotalResourcesGathered;
        _nextEntityId = Math.Max(1, doc.NextEntityId);

        _inhabitants.Clear();
        _inhabitants.AddRange(CloneInhabitants(doc.Inhabitants));
        _structures.Clear();
        _structures.AddRange(CloneStructures(doc.Structures));
        _resourceNodes.Clear();
        _resourceNodes.AddRange(CloneResourceNodes(doc.ResourceNodes));
        _fires.Clear();
        _fires.AddRange(CloneFires(doc.Fires));
        _raiders.Clear();
        _raiders.AddRange(CloneRaiders(doc.Raiders));
        Array.Clear(_floatingCues, 0, _floatingCues.Length);

        _rosterScratch = new PawnObservationSample[_inhabitants.Count];
        SyncRosterScratch();
        PrimeObserverFullCycle();
        _chronicle.RestoreSnapshot(doc.ChronicleEntries);
        TerrainLayoutVersion++;
    }

    // ---- Internal Simulation Helpers ----
    private void StepInhabitant(
        Inhabitant2D pawn,
        bool autonomyActive,
        Structure2D depot,
        Structure2D hearth,
        Structure2D medTent)
    {
        // Personal metabolism & health decay/recovery
        pawn.Hunger = Math.Max(0.0f, pawn.Hunger - 0.00055f);
        pawn.Energy = Math.Max(0.0f, pawn.Energy - 0.00028f);

        if (pawn.IsBleedingCritically)
        {
            pawn.Health = Math.Max(0.15f, pawn.Health - 0.00045f);
            pawn.Mood = Math.Max(0.18f, pawn.Mood - 0.0003f);
        }
        else if (pawn.Health < 1.0f)
        {
            pawn.Health = Math.Min(1.0f, pawn.Health + 0.00035f);
        }

        // Eat legitimately from stockpile when hungry
        if (pawn.Hunger < 0.30f)
        {
            if (CookedMeals > 0)
            {
                CookedMeals--;
                pawn.Hunger = 0.96f;
                pawn.Mood = Math.Min(1.0f, pawn.Mood + 0.04f);
            }
            else if (RawFoodNutrition >= 0.8f)
            {
                RawFoodNutrition = Math.Max(0.0f, RawFoodNutrition - 0.8f);
                pawn.Hunger = 0.78f;
            }
            else
            {
                pawn.Mood = Math.Max(0.20f, pawn.Mood - 0.0005f);
            }
        }

        // 0. If carrying cargo, haul it back to StockpileDepot first!
        if (pawn.CarriedCargo != CargoKind.None && pawn.CarriedAmount > 0)
        {
            pawn.Activity = InhabitantActivity.Hauling;
            pawn.TargetX = depot.TileX + 0.5f;
            pawn.TargetY = depot.TileY + 0.5f;
            if (StepMoveToTarget(pawn, 0.095f))
            {
                DepositCargo(pawn);
            }

            return;
        }

        // 1. Personal Rest / Heal manual order OR low energy resting
        if (pawn.ManualOrder == InhabitantManualOrder.RestAndHeal || pawn.Energy < 0.16f)
        {
            Structure2D restTarget = pawn.IsBleedingCritically ? medTent : FindNearestBuiltStructure(StructureKind.ShelterCabin, pawn.X, pawn.Y) ?? depot;
            pawn.Activity = InhabitantActivity.Resting;
            pawn.TargetX = restTarget.TileX + 0.5f;
            pawn.TargetY = restTarget.TileY + 0.5f;
            if (StepMoveToTarget(pawn, 0.075f))
            {
                pawn.Energy = Math.Min(1.0f, pawn.Energy + 0.008f);
                if (pawn.Energy >= 0.92f && pawn.ManualOrder != InhabitantManualOrder.RestAndHeal)
                {
                    pawn.Activity = InhabitantActivity.Idle;
                }
            }

            return;
        }

        // 2. If autonomy is OFF (Classic mode or Emergency Stop) and pawn has no manual focus, wander gently near camp
        if (!autonomyActive && pawn.ManualOrder == InhabitantManualOrder.Autonomous)
        {
            StepIdleWander(pawn, depot);
            return;
        }

        // 3. CRITICAL EMERGENCY: Active fire extinguishing
        if (_fires.Count > 0 && (ActiveWorkFocus == WorkFocusTarget.Firefighting || _fires.Count >= 1) && pawn.ManualOrder == InhabitantManualOrder.Autonomous)
        {
            FireHazard2D? nearestFire = FindNearestFire(pawn.X, pawn.Y);
            if (nearestFire is not null && (ActiveWorkFocus == WorkFocusTarget.Firefighting || pawn.PawnId % 2 == 0))
            {
                pawn.Activity = InhabitantActivity.ExtinguishingFire;
                pawn.TargetX = nearestFire.TileX + 0.5f;
                pawn.TargetY = nearestFire.TileY + 0.5f;
                if (StepMoveToTarget(pawn, 0.12f))
                {
                    nearestFire.Intensity -= 0.025f;
                    pawn.TaskProgress = Math.Clamp(1.0f - nearestFire.Intensity, 0.0f, 1.0f);
                    if (nearestFire.Intensity <= 0.0f)
                    {
                        SpawnCue(nearestFire.TileX + 0.5f, nearestFire.TileY + 0.5f, 0xFF4FC3F7, "CA.Demo.Cue.FireOut", 1);
                        float fx = nearestFire.TileX + 0.5f;
                        float fy = nearestFire.TileY + 0.5f;
                        _fires.Remove(nearestFire);
                        TotalFiresExtinguished++;
                        _chronicle.Record(
                            _gameTick,
                            ChroniclePriority.Milestone,
                            ChronicleEventKind.FireExtinguished,
                            "CA.Chron.FireOut",
                            paramA: TotalFiresExtinguished,
                            focusX: fx,
                            focusY: fy,
                            cooldownTicks: 20L);
                        pawn.TaskProgress = 0.0f;
                        pawn.Activity = InhabitantActivity.Idle;
                    }
                }

                return;
            }
        }

        // 4. CRITICAL EMERGENCY: Medical triage for bleeding inhabitants
        if (pawn.CanDoctor && CountBleedingColonists() > 0 && !pawn.IsBleedingCritically)
        {
            Inhabitant2D? patient = FindNearestBleedingInhabitant(pawn.X, pawn.Y, pawn.PawnId);
            if (patient is not null)
            {
                pawn.Activity = InhabitantActivity.TendingWounded;
                pawn.TargetX = patient.X;
                pawn.TargetY = patient.Y;
                if (StepMoveToTarget(pawn, 0.115f))
                {
                    pawn.TaskProgress += 0.025f;
                    if (pawn.TaskProgress >= 1.0f)
                    {
                        pawn.TaskProgress = 0.0f;
                        patient.IsBleedingCritically = false;
                        patient.NeedsMedicalTending = false;
                        patient.Health = Math.Min(1.0f, patient.Health + 0.30f);
                        if (MedicineUnits > 0)
                        {
                            MedicineUnits--;
                        }

                        TotalWoundsTended++;
                        SpawnCue(patient.X, patient.Y, 0xFF81C784, "CA.Demo.Cue.Tended", 1);
                        _chronicle.Record(
                            _gameTick,
                            ChroniclePriority.Milestone,
                            ChronicleEventKind.ColonistTended,
                            "CA.Chron.Tended",
                            paramA: TotalWoundsTended,
                            focusKind: InspectionTargetKind.Inhabitant,
                            focusEntityId: patient.PawnId,
                            focusX: patient.X,
                            focusY: patient.Y,
                            cooldownTicks: 20L);
                    }
                }

                return;
            }
        }

        // 5. CRITICAL EMERGENCY: Perimeter raid defense & civilian sheltering
        if (_raiders.Count > 0)
        {
            if ((DefendersDrafted || ManualWorkDirective == WorkDirectiveOverride.DefendPerimeter || ActiveWorkFocus == WorkFocusTarget.None) && pawn.CanFight && !pawn.IsBleedingCritically)
            {
                Raider2D? raider = FindNearestRaider(pawn.X, pawn.Y);
                if (raider is not null)
                {
                    pawn.Activity = InhabitantActivity.Defending;
                    pawn.TargetX = raider.X;
                    pawn.TargetY = raider.Y;
                    if (StepMoveToTarget(pawn, 0.115f))
                    {
                        raider.Health -= 0.032f;
                        pawn.TaskProgress = Math.Clamp(1.0f - raider.Health, 0.0f, 1.0f);
                    }

                    return;
                }
            }
            else if (CiviliansSheltered)
            {
                Structure2D safe = FindNearestBuiltStructure(StructureKind.ShelterCabin, pawn.X, pawn.Y) ?? depot;
                pawn.Activity = InhabitantActivity.Sheltering;
                pawn.TargetX = safe.TileX + 0.5f;
                pawn.TargetY = safe.TileY + 0.5f;
                StepMoveToTarget(pawn, 0.10f);
                return;
            }
        }

        // 6. Individual manual focus orders (from Tap-to-Inspect card)
        if (pawn.ManualOrder == InhabitantManualOrder.FocusGather)
        {
            StepGatherNearestResource(pawn, preferFood: false);
            return;
        }

        if (pawn.ManualOrder == InhabitantManualOrder.FocusBuild)
        {
            Structure2D? bpManual = FindNearestBlueprint(pawn.X, pawn.Y);
            if (bpManual is not null)
            {
                StepConstructBlueprint(pawn, bpManual);
                return;
            }

            StepGatherNearestResource(pawn, preferFood: false);
            return;
        }

        // 7. Observer-wide work directive overrides
        if (ManualWorkDirective == WorkDirectiveOverride.GatherMaterials)
        {
            StepGatherNearestResource(pawn, preferFood: false);
            return;
        }

        if (ManualWorkDirective == WorkDirectiveOverride.BuildStructures)
        {
            Structure2D? bpDir = FindNearestBlueprint(pawn.X, pawn.Y);
            if (bpDir is not null)
            {
                StepConstructBlueprint(pawn, bpDir);
                return;
            }

            StepGatherNearestResource(pawn, preferFood: false);
            return;
        }

        if (ManualWorkDirective == WorkDirectiveOverride.FarmAndCook)
        {
            if (pawn.CanCook && RawFoodNutrition >= 0.5f)
            {
                StepCookAtHearth(pawn, hearth);
                return;
            }

            if (StepFarmOrHarvestCrop(pawn))
            {
                return;
            }

            StepGatherNearestResource(pawn, preferFood: true);
            return;
        }

        if (ManualWorkDirective == WorkDirectiveOverride.DefendPerimeter)
        {
            Structure2D? tower = FindNearestBuiltStructure(StructureKind.Watchtower, pawn.X, pawn.Y);
            if (tower is not null)
            {
                pawn.Activity = InhabitantActivity.Defending;
                pawn.TargetX = tower.TileX + 0.5f;
                pawn.TargetY = tower.TileY + 0.5f;
                StepMoveToTarget(pawn, 0.085f);
                return;
            }
        }

        // 8. Normal autonomous role & planner work-focus execution
        // 8a. Construct blueprints when any exist and pawn can construct (or planner focused construction)
        Structure2D? blueprint = FindNearestBlueprint(pawn.X, pawn.Y);
        if (blueprint is not null && (pawn.CanConstruct || ActiveWorkFocus == WorkFocusTarget.Construction))
        {
            StepConstructBlueprint(pawn, blueprint);
            return;
        }

        // 8b. Cooking meals when meals are below target buffer and raw food is available
        int desiredMeals = Math.Max(8, _inhabitants.Count * 3);
        if (pawn.CanCook && ActiveMealBills > 0 && RawFoodNutrition >= 0.5f &&
            (CookedMeals < desiredMeals || ActiveWorkFocus == WorkFocusTarget.Cooking))
        {
            StepCookAtHearth(pawn, hearth);
            return;
        }

        // 8c. Farming / harvesting crops (specialized growers + when crops are ripe, so others visibly gather timber/stone!)
        bool isDedicatedGrower = pawn.CanGrow && (pawn.PawnId % 3 == 0);
        if ((isDedicatedGrower || (pawn.CanGrow && ActiveWorkFocus == WorkFocusTarget.Growing && pawn.PawnId % 2 == 0)) &&
            StepFarmOrHarvestCrop(pawn))
        {
            return;
        }

        // 8d. Gathering wood, stone, or wild berries so settlement actively harvests surrounding resources
        bool needFood = RawFoodNutrition < _inhabitants.Count * 2.2f;
        if (ActiveWorkFocus == WorkFocusTarget.MaterialGathering || TotalBuildingMaterials < 240 || needFood || pawn.PawnId % 2 == 1)
        {
            StepGatherNearestResource(pawn, preferFood: needFood && (pawn.PawnId % 3 == 2));
            return;
        }

        // 8e. Fallback calm patrol / tending
        StepIdleWander(pawn, depot);
    }

    private void StepConstructBlueprint(Inhabitant2D pawn, Structure2D blueprint)
    {
        pawn.Activity = InhabitantActivity.Building;
        pawn.TargetX = blueprint.TileX + 0.5f;
        pawn.TargetY = blueprint.TileY + 0.5f;
        if (StepMoveToTarget(pawn, 0.095f))
        {
            float speed = pawn.CanConstruct ? 0.015f : 0.009f;
            blueprint.BuildProgress = Math.Min(1.0f, blueprint.BuildProgress + speed);
            pawn.TaskProgress = blueprint.BuildProgress;
            if (blueprint.BuildProgress >= 1.0f)
            {
                blueprint.IsBlueprint = false;
                blueprint.Integrity = 1.0f;
                TotalStructuresBuilt++;
                TerrainLayoutVersion++;
                pawn.TaskProgress = 0.0f;
                pawn.Mood = Math.Min(1.0f, pawn.Mood + 0.05f);
                SpawnCue(blueprint.TileX + 0.5f, blueprint.TileY + 0.5f, 0xFFFFD54F, "CA.Demo.Cue.Built", 1);
                bool isTower = blueprint.Kind == StructureKind.Watchtower;
                _chronicle.Record(
                    _gameTick,
                    ChroniclePriority.Milestone,
                    ChronicleEventKind.StructureCompleted,
                    isTower ? "CA.Chron.BuiltTower" : "CA.Chron.BuiltCabin",
                    paramA: isTower ? (int)MathF.Round(ComputePerimeterDefenseReadiness() * 100f) : CountEnclosedBeds(),
                    paramB: LivingColonistCount,
                    focusKind: InspectionTargetKind.Structure,
                    focusEntityId: blueprint.Id,
                    focusX: blueprint.TileX + 0.5f,
                    focusY: blueprint.TileY + 0.5f,
                    cooldownTicks: 10L);
            }
        }
    }

    private void StepCookAtHearth(Inhabitant2D pawn, Structure2D hearth)
    {
        pawn.Activity = InhabitantActivity.Cooking;
        pawn.TargetX = hearth.TileX + 0.5f;
        pawn.TargetY = hearth.TileY + 0.5f;
        if (StepMoveToTarget(pawn, 0.09f))
        {
            pawn.TaskProgress += 0.022f;
            if (pawn.TaskProgress >= 1.0f && RawFoodNutrition >= 0.5f)
            {
                pawn.TaskProgress = 0.0f;
                int batch = Math.Min(2, (int)(RawFoodNutrition / 0.5f));
                if (batch > 0)
                {
                    RawFoodNutrition = Math.Max(0.0f, RawFoodNutrition - (batch * 0.5f));
                    CookedMeals += batch;
                    SpawnCue(hearth.TileX + 0.5f, hearth.TileY + 0.3f, 0xFFFFB74D, "CA.Demo.Cue.Meals", batch);
                }
            }
        }
    }

    private bool StepFarmOrHarvestCrop(Inhabitant2D pawn)
    {
        Structure2D? bestPlot = null;
        float bestScore = -1.0f;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind != StructureKind.CropPlot || s.IsBlueprint)
            {
                continue;
            }

            float dist = Distance(pawn.X, pawn.Y, s.TileX + 0.5f, s.TileY + 0.5f);
            float score = (s.GrowthProgress * 3.0f) - (dist * 0.08f);
            if (score > bestScore)
            {
                bestScore = score;
                bestPlot = s;
            }
        }

        if (bestPlot is null)
        {
            return false;
        }

        pawn.Activity = InhabitantActivity.Farming;
        pawn.TargetX = bestPlot.TileX + 0.5f;
        pawn.TargetY = bestPlot.TileY + 0.5f;
        if (StepMoveToTarget(pawn, 0.09f))
        {
            if (bestPlot.GrowthProgress >= 0.95f)
            {
                bestPlot.GrowthProgress = 0.08f;
                pawn.CarriedCargo = CargoKind.RawFood;
                pawn.CarriedAmount = 4;
                pawn.TaskProgress = 0.0f;
            }
            else
            {
                bestPlot.GrowthProgress = Math.Min(1.0f, bestPlot.GrowthProgress + 0.012f);
                pawn.TaskProgress = bestPlot.GrowthProgress;
            }
        }

        return true;
    }

    private void StepGatherNearestResource(Inhabitant2D pawn, bool preferFood)
    {
        ResourceNode2D? target = FindBestResourceNode(pawn.X, pawn.Y, preferFood);
        if (target is null)
        {
            pawn.Activity = InhabitantActivity.Idle;
            return;
        }

        pawn.Activity = target.Kind switch
        {
            ResourceNodeKind.TimberTree => InhabitantActivity.ChoppingWood,
            ResourceNodeKind.StoneBoulder => InhabitantActivity.MiningStone,
            _ => InhabitantActivity.ForagingBerries,
        };
        pawn.TargetX = target.TileX + 0.5f;
        pawn.TargetY = target.TileY + 0.5f;
        if (StepMoveToTarget(pawn, 0.092f))
        {
            pawn.TaskProgress += 0.022f;
            if (pawn.TaskProgress >= 1.0f)
            {
                pawn.TaskProgress = 0.0f;
                int harvest = Math.Min(target.Kind == ResourceNodeKind.WildBerryBush ? 4 : 10, target.RemainingYield);
                if (harvest > 0)
                {
                    target.RemainingYield -= harvest;
                    pawn.CarriedCargo = target.Kind switch
                    {
                        ResourceNodeKind.TimberTree => CargoKind.Wood,
                        ResourceNodeKind.StoneBoulder => CargoKind.Stone,
                        _ => CargoKind.RawFood,
                    };
                    pawn.CarriedAmount = harvest;
                }
            }
        }
    }

    private void DepositCargo(Inhabitant2D pawn)
    {
        int amount = pawn.CarriedAmount;
        switch (pawn.CarriedCargo)
        {
            case CargoKind.Wood:
                WoodStockpile += amount;
                TotalResourcesGathered += amount;
                SpawnCue(pawn.X, pawn.Y, 0xFFBCAA94, "CA.Demo.Cue.Wood", amount);
                break;
            case CargoKind.Stone:
                StoneStockpile += amount;
                TotalResourcesGathered += amount;
                SpawnCue(pawn.X, pawn.Y, 0xFFB0BEC5, "CA.Demo.Cue.Stone", amount);
                break;
            case CargoKind.RawFood:
                RawFoodNutrition += amount * 0.75f;
                TotalResourcesGathered += amount;
                SpawnCue(pawn.X, pawn.Y, 0xFFA5D6A7, "CA.Demo.Cue.Food", amount);
                break;
            case CargoKind.CookedMeal:
                CookedMeals += amount;
                break;
        }

        pawn.CarriedCargo = CargoKind.None;
        pawn.CarriedAmount = 0;
        pawn.Activity = InhabitantActivity.Idle;
    }

    private void StepIdleWander(Inhabitant2D pawn, Structure2D depot)
    {
        pawn.Activity = InhabitantActivity.Idle;
        if (Distance(pawn.X, pawn.Y, pawn.TargetX, pawn.TargetY) < 0.25f || (_gameTick + pawn.PawnId * 13L) % 120 == 0)
        {
            float angle = ((pawn.PawnId * 1.7f) + (_gameTick * 0.02f)) % 6.283f;
            float radius = 1.6f + (pawn.PawnId % 4) * 0.85f;
            pawn.TargetX = Math.Clamp(depot.TileX + 0.5f + (MathF.Cos(angle) * radius), 2.5f, MapWidth - 5.0f);
            pawn.TargetY = Math.Clamp(depot.TileY + 0.5f + (MathF.Sin(angle) * radius), 2.5f, MapHeight - 2.5f);
        }

        StepMoveToTarget(pawn, 0.055f);
    }

    private bool StepMoveToTarget(Inhabitant2D pawn, float speedPerTick)
    {
        float dx = pawn.TargetX - pawn.X;
        float dy = pawn.TargetY - pawn.Y;
        float lenSq = (dx * dx) + (dy * dy);
        if (lenSq > 0.002f)
        {
            float inv = 1.0f / MathF.Sqrt(lenSq);
            pawn.FacingX = dx * inv;
            pawn.FacingY = dy * inv;
        }

        MoveToward(pawn.X, pawn.Y, pawn.TargetX, pawn.TargetY, speedPerTick, out float nx, out float ny);
        pawn.X = nx;
        pawn.Y = ny;
        return Distance(pawn.X, pawn.Y, pawn.TargetX, pawn.TargetY) <= 0.22f;
    }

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

    private void BuildTerrain()
    {
        for (int y = 0; y < MapHeight; y++)
        {
            int creekCenter = 27 + (int)MathF.Round(MathF.Sin(y * 0.35f) * 1.4f);
            for (int x = 0; x < MapWidth; x++)
            {
                TerrainKind kind = TerrainKind.Meadow;
                if (Math.Abs(x - creekCenter) <= 1)
                {
                    kind = TerrainKind.WaterCreek;
                }
                else if (x >= 8 && x <= 14 && y >= 13 && y <= 18)
                {
                    kind = TerrainKind.FertileSoil;
                }
                else if (x <= 5 && y <= 7)
                {
                    kind = TerrainKind.StoneRidge;
                }
                else if (x <= 6 || y >= 19 || y <= 2)
                {
                    kind = TerrainKind.TimberGlade;
                }

                _terrain[(y * MapWidth) + x] = (byte)kind;
            }
        }
    }

    private void PopulateResourceNodes()
    {
        // Timber trees around the outer clearing
        for (int i = 0; i < 28; i++)
        {
            int x = 2 + NextInt(MapWidth - 8);
            int y = 2 + NextInt(MapHeight - 4);
            if (IsOuterRingTile(x, y) && !IsTileOccupied(x, y) && GetTerrain(x, y) != TerrainKind.WaterCreek)
            {
                AddResourceNode(ResourceNodeKind.TimberTree, x, y, 36);
            }
        }

        // Stone boulders in north-west ridge & outer edges
        for (int i = 0; i < 16; i++)
        {
            int x = 2 + NextInt(12);
            int y = 2 + NextInt(MapHeight - 4);
            if (IsOuterRingTile(x, y) && !IsTileOccupied(x, y) && GetTerrain(x, y) != TerrainKind.WaterCreek)
            {
                AddResourceNode(ResourceNodeKind.StoneBoulder, x, y, 40);
            }
        }

        // Wild berry bushes near creek & glades
        for (int i = 0; i < 12; i++)
        {
            int x = 5 + NextInt(20);
            int y = 2 + NextInt(MapHeight - 4);
            if (IsOuterRingTile(x, y) && !IsTileOccupied(x, y) && GetTerrain(x, y) != TerrainKind.WaterCreek)
            {
                AddResourceNode(ResourceNodeKind.WildBerryBush, x, y, 20);
            }
        }
    }

    private void SpawnInhabitants(int count)
    {
        for (int i = 0; i < count; i++)
        {
            (string baseEn, string baseRu) = PioneerNames[i % PioneerNames.Length];
            int suffix = (i / PioneerNames.Length) + 1;
            string en = suffix == 1 ? baseEn : $"{baseEn} {suffix}";
            string ru = suffix == 1 ? baseRu : $"{baseRu} {suffix}";

            float angle = (i / (float)Math.Max(1, count)) * 6.283f;
            float radius = 1.4f + ((i % 3) * 0.9f);
            float sx = Math.Clamp(15.5f + (MathF.Cos(angle) * radius), 4.0f, 23.0f);
            float sy = Math.Clamp(11.5f + (MathF.Sin(angle) * radius), 4.0f, 19.0f);

            _inhabitants.Add(new Inhabitant2D
            {
                PawnId = 1000 + i,
                NameKey = $"pioneer_{i}",
                DisplayNameEn = en,
                DisplayNameRu = ru,
                RoleColorIndex = i % 6,
                X = sx,
                Y = sy,
                TargetX = sx,
                TargetY = sy,
                IsLiving = true,
                CanDoctor = i == 0 || i % 4 == 0,
                CanCook = i == 1 || i % 3 == 1,
                CanConstruct = i == 2 || i % 2 == 0,
                CanGrow = i == 3 || i % 2 == 1,
                CanFight = i != 1 || count <= 3,
                Health = 1.0f,
                Hunger = 0.78f + (NextFloat() * 0.18f),
                Energy = 0.80f + (NextFloat() * 0.18f),
                Mood = 0.72f + (NextFloat() * 0.18f),
            });
        }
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

    private void AddStructure(StructureKind kind, int x, int y, bool isBlueprint, float initialGrowth = 0.0f)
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
        });
    }

    private void ConsumeBuildingMaterials(int totalCost)
    {
        int woodUsed = Math.Min(WoodStockpile, (totalCost * 2) / 3);
        WoodStockpile -= woodUsed;
        int remaining = totalCost - woodUsed;
        int stoneUsed = Math.Min(StoneStockpile, remaining);
        StoneStockpile -= stoneUsed;
        remaining -= stoneUsed;
        if (remaining > 0)
        {
            WoodStockpile = Math.Max(0, WoodStockpile - remaining);
        }
    }

    private void RegrowDepletedResourceNodeIfNeeded()
    {
        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            if (_resourceNodes[i].RemainingYield <= 0)
            {
                _resourceNodes[i].RemainingYield = _resourceNodes[i].MaxYield;
                return;
            }
        }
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

    private bool IsOuterRingTile(int x, int y) => x < 9 || x > 21 || y < 6 || y > 17;

    private bool IsTileOccupied(int x, int y)
    {
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].TileX == x && _structures[i].TileY == y)
            {
                return true;
            }
        }

        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            if (_resourceNodes[i].RemainingYield > 0 && _resourceNodes[i].TileX == x && _resourceNodes[i].TileY == y)
            {
                return true;
            }
        }

        return false;
    }

    private bool HasFireAt(int x, int y)
    {
        for (int i = 0; i < _fires.Count; i++)
        {
            if (_fires[i].TileX == x && _fires[i].TileY == y)
            {
                return true;
            }
        }

        return false;
    }

    private bool TryFindOpenTileNear(int anchorX, int anchorY, bool preferFertile, out int outX, out int outY)
    {
        for (int radius = 1; radius <= 10; radius++)
        {
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int cx = anchorX + dx;
                    int cy = anchorY + dy;
                    if (cx < 3 || cy < 3 || cx >= MapWidth - 5 || cy >= MapHeight - 3)
                    {
                        continue;
                    }

                    TerrainKind terrain = GetTerrain(cx, cy);
                    if (terrain == TerrainKind.WaterCreek || IsTileOccupied(cx, cy))
                    {
                        continue;
                    }

                    if (preferFertile && radius <= 4 && terrain != TerrainKind.FertileSoil)
                    {
                        continue;
                    }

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

    private bool TryFindBuildSlot(int anchorX, int anchorY, bool perimeter, out int outX, out int outY)
    {
        if (perimeter)
        {
            int[,] towerSlots =
            {
                { 8, 5 }, { 8, 11 }, { 8, 17 }, { 15, 19 }, { 22, 5 }, { 22, 11 }, { 22, 17 }, { 12, 4 }, { 19, 4 },
            };
            for (int i = 0; i < towerSlots.GetLength(0); i++)
            {
                int tx = towerSlots[i, 0];
                int ty = towerSlots[i, 1];
                if (!IsTileOccupied(tx, ty) && GetTerrain(tx, ty) != TerrainKind.WaterCreek)
                {
                    outX = tx;
                    outY = ty;
                    return true;
                }
            }
        }

        return TryFindOpenTileNear(anchorX, anchorY, preferFertile: false, out outX, out outY);
    }

    private Structure2D FindPrimaryStructure(StructureKind kind)
    {
        for (int i = 0; i < _structures.Count; i++)
        {
            if (_structures[i].Kind == kind && !_structures[i].IsBlueprint)
            {
                return _structures[i];
            }
        }

        return _structures[0];
    }

    private Structure2D? FindNearestBuiltStructure(StructureKind kind, float x, float y)
    {
        Structure2D? best = null;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind != kind || s.IsBlueprint)
            {
                continue;
            }

            float dx = (s.TileX + 0.5f) - x;
            float dy = (s.TileY + 0.5f) - y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = s;
            }
        }

        return best;
    }

    private Structure2D? FindNearestBlueprint(float x, float y)
    {
        Structure2D? best = null;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (!s.IsBlueprint)
            {
                continue;
            }

            float dx = (s.TileX + 0.5f) - x;
            float dy = (s.TileY + 0.5f) - y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = s;
            }
        }

        return best;
    }

    private FireHazard2D? FindNearestFire(float x, float y)
    {
        FireHazard2D? best = null;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < _fires.Count; i++)
        {
            FireHazard2D f = _fires[i];
            float dx = (f.TileX + 0.5f) - x;
            float dy = (f.TileY + 0.5f) - y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = f;
            }
        }

        return best;
    }

    private Raider2D? FindNearestRaider(float x, float y)
    {
        Raider2D? best = null;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < _raiders.Count; i++)
        {
            Raider2D r = _raiders[i];
            if (r.Health <= 0.0f)
            {
                continue;
            }

            float dx = r.X - x;
            float dy = r.Y - y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = r;
            }
        }

        return best;
    }

    private Inhabitant2D? FindNearestBleedingInhabitant(float x, float y, int excludePawnId)
    {
        Inhabitant2D? best = null;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (!p.IsLiving || !p.IsBleedingCritically || p.PawnId == excludePawnId)
            {
                continue;
            }

            float dx = p.X - x;
            float dy = p.Y - y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = p;
            }
        }

        return best;
    }

    private ResourceNode2D? FindBestResourceNode(float x, float y, bool preferFood)
    {
        ResourceNode2D? best = null;
        float bestScore = float.MaxValue;
        bool needStone = StoneStockpile < WoodStockpile / 2;
        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            ResourceNode2D n = _resourceNodes[i];
            if (n.RemainingYield <= 0)
            {
                continue;
            }

            float d = Distance(x, y, n.TileX + 0.5f, n.TileY + 0.5f);
            float bias = 0.0f;
            if (preferFood && n.Kind != ResourceNodeKind.WildBerryBush)
            {
                bias += 18.0f;
            }
            else if (!preferFood && n.Kind == ResourceNodeKind.WildBerryBush)
            {
                bias += 14.0f;
            }
            else if (needStone && n.Kind == ResourceNodeKind.StoneBoulder)
            {
                bias -= 5.0f;
            }

            float score = d + bias;
            if (score < bestScore)
            {
                bestScore = score;
                best = n;
            }
        }

        return best;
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

    private static List<Inhabitant2D> CloneInhabitants(List<Inhabitant2D> src)
    {
        var list = new List<Inhabitant2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            Inhabitant2D p = src[i];
            list.Add(new Inhabitant2D
            {
                PawnId = p.PawnId,
                NameKey = p.NameKey,
                DisplayNameEn = p.DisplayNameEn,
                DisplayNameRu = p.DisplayNameRu,
                RoleColorIndex = p.RoleColorIndex,
                X = p.X,
                Y = p.Y,
                TargetX = p.TargetX,
                TargetY = p.TargetY,
                IsLiving = p.IsLiving,
                IsBleedingCritically = p.IsBleedingCritically,
                NeedsMedicalTending = p.NeedsMedicalTending,
                CanDoctor = p.CanDoctor,
                CanCook = p.CanCook,
                CanConstruct = p.CanConstruct,
                CanGrow = p.CanGrow,
                CanFight = p.CanFight,
                Health = p.Health,
                Hunger = p.Hunger,
                Energy = p.Energy,
                Mood = p.Mood,
                Activity = p.Activity,
                ManualOrder = p.ManualOrder,
                CarriedCargo = p.CarriedCargo,
                CarriedAmount = p.CarriedAmount,
                AssignedEntityId = p.AssignedEntityId,
                TaskProgress = p.TaskProgress,
            });
        }

        return list;
    }

    private static List<Structure2D> CloneStructures(List<Structure2D> src)
    {
        var list = new List<Structure2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            Structure2D s = src[i];
            list.Add(new Structure2D
            {
                Id = s.Id,
                Kind = s.Kind,
                TileX = s.TileX,
                TileY = s.TileY,
                IsBlueprint = s.IsBlueprint,
                BuildProgress = s.BuildProgress,
                Integrity = s.Integrity,
                GrowthProgress = s.GrowthProgress,
            });
        }

        return list;
    }

    private static List<ResourceNode2D> CloneResourceNodes(List<ResourceNode2D> src)
    {
        var list = new List<ResourceNode2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            ResourceNode2D n = src[i];
            list.Add(new ResourceNode2D
            {
                Id = n.Id,
                Kind = n.Kind,
                TileX = n.TileX,
                TileY = n.TileY,
                RemainingYield = n.RemainingYield,
                MaxYield = n.MaxYield,
            });
        }

        return list;
    }

    private static List<FireHazard2D> CloneFires(List<FireHazard2D> src)
    {
        var list = new List<FireHazard2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            FireHazard2D f = src[i];
            list.Add(new FireHazard2D { Id = f.Id, TileX = f.TileX, TileY = f.TileY, Intensity = f.Intensity, AgeTicks = f.AgeTicks });
        }

        return list;
    }

    private static List<Raider2D> CloneRaiders(List<Raider2D> src)
    {
        var list = new List<Raider2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            Raider2D r = src[i];
            list.Add(new Raider2D { Id = r.Id, X = r.X, Y = r.Y, Health = r.Health, TargetX = r.TargetX, TargetY = r.TargetY });
        }

        return list;
    }
}
