using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Observer;
using ColonyAutonomy.Simulation2D;

namespace ColonyAutonomy.AndroidDemo;

[Activity(
    Label = "Colony Autonomy 2D",
    MainLauncher = true,
    Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : Activity, Choreographer.IFrameCallback
{
    private const string LogTag = "ColonyAutonomy2D";
    private const string ManualSaveFileName = "slot_1.json";
    private const string AutoSaveFileName = "autosave.json";

    private enum ActiveSheet : byte
    {
        None = 0,
        Goals = 1,
        Chronicle = 2,
        Overview = 3,
        Settings = 4,
    }

    // Warm cohesive illustrated miniature settlement UI palette (no neon / rainbow debug buttons)
    private static readonly Color SurfaceDark = Color.Argb(232, 24, 29, 25);
    private static readonly Color SurfaceCard = Color.Argb(242, 29, 35, 30);
    private static readonly Color SurfaceControl = Color.Rgb(44, 53, 46);
    private static readonly Color SurfaceControlMuted = Color.Rgb(36, 43, 38);
    private static readonly Color BorderSubtle = Color.Rgb(72, 84, 74);
    private static readonly Color AccentGold = Color.Rgb(212, 162, 89);
    private static readonly Color AccentMoss = Color.Rgb(76, 128, 92);
    private static readonly Color AccentCrisis = Color.Rgb(184, 72, 62);
    private static readonly Color TextPrimary = Color.Rgb(242, 238, 226);
    private static readonly Color TextSecondary = Color.Rgb(188, 194, 180);
    private static readonly Color TextAccentWarm = Color.Rgb(240, 206, 134);

    private StandaloneColonySession _session = null!;
    private ColonyCanvasView _canvasView = null!;
    private FrameLayout _root = null!;

    // Minimal contextual top status bar
    private LinearLayout _topHud = null!;
    private TextView _calendarAndGoalText = null!;
    private TextView _coreResourcesText = null!;
    private TextView _causalBannerText = null!;
    private TextView _devTelemetryStrip = null!;

    // Bottom navigation & speed bar (all >= 48dp touch targets)
    private LinearLayout _bottomBar = null!;
    private Button _btnPause = null!;
    private Button _btn1x = null!;
    private Button _btn2x = null!;
    private Button _btn4x = null!;
    private Button _btnTabGoals = null!;
    private Button _btnTabChronicle = null!;
    private Button _btnTabOverview = null!;
    private Button _btnTabSettings = null!;

    // Sheets (only one open at a time, responsive side-sheet in landscape & bottom-sheet in portrait)
    private ActiveSheet _activeSheet = ActiveSheet.None;
    private ScrollView _goalsSheet = null!;
    private ScrollView _chronicleSheet = null!;
    private ScrollView _overviewSheet = null!;
    private ScrollView _settingsSheet = null!;

    // Dynamic sheet sub-views
    private LinearLayout _chronicleListContainer = null!;
    private int _renderedChronicleCount = -1;
    private int _renderedChronicleLastId = -1;
    private string _renderedChronicleLang = string.Empty;

    private TextView _overviewQ1 = null!;
    private TextView _overviewQ2 = null!;
    private TextView _overviewQ3 = null!;
    private TextView _overviewQ4 = null!;
    private Button _btnOverviewReleaseOverride = null!;

    private Button _btnGoalSurvival = null!;
    private Button _btnGoalMilitary = null!;
    private Button _btnModeObserver = null!;
    private Button _btnModeAssisted = null!;
    private Button _btnModeClassic = null!;
    private Button _btnDirAuto = null!;
    private Button _btnDirGather = null!;
    private Button _btnDirFarm = null!;
    private Button _btnDirBuild = null!;
    private Button _btnDirDefend = null!;
    private Button _btnEmergencyStop = null!;

    // Developer diagnostics section (tucked cleanly inside Settings!)
    private bool _devDiagnosticsExpanded;
    private bool _showDevTelemetryStrip;
    private LinearLayout _devDiagnosticsBox = null!;
    private Button _btnToggleDevBox = null!;
    private Button _btnToggleDevHud = null!;
    private Button _btnToggleDevGrid = null!;
    private TextView _devTelemetryDetailText = null!;
    private TextView _devLedgerText = null!;

    // Tap-to-Inspect contextual panel
    private LinearLayout _inspectCard = null!;
    private TextView _inspectTitle = null!;
    private TextView _inspectSubtitle = null!;
    private LinearLayout _inspectMetersBox = null!;
    private LinearLayout _inspectOrderRow = null!;
    private Button _btnOrderAuto = null!;
    private Button _btnOrderGather = null!;
    private Button _btnOrderBuild = null!;
    private Button _btnOrderRest = null!;

    // Skippable 3-step first-run onboarding guide
    private LinearLayout _guideCard = null!;
    private TextView _guideTitle = null!;
    private TextView _guideBody = null!;
    private Button _btnGuideNext = null!;
    private Button _btnGuideSkip = null!;
    private int _guideStepIndex;

    private readonly List<Action> _localizedRefreshCallbacks = [];

    private bool _frameLoopActive;
    private long _lastFrameNanos;
    private long _lastRenderNanos;
    private long _lastHudRefreshMillis;
    private long _lastTelemetryLogMillis;

    private string SaveDirectory => System.IO.Path.Combine(FilesDir?.AbsolutePath ?? "/data/local/tmp", "saves");
    private string ManualSavePath => System.IO.Path.Combine(SaveDirectory, ManualSaveFileName);
    private string AutoSavePath => System.IO.Path.Combine(SaveDirectory, AutoSaveFileName);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        SettlementPreset initialPreset = ParsePresetExtra(Intent?.GetStringExtra("preset"));
        string initialLang = Intent?.GetStringExtra("lang") ?? StandaloneLocalizationProvider.EnglishCode;
        bool skipGuide = string.Equals(Intent?.GetStringExtra("skip_guide"), "true", StringComparison.OrdinalIgnoreCase);

        _session = new StandaloneColonySession(
            preset: initialPreset,
            seed: 20261225,
            initialLanguageCode: initialLang,
            startInObserverMode: true);

        if (string.IsNullOrEmpty(Intent?.GetStringExtra("preset")) &&
            string.IsNullOrEmpty(Intent?.GetStringExtra("action")) &&
            File.Exists(AutoSavePath))
        {
            try
            {
                _session.TryLoadFromFile(AutoSavePath);
            }
            catch (Exception ex)
            {
                Log.Warn(LogTag, $"Skipped unreadable autosave: {ex.Message}");
            }
        }

        if (skipGuide)
        {
            _session.GuideCompleted = true;
        }

        BuildUserInterface();
        ApplyOptionalStartupIntentAction();
        RefreshAllLocalizedText();
        RefreshGuideCard();
        RefreshHud(force: true);

        Log.Info(LogTag, $"Started ColonyAutonomy2D v0.2 preset={_session.World.Preset} pop={_session.World.ColonistCount} lang={_session.Localization.CurrentLanguageCode}");
    }

    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        UpdateResponsiveSheetLayout();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (!_frameLoopActive)
        {
            _frameLoopActive = true;
            _lastFrameNanos = 0L;
            _lastRenderNanos = 0L;
            Choreographer.Instance?.PostFrameCallback(this);
        }
    }

    protected override void OnPause()
    {
        base.OnPause();
        _frameLoopActive = false;
        Choreographer.Instance?.RemoveFrameCallback(this);
        try
        {
            _session.SaveToFile(AutoSavePath);
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Autosave failed: {ex.Message}");
        }
    }

    public void DoFrame(long frameTimeNanos)
    {
        if (!_frameLoopActive) return;

        if (_lastFrameNanos == 0L)
        {
            _lastFrameNanos = frameTimeNanos;
            _lastRenderNanos = frameTimeNanos;
        }

        int fpsCap = Math.Clamp(_session.Performance.CurrentSettings.TargetFpsCap, 30, 120);
        long minFrameIntervalNanos = fpsCap <= 30 ? 31_000_000L : 14_000_000L;
        if ((frameTimeNanos - _lastRenderNanos) >= minFrameIntervalNanos)
        {
            double dtSeconds = (frameTimeNanos - _lastFrameNanos) / 1_000_000_000.0;
            _lastFrameNanos = frameTimeNanos;
            _lastRenderNanos = frameTimeNanos;

            bool ledgerOpen = _activeSheet == ActiveSheet.Settings && _devDiagnosticsExpanded;
            _session.StepFrame(dtSeconds, ledgerOpen);
            _canvasView.Invalidate();

            long nowMs = SystemClock.UptimeMillis();
            if ((nowMs - _lastHudRefreshMillis) >= 240L)
            {
                _lastHudRefreshMillis = nowMs;
                RefreshHud(force: false);
            }

            if ((nowMs - _lastTelemetryLogMillis) >= 5_000L)
            {
                _lastTelemetryLogMillis = nowMs;
                StandaloneTelemetrySample t = _session.CaptureTelemetrySample();
                Log.Info(
                    LogTag,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"TELEMETRY tag={t.SourceClassification} pop={t.ColonistCount} tick={t.GameTick} fps={t.MeasuredFps:F1} frame_ms={t.LastFrameMs:F2} sim_tps={t.MeasuredSimTps:F1} sim_tick_ms={t.LastSimTickMs:F3} planner_ms={t.LastPlannerStepMs:F3} meals={_session.World.CookedMeals} wood={_session.World.WoodStockpile} stone={_session.World.StoneStockpile} beds={_session.World.CountEnclosedBeds()} built={_session.World.TotalStructuresBuilt} fires_out={_session.World.TotalFiresExtinguished} raiders_repelled={_session.World.TotalRaidersRepelled} chronicle={_session.Chronicle.Entries.Count}"));
            }
        }

        Choreographer.Instance?.PostFrameCallback(this);
    }

    private void BuildUserInterface()
    {
        _root = new FrameLayout(this)
        {
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        _root.SetBackgroundColor(Color.Rgb(34, 44, 34));

        // 1. Primary fullscreen illustrated 2D settlement canvas
        _canvasView = new ColonyCanvasView(this, _session)
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        _canvasView.WorldTileTapped += (wx, wy) =>
        {
            _session.InspectAtWorldTile(wx, wy);
            if (_session.ActiveInspection.Kind != InspectionTargetKind.None)
            {
                CloseAllSheets();
            }

            RefreshInspectionCard();
        };
        _root.AddView(_canvasView);

        // 2. Minimal contextual top HUD (Day/Time, Goal, Core Resources, Causal Intent — NO debug FPS clutter!)
        _topHud = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top),
        };
        _topHud.SetBackgroundColor(SurfaceDark);
        _topHud.SetPadding(Dp(12), Dp(34), Dp(12), Dp(8));

        var topLine = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _calendarAndGoalText = new TextView(this)
        {
            TextSize = 13.0f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
        };
        _calendarAndGoalText.SetTextColor(TextAccentWarm);
        _calendarAndGoalText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _calendarAndGoalText.SetPadding(0, 0, Dp(8), 0);
        _calendarAndGoalText.Click += (_, _) => OpenSheet(ActiveSheet.Goals);
        topLine.AddView(_calendarAndGoalText);

        _coreResourcesText = new TextView(this)
        {
            TextSize = 12.5f,
            Gravity = GravityFlags.End,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f),
        };
        _coreResourcesText.SetTextColor(TextPrimary);
        _coreResourcesText.Click += (_, _) => OpenSheet(ActiveSheet.Overview);
        topLine.AddView(_coreResourcesText);
        _topHud.AddView(topLine);

        // Causal Legibility Pill: answers "What is the colony doing & Why right now?"
        _causalBannerText = new TextView(this)
        {
            TextSize = 12.0f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        var bannerLp = (LinearLayout.LayoutParams)_causalBannerText.LayoutParameters;
        bannerLp.TopMargin = Dp(5);
        _causalBannerText.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        _causalBannerText.SetTextColor(TextPrimary);
        _causalBannerText.Background = MakeRoundedBackground(SurfaceControl, BorderSubtle, 10);
        _causalBannerText.Click += (_, _) => OpenSheet(ActiveSheet.Overview);
        _topHud.AddView(_causalBannerText);

        // Developer-only telemetry strip (HIDDEN by default; enabled only in Settings -> Developer Mode!)
        _devTelemetryStrip = new TextView(this)
        {
            TextSize = 10.5f,
            Visibility = ViewStates.Gone,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _devTelemetryStrip.SetTextColor(Color.Rgb(166, 214, 224));
        _devTelemetryStrip.SetPadding(Dp(4), Dp(3), Dp(4), 0);
        _topHud.AddView(_devTelemetryStrip);

        _root.AddView(_topHud);

        // 3. Clean context-aware Bottom Navigation + Speed Bar (all >= 48dp touch targets!)
        _bottomBar = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom),
        };
        _bottomBar.SetBackgroundColor(SurfaceDark);
        _bottomBar.SetPadding(Dp(10), Dp(6), Dp(10), Dp(24));

        var navRow = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _btnPause = MakeBarButton(navRow, () => { _session.SetSpeed(SimulationSpeed.Paused); RefreshHud(true); }, 0.72f);
        _btn1x = MakeBarButton(navRow, () => { _session.SetSpeed(SimulationSpeed.Normal1x); RefreshHud(true); }, 0.68f);
        _btn2x = MakeBarButton(navRow, () => { _session.SetSpeed(SimulationSpeed.Fast2x); RefreshHud(true); }, 0.68f);
        _btn4x = MakeBarButton(navRow, () => { _session.SetSpeed(SimulationSpeed.Ultra4x); RefreshHud(true); }, 0.68f);
        _btnTabGoals = MakeBarButton(navRow, () => ToggleSheet(ActiveSheet.Goals), 1.10f);
        _btnTabChronicle = MakeBarButton(navRow, () => ToggleSheet(ActiveSheet.Chronicle), 1.25f);
        _btnTabOverview = MakeBarButton(navRow, () => ToggleSheet(ActiveSheet.Overview), 1.10f);
        _btnTabSettings = MakeBarButton(navRow, () => ToggleSheet(ActiveSheet.Settings), 1.05f);
        _bottomBar.AddView(navRow);
        _root.AddView(_bottomBar);

        // 4. Four cohesive sheets (Goals, Chronicle, Overview, Settings/Developer)
        _goalsSheet = BuildGoalsSheet();
        _chronicleSheet = BuildChronicleSheet();
        _overviewSheet = BuildOverviewSheet();
        _settingsSheet = BuildSettingsSheet();
        _root.AddView(_goalsSheet);
        _root.AddView(_chronicleSheet);
        _root.AddView(_overviewSheet);
        _root.AddView(_settingsSheet);

        // 5. Contextual Tap-to-Inspect card
        _inspectCard = BuildInspectionCard();
        _root.AddView(_inspectCard);

        // 6. Skippable 3-step first-run onboarding guide card
        _guideCard = BuildOnboardingGuideCard();
        _root.AddView(_guideCard);

        UpdateResponsiveSheetLayout();
        SetContentView(_root);
    }

    private ScrollView BuildGoalsSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Nav.Goals"));

        // Operational strategic goals ONLY (never show 24 placeholders as playable!)
        panel.AddView(MakeSectionLabel("CA.Demo.Section.Goal"));
        var goalRow = MakeHorizontalRow();
        _btnGoalSurvival = MakeActionChip("CA.Profile.CA_G01.Title", SurfaceControl, () =>
        {
            _session.SelectStrategicGoal(ProfileId.Survival);
            RefreshHud(true);
        }, weight: 1f);
        _btnGoalMilitary = MakeActionChip("CA.Profile.CA_G06.Title", SurfaceControl, () =>
        {
            _session.SelectStrategicGoal(ProfileId.MilitaryPower);
            RefreshHud(true);
        }, weight: 1f);
        goalRow.AddView(_btnGoalSurvival);
        goalRow.AddView(_btnGoalMilitary);
        panel.AddView(goalRow);

        var goalDesc = new TextView(this) { TextSize = 11.5f };
        goalDesc.SetTextColor(TextSecondary);
        goalDesc.SetPadding(0, Dp(4), 0, Dp(8));
        _localizedRefreshCallbacks.Add(() =>
        {
            bool isMil = _session.Planner.Policy.PrimaryProfile == ProfileId.MilitaryPower;
            goalDesc.Text = _session.Localization.T(isMil ? "CA.Demo.Goal.MilitaryDesc" : "CA.Demo.Goal.SurvivalDesc");
        });
        panel.AddView(goalDesc);

        // Autonomy Mode
        panel.AddView(MakeSectionLabel("CA.Demo.Section.Mode"));
        var modeRow = MakeHorizontalRow();
        _btnModeObserver = MakeActionChip("CA.Mode.Observer", SurfaceControl, () => { _session.SetOperatingMode(AutonomyOperatingMode.Observer); RefreshHud(true); }, 1f);
        _btnModeAssisted = MakeActionChip("CA.Mode.Assisted", SurfaceControl, () => { _session.SetOperatingMode(AutonomyOperatingMode.Assisted); RefreshHud(true); }, 1f);
        _btnModeClassic = MakeActionChip("CA.Mode.Classic", SurfaceControl, () => { _session.SetOperatingMode(AutonomyOperatingMode.Classic); RefreshHud(true); }, 1f);
        modeRow.AddView(_btnModeObserver);
        modeRow.AddView(_btnModeAssisted);
        modeRow.AddView(_btnModeClassic);
        panel.AddView(modeRow);

        // Work Priority Override + Release to Auto
        panel.AddView(MakeSectionLabel("CA.Demo.Section.Directive"));
        AddScrollableChips(
            panel,
            _btnDirAuto = MakeActionChip("CA.Demo.Directive.Auto", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.Auto); RefreshHud(true); }),
            _btnDirGather = MakeActionChip("CA.Demo.Directive.GatherMaterials", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.GatherMaterials); RefreshHud(true); }),
            _btnDirFarm = MakeActionChip("CA.Demo.Directive.FarmAndCook", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.FarmAndCook); RefreshHud(true); }),
            _btnDirBuild = MakeActionChip("CA.Demo.Directive.BuildStructures", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.BuildStructures); RefreshHud(true); }),
            _btnDirDefend = MakeActionChip("CA.Demo.Directive.DefendPerimeter", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.DefendPerimeter); RefreshHud(true); }));

        // Meaningful Interventions & Crisis Tests
        panel.AddView(MakeSectionLabel("CA.Demo.Section.Interventions"));
        AddScrollableChips(
            panel,
            MakeActionChip("CA.Demo.Btn.QueueCabin", SurfaceControl, () => { _session.PlaceManualBlueprint(StructureKind.ShelterCabin); RefreshHud(true); }),
            MakeActionChip("CA.Demo.Btn.QueueTower", SurfaceControl, () => { _session.PlaceManualBlueprint(StructureKind.Watchtower); RefreshHud(true); }),
            MakeActionChip("CA.Demo.Btn.QueueCrop", SurfaceControl, () => { _session.PlaceManualBlueprint(StructureKind.CropPlot); RefreshHud(true); }),
            MakeActionChip("CA.Demo.Btn.Fire", Color.Rgb(142, 68, 42), () => { _session.TriggerFireHazard(); CloseAllSheets(); _canvasView.FocusOnWorldTile(_session.World.Fires[0].TileX + 0.5f, _session.World.Fires[0].TileY + 0.5f); RefreshHud(true); }),
            MakeActionChip("CA.Demo.Btn.Raid", Color.Rgb(138, 52, 52), () => { _session.TriggerPerimeterRaid(); CloseAllSheets(); if (_session.World.Raiders.Count > 0) _canvasView.FocusOnWorldTile(_session.World.Raiders[0].X, _session.World.Raiders[0].Y); RefreshHud(true); }));

        // Emergency Stop / Resume (48dp full-width clear control)
        _btnEmergencyStop = MakeActionChip("CA.Demo.Btn.Stop", AccentCrisis, () =>
        {
            if (_session.Planner.ManualOverride.IsEmergencyStopped) _session.ResumeFromEmergencyStop();
            else _session.EngageEmergencyStop();
            RefreshHud(true);
        });
        var stopLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(48));
        stopLp.TopMargin = Dp(8);
        _btnEmergencyStop.LayoutParameters = stopLp;
        panel.AddView(_btnEmergencyStop);

        scroll.AddView(panel);
        return scroll;
    }

    private ScrollView BuildChronicleSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Nav.Chronicle"));

        var hint = new TextView(this) { TextSize = 11.5f };
        hint.SetTextColor(TextSecondary);
        hint.SetPadding(0, 0, 0, Dp(8));
        _localizedRefreshCallbacks.Add(() => hint.Text = _session.Localization.T("CA.Demo.Chronicle.TapHint"));
        panel.AddView(hint);

        _chronicleListContainer = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        panel.AddView(_chronicleListContainer);

        scroll.AddView(panel);
        return scroll;
    }

    private ScrollView BuildOverviewSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Nav.Overview"));

        _overviewQ1 = AddCausalQuestionBlock(panel, "CA.Demo.Overview.Q1");
        _overviewQ2 = AddCausalQuestionBlock(panel, "CA.Demo.Overview.Q2");
        _overviewQ3 = AddCausalQuestionBlock(panel, "CA.Demo.Overview.Q3");
        _overviewQ4 = AddCausalQuestionBlock(panel, "CA.Demo.Overview.Q4");

        _btnOverviewReleaseOverride = MakeActionChip("CA.Demo.Overview.ReleaseOverride", AccentMoss, () =>
        {
            if (_session.Planner.ManualOverride.IsEmergencyStopped) _session.ResumeFromEmergencyStop();
            if (_session.World.ManualWorkDirective != WorkDirectiveOverride.Auto) _session.SetWorkDirective(WorkDirectiveOverride.Auto);
            RefreshHud(true);
        });
        var relLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(48));
        relLp.TopMargin = Dp(8);
        _btnOverviewReleaseOverride.LayoutParameters = relLp;
        _btnOverviewReleaseOverride.Visibility = ViewStates.Gone;
        panel.AddView(_btnOverviewReleaseOverride);

        scroll.AddView(panel);
        return scroll;
    }

    private ScrollView BuildSettingsSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Nav.Settings"));

        // Language
        panel.AddView(MakeSectionLabel("CA.Demo.Settings.Language"));
        var langRow = MakeHorizontalRow();
        var btnEn = MakeLiteralButton("English", SurfaceControl, () => { _session.SetLanguage("en"); RefreshAllLocalizedText(); RefreshHud(true); _canvasView.Invalidate(); }, 1f);
        var btnRu = MakeLiteralButton("Русский", SurfaceControl, () => { _session.SetLanguage("ru"); RefreshAllLocalizedText(); RefreshHud(true); _canvasView.Invalidate(); }, 1f);
        langRow.AddView(btnEn);
        langRow.AddView(btnRu);
        panel.AddView(langRow);

        // Save / Load / Center / Guide
        panel.AddView(MakeSectionLabel("CA.Demo.Settings.SaveLoad"));
        var saveRow = MakeHorizontalRow();
        saveRow.AddView(MakeActionChip("CA.Demo.Btn.Save", SurfaceControl, () => { _session.SaveToFile(ManualSavePath); RefreshHud(true); }, 1f));
        saveRow.AddView(MakeActionChip("CA.Demo.Btn.Load", SurfaceControl, () => { _session.TryLoadFromFile(ManualSavePath); RefreshAllLocalizedText(); RefreshHud(true); _canvasView.CenterOnSettlement(); }, 1f));
        saveRow.AddView(MakeActionChip("CA.Demo.Btn.Center", SurfaceControl, () => { _canvasView.CenterOnSettlement(); CloseAllSheets(); }, 1f));
        panel.AddView(saveRow);

        var guideRow = MakeHorizontalRow();
        guideRow.AddView(MakeActionChip("CA.Demo.Settings.ReplayGuide", SurfaceControl, () =>
        {
            CloseAllSheets();
            _guideStepIndex = 0;
            _session.GuideCompleted = false;
            RefreshGuideCard();
        }, 1f));
        panel.AddView(guideRow);

        // Collapsible Developer & Performance Diagnostics (keeps normal gameplay clean!)
        _btnToggleDevBox = MakeActionChip("CA.Demo.Settings.DevMode", SurfaceControlMuted, () =>
        {
            _devDiagnosticsExpanded = !_devDiagnosticsExpanded;
            _devDiagnosticsBox.Visibility = _devDiagnosticsExpanded ? ViewStates.Visible : ViewStates.Gone;
            _session.Observer.SetObserverPanelOpen(_devDiagnosticsExpanded);
            if (_devDiagnosticsExpanded)
            {
                _session.Observer.RefreshInspectorIfOpen(_session.World.GameTick + 60);
            }

            RefreshHud(true);
        });
        var devLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(48));
        devLp.TopMargin = Dp(10);
        _btnToggleDevBox.LayoutParameters = devLp;
        panel.AddView(_btnToggleDevBox);

        _devDiagnosticsBox = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
        };
        _devDiagnosticsBox.SetPadding(Dp(6), Dp(6), Dp(6), Dp(4));

        var devToggles = MakeHorizontalRow();
        _btnToggleDevHud = MakeActionChip("CA.Demo.Settings.DevShowHud", SurfaceControl, () =>
        {
            _showDevTelemetryStrip = !_showDevTelemetryStrip;
            _devTelemetryStrip.Visibility = _showDevTelemetryStrip ? ViewStates.Visible : ViewStates.Gone;
            RefreshHud(true);
        }, 1f);
        _btnToggleDevGrid = MakeActionChip("CA.Demo.Settings.DevShowGrid", SurfaceControl, () =>
        {
            _canvasView.ShowTileGridOverlay = !_canvasView.ShowTileGridOverlay;
            _canvasView.Invalidate();
            RefreshHud(true);
        }, 1f);
        devToggles.AddView(_btnToggleDevHud);
        devToggles.AddView(_btnToggleDevGrid);
        _devDiagnosticsBox.AddView(devToggles);

        _devDiagnosticsBox.AddView(MakeSectionLabel("CA.Demo.Section.Perf"));
        AddScrollableChips(
            _devDiagnosticsBox,
            MakeActionChip("CA.PerfProfile.Economy", SurfaceControl, () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Economy); RefreshHud(true); }),
            MakeActionChip("CA.PerfProfile.Balanced", SurfaceControl, () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Balanced); RefreshHud(true); }),
            MakeActionChip("CA.PerfProfile.SimulationPriority", SurfaceControl, () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.SimulationPriority); RefreshHud(true); }),
            MakeActionChip("CA.PerfProfile.Adaptive", SurfaceControl, () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Adaptive); RefreshHud(true); }));

        AddScrollableChips(
            _devDiagnosticsBox,
            MakeActionChip("CA.Demo.Preset.Starter6", SurfaceControl, () => ResetPreset(SettlementPreset.Starter6)),
            MakeActionChip("CA.Demo.Preset.Town15", SurfaceControl, () => ResetPreset(SettlementPreset.Town15)),
            MakeActionChip("CA.Demo.Preset.Large30", SurfaceControl, () => ResetPreset(SettlementPreset.Large30)),
            MakeActionChip("CA.Demo.Preset.Stress50", SurfaceControl, () => ResetPreset(SettlementPreset.Stress50)));

        _devTelemetryDetailText = new TextView(this) { TextSize = 11.0f };
        _devTelemetryDetailText.SetTextColor(Color.Rgb(168, 214, 224));
        _devTelemetryDetailText.SetPadding(0, Dp(6), 0, Dp(6));
        _devDiagnosticsBox.AddView(_devTelemetryDetailText);

        _devDiagnosticsBox.AddView(MakeSectionLabel("CA.Demo.Settings.DevOpenLedger"));
        _devLedgerText = new TextView(this) { TextSize = 11.0f };
        _devLedgerText.SetTextColor(TextSecondary);
        _devDiagnosticsBox.AddView(_devLedgerText);

        panel.AddView(_devDiagnosticsBox);
        scroll.AddView(panel);
        return scroll;
    }

    private LinearLayout BuildInspectionCard()
    {
        var card = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
        };
        card.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        card.Background = MakeRoundedBackground(SurfaceCard, AccentGold, 14);

        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _inspectTitle = new TextView(this)
        {
            TextSize = 15.0f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f),
        };
        _inspectTitle.SetTextColor(TextAccentWarm);
        _inspectTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        header.AddView(_inspectTitle);

        header.AddView(MakeActionChip("CA.Demo.Btn.Close", SurfaceControl, () =>
        {
            _session.ClearInspection();
            _inspectCard.Visibility = ViewStates.Gone;
            _canvasView.Invalidate();
        }));
        card.AddView(header);

        _inspectSubtitle = new TextView(this) { TextSize = 12.5f };
        _inspectSubtitle.SetTextColor(TextPrimary);
        _inspectSubtitle.SetPadding(0, Dp(4), 0, Dp(6));
        card.AddView(_inspectSubtitle);

        _inspectMetersBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.AddView(_inspectMetersBox);

        var orderScroll = new HorizontalScrollView(this)
        {
            HorizontalScrollBarEnabled = false,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _inspectOrderRow = MakeHorizontalRow();
        _btnOrderAuto = MakeActionChip("CA.Demo.Order.Autonomous", SurfaceControl, () => ApplyInhabitantOrder(InhabitantManualOrder.Autonomous));
        _btnOrderGather = MakeActionChip("CA.Demo.Order.FocusGather", SurfaceControl, () => ApplyInhabitantOrder(InhabitantManualOrder.FocusGather));
        _btnOrderBuild = MakeActionChip("CA.Demo.Order.FocusBuild", SurfaceControl, () => ApplyInhabitantOrder(InhabitantManualOrder.FocusBuild));
        _btnOrderRest = MakeActionChip("CA.Demo.Order.RestAndHeal", SurfaceControl, () => ApplyInhabitantOrder(InhabitantManualOrder.RestAndHeal));
        _inspectOrderRow.AddView(_btnOrderAuto);
        _inspectOrderRow.AddView(_btnOrderGather);
        _inspectOrderRow.AddView(_btnOrderBuild);
        _inspectOrderRow.AddView(_btnOrderRest);
        orderScroll.AddView(_inspectOrderRow);
        card.AddView(orderScroll);

        return card;
    }

    private LinearLayout BuildOnboardingGuideCard()
    {
        var card = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
        };
        card.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        card.Background = MakeRoundedBackground(SurfaceCard, AccentGold, 14);

        _guideTitle = new TextView(this) { TextSize = 15.0f };
        _guideTitle.SetTextColor(TextAccentWarm);
        _guideTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        card.AddView(_guideTitle);

        _guideBody = new TextView(this) { TextSize = 13.0f };
        _guideBody.SetTextColor(TextPrimary);
        _guideBody.SetPadding(0, Dp(6), 0, Dp(12));
        card.AddView(_guideBody);

        var btnRow = MakeHorizontalRow();
        _btnGuideSkip = MakeActionChip("CA.Demo.Guide.Skip", SurfaceControl, () =>
        {
            _session.GuideCompleted = true;
            RefreshGuideCard();
        }, 1f);
        _btnGuideNext = MakeActionChip("CA.Demo.Guide.Next", AccentMoss, () =>
        {
            _guideStepIndex++;
            if (_guideStepIndex >= 3)
            {
                _session.GuideCompleted = true;
            }

            RefreshGuideCard();
        }, 1.3f);
        btnRow.AddView(_btnGuideSkip);
        btnRow.AddView(_btnGuideNext);
        card.AddView(btnRow);

        return card;
    }

    private void UpdateResponsiveSheetLayout()
    {
        int w = Resources?.DisplayMetrics?.WidthPixels ?? 1080;
        int h = Resources?.DisplayMetrics?.HeightPixels ?? 2400;
        bool landscape = w > h;
        int sheetWidth = landscape ? Dp(380) : ViewGroup.LayoutParams.MatchParent;
        GravityFlags gravity = landscape ? (GravityFlags.End | GravityFlags.Bottom) : GravityFlags.Bottom;
        int topMargin = landscape ? Dp(106) : Dp(126);
        int bottomMargin = Dp(84);

        foreach (View v in new View[] { _goalsSheet, _chronicleSheet, _overviewSheet, _settingsSheet, _inspectCard, _guideCard })
        {
            var lp = new FrameLayout.LayoutParams(sheetWidth, ViewGroup.LayoutParams.WrapContent, gravity);
            lp.SetMargins(Dp(10), topMargin, Dp(10), bottomMargin);
            v.LayoutParameters = lp;
        }
    }

    private void ToggleSheet(ActiveSheet sheet)
    {
        if (_activeSheet == sheet)
        {
            CloseAllSheets();
        }
        else
        {
            OpenSheet(sheet);
        }
    }

    private void OpenSheet(ActiveSheet sheet)
    {
        _activeSheet = sheet;
        _session.ClearInspection();
        _inspectCard.Visibility = ViewStates.Gone;

        _goalsSheet.Visibility = sheet == ActiveSheet.Goals ? ViewStates.Visible : ViewStates.Gone;
        _chronicleSheet.Visibility = sheet == ActiveSheet.Chronicle ? ViewStates.Visible : ViewStates.Gone;
        _overviewSheet.Visibility = sheet == ActiveSheet.Overview ? ViewStates.Visible : ViewStates.Gone;
        _settingsSheet.Visibility = sheet == ActiveSheet.Settings ? ViewStates.Visible : ViewStates.Gone;

        bool ledgerOpen = sheet == ActiveSheet.Settings && _devDiagnosticsExpanded;
        _session.Observer.SetObserverPanelOpen(ledgerOpen);
        if (ledgerOpen)
        {
            _session.Observer.RefreshInspectorIfOpen(_session.World.GameTick + 60);
        }

        RefreshHud(force: true);
    }

    private void CloseAllSheets()
    {
        _activeSheet = ActiveSheet.None;
        _goalsSheet.Visibility = ViewStates.Gone;
        _chronicleSheet.Visibility = ViewStates.Gone;
        _overviewSheet.Visibility = ViewStates.Gone;
        _settingsSheet.Visibility = ViewStates.Gone;
        _session.Observer.SetObserverPanelOpen(false);
        RefreshHud(force: true);
    }

    private void ApplyInhabitantOrder(InhabitantManualOrder order)
    {
        if (_session.ActiveInspection.Kind == InspectionTargetKind.Inhabitant)
        {
            _session.World.TrySetInhabitantManualOrder(_session.ActiveInspection.EntityId, order);
            _session.Chronicle.Record(
                _session.World.GameTick,
                ChroniclePriority.Action,
                ChronicleEventKind.ObserverIntervention,
                order == InhabitantManualOrder.Autonomous ? "CA.Chron.OverrideCleared" : "CA.Chron.OverrideSet",
                focusKind: InspectionTargetKind.Inhabitant,
                focusEntityId: _session.ActiveInspection.EntityId,
                focusX: _session.ActiveInspection.WorldX,
                focusY: _session.ActiveInspection.WorldY,
                cooldownTicks: 10L);
            RefreshInspectionCard();
            RefreshHud(force: true);
        }
    }

    private void ResetPreset(SettlementPreset preset)
    {
        _session.ResetColony(preset, 20261225 + (int)preset);
        _canvasView.CenterOnSettlement();
        CloseAllSheets();
        RefreshHud(force: true);
    }

    private void RefreshGuideCard()
    {
        if (_session.GuideCompleted)
        {
            _guideCard.Visibility = ViewStates.Gone;
            return;
        }

        StandaloneLocalizationProvider loc = _session.Localization;
        int step = Math.Clamp(_guideStepIndex, 0, 2);
        _guideTitle.Text = loc.T($"CA.Demo.Guide.Step{step + 1}Title");
        _guideBody.Text = loc.T($"CA.Demo.Guide.Step{step + 1}Body");
        _btnGuideNext.Text = loc.T(step == 2 ? "CA.Demo.Guide.Done" : "CA.Demo.Guide.Next");
        _btnGuideSkip.Text = loc.T("CA.Demo.Guide.Skip");
        _guideCard.Visibility = ViewStates.Visible;
    }

    private void RefreshAllLocalizedText()
    {
        StandaloneLocalizationProvider loc = _session.Localization;
        _btnPause.Text = "||";
        _btn1x.Text = loc.T("CA.Demo.Btn.Play1x");
        _btn2x.Text = loc.T("CA.Demo.Btn.Play2x");
        _btn4x.Text = loc.T("CA.Demo.Btn.Play4x");
        _btnTabGoals.Text = loc.T("CA.Demo.Nav.Goals");
        _btnTabChronicle.Text = loc.T("CA.Demo.Nav.Chronicle");
        _btnTabOverview.Text = loc.T("CA.Demo.Nav.Overview");
        _btnTabSettings.Text = loc.T("CA.Demo.Nav.Settings");

        for (int i = 0; i < _localizedRefreshCallbacks.Count; i++)
        {
            _localizedRefreshCallbacks[i]();
        }

        RefreshGuideCard();
    }

    private void RefreshHud(bool force)
    {
        ColonySettlement2D w = _session.World;
        StandaloneLocalizationProvider loc = _session.Localization;
        ColonyCausalSummary causal = _session.CaptureCausalSummary();

        // 1. Minimal contextual top bar: Day · Phase · Active Goal + core settlement needs
        (int day, _, DayTimePhase phase, _) = ColonyChronicle.ComputeCalendar(w.GameTick);
        string goalTitle = loc.T(causal.ActiveGoalTitleKey);
        _calendarAndGoalText.Text = $"{loc.T("CA.Demo.Hud.Day")} {day} · {loc.T($"CA.Demo.Phase.{phase}")} · {goalTitle}";

        int beds = w.CountEnclosedBeds();
        int pop = w.LivingColonistCount;
        _coreResourcesText.Text =
            $"{loc.T("CA.Demo.Hud.Pop")} {pop} · {loc.T("CA.Demo.Hud.Meals")} {w.CookedMeals} · " +
            $"{loc.T("CA.Demo.Hud.Mats")} {w.TotalBuildingMaterials} · {loc.T("CA.Demo.Hud.Beds")} {beds}/{pop}";

        // 2. Causal Intent Pill (What the colony is trying to do + Why right now + Progress/Blocker)
        string tryText = loc.T(causal.TryingToDoKey);
        string whyText = FormatTemplate(loc.T(causal.WhyNowKey), causal.WhyParamA, causal.WhyParamB);
        string stateText = FormatTemplate(loc.T(causal.StatusOrBlockerKey), causal.ProgressPercent, 0);
        _causalBannerText.Text = $"{tryText}  —  {whyText}  ·  {stateText}";

        Color bannerBg = causal.IsCrisis ? Color.Argb(225, 118, 42, 38)
            : (causal.IsBlocked ? Color.Argb(225, 112, 78, 34) : SurfaceControl);
        Color bannerStroke = causal.IsCrisis ? AccentCrisis
            : (causal.IsBlocked || causal.HasManualOverride ? AccentGold : BorderSubtle);
        _causalBannerText.Background = MakeRoundedBackground(bannerBg, bannerStroke, 10);

        // 3. Optional Developer Telemetry strip (only when toggled ON in Settings!)
        if (_showDevTelemetryStrip)
        {
            StandaloneTelemetrySample t = _session.CaptureTelemetrySample();
            _devTelemetryStrip.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"[{t.SourceClassification}]  {t.MeasuredFps:F0} FPS ({t.LastFrameMs:F0} ms) · {t.MeasuredSimTps:F0} TPS · Tick {t.LastSimTickMs:F2} ms · Planner {t.LastPlannerStepMs:F2} ms");
        }

        // 4. Bottom speed & navigation active highlights
        StyleButton(_btnPause, _session.Speed == SimulationSpeed.Paused ? AccentGold : SurfaceControlMuted, _session.Speed == SimulationSpeed.Paused);
        StyleButton(_btn1x, _session.Speed == SimulationSpeed.Normal1x ? AccentMoss : SurfaceControlMuted, _session.Speed == SimulationSpeed.Normal1x);
        StyleButton(_btn2x, _session.Speed == SimulationSpeed.Fast2x ? AccentMoss : SurfaceControlMuted, _session.Speed == SimulationSpeed.Fast2x);
        StyleButton(_btn4x, _session.Speed == SimulationSpeed.Ultra4x ? AccentMoss : SurfaceControlMuted, _session.Speed == SimulationSpeed.Ultra4x);

        StyleButton(_btnTabGoals, _activeSheet == ActiveSheet.Goals ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.Goals);
        StyleButton(_btnTabChronicle, _activeSheet == ActiveSheet.Chronicle ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.Chronicle);
        StyleButton(_btnTabOverview, _activeSheet == ActiveSheet.Overview ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.Overview);
        StyleButton(_btnTabSettings, _activeSheet == ActiveSheet.Settings ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.Settings);

        // 5. Refresh whichever contextual sheet or inspect card is currently open
        if (_activeSheet == ActiveSheet.Goals || force)
        {
            RefreshGoalsSheetState();
        }

        if (_activeSheet == ActiveSheet.Chronicle)
        {
            RefreshChronicleSheet();
        }
        else if (_activeSheet == ActiveSheet.Overview)
        {
            RefreshOverviewSheet(in causal);
        }
        else if (_activeSheet == ActiveSheet.Settings)
        {
            RefreshSettingsSheet();
        }
        else if (_inspectCard.Visibility == ViewStates.Visible || force)
        {
            RefreshInspectionCard();
        }
    }

    private void RefreshGoalsSheetState()
    {
        bool isMil = _session.Planner.Policy.PrimaryProfile == ProfileId.MilitaryPower;
        StyleButton(_btnGoalSurvival, !isMil ? AccentMoss : SurfaceControl, !isMil);
        StyleButton(_btnGoalMilitary, isMil ? AccentGold : SurfaceControl, isMil);

        AutonomyOperatingMode m = _session.Planner.Policy.Mode;
        StyleButton(_btnModeObserver, m == AutonomyOperatingMode.Observer ? AccentMoss : SurfaceControl, m == AutonomyOperatingMode.Observer);
        StyleButton(_btnModeAssisted, m == AutonomyOperatingMode.Assisted ? AccentGold : SurfaceControl, m == AutonomyOperatingMode.Assisted);
        StyleButton(_btnModeClassic, m == AutonomyOperatingMode.Classic ? BorderSubtle : SurfaceControl, m == AutonomyOperatingMode.Classic);

        WorkDirectiveOverride d = _session.World.ManualWorkDirective;
        StyleButton(_btnDirAuto, d == WorkDirectiveOverride.Auto ? AccentMoss : SurfaceControl, d == WorkDirectiveOverride.Auto);
        StyleButton(_btnDirGather, d == WorkDirectiveOverride.GatherMaterials ? AccentGold : SurfaceControl, d == WorkDirectiveOverride.GatherMaterials);
        StyleButton(_btnDirFarm, d == WorkDirectiveOverride.FarmAndCook ? AccentGold : SurfaceControl, d == WorkDirectiveOverride.FarmAndCook);
        StyleButton(_btnDirBuild, d == WorkDirectiveOverride.BuildStructures ? AccentGold : SurfaceControl, d == WorkDirectiveOverride.BuildStructures);
        StyleButton(_btnDirDefend, d == WorkDirectiveOverride.DefendPerimeter ? AccentGold : SurfaceControl, d == WorkDirectiveOverride.DefendPerimeter);

        bool stopped = _session.Planner.ManualOverride.IsEmergencyStopped;
        _btnEmergencyStop.Text = _session.Localization.T(stopped ? "CA.Demo.Btn.Resume" : "CA.Demo.Btn.Stop");
        StyleButton(_btnEmergencyStop, stopped ? AccentMoss : AccentCrisis, true);
    }

    private void RefreshChronicleSheet()
    {
        IReadOnlyList<ChronicleEntry> entries = _session.Chronicle.Entries;
        int lastId = entries.Count > 0 ? entries[entries.Count - 1].Id : -1;
        string lang = _session.Localization.CurrentLanguageCode;
        if (_renderedChronicleCount == entries.Count &&
            _renderedChronicleLastId == lastId &&
            string.Equals(_renderedChronicleLang, lang, StringComparison.Ordinal))
        {
            return;
        }

        _renderedChronicleCount = entries.Count;
        _renderedChronicleLastId = lastId;
        _renderedChronicleLang = lang;
        _chronicleListContainer.RemoveAllViews();

        if (entries.Count == 0)
        {
            var empty = new TextView(this) { Text = _session.Localization.T("CA.Demo.Chronicle.Empty"), TextSize = 12.5f };
            empty.SetTextColor(TextSecondary);
            _chronicleListContainer.AddView(empty);
            return;
        }

        // Most recent first, up to 24 tappable focus rows (>= 48dp height each!)
        int shown = 0;
        for (int i = entries.Count - 1; i >= 0 && shown < 24; i--, shown++)
        {
            ChronicleEntry entry = entries[i];
            Color accent = entry.Priority switch
            {
                ChroniclePriority.Critical => AccentCrisis,
                ChroniclePriority.Milestone => AccentGold,
                ChroniclePriority.Action => AccentMoss,
                _ => BorderSubtle,
            };

            var row = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
            };
            row.SetMinimumHeight(Dp(48));
            row.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
            row.Background = MakeRoundedBackground(SurfaceControlMuted, accent, 10);
            var rlp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            rlp.BottomMargin = Dp(6);
            row.LayoutParameters = rlp;

            var timeTv = new TextView(this)
            {
                Text = ColonyChronicle.FormatTimestamp(entry.GameTick, _session.Localization),
                TextSize = 10.5f,
            };
            timeTv.SetTextColor(accent == BorderSubtle ? TextSecondary : accent);
            timeTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            row.AddView(timeTv);

            var bodyTv = new TextView(this)
            {
                Text = ColonyChronicle.FormatEntryText(entry, _session.Localization),
                TextSize = 12.5f,
            };
            bodyTv.SetTextColor(TextPrimary);
            row.AddView(bodyTv);

            // Tap any chronicle item to smoothly pan & focus the camera right onto the entity/tile!
            row.Click += (_, _) =>
            {
                CloseAllSheets();
                _canvasView.FocusOnWorldTile(entry.FocusX, entry.FocusY, zoomInSlightly: true);
                if (entry.FocusKind != InspectionTargetKind.None)
                {
                    _session.InspectAtWorldTile(entry.FocusX, entry.FocusY);
                    RefreshInspectionCard();
                }
            };

            _chronicleListContainer.AddView(row);
        }
    }

    private void RefreshOverviewSheet(in ColonyCausalSummary causal)
    {
        StandaloneLocalizationProvider loc = _session.Localization;
        _overviewQ1.Text = $"{loc.T(causal.ActiveGoalTitleKey)}  →  {loc.T(causal.TryingToDoKey)}";
        _overviewQ2.Text = FormatTemplate(loc.T(causal.WhyNowKey), causal.WhyParamA, causal.WhyParamB);
        _overviewQ3.Text = loc.T("CA.Demo.Overview.WorkersFmt")
            .Replace("{0}", causal.WorkersBuilding.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{1}", causal.WorkersGathering.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{2}", causal.WorkersFarming.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{3}", causal.WorkersCooking.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{4}", causal.WorkersEmergency.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{5}", causal.WorkersResting.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        _overviewQ4.Text = FormatTemplate(loc.T(causal.StatusOrBlockerKey), causal.ProgressPercent, 0);

        bool canRelease = causal.HasManualOverride || _session.Planner.ManualOverride.IsEmergencyStopped;
        _btnOverviewReleaseOverride.Visibility = canRelease ? ViewStates.Visible : ViewStates.Gone;
    }

    private void RefreshSettingsSheet()
    {
        StyleButton(_btnToggleDevHud, _showDevTelemetryStrip ? AccentMoss : SurfaceControl, _showDevTelemetryStrip);
        StyleButton(_btnToggleDevGrid, _canvasView.ShowTileGridOverlay ? AccentMoss : SurfaceControl, _canvasView.ShowTileGridOverlay);

        if (!_devDiagnosticsExpanded) return;

        StandaloneTelemetrySample t = _session.CaptureTelemetrySample();
        _devTelemetryDetailText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"[{t.SourceClassification}]\n" +
            $"FPS: {t.MeasuredFps:F1} (cap {t.TargetFpsCap}) · Frame: {t.LastFrameMs:F1} ms · Sim TPS: {t.MeasuredSimTps:F1}\n" +
            $"Tick: {t.LastSimTickMs:F2} ms · Planner: {t.LastPlannerStepMs:F2} ms · Pop: {t.ColonistCount} · Nonce: {_session.Adapter.CurrentSessionNonce}");

        var sb = new StringBuilder();
        IReadOnlyList<FormattedDecisionRow> rows = _session.Observer.FormattedDecisions;
        int showCount = Math.Min(10, rows.Count);
        for (int i = 0; i < showCount; i++)
        {
            FormattedDecisionRow r = rows[i];
            sb.Append('#').Append(r.SequenceId)
              .Append(" [t=").Append(r.GameTick).Append("] ")
              .Append(r.ProfileTitle).Append(" → ")
              .Append(r.CommandTitle).Append(" (")
              .Append(r.OutcomeTitle).Append(", ")
              .Append(r.UtilityScore.ToString("F2", CultureInfo.InvariantCulture))
              .AppendLine(")");
        }

        _devLedgerText.Text = showCount == 0 ? "—" : sb.ToString().TrimEnd();
    }

    private void RefreshInspectionCard()
    {
        if (_activeSheet != ActiveSheet.None)
        {
            _inspectCard.Visibility = ViewStates.Gone;
            return;
        }

        SettlementInspectionTarget target = _session.ActiveInspection;
        if (target.Kind == InspectionTargetKind.None)
        {
            _inspectCard.Visibility = ViewStates.Gone;
            return;
        }

        ColonySettlement2D w = _session.World;
        StandaloneLocalizationProvider loc = _session.Localization;
        _inspectMetersBox.RemoveAllViews();

        switch (target.Kind)
        {
            case InspectionTargetKind.Inhabitant:
                Inhabitant2D? p = w.FindInhabitantById(target.EntityId);
                if (p is null)
                {
                    _inspectCard.Visibility = ViewStates.Gone;
                    return;
                }

                _inspectTitle.Text = $"{p.GetLocalizedName(loc.CurrentLanguageCode)}  ·  {loc.T($"CA.Demo.Activity.{p.Activity}")}";
                string bleeding = p.IsBleedingCritically ? $"  [{loc.T("CA.Demo.Inspect.Bleeding")}]" : string.Empty;
                _inspectSubtitle.Text =
                    $"{loc.T("CA.Demo.Inspect.Cargo")}: {loc.T($"CA.Demo.Cargo.{p.CarriedCargo}")}" +
                    (p.CarriedAmount > 0 ? $" ({p.CarriedAmount})" : string.Empty) + bleeding;

                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Health"), p.Health, p.IsBleedingCritically ? AccentCrisis : AccentMoss);
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Hunger"), p.Hunger, p.Hunger < 0.35f ? AccentGold : AccentMoss);
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Mood"), p.Mood, Color.Rgb(112, 152, 168));

                StyleButton(_btnOrderAuto, p.ManualOrder == InhabitantManualOrder.Autonomous ? AccentMoss : SurfaceControl, p.ManualOrder == InhabitantManualOrder.Autonomous);
                StyleButton(_btnOrderGather, p.ManualOrder == InhabitantManualOrder.FocusGather ? AccentGold : SurfaceControl, p.ManualOrder == InhabitantManualOrder.FocusGather);
                StyleButton(_btnOrderBuild, p.ManualOrder == InhabitantManualOrder.FocusBuild ? AccentGold : SurfaceControl, p.ManualOrder == InhabitantManualOrder.FocusBuild);
                StyleButton(_btnOrderRest, p.ManualOrder == InhabitantManualOrder.RestAndHeal ? AccentGold : SurfaceControl, p.ManualOrder == InhabitantManualOrder.RestAndHeal);

                _inspectOrderRow.Visibility = ViewStates.Visible;
                _inspectCard.Visibility = ViewStates.Visible;
                break;

            case InspectionTargetKind.Structure:
                Structure2D? s = w.FindStructureById(target.EntityId);
                if (s is null) { _inspectCard.Visibility = ViewStates.Gone; return; }
                string sName = loc.T($"CA.Demo.Structure.{s.Kind}");
                _inspectTitle.Text = s.IsBlueprint ? $"{sName} ({loc.T("CA.Demo.Structure.Blueprint")})" : sName;
                float val = s.IsBlueprint ? s.BuildProgress : (s.Kind == StructureKind.CropPlot ? s.GrowthProgress : s.Integrity);
                _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Progress")}: {(int)(val * 100f)}%";
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Progress"), val, s.IsBlueprint ? AccentGold : AccentMoss);
                _inspectOrderRow.Visibility = ViewStates.Gone;
                _inspectCard.Visibility = ViewStates.Visible;
                break;

            case InspectionTargetKind.ResourceNode:
                ResourceNode2D? n = w.FindResourceNodeById(target.EntityId);
                if (n is null) { _inspectCard.Visibility = ViewStates.Gone; return; }
                _inspectTitle.Text = loc.T($"CA.Demo.Resource.{n.Kind}");
                _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Yield")}: {n.RemainingYield}/{n.MaxYield}";
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Yield"), n.MaxYield > 0 ? (float)n.RemainingYield / n.MaxYield : 0f, AccentMoss);
                _inspectOrderRow.Visibility = ViewStates.Gone;
                _inspectCard.Visibility = ViewStates.Visible;
                break;

            case InspectionTargetKind.FireHazard:
                FireHazard2D? f = w.FindFireById(target.EntityId);
                if (f is null) { _inspectCard.Visibility = ViewStates.Gone; return; }
                _inspectTitle.Text = loc.T("CA.Demo.Entity.FireHazard");
                _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Intensity")}: {(int)(Math.Clamp(f.Intensity, 0f, 1f) * 100f)}%";
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Intensity"), Math.Clamp(f.Intensity, 0f, 1f), AccentCrisis);
                _inspectOrderRow.Visibility = ViewStates.Gone;
                _inspectCard.Visibility = ViewStates.Visible;
                break;

            case InspectionTargetKind.Raider:
                Raider2D? r = w.FindRaiderById(target.EntityId);
                if (r is null) { _inspectCard.Visibility = ViewStates.Gone; return; }
                _inspectTitle.Text = loc.T("CA.Demo.Entity.Raider");
                _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Health")}: {(int)(r.Health * 100f)}%";
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Health"), r.Health, AccentCrisis);
                _inspectOrderRow.Visibility = ViewStates.Gone;
                _inspectCard.Visibility = ViewStates.Visible;
                break;
        }
    }

    private void AddNeedBar(LinearLayout parent, string label, float fraction, Color fillColor)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var rlp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        rlp.BottomMargin = Dp(5);
        row.LayoutParameters = rlp;
        row.SetGravity(GravityFlags.CenterVertical);

        var lbl = new TextView(this)
        {
            Text = $"{label} {(int)MathF.Round(Math.Clamp(fraction, 0f, 1f) * 100f)}%",
            TextSize = 11.5f,
            LayoutParameters = new LinearLayout.LayoutParams(Dp(108), ViewGroup.LayoutParams.WrapContent),
        };
        lbl.SetTextColor(TextSecondary);
        row.AddView(lbl);

        var track = new FrameLayout(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(0, Dp(8), 1.0f),
        };
        track.Background = MakeRoundedBackground(SurfaceControlMuted, BorderSubtle, 4);

        var barFill = new View(this);
        var flp = new FrameLayout.LayoutParams(Math.Max(Dp(4), (int)(Dp(170) * Math.Clamp(fraction, 0f, 1f))), ViewGroup.LayoutParams.MatchParent);
        barFill.LayoutParameters = flp;
        barFill.Background = MakeRoundedBackground(fillColor, fillColor, 4);
        track.AddView(barFill);

        row.AddView(track);
        parent.AddView(row);
    }

    private void ApplyOptionalStartupIntentAction()
    {
        string? action = Intent?.GetStringExtra("action");
        if (!string.IsNullOrWhiteSpace(action))
        {
            if (string.Equals(action, "fire", StringComparison.OrdinalIgnoreCase)) _session.TriggerFireHazard();
            else if (string.Equals(action, "raid", StringComparison.OrdinalIgnoreCase)) _session.TriggerPerimeterRaid();
            else if (string.Equals(action, "military", StringComparison.OrdinalIgnoreCase)) _session.SelectStrategicGoal(ProfileId.MilitaryPower);
            else if (string.Equals(action, "load", StringComparison.OrdinalIgnoreCase)) _session.TryLoadFromFile(ManualSavePath);
            else if (string.Equals(action, "speed4x", StringComparison.OrdinalIgnoreCase)) _session.SetSpeed(SimulationSpeed.Ultra4x);
        }

        string? open = Intent?.GetStringExtra("open");
        if (!string.IsNullOrWhiteSpace(open))
        {
            if (string.Equals(open, "goals", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.Goals);
            else if (string.Equals(open, "chronicle", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.Chronicle);
            else if (string.Equals(open, "overview", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.Overview);
            else if (string.Equals(open, "settings", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.Settings);
            else if (string.Equals(open, "dev", StringComparison.OrdinalIgnoreCase))
            {
                _devDiagnosticsExpanded = true;
                _devDiagnosticsBox.Visibility = ViewStates.Visible;
                OpenSheet(ActiveSheet.Settings);
            }
        }
    }

    private static SettlementPreset ParsePresetExtra(string? raw) =>
        Enum.TryParse(raw, ignoreCase: true, out SettlementPreset parsed) ? parsed : SettlementPreset.Starter6;

    private static string FormatTemplate(string template, int a, int b) =>
        template
            .Replace("{0}", a.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{1}", b.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private ScrollView CreateSheetScrollContainer() => new(this) { Visibility = ViewStates.Gone };

    private LinearLayout CreateSheetInnerCard()
    {
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(14), Dp(12), Dp(14), Dp(14));
        panel.Background = MakeRoundedBackground(SurfaceCard, BorderSubtle, 14);
        return panel;
    }

    private LinearLayout MakeSheetHeader(string titleKey)
    {
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        var title = new TextView(this)
        {
            TextSize = 15.5f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f),
        };
        title.SetTextColor(TextAccentWarm);
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _localizedRefreshCallbacks.Add(() => title.Text = _session.Localization.T(titleKey));
        header.AddView(title);
        header.AddView(MakeActionChip("CA.Demo.Btn.Close", SurfaceControl, CloseAllSheets));
        return header;
    }

    private TextView AddCausalQuestionBlock(LinearLayout parent, string questionKey)
    {
        parent.AddView(MakeSectionLabel(questionKey));
        var answer = new TextView(this) { TextSize = 13.0f };
        answer.SetTextColor(TextPrimary);
        answer.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        answer.Background = MakeRoundedBackground(SurfaceControlMuted, BorderSubtle, 10);
        parent.AddView(answer);
        return answer;
    }

    private TextView MakeSectionLabel(string localizationKey)
    {
        var tv = new TextView(this) { TextSize = 11.5f };
        tv.SetTextColor(TextSecondary);
        tv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        tv.SetPadding(0, Dp(10), 0, Dp(4));
        _localizedRefreshCallbacks.Add(() => tv.Text = _session.Localization.T(localizationKey));
        return tv;
    }

    private LinearLayout MakeHorizontalRow() =>
        new(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };

    private void AddScrollableChips(LinearLayout parent, params View[] chips)
    {
        var scroll = new HorizontalScrollView(this)
        {
            HorizontalScrollBarEnabled = false,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        var row = MakeHorizontalRow();
        for (int i = 0; i < chips.Length; i++)
        {
            row.AddView(chips[i]);
        }

        scroll.AddView(row);
        parent.AddView(scroll);
    }

    private Button MakeBarButton(LinearLayout parent, Action onClick, float weight)
    {
        var btn = new Button(this) { TextSize = 11.5f };
        btn.SetAllCaps(false);
        btn.SetMinWidth(Dp(34));
        btn.SetMinimumWidth(Dp(34));
        btn.SetMinHeight(Dp(48));
        btn.SetMinimumHeight(Dp(48));
        var lp = new LinearLayout.LayoutParams(0, Dp(48), weight);
        lp.SetMargins(0, 0, Dp(4), 0);
        btn.LayoutParameters = lp;
        btn.SetPadding(Dp(3), 0, Dp(3), 0);
        btn.SetTextColor(TextPrimary);
        btn.Click += (_, _) => onClick();
        parent.AddView(btn);
        return btn;
    }

    private Button MakeActionChip(string localizationKey, Color fillColor, Action onClick, float weight = 0f)
    {
        var btn = new Button(this) { TextSize = 12.0f };
        btn.SetAllCaps(false);
        btn.SetMinHeight(Dp(48));
        btn.SetMinimumHeight(Dp(48));
        var lp = weight > 0f
            ? new LinearLayout.LayoutParams(0, Dp(48), weight)
            : new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48));
        lp.SetMargins(0, Dp(2), Dp(6), Dp(2));
        btn.LayoutParameters = lp;
        btn.SetPadding(Dp(12), 0, Dp(12), 0);
        btn.SetTextColor(TextPrimary);
        btn.Background = MakeRoundedBackground(fillColor, BorderSubtle, 10);
        btn.Click += (_, _) => onClick();
        _localizedRefreshCallbacks.Add(() => btn.Text = _session.Localization.T(localizationKey));
        return btn;
    }

    private Button MakeLiteralButton(string text, Color fillColor, Action onClick, float weight)
    {
        var btn = new Button(this) { Text = text, TextSize = 12.5f };
        btn.SetAllCaps(false);
        btn.SetMinHeight(Dp(48));
        btn.SetMinimumHeight(Dp(48));
        var lp = new LinearLayout.LayoutParams(0, Dp(48), weight);
        lp.SetMargins(0, Dp(2), Dp(6), Dp(2));
        btn.LayoutParameters = lp;
        btn.SetTextColor(TextPrimary);
        btn.Background = MakeRoundedBackground(fillColor, BorderSubtle, 10);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void StyleButton(Button btn, Color bg, bool selected)
    {
        btn.Background = MakeRoundedBackground(bg, selected ? TextAccentWarm : BorderSubtle, 10);
    }

    private GradientDrawable MakeRoundedBackground(Color fill, Color stroke, int radiusDp)
    {
        var gd = new GradientDrawable();
        gd.SetColor(fill);
        gd.SetCornerRadius(Dp(radiusDp));
        gd.SetStroke(Math.Max(1, Dp(1)), stroke);
        return gd;
    }

    private int Dp(int dp) => (int)MathF.Round(dp * (Resources?.DisplayMetrics?.Density ?? 2.5f));
}
