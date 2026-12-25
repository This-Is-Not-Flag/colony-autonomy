using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Profiles;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.State;
using ColonyAutonomy.Observer;

namespace ColonyAutonomy.Simulation2D;

/// <summary>
/// High-level standalone playable colony session orchestrating <see cref="ColonySettlement2D"/>,
/// <see cref="ColonyPlannerEngine"/>, <see cref="SynchronousMainThreadAdapter"/>,
/// <see cref="PerformanceProfileCoordinator"/>, <see cref="ObserverController"/>, FPS-independent fixed-step
/// simulation timing, staged atomic JSON save/load with v1-&gt;v2 migration, and bilingual localization.
/// </summary>
public sealed class StandaloneColonySession
{
    public const double BaseTicksPerSecond = SimulationCatalog.BaseTicksPerSecond;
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
    private double _effectiveSpeedRatio = 1.0;
    private bool _isSpeedThrottled;
    private bool _clampNextFrameToSingleTick = true;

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
    public string LastLoadErrorDetail { get; private set; } = string.Empty;
    public bool LastLoadMigratedFromLegacyV1 { get; private set; }
    public double EffectiveSpeedRatio => _effectiveSpeedRatio;
    public bool IsSpeedThrottled => _isSpeedThrottled;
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
            budget: PlannerBudgetConfig.CreateDeterministicDefault(),
            customWeightProvider: new StandaloneValleyWeightProvider());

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
        if (speed == SimulationSpeed.Paused)
        {
            _isSpeedThrottled = false;
            _effectiveSpeedRatio = 0.0;
        }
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

    public ObserverActionResult SetOperatingMode(AutonomyOperatingMode mode) =>
        SetOperatingMode(mode, explicitExperimenterOptIn: false);

    public ObserverActionResult SetOperatingMode(AutonomyOperatingMode mode, bool explicitExperimenterOptIn)
    {
        ProfileId profile = _planner.Policy.PrimaryProfile.IsNone ? ProfileId.Survival : _planner.Policy.PrimaryProfile;
        ObserverActionResult result = _observer.SetOperatingMode(mode, profile, explicitExperimenterOptIn);
        LastStatusLocalizationKey = result.StatusLocalizationKey;
        if (result.Succeeded)
        {
            if (mode == AutonomyOperatingMode.Classic)
            {
                _world.CancelAutonomousJobsForClassicMode();
            }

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
        _world.CancelAutonomousRoutineJobs("emergency_stop");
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
        // Propagate player manual priority override into ColonyPlannerEngine so autonomous strategic
        // mutations do not silently spend materials on competing domains while player override is active.
        DirectiveDomainMask overridden = directive switch
        {
            WorkDirectiveOverride.Auto => DirectiveDomainMask.None,
            WorkDirectiveOverride.GatherMaterials => DirectiveDomainMask.ShelterAndBeds | DirectiveDomainMask.FoodSecurity | DirectiveDomainMask.BasicSafetyAndDefense,
            WorkDirectiveOverride.FarmAndCook => DirectiveDomainMask.ShelterAndBeds | DirectiveDomainMask.BasicSafetyAndDefense,
            WorkDirectiveOverride.BuildStructures => DirectiveDomainMask.BasicSafetyAndDefense | DirectiveDomainMask.OffensiveOperations,
            WorkDirectiveOverride.DefendPerimeter => DirectiveDomainMask.ShelterAndBeds | DirectiveDomainMask.FoodSecurity,
            _ => DirectiveDomainMask.None,
        };
        _observer.SetManualDomainOverride(overridden, expiresAtTick: -1L);
        if (directive != WorkDirectiveOverride.Auto)
        {
            _world.CancelAutonomousRoutineJobs("manual_directive");
        }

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

    public bool CancelBlueprint(int structureId)
    {
        bool ok = _world.TryCancelBlueprint(structureId);
        if (ok)
        {
            LastStatusLocalizationKey = "CA.Demo.Status.BlueprintCancelled";
            if (ActiveInspection.Kind == InspectionTargetKind.Structure && ActiveInspection.EntityId == structureId)
            {
                ClearInspection();
            }
        }

        return ok;
    }

    public void InspectAtWorldTile(float worldTileX, float worldTileY)
    {
        ActiveInspection = _world.HitTest(worldTileX, worldTileY);
    }

    public void InspectEntity(InspectionTargetKind kind, int entityId, float fallbackX, float fallbackY)
    {
        ActiveInspection = new SettlementInspectionTarget(kind, entityId, fallbackX, fallbackY);
    }

    public void ClearInspection() => ActiveInspection = new SettlementInspectionTarget(InspectionTargetKind.None, -1, 0f, 0f);

    public void ResetColony(SettlementPreset preset, int seed, bool startInObserverMode = true)
    {
        _world.InitializeNewColony(preset, seed);
        _adapter.BindNewWorldOrMap(_world.WorldId, _world.MapId);
        ResetGovernanceToCleanDefaults(startInObserverMode);
        Speed = SimulationSpeed.Normal1x;
        _tickAccumulator = 0.0;
        _tpsWindowSeconds = 0.0;
        _tpsWindowTicks = 0;
        _effectiveSpeedRatio = 1.0;
        _isSpeedThrottled = false;
        _clampNextFrameToSingleTick = true;
        ClearInspection();
        LastStatusLocalizationKey = "CA.Demo.Status.TapHint";
    }

    public void NotifyLifecycleResumed()
    {
        _clampNextFrameToSingleTick = true;
        _tickAccumulator = 0.0;
    }

    private void ResetGovernanceToCleanDefaults(bool startInObserverMode)
    {
        ColonyPolicyConfig cleanPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults(ProfileId.Survival) with
        {
            Mode = startInObserverMode ? AutonomyOperatingMode.Observer : AutonomyOperatingMode.Assisted,
            ExplicitExperimenterOptIn = false,
        };
        _adapter.UpdatePolicy(in cleanPolicy);
        ManualOverrideState cleanOverride = ManualOverrideState.None;
        _adapter.SetManualOverride(in cleanOverride);
    }

    /// <summary>Advances the session by an exact integer count of fixed simulation ticks (deterministic headless testing).</summary>
    public void StepExactTicks(int tickCount, bool observerPanelOpen = false)
    {
        if (tickCount <= 0 || Speed == SimulationSpeed.Paused) return;
        _observer.SetObserverPanelOpen(observerPanelOpen);
        int scanSlice = _performance.CurrentSettings.TargetFpsCap <= 30 ? 8 : 16;
        AutonomyOperatingMode mode = _planner.Policy.Mode;
        bool stopped = _planner.ManualOverride.IsEmergencyStopped;

        for (int i = 0; i < tickCount; i++)
        {
            _frameCounter++;
            _world.AdvanceTick(mode, stopped);
            _adapter.StepAndExecuteOnMainThread(_frameCounter, observerPanelOpen, scanSlice);
        }

        if (observerPanelOpen)
        {
            _observer.RefreshInspectorIfOpen(_world.GameTick);
        }
    }

    /// <summary>
    /// Advances the session by one visual frame (<paramref name="deltaSeconds"/>) using an FPS-independent
    /// fixed-step accumulator with bounded per-frame catch-up (<see cref="MaxTicksPerFrame"/>) and honest
    /// throttle reporting when realized speed falls below requested speed.
    /// </summary>
    public int StepFrame(double deltaSeconds, bool observerPanelOpen)
    {
        _frameCounter++;
        double rawDt = Math.Max(0.0005, deltaSeconds);
        double simDt = Math.Min(rawDt, 0.250);
        if (_clampNextFrameToSingleTick)
        {
            _clampNextFrameToSingleTick = false;
            if (rawDt > 0.100)
            {
                simDt = 1.0 / BaseTicksPerSecond;
            }
        }

        _lastFrameMs = rawDt * 1000.0;
        double instantFps = 1.0 / rawDt;
        _rollingFps = (_rollingFps * 0.90) + (instantFps * 0.10);

        if (Speed == SimulationSpeed.Paused)
        {
            _measuredSimTps = 0.0;
            _effectiveSpeedRatio = 0.0;
            _isSpeedThrottled = false;
            _observer.SetObserverPanelOpen(observerPanelOpen);
            if (observerPanelOpen)
            {
                _observer.RefreshInspectorIfOpen(_world.GameTick);
            }

            return 0;
        }

        double speedScale = (double)(byte)Speed;
        _tickAccumulator += simDt * BaseTicksPerSecond * speedScale;
        int ticksToRun = Math.Min(MaxTicksPerFrame, (int)Math.Floor(_tickAccumulator + 1e-9));
        if (ticksToRun > 0)
        {
            _tickAccumulator = Math.Max(0.0, _tickAccumulator - ticksToRun);
        }

        // Bound catch-up backlog to prevent spiral of death AND honestly flag any dropped wall-clock time > 250 ms
        bool hitCatchupCap = rawDt > 0.250;
        if (_tickAccumulator > MaxTicksPerFrame)
        {
            _tickAccumulator = MaxTicksPerFrame;
            hitCatchupCap = true;
        }

        AutonomyOperatingMode mode = _planner.Policy.Mode;
        bool stopped = _planner.ManualOverride.IsEmergencyStopped;
        _observer.SetObserverPanelOpen(observerPanelOpen);

        long simStart = Stopwatch.GetTimestamp();
        double plannerMsTotal = 0.0;
        int scanSlice = _performance.CurrentSettings.TargetFpsCap <= 30 ? 8 : 16;

        for (int i = 0; i < ticksToRun; i++)
        {
            _world.AdvanceTick(mode, stopped);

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

        // Accumulate TRUE wall-clock rawDt so slowdowns > 250ms are honestly reflected in sim_tps & EffectiveSpeedRatio!
        _tpsWindowSeconds += rawDt;
        _tpsWindowTicks += ticksToRun;
        if (_tpsWindowSeconds >= 0.5)
        {
            _measuredSimTps = _tpsWindowTicks / _tpsWindowSeconds;
            double targetTps = BaseTicksPerSecond * speedScale;
            _effectiveSpeedRatio = targetTps > 0.0 ? Math.Clamp(_measuredSimTps / targetTps, 0.0, 1.0) : 1.0;
            _isSpeedThrottled = hitCatchupCap || _effectiveSpeedRatio < 0.85;
            _world.RealizedToTargetTpsRatio = (float)_effectiveSpeedRatio;
            _performance.EvaluateAdaptiveTelemetry(_world.GameTick);
            _tpsWindowSeconds = 0.0;
            _tpsWindowTicks = 0;
        }
        else if (hitCatchupCap)
        {
            _isSpeedThrottled = true;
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
            ColonistCount: _world.LivingColonistCount,
            TargetFpsCap: _performance.CurrentSettings.TargetFpsCap,
            Speed: Speed,
            EffectiveSpeedRatio: _effectiveSpeedRatio,
            IsSpeedThrottled: _isSpeedThrottled);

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

    public bool TryImportSaveJson(string utf8Json, bool recordLoadedChronicleEntry = true)
    {
        LastLoadErrorDetail = string.Empty;
        LastLoadMigratedFromLegacyV1 = false;

        if (string.IsNullOrWhiteSpace(utf8Json))
        {
            LastLoadErrorDetail = "Empty save payload.";
            LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
            return false;
        }

        SettlementSaveDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<SettlementSaveDocument>(utf8Json, SaveSerializerOptions);
        }
        catch (Exception ex)
        {
            LastLoadErrorDetail = $"Invalid JSON: {ex.Message}";
            LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
            return false;
        }

        if (doc is null)
        {
            LastLoadErrorDetail = "Null save document.";
            LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
            return false;
        }

        // Stage-validate adapter JSON payload & WorldId/MapId consistency BEFORE mutating live world state!
        if (!string.IsNullOrWhiteSpace(doc.AdapterStateJson))
        {
            try
            {
                using JsonDocument parsedAdapter = JsonDocument.Parse(doc.AdapterStateJson);
                if (parsedAdapter.RootElement.ValueKind != JsonValueKind.Object ||
                    !parsedAdapter.RootElement.TryGetProperty("envelopeSchemaVersion", out JsonElement verEl) ||
                    verEl.GetInt32() != AdapterPersistentEnvelope.CurrentEnvelopeVersion ||
                    !parsedAdapter.RootElement.TryGetProperty("plannerState", out JsonElement psEl) ||
                    psEl.ValueKind != JsonValueKind.Object)
                {
                    LastLoadErrorDetail = "Corrupted or unsupported AdapterPersistentEnvelope inside save.";
                    LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
                    return false;
                }

                ulong expectedWorldId = doc.WorldId == 0UL ? 88000UL + (ulong)(uint)doc.Seed : doc.WorldId;
                uint expectedMapId = doc.MapId == 0U ? 1U : doc.MapId;
                if (psEl.TryGetProperty("boundWorldId", out JsonElement wEl) && wEl.TryGetProperty("value", out JsonElement wv) && wv.GetUInt64() != expectedWorldId)
                {
                    LastLoadErrorDetail = "AdapterStateJson BoundWorldId does not match SettlementSaveDocument WorldId.";
                    LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
                    return false;
                }

                if (psEl.TryGetProperty("boundMapId", out JsonElement mEl) && mEl.TryGetProperty("value", out JsonElement mv) && mv.GetUInt32() != expectedMapId)
                {
                    LastLoadErrorDetail = "AdapterStateJson BoundMapId does not match SettlementSaveDocument MapId.";
                    LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
                    return false;
                }
            }
            catch (Exception ex)
            {
                LastLoadErrorDetail = $"Invalid AdapterStateJson: {ex.Message}";
                LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
                return false;
            }
        }

        // Snapshot current session (world + adapter) so any restore failure rolls back 100% atomically!
        string rollbackSnapshotJson = ExportSaveJson();
        string rollbackAdapterJson = _adapter.ExportPersistentEnvelopeJson();
        if (!_world.TryValidateAndRestoreSaveDocument(doc, out bool migratedFromV1, out string worldErr))
        {
            LastLoadErrorDetail = worldErr;
            LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
            return false;
        }

        // Verify post-restore invariants cleanly before accepting the loaded world!
        if (!_world.VerifySimulationInvariants(out string invErr))
        {
            RollbackSessionState(rollbackSnapshotJson, rollbackAdapterJson);
            LastLoadErrorDetail = $"Save violates simulation invariants: {invErr}";
            LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
            return false;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(doc.AdapterStateJson))
            {
                _adapter.ImportPersistentEnvelopeJson(doc.AdapterStateJson);
            }
            else
            {
                _adapter.BindNewWorldOrMap(_world.WorldId, _world.MapId);
                ResetGovernanceToCleanDefaults(startInObserverMode: true);
            }
        }
        catch (Exception ex)
        {
            RollbackSessionState(rollbackSnapshotJson, rollbackAdapterJson);
            LastLoadErrorDetail = $"Failed restoring planner state: {ex.Message}";
            LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
            return false;
        }

        LastLoadMigratedFromLegacyV1 = migratedFromV1;
        SetLanguage(doc.LanguageCode);
        Speed = doc.Speed;
        bool wantPaused = doc.Speed == SimulationSpeed.Paused;
        if (_planner.ManualOverride.IsPausedByPlayer != wantPaused)
        {
            _observer.SetPlayerPaused(wantPaused);
        }

        GuideCompleted = doc.GuideCompleted;
        if (Enum.TryParse(doc.PerformanceProfileName, ignoreCase: true, out AndroidPerformanceProfile perfProfile))
        {
            _performance.SelectProfile(perfProfile, _world.GameTick);
        }

        _tickAccumulator = 0.0;
        _tpsWindowSeconds = 0.0;
        _tpsWindowTicks = 0;
        _clampNextFrameToSingleTick = true;
        ClearInspection();
        LastStatusLocalizationKey = migratedFromV1 ? "CA.Demo.Status.MigratedSave" : "CA.Demo.Status.Loaded";
        if (recordLoadedChronicleEntry)
        {
            _world.Chronicle.Record(_world.GameTick, ChroniclePriority.Info, ChronicleEventKind.ColonyLoaded, "CA.Chron.Loaded", cooldownTicks: 0L);
        }

        return true;
    }

    private void RollbackSessionState(string rollbackWorldJson, string rollbackAdapterJson)
    {
        try
        {
            SettlementSaveDocument? rollbackDoc = JsonSerializer.Deserialize<SettlementSaveDocument>(rollbackWorldJson, SaveSerializerOptions);
            if (rollbackDoc is not null)
            {
                _world.TryValidateAndRestoreSaveDocument(rollbackDoc, out _, out _);
            }

            if (!string.IsNullOrWhiteSpace(rollbackAdapterJson))
            {
                _adapter.ImportPersistentEnvelopeJson(rollbackAdapterJson);
            }
        }
        catch
        {
            // Keep failure contained; rollback snapshot came directly from live state
        }
    }

    public void SaveToFile(string filePath, bool isAutosave = false)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = filePath + ".tmp";
        string backupPath = filePath + ".bak";
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(ExportSaveJson());
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
        {
            fs.Write(payload, 0, payload.Length);
            fs.Flush(flushToDisk: true);
        }

        // Preserve prior valid save as .bak before atomic replacement
        if (File.Exists(filePath))
        {
            try
            {
                SaveSlotSummary prior = InspectSaveSlot("prior", filePath);
                if (prior.Exists && !prior.IsCorrupted)
                {
                    File.Copy(filePath, backupPath, overwrite: true);
                }
            }
            catch
            {
                // Backup rotation is best-effort; never block primary atomic save
            }
        }

        File.Move(tempPath, filePath, overwrite: true);
        if (!isAutosave)
        {
            LastStatusLocalizationKey = "CA.Demo.Status.Saved";
            _world.Chronicle.Record(_world.GameTick, ChroniclePriority.Info, ChronicleEventKind.ColonySaved, "CA.Chron.Saved", cooldownTicks: 15L);
        }
    }

    public bool TryLoadFromFile(string filePath) => TryLoadFromFileWithBackupFallback(filePath, out _);

    public bool TryLoadFromFileWithBackupFallback(string filePath, out bool loadedFromBackup)
    {
        loadedFromBackup = false;
        if (File.Exists(filePath))
        {
            try
            {
                string json = File.ReadAllText(filePath);
                if (TryImportSaveJson(json))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                LastStatusLocalizationKey = "CA.Demo.Status.CorruptedSave";
                LastLoadErrorDetail = $"Read failed: {ex.Message}";
            }
        }

        // Fall back to .bak backup if primary file is missing or corrupted (preserving the corrupted file untouched!)
        string backupPath = filePath + ".bak";
        if (File.Exists(backupPath))
        {
            try
            {
                string bakJson = File.ReadAllText(backupPath);
                if (TryImportSaveJson(bakJson))
                {
                    loadedFromBackup = true;
                    return true;
                }
            }
            catch
            {
                // Keep original error detail
            }
        }

        if (!File.Exists(filePath))
        {
            LastStatusLocalizationKey = "CA.Demo.Status.NoSave";
            LastLoadErrorDetail = "Save file does not exist.";
        }

        return false;
    }

    public static SaveSlotSummary InspectSaveSlot(string slotId, string filePath)
    {
        if (!File.Exists(filePath))
        {
            return new SaveSlotSummary(slotId, filePath, Exists: false, IsCorrupted: false, 0, 0, 0, 0, 0f, 0L, string.Empty);
        }

        try
        {
            string json = File.ReadAllText(filePath);
            SettlementSaveDocument? doc = JsonSerializer.Deserialize<SettlementSaveDocument>(json, SaveSerializerOptions);
            if (!ColonySettlement2D.ValidateSaveDocumentMetadata(doc, out string err))
            {
                return new SaveSlotSummary(slotId, filePath, Exists: true, IsCorrupted: true, doc?.SchemaVersion ?? 0, 0, 0, 0, 0f, 0L, err);
            }

            long tickScale = doc!.SchemaVersion == SettlementSaveDocument.LegacySchemaVersionV1
                ? SimulationCatalog.LegacyToCurrentTickScale
                : 1L;
            long scaledTick = checked(doc.GameTick * tickScale);
            int day = (int)(Math.Max(0L, scaledTick) / SimulationCatalog.TicksPerDay) + 1;
            int living = 0;
            for (int i = 0; i < doc.Inhabitants.Count; i++)
            {
                if (doc.Inhabitants[i].IsLiving) living++;
            }

            float usable = doc.CookedMeals + (Math.Max(0f, doc.RawFoodNutrition) * SimulationCatalog.RawFoodNutritionEquivalence);
            float reserveDays = usable / (Math.Max(1, living) * SimulationCatalog.MealsPerColonistPerDay);
            return new SaveSlotSummary(
                slotId, filePath, Exists: true, IsCorrupted: false, doc.SchemaVersion,
                day, living, doc.Inhabitants.Count, reserveDays, doc.SavedUtcUnixSeconds, string.Empty);
        }
        catch (Exception ex)
        {
            return new SaveSlotSummary(slotId, filePath, Exists: true, IsCorrupted: true, 0, 0, 0, 0, 0f, 0L, ex.Message);
        }
    }

    /// <summary>
    /// Calibrates Core's directive weights to First Village's 2-day food urgency threshold without modifying
    /// accepted <c>ColonyAutonomy.Core</c> contracts: when food reserves are safely above 2.0 days with active crops,
    /// shelter deficits lead on Day 1; whenever food dips below 2.0 days, FoodSecurity surges back to full priority.
    /// </summary>
    private sealed class StandaloneValleyWeightProvider : IStrategicDirectiveWeightProvider
    {
        public float GetDomainWeight(
            DirectiveDomain domain,
            in ColonyPolicyConfig policy,
            in ColonyStateSnapshot snapshot)
        {
            float baseWeight = StrategicProfileCatalog.EvaluateBlendedWeight(
                domain,
                in policy,
                snapshot.Capabilities,
                out bool unimplemented,
                out bool missingDlc);
            if (unimplemented || missingDlc)
            {
                return 0.0f;
            }

            if (domain == DirectiveDomain.FoodSecurity)
            {
                long tick = snapshot.Header.GameTick;
                long stale = snapshot.Header.MaxMetricStalenessTicks;
                if (snapshot.Resources.NutritionDaysRemaining.TryGetFresh(tick, stale, out float days, out _) &&
                    snapshot.Resources.CookedMealsAvailable.TryGetFresh(tick, stale, out int meals, out _) &&
                    snapshot.Population.LivingColonists.TryGetFresh(tick, stale, out int pop, out _))
                {
                    if (days >= SimulationCatalog.FoodUrgencyEnterReserveDays &&
                        meals >= Math.Max(4, pop * 2))
                    {
                        return baseWeight * 0.45f;
                    }
                }
            }

            return baseWeight;
        }
    }
}
