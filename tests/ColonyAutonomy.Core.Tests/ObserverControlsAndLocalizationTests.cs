using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Profiles;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Observer;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class ObserverControlsAndLocalizationTests
{
    [Fact]
    public void ObserverController_EnforcesModes_TwoStepEndgameGate_PlaceholderBlocking_AndOverridePreservation()
    {
        var world = new SyntheticColonyWorld(colonistCount: 8, seed: 7701);
        world.PrimeObserverFullCycle();
        var adapter = new SynchronousMainThreadAdapter(
            new ColonyPlannerEngine(budget: PlannerBudgetConfig.CreateDeterministicDefault()),
            world,
            world,
            HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault());
        var perf = new PerformanceProfileCoordinator(world);
        var controller = new ObserverController(adapter, perf);

        // 1. Experimenter mode refused without explicit opt-in
        ObserverActionResult noOptIn = controller.SetOperatingMode(
            AutonomyOperatingMode.Experimenter, ProfileId.Survival, explicitExperimenterOptIn: false);
        Assert.False(noOptIn.Succeeded);
        Assert.Equal("CA.UI.Error.ExperimenterOptInRequired", noOptIn.StatusLocalizationKey);
        Assert.Equal(AutonomyOperatingMode.Classic, adapter.Engine.Policy.Mode);

        // 2. All 24 PlaceholderUnavailable profiles refused explicitly by ObserverController
        Assert.True(controller.SetOperatingMode(AutonomyOperatingMode.Observer, ProfileId.Survival).Succeeded);
        int blockedPlaceholders = 0;
        foreach (StrategicProfileMetadata meta in StrategicProfileCatalog.AllProfiles)
        {
            if (meta.ImplementationStatus == ProfileImplementationStatus.PlaceholderUnavailable)
            {
                ObserverActionResult sel = controller.SelectPrimaryProfile(meta.Id);
                Assert.False(sel.Succeeded);
                blockedPlaceholders++;
            }
        }

        Assert.Equal(24, blockedPlaceholders);
        Assert.Equal(ProfileId.Survival, adapter.Engine.Policy.PrimaryProfile);

        // Illustrative CA-G06 Military Power succeeds
        Assert.True(controller.SelectPrimaryProfile(ProfileId.MilitaryPower).Succeeded);
        Assert.Equal(ProfileId.MilitaryPower, adapter.Engine.Policy.PrimaryProfile);

        // 3. Irreversible endgame permission cannot be enabled in one step; requires valid unexpired two-step token
        ObserverActionResult directEndgame = controller.SetPermission(PermissionCategory.IrreversibleEndgameEvents, true);
        Assert.False(directEndgame.Succeeded);
        Assert.Equal("CA.UI.Error.EndgameConfirmationRequired", directEndgame.StatusLocalizationKey);
        Assert.False(adapter.Engine.Policy.HasPermission(PermissionCategory.IrreversibleEndgameEvents));

        ulong token = controller.ArmIrreversibleEndgameConfirmation(currentTick: 100);
        Assert.False(controller.ConfirmIrreversibleEndgamePermission(token ^ 1UL, currentTick: 110).Succeeded);

        ulong expiredToken = controller.ArmIrreversibleEndgameConfirmation(currentTick: 200);
        Assert.False(controller.ConfirmIrreversibleEndgamePermission(
            expiredToken, currentTick: 200 + ObserverController.EndgameConfirmationValidityTicks + 1).Succeeded);

        ulong validToken = controller.ArmIrreversibleEndgameConfirmation(currentTick: 1000);
        Assert.True(controller.ConfirmIrreversibleEndgamePermission(validToken, currentTick: 1050).Succeeded);
        Assert.True(adapter.Engine.Policy.HasPermission(PermissionCategory.IrreversibleEndgameEvents));

        // Revoking directly succeeds immediately
        Assert.True(controller.SetPermission(PermissionCategory.IrreversibleEndgameEvents, false).Succeeded);
        Assert.False(adapter.Engine.Policy.HasPermission(PermissionCategory.IrreversibleEndgameEvents));

        // 4. Emergency stop + clear/resume preserves manual domain overrides and player pause
        controller.SetManualDomainOverride(DirectiveDomainMask.FoodSecurity, expiresAtTick: 5000);
        controller.SetPlayerPaused(true);
        controller.EngageEmergencyStop(currentTick: 1100);
        Assert.True(adapter.Engine.ManualOverride.IsEmergencyStopped);
        Assert.True(adapter.Engine.ManualOverride.IsPausedByPlayer);
        Assert.Equal(DirectiveDomainMask.FoodSecurity, adapter.Engine.ManualOverride.OverriddenDomains);

        controller.ClearEmergencyStopAndResume();
        Assert.False(adapter.Engine.ManualOverride.IsEmergencyStopped);
        Assert.True(adapter.Engine.ManualOverride.IsPausedByPlayer);
        Assert.Equal(DirectiveDomainMask.FoodSecurity, adapter.Engine.ManualOverride.OverriddenDomains);
        Assert.Equal(5000L, adapter.Engine.ManualOverride.OverrideExpiresAtTick);
    }

    [Fact]
    public void PerformanceProfileCoordinator_AppliesAllFiveProfiles_AndAdaptiveThermalHysteresis()
    {
        var world = new SyntheticColonyWorld(colonistCount: 12);
        var coordinator = new PerformanceProfileCoordinator(world);

        AppliedPerformanceProfileSettings economy = coordinator.SelectProfile(AndroidPerformanceProfile.Economy);
        Assert.Equal(30, economy.TargetFpsCap);
        Assert.Equal(Port17ScheduleMode.Frames, economy.ScheduleMode);
        Assert.Equal(30, world.CurrentTargetFpsCap);
        Assert.True(economy.AppliedToPort17Bridge);

        AppliedPerformanceProfileSettings sim = coordinator.SelectProfile(AndroidPerformanceProfile.SimulationPriority);
        Assert.Equal(30, sim.TargetFpsCap);
        Assert.Equal(Port17ScheduleMode.Ticks, sim.ScheduleMode);

        AppliedPerformanceProfileSettings perf = coordinator.SelectProfile(AndroidPerformanceProfile.Performance);
        Assert.Equal(90, perf.TargetFpsCap);
        Assert.Equal(Port17ScheduleMode.Frames, perf.ScheduleMode);

        // Adaptive profile throttles on moderate thermal status (>= 2) and holds for hysteresis window before recovering
        world.CurrentThermalStatus = 0;
        world.RealizedToTargetTpsRatio = 1.0f;
        AppliedPerformanceProfileSettings adaptiveIdle = coordinator.SelectProfile(AndroidPerformanceProfile.Adaptive, currentTick: 100);
        Assert.Equal(60, adaptiveIdle.TargetFpsCap);
        Assert.False(adaptiveIdle.AdaptiveThrottleActive);

        world.CurrentThermalStatus = 2;
        AppliedPerformanceProfileSettings throttled = coordinator.EvaluateAdaptiveTelemetry(currentTick: 200);
        Assert.True(throttled.AdaptiveThrottleActive);
        Assert.Equal(30, throttled.TargetFpsCap);
        Assert.Equal(Port17ScheduleMode.Frames, throttled.ScheduleMode);
        Assert.Equal(2.0f, throttled.AiCadenceMultiplier);

        // Cooling down within hold window MUST NOT immediately oscillate back
        world.CurrentThermalStatus = 0;
        AppliedPerformanceProfileSettings held = coordinator.EvaluateAdaptiveTelemetry(currentTick: 400);
        Assert.True(held.AdaptiveThrottleActive);
        Assert.Equal(30, held.TargetFpsCap);

        // Cooling sustained past hysteresis window recovers cleanly to 60 FPS Default
        AppliedPerformanceProfileSettings recovered = coordinator.EvaluateAdaptiveTelemetry(
            currentTick: 200 + PerformanceProfileCoordinator.AdaptiveMinHoldTicks);
        Assert.False(recovered.AdaptiveThrottleActive);
        Assert.Equal(60, recovered.TargetFpsCap);
        Assert.Equal(Port17ScheduleMode.Default, recovered.ScheduleMode);
    }

    [Fact]
    public void LocalizationCatalog_EnAndRuModXmlFilesHaveFullKeyParity_AndInspectorZeroWorkWhenClosed()
    {
        string languagesDir = LocateModLanguagesDirectory();
        string enPath = Path.Combine(languagesDir, "English", "Keyed", "ColonyAutonomy_Keys.xml");
        string ruPath = Path.Combine(languagesDir, "Russian", "Keyed", "ColonyAutonomy_Keys.xml");

        LocalizationCatalog en = LocalizationCatalog.LoadFromRimWorldKeyedXml("en", enPath);
        LocalizationCatalog ru = LocalizationCatalog.LoadFromRimWorldKeyedXml("ru", ruPath);

        // 100% key parity between English and Russian catalogs
        Assert.Equal(en.Count, ru.Count);
        Assert.True(en.Entries.Keys.OrderBy(k => k, StringComparer.Ordinal)
            .SequenceEqual(ru.Entries.Keys.OrderBy(k => k, StringComparer.Ordinal)));

        // Every canonical CA-G01..CA-G26 profile, OperatingMode, CommandKind, DecisionOutcome, and PerformanceProfile must be localized
        foreach (StrategicProfileMetadata meta in StrategicProfileCatalog.AllProfiles)
        {
            Assert.True(en.Entries.ContainsKey(meta.TitleLocalizationKey), $"Missing EN key {meta.TitleLocalizationKey}");
            Assert.True(ru.Entries.ContainsKey(meta.TitleLocalizationKey), $"Missing RU key {meta.TitleLocalizationKey}");
        }

        foreach (CommandKind kind in Enum.GetValues<CommandKind>())
        {
            Assert.True(en.Entries.ContainsKey($"CA.Command.{kind}"), $"Missing EN command key CA.Command.{kind}");
        }

        foreach (DecisionOutcome outcome in Enum.GetValues<DecisionOutcome>())
        {
            Assert.True(en.Entries.ContainsKey($"CA.Outcome.{outcome}"), $"Missing EN outcome key CA.Outcome.{outcome}");
        }

        foreach (AndroidPerformanceProfile p in Enum.GetValues<AndroidPerformanceProfile>())
        {
            Assert.True(en.Entries.ContainsKey($"CA.PerfProfile.{p}"), $"Missing EN perf profile key CA.PerfProfile.{p}");
        }

        // Verify Decision Inspector performs zero work when closed and renders localized EN/RU rows when open
        var world = new SyntheticColonyWorld(colonistCount: 6, seed: 8801)
        {
            CookedMeals = 0,
            RawFoodNutrition = 1.0f,
            ActiveMealBills = 0,
        };
        world.PrimeObserverFullCycle();

        var adapter = new SynchronousMainThreadAdapter(
            new ColonyPlannerEngine(budget: PlannerBudgetConfig.CreateDeterministicDefault()),
            world,
            world,
            HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault());
        var controller = new ObserverController(adapter, new PerformanceProfileCoordinator(world), ru);
        Assert.True(controller.SetOperatingMode(AutonomyOperatingMode.Observer, ProfileId.Survival).Succeeded);

        for (int t = 1; t <= 400; t++)
        {
            world.AdvanceSimulationTick();
            adapter.StepAndExecuteOnMainThread(frameId: t, observerPanelOpen: false);
            Assert.False(controller.RefreshInspectorIfOpen(world.GameTick));
        }

        Assert.Equal(0L, controller.TotalInspectorRefreshes);
        Assert.Empty(controller.FormattedDecisions);

        // Opening Observer panel lazily formats localized Russian rows
        controller.SetObserverPanelOpen(true);
        Assert.True(controller.RefreshInspectorIfOpen(world.GameTick));
        Assert.Equal(1L, controller.TotalInspectorRefreshes);
        Assert.NotEmpty(controller.FormattedDecisions);
        Assert.Equal("Выживание", controller.FormattedDecisions[0].ProfileTitle);

        // Switching to English re-renders in English on next allowed refresh tick
        controller.SetLocalization(en);
        Assert.True(controller.RefreshInspectorIfOpen(world.GameTick + 60));
        Assert.Equal("Survival", controller.FormattedDecisions[0].ProfileTitle);
    }

    private static string LocateModLanguagesDirectory([CallerFilePath] string callerFilePath = "")
    {
        string?[] repoRootsToProbe =
        [
            Environment.GetEnvironmentVariable("GITHUB_WORKSPACE"),
            Directory.GetCurrentDirectory(),
            Path.GetDirectoryName(callerFilePath),
            AppContext.BaseDirectory,
        ];

        foreach (string? candidate in repoRootsToProbe)
        {
            string? resolved = TryFindRepoModLanguages(candidate);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        string stagedLanguages = Path.Combine(AppContext.BaseDirectory, "ModLanguages");
        if (HasEnAndRuKeyFiles(stagedLanguages))
        {
            return stagedLanguages;
        }

        throw new DirectoryNotFoundException("Could not locate Colony Autonomy mod Languages directory from repository or test output.");
    }

    private static string? TryFindRepoModLanguages(string? startPath)
    {
        if (string.IsNullOrWhiteSpace(startPath) ||
            startPath.StartsWith("/_/", StringComparison.Ordinal) ||
            startPath.StartsWith("\\_\\", StringComparison.Ordinal))
        {
            return null;
        }

        if (!Directory.Exists(startPath))
        {
            return null;
        }

        DirectoryInfo? dir = new(startPath);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "mods", "ColonyAutonomy.Game", "Languages");
            if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md")) && HasEnAndRuKeyFiles(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static bool HasEnAndRuKeyFiles(string languagesDir)
    {
        return File.Exists(Path.Combine(languagesDir, "English", "Keyed", "ColonyAutonomy_Keys.xml")) &&
               File.Exists(Path.Combine(languagesDir, "Russian", "Keyed", "ColonyAutonomy_Keys.xml"));
    }
}
