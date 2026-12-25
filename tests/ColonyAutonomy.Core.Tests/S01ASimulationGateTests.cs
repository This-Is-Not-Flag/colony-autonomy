using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Simulation2D;
using Xunit;
using Xunit.Abstractions;

namespace ColonyAutonomy.Core.Tests;

public sealed class S01ASimulationGateTests
{
    private readonly ITestOutputHelper _output;

    // Frozen seed lists declared prior to tuning (10 development + 10 holdout)
    private static readonly int[] FrozenDevSeeds = [1001, 1002, 1003, 1004, 1005, 1006, 1007, 1008, 1009, 1010];
    private static readonly int[] FrozenHoldoutSeeds = [2001, 2002, 2003, 2004, 2005, 2006, 2007, 2008, 2009, 2010];

    public S01ASimulationGateTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void NavigationAndObstacles_RoutesAroundBlockingWall_NeverCrossesWaterOrCliff_AndReleasesSealedTarget()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3101);
        ColonySettlement2D world = session.World;
        Assert.True(world.LastStartReachability.IsValid, world.LastStartReachability.FailureDetail);

        // 1. Place a vertical cliff wall with a small gap at y=16 between villager and a target tile
        int wallX = (int)MathF.Floor(world.SettlementCenterX) + 5;
        int midY = (int)MathF.Floor(world.SettlementCenterY);
        for (int y = midY - 4; y <= midY + 4; y++)
        {
            if (y == midY - 4) continue; // open doorway at top of wall
            world.SetTerrainTile(wallX, y, TerrainKind.CliffWall);
        }

        var path = new List<GridTile>();
        bool found = world.Navigation.TryFindPathToEntity(
            new GridTile(wallX - 2, midY),
            new GridTile(wallX + 2, midY),
            allowTargetTile: true,
            path,
            out float pathLen);
        Assert.True(found, "Expected A* to route around partial blocking wall via top opening.");
        Assert.True(pathLen > 6.0f, $"Expected detour path longer than straight-line 4 tiles, got {pathLen:F2}.");
        Assert.All(path, tile =>
        {
            TerrainKind t = world.GetTerrain(tile.X, tile.Y);
            Assert.NotEqual(TerrainKind.CliffWall, t);
            Assert.NotEqual(TerrainKind.WaterCreek, t);
        });

        // 2. Dynamic map change mid-walk invalidates NavVersion and forces clean replan
        Inhabitant2D walker = world.Inhabitants[0];
        int oldNavVer = world.Navigation.NavVersion;
        world.SetTerrainTile(wallX, midY - 4, TerrainKind.CliffWall); // close top gap too -> sealed? Wait: wall spans midY-4..midY+4 so A* detours below midY+4!
        Assert.True(world.Navigation.NavVersion > oldNavVer);
        bool replanned = world.Navigation.TryFindPathToEntity(
            new GridTile(wallX - 2, midY),
            new GridTile(wallX + 2, midY),
            allowTargetTile: true,
            path,
            out _);
        Assert.True(replanned, "Expected A* to replan around southern edge after northern gap closed.");

        // 3. Completely seal off a specific resource node -> must fail unreachable and release reservations cleanly
        ResourceNode2D targetNode = world.ResourceNodes.First(n => n.Kind == ResourceNodeKind.TimberTree && n.TileX > 2 && n.TileY > 2 && n.TileX < world.MapWidth - 3 && n.TileY < world.MapHeight - 3);
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                world.SetTerrainTile(targetNode.TileX + dx, targetNode.TileY + dy, TerrainKind.CliffWall);
            }
        }

        GridTile pawnTile = world.Navigation.FindNearestWalkableTile(walker.X, walker.Y);
        bool reachable = world.Navigation.TryFindPathToEntity(pawnTile, new GridTile(targetNode.TileX, targetNode.TileY), allowTargetTile: false, path, out _);
        Assert.False(reachable, "Completely walled-in resource node must be reported unreachable.");

        // Run simulation and verify no living villager EVER steps onto WaterCreek or CliffWall
        session.StepExactTicks(600);
        Assert.True(world.VerifySimulationInvariants(out string invErr), invErr);
    }

    [Fact]
    public void InventoryLedgerAndBlueprintCancellation_ConserveAllMaterialsAndReleaseReservationsCleanly()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3202);
        ColonySettlement2D world = session.World;

        int woodBefore = world.WoodStockpile;
        int stoneBefore = world.StoneStockpile;
        Assert.True(world.VerifySimulationInvariants(out string err0), err0);

        // Place manual ShelterCabin blueprint (reserves 30 Wood + 10 Stone)
        Assert.True(session.PlaceManualBlueprint(StructureKind.ShelterCabin));
        Structure2D bp = world.Structures.Last(s => s.IsBlueprint && s.Kind == StructureKind.ShelterCabin);
        Assert.Equal(woodBefore - 30, world.WoodStockpile);
        Assert.Equal(stoneBefore - 10, world.StoneStockpile);
        Assert.Equal(30, world.Ledger.GetReserved(ResourceKind.Wood));
        Assert.Equal(10, world.Ledger.GetReserved(ResourceKind.Stone));
        Assert.True(world.VerifySimulationInvariants(out string err1), err1);

        // Let villagers haul part of the materials to the blueprint site
        session.StepExactTicks(240);
        Assert.True(world.VerifySimulationInvariants(out string err2), err2);

        // Cancel blueprint mid-project -> all reserved + in-progress materials must return to Available!
        if (bp.IsBlueprint)
        {
            Assert.True(session.CancelBlueprint(bp.Id));
            Assert.Equal(0, world.Ledger.GetReserved(ResourceKind.Wood));
            Assert.Equal(0, world.Ledger.GetReserved(ResourceKind.Stone));
            Assert.Equal(0, world.Ledger.GetInProgress(ResourceKind.Wood));
            Assert.Equal(0, world.Ledger.GetInProgress(ResourceKind.Stone));
        }

        // Run a few more ticks to flush any in-flight haul returns back to Depot
        session.StepExactTicks(240);
        Assert.True(world.VerifySimulationInvariants(out string err3), err3);
        Assert.True(world.WoodStockpile >= woodBefore - 5, "Cancelled blueprint materials must not vanish.");
    }

    [Fact]
    public void ResourceRegrowth_StoneIsStrictlyFinite_WhileTreesAndBerriesRegrowOnlyAfterDelay()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3303);
        ColonySettlement2D world = session.World;
        session.SetOperatingMode(AutonomyOperatingMode.Classic); // keep workers off nodes while measuring pure rules

        ResourceNode2D stone = world.ResourceNodes.First(n => n.Kind == ResourceNodeKind.StoneBoulder);
        ResourceNode2D berry = world.ResourceNodes.First(n => n.Kind == ResourceNodeKind.WildBerryBush);
        ResourceNode2D tree = world.ResourceNodes.First(n => n.Kind == ResourceNodeKind.TimberTree);

        stone.RemainingYield = 0;
        stone.DepletedAtTick = 0L;
        berry.RemainingYield = 0;
        berry.DepletedAtTick = 0L;
        tree.RemainingYield = 0;
        tree.DepletedAtTick = 0L;
        world.RebuildNavigationGrid();

        // After 2 days (7,200 ticks): ALL three are still depleted (no silent instant regeneration!)
        for (int t = 0; t < SimulationCatalog.TicksPerDay * 2; t++)
        {
            world.AdvanceTick(AutonomyOperatingMode.Classic, isEmergencyStopped: true);
        }

        Assert.Equal(0, stone.RemainingYield);
        Assert.Equal(0, berry.RemainingYield);
        Assert.Equal(0, tree.RemainingYield);

        // After +2.1 days (total 4.1 days): berry regrows, tree & stone still depleted
        for (int t = 0; t < (int)(SimulationCatalog.TicksPerDay * 2.1f); t++)
        {
            world.AdvanceTick(AutonomyOperatingMode.Classic, isEmergencyStopped: true);
        }

        Assert.Equal(0, stone.RemainingYield);
        Assert.Equal(berry.MaxYield, berry.RemainingYield);
        Assert.Equal(0, tree.RemainingYield);

        // After +3 days (total 7.1 days): tree regrows, stone STILL permanently depleted (finite!)
        for (int t = 0; t < SimulationCatalog.TicksPerDay * 3; t++)
        {
            world.AdvanceTick(AutonomyOperatingMode.Classic, isEmergencyStopped: true);
        }

        Assert.Equal(0, stone.RemainingYield);
        Assert.True(stone.IsDepleted);
        Assert.Equal(tree.MaxYield, tree.RemainingYield);
    }

    [Fact]
    public void MortalityAndPressureFixtures_ImpossibleSupplyKills_UntreatedBleedingKills_AndDepletedFoodRecovers()
    {
        // 1. Impossible supply scenario: 0 food, 0 plots, 0 berries -> MUST be capable of genuine starvation death!
        var doomed = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3401);
        doomed.World.CookedMeals = 0;
        doomed.World.RawFoodPortions = 0;
        foreach (Structure2D s in doomed.World.Structures.Where(s => s.Kind == StructureKind.CropPlot))
        {
            s.IsSown = false;
            s.GrowthProgress = 0.0f;
        }

        foreach (ResourceNode2D n in doomed.World.ResourceNodes.Where(n => n.Kind == ResourceNodeKind.WildBerryBush))
        {
            n.RemainingYield = 0;
            n.DepletedAtTick = long.MaxValue / 2;
        }

        doomed.SetOperatingMode(AutonomyOperatingMode.Classic); // prevent resowing so food supply is genuinely impossible
        // Run 6 full in-game days (21,600 ticks): starvation grace (1d) + ~2.5d decay -> must cause real deaths!
        doomed.StepExactTicks(SimulationCatalog.TicksPerDay * 6);
        Assert.True(doomed.World.LivingColonistCount < doomed.World.ColonistCount, "Impossible starvation scenario must produce real deaths.");
        Assert.Contains(doomed.World.Inhabitants, p => !p.IsLiving && p.DeathCause == CauseOfDeath.Starvation);
        Assert.Contains(doomed.Chronicle.DurableMilestones, e => e.Kind == ChronicleEventKind.ColonistDied);
        Assert.True(doomed.World.VerifySimulationInvariants(out string errDoomed), errDoomed);

        // 2. Untreated bleeding scenario: NO artificial 0.15f floor -> must die if untended!
        var bleedSession = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3402);
        bleedSession.SetOperatingMode(AutonomyOperatingMode.Classic);
        Inhabitant2D victim = bleedSession.World.Inhabitants[0];
        victim.IsBleedingCritically = true;
        victim.NeedsMedicalTending = true;
        victim.Health = 0.50f;
        for (int t = 0; t < 2000 && victim.IsLiving; t++)
        {
            bleedSession.World.AdvanceTick(AutonomyOperatingMode.Classic, isEmergencyStopped: true);
        }

        Assert.False(victim.IsLiving, "Untreated critical bleeding must be lethal rather than stalling at an artificial 0.15f floor.");
        Assert.Equal(CauseOfDeath.UntreatedInjury, victim.DeathCause);
        Assert.Equal(0.0f, victim.Health);
        Assert.True(bleedSession.World.VerifySimulationInvariants(out string errBleed), errBleed);

        // 3. Depleted-food pressure fixture: start with near-empty pantry (0 cooked, 3 raw = ~0.2d!) -> genuine autonomous recovery!
        var pressure = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3403);
        pressure.World.CookedMeals = 0;
        pressure.World.RawFoodPortions = 3;
        pressure.StepExactTicks(SimulationCatalog.TicksPerDay * 5); // 5 days of genuine autonomous farming/foraging/cooking
        Assert.Contains(pressure.Chronicle.DurableMilestones, e => e.Kind == ChronicleEventKind.FoodShortage);
        Assert.Equal(6, pressure.World.LivingColonistCount);
        Assert.True(pressure.World.CookedMeals >= 6, $"Expected autonomous hearth recovery in pressure fixture, got cooked={pressure.World.CookedMeals}, raw={pressure.World.RawFoodPortions}.");
        Assert.True(pressure.World.ComputeUsableFoodReserveDays() >= 1.2f, $"Expected reserve recovery, got {pressure.World.ComputeUsableFoodReserveDays():F2}d.");
        Assert.True(pressure.World.VerifySimulationInvariants(out string errPressure), errPressure);
    }

    [Fact]
    public void FourOperatingModes_AndPioneerSkillsTraitsSocialChat_OperateAuthentically()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3501);

        // Verify 6 distinct starter pioneer skill/trait combinations
        var signatures = session.World.Inhabitants
            .Select(p => $"{p.RoleTitleKey}:{p.Skills.Gathering},{p.Skills.Farming},{p.Skills.Cooking},{p.Skills.Construction},{p.Skills.Medical},{p.Skills.Defense}:{p.TraitPrimary}/{p.TraitSecondary}")
            .Distinct()
            .ToArray();
        Assert.Equal(6, signatures.Length);

        // Experimenter mode MUST fail closed without explicit opt-in, and succeed with explicit opt-in
        Assert.False(session.SetOperatingMode(AutonomyOperatingMode.Experimenter, explicitExperimenterOptIn: false).Succeeded);
        Assert.True(session.SetOperatingMode(AutonomyOperatingMode.Experimenter, explicitExperimenterOptIn: true).Succeeded);
        Assert.True(session.Planner.Policy.ExplicitExperimenterOptIn);

        // Assisted mode: emits advisory suggestions without auto-placing blueprints, while villagers still perform routine work
        Assert.True(session.SetOperatingMode(AutonomyOperatingMode.Assisted).Succeeded);
        int bpBeforeAssisted = session.World.CountPendingBlueprints();
        long mutationsBeforeAssisted = session.Adapter.TotalExecutedMutations;
        session.StepExactTicks(400);
        Assert.Equal(mutationsBeforeAssisted, session.Adapter.TotalExecutedMutations);
        Assert.Equal(bpBeforeAssisted, session.World.CountPendingBlueprints());
        Assert.True(session.World.Jobs.TotalJobsCompleted > 0, "Villagers in Assisted mode should continue routine village jobs.");

        // Classic mode: zero planner mutations, zero auto blueprints, respects player orders & retains social/needs
        Assert.True(session.SetOperatingMode(AutonomyOperatingMode.Classic).Succeeded);
        long mutationsBeforeClassic = session.Adapter.TotalExecutedMutations;
        // Trigger genuine social chat between two nearby resting pioneers on walkable tiles south of Depot
        GridTile spotA = session.World.Navigation.FindNearestWalkableTile(session.World.SettlementCenterX, session.World.SettlementCenterY + 1.5f);
        GridTile spotB = session.World.Navigation.FindNearestWalkableTile(session.World.SettlementCenterX + 1.0f, session.World.SettlementCenterY + 1.5f);
        session.World.Inhabitants[0].Social = 0.25f;
        session.World.Inhabitants[1].Social = 0.25f;
        session.World.Inhabitants[0].X = spotA.X + 0.5f;
        session.World.Inhabitants[0].Y = spotA.Y + 0.5f;
        session.World.Inhabitants[1].X = spotB.X + 0.5f;
        session.World.Inhabitants[1].Y = spotB.Y + 0.5f;
        session.StepExactTicks(300);
        Assert.Equal(mutationsBeforeClassic, session.Adapter.TotalExecutedMutations);
        Assert.True(
            session.World.Inhabitants[0].Social > 0.35f ||
            session.World.Inhabitants[0].PersonalHistory.Any(h => h.EventKey == "CA.History.SocialChat"),
            "Expected genuine social rest chat to recover social need and log personal history.");
    }

    [Fact]
    public void ClockIsFpsIndependent_ReportsSpeedThrottling_AndContinuousMatchesSaveReloadDigest()
    {
        // 1. FPS independence: 5.0 real seconds at 60 FPS vs 15 FPS must yield identical ticks & identical state digest!
        var session60 = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3601);
        var session15 = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3601);

        for (int f = 0; f < 300; f++) session60.StepFrame(1.0 / 60.0, observerPanelOpen: false);
        for (int f = 0; f < 75; f++) session15.StepFrame(1.0 / 15.0, observerPanelOpen: false);

        Assert.Equal(150L, session60.World.GameTick);
        Assert.Equal(150L, session15.World.GameTick);
        Assert.Equal(session60.World.ComputeDeterministicStateDigest(), session15.World.ComputeDeterministicStateDigest());

        // 2. Throttled 4x speed under low FPS honestly flags IsSpeedThrottled
        var throttled = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3602);
        throttled.SetSpeed(SimulationSpeed.Ultra4x);
        for (int f = 0; f < 12; f++) throttled.StepFrame(0.10, observerPanelOpen: false);
        Assert.True(throttled.IsSpeedThrottled);
        Assert.True(throttled.EffectiveSpeedRatio < 0.85);

        // 3. Continuous run vs Save -> Reload into fresh session -> identical deterministic state digest!
        var continuous = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3603);
        continuous.StepExactTicks(1800);
        string expectedDigest = continuous.World.ComputeDeterministicStateDigest();

        var splitA = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3603);
        splitA.StepExactTicks(900);
        string savedV2Json = splitA.ExportSaveJson();

        var splitB = new StandaloneColonySession(SettlementPreset.Starter6, seed: 9999);
        Assert.True(splitB.TryImportSaveJson(savedV2Json, recordLoadedChronicleEntry: false));
        splitB.StepExactTicks(900);
        string reloadedDigest = splitB.World.ComputeDeterministicStateDigest();

        Assert.Equal(expectedDigest, reloadedDigest);
        Assert.True(splitB.World.VerifySimulationInvariants(out string invErr), invErr);
    }

    [Fact]
    public void SaveMigrationV1ToV2_CorruptionRejection_DurableMilestones_AndDeadFocusFallback()
    {
        // 1. Construct an authentic legacy v1 (32x24, 900 ticks/day) save JSON and migrate cleanly
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 3701);
        byte[] terrain32x24 = new byte[32 * 24];
        for (int y = 0; y < 24; y++)
            for (int x = 0; x < 32; x++)
                terrain32x24[(y * 32) + x] = (byte)(x == 27 ? TerrainKind.WaterCreek : TerrainKind.Meadow);

        var legacyV1 = new SettlementSaveDocument
        {
            SchemaVersion = SettlementSaveDocument.LegacySchemaVersionV1,
            Seed = 20261225,
            Preset = SettlementPreset.Starter6,
            WorldId = 99123UL,
            MapId = 1U,
            GameTick = 1800L, // Day 3 in legacy 900-tick days -> must scale to 7,200 ticks (still Day 3 in 3,600-tick days!)
            MapWidth = 32,
            MapHeight = 24,
            Terrain = terrain32x24,
            CookedMeals = 18,
            RawFoodNutrition = 12.0f,
            MedicineUnits = 6,
            WoodStockpile = 40,
            StoneStockpile = 20,
            ActiveMealBills = 1,
            NextEntityId = 20,
            Structures =
            [
                new Structure2D { Id = 1, Kind = StructureKind.StockpileDepot, TileX = 15, TileY = 11, BuildProgress = 1f },
                new Structure2D { Id = 2, Kind = StructureKind.HearthKitchen, TileX = 13, TileY = 11, BuildProgress = 1f },
                new Structure2D { Id = 3, Kind = StructureKind.ShelterCabin, TileX = 15, TileY = 8, IsBlueprint = true, BuildProgress = 0.4f },
            ],
            Inhabitants =
            [
                new Inhabitant2D { PawnId = 1000, DisplayNameEn = "Elena", DisplayNameRu = "Елена", X = 15.5f, Y = 11.5f, CanDoctor = true, CanConstruct = true, IsLiving = true },
                new Inhabitant2D { PawnId = 1001, DisplayNameEn = "Tarek", DisplayNameRu = "Тарек", X = 13.5f, Y = 12.5f, CanCook = true, CanGrow = true, IsLiving = true },
            ],
            ChronicleEntries =
            [
                new ChronicleEntry { Id = 1, GameTick = 0L, Priority = ChroniclePriority.Milestone, Kind = ChronicleEventKind.ColonyFounded, SummaryKey = "CA.Chron.Founded", ParamA = 2, ParamB = 0 },
            ],
        };

        string v1Json = System.Text.Json.JsonSerializer.Serialize(legacyV1, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        });

        Assert.True(session.TryImportSaveJson(v1Json));
        Assert.True(session.LastLoadMigratedFromLegacyV1);
        Assert.Equal(32, session.World.MapWidth);
        Assert.Equal(24, session.World.MapHeight);
        Assert.Equal(7200L, session.World.GameTick); // Preserved elapsed Day 3 cleanly!
        Assert.Contains(session.Chronicle.DurableMilestones, e => e.Kind == ChronicleEventKind.SaveMigrated);
        Assert.True(session.World.VerifySimulationInvariants(out string migErr), migErr);

        // Advance migrated 32x24 save safely
        session.StepExactTicks(300);
        Assert.True(session.World.VerifySimulationInvariants(out string migRunErr), migRunErr);

        // 2. Reject corrupted saves WITHOUT mutating live session!
        long tickBeforeBad = session.World.GameTick;
        string digestBeforeBad = session.World.ComputeDeterministicStateDigest();
        Assert.False(session.TryImportSaveJson("{ not valid json"));
        Assert.False(session.TryImportSaveJson("{\"schemaVersion\":99,\"mapWidth\":48,\"mapHeight\":40}"));
        Assert.Equal(tickBeforeBad, session.World.GameTick);
        Assert.Equal(digestBeforeBad, session.World.ComputeDeterministicStateDigest());

        // 3. Durable milestones persist past 48-item recent wrap + safe focus fallback for dead inhabitant
        for (int i = 0; i < 60; i++)
        {
            session.Chronicle.Record(session.World.GameTick + (i * 400L), ChroniclePriority.Info, ChronicleEventKind.MaterialShortageBlocked, "CA.Chron.MatBlocked", i, 40, cooldownTicks: 10L);
        }

        Assert.Equal(ColonyChronicle.MaxEntries, session.Chronicle.Entries.Count);
        Assert.Contains(session.Chronicle.DurableMilestones, e => e.Kind == ChronicleEventKind.ColonyFounded);

        Inhabitant2D fallen = session.World.Inhabitants[0];
        fallen.IsLiving = false;
        var deathEntry = new ChronicleEntry
        {
            Kind = ChronicleEventKind.ColonistDied,
            FocusKind = InspectionTargetKind.Inhabitant,
            FocusEntityId = fallen.PawnId,
            FocusX = fallen.X,
            FocusY = fallen.Y,
        };
        ChronicleFocusResolution focus = ColonyChronicle.ResolveFocusTarget(deathEntry, session.World);
        Assert.False(focus.EntityExists);
        Assert.True(focus.FallbackToLastKnownLocation);
        Assert.InRange(focus.FocusX, 1.0f, session.World.MapWidth - 1.0f);
    }

    [Fact]
    public void Frozen20StarterSeeds_ReachDay30_FixDay18CookingBottleneck_AndMeetHoldoutSurvivalGate()
    {
        const int targetDays = 30;
        const int totalTicks = targetDays * SimulationCatalog.TicksPerDay; // 108,000 ticks per seed

        int devPassed = 0;
        int holdoutPassed = 0;
        var report = new StringBuilder();
        report.AppendLine("Seed | Split   | Living | Day18Meals | Day30Meals | Day30Raw | ReserveDays | Built | Deaths | Invariants");

        foreach ((int seed, bool isHoldout) in FrozenDevSeeds.Select(s => (s, false)).Concat(FrozenHoldoutSeeds.Select(s => (s, true))))
        {
            var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: seed);
            Assert.True(session.World.LastStartReachability.IsValid, $"Seed {seed} start invalid: {session.World.LastStartReachability.FailureDetail}");

            int day18Meals = -1;
            float day18Reserve = -1.0f;
            for (int day = 1; day <= targetDays; day++)
            {
                session.StepExactTicks(SimulationCatalog.TicksPerDay);
                if (day == 18)
                {
                    day18Meals = session.World.CookedMeals;
                    day18Reserve = session.World.ComputeUsableFoodReserveDays();
                }

                if (day == 15 || day == 30)
                {
                    Assert.True(session.World.VerifySimulationInvariants(out string invErr), $"Seed {seed} Day {day} invariant failed: {invErr}");
                }
            }

            Assert.Equal(totalTicks, session.World.GameTick);
            Assert.True(day18Meals >= 6, $"Seed {seed} Day-18 cooked meals regression: {day18Meals}.");
            Assert.True(day18Reserve >= 1.8f, $"Seed {seed} Day-18 reserve regression: {day18Reserve:F2}d.");
            float reserveDays = session.World.ComputeUsableFoodReserveDays();
            bool passed = session.World.LivingColonistCount == 6 &&
                          session.World.TotalColonistDeaths == 0 &&
                          reserveDays >= 2.0f &&
                          session.World.RawFoodPortions < 350 &&
                          session.World.TotalStructuresBuilt >= 1;

            if (passed)
            {
                if (isHoldout) holdoutPassed++;
                else devPassed++;
            }

            report.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{seed} | {(isHoldout ? "HOLDOUT" : "DEV    ")} | {session.World.LivingColonistCount}/6    | {day18Meals,10} | {session.World.CookedMeals,10} | {session.World.RawFoodPortions,8} | {reserveDays,11:F2} | {session.World.TotalStructuresBuilt,5} | {session.World.TotalColonistDeaths,6} | OK"));
        }

        _output.WriteLine(report.ToString());
        Assert.True(devPassed >= 9, $"Development seed gate failed ({devPassed}/10 passed):\n{report}");
        Assert.True(holdoutPassed >= 9, $"Holdout seed gate failed ({holdoutPassed}/10 passed, need >=9/10):\n{report}");
    }
}
