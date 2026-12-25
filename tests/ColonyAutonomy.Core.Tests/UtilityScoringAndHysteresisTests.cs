using System;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Profiles;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Scoring;
using ColonyAutonomy.Core.Simulation;
using ColonyAutonomy.Core.State;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class UtilityScoringAndHysteresisTests
{
    [Fact]
    public void ResponseCurve_NormalizesFiniteInputsAndRejectsNanInfinityOrInvalidRanges()
    {
        var linear = new ResponseCurve(ResponseCurveKind.Linear, 0.0f, 10.0f, 1.0f, Invert: false);
        Assert.True(linear.TryEvaluate(-5.0f, out float lo) && lo == 0.0f);
        Assert.True(linear.TryEvaluate(5.0f, out float mid) && Math.Abs(mid - 0.5f) < 1e-5f);
        Assert.True(linear.TryEvaluate(25.0f, out float hi) && hi == 1.0f);

        var logisticInv = new ResponseCurve(ResponseCurveKind.Logistic, 0.0f, 100.0f, 8.0f, Invert: true);
        Assert.True(logisticInv.TryEvaluate(0.0f, out float l0) && Math.Abs(l0 - 1.0f) < 1e-4f);
        Assert.True(logisticInv.TryEvaluate(100.0f, out float l1) && Math.Abs(l1 - 0.0f) < 1e-4f);

        Assert.False(linear.TryEvaluate(float.NaN, out _));
        Assert.False(linear.TryEvaluate(float.PositiveInfinity, out _));
        Assert.False(linear.TryEvaluate(float.NegativeInfinity, out _));

        var invertedBounds = new ResponseCurve(ResponseCurveKind.Linear, 10.0f, 5.0f, 1.0f, Invert: false);
        Assert.False(invertedBounds.TryEvaluate(7.0f, out _));
    }

    [Fact]
    public void StrategicProfileCatalog_PreservesAll26CanonicalIdsAndValidatesProfileFormat()
    {
        Assert.Equal(26, StrategicProfileCatalog.AllProfiles.Count);
        for (int i = 1; i <= 26; i++)
        {
            var id = new ProfileId($"CA-G{i:D2}");
            Assert.True(StrategicProfileCatalog.TryGetMetadata(id, out StrategicProfileMetadata meta));
            Assert.Equal(id, meta.Id);
        }

        // Only representative CA-G01 (Survival) and illustrative CA-G06 (Military Power) claim Core MVP implementation
        int implementedCount = 0;
        foreach (StrategicProfileMetadata m in StrategicProfileCatalog.AllProfiles)
        {
            if (m.IsImplementedInCoreMvp)
            {
                implementedCount++;
            }
        }

        Assert.Equal(2, implementedCount);
        Assert.Throws<ArgumentException>(() => new ProfileId("CA-G00"));
        Assert.Throws<ArgumentException>(() => new ProfileId("CA-G27"));
        Assert.Throws<ArgumentException>(() => new ProfileId("ca-g01"));
        Assert.Throws<ArgumentException>(() => new ProfileId(""));
    }

    [Fact]
    public void UtilityScorer_BreaksExactScoreTiesDeterministicallyBySafetyRank()
    {
        var scorer = new UtilityScorer();
        var policy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var buffer = new ScoredDirectiveCandidate[UtilityScorer.DirectiveCount];

        // Equal weight custom provider returning 0.80f across MedicalCare and FoodSecurity,
        // with both domains experiencing 1.0f raw urgency (critical bleeding AND 0.0 days food).
        var equalWeights = new FixedWeightProvider(0.80f);
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1),
            new MapId(1),
            new SnapshotGeneration(1),
            gameTick: 100,
            livingColonists: 6,
            nutritionDays: 0.0f,
            bleedingCount: 2);

        scorer.EvaluateDirectives(
            in snap,
            in policy,
            ManualOverrideState.None,
            ColonyCrisisFlags.None,
            ActiveDirectiveCommitment.None,
            equalWeights,
            buffer,
            out ScoredDirectiveCandidate winner,
            out ScoredDirectiveCandidate rejected,
            out _,
            out _);

        // Both score 0.80f; MedicalCare (rank 1) deterministically wins over FoodSecurity (rank 3)
        Assert.Equal(DirectiveDomain.MedicalCare, winner.Domain);
        Assert.Equal(DirectiveDomain.FoodSecurity, rejected.Domain);
    }

    [Fact]
    public void HysteresisAndMinimumCommitment_PreventOscillationWhileAllowingCriticalEmergencyPreemption()
    {
        var schedule = new PlannerScheduleConfig(60, T1OperationalIntervalTicks: 10, 0, T2StrategicIntervalTicks: 10, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());
        var world = new WorldId(1);
        var map = new MapId(1);

        // Tick 10: Food drops low (4.0 days -> urgency ~0.62) -> commits to FoodSecurity for 500 ticks
        ColonyStateSnapshot lowFood = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10, livingColonists: 10, nutritionDays: 4.0f, enclosedBeds: 10);
        _ = engine.StepTick(in lowFood);
        Assert.Equal(DirectiveDomain.FoodSecurity, engine.ActiveCommitment.Domain);
        Assert.Equal(510L, engine.ActiveCommitment.CommittedUntilTick);

        // Tick 50..200: Mild bed deficit appears (9 beds for 10 colonists -> moderate score ~0.30, below 0.85 emergency preemption),
        // while food fluctuates near threshold (9.5..10.5 days). Commitment + hysteresis prevent thrashing to ShelterAndBeds!
        for (int t = 20; t <= 200; t += 10)
        {
            float jitterFood = (t % 20 == 0) ? 9.8f : 10.4f;
            ColonyStateSnapshot jitterSnap = SyntheticScenarioHarness.CreateSnapshot(
                world, map, new SnapshotGeneration((ulong)t), gameTick: t, livingColonists: 10, nutritionDays: jitterFood, enclosedBeds: 9);
            _ = engine.StepTick(in jitterSnap);
            Assert.Equal(DirectiveDomain.FoodSecurity, engine.ActiveCommitment.Domain);
        }

        // Tick 210: Life-threatening bleeding injury occurs (raw urgency 1.0 >= 0.85 emergency preemption) ->
        // immediately preempts FoodSecurity commitment before tick 510!
        ColonyStateSnapshot emergencySnap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(210), gameTick: 210, livingColonists: 10, nutritionDays: 10.0f, enclosedBeds: 9, bleedingCount: 1);
        _ = engine.StepTick(in emergencySnap);
        Assert.Equal(DirectiveDomain.MedicalCare, engine.ActiveCommitment.Domain);
    }

    private sealed class FixedWeightProvider(float uniformWeight) : Abstractions.IStrategicDirectiveWeightProvider
    {
        public float GetDomainWeight(DirectiveDomain domain, in ColonyPolicyConfig policy, in ColonyStateSnapshot snapshot) =>
            domain is DirectiveDomain.MedicalCare or DirectiveDomain.FoodSecurity ? uniformWeight : 0.0f;
    }
}
