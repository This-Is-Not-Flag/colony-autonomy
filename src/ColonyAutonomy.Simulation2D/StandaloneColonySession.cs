using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Observer;

namespace ColonyAutonomy.Simulation2D;

/// <summary>
/// High-level standalone playable colony session orchestrating <see cref="ColonySettlement2D"/>,
/// <see cref="ColonyPlannerEngine"/>, <see cref="SynchronousMainThreadAdapter"/>,
/// <see cref="PerformanceProfileCoordinator"/>, <see cref="ObserverController"/>, bounded speed control,
/// atomic JSON save/load, bilingual localization, and honest standalone prototype telemetry.
/// </summary>
public sealed class StandaloneColonySession
{
    public const double BaseTicksPerSecond = 30.0;
    public const int MaxTicksPerFrame = 6;
    public const string TelemetrySourceTag = "STANDALONE_ANDROID_PROTOTYPE_TELEMETRY_NOT_PORT17";

    private static readonly JsonSerializerOptions SaveSerializerOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ColonySettlement2D _world;
    private readonly ColonyPlannerEngine _planner;
    private readonly SynchronousMainThreadAdapter _adapter;
    private readonly PerformanceProfileCoordinator _performance;
    private readonly ObserverController _observer;
    private readonly StandaloneLocalizationProvider _localization;

    private double _tickAccumulator;
    private long _frameCounter;
    private double _rollingFps = 60.0;
    private double _lastFrameMs = 16.67;
    private double _measuredSimTps;
    private double _lastSimTickMs;
    private double _lastPlannerStepMs;
    private double _tpsWindowSeconds;
    private int _tpsWindowTicks;

    public ColonySettlement2D World => _world;
    public ColonyPlannerEngine Planner => _planner;
    public SynchronousMainThreadAdapter Adapter => _adapter;
    public PerformanceProfileCoordinator Performance => _performance;
    public ObserverController Observer => _observer;
    public StandaloneLocalizationProvider Localization => _localization;

    public SimulationSpeed Speed { get; private set; } = SimulationSpeed.Normal1x;
    public bool IsPaused => Speed == SimulationSpeed.Paused;
    public bool GuideCompleted { get; set; }
    public string LastStatusLocalizationKey { get; private set; } = "CA.Demo.Status.TapHint";
    public SettlementInspectionTarget ActiveInspection { get; private set; } = new(InspectionTargetKind.None, -1, 0f, 0f);
    public ColonyChronicle Chronicle => _world.Chronicle;

    public ColonyCausalSummary CaptureCausalSummary() =>
        ColonyChronicle.BuildCausalSummary(_world, _planner.Policy, _planner.ManualOverride);

    public StandaloneColonySession(
        SettlementPreset preset = SettlementPreset.Starter6,
        int seed = 20261225,
        string initialLanguageCode = StandaloneLocalizationProvider.EnglishCode,
        bool startInObserverMode = true)
    {
        _world = new ColonySettlement2D(preset, seed);
        _localization = new StandaloneLocalizationProvider();
        _localization.SetLanguage(initialLanguageCode);

        // Responsive bounded schedule tuned for real-time 30 Hz standalone mobile gameplay
        var schedule = new PlannerScheduleConfig(
            T0SafetyHeartbeatIntervalTicks: 30,
            T1OperationalIntervalTicks: 90,
            T1StaggerOffsetTicks: 7,
            T2StrategicIntervalTicks: 240,
            T2StaggerOffsetTicks: 23,
            T3AnalyticsIntervalTicks: 900,
            T3StaggerOffsetTicks: 53);

        _planner = new ColonyPlannerEngine(
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());

        _adapter = new SynchronousMainThreadAdapter(
            _planner,
            _world,
            _world,
            HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault());

        _performance = new PerformanceProfileCoordinator(_world);
        _observer = new ObserverController(_adapter, _performance, _localization.CurrentCatalog);

        _adapter.BindNewWorldOrMap(_world.WorldId, _world.MapId);
        if (startInObserverMode)
        {
            _observer.SetOperatingMode(AutonomyOperatingMode.Observer, ProfileId.Survival);
        }
    }

