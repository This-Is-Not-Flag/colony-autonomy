using System;
using System.Linq;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Observer;
using ColonyAutonomy.Simulation2D;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class StandaloneSimulation2DTests
{
    [Fact]
    public void AutonomousSurvival2D_InhabitantsMoveGatherBuildCabinAndExecutePlannerDecisions()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 20261225);
        int initialBeds = session.World.CountEnclosedBeds();
        float startX = session.World.Inhabitants[0].X;
        float startY = session.World.Inhabitants[0].Y;

        for (int f = 0; f < 900; f++)
        {
            session.StepFrame(deltaSeconds: 1.0 / 30.0, observerPanelOpen: false);
        }

        // Inhabitants visibly moved across the 2D settlement
        bool anyoneMoved = session.World.Inhabitants.Any(p =>
            MathF.Abs(p.X - startX) > 0.5f || MathF.Abs(p.Y - startY) > 0.5f);
        Assert.True(anyoneMoved);

        // Real ColonyPlannerEngine executed legitimate actions through SynchronousMainThreadAdapter
        Assert.True(session.World.TotalAcceptedActions > 0, "Expected planner actions to execute in 2D world.");
        Assert.True(
            session.World.TotalResourcesGathered > 0 || session.World.TotalStructuresBuilt > 0 || session.World.CountPendingBlueprints() > 0,
            "Expected autonomous gathering or construction activity.");
        Assert.True(
            session.World.CountEnclosedBeds(includeBlueprints: true) > initialBeds || session.World.TotalStructuresBuilt > 0,
            "Expected autonomous shelter expansion beyond starter bed deficit.");
    }

    [Fact]
    public void Interventions_FireAndRaidTriggersAreAutonomouslyResolved_AndEmergencyStopHaltsAutonomy()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 7711);
        session.TriggerFireHazard();
        Assert.Single(session.World.Fires);

        for (int f = 0; f < 500 && session.World.Fires.Count > 0; f++)
        {
            session.StepFrame(1.0 / 30.0, observerPanelOpen: false);
        }

        Assert.Empty(session.World.Fires);
        Assert.True(session.World.TotalFiresExtinguished >= 1);

        // Trigger perimeter raid + wounded inhabitant -> autonomous defense & medical tending resolve both
        session.TriggerPerimeterRaid();
        Assert.NotEmpty(session.World.Raiders);
        Assert.True(session.World.CountBleedingColonists() >= 1);

        for (int f = 0; f < 900 && (session.World.Raiders.Count > 0 || session.World.CountBleedingColonists() > 0); f++)
        {
            session.StepFrame(1.0 / 30.0, observerPanelOpen: false);
        }

        Assert.Empty(session.World.Raiders);
        Assert.Equal(0, session.World.CountBleedingColonists());
        Assert.True(session.World.TotalRaidersRepelled >= 1);
        Assert.True(session.World.TotalWoundsTended >= 1);

        // Emergency stop immediately halts planner mutations until resumed
        long mutationsBeforeStop = session.Adapter.TotalExecutedMutations;
        session.EngageEmergencyStop();
        for (int f = 0; f < 120; f++)
        {
            session.StepFrame(1.0 / 30.0, observerPanelOpen: false);
        }

        Assert.Equal(mutationsBeforeStop, session.Adapter.TotalExecutedMutations);
        Assert.True(session.Planner.ManualOverride.IsEmergencyStopped);

        session.ResumeFromEmergencyStop();
        Assert.False(session.Planner.ManualOverride.IsEmergencyStopped);
    }

    [Fact]
    public void StrategicGoals_AllowsOperationalSurvivalAndMilitaryPower_BlocksPlaceholdersFailClosed()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 303);
        Assert.Equal(ProfileId.Survival, session.Planner.Policy.PrimaryProfile);

        ObserverActionResult mil = session.SelectStrategicGoal(ProfileId.MilitaryPower);
        Assert.True(mil.Succeeded);
        Assert.Equal(ProfileId.MilitaryPower, session.Planner.Policy.PrimaryProfile);

        // Placeholder profile must fail closed
        ObserverActionResult placeholder = session.SelectStrategicGoal(ProfileId.TechnologicalCivilization);
        Assert.False(placeholder.Succeeded);
        Assert.Equal(ProfileId.MilitaryPower, session.Planner.Policy.PrimaryProfile);

        // Switch back to Survival and verify Classic mode skips planning
        Assert.True(session.SelectStrategicGoal(ProfileId.Survival).Succeeded);
        Assert.True(session.SetOperatingMode(AutonomyOperatingMode.Classic).Succeeded);
        long mutationsBeforeClassic = session.Adapter.TotalExecutedMutations;
        for (int f = 0; f < 150; f++)
        {
            session.StepFrame(1.0 / 30.0, observerPanelOpen: false);
        }

        Assert.Equal(mutationsBeforeClassic, session.Adapter.TotalExecutedMutations);
    }

    [Fact]
    public void PauseSpeedSaveLoadAndTapHitTest_WorkDeterministicallyAndPreserveEpochMonotonicity()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 919);
        session.SetLanguage(StandaloneLocalizationProvider.RussianCode);
        session.SelectPerformanceProfile(AndroidPerformanceProfile.Economy);

        // Tap-to-inspect inhabitant & issue manual order
        Inhabitant2D first = session.World.Inhabitants[0];
        session.InspectAtWorldTile(first.X, first.Y);
        Assert.Equal(InspectionTargetKind.Inhabitant, session.ActiveInspection.Kind);
        Assert.Equal(first.PawnId, session.ActiveInspection.EntityId);
        Assert.True(session.World.TrySetInhabitantManualOrder(first.PawnId, InhabitantManualOrder.FocusGather));

        // 4x speed is strictly clamped per frame to MaxTicksPerFrame
        session.SetSpeed(SimulationSpeed.Ultra4x);
        int ranAtSpike = session.StepFrame(deltaSeconds: 0.50, observerPanelOpen: true);
        Assert.InRange(ranAtSpike, 1, StandaloneColonySession.MaxTicksPerFrame);

        for (int f = 0; f < 40; f++)
        {
            session.StepFrame(1.0 / 30.0, observerPanelOpen: true);
        }

        // Pause halts tick advancement completely
        session.SetSpeed(SimulationSpeed.Paused);
        long pausedTick = session.World.GameTick;
        Assert.Equal(0, session.StepFrame(1.0 / 30.0, observerPanelOpen: false));
        Assert.Equal(pausedTick, session.World.GameTick);

        // Save snapshot -> advance further -> restore older save
        string savedJson = session.ExportSaveJson();
        ulong nonceBeforeLoad = session.Adapter.CurrentSessionNonce;
        int savedWood = session.World.WoodStockpile;

        session.SetSpeed(SimulationSpeed.Fast2x);
        for (int f = 0; f < 60; f++)
        {
            session.StepFrame(1.0 / 30.0, observerPanelOpen: false);
        }

        Assert.True(session.World.GameTick > pausedTick);
        Assert.True(session.TryImportSaveJson(savedJson));
        Assert.Equal(pausedTick, session.World.GameTick);
        Assert.Equal(savedWood, session.World.WoodStockpile);
        Assert.Equal(StandaloneLocalizationProvider.RussianCode, session.Localization.CurrentLanguageCode);
        Assert.Equal(AndroidPerformanceProfile.Economy, session.Performance.SelectedProfile);
        Assert.True(session.Adapter.CurrentSessionNonce > nonceBeforeLoad, "SessionNonce must advance monotonically across save reloads.");
    }

    [Theory]
    [InlineData(SettlementPreset.Starter6, 6)]
    [InlineData(SettlementPreset.Town15, 15)]
    [InlineData(SettlementPreset.Large30, 30)]
    [InlineData(SettlementPreset.Stress50, 50)]
    public void PopulationPresets_RunBoundedWithoutExceptionsAndHaveFullEnRuLocalizationParity(SettlementPreset preset, int expectedPop)
    {
        var session = new StandaloneColonySession(preset, seed: 4242);
        Assert.Equal(expectedPop, session.World.ColonistCount);

        for (int f = 0; f < 60; f++)
        {
            session.StepFrame(1.0 / 30.0, observerPanelOpen: false);
        }

        StandaloneTelemetrySample sample = session.CaptureTelemetrySample();
        Assert.Equal(StandaloneColonySession.TelemetrySourceTag, sample.SourceClassification);
        Assert.Equal(expectedPop, sample.ColonistCount);
        Assert.True(session.World.GameTick >= 60);

        // 100% EN/RU localization key parity and enum coverage
        var enKeys = session.Localization.EnglishCatalog.Entries.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var ruKeys = session.Localization.RussianCatalog.Entries.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(enKeys, ruKeys);

        foreach (ColonyAutonomy.Core.Diagnostics.DecisionOutcome outcome in Enum.GetValues<ColonyAutonomy.Core.Diagnostics.DecisionOutcome>())
        {
            Assert.True(session.Localization.EnglishCatalog.Entries.ContainsKey($"CA.Outcome.{outcome}"), $"Missing EN outcome key CA.Outcome.{outcome}");
            Assert.True(session.Localization.RussianCatalog.Entries.ContainsKey($"CA.Outcome.{outcome}"), $"Missing RU outcome key CA.Outcome.{outcome}");
        }

        foreach (InhabitantActivity act in Enum.GetValues<InhabitantActivity>())
        {
            Assert.True(session.Localization.EnglishCatalog.Entries.ContainsKey($"CA.Demo.Activity.{act}"), $"Missing EN activity key CA.Demo.Activity.{act}");
            Assert.True(session.Localization.RussianCatalog.Entries.ContainsKey($"CA.Demo.Activity.{act}"), $"Missing RU activity key CA.Demo.Activity.{act}");
        }
    }

    [Fact]
    public void CausalSummaryAndChronicle_ReflectRealPlannerStateDeduplicateEventsAndSupportMapFocus()
    {
        var session = new StandaloneColonySession(SettlementPreset.Starter6, seed: 5511);

        // 1. Founded event recorded immediately with valid map focus
        Assert.NotEmpty(session.Chronicle.Entries);
        Assert.Equal(ChronicleEventKind.ColonyFounded, session.Chronicle.Entries[0].Kind);

        // 2. Starter6 bed shortage reflected truthfully in causal summary
        ColonyCausalSummary initial = session.CaptureCausalSummary();
        Assert.Equal("CA.Causal.Try.BuildShelter", initial.TryingToDoKey);
        Assert.Equal("CA.Causal.Why.BedShortage", initial.WhyNowKey);
        Assert.Equal(2, initial.WhyParamA);
        Assert.Equal(6, initial.WhyParamB);

        // 3. Fire crisis updates causal summary & chronicle, then extinguishes cleanly
        session.TriggerFireHazard();
        ColonyCausalSummary fireSummary = session.CaptureCausalSummary();
        Assert.True(fireSummary.IsCrisis);
        Assert.Equal("CA.Causal.Try.FightFire", fireSummary.TryingToDoKey);
        Assert.Contains(session.Chronicle.Entries, e => e.Kind == ChronicleEventKind.FireOutbreak && e.FocusKind == InspectionTargetKind.FireHazard);

        for (int f = 0; f < 500 && session.World.Fires.Count > 0; f++)
        {
            session.StepFrame(1.0 / 30.0, observerPanelOpen: false);
        }

        Assert.Contains(session.Chronicle.Entries, e => e.Kind == ChronicleEventKind.FireExtinguished);

        // 4. Switching goal + manual override + release reflected truthfully
        Assert.True(session.SelectStrategicGoal(ProfileId.MilitaryPower).Succeeded);
        Assert.Contains(session.Chronicle.Entries, e => e.Kind == ChronicleEventKind.StrategicGoalChanged);

        session.SetWorkDirective(WorkDirectiveOverride.GatherMaterials);
        ColonyCausalSummary overrideSummary = session.CaptureCausalSummary();
        Assert.True(overrideSummary.HasManualOverride);
        Assert.Equal("CA.Causal.Why.ManualDirective", overrideSummary.WhyNowKey);

        session.SetWorkDirective(WorkDirectiveOverride.Auto);
        Assert.False(session.CaptureCausalSummary().HasManualOverride);

        // 5. Chronicle rate-limit/dedupe prevents spamming identical events within cooldown window
        int beforeDedupe = session.Chronicle.Entries.Count;
        bool addedFirst = session.Chronicle.Record(session.World.GameTick, ChroniclePriority.Info, ChronicleEventKind.MaterialShortageBlocked, "CA.Chron.MatBlocked", 10, 40);
        bool addedDup = session.Chronicle.Record(session.World.GameTick + 5, ChroniclePriority.Info, ChronicleEventKind.MaterialShortageBlocked, "CA.Chron.MatBlocked", 10, 40);
        Assert.True(addedFirst);
        Assert.False(addedDup);
        Assert.Equal(beforeDedupe + 1, session.Chronicle.Entries.Count);

        // 6. Chronicle survives Save/Load round-trip cleanly
        string saveJson = session.ExportSaveJson();
        var loaded = new StandaloneColonySession(SettlementPreset.Starter6, seed: 1);
        Assert.True(loaded.TryImportSaveJson(saveJson));
        Assert.True(loaded.Chronicle.Entries.Count >= beforeDedupe + 1);
        Assert.Contains(loaded.Chronicle.Entries, e => e.Kind == ChronicleEventKind.ColonyLoaded);
    }
}
