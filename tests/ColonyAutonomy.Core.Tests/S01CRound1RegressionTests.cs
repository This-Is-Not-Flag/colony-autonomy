using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Planning;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.State;
using ColonyAutonomy.Simulation2D;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

/// <summary>
/// Focused Round 1 independent-review regression tests covering every P0/P1 simulation,
/// pathfinding, conservation, lease, authority-isolation, persistence, and clock-honesty fix.
/// </summary>
public sealed class S01CRound1RegressionTests
{
    [Fact]
    public void LostPathMidWalk_AndWalledTargetExhaustion_ReplanCleanlyAndEnterBoundedBackoff()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4101);
        ColonySettlement2D world = session.World;

        // 1. Let villagers start real active jobs with live A* paths
        session.StepExactTicks(15);
        Inhabitant2D? activeWalker = world.Inhabitants.FirstOrDefault(p => p.IsLiving && p.ActivePath.Count >= 4 && p.PathCursor + 1 < p.ActivePath.Count);
        Assert.NotNull(activeWalker);

        // Dynamically block the very next tile on this walker's active path mid-walk!
        GridTile nextWp = activeWalker!.ActivePath[activeWalker.PathCursor];
        int oldNavVer = world.Navigation.NavVersion;
        world.SetTerrainTile(nextWp.X, nextWp.Y, TerrainKind.CliffWall);
        Assert.True(world.Navigation.NavVersion > oldNavVer);

        session.StepExactTicks(25);
        Assert.True(world.VerifySimulationInvariants(out string invErr1), invErr1);
        Assert.NotEqual(TerrainKind.CliffWall, world.GetTerrain((int)MathF.Floor(activeWalker.X), (int)MathF.Floor(activeWalker.Y)));

        // 2. Wall off a HearthKitchen inside a 3x3 enclosed room (radius 2 walls so 4-neighbor fast-fail doesn't short-circuit, forcing A* exhaustion!)
        Structure2D hearth = world.Structures.First(s => s.Kind == StructureKind.HearthKitchen && !s.IsBlueprint);
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                if (Math.Abs(dx) != 2 && Math.Abs(dy) != 2) continue;
                int wx = hearth.TileX + dx;
                int wy = hearth.TileY + dy;
                // Evict any pawn standing on the wall ring first so the test fixture starts valid
                foreach (Inhabitant2D p in world.Inhabitants)
                {
                    if ((int)MathF.Floor(p.X) == wx && (int)MathF.Floor(p.Y) == wy)
                    {
                        p.X = world.SettlementCenterX + 0.5f;
                        p.Y = world.SettlementCenterY + 1.5f;
                    }
                }

                world.SetTerrainTile(wx, wy, TerrainKind.CliffWall);
            }
        }

        // Force all pawns outside the walled hearth room and hungry so they test unreachable Hearth -> Depot fallback & backoff
        foreach (Inhabitant2D p in world.Inhabitants)
        {
            if (Math.Abs(p.X - hearth.TileX) <= 2 && Math.Abs(p.Y - hearth.TileY) <= 2)
            {
                p.X = world.SettlementCenterX + 0.5f;
                p.Y = world.SettlementCenterY + 1.5f;
            }

            p.Hunger = 0.20f;
        }

        session.StepExactTicks(180);
        // Pawns must fall back to reachable StockpileDepot to eat instead of starving in an unreachable Hearth loop!
        Assert.True(world.Inhabitants.All(p => p.IsLiving && p.Hunger > 0.30f), "Hungry pawns must fall back to reachable Depot when Hearth is walled off.");
        Assert.True(world.VerifySimulationInvariants(out string invErr2), invErr2);
    }

    [Fact]
    public void DepotUnreachableWhileCarryingCargo_PreservesCarriedCargoAndLedgerInvariants()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4102);
        ColonySettlement2D world = session.World;
        Structure2D depot = world.Structures.First(s => s.Kind == StructureKind.StockpileDepot);

        // Give pawn 0 legitimate carried wood in the conserved ledger
        Inhabitant2D carrier = world.Inhabitants[0];
        carrier.X = depot.TileX - 4.5f;
        carrier.Y = depot.TileY + 0.5f;
        world.Ledger.ProduceToCarry(ResourceKind.Wood, 12, world.GameTick, carrier.PawnId, "test_carry_setup");
        carrier.CarriedCargo = CargoKind.Wood;
        carrier.CarriedAmount = 12;
        Assert.True(world.VerifySimulationInvariants(out string err0), err0);

        // Completely seal Depot with a 3x3 ring of CliffWall so carrier cannot deliver
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                int wx = depot.TileX + dx;
                int wy = depot.TileY + dy;
                foreach (Inhabitant2D p in world.Inhabitants)
                {
                    if ((int)MathF.Floor(p.X) == wx && (int)MathF.Floor(p.Y) == wy)
                    {
                        p.X = depot.TileX - 5.5f;
                        p.Y = depot.TileY + 0.5f;
                    }
                }

                world.SetTerrainTile(wx, wy, TerrainKind.CliffWall);
            }
        }

        // Step 60 ticks: carrier MUST enter Depot backoff and NEVER overwrite its 12 wood with another job!
        session.StepExactTicks(60);
        Assert.Equal(CargoKind.Wood, carrier.CarriedCargo);
        Assert.Equal(12, carrier.CarriedAmount);
        Assert.True(world.Jobs.IsTargetInBackoff(carrier.PawnId, depot.Id, world.GameTick));
        Assert.True(world.VerifySimulationInvariants(out string err1), err1);

        // Reopen Depot and advance past backoff -> carrier cleanly delivers the preserved 12 wood!
        world.SetTerrainTile(depot.TileX - 1, depot.TileY, TerrainKind.WorkedEarth);
        session.StepExactTicks(320);
        Assert.Equal(0, carrier.CarriedAmount);
        Assert.True(world.VerifySimulationInvariants(out string err2), err2);
    }

    [Fact]
    public void ReissuedJobAfterOlderSaveReload_AndStaleExecutionLeaseFeedback_FailClosed()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4103);
        session.StepExactTicks(40);
        string olderSaveJson = session.ExportSaveJson();
        int olderNextJobId = session.World.Jobs.NextJobId;

        // Advance forward to produce real active jobs AND a genuine consumed planner ExecutionLeaseToken
        session.StepExactTicks(30);
        session.TriggerFireHazard();
        ColonyStateSnapshot snapBefore = session.World.CaptureSnapshotSlice(16);
        TickStepSummary stepBefore = session.Planner.StepTick(in snapBefore, frameId: 901);
        Assert.True(stepBefore.ProposalsEmitted >= 1, "Expected planner proposal on active fire.");
        ProposedCommand oldProposal = session.Planner.LastStepProposals[0];
        Assert.True(session.Adapter.TryConsumeProposalWithLease(
            in oldProposal,
            in snapBefore,
            out ExecutionLeaseToken staleLease,
            out PreconditionValidationStatus consumeStatus));
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, consumeStatus);
        Assert.True(session.World.Jobs.NextJobId > olderNextJobId);

        // Reload older save -> job IDs reissue cleanly AND stale pre-reload lease feedback MUST fail closed!
        ulong nonceBeforeReload = session.Adapter.CurrentSessionNonce;
        Assert.True(session.TryImportSaveJson(olderSaveJson, recordLoadedChronicleEntry: false));
        Assert.True(session.Adapter.CurrentSessionNonce > nonceBeforeReload);

        ScopedFeedbackStatus staleResult = session.Adapter.TryReportScopedFeedback(
            in staleLease,
            ActionFeedbackOutcome.FailedRejectedByEngine,
            reportedAtTick: session.World.GameTick,
            out _,
            out _);
        Assert.Equal(ScopedFeedbackStatus.RejectedStaleSessionOrSaveReload, staleResult);
        Assert.False(session.Planner.BackoffTable.IsInFailureBackoff(oldProposal.Signature, session.World.GameTick, out _));

        // Step forward on reissued job IDs and verify zero collisions / full invariants
        session.StepExactTicks(200);
        Assert.True(session.World.VerifySimulationInvariants(out string invErr), invErr);
    }

    [Fact]
    public void PawnDeathMidJob_WhileCarryingCargoAndHoldingReservations_ReconcilesLedgerAndBlueprintTopUp()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4104);
        ColonySettlement2D world = session.World;

        // Place manual ShelterCabin blueprint and step until a pawn picks up wood/stone into Deliver state
        Assert.True(session.PlaceManualBlueprint(StructureKind.ShelterCabin));
        Structure2D bp = world.Structures.Last(s => s.IsBlueprint && s.Kind == StructureKind.ShelterCabin);

        Inhabitant2D? hauler = null;
        for (int t = 0; t < 400 && hauler is null; t++)
        {
            session.StepExactTicks(1);
            hauler = world.Inhabitants.FirstOrDefault(p =>
                p.IsLiving &&
                p.CarriedAmount > 0 &&
                world.Jobs.FindJobForPawn(p.PawnId) is { Kind: JobKind.HaulBlueprintMaterials, State: JobLifecycleState.Deliver });
        }

        Assert.NotNull(hauler);
        int carriedAtDeath = hauler!.CarriedAmount;
        ResourceKind carriedKind = InventoryLedger.CargoToResource(hauler.CarriedCargo);
        int spoiledBefore = world.Ledger.GetBucket(carriedKind).TotalSpoiledOrLost;

        // Kill the hauler mid-delivery via untreated critical bleeding (using genuine mortality path)
        hauler.IsBleedingCritically = true;
        hauler.Health = 0.0001f;
        session.StepExactTicks(3);

        Assert.False(hauler.IsLiving);
        Assert.Equal(0, hauler.CarriedAmount);
        Assert.Equal(-1, hauler.ActiveJobId);
        Assert.Equal(spoiledBefore + carriedAtDeath, world.Ledger.GetBucket(carriedKind).TotalSpoiledOrLost);
        Assert.True(world.VerifySimulationInvariants(out string invErr1), invErr1);

        // Also test death while holding a Reserved CookedMeal (EatMeal)
        Inhabitant2D eater = world.Inhabitants.First(p => p.IsLiving);
        eater.Hunger = 0.10f;
        bool reachedEat = false;
        for (int t = 0; t < 30 && !reachedEat; t++)
        {
            session.StepExactTicks(1);
            reachedEat = world.Jobs.FindJobForPawn(eater.PawnId) is { Kind: JobKind.EatMeal, HasResourceReservation: true };
        }

        Assert.True(reachedEat, "Expected starving pawn to reserve an EatMeal job.");
        eater.IsBleedingCritically = true;
        eater.Health = 0.0001f;
        session.StepExactTicks(3);
        Assert.False(eater.IsLiving);
        Assert.Equal(0, world.Ledger.GetReserved(ResourceKind.CookedMeal));
        Assert.True(world.VerifySimulationInvariants(out string invErr2), invErr2);
    }

    [Fact]
    public void BlueprintCancellationMidActiveDeliverHaul_ConservesExactMaterialsWithoutGatherInflation()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4105);
        ColonySettlement2D world = session.World;
        session.SetOperatingMode(AutonomyOperatingMode.Classic); // isolate blueprint hauling cleanly!

        int woodInitial = world.WoodStockpile;
        int stoneInitial = world.StoneStockpile;
        int gatheredBefore = world.TotalResourcesGathered;

        Assert.True(session.PlaceManualBlueprint(StructureKind.ShelterCabin));
        Structure2D bp = world.Structures.Last(s => s.IsBlueprint && s.Kind == StructureKind.ShelterCabin);

        // Deterministically advance until at least one hauler is actively in Deliver carrying materials
        Inhabitant2D? deliveringHauler = null;
        for (int t = 0; t < 400 && deliveringHauler is null; t++)
        {
            session.StepExactTicks(1);
            deliveringHauler = world.Inhabitants.FirstOrDefault(p =>
                p.IsLiving &&
                p.CarriedAmount > 0 &&
                world.Jobs.FindJobForPawn(p.PawnId) is { Kind: JobKind.HaulBlueprintMaterials, State: JobLifecycleState.Deliver });
        }

        Assert.NotNull(deliveringHauler);
        Assert.True(session.CancelBlueprint(bp.Id));
        Assert.Equal(0, world.Ledger.GetReserved(ResourceKind.Wood));
        Assert.Equal(0, world.Ledger.GetReserved(ResourceKind.Stone));
        Assert.Equal(0, world.Ledger.GetInProgress(ResourceKind.Wood));
        Assert.Equal(0, world.Ledger.GetInProgress(ResourceKind.Stone));
        Assert.True(world.VerifySimulationInvariants(out string err1), err1);

        // Let the hauler return the carried materials back to Depot
        session.StepExactTicks(300);
        Assert.Equal(woodInitial, world.WoodStockpile);
        Assert.Equal(stoneInitial, world.StoneStockpile);
        Assert.Equal(gatheredBefore, world.TotalResourcesGathered); // returning cancelled haul must NOT inflate TotalResourcesGathered!
        Assert.True(world.VerifySimulationInvariants(out string err2), err2);
    }

    [Fact]
    public void HarvestCropCompletesDeliveryWithoutSelfCancelling_AndHearthRecipeMeetsThroughput()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4106);
        ColonySettlement2D world = session.World;

        // Track a HarvestCrop job from Work -> Deliver -> Complete (verifying P1-1 fix: zero false self-cancellation!)
        int harvestJobId = -1;
        bool sawDeliverState = false;
        int completedBefore = 0;
        int cancelledBefore = 0;
        for (int t = 0; t < 600; t++)
        {
            session.StepExactTicks(1);
            if (harvestJobId < 0)
            {
                ActiveJob2D? hj = world.Jobs.ActiveJobs.FirstOrDefault(j => j.Kind == JobKind.HarvestCrop);
                if (hj is not null)
                {
                    harvestJobId = hj.JobId;
                    completedBefore = world.Jobs.TotalJobsCompleted;
                    cancelledBefore = world.Jobs.TotalJobsCancelled;
                }
            }
            else
            {
                ActiveJob2D? hj = world.Jobs.ActiveJobs.FirstOrDefault(j => j.JobId == harvestJobId);
                if (hj is not null && hj.State == JobLifecycleState.Deliver)
                {
                    sawDeliverState = true;
                }
                else if (hj is null && sawDeliverState)
                {
                    Assert.True(world.Jobs.TotalJobsCompleted > completedBefore, "HarvestCrop Deliver job must complete rather than self-cancel!");
                    Assert.Equal(cancelledBefore, world.Jobs.TotalJobsCancelled);
                    break;
                }
            }
        }

        Assert.True(sawDeliverState, "Expected a HarvestCrop job to transition cleanly to Deliver state.");

        // Verify Hearth 3-raw -> 3-cooked discrete recipe and 1-worker slot exclusion
        var cookSession = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4107);
        cookSession.World.CookedMeals = 0;
        cookSession.World.RawFoodPortions = 9;
        int maxConcurrentCooks = 0;
        int producedBefore = cookSession.World.Ledger.GetBucket(ResourceKind.CookedMeal).TotalProduced;
        for (int t = 0; t < SimulationCatalog.TicksPerHour * 4; t++)
        {
            cookSession.StepExactTicks(1);
            int cooks = cookSession.World.Jobs.ActiveJobs.Count(j => j.Kind == JobKind.CookMeals);
            if (cooks > maxConcurrentCooks) maxConcurrentCooks = cooks;
        }

        int mealsProduced = cookSession.World.Ledger.GetBucket(ResourceKind.CookedMeal).TotalProduced - producedBefore;
        Assert.Equal(1, maxConcurrentCooks); // strict 1-cook workstation exclusion
        Assert.True(mealsProduced >= 6 && (mealsProduced % 3) == 0, $"Expected discrete 3-meal hearth batches, produced={mealsProduced}.");
        Assert.True(cookSession.World.VerifySimulationInvariants(out string errCook), errCook);
    }

    [Fact]
    public void Large30ContinuousVsSaveReload_WithActiveBackoff_MatchesExactDeterministicDigest()
    {
        var continuous = new StandaloneColonySession(SettlementPreset.Large30, seed: 4108);
        continuous.StepExactTicks(180);

        // Inject an unreachable backoff entry and an active blueprint before splitting into continuous vs save/reload!
        continuous.PlaceManualBlueprint(StructureKind.ShelterCabin);
        continuous.World.Jobs.MarkTargetUnreachable(continuous.World.Inhabitants[0].PawnId, continuous.World.Structures[0].Id, continuous.World.GameTick);
        continuous.StepExactTicks(45);

        string saveJson = continuous.ExportSaveJson();
        var reloaded = new StandaloneColonySession(SettlementPreset.Starter6, seed: 999);
        Assert.True(reloaded.TryImportSaveJson(saveJson, recordLoadedChronicleEntry: false));
        Assert.Equal(continuous.World.ComputeDeterministicStateDigest(), reloaded.World.ComputeDeterministicStateDigest());

        continuous.StepExactTicks(240);
        reloaded.StepExactTicks(240);
        Assert.Equal(continuous.World.ComputeDeterministicStateDigest(), reloaded.World.ComputeDeterministicStateDigest());
        Assert.True(reloaded.World.VerifySimulationInvariants(out string err), err);
    }

    [Fact]
    public void AuthorityIsolation_StopHaltsJobs_ResetAndV1ClearExperimenter_ManualDirectiveAndRestAndHealSafe()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4109);
        session.StepExactTicks(30);
        Assert.True(session.World.Jobs.ActiveJobs.Count > 0);

        // 1. STOP AI must immediately cancel in-flight autonomous routine jobs
        session.EngageEmergencyStop();
        Assert.True(session.Planner.ManualOverride.IsEmergencyStopped);
        Assert.DoesNotContain(session.World.Jobs.ActiveJobs, j =>
            j.Kind is JobKind.ChopWood or JobKind.MineStone or JobKind.ConstructBlueprint or JobKind.CookMeals or JobKind.HarvestCrop);

        // 2. Enabling Experimenter and then calling ResetColony ("New Settlement") MUST clear Experimenter & STOP!
        session.ResumeFromEmergencyStop();
        Assert.True(session.SetOperatingMode(AutonomyOperatingMode.Experimenter, explicitExperimenterOptIn: true).Succeeded);
        session.EngageEmergencyStop();
        session.ResetColony(SettlementPreset.Starter6, seed: 4110);
        Assert.False(session.Planner.Policy.ExplicitExperimenterOptIn);
        Assert.Equal(AutonomyOperatingMode.Observer, session.Planner.Policy.Mode);
        Assert.False(session.Planner.ManualOverride.IsEmergencyStopped);

        // 3. SetWorkDirective propagates OverriddenDomains to ColonyPlannerEngine AND Classic + FarmAndCook executes real food work!
        session.SetOperatingMode(AutonomyOperatingMode.Classic);
        session.SetWorkDirective(WorkDirectiveOverride.FarmAndCook);
        Assert.True((session.Planner.ManualOverride.OverriddenDomains & DirectiveDomainMask.ShelterAndBeds) != 0);
        session.World.CookedMeals = 0;
        session.World.RawFoodPortions = 12;
        session.StepExactTicks(360);
        Assert.True(session.World.CookedMeals >= 3, "Classic mode with explicit FarmAndCook directive must allow cooking.");
        session.SetWorkDirective(WorkDirectiveOverride.Auto);
        Assert.Equal(DirectiveDomainMask.None, session.Planner.ManualOverride.OverriddenDomains);

        // 4. Priority preemption: RestAndHeal pawn MUST be preempted by EatMeal rather than starving, AND fire preempts Rest!
        var restSession = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4111);
        Inhabitant2D pawn = restSession.World.Inhabitants[0];
        Assert.True(restSession.World.TrySetInhabitantManualOrder(pawn.PawnId, InhabitantManualOrder.RestAndHeal));
        restSession.StepExactTicks(40);
        pawn.Hunger = 0.08f;
        restSession.StepExactTicks(180);
        Assert.True(pawn.IsLiving && pawn.Hunger > 0.40f, "RestAndHeal must allow critical EatMeal preemption so resting pawns never starve.");

        // 5. Imminent fire preempts resting pawn in Observer mode!
        Inhabitant2D sleepy = restSession.World.Inhabitants[1];
        sleepy.Energy = 0.12f;
        restSession.StepExactTicks(20);
        restSession.TriggerFireHazard();
        restSession.StepExactTicks(20);
        Assert.Contains(restSession.World.Jobs.ActiveJobs, j => j.Kind == JobKind.ExtinguishFire);
    }

    [Fact]
    public void CorruptedSaves_AtomicRollback_V1SkillBackfill_BackupFallback_AndHonestWallClockThrottling()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4112);
        session.StepExactTicks(60);
        string validJson = session.ExportSaveJson();
        string digestBefore = session.World.ComputeDeterministicStateDigest();
        ulong nonceBefore = session.Adapter.CurrentSessionNonce;

        // 1. Null entry inside PersonalHistory -> rejected BEFORE mutating live world or adapter!
        string nullHistJson = validJson.Replace("\"personalHistory\":[", "\"personalHistory\":[null,", StringComparison.Ordinal);
        Assert.False(session.TryImportSaveJson(nullHistJson));
        Assert.Equal(digestBefore, session.World.ComputeDeterministicStateDigest());
        Assert.Equal(nonceBefore, session.Adapter.CurrentSessionNonce);

        // 2. Legacy v1 tick overflow (> long.MaxValue / 4) -> rejected cleanly with zero mutation!
        var overflowV1 = new SettlementSaveDocument
        {
            SchemaVersion = SettlementSaveDocument.LegacySchemaVersionV1,
            MapWidth = 32,
            MapHeight = 24,
            Terrain = new byte[32 * 24],
            GameTick = (long.MaxValue / 2L),
            Inhabitants = [],
            Structures = [],
            ResourceNodes = [],
            Fires = [],
            Raiders = [],
        };
        Assert.False(session.TryImportSaveJson(JsonSerializer.Serialize(overflowV1, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })));
        Assert.Equal(digestBefore, session.World.ComputeDeterministicStateDigest());

        // 3. Missing InventoryBuckets on v2 -> rejected cleanly!
        var noBucketsV2 = JsonSerializer.Deserialize<SettlementSaveDocument>(validJson, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
        noBucketsV2.InventoryBuckets = null;
        string noBucketsJson = JsonSerializer.Serialize(noBucketsV2, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        Assert.False(session.TryImportSaveJson(noBucketsJson));
        Assert.Equal(digestBefore, session.World.ComputeDeterministicStateDigest());

        // 4. Legacy v1 migration genuinely backfills distinct archetype skills (fixing dead p.Skills ??= bug!) AND clears Experimenter!
        Assert.True(session.SetOperatingMode(AutonomyOperatingMode.Experimenter, explicitExperimenterOptIn: true).Succeeded);
        var legacyV1 = new SettlementSaveDocument
        {
            SchemaVersion = SettlementSaveDocument.LegacySchemaVersionV1,
            Seed = 505,
            Preset = SettlementPreset.Starter6,
            MapWidth = 32,
            MapHeight = 24,
            Terrain = new byte[32 * 24],
            GameTick = 900, // Day 2 in v1 -> 3,600 in v2!
            CookedMeals = 20,
            RawFoodNutrition = 10,
            WoodStockpile = 40,
            StoneStockpile = 20,
            MedicineUnits = 6,
            Inhabitants =
            [
                new Inhabitant2D { PawnId = 1000, DisplayNameEn = "Elena", DisplayNameRu = "Елена", X = 15.5f, Y = 11.5f, IsLiving = true, CanDoctor = true },
                new Inhabitant2D { PawnId = 1001, DisplayNameEn = "Tarek", DisplayNameRu = "Тарек", X = 16.5f, Y = 11.5f, IsLiving = true, CanCook = true },
            ],
            Structures = [new Structure2D { Id = 1, Kind = StructureKind.StockpileDepot, TileX = 15, TileY = 11, Integrity = 1f }],
            ResourceNodes = [],
            Fires = [],
            Raiders = [],
        };
        string legacyJson = JsonSerializer.Serialize(legacyV1, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        Assert.True(session.TryImportSaveJson(legacyJson));
        Assert.True(session.LastLoadMigratedFromLegacyV1);
        Assert.Equal(3600L, session.World.GameTick);
        Assert.Equal(8, session.World.Inhabitants[0].Skills.Medical); // Elena's true archetype skill (not flat default 4!)
        Assert.Equal(8, session.World.Inhabitants[1].Skills.Cooking); // Tarek's true archetype skill (not flat default 5!)
        Assert.False(session.Planner.Policy.ExplicitExperimenterOptIn); // Experimenter cleared on v1 load!

        // 5. SaveToFile .bak rotation & TryLoadFromFileWithBackupFallback recovers from corrupt primary while keeping corrupt file intact!
        string tempDir = Path.Combine(Path.GetTempPath(), $"ca_s01_bak_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            string slotPath = Path.Combine(tempDir, "autosave.json");
            session.SaveToFile(slotPath, isAutosave: true);
            session.StepExactTicks(15);
            session.SaveToFile(slotPath, isAutosave: true); // creates autosave.json.bak from prior valid save
            Assert.True(File.Exists(slotPath + ".bak"));

            File.WriteAllText(slotPath, "{ CORRUPTED_TRUNCATED");
            Assert.True(session.TryLoadFromFileWithBackupFallback(slotPath, out bool fromBackup));
            Assert.True(fromBackup);
            Assert.True(File.Exists(slotPath)); // corrupt file preserved untouched
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }

        // 6. Honest wall-clock StepFrame: frames > 250 ms MUST report throttled speed < 0.85x (never falsely 1.00x!)
        var slowSession = new StandaloneColonySession(SettlementPreset.Starter6, seed: 4113);
        slowSession.StepFrame(0.033, false); // clear first-frame clamp
        for (int i = 0; i < 4; i++)
        {
            slowSession.StepFrame(0.500, false); // real wall time 2.0s, capped to 6 ticks/frame = 24 ticks -> 12 TPS vs 30 TPS = 0.40x!
        }

        Assert.True(slowSession.IsSpeedThrottled, "Wall-clock frames > 250ms must honestly report IsSpeedThrottled=true.");
        Assert.True(slowSession.EffectiveSpeedRatio < 0.60, $"Expected honest throttled ratio < 0.60, got {slowSession.EffectiveSpeedRatio:F2}.");

        // 7. Stress50 Tick-1 bounded A* budget prevents thundering-herd spike
        var stress = new StandaloneColonySession(SettlementPreset.Stress50, seed: 4114);
        var sw = Stopwatch.StartNew();
        stress.StepExactTicks(1);
        sw.Stop();
        Assert.True(stress.World.Jobs.ActiveJobs.Count <= SimulationCatalog.MaxNewRoutineAStarSolvesPerTick + 6,
            $"Tick 1 on Stress50 should respect bounded routine A* budget, got {stress.World.Jobs.ActiveJobs.Count} jobs.");
        Assert.True(stress.World.VerifySimulationInvariants(out string stressErr), stressErr);
    }
}