    public void SetSpeed(SimulationSpeed speed)
    {
        Speed = speed;
        _observer.SetPlayerPaused(speed == SimulationSpeed.Paused);
    }

    public void TogglePause() => SetSpeed(IsPaused ? SimulationSpeed.Normal1x : SimulationSpeed.Paused);

    public void SetLanguage(string languageCode)
    {
        _localization.SetLanguage(languageCode);
        _observer.SetLocalization(_localization.CurrentCatalog);
        if (_observer.IsObserverPanelOpen)
        {
            _observer.RefreshInspectorIfOpen(_world.GameTick + 60);
        }
    }

    public void ToggleLanguage() => SetLanguage(_localization.IsRussian ? StandaloneLocalizationProvider.EnglishCode : StandaloneLocalizationProvider.RussianCode);

    public ObserverActionResult SetOperatingMode(AutonomyOperatingMode mode)
    {
        ProfileId profile = _planner.Policy.PrimaryProfile.IsNone ? ProfileId.Survival : _planner.Policy.PrimaryProfile;
        ObserverActionResult result = _observer.SetOperatingMode(mode, profile);
        LastStatusLocalizationKey = result.StatusLocalizationKey;
        if (result.Succeeded)
        {
            _world.Chronicle.Record(_world.GameTick, ChroniclePriority.Action, ChronicleEventKind.ModeChanged, "CA.Chron.ModeChanged", cooldownTicks: 10L);
        }

        return result;
    }

    public ObserverActionResult SelectStrategicGoal(ProfileId profileId)
    {
        ObserverActionResult result = _observer.SelectPrimaryProfile(profileId);
        LastStatusLocalizationKey = result.StatusLocalizationKey;
        if (result.Succeeded)
        {
            string key = profileId == ProfileId.MilitaryPower ? "CA.Chron.GoalMilitary" : "CA.Chron.GoalSurvival";
            _world.Chronicle.Record(_world.GameTick, ChroniclePriority.Milestone, ChronicleEventKind.StrategicGoalChanged, key, cooldownTicks: 10L);
        }

        return result;
    }

    public ObserverActionResult TogglePermission(PermissionCategory category)
    {
        bool currentlyGranted = (_planner.Policy.GrantedPermissions & category) == category;
        ObserverActionResult result = _observer.SetPermission(category, !currentlyGranted);
        LastStatusLocalizationKey = result.StatusLocalizationKey;
        return result;
    }

    public void EngageEmergencyStop()
    {
        _observer.EngageEmergencyStop(_world.GameTick);
        LastStatusLocalizationKey = "CA.Demo.Status.EmergencyStop";
        _world.Chronicle.Record(_world.GameTick, ChroniclePriority.Critical, ChronicleEventKind.ObserverIntervention, "CA.Chron.StopEngaged", cooldownTicks: 10L);
    }

    public void ResumeFromEmergencyStop()
    {
        _observer.ClearEmergencyStopAndResume();
        LastStatusLocalizationKey = "CA.Mode.Observer";
        _world.Chronicle.Record(_world.GameTick, ChroniclePriority.Action, ChronicleEventKind.ObserverIntervention, "CA.Chron.StopResumed", cooldownTicks: 10L);
    }

    public void SelectPerformanceProfile(AndroidPerformanceProfile profile)
    {
        _performance.SelectProfile(profile, _world.GameTick);
        LastStatusLocalizationKey = $"CA.PerfProfile.{profile}";
    }

    public void SetWorkDirective(WorkDirectiveOverride directive)
    {
        _world.ManualWorkDirective = directive;
        LastStatusLocalizationKey = $"CA.Demo.Directive.{directive}";
        _world.Chronicle.Record(
            _world.GameTick,
            ChroniclePriority.Action,
            ChronicleEventKind.ObserverIntervention,
            directive == WorkDirectiveOverride.Auto ? "CA.Chron.OverrideCleared" : "CA.Chron.OverrideSet",
            cooldownTicks: 10L);
    }

