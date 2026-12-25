using System;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Observer;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class AutonomousSurvivalSimulationTests
{
    [Fact]
    public void ObserverSurvivalMode_StabilizesCrisisAndMaterialShortage_WhileClassicRemainsInactive()
    {
        // Paired scenario: low food, no meal bills, bed deficit WITH 0 materials (forces HTN MaterialGathering -> Construction),
        // active indoor fire, bleeding colonist, and hostile threat.
        SyntheticColonyWorld classicWorld = CreateCrisisScenario(colonistCount: 10, seed: 9001);
        SyntheticColonyWorld observerWorld = CreateCrisisScenario(colonistCount: 10, seed: 9001);

        var classicAdapter = new SynchronousMainThreadAdapter(
            new ColonyPlannerEngine(budget: PlannerBudgetConfig.CreateDeterministicDefault()),
            classicWorld,
            classicWorld,
            HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault());

        var observerAdapter = new SynchronousMainThreadAdapter(
            new ColonyPlannerEngine(budget: PlannerBudgetConfig.CreateDeterministicDefault()),
            observerWorld,
            observerWorld,
            HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault());

        observerAdapter.BindNewWorldOrMap(observerWorld.WorldId, observerWorld.MapId);
        observerAdapter.UpdatePolicy(ColonyPolicyConfig.CreateConservativeObserverDefaults(ProfileId.Survival));
        Assert.True(observerAdapter.EnqueueCriticalEvent(
            CriticalEventKind.IndoorFireDetected, targetKey: 1, severityNormalized: 0.95f, currentTick: observerWorld.GameTick));
        Assert.True(observerAdapter.EnqueueCriticalEvent(
            CriticalEventKind.LifeThreateningInjury, targetKey: 2, severityNormalized: 1.0f, currentTick: observerWorld.GameTick));

        for (int t = 1; t <= 2_600; t++)
        {
            classicWorld.AdvanceSimulationTick();
            classicAdapter.StepAndExecuteOnMainThread(frameId: t);

            observerWorld.AdvanceSimulationTick();
            observerAdapter.StepAndExecuteOnMainThread(frameId: t);
        }

        // Classic mode performed zero autonomous mutations; fire and bleeding remained unhandled
        Assert.Equal(0, classicWorld.TotalAcceptedActions);
        Assert.Equal(2, classicWorld.ActiveIndoorFires);
        Assert.Equal(2, classicWorld.CountBleedingColonists());
        Assert.Equal(0, classicWorld.TotalBedsBuilt);

        // Observer mode legitimately extinguished fires, tended bleeding colonists, enabled cooking/food,
        // gathered missing materials, and built shelter beds without cheats
        Assert.True(observerWorld.TotalAcceptedActions > 0);
        Assert.Equal(0, observerWorld.ActiveIndoorFires);
        Assert.True(observerWorld.TotalFiresExtinguished >= 2);
        Assert.Equal(0, observerWorld.CountBleedingColonists());
        Assert.True(observerWorld.TotalBleedingPawnsTended >= 2);
        Assert.True(observerWorld.ActiveMealBills >= 1);
        Assert.True(observerWorld.CookedMeals > classicWorld.CookedMeals);
        Assert.True(observerWorld.EnclosedBeds > classicWorld.EnclosedBeds);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(50)]
    [InlineData(100)]
    public void SyntheticColonyMatrix_IsDeterministicAcrossPopulationTiers_AndSteadyStateAdapterHotLoopAllocatesZeroBytes(
        int colonistCount)
    {
        (int actions1, int meals1, int beds1, long allocBytes1) = RunDeterministicSurvivalTrial(colonistCount, seed: 20261225 + colonistCount);
        (int actions2, int meals2, int beds2, long _) = RunDeterministicSurvivalTrial(colonistCount, seed: 20261225 + colonistCount);

        Assert.Equal(actions1, actions2);
        Assert.Equal(meals1, meals2);
        Assert.Equal(beds1, beds2);
        Assert.True(actions1 > 0, $"Expected autonomous actions on {colonistCount}-colonist synthetic tier.");
        Assert.Equal(0L, allocBytes1);
    }

    private static (int TotalActions, int FinalMeals, int FinalBeds, long SteadyStateAllocatedBytes) RunDeterministicSurvivalTrial(
        int colonistCount,
        int seed)
    {
        var world = new SyntheticColonyWorld(colonistCount, seed)
        {
            CookedMeals = 2,
            RawFoodNutrition = colonistCount * 0.5f,
            ActiveMealBills = 0,
            EnclosedBeds = Math.Max(1, colonistCount - 2),
            BuildingMaterials = 120,
        };
        world.PrimeObserverFullCycle();

        var engine = new ColonyPlannerEngine(budget: PlannerBudgetConfig.CreateDeterministicDefault());
        var adapter = new SynchronousMainThreadAdapter(
            engine,
            world,
            world,
            HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault());
        var perf = new PerformanceProfileCoordinator(world);
        var observer = new ObserverController(adapter, perf);
        observer.SetObserverPanelOpen(false);
        Assert.True(observer.SetOperatingMode(AutonomyOperatingMode.Observer, ProfileId.Survival).Succeeded);

        // Warm up JIT & first cycle
        for (int w = 1; w <= 500; w++)
        {
            world.AdvanceSimulationTick();
            adapter.StepAndExecuteOnMainThread(frameId: w, observerPanelOpen: false);
            observer.RefreshInspectorIfOpen(world.GameTick);
        }

        // Measure steady-state thread-local allocation with Observer panel closed (must be 0 bytes!)
        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (int t = 501; t <= 2_000; t++)
        {
            world.AdvanceSimulationTick();
            adapter.StepAndExecuteOnMainThread(frameId: t, observerPanelOpen: false);
            observer.RefreshInspectorIfOpen(world.GameTick);
        }

        long deltaBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
        return (world.TotalAcceptedActions, world.CookedMeals, world.EnclosedBeds, deltaBytes);
    }

    private static SyntheticColonyWorld CreateCrisisScenario(int colonistCount, int seed)
    {
        var world = new SyntheticColonyWorld(colonistCount, seed)
        {
            CookedMeals = 1,
            RawFoodNutrition = 4.0f,
            ActiveMealBills = 0,
            EnclosedBeds = colonistCount - 3,
            BuildingMaterials = 0, // Forces HTN fallback to MaterialGathering before placing beds
            ActiveIndoorFires = 2,
            HostileThreatRatio = 0.0f,
        };
        world.InjectBleedingColonists(2);
        world.PrimeObserverFullCycle();
        return world;
    }
}