    public void TriggerFireHazard()
    {
        FireHazard2D fire = _world.TriggerFireHazard();
        _adapter.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, fire.Id, 0.95f, _world.GameTick);
        LastStatusLocalizationKey = "CA.Demo.Status.FireTriggered";
    }

    public void TriggerPerimeterRaid()
    {
        _world.TriggerPerimeterRaid();
        _adapter.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, (int)(_world.GameTick & 0xFFFF), 0.95f, _world.GameTick);
        if (_world.CountBleedingColonists() > 0)
        {
            _adapter.EnqueueCriticalEvent(CriticalEventKind.LifeThreateningInjury, 1000, 0.92f, _world.GameTick);
        }

        LastStatusLocalizationKey = "CA.Demo.Status.RaidTriggered";
    }

    public bool PlaceManualBlueprint(StructureKind kind)
    {
        bool ok = _world.TryPlaceManualBlueprint(kind, out string key);
        LastStatusLocalizationKey = key;
        return ok;
    }

    public void InspectAtWorldTile(float worldTileX, float worldTileY)
    {
        ActiveInspection = _world.HitTest(worldTileX, worldTileY);
    }

    public void ClearInspection() => ActiveInspection = new SettlementInspectionTarget(InspectionTargetKind.None, -1, 0f, 0f);

    public void ResetColony(SettlementPreset preset, int seed)
    {
        _world.InitializeNewColony(preset, seed);
        _adapter.BindNewWorldOrMap(_world.WorldId, _world.MapId);
        _tickAccumulator = 0.0;
        ClearInspection();
        LastStatusLocalizationKey = "CA.Demo.Status.TapHint";
    }

    /// <summary>
    /// Advances the session by one visual frame (<paramref name="deltaSeconds"/>), clamping simulation work
    /// strictly to <see cref="MaxTicksPerFrame"/> so slow devices never enter a spiral of death.
    /// </summary>
    public int StepFrame(double deltaSeconds, bool observerPanelOpen)
    {
        _frameCounter++;
        double clampedDt = Math.Clamp(deltaSeconds, 0.001, 0.100);
        _lastFrameMs = clampedDt * 1000.0;
        double instantFps = 1.0 / clampedDt;
        _rollingFps = (_rollingFps * 0.90) + (instantFps * 0.10);

        if (Speed == SimulationSpeed.Paused)
        {
            _measuredSimTps = 0.0;
            _observer.SetObserverPanelOpen(observerPanelOpen);
            if (observerPanelOpen)
            {
                _observer.RefreshInspectorIfOpen(_world.GameTick);
            }

            return 0;
        }

        double speedScale = (double)(byte)Speed;
        _tickAccumulator += clampedDt * BaseTicksPerSecond * speedScale;
        int ticksToRun = Math.Min(MaxTicksPerFrame, (int)_tickAccumulator);
        if (ticksToRun > 0)
        {
            _tickAccumulator -= ticksToRun;
            if (_tickAccumulator > MaxTicksPerFrame)
            {
                _tickAccumulator = 0.0;
            }
        }

        bool autonomyActive = _planner.Policy.Mode == AutonomyOperatingMode.Observer &&
                              !_planner.ManualOverride.IsEmergencyStopped;

        _observer.SetObserverPanelOpen(observerPanelOpen);

        long simStart = Stopwatch.GetTimestamp();
        double plannerMsTotal = 0.0;
        int scanSlice = _performance.CurrentSettings.TargetFpsCap <= 30 ? 8 : 16;

        for (int i = 0; i < ticksToRun; i++)
        {
            _world.AdvanceTick(autonomyActive);

            long planStart = Stopwatch.GetTimestamp();
            _adapter.StepAndExecuteOnMainThread(
                frameId: _frameCounter,
                observerPanelOpen: observerPanelOpen,
                maxEntitiesToScan: scanSlice);
            long planEnd = Stopwatch.GetTimestamp();
            plannerMsTotal += ((planEnd - planStart) * 1000.0) / Stopwatch.Frequency;
        }

        long simEnd = Stopwatch.GetTimestamp();
        if (ticksToRun > 0)
        {
            _lastSimTickMs = (((simEnd - simStart) * 1000.0) / Stopwatch.Frequency) / ticksToRun;
            _lastPlannerStepMs = plannerMsTotal / ticksToRun;
        }

        _tpsWindowSeconds += clampedDt;
        _tpsWindowTicks += ticksToRun;
        if (_tpsWindowSeconds >= 0.5)
        {
            _measuredSimTps = _tpsWindowTicks / _tpsWindowSeconds;
            double targetTps = BaseTicksPerSecond * speedScale;
            _world.RealizedToTargetTpsRatio = targetTps > 0.0
                ? (float)Math.Clamp(_measuredSimTps / targetTps, 0.0, 1.0)
                : 1.0f;
            _performance.EvaluateAdaptiveTelemetry(_world.GameTick);
            _tpsWindowSeconds = 0.0;
            _tpsWindowTicks = 0;
        }

        if (observerPanelOpen)
        {
            _observer.RefreshInspectorIfOpen(_world.GameTick);
        }

        return ticksToRun;
    }

    public StandaloneTelemetrySample CaptureTelemetrySample() =>
        new(
            SourceClassification: TelemetrySourceTag,
            MeasuredFps: _rollingFps,
            LastFrameMs: _lastFrameMs,
            MeasuredSimTps: _measuredSimTps,
            LastSimTickMs: _lastSimTickMs,
            LastPlannerStepMs: _lastPlannerStepMs,
            GameTick: _world.GameTick,
            ColonistCount: _world.ColonistCount,
            TargetFpsCap: _performance.CurrentSettings.TargetFpsCap,
            Speed: Speed);

    public string ExportSaveJson()
    {
        var doc = new SettlementSaveDocument
        {
            SchemaVersion = SettlementSaveDocument.CurrentSchemaVersion,
            Speed = Speed,
            LanguageCode = _localization.CurrentLanguageCode,
            PerformanceProfileName = _performance.SelectedProfile.ToString(),
            AdapterStateJson = _adapter.ExportPersistentEnvelopeJson(),
            GuideCompleted = GuideCompleted,
        };
        _world.PopulateSaveDocument(doc);
        return JsonSerializer.Serialize(doc, SaveSerializerOptions);
    }

    public bool TryImportSaveJson(string utf8Json)
    {
        if (string.IsNullOrWhiteSpace(utf8Json))
        {
            return false;
        }

        SettlementSaveDocument? doc = JsonSerializer.Deserialize<SettlementSaveDocument>(utf8Json, SaveSerializerOptions);
        if (doc is null || doc.SchemaVersion != SettlementSaveDocument.CurrentSchemaVersion)
        {
            return false;
        }

        _world.RestoreFromSaveDocument(doc);
        if (!string.IsNullOrWhiteSpace(doc.AdapterStateJson))
        {
            _adapter.ImportPersistentEnvelopeJson(doc.AdapterStateJson);
        }

        SetLanguage(doc.LanguageCode);
        SetSpeed(doc.Speed);
        GuideCompleted = doc.GuideCompleted;
        if (Enum.TryParse(doc.PerformanceProfileName, ignoreCase: true, out AndroidPerformanceProfile perfProfile))
        {
            _performance.SelectProfile(perfProfile, _world.GameTick);
        }

        _tickAccumulator = 0.0;
        ClearInspection();
        LastStatusLocalizationKey = "CA.Demo.Status.Loaded";
        _world.Chronicle.Record(_world.GameTick, ChroniclePriority.Info, ChronicleEventKind.ColonyLoaded, "CA.Chron.Loaded", cooldownTicks: 0L);
        return true;
    }

    public void SaveToFile(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, ExportSaveJson());
        File.Move(tempPath, filePath, overwrite: true);
        LastStatusLocalizationKey = "CA.Demo.Status.Saved";
        _world.Chronicle.Record(_world.GameTick, ChroniclePriority.Info, ChronicleEventKind.ColonySaved, "CA.Chron.Saved", cooldownTicks: 15L);
    }

    public bool TryLoadFromFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            LastStatusLocalizationKey = "CA.Demo.Status.NoSave";
            return false;
        }

        string json = File.ReadAllText(filePath);
        return TryImportSaveJson(json);
    }
}
