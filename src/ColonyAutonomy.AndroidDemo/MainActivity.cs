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
    Name = "org.colonyautonomy.standalone.demo.MainActivity",
    Label = "Colony Autonomy",
    MainLauncher = true,
    Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.FontScale)]
public sealed class MainActivity : Activity, Choreographer.IFrameCallback
{
    private const string LogTag = "ColonyAutonomy2D";
    private const string AutoSaveFileName = "autosave.json";
    private static readonly string[] ManualSlotFiles = ["slot_1.json", "slot_2.json", "slot_3.json"];

    private enum ActiveSheet : byte
    {
        None = 0,
        Goals = 1,
        People = 2,
        Chronicle = 3,
        Overview = 4,
        Settings = 5,
        SavedWorlds = 6,
    }

    // Cohesive illustrated valley UI palette (high contrast, restrained warm parchment/pine accents)
    private static readonly Color SurfaceDark = Color.Argb(236, 22, 28, 24);
    private static readonly Color SurfaceCard = Color.Argb(245, 28, 34, 29);
    private static readonly Color SurfaceControl = Color.Rgb(44, 54, 46);
    private static readonly Color SurfaceControlMuted = Color.Rgb(34, 41, 36);
    private static readonly Color BorderSubtle = Color.Rgb(74, 88, 76);
    private static readonly Color AccentGold = Color.Rgb(216, 166, 90);
    private static readonly Color AccentMoss = Color.Rgb(52, 106, 70);
    private static readonly Color AccentCrisis = Color.Rgb(186, 70, 60);
    private static readonly Color TextPrimary = Color.Rgb(244, 240, 228);
    private static readonly Color TextDarkInk = Color.Rgb(22, 26, 20);
    private static readonly Color TextSecondary = Color.Rgb(192, 198, 184);
    private static readonly Color TextAccentWarm = Color.Rgb(242, 208, 136);
    private static readonly Color TextCrisisLight = Color.Rgb(255, 168, 158);
    private static readonly Color TextPositiveLight = Color.Rgb(154, 228, 174);

    private readonly Dictionary<Button, (int Argb, bool Selected)> _buttonStyleCache = [];
    private int _lastBannerBgArgb = int.MinValue;
    private int _lastBannerStrokeArgb = int.MinValue;
    private int _safeTopInsetPx;
    private int _safeBottomInsetPx;
    private int _lastAppliedSheetTop = -1;
    private int _lastAppliedSheetBottom = -1;
    private int _lastAppliedSheetWidth = -999;
    private bool _lastAppliedSheetLandscape;

    private StandaloneColonySession _session = null!;
    private ColonyCanvasView _canvasView = null!;
    private FrameLayout _root = null!;

    // Main Menu Overlay (New Settlement / Continue / Saved Worlds / Settings)
    private ScrollView _mainMenuOverlay = null!;
    private Button _btnMenuContinue = null!;
    private TextView _menuContinueSubtitle = null!;
    private Button _btnMenuLangEn = null!;
    private Button _btnMenuLangRu = null!;
    private bool _inMainMenu = true;

    // Compact Top HUD
    private LinearLayout _topHud = null!;
    private TextView _calendarAndGoalText = null!;
    private TextView _coreResourcesText = null!;
    private TextView _causalBannerText = null!;
    private TextView _devTelemetryStrip = null!;

    // Responsive Bottom Dock (2 crisp rows in portrait, 1 clean row in landscape; all >= 48dp!)
    private LinearLayout _bottomBar = null!;
    private LinearLayout _speedRow = null!;
    private LinearLayout _navRow = null!;
    private Button _btnMenu = null!;
    private Button _btnPause = null!;
    private Button _btn1x = null!;
    private Button _btn2x = null!;
    private Button _btn4x = null!;
    private Button _btnCenter = null!;
    private Button _btnTabGoals = null!;
    private Button _btnTabPeople = null!;
    private Button _btnTabChronicle = null!;
    private Button _btnTabOverview = null!;
    private Button _btnTabSettings = null!;

    // Contextual Sheets
    private ActiveSheet _activeSheet = ActiveSheet.None;
    private ScrollView _goalsSheet = null!;
    private ScrollView _peopleSheet = null!;
    private ScrollView _chronicleSheet = null!;
    private ScrollView _overviewSheet = null!;
    private ScrollView _settingsSheet = null!;
    private ScrollView _savesSheet = null!;

    // People sheet dynamic container
    private LinearLayout _peopleListContainer = null!;
    private long _lastPeopleRefreshMillis;

    // Chronicle sheet (Recent vs Durable Milestones)
    private bool _showDurableMilestonesTab;
    private Button _btnChronRecent = null!;
    private Button _btnChronMilestones = null!;
    private LinearLayout _chronicleListContainer = null!;
    private int _renderedChronicleCount = -1;
    private int _renderedChronicleLastId = -1;
    private bool _renderedChronicleMode;
    private string _renderedChronicleLang = string.Empty;

    // Saved Worlds dynamic container
    private LinearLayout _savesListContainer = null!;

    // Overview sheet
    private TextView _overviewQ1 = null!;
    private TextView _overviewQ2 = null!;
    private TextView _overviewQ3 = null!;
    private TextView _overviewQ4 = null!;
    private Button _btnOverviewReleaseOverride = null!;

    // Goals sheet
    private TextView _goalsActiveProjectText = null!;
    private TextView _goalsDescText = null!;
    private Button _btnGoalSurvival = null!;
    private Button _btnGoalMilitary = null!;
    private Button _btnModeObserver = null!;
    private Button _btnModeAssisted = null!;
    private Button _btnModeClassic = null!;
    private Button _btnModeExperimenter = null!;
    private Button _btnDirAuto = null!;
    private Button _btnDirGather = null!;
    private Button _btnDirFarm = null!;
    private Button _btnDirBuild = null!;
    private Button _btnDirDefend = null!;
    private Button _btnEmergencyStop = null!;

    // Settings active-state button handles & developer diagnostics
    private Button _btnSettingsLangEn = null!;
    private Button _btnSettingsLangRu = null!;
    private Button _btnPerfEconomy = null!;
    private Button _btnPerfBalanced = null!;
    private Button _btnPerfSimPriority = null!;
    private Button _btnPerfAdaptive = null!;
    private Button _btnPreset6 = null!;
    private Button _btnPreset15 = null!;
    private Button _btnPreset30 = null!;
    private Button _btnPreset50 = null!;
    private bool _devDiagnosticsExpanded;
    private bool _showDevTelemetryStrip;
    private LinearLayout _devDiagnosticsBox = null!;
    private Button _btnToggleDevBox = null!;
    private Button _btnToggleDevHud = null!;
    private Button _btnToggleDevGrid = null!;
    private TextView _devTelemetryDetailText = null!;
    private TextView _devLedgerText = null!;

    // Scrollable Tap-to-Inspect contextual card
    private ScrollView _inspectCardScroll = null!;
    private TextView _inspectTitle = null!;
    private TextView _inspectSubtitle = null!;
    private TextView _inspectWhyText = null!;
    private LinearLayout _inspectMetersBox = null!;
    private LinearLayout _inspectActionsRow = null!;
    private Button _btnInspectFollow = null!;
    private Button _btnInspectCancelBuild = null!;
    private LinearLayout _inspectOrderBox = null!;
    private Button _btnOrderAuto = null!;
    private Button _btnOrderGather = null!;
    private Button _btnOrderBuild = null!;
    private Button _btnOrderRest = null!;
    private TextView _inspectHistoryText = null!;

    // Skippable 3-step interactive onboarding guide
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
    private long _lastAutosaveMillis;
    private long _autosaveBadgeUntilMillis;
    private long _lastInspectRefreshMillis;

    private bool TryGetSaveDirectory(out string saveDir)
    {
        string? appFiles = FilesDir?.AbsolutePath;
        if (string.IsNullOrWhiteSpace(appFiles))
        {
            saveDir = string.Empty;
            return false;
        }

        saveDir = System.IO.Path.Combine(appFiles, "saves");
        return true;
    }

    private string? TryGetAutoSavePath() => TryGetSaveDirectory(out string d) ? System.IO.Path.Combine(d, AutoSaveFileName) : null;
    private string? TryGetManualSlotPath(int slotIndex) => TryGetSaveDirectory(out string d) ? System.IO.Path.Combine(d, ManualSlotFiles[Math.Clamp(slotIndex, 0, ManualSlotFiles.Length - 1)]) : null;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        SettlementPreset initialPreset = SettlementPreset.Starter6;
        string initialLang = StandaloneLocalizationProvider.EnglishCode;
        int seed = 20261225;
        bool skipGuide = false;
        bool skipMenu = false;

#if DEBUG
        initialPreset = ParsePresetExtra(Intent?.GetStringExtra("preset"));
        initialLang = Intent?.GetStringExtra("lang") ?? StandaloneLocalizationProvider.EnglishCode;
        seed = ParseIntExtra(Intent?.GetStringExtra("seed"), 20261225);
        skipGuide = string.Equals(Intent?.GetStringExtra("skip_guide"), "true", StringComparison.OrdinalIgnoreCase);
        skipMenu = string.Equals(Intent?.GetStringExtra("skip_menu"), "true", StringComparison.OrdinalIgnoreCase) ||
                   !string.IsNullOrEmpty(Intent?.GetStringExtra("preset")) ||
                   !string.IsNullOrEmpty(Intent?.GetStringExtra("action")) ||
                   !string.IsNullOrEmpty(Intent?.GetStringExtra("open")) ||
                   !string.IsNullOrEmpty(Intent?.GetStringExtra("inspect_pawn")) ||
                   !string.IsNullOrEmpty(Intent?.GetStringExtra("inspect_structure"));
#endif

        _session = new StandaloneColonySession(
            preset: initialPreset,
            seed: seed,
            initialLanguageCode: initialLang,
            startInObserverMode: true);

        if (skipGuide) _session.GuideCompleted = true;

        BuildUserInterface();
        ApplyOptionalStartupIntentAction(skipMenu);
        RefreshAllLocalizedText();
        RefreshMenuState();
        RefreshGuideCard();
        RefreshHud(force: true);

        Log.Info(LogTag, $"Started ColonyAutonomy v0.3.0-first-village preset={_session.World.Preset} pop={_session.World.ColonistCount} map={_session.World.MapWidth}x{_session.World.MapHeight} lang={_session.Localization.CurrentLanguageCode} menu={_inMainMenu}");
    }

    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        UpdateResponsiveLayout();
    }

    protected override void OnResume()
    {
        base.OnResume();
        _session.NotifyLifecycleResumed();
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
        if (!_inMainMenu)
        {
            TryAutosaveQuietly();
        }
    }

    protected override void OnDestroy()
    {
        _frameLoopActive = false;
        Choreographer.Instance?.RemoveFrameCallback(this);
        _localizedRefreshCallbacks.Clear();
        _buttonStyleCache.Clear();
        _canvasView?.Dispose();
        base.OnDestroy();
    }

    public void DoFrame(long frameTimeNanos)
    {
        if (!_frameLoopActive) return;

        if (_lastFrameNanos == 0L)
        {
            _lastFrameNanos = frameTimeNanos;
            _lastRenderNanos = frameTimeNanos;
            _lastAutosaveMillis = SystemClock.UptimeMillis();
        }

        int fpsCap = Math.Clamp(_session.Performance.CurrentSettings.TargetFpsCap, 30, 120);
        long minFrameIntervalNanos = Math.Max(0L, (1_000_000_000L / fpsCap) - 2_000_000L);
        if ((frameTimeNanos - _lastRenderNanos) >= minFrameIntervalNanos)
        {
            double dtSeconds = (frameTimeNanos - _lastFrameNanos) / 1_000_000_000.0;
            _lastFrameNanos = frameTimeNanos;
            _lastRenderNanos = frameTimeNanos;

            if (!_inMainMenu)
            {
                bool ledgerOpen = _activeSheet == ActiveSheet.Settings && _devDiagnosticsExpanded;
                _session.StepFrame(dtSeconds, ledgerOpen);
            }

            _canvasView.Invalidate();

            long nowMs = SystemClock.UptimeMillis();
            if (!_inMainMenu && (nowMs - _lastAutosaveMillis) >= 60_000L)
            {
                _lastAutosaveMillis = nowMs;
                TryAutosaveQuietly();
            }

            if ((nowMs - _lastHudRefreshMillis) >= 240L)
            {
                _lastHudRefreshMillis = nowMs;
                if (!_inMainMenu) RefreshHud(force: false);
            }

            if ((nowMs - _lastTelemetryLogMillis) >= 5_000L)
            {
                _lastTelemetryLogMillis = nowMs;
                PollAndroidThermalStatus();
                StandaloneTelemetrySample t = _session.CaptureTelemetrySample();
                Log.Info(
                    LogTag,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"TELEMETRY tag={t.SourceClassification} pop={t.ColonistCount} tick={t.GameTick} fps={t.MeasuredFps:F1} frame_ms={t.LastFrameMs:F2} sim_tps={t.MeasuredSimTps:F1} eff_speed={t.EffectiveSpeedRatio:F2} sim_tick_ms={t.LastSimTickMs:F3} planner_ms={t.LastPlannerStepMs:F3} thermal={_session.World.CurrentThermalStatus} meals={_session.World.CookedMeals} raw={_session.World.RawFoodPortions} reserve_d={_session.World.ComputeUsableFoodReserveDays():F2} wood={_session.World.WoodStockpile} stone={_session.World.StoneStockpile} beds={_session.World.CountEnclosedBeds()} built={_session.World.TotalStructuresBuilt} deaths={_session.World.TotalColonistDeaths} jobs_done={_session.World.Jobs.TotalJobsCompleted} fires_out={_session.World.TotalFiresExtinguished} raiders_repelled={_session.World.TotalRaidersRepelled}"));
            }
        }

        Choreographer.Instance?.PostFrameCallback(this);
    }

    private void PollAndroidThermalStatus()
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29) && GetSystemService(PowerService) is PowerManager pm)
            {
                _session.World.CurrentThermalStatus = (int)pm.CurrentThermalStatus;
            }
        }
        catch
        {
            // Thermal status API is optional on emulators; fail silently to 0
        }
    }

    private void TryAutosaveQuietly()
    {
        string? autoPath = TryGetAutoSavePath();
        if (string.IsNullOrEmpty(autoPath)) return;
        try
        {
            _session.SaveToFile(autoPath, isAutosave: true);
            _autosaveBadgeUntilMillis = SystemClock.UptimeMillis() + 4_500L;
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Autosave failed: {ex.Message}");
        }
    }

    private bool TryManualSaveWithFeedback(string filePath)
    {
        try
        {
            _session.SaveToFile(filePath, isAutosave: false);
            ShowStatusToast(_session.Localization.T("CA.Demo.Status.Saved"));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Manual save failed: {ex.Message}");
            ShowStatusToast(_session.Localization.T("CA.Demo.Status.SaveFailed"));
            return false;
        }
    }

    private void ShowStatusToast(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            Toast.MakeText(this, text, ToastLength.Short)?.Show();
        }
    }

    private void BuildUserInterface()
    {
        _root = new FrameLayout(this)
        {
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        _root.SetBackgroundColor(Color.Rgb(34, 44, 34));

        // 1. Illustrated 2D Valley Canvas
        _canvasView = new ColonyCanvasView(this, _session)
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        _localizedRefreshCallbacks.Add(() => _canvasView.ContentDescription = _session.Localization.T("CA.Demo.A11y.VillageMap"));
        _canvasView.WorldTileTapped += (wx, wy) =>
        {
            if (_inMainMenu) return;
            _session.InspectAtWorldTile(wx, wy);
            if (_session.ActiveInspection.Kind != InspectionTargetKind.None)
            {
                CloseAllSheets();
                if (!_session.GuideCompleted && _guideStepIndex == 0 && _session.ActiveInspection.Kind == InspectionTargetKind.Inhabitant)
                {
                    _guideStepIndex = 1;
                }
            }

            RefreshInspectionCard(force: true);
            RefreshGuideCard();
            SyncCanvasViewportInsets();
        };
        _canvasView.FollowReleased += () => RefreshInspectionCard(force: true);
        _root.AddView(_canvasView);

        // 2. Compact Top HUD (with >= 48dp accessible tap zones and dynamic WindowInsets padding!)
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
        topLine.SetGravity(GravityFlags.CenterVertical);
        _calendarAndGoalText = new TextView(this)
        {
            TextSize = 13.0f,
            Gravity = GravityFlags.CenterVertical,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
        };
        _calendarAndGoalText.SetMinHeight(Dp(48));
        _calendarAndGoalText.SetTextColor(TextAccentWarm);
        _calendarAndGoalText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _calendarAndGoalText.SetPadding(0, Dp(2), Dp(8), Dp(2));
        _calendarAndGoalText.Click += (_, _) => OpenSheet(ActiveSheet.Goals);
        topLine.AddView(_calendarAndGoalText);

        _coreResourcesText = new TextView(this)
        {
            TextSize = 12.5f,
            Gravity = GravityFlags.End | GravityFlags.CenterVertical,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f),
        };
        _coreResourcesText.SetMinHeight(Dp(48));
        _coreResourcesText.SetTextColor(TextPrimary);
        _coreResourcesText.SetPadding(Dp(4), Dp(2), 0, Dp(2));
        _coreResourcesText.Click += (_, _) => OpenSheet(ActiveSheet.Overview);
        topLine.AddView(_coreResourcesText);
        _topHud.AddView(topLine);

        _causalBannerText = new TextView(this)
        {
            TextSize = 12.0f,
            Gravity = GravityFlags.CenterVertical,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _causalBannerText.SetMinHeight(Dp(48));
        var bannerLp = (LinearLayout.LayoutParams)_causalBannerText.LayoutParameters;
        bannerLp.TopMargin = Dp(4);
        _causalBannerText.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        _causalBannerText.SetTextColor(TextPrimary);
        _causalBannerText.Background = MakeRoundedBackground(SurfaceControl, BorderSubtle, 10);
        _causalBannerText.Click += (_, _) =>
        {
            if (!_session.GuideCompleted && _guideStepIndex == 1)
            {
                _guideStepIndex = 2;
            }

            OpenSheet(ActiveSheet.Overview);
        };
        _topHud.AddView(_causalBannerText);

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

        // 3. Responsive Bottom Bar (all buttons >= 48dp touch targets with TalkBack descriptions!)
        _bottomBar = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom),
        };
        _bottomBar.SetBackgroundColor(SurfaceDark);
        _bottomBar.SetPadding(Dp(8), Dp(6), Dp(8), Dp(20));

        _speedRow = MakeHorizontalRow();
        _navRow = MakeHorizontalRow();
        if (_navRow.LayoutParameters is LinearLayout.LayoutParams navRowLp)
        {
            navRowLp.TopMargin = Dp(4);
        }

        _btnMenu = MakeBarButton(() => OpenMainMenu(), 1.0f);
        _btnPause = MakeBarButton(() => { _session.SetSpeed(SimulationSpeed.Paused); RefreshHud(true); }, 0.8f);
        _btn1x = MakeBarButton(() => { _session.SetSpeed(SimulationSpeed.Normal1x); RefreshHud(true); }, 0.8f);
        _btn2x = MakeBarButton(() => { _session.SetSpeed(SimulationSpeed.Fast2x); RefreshHud(true); }, 0.8f);
        _btn4x = MakeBarButton(() => { _session.SetSpeed(SimulationSpeed.Ultra4x); RefreshHud(true); }, 0.8f);
        _btnCenter = MakeBarButton(() => { _canvasView.CenterOnSettlement(); CloseAllSheets(); }, 1.0f);

        _btnTabGoals = MakeBarButton(() => ToggleSheet(ActiveSheet.Goals), 1.0f);
        _btnTabPeople = MakeBarButton(() => ToggleSheet(ActiveSheet.People), 1.0f);
        _btnTabChronicle = MakeBarButton(() => ToggleSheet(ActiveSheet.Chronicle), 1.15f);
        _btnTabOverview = MakeBarButton(() => ToggleSheet(ActiveSheet.Overview), 1.05f);
        _btnTabSettings = MakeBarButton(() => ToggleSheet(ActiveSheet.Settings), 1.0f);

        _bottomBar.AddView(_speedRow);
        _bottomBar.AddView(_navRow);
        _root.AddView(_bottomBar);

        // 4. Contextual Sheets
        _goalsSheet = BuildGoalsSheet();
        _peopleSheet = BuildPeopleSheet();
        _chronicleSheet = BuildChronicleSheet();
        _overviewSheet = BuildOverviewSheet();
        _settingsSheet = BuildSettingsSheet();
        _savesSheet = BuildSavedWorldsSheet();
        _root.AddView(_goalsSheet);
        _root.AddView(_peopleSheet);
        _root.AddView(_chronicleSheet);
        _root.AddView(_overviewSheet);
        _root.AddView(_settingsSheet);
        _root.AddView(_savesSheet);

        // 5. Scrollable Tap-to-Inspect Card
        _inspectCardScroll = BuildInspectionCard();
        _root.AddView(_inspectCardScroll);

        // 6. Interactive 3-Step Guide Card
        _guideCard = BuildOnboardingGuideCard();
        _root.AddView(_guideCard);

        // 7. Main Menu Overlay (on top until player clicks Continue / New Settlement)
        _mainMenuOverlay = BuildMainMenuOverlay();
        _root.AddView(_mainMenuOverlay);

        // Apply real Android system-bar / display-cutout WindowInsets & keep sheet/canvas margins dynamically synced!
        _root.SetOnApplyWindowInsetsListener(new SafeAreaInsetsListener((topInset, bottomInset) =>
        {
            _safeTopInsetPx = Math.Max(Dp(26), topInset);
            _safeBottomInsetPx = Math.Max(Dp(12), bottomInset);
            _topHud.SetPadding(Dp(12), _safeTopInsetPx + Dp(4), Dp(12), Dp(8));
            _bottomBar.SetPadding(Dp(8), Dp(6), Dp(8), _safeBottomInsetPx + Dp(6));
            _root.Post(() => { UpdateSheetMarginsFromMeasuredHud(); SyncCanvasViewportInsets(); });
        }));

        _topHud.LayoutChange += (_, _) => { UpdateSheetMarginsFromMeasuredHud(); SyncCanvasViewportInsets(); };
        _bottomBar.LayoutChange += (_, _) => { UpdateSheetMarginsFromMeasuredHud(); SyncCanvasViewportInsets(); };
        _inspectCardScroll.LayoutChange += (_, _) => SyncCanvasViewportInsets();

        UpdateResponsiveLayout();
        SetContentView(_root);
    }

    private sealed class SafeAreaInsetsListener(Action<int, int> onInsets) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View? v, WindowInsets? insets)
        {
            if (insets is null) return new WindowInsets.Builder().Build();
            int top = 0;
            int bottom = 0;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                Insets bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                top = bars.Top;
                bottom = bars.Bottom;
            }
            else
            {
                top = insets.SystemWindowInsetTop;
                bottom = insets.SystemWindowInsetBottom;
            }

            onInsets(top, bottom);
            return insets;
        }
    }

    private ScrollView BuildMainMenuOverlay()
    {
        var scroll = new ScrollView(this)
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        scroll.SetBackgroundColor(Color.Argb(182, 18, 24, 19));

        var container = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center),
        };
        container.SetPadding(Dp(24), Dp(64), Dp(24), Dp(48));

        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetPadding(Dp(20), Dp(22), Dp(20), Dp(20));
        card.Background = MakeRoundedBackground(SurfaceCard, AccentGold, 16);

        var title = new TextView(this) { TextSize = 24.0f, Gravity = GravityFlags.CenterHorizontal };
        title.SetTextColor(TextAccentWarm);
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _localizedRefreshCallbacks.Add(() => title.Text = _session.Localization.T("CA.Demo.Menu.Title"));
        card.AddView(title);

        var tagline = new TextView(this) { TextSize = 13.0f, Gravity = GravityFlags.CenterHorizontal };
        tagline.SetTextColor(TextSecondary);
        tagline.SetPadding(0, Dp(4), 0, Dp(18));
        _localizedRefreshCallbacks.Add(() => tagline.Text = _session.Localization.T("CA.Demo.Menu.Tagline"));
        card.AddView(tagline);

        _btnMenuContinue = MakeMenuPrimaryButton("CA.Demo.Menu.Continue", AccentMoss, () =>
        {
            if (TryContinueLatestSave())
            {
                EnterLiveGame();
            }
            else
            {
                ShowStatusToast(_session.Localization.T("CA.Demo.Status.ContinueFailed"));
                RefreshMenuState();
            }
        });
        card.AddView(_btnMenuContinue);

        _menuContinueSubtitle = new TextView(this) { TextSize = 11.5f, Gravity = GravityFlags.CenterHorizontal };
        _menuContinueSubtitle.SetTextColor(TextSecondary);
        _menuContinueSubtitle.SetPadding(0, Dp(2), 0, Dp(10));
        card.AddView(_menuContinueSubtitle);

        card.AddView(MakeMenuPrimaryButton("CA.Demo.Menu.NewSettlement", SurfaceControl, () =>
        {
            int nextSeed = 20261225 + (int)(SystemClock.UptimeMillis() % 9000L);
            _session.ResetColony(SettlementPreset.Starter6, nextSeed);
            _session.SetSpeed(SimulationSpeed.Normal1x);
            _guideStepIndex = 0;
            _session.GuideCompleted = false;
            _canvasView.CenterOnSettlement();
            EnterLiveGame();
        }));

        card.AddView(MakeMenuPrimaryButton("CA.Demo.Menu.SavedWorlds", SurfaceControl, () =>
        {
            _inMainMenu = false;
            _mainMenuOverlay.Visibility = ViewStates.Gone;
            SetLiveHudVisibility(ViewStates.Visible);
            OpenSheet(ActiveSheet.SavedWorlds);
        }));

        card.AddView(MakeMenuPrimaryButton("CA.Demo.Menu.Settings", SurfaceControlMuted, () =>
        {
            _inMainMenu = false;
            _mainMenuOverlay.Visibility = ViewStates.Gone;
            SetLiveHudVisibility(ViewStates.Visible);
            OpenSheet(ActiveSheet.Settings);
        }));

        var langRow = MakeHorizontalRow();
        if (langRow.LayoutParameters is LinearLayout.LayoutParams langLp)
        {
            langLp.TopMargin = Dp(12);
        }
        _btnMenuLangEn = MakeLiteralButton("English", SurfaceControlMuted, () => { _session.SetLanguage("en"); RefreshAllLocalizedText(); RefreshMenuState(); }, 1f);
        _btnMenuLangRu = MakeLiteralButton("Русский", SurfaceControlMuted, () => { _session.SetLanguage("ru"); RefreshAllLocalizedText(); RefreshMenuState(); }, 1f);
        langRow.AddView(_btnMenuLangEn);
        langRow.AddView(_btnMenuLangRu);
        card.AddView(langRow);

        container.AddView(card);
        scroll.AddView(container);
        return scroll;
    }

    private Button MakeMenuPrimaryButton(string locKey, Color bg, Action onClick)
    {
        var btn = MakeActionChip(locKey, bg, onClick);
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        lp.BottomMargin = Dp(8);
        btn.LayoutParameters = lp;
        btn.TextSize = 15.0f;
        return btn;
    }

    private void OpenMainMenu()
    {
        TryAutosaveQuietly();
        CloseAllSheets();
        _session.ClearInspection();
        _inspectCardScroll.Visibility = ViewStates.Gone;
        _inMainMenu = true;
        SetLiveHudVisibility(ViewStates.Gone);
        RefreshMenuState();
        _mainMenuOverlay.Visibility = ViewStates.Visible;
    }

    private void EnterLiveGame()
    {
        _inMainMenu = false;
        _mainMenuOverlay.Visibility = ViewStates.Gone;
        SetLiveHudVisibility(ViewStates.Visible);
        RefreshGuideCard();
        RefreshHud(force: true);
    }

    private void SetLiveHudVisibility(ViewStates vis)
    {
        _topHud.Visibility = vis;
        _bottomBar.Visibility = vis;
        if (vis != ViewStates.Visible) _guideCard.Visibility = ViewStates.Gone;
    }

    private void RefreshMenuState()
    {
        bool isRu = _session.Localization.IsRussian;
        StyleButton(_btnMenuLangEn, !isRu ? AccentMoss : SurfaceControlMuted, !isRu);
        StyleButton(_btnMenuLangRu, isRu ? AccentMoss : SurfaceControlMuted, isRu);

        SaveSlotSummary latest = FindNewestValidSaveSlot();
        bool canContinue = latest.Exists && !latest.IsCorrupted;
        _btnMenuContinue.Enabled = canContinue;
        _btnMenuContinue.Alpha = canContinue ? 1.0f : 0.45f;
        if (canContinue)
        {
            _menuContinueSubtitle.Text = FormatSlotMeta(latest);
            _menuContinueSubtitle.Visibility = ViewStates.Visible;
        }
        else
        {
            _menuContinueSubtitle.Visibility = ViewStates.Gone;
        }
    }

    private List<SaveSlotSummary> CollectCandidateContinueSlots()
    {
        var list = new List<SaveSlotSummary>(ManualSlotFiles.Length + 2);
        string? autoPath = TryGetAutoSavePath();
        if (!string.IsNullOrEmpty(autoPath))
        {
            list.Add(StandaloneColonySession.InspectSaveSlot("autosave", autoPath));
            if (File.Exists(autoPath + ".bak"))
            {
                list.Add(StandaloneColonySession.InspectSaveSlot("autosave_bak", autoPath + ".bak"));
            }
        }

        for (int i = 0; i < ManualSlotFiles.Length; i++)
        {
            string? p = TryGetManualSlotPath(i);
            if (!string.IsNullOrEmpty(p))
            {
                list.Add(StandaloneColonySession.InspectSaveSlot($"slot_{i + 1}", p));
            }
        }

        list.Sort(static (a, b) => b.SavedUtcUnixSeconds.CompareTo(a.SavedUtcUnixSeconds));
        return list;
    }

    private SaveSlotSummary FindNewestValidSaveSlot()
    {
        List<SaveSlotSummary> all = CollectCandidateContinueSlots();
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].Exists && !all[i].IsCorrupted) return all[i];
        }

        return new SaveSlotSummary("none", string.Empty, false, false, 0, 0, 0, 0, 0f, 0L, string.Empty);
    }

    private bool TryContinueLatestSave()
    {
        List<SaveSlotSummary> candidates = CollectCandidateContinueSlots();
        for (int i = 0; i < candidates.Count; i++)
        {
            SaveSlotSummary c = candidates[i];
            if (!c.Exists || c.IsCorrupted) continue;
            if (_session.TryLoadFromFileWithBackupFallback(c.FilePath, out bool fromBak))
            {
                RefreshAllLocalizedText();
                _canvasView.CenterOnSettlement();
                if (fromBak || c.SlotId == "autosave_bak")
                {
                    ShowStatusToast(_session.Localization.T("CA.Demo.Status.LoadedFromBackup"));
                }

                return true;
            }
        }

        return false;
    }

    private ScrollView BuildGoalsSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Nav.Goals"));

        // Active project / reason / progress summary right inside Goals (CA-S01 B2!)
        _goalsActiveProjectText = AddCausalQuestionBlock(panel, "CA.Demo.Goal.ActiveProjectLabel");

        panel.AddView(MakeSectionLabel("CA.Demo.Section.Goal"));
        var goalRow = MakeHorizontalRow();
        _btnGoalSurvival = MakeActionChip("CA.Profile.CA_G01.Title", SurfaceControl, () =>
        {
            _session.SelectStrategicGoal(ProfileId.Survival);
            AdvanceGuideStepIfOn(2);
            RefreshHud(true);
        }, weight: 1f);
        _btnGoalMilitary = MakeActionChip("CA.Profile.CA_G06.Title", SurfaceControl, () =>
        {
            _session.SelectStrategicGoal(ProfileId.MilitaryPower);
            AdvanceGuideStepIfOn(2);
            RefreshHud(true);
        }, weight: 1f);
        goalRow.AddView(_btnGoalSurvival);
        goalRow.AddView(_btnGoalMilitary);
        panel.AddView(goalRow);

        _goalsDescText = new TextView(this) { TextSize = 12.0f };
        _goalsDescText.SetTextColor(TextSecondary);
        _goalsDescText.SetPadding(0, Dp(4), 0, Dp(8));
        _localizedRefreshCallbacks.Add(() =>
        {
            bool isMil = _session.Planner.Policy.PrimaryProfile == ProfileId.MilitaryPower;
            _goalsDescText.Text = _session.Localization.T(isMil ? "CA.Demo.Goal.MilitaryDesc" : "CA.Demo.Goal.SurvivalDesc");
        });
        panel.AddView(_goalsDescText);

        panel.AddView(MakeSectionLabel("CA.Demo.Section.Mode"));
        AddChipGrid(
            panel,
            columns: 2,
            _btnModeObserver = MakeActionChip("CA.Mode.Observer", SurfaceControl, () => { _session.SetOperatingMode(AutonomyOperatingMode.Observer); RefreshHud(true); }, 1f),
            _btnModeAssisted = MakeActionChip("CA.Mode.Assisted", SurfaceControl, () => { _session.SetOperatingMode(AutonomyOperatingMode.Assisted); RefreshHud(true); }, 1f),
            _btnModeClassic = MakeActionChip("CA.Mode.Classic", SurfaceControl, () => { _session.SetOperatingMode(AutonomyOperatingMode.Classic); RefreshHud(true); }, 1f),
            _btnModeExperimenter = MakeActionChip("CA.Demo.Mode.ExperimenterBtn", SurfaceControl, ConfirmEnableExperimenterMode, 1f));

        panel.AddView(MakeSectionLabel("CA.Demo.Section.Directive"));
        AddChipGrid(
            panel,
            columns: 3,
            _btnDirAuto = MakeActionChip("CA.Demo.Directive.Auto", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.Auto); RefreshHud(true); }, 1f),
            _btnDirGather = MakeActionChip("CA.Demo.Directive.GatherMaterials", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.GatherMaterials); AdvanceGuideStepIfOn(2); RefreshHud(true); }, 1f),
            _btnDirFarm = MakeActionChip("CA.Demo.Directive.FarmAndCook", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.FarmAndCook); AdvanceGuideStepIfOn(2); RefreshHud(true); }, 1f),
            _btnDirBuild = MakeActionChip("CA.Demo.Directive.BuildStructures", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.BuildStructures); AdvanceGuideStepIfOn(2); RefreshHud(true); }, 1f),
            _btnDirDefend = MakeActionChip("CA.Demo.Directive.DefendPerimeter", SurfaceControl, () => { _session.SetWorkDirective(WorkDirectiveOverride.DefendPerimeter); AdvanceGuideStepIfOn(2); RefreshHud(true); }, 1f));

        panel.AddView(MakeSectionLabel("CA.Demo.Section.Interventions"));
        AddChipGrid(
            panel,
            columns: 3,
            MakeActionChip("CA.Demo.Btn.QueueCabin", SurfaceControl, () => { _session.PlaceManualBlueprint(StructureKind.ShelterCabin); ShowStatusToast(_session.Localization.T(_session.LastStatusLocalizationKey)); RefreshHud(true); }, 1f),
            MakeActionChip("CA.Demo.Btn.QueueTower", SurfaceControl, () => { _session.PlaceManualBlueprint(StructureKind.Watchtower); ShowStatusToast(_session.Localization.T(_session.LastStatusLocalizationKey)); RefreshHud(true); }, 1f),
            MakeActionChip("CA.Demo.Btn.QueueCrop", SurfaceControl, () => { _session.PlaceManualBlueprint(StructureKind.CropPlot); ShowStatusToast(_session.Localization.T(_session.LastStatusLocalizationKey)); RefreshHud(true); }, 1f),
            MakeActionChip("CA.Demo.Btn.Fire", Color.Rgb(142, 68, 42), () => { _session.TriggerFireHazard(); CloseAllSheets(); if (_session.World.Fires.Count > 0) _canvasView.FocusOnWorldTile(_session.World.Fires[0].TileX + 0.5f, _session.World.Fires[0].TileY + 0.5f); RefreshHud(true); }, 1f),
            MakeActionChip("CA.Demo.Btn.Raid", Color.Rgb(138, 52, 52), () => { _session.TriggerPerimeterRaid(); CloseAllSheets(); if (_session.World.Raiders.Count > 0) _canvasView.FocusOnWorldTile(_session.World.Raiders[0].X, _session.World.Raiders[0].Y); RefreshHud(true); }, 1f));

        _btnEmergencyStop = MakeActionChip("CA.Demo.Btn.Stop", AccentCrisis, () =>
        {
            if (_session.Planner.ManualOverride.IsEmergencyStopped) _session.ResumeFromEmergencyStop();
            else _session.EngageEmergencyStop();
            RefreshHud(true);
        });
        var stopLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        stopLp.TopMargin = Dp(8);
        _btnEmergencyStop.LayoutParameters = stopLp;
        panel.AddView(_btnEmergencyStop);

        scroll.AddView(panel);
        return scroll;
    }

    private void ConfirmEnableExperimenterMode()
    {
        if (_session.Planner.Policy.Mode == AutonomyOperatingMode.Experimenter) return;
        StandaloneLocalizationProvider loc = _session.Localization;
        var builder = new AlertDialog.Builder(this, Android.Resource.Style.ThemeDeviceDefaultDialogAlert);
        builder.SetTitle(loc.T("CA.Demo.Experimenter.Title"));
        builder.SetMessage(loc.T("CA.Demo.Experimenter.Body"));
        builder.SetPositiveButton(loc.T("CA.Demo.Experimenter.Confirm"), (_, _) =>
        {
            _session.SetOperatingMode(AutonomyOperatingMode.Experimenter, explicitExperimenterOptIn: true);
            RefreshHud(true);
        });
        builder.SetNegativeButton(loc.T("CA.Demo.Menu.Cancel"), (_, _) => { });
        builder.Show();
    }

    private ScrollView BuildPeopleSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Nav.People"));

        var hint = new TextView(this) { TextSize = 12.0f };
        hint.SetTextColor(TextSecondary);
        hint.SetPadding(0, 0, 0, Dp(8));
        _localizedRefreshCallbacks.Add(() => hint.Text = _session.Localization.T("CA.Demo.People.TapHint"));
        panel.AddView(hint);

        _peopleListContainer = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        panel.AddView(_peopleListContainer);

        scroll.AddView(panel);
        return scroll;
    }

    private ScrollView BuildChronicleSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Nav.Chronicle"));

        var tabRow = MakeHorizontalRow();
        _btnChronRecent = MakeActionChip("CA.Demo.Chronicle.TabRecent", SurfaceControl, () =>
        {
            _showDurableMilestonesTab = false;
            RefreshChronicleSheet(force: true);
        }, 1f);
        _btnChronMilestones = MakeActionChip("CA.Demo.Chronicle.TabMilestones", SurfaceControl, () =>
        {
            _showDurableMilestonesTab = true;
            RefreshChronicleSheet(force: true);
        }, 1f);
        tabRow.AddView(_btnChronRecent);
        tabRow.AddView(_btnChronMilestones);
        panel.AddView(tabRow);

        var hint = new TextView(this) { TextSize = 11.5f };
        hint.SetTextColor(TextSecondary);
        hint.SetPadding(0, Dp(4), 0, Dp(8));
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
        var relLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        relLp.TopMargin = Dp(8);
        _btnOverviewReleaseOverride.LayoutParameters = relLp;
        _btnOverviewReleaseOverride.Visibility = ViewStates.Gone;
        panel.AddView(_btnOverviewReleaseOverride);

        scroll.AddView(panel);
        return scroll;
    }

    private ScrollView BuildSavedWorldsSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Menu.SavedWorlds"));
        _savesListContainer = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        panel.AddView(_savesListContainer);

        scroll.AddView(panel);
        return scroll;
    }

    private ScrollView BuildSettingsSheet()
    {
        var scroll = CreateSheetScrollContainer();
        var panel = CreateSheetInnerCard();

        panel.AddView(MakeSheetHeader("CA.Demo.Nav.Settings"));

        panel.AddView(MakeSectionLabel("CA.Demo.Settings.Language"));
        var langRow = MakeHorizontalRow();
        _btnSettingsLangEn = MakeLiteralButton("English", SurfaceControl, () => { _session.SetLanguage("en"); RefreshAllLocalizedText(); RefreshHud(true); _canvasView.Invalidate(); }, 1f);
        _btnSettingsLangRu = MakeLiteralButton("Русский", SurfaceControl, () => { _session.SetLanguage("ru"); RefreshAllLocalizedText(); RefreshHud(true); _canvasView.Invalidate(); }, 1f);
        langRow.AddView(_btnSettingsLangEn);
        langRow.AddView(_btnSettingsLangRu);
        panel.AddView(langRow);

        panel.AddView(MakeSectionLabel("CA.Demo.Settings.SaveLoad"));
        var saveRow = MakeHorizontalRow();
        saveRow.AddView(MakeActionChip("CA.Demo.Menu.SavedWorlds", SurfaceControl, () => OpenSheet(ActiveSheet.SavedWorlds), 1f));
        saveRow.AddView(MakeActionChip("CA.Demo.Btn.MainMenu", SurfaceControl, () => OpenMainMenu(), 1f));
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

        // Collapsible Developer & Performance Diagnostics (tucked safely inside Settings!)
        _btnToggleDevBox = MakeActionChip("CA.Demo.Settings.DevMode", SurfaceControlMuted, () =>
        {
            _devDiagnosticsExpanded = !_devDiagnosticsExpanded;
            _devDiagnosticsBox.Visibility = _devDiagnosticsExpanded ? ViewStates.Visible : ViewStates.Gone;
            _session.Observer.SetObserverPanelOpen(_devDiagnosticsExpanded);
            if (_devDiagnosticsExpanded) _session.Observer.RefreshInspectorIfOpen(_session.World.GameTick + 60);
            RefreshHud(true);
        });
        var devLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        devLp.TopMargin = Dp(10);
        _btnToggleDevBox.LayoutParameters = devLp;
        panel.AddView(_btnToggleDevBox);

        _devDiagnosticsBox = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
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
        AddChipGrid(
            _devDiagnosticsBox,
            columns: 2,
            _btnPerfEconomy = MakeActionChip("CA.PerfProfile.Economy", SurfaceControl, () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Economy); RefreshHud(true); }, 1f),
            _btnPerfBalanced = MakeActionChip("CA.PerfProfile.Balanced", SurfaceControl, () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Balanced); RefreshHud(true); }, 1f),
            _btnPerfSimPriority = MakeActionChip("CA.PerfProfile.SimulationPriority", SurfaceControl, () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.SimulationPriority); RefreshHud(true); }, 1f),
            _btnPerfAdaptive = MakeActionChip("CA.PerfProfile.Adaptive", SurfaceControl, () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Adaptive); RefreshHud(true); }, 1f));

        AddChipGrid(
            _devDiagnosticsBox,
            columns: 2,
            _btnPreset6 = MakeActionChip("CA.Demo.Preset.Starter6", SurfaceControl, () => ResetPreset(SettlementPreset.Starter6), 1f),
            _btnPreset15 = MakeActionChip("CA.Demo.Preset.Town15", SurfaceControl, () => ResetPreset(SettlementPreset.Town15), 1f),
            _btnPreset30 = MakeActionChip("CA.Demo.Preset.Large30", SurfaceControl, () => ResetPreset(SettlementPreset.Large30), 1f),
            _btnPreset50 = MakeActionChip("CA.Demo.Preset.Stress50", SurfaceControl, () => ResetPreset(SettlementPreset.Stress50), 1f));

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

    private ScrollView BuildInspectionCard()
    {
        var scroll = new ScrollView(this)
        {
            Visibility = ViewStates.Gone,
            ScrollbarFadingEnabled = false,
            Background = MakeRoundedBackground(SurfaceCard, AccentGold, 14),
            ClipToOutline = true,
        };
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));

        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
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
            _canvasView.StopFollowing(notify: false);
            _inspectCardScroll.Visibility = ViewStates.Gone;
            RefreshGuideCard();
            SyncCanvasViewportInsets();
            _canvasView.Invalidate();
        }));
        card.AddView(header);

        _inspectSubtitle = new TextView(this) { TextSize = 12.5f };
        _inspectSubtitle.SetTextColor(TextPrimary);
        _inspectSubtitle.SetPadding(0, Dp(3), 0, Dp(3));
        card.AddView(_inspectSubtitle);

        _inspectWhyText = new TextView(this) { TextSize = 12.0f };
        _inspectWhyText.SetTextColor(TextAccentWarm);
        _inspectWhyText.SetPadding(0, 0, 0, Dp(6));
        card.AddView(_inspectWhyText);

        _inspectMetersBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.AddView(_inspectMetersBox);

        _inspectActionsRow = MakeHorizontalRow();
        _btnInspectFollow = MakeActionChip("CA.Demo.Btn.Follow", SurfaceControl, () =>
        {
            if (_session.ActiveInspection.Kind == InspectionTargetKind.Inhabitant)
            {
                int id = _session.ActiveInspection.EntityId;
                if (_canvasView.FollowPawnId == id) _canvasView.StopFollowing(notify: true);
                else _canvasView.FollowPawn(id, zoomIn: true);
                RefreshInspectionCard();
            }
        }, 1f);
        _btnInspectCancelBuild = MakeActionChip("CA.Demo.Btn.CancelBlueprint", AccentCrisis, () =>
        {
            if (_session.ActiveInspection.Kind == InspectionTargetKind.Structure)
            {
                if (_session.CancelBlueprint(_session.ActiveInspection.EntityId))
                {
                    ShowStatusToast(_session.Localization.T(_session.LastStatusLocalizationKey));
                }

                RefreshInspectionCard(force: true);
                RefreshHud(true);
            }
        }, 1f);
        _inspectActionsRow.AddView(_btnInspectFollow);
        _inspectActionsRow.AddView(_btnInspectCancelBuild);
        card.AddView(_inspectActionsRow);

        _inspectOrderBox = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _btnOrderAuto = MakeActionChip("CA.Demo.Order.Autonomous", SurfaceControl, () => ApplyInhabitantOrder(InhabitantManualOrder.Autonomous), 1f);
        _btnOrderGather = MakeActionChip("CA.Demo.Order.FocusGather", SurfaceControl, () => ApplyInhabitantOrder(InhabitantManualOrder.FocusGather), 1f);
        _btnOrderBuild = MakeActionChip("CA.Demo.Order.FocusBuild", SurfaceControl, () => ApplyInhabitantOrder(InhabitantManualOrder.FocusBuild), 1f);
        _btnOrderRest = MakeActionChip("CA.Demo.Order.RestAndHeal", SurfaceControl, () => ApplyInhabitantOrder(InhabitantManualOrder.RestAndHeal), 1f);
        AddChipGrid(_inspectOrderBox, columns: 2, _btnOrderAuto, _btnOrderGather, _btnOrderBuild, _btnOrderRest);
        card.AddView(_inspectOrderBox);

        _inspectHistoryText = new TextView(this) { TextSize = 11.5f };
        _inspectHistoryText.SetTextColor(TextSecondary);
        _inspectHistoryText.SetPadding(0, Dp(6), 0, 0);
        card.AddView(_inspectHistoryText);

        scroll.AddView(card);
        return scroll;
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
            if (_guideStepIndex >= 3) _session.GuideCompleted = true;
            RefreshGuideCard();
        }, 1.3f);
        btnRow.AddView(_btnGuideSkip);
        btnRow.AddView(_btnGuideNext);
        card.AddView(btnRow);

        return card;
    }

    private void AdvanceGuideStepIfOn(int expectedStep)
    {
        if (!_session.GuideCompleted && _guideStepIndex == expectedStep)
        {
            _guideStepIndex++;
            if (_guideStepIndex >= 3) _session.GuideCompleted = true;
            RefreshGuideCard();
        }
    }

    private void UpdateResponsiveLayout()
    {
        int w = Resources?.DisplayMetrics?.WidthPixels ?? 1080;
        int h = Resources?.DisplayMetrics?.HeightPixels ?? 2400;
        bool landscape = w > h;

        // Re-arrange bottom dock cleanly: 1 spacious row in landscape, 2 non-clipping rows in portrait!
        _speedRow.RemoveAllViews();
        _navRow.RemoveAllViews();
        if (landscape)
        {
            _navRow.Visibility = ViewStates.Gone;
            AddToRow(_speedRow, _btnMenu, 0.95f);
            AddToRow(_speedRow, _btnPause, 0.72f);
            AddToRow(_speedRow, _btn1x, 0.72f);
            AddToRow(_speedRow, _btn2x, 0.72f);
            AddToRow(_speedRow, _btn4x, 0.72f);
            AddToRow(_speedRow, _btnCenter, 0.95f);
            AddToRow(_speedRow, _btnTabGoals, 1.0f);
            AddToRow(_speedRow, _btnTabPeople, 1.0f);
            AddToRow(_speedRow, _btnTabChronicle, 1.15f);
            AddToRow(_speedRow, _btnTabOverview, 1.05f);
            AddToRow(_speedRow, _btnTabSettings, 1.0f);
        }
        else
        {
            _navRow.Visibility = ViewStates.Visible;
            AddToRow(_speedRow, _btnMenu, 1.15f);
            AddToRow(_speedRow, _btnPause, 0.85f);
            AddToRow(_speedRow, _btn1x, 0.85f);
            AddToRow(_speedRow, _btn2x, 0.85f);
            AddToRow(_speedRow, _btn4x, 0.85f);
            AddToRow(_speedRow, _btnCenter, 1.15f);

            AddToRow(_navRow, _btnTabGoals, 1.0f);
            AddToRow(_navRow, _btnTabPeople, 1.0f);
            AddToRow(_navRow, _btnTabChronicle, 1.25f);
            AddToRow(_navRow, _btnTabOverview, 1.1f);
            AddToRow(_navRow, _btnTabSettings, 1.0f);
        }

        UpdateSheetMarginsFromMeasuredHud();
        _root.Post(() => { UpdateSheetMarginsFromMeasuredHud(); SyncCanvasViewportInsets(); });
    }

    private void UpdateSheetMarginsFromMeasuredHud()
    {
        int w = Resources?.DisplayMetrics?.WidthPixels ?? 1080;
        int h = Resources?.DisplayMetrics?.HeightPixels ?? 2400;
        bool landscape = w > h;

        int sheetWidth = landscape ? Dp(410) : ViewGroup.LayoutParams.MatchParent;
        GravityFlags gravity = landscape ? (GravityFlags.End | GravityFlags.Bottom) : GravityFlags.Bottom;
        int measuredTop = _topHud.Height > 0 ? (_topHud.Height + Dp(6)) : (landscape ? Dp(110) : Dp(138));
        int measuredBottom = _bottomBar.Height > 0 ? (_bottomBar.Height + Dp(6)) : (landscape ? Dp(82) : Dp(132));

        if (_lastAppliedSheetTop == measuredTop &&
            _lastAppliedSheetBottom == measuredBottom &&
            _lastAppliedSheetWidth == sheetWidth &&
            _lastAppliedSheetLandscape == landscape)
        {
            return;
        }

        _lastAppliedSheetTop = measuredTop;
        _lastAppliedSheetBottom = measuredBottom;
        _lastAppliedSheetWidth = sheetWidth;
        _lastAppliedSheetLandscape = landscape;

        foreach (View v in new View[] { _goalsSheet, _peopleSheet, _chronicleSheet, _overviewSheet, _settingsSheet, _savesSheet, _inspectCardScroll, _guideCard })
        {
            var lp = new FrameLayout.LayoutParams(sheetWidth, ViewGroup.LayoutParams.WrapContent, gravity);
            lp.SetMargins(Dp(10), measuredTop, Dp(10), measuredBottom);
            v.LayoutParameters = lp;
        }
    }

    private void SyncCanvasViewportInsets()
    {
        if (_canvasView is null || _topHud is null || _bottomBar is null) return;
        int w = Resources?.DisplayMetrics?.WidthPixels ?? 1080;
        int h = Resources?.DisplayMetrics?.HeightPixels ?? 2400;
        bool landscape = w > h;

        int topPx = _inMainMenu ? 0 : Math.Max(0, _topHud.Height);
        int bottomPx = _inMainMenu ? 0 : Math.Max(0, _bottomBar.Height);
        int rightPx = 0;

        if (!_inMainMenu)
        {
            if (landscape)
            {
                if (_activeSheet != ActiveSheet.None || _inspectCardScroll.Visibility == ViewStates.Visible)
                {
                    rightPx = Dp(424);
                }
            }
            else if (_inspectCardScroll.Visibility == ViewStates.Visible)
            {
                int cardH = _inspectCardScroll.Height > 0 ? _inspectCardScroll.Height : Dp(340);
                bottomPx += cardH + Dp(14);
            }
        }

        _canvasView.SetActiveViewportInsets(topPx, bottomPx, rightPx);
    }

    private void AddToRow(LinearLayout row, Button btn, float weight)
    {
        var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, weight);
        lp.SetMargins(0, 0, Dp(4), 0);
        btn.LayoutParameters = lp;
        row.AddView(btn);
    }

    private void ToggleSheet(ActiveSheet sheet)
    {
        if (_activeSheet == sheet) CloseAllSheets();
        else OpenSheet(sheet);
    }

    private void OpenSheet(ActiveSheet sheet)
    {
        _activeSheet = sheet;
        _session.ClearInspection();
        _inspectCardScroll.Visibility = ViewStates.Gone;

        _goalsSheet.Visibility = sheet == ActiveSheet.Goals ? ViewStates.Visible : ViewStates.Gone;
        _peopleSheet.Visibility = sheet == ActiveSheet.People ? ViewStates.Visible : ViewStates.Gone;
        _chronicleSheet.Visibility = sheet == ActiveSheet.Chronicle ? ViewStates.Visible : ViewStates.Gone;
        _overviewSheet.Visibility = sheet == ActiveSheet.Overview ? ViewStates.Visible : ViewStates.Gone;
        _settingsSheet.Visibility = sheet == ActiveSheet.Settings ? ViewStates.Visible : ViewStates.Gone;
        _savesSheet.Visibility = sheet == ActiveSheet.SavedWorlds ? ViewStates.Visible : ViewStates.Gone;

        bool ledgerOpen = sheet == ActiveSheet.Settings && _devDiagnosticsExpanded;
        _session.Observer.SetObserverPanelOpen(ledgerOpen);
        if (ledgerOpen) _session.Observer.RefreshInspectorIfOpen(_session.World.GameTick + 60);

        if (sheet == ActiveSheet.SavedWorlds) RefreshSavedWorldsSheet();
        if (sheet == ActiveSheet.People) RefreshPeopleSheet(force: true);
        if (sheet == ActiveSheet.Chronicle) RefreshChronicleSheet(force: true);

        RefreshGuideCard();
        SyncCanvasViewportInsets();
        RefreshHud(force: true);
    }

    private void CloseAllSheets()
    {
        _activeSheet = ActiveSheet.None;
        _goalsSheet.Visibility = ViewStates.Gone;
        _peopleSheet.Visibility = ViewStates.Gone;
        _chronicleSheet.Visibility = ViewStates.Gone;
        _overviewSheet.Visibility = ViewStates.Gone;
        _settingsSheet.Visibility = ViewStates.Gone;
        _savesSheet.Visibility = ViewStates.Gone;
        _session.Observer.SetObserverPanelOpen(false);
        RefreshGuideCard();
        SyncCanvasViewportInsets();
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
        // Hide onboarding guide whenever a sheet or inspect card is open so it NEVER occludes controls!
        if (_inMainMenu || _session.GuideCompleted || _activeSheet != ActiveSheet.None || _inspectCardScroll.Visibility == ViewStates.Visible)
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
        _btnMenu.Text = loc.T("CA.Demo.Btn.MainMenu");
        _btnMenu.ContentDescription = loc.T("CA.Demo.Btn.MainMenu");
        _btnPause.Text = "||";
        _btnPause.ContentDescription = loc.T("CA.Demo.Btn.Pause");
        _btn1x.Text = loc.T("CA.Demo.Btn.Play1x");
        _btn1x.ContentDescription = loc.T("CA.Demo.Btn.Play1x");
        _btn2x.Text = loc.T("CA.Demo.Btn.Play2x");
        _btn2x.ContentDescription = loc.T("CA.Demo.Btn.Play2x");
        _btn4x.Text = loc.T("CA.Demo.Btn.Play4x");
        _btn4x.ContentDescription = loc.T("CA.Demo.Btn.Play4x");
        _btnCenter.Text = loc.T("CA.Demo.Btn.Center");
        _btnCenter.ContentDescription = loc.T("CA.Demo.Btn.Center");

        _btnTabGoals.Text = loc.T("CA.Demo.Nav.Goals");
        _btnTabGoals.ContentDescription = loc.T("CA.Demo.Nav.Goals");
        _btnTabPeople.Text = loc.T("CA.Demo.Nav.People");
        _btnTabPeople.ContentDescription = loc.T("CA.Demo.Nav.People");
        _btnTabChronicle.Text = loc.T("CA.Demo.Nav.Chronicle");
        _btnTabChronicle.ContentDescription = loc.T("CA.Demo.Nav.Chronicle");
        _btnTabOverview.Text = loc.T("CA.Demo.Nav.Overview");
        _btnTabOverview.ContentDescription = loc.T("CA.Demo.Nav.Overview");
        _btnTabSettings.Text = loc.T("CA.Demo.Nav.Settings");
        _btnTabSettings.ContentDescription = loc.T("CA.Demo.Nav.Settings");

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

        (int day, int hour, DayTimePhase phase, _) = ColonyChronicle.ComputeCalendar(w.GameTick);
        string speedTag = _session.Speed == SimulationSpeed.Paused
            ? "||"
            : (_session.IsSpeedThrottled ? $"{(byte)_session.Speed}x ({loc.T("CA.Demo.Hud.Throttled")})" : $"{(byte)_session.Speed}x");
        string autoTag = SystemClock.UptimeMillis() < _autosaveBadgeUntilMillis ? $" · {loc.T("CA.Demo.Menu.AutosaveIndicator")}" : string.Empty;
        _calendarAndGoalText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{loc.T("CA.Demo.Hud.Day")} {day} · {hour:00}:00 ({loc.T($"CA.Demo.Phase.{phase}")}) · {speedTag}{autoTag}");

        int beds = w.CountEnclosedBeds();
        int pop = w.LivingColonistCount;
        float resDays = w.ComputeUsableFoodReserveDays();
        _coreResourcesText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{loc.T("CA.Demo.Hud.Pop")} {pop} · {loc.T("CA.Demo.Hud.ReserveDays")} {resDays:F1}{loc.T("CA.Demo.Hud.DaysShort")} · {loc.T("CA.Demo.Hud.Beds")} {beds}/{pop}");

        // Localized non-color severity tag (replaces cryptic [~]) + cached banner background (zero 240ms JNI drawable churn!)
        string severityPrefix = causal.IsCrisis ? "[!] "
            : (_session.Planner.ManualOverride.IsEmergencyStopped ? $"{loc.T("CA.Demo.BannerTag.Stop")} "
            : (_session.Speed == SimulationSpeed.Paused ? $"{loc.T("CA.Demo.BannerTag.Paused")} "
            : (causal.HasManualOverride ? $"{loc.T("CA.Demo.BannerTag.Manual")} "
            : (causal.IsBlocked ? $"{loc.T("CA.Demo.BannerTag.Warn")} " : "• "))));
        string tryText = loc.T(causal.TryingToDoKey);
        string whyText = FormatTemplate(loc.T(causal.WhyNowKey), causal.WhyParamA, causal.WhyParamB);
        string stateText = FormatTemplate(loc.T(causal.StatusOrBlockerKey), causal.ProgressPercent, 0);
        _causalBannerText.Text = $"{severityPrefix}{tryText} — {whyText} · {stateText}";
        _calendarAndGoalText.ContentDescription = $"{_calendarAndGoalText.Text}. {loc.T("CA.Demo.Nav.Goals")}";
        _coreResourcesText.ContentDescription = $"{_coreResourcesText.Text}. {loc.T("CA.Demo.Nav.Overview")}";
        _causalBannerText.ContentDescription = $"{_causalBannerText.Text}. {loc.T("CA.Demo.Nav.Overview")}";

        Color bannerBg = causal.IsCrisis ? Color.Argb(228, 122, 42, 38)
            : (causal.IsBlocked ? Color.Argb(228, 114, 78, 34) : SurfaceControl);
        Color bannerStroke = causal.IsCrisis ? AccentCrisis
            : (causal.IsBlocked || causal.HasManualOverride ? AccentGold : BorderSubtle);
        if (_lastBannerBgArgb != bannerBg.ToArgb() || _lastBannerStrokeArgb != bannerStroke.ToArgb())
        {
            _lastBannerBgArgb = bannerBg.ToArgb();
            _lastBannerStrokeArgb = bannerStroke.ToArgb();
            _causalBannerText.Background = MakeRoundedBackground(bannerBg, bannerStroke, 10);
        }

        if (_showDevTelemetryStrip)
        {
            StandaloneTelemetrySample t = _session.CaptureTelemetrySample();
            _devTelemetryStrip.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"[{t.SourceClassification}]  {t.MeasuredFps:F0} FPS ({t.LastFrameMs:F0} ms) · {t.MeasuredSimTps:F0} TPS ({t.EffectiveSpeedRatio * 100:F0}%) · Tick {t.LastSimTickMs:F2} ms · Planner {t.LastPlannerStepMs:F2} ms");
        }

        StyleButton(_btnMenu, SurfaceControlMuted, false);
        StyleButton(_btnCenter, SurfaceControlMuted, false);
        StyleButton(_btnPause, _session.Speed == SimulationSpeed.Paused ? AccentGold : SurfaceControlMuted, _session.Speed == SimulationSpeed.Paused);
        StyleButton(_btn1x, _session.Speed == SimulationSpeed.Normal1x ? AccentMoss : SurfaceControlMuted, _session.Speed == SimulationSpeed.Normal1x);
        StyleButton(_btn2x, _session.Speed == SimulationSpeed.Fast2x ? AccentMoss : SurfaceControlMuted, _session.Speed == SimulationSpeed.Fast2x);
        StyleButton(_btn4x, _session.Speed == SimulationSpeed.Ultra4x ? AccentMoss : SurfaceControlMuted, _session.Speed == SimulationSpeed.Ultra4x);

        StyleButton(_btnTabGoals, _activeSheet == ActiveSheet.Goals ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.Goals);
        StyleButton(_btnTabPeople, _activeSheet == ActiveSheet.People ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.People);
        StyleButton(_btnTabChronicle, _activeSheet == ActiveSheet.Chronicle ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.Chronicle);
        StyleButton(_btnTabOverview, _activeSheet == ActiveSheet.Overview ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.Overview);
        StyleButton(_btnTabSettings, _activeSheet == ActiveSheet.Settings ? AccentMoss : SurfaceControl, _activeSheet == ActiveSheet.Settings);

        if (_activeSheet == ActiveSheet.Goals || force) RefreshGoalsSheetState(in causal);
        if (_activeSheet == ActiveSheet.People) RefreshPeopleSheet(force);
        else if (_activeSheet == ActiveSheet.Chronicle) RefreshChronicleSheet(force: false);
        else if (_activeSheet == ActiveSheet.Overview) RefreshOverviewSheet(in causal);
        else if (_activeSheet == ActiveSheet.Settings) RefreshSettingsSheet();
        else if (_inspectCardScroll.Visibility == ViewStates.Visible || force) RefreshInspectionCard(force);
    }

    private void RefreshGoalsSheetState(in ColonyCausalSummary causal)
    {
        StandaloneLocalizationProvider loc = _session.Localization;
        string tryText = loc.T(causal.TryingToDoKey);
        string whyText = FormatTemplate(loc.T(causal.WhyNowKey), causal.WhyParamA, causal.WhyParamB);
        string stateText = FormatTemplate(loc.T(causal.StatusOrBlockerKey), causal.ProgressPercent, 0);
        _goalsActiveProjectText.Text = $"{tryText} — {whyText}\n{stateText}";

        bool isMil = _session.Planner.Policy.PrimaryProfile == ProfileId.MilitaryPower;
        _goalsDescText.Text = loc.T(isMil ? "CA.Demo.Goal.MilitaryDesc" : "CA.Demo.Goal.SurvivalDesc");
        StyleButton(_btnGoalSurvival, !isMil ? AccentMoss : SurfaceControl, !isMil);
        StyleButton(_btnGoalMilitary, isMil ? AccentGold : SurfaceControl, isMil);

        AutonomyOperatingMode m = _session.Planner.Policy.Mode;
        StyleButton(_btnModeObserver, m == AutonomyOperatingMode.Observer ? AccentMoss : SurfaceControl, m == AutonomyOperatingMode.Observer);
        StyleButton(_btnModeAssisted, m == AutonomyOperatingMode.Assisted ? AccentGold : SurfaceControl, m == AutonomyOperatingMode.Assisted);
        StyleButton(_btnModeClassic, m == AutonomyOperatingMode.Classic ? BorderSubtle : SurfaceControl, m == AutonomyOperatingMode.Classic);
        StyleButton(_btnModeExperimenter, m == AutonomyOperatingMode.Experimenter ? AccentGold : SurfaceControl, m == AutonomyOperatingMode.Experimenter);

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

    private void RefreshPeopleSheet(bool force)
    {
        long now = SystemClock.UptimeMillis();
        if (!force && (now - _lastPeopleRefreshMillis) < 900L) return;
        _lastPeopleRefreshMillis = now;

        _peopleListContainer.RemoveAllViews();
        StandaloneLocalizationProvider loc = _session.Localization;
        IReadOnlyList<Inhabitant2D> pawns = _session.World.Inhabitants;

        bool anyDead = false;
        for (int i = 0; i < pawns.Count; i++)
        {
            Inhabitant2D p = pawns[i];
            if (!p.IsLiving) { anyDead = true; continue; }

            var row = new LinearLayout(this) { Orientation = Orientation.Vertical };
            row.SetMinimumHeight(Dp(56));
            row.SetPadding(Dp(12), Dp(9), Dp(12), Dp(9));
            Color border = p.IsBleedingCritically ? AccentCrisis
                : (p.TicksWithoutFood >= SimulationCatalog.StarvationDamageGraceTicks ? AccentGold : BorderSubtle);
            row.Background = MakeRoundedBackground(SurfaceControlMuted, border, 10);
            var rlp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            rlp.BottomMargin = Dp(7);
            row.LayoutParameters = rlp;

            string alertBadge = p.IsBleedingCritically ? $" [!] {loc.T("CA.Demo.Inspect.Bleeding")}"
                : (p.TicksWithoutFood >= SimulationCatalog.StarvationDamageGraceTicks ? $" [!] {loc.T("CA.Demo.Inspect.Starving")}" : string.Empty);
            string traits = $"{loc.TGender($"CA.Trait.{p.TraitPrimary}", p.IsFemale)}, {loc.TGender($"CA.Trait.{p.TraitSecondary}", p.IsFemale)}";
            var head = new TextView(this)
            {
                Text = $"{p.GetLocalizedName(loc.CurrentLanguageCode)} · {loc.T(p.RoleTitleKey)} ({traits}){alertBadge}",
                TextSize = 13.5f,
            };
            head.SetTextColor(p.IsBleedingCritically ? TextCrisisLight : TextAccentWarm);
            head.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            row.AddView(head);

            var task = new TextView(this)
            {
                Text = $"{loc.T($"CA.Demo.Activity.{p.Activity}")} — {loc.T(p.SelectionReasonKey)}",
                TextSize = 12.0f,
            };
            task.SetTextColor(TextPrimary);
            row.AddView(task);

            var stats = new TextView(this)
            {
                Text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{loc.T("CA.Demo.Inspect.Health")} {(int)(p.Health * 100)}% · {loc.T("CA.Demo.Inspect.Hunger")} {(int)(p.Hunger * 100)}% · {loc.T("CA.Demo.Inspect.Energy")} {(int)(p.Energy * 100)}%"),
                TextSize = 11.5f,
            };
            stats.SetTextColor(TextSecondary);
            row.AddView(stats);

            int capturedId = p.PawnId;
            row.ContentDescription = $"{head.Text}. {task.Text}. {stats.Text}";
            row.Click += (_, _) =>
            {
                Inhabitant2D? live = _session.World.FindInhabitantById(capturedId);
                if (live is null || !live.IsLiving) return;
                CloseAllSheets();
                _session.InspectEntity(InspectionTargetKind.Inhabitant, live.PawnId, live.X, live.Y);
                _canvasView.FollowPawn(live.PawnId, zoomIn: true);
                AdvanceGuideStepIfOn(0);
                RefreshInspectionCard(force: true);
                RefreshGuideCard();
                SyncCanvasViewportInsets();
            };

            _peopleListContainer.AddView(row);
        }

        if (anyDead)
        {
            var fallenHdr = new TextView(this) { Text = loc.T("CA.Demo.People.FallenHeader"), TextSize = 12.5f };
            fallenHdr.SetTextColor(TextCrisisLight);
            fallenHdr.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            fallenHdr.SetPadding(0, Dp(8), 0, Dp(4));
            _peopleListContainer.AddView(fallenHdr);

            for (int i = 0; i < pawns.Count; i++)
            {
                Inhabitant2D p = pawns[i];
                if (p.IsLiving) continue;
                var deadTv = new TextView(this)
                {
                    Text = $"† {p.GetLocalizedName(loc.CurrentLanguageCode)} ({loc.T(p.RoleTitleKey)}) — {loc.TGender(p.SelectionReasonKey, p.IsFemale)} ({ColonyChronicle.FormatTimestamp(p.DeathTick, loc)})",
                    TextSize = 12.0f,
                };
                deadTv.SetTextColor(TextSecondary);
                deadTv.SetPadding(Dp(6), Dp(4), Dp(6), Dp(4));
                _peopleListContainer.AddView(deadTv);
            }
        }
    }

    private void RefreshChronicleSheet(bool force)
    {
        StyleButton(_btnChronRecent, !_showDurableMilestonesTab ? AccentMoss : SurfaceControl, !_showDurableMilestonesTab);
        StyleButton(_btnChronMilestones, _showDurableMilestonesTab ? AccentGold : SurfaceControl, _showDurableMilestonesTab);

        IReadOnlyList<ChronicleEntry> entries = _showDurableMilestonesTab
            ? _session.Chronicle.DurableMilestones
            : _session.Chronicle.Entries;
        int lastId = entries.Count > 0 ? entries[entries.Count - 1].Id : -1;
        string lang = _session.Localization.CurrentLanguageCode;
        if (!force &&
            _renderedChronicleCount == entries.Count &&
            _renderedChronicleLastId == lastId &&
            _renderedChronicleMode == _showDurableMilestonesTab &&
            string.Equals(_renderedChronicleLang, lang, StringComparison.Ordinal))
        {
            return;
        }

        _renderedChronicleCount = entries.Count;
        _renderedChronicleLastId = lastId;
        _renderedChronicleMode = _showDurableMilestonesTab;
        _renderedChronicleLang = lang;
        _chronicleListContainer.RemoveAllViews();

        if (entries.Count == 0)
        {
            var empty = new TextView(this) { Text = _session.Localization.T("CA.Demo.Chronicle.Empty"), TextSize = 12.5f };
            empty.SetTextColor(TextSecondary);
            _chronicleListContainer.AddView(empty);
            return;
        }

        int maxShown = _showDurableMilestonesTab ? ColonyChronicle.MaxDurableMilestones : ColonyChronicle.MaxEntries;
        int shown = 0;
        for (int i = entries.Count - 1; i >= 0 && shown < maxShown; i--, shown++)
        {
            ChronicleEntry entry = entries[i];
            Color accent = entry.Priority switch
            {
                ChroniclePriority.Critical => AccentCrisis,
                ChroniclePriority.Milestone => AccentGold,
                ChroniclePriority.Action => AccentMoss,
                _ => BorderSubtle,
            };
            string badge = entry.Priority switch
            {
                ChroniclePriority.Critical => "[!] ",
                ChroniclePriority.Milestone => "★ ",
                ChroniclePriority.Action => "• ",
                _ => string.Empty,
            };

            var row = new LinearLayout(this) { Orientation = Orientation.Vertical };
            row.SetMinimumHeight(Dp(48));
            row.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
            row.Background = MakeRoundedBackground(SurfaceControlMuted, accent, 10);
            var rlp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            rlp.BottomMargin = Dp(6);
            row.LayoutParameters = rlp;

            string ts = ColonyChronicle.FormatTimestamp(entry.GameTick, _session.Localization);
            string body = ColonyChronicle.FormatEntryText(entry, _session.Localization);
            Color timestampColor = entry.Priority switch
            {
                ChroniclePriority.Critical => TextCrisisLight,
                ChroniclePriority.Milestone => TextAccentWarm,
                ChroniclePriority.Action => TextPositiveLight,
                _ => TextSecondary,
            };
            var timeTv = new TextView(this) { Text = $"{badge}{ts}", TextSize = 11.0f };
            timeTv.SetTextColor(timestampColor);
            timeTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            row.AddView(timeTv);

            var bodyTv = new TextView(this) { Text = body, TextSize = 12.5f };
            bodyTv.SetTextColor(TextPrimary);
            row.AddView(bodyTv);

            row.ContentDescription = $"{badge}{ts}. {body}";
            row.Click += (_, _) =>
            {
                ChronicleFocusResolution focus = ColonyChronicle.ResolveFocusTarget(entry, _session.World);
                CloseAllSheets();
                _canvasView.FocusOnWorldTile(focus.FocusX, focus.FocusY, zoomInSlightly: true);
                if (focus.EntityExists && focus.TargetKind != InspectionTargetKind.None)
                {
                    _session.InspectEntity(focus.TargetKind, focus.TargetEntityId, focus.FocusX, focus.FocusY);
                    RefreshInspectionCard(force: true);
                    RefreshGuideCard();
                    SyncCanvasViewportInsets();
                }
                else if (focus.FallbackToLastKnownLocation)
                {
                    ShowStatusToast(_session.Localization.T("CA.Demo.Status.EntityGoneFallback"));
                }
            };

            _chronicleListContainer.AddView(row);
        }
    }

    private void RefreshSavedWorldsSheet()
    {
        _savesListContainer.RemoveAllViews();
        StandaloneLocalizationProvider loc = _session.Localization;

        string? autoPath = TryGetAutoSavePath();
        if (string.IsNullOrEmpty(autoPath))
        {
            var errTv = new TextView(this) { Text = loc.T("CA.Demo.Status.StorageUnavailable"), TextSize = 13.0f };
            errTv.SetTextColor(TextCrisisLight);
            _savesListContainer.AddView(errTv);
            return;
        }

        // Autosave read-only load card
        AddSaveSlotCard(loc.T("CA.Demo.Menu.AutosaveLabel"), StandaloneColonySession.InspectSaveSlot("autosave", autoPath), allowSaveInto: false);

        // 3 Manual Save Slots with explicit dark overwrite confirmation
        for (int i = 0; i < ManualSlotFiles.Length; i++)
        {
            string? slotPath = TryGetManualSlotPath(i);
            if (string.IsNullOrEmpty(slotPath)) continue;
            string label = loc.T("CA.Demo.Menu.SlotLabel").Replace("{0}", (i + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            AddSaveSlotCard(label, StandaloneColonySession.InspectSaveSlot($"slot_{i + 1}", slotPath), allowSaveInto: true);
        }
    }

    private void AddSaveSlotCard(string title, SaveSlotSummary summary, bool allowSaveInto)
    {
        StandaloneLocalizationProvider loc = _session.Localization;
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        card.Background = MakeRoundedBackground(SurfaceControlMuted, summary.IsCorrupted ? AccentCrisis : BorderSubtle, 10);
        var clp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        clp.BottomMargin = Dp(8);
        card.LayoutParameters = clp;

        var titleTv = new TextView(this) { Text = title, TextSize = 14.0f };
        titleTv.SetTextColor(TextAccentWarm);
        titleTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        card.AddView(titleTv);

        string meta = !summary.Exists
            ? loc.T("CA.Demo.Menu.EmptySlot")
            : (summary.IsCorrupted ? $"[!] {loc.T("CA.Demo.Menu.CorruptedSlot")}" : FormatSlotMeta(summary));
        var metaTv = new TextView(this) { Text = meta, TextSize = 12.0f };
        metaTv.SetTextColor(summary.IsCorrupted ? TextCrisisLight : TextSecondary);
        metaTv.SetPadding(0, Dp(2), 0, Dp(8));
        card.AddView(metaTv);

        var row = MakeHorizontalRow();
        if (allowSaveInto)
        {
            var btnSave = MakeLiteralButton(loc.T("CA.Demo.Btn.Save"), AccentMoss, () =>
            {
                if (summary.Exists)
                {
                    ConfirmOverwriteSlot(summary.FilePath);
                }
                else
                {
                    TryManualSaveWithFeedback(summary.FilePath);
                    RefreshSavedWorldsSheet();
                    RefreshHud(true);
                }
            }, 1f);
            btnSave.ContentDescription = loc.T("CA.Demo.A11y.SaveSlotBtnFmt").Replace("{0}", title, StringComparison.Ordinal);
            row.AddView(btnSave);
        }

        if (summary.Exists && !summary.IsCorrupted)
        {
            var btnLoad = MakeLiteralButton(loc.T("CA.Demo.Btn.Load"), SurfaceControl, () =>
            {
                if (_session.TryLoadFromFileWithBackupFallback(summary.FilePath, out bool fromBak))
                {
                    RefreshAllLocalizedText();
                    _canvasView.CenterOnSettlement();
                    CloseAllSheets();
                    ShowStatusToast(loc.T(fromBak ? "CA.Demo.Status.LoadedFromBackup" : _session.LastStatusLocalizationKey));
                    RefreshHud(true);
                }
                else
                {
                    ShowStatusToast(loc.T("CA.Demo.Status.CorruptedSave"));
                }
            }, 1f);
            btnLoad.ContentDescription = loc.T("CA.Demo.A11y.LoadSlotBtnFmt").Replace("{0}", title, StringComparison.Ordinal);
            row.AddView(btnLoad);
        }

        card.AddView(row);
        _savesListContainer.AddView(card);
    }

    private void ConfirmOverwriteSlot(string targetPath)
    {
        StandaloneLocalizationProvider loc = _session.Localization;
        var builder = new AlertDialog.Builder(this, Android.Resource.Style.ThemeDeviceDefaultDialogAlert);
        builder.SetTitle(loc.T("CA.Demo.Menu.OverwriteTitle"));
        builder.SetMessage(loc.T("CA.Demo.Menu.OverwriteBody"));
        builder.SetPositiveButton(loc.T("CA.Demo.Menu.Confirm"), (_, _) =>
        {
            TryManualSaveWithFeedback(targetPath);
            RefreshSavedWorldsSheet();
            RefreshHud(true);
        });
        builder.SetNegativeButton(loc.T("CA.Demo.Menu.Cancel"), (_, _) => { });
        builder.Show();
    }

    private string FormatSlotMeta(SaveSlotSummary s)
    {
        string legacyTag = s.SchemaVersion == SettlementSaveDocument.LegacySchemaVersionV1 ? " [v1]" : string.Empty;
        if (s.LivingColonists == s.TotalColonists)
        {
            return _session.Localization.T("CA.Demo.Menu.SlotMetaAllAliveFmt")
                .Replace("{0}", s.DayNumber.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{1}", s.LivingColonists.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{2}", s.ReserveDays.ToString("F1", CultureInfo.InvariantCulture), StringComparison.Ordinal) + legacyTag;
        }

        return _session.Localization.T("CA.Demo.Menu.SlotMetaFmt")
            .Replace("{0}", s.DayNumber.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{1}", s.LivingColonists.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{2}", s.TotalColonists.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{3}", s.ReserveDays.ToString("F1", CultureInfo.InvariantCulture), StringComparison.Ordinal) + legacyTag;
    }

    private void RefreshOverviewSheet(in ColonyCausalSummary causal)
    {
        StandaloneLocalizationProvider loc = _session.Localization;
        ColonySettlement2D w = _session.World;
        _overviewQ1.Text = $"{loc.T(causal.ActiveGoalTitleKey)} → {loc.T(causal.TryingToDoKey)}";
        _overviewQ2.Text = FormatTemplate(loc.T(causal.WhyNowKey), causal.WhyParamA, causal.WhyParamB);
        _overviewQ3.Text = loc.T("CA.Demo.Overview.WorkersFmt")
            .Replace("{0}", causal.WorkersBuilding.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{1}", causal.WorkersGathering.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{2}", causal.WorkersFarming.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{3}", causal.WorkersCooking.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{4}", causal.WorkersEmergency.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{5}", causal.WorkersResting.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        _overviewQ4.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{FormatTemplate(loc.T(causal.StatusOrBlockerKey), causal.ProgressPercent, 0)}\n" +
            $"{loc.T("CA.Demo.Hud.Meals")}: {w.CookedMeals} · {loc.T("CA.Demo.Hud.RawFood")}: {w.RawFoodPortions} ({w.ComputeUsableFoodReserveDays():F1}{loc.T("CA.Demo.Hud.DaysShort")}) · " +
            $"{loc.T("CA.Demo.Hud.Wood")}: {w.WoodStockpile} · {loc.T("CA.Demo.Hud.Stone")}: {w.StoneStockpile} · {loc.T("CA.Demo.Hud.Med")}: {w.MedicineUnits}");

        bool canRelease = causal.HasManualOverride || _session.Planner.ManualOverride.IsEmergencyStopped;
        _btnOverviewReleaseOverride.Visibility = canRelease ? ViewStates.Visible : ViewStates.Gone;
    }

    private void RefreshSettingsSheet()
    {
        bool isRu = _session.Localization.IsRussian;
        StyleButton(_btnSettingsLangEn, !isRu ? AccentMoss : SurfaceControl, !isRu);
        StyleButton(_btnSettingsLangRu, isRu ? AccentMoss : SurfaceControl, isRu);

        AndroidPerformanceProfile pp = _session.Performance.SelectedProfile;
        StyleButton(_btnPerfEconomy, pp == AndroidPerformanceProfile.Economy ? AccentMoss : SurfaceControl, pp == AndroidPerformanceProfile.Economy);
        StyleButton(_btnPerfBalanced, pp == AndroidPerformanceProfile.Balanced ? AccentMoss : SurfaceControl, pp == AndroidPerformanceProfile.Balanced);
        StyleButton(_btnPerfSimPriority, pp == AndroidPerformanceProfile.SimulationPriority ? AccentMoss : SurfaceControl, pp == AndroidPerformanceProfile.SimulationPriority);
        StyleButton(_btnPerfAdaptive, pp == AndroidPerformanceProfile.Adaptive ? AccentMoss : SurfaceControl, pp == AndroidPerformanceProfile.Adaptive);

        SettlementPreset pr = _session.World.Preset;
        StyleButton(_btnPreset6, pr == SettlementPreset.Starter6 ? AccentGold : SurfaceControl, pr == SettlementPreset.Starter6);
        StyleButton(_btnPreset15, pr == SettlementPreset.Town15 ? AccentGold : SurfaceControl, pr == SettlementPreset.Town15);
        StyleButton(_btnPreset30, pr == SettlementPreset.Large30 ? AccentGold : SurfaceControl, pr == SettlementPreset.Large30);
        StyleButton(_btnPreset50, pr == SettlementPreset.Stress50 ? AccentGold : SurfaceControl, pr == SettlementPreset.Stress50);

        StyleButton(_btnToggleDevHud, _showDevTelemetryStrip ? AccentMoss : SurfaceControl, _showDevTelemetryStrip);
        StyleButton(_btnToggleDevGrid, _canvasView.ShowTileGridOverlay ? AccentMoss : SurfaceControl, _canvasView.ShowTileGridOverlay);

        if (!_devDiagnosticsExpanded) return;

        StandaloneTelemetrySample t = _session.CaptureTelemetrySample();
        _devTelemetryDetailText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"[{t.SourceClassification}]\n" +
            $"FPS: {t.MeasuredFps:F1} (cap {t.TargetFpsCap}) · Frame: {t.LastFrameMs:F1} ms · Sim TPS: {t.MeasuredSimTps:F1} ({t.EffectiveSpeedRatio * 100:F0}%)\n" +
            $"Tick: {t.LastSimTickMs:F2} ms · Planner: {t.LastPlannerStepMs:F2} ms · Map: {_session.World.MapWidth}x{_session.World.MapHeight} · Jobs: {_session.World.Jobs.TotalJobsCompleted}");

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

    private void RefreshInspectionCard(bool force = true)
    {
        if (!force)
        {
            long now = SystemClock.UptimeMillis();
            if ((now - _lastInspectRefreshMillis) < 480L) return;
        }

        _lastInspectRefreshMillis = SystemClock.UptimeMillis();

        if (_inMainMenu || _activeSheet != ActiveSheet.None)
        {
            _inspectCardScroll.Visibility = ViewStates.Gone;
            return;
        }

        SettlementInspectionTarget target = _session.ActiveInspection;
        if (target.Kind == InspectionTargetKind.None)
        {
            _inspectCardScroll.Visibility = ViewStates.Gone;
            return;
        }

        ColonySettlement2D w = _session.World;
        StandaloneLocalizationProvider loc = _session.Localization;
        _inspectMetersBox.RemoveAllViews();
        _inspectWhyText.Visibility = ViewStates.Gone;
        _inspectActionsRow.Visibility = ViewStates.Gone;
        _btnInspectFollow.Visibility = ViewStates.Gone;
        _btnInspectCancelBuild.Visibility = ViewStates.Gone;
        _inspectOrderBox.Visibility = ViewStates.Gone;
        _inspectHistoryText.Visibility = ViewStates.Gone;

        switch (target.Kind)
        {
            case InspectionTargetKind.Inhabitant:
            {
                Inhabitant2D? p = w.FindInhabitantById(target.EntityId);
                if (p is null) { _inspectCardScroll.Visibility = ViewStates.Gone; return; }

                string statusFlag = !p.IsLiving ? $" [{loc.TGender("CA.Demo.Inspect.Deceased", p.IsFemale)}]"
                    : (p.IsBleedingCritically ? $" [!] [{loc.T("CA.Demo.Inspect.Bleeding")}]"
                    : (p.TicksWithoutFood >= SimulationCatalog.StarvationDamageGraceTicks ? $" [!] [{loc.T("CA.Demo.Inspect.Starving")}]" : string.Empty));
                _inspectTitle.Text = $"{p.GetLocalizedName(loc.CurrentLanguageCode)} · {loc.T(p.RoleTitleKey)}{statusFlag}";

                string traits = $"{loc.TGender($"CA.Trait.{p.TraitPrimary}", p.IsFemale)}, {loc.TGender($"CA.Trait.{p.TraitSecondary}", p.IsFemale)}";
                string topSkills = FormatTopSkillsLocalized(p.Skills, loc);
                string targetLabel = ResolveJobTargetLabel(w, p, loc);
                string cargo = p.CarriedAmount > 0 ? $" · {loc.T("CA.Demo.Inspect.Cargo")}: {loc.T($"CA.Demo.Cargo.{p.CarriedCargo}")} ({p.CarriedAmount})" : string.Empty;
                string targetPart = string.IsNullOrEmpty(targetLabel) ? string.Empty : $" · {loc.T("CA.Demo.Inspect.Target")}: {targetLabel}";
                _inspectSubtitle.Text = $"{loc.T($"CA.Demo.Activity.{p.Activity}")}{targetPart}{cargo}\n{loc.T("CA.Demo.Inspect.Traits")}: {traits} · {topSkills}";

                _inspectWhyText.Text = $"{loc.T("CA.Demo.Inspect.Why")}: {loc.TGender(p.SelectionReasonKey, p.IsFemale)}";
                _inspectWhyText.Visibility = ViewStates.Visible;

                if (p.TaskProgress > 0.01f && p.Activity is not (InhabitantActivity.Idle or InhabitantActivity.Resting))
                {
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Progress"), p.TaskProgress, AccentGold);
                }

                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Health"), p.Health, p.IsBleedingCritically || p.Health < 0.45f ? AccentCrisis : AccentMoss);
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Hunger"), p.Hunger, p.Hunger < 0.35f ? AccentGold : AccentMoss);
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Energy"), p.Energy, p.Energy < 0.30f ? AccentGold : Color.Rgb(108, 152, 168));
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Mood"), p.Mood, Color.Rgb(118, 148, 174));

                if (p.IsLiving)
                {
                    bool following = _canvasView.FollowPawnId == p.PawnId;
                    _btnInspectFollow.Text = loc.T(following ? "CA.Demo.Btn.StopFollow" : "CA.Demo.Btn.Follow");
                    StyleButton(_btnInspectFollow, following ? AccentGold : SurfaceControl, following);
                    _btnInspectFollow.Visibility = ViewStates.Visible;
                    _inspectActionsRow.Visibility = ViewStates.Visible;

                    StyleButton(_btnOrderAuto, p.ManualOrder == InhabitantManualOrder.Autonomous ? AccentMoss : SurfaceControl, p.ManualOrder == InhabitantManualOrder.Autonomous);
                    StyleButton(_btnOrderGather, p.ManualOrder == InhabitantManualOrder.FocusGather ? AccentGold : SurfaceControl, p.ManualOrder == InhabitantManualOrder.FocusGather);
                    StyleButton(_btnOrderBuild, p.ManualOrder == InhabitantManualOrder.FocusBuild ? AccentGold : SurfaceControl, p.ManualOrder == InhabitantManualOrder.FocusBuild);
                    StyleButton(_btnOrderRest, p.ManualOrder == InhabitantManualOrder.RestAndHeal ? AccentGold : SurfaceControl, p.ManualOrder == InhabitantManualOrder.RestAndHeal);
                    _inspectOrderBox.Visibility = ViewStates.Visible;
                }

                if (p.PersonalHistory.Count > 0)
                {
                    var hb = new StringBuilder();
                    hb.Append(loc.T("CA.Demo.Inspect.History")).Append(": ");
                    int start = Math.Max(0, p.PersonalHistory.Count - 2);
                    for (int i = p.PersonalHistory.Count - 1; i >= start; i--)
                    {
                        PersonalHistoryEntry h = p.PersonalHistory[i];
                        string pName = loc.IsRussian && !string.IsNullOrEmpty(h.PartnerNameRu) ? h.PartnerNameRu : h.PartnerNameEn;
                        string txt = loc.TGender(h.EventKey, p.IsFemale)
                            .Replace("{0}", h.ParamA.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                            .Replace("{name}", pName, StringComparison.Ordinal);
                        if (i < p.PersonalHistory.Count - 1) hb.Append(" · ");
                        hb.Append(txt);
                    }

                    _inspectHistoryText.Text = hb.ToString();
                    _inspectHistoryText.Visibility = ViewStates.Visible;
                }

                _inspectCardScroll.Visibility = ViewStates.Visible;
                break;
            }

            case InspectionTargetKind.Structure:
            {
                Structure2D? s = w.FindStructureById(target.EntityId);
                if (s is null) { _inspectCardScroll.Visibility = ViewStates.Gone; return; }
                string sName = loc.T($"CA.Demo.Structure.{s.Kind}");
                _inspectTitle.Text = s.IsBlueprint ? $"{sName} ({loc.T("CA.Demo.Structure.Blueprint")})" : sName;

                if (s.IsBlueprint)
                {
                    _inspectSubtitle.Text = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{loc.T("CA.Demo.Inspect.Materials")}: {loc.T("CA.Demo.Hud.Wood")} {s.DeliveredWood}/{s.RequiredWood} · {loc.T("CA.Demo.Hud.Stone")} {s.DeliveredStone}/{s.RequiredStone}");
                    float matRatio = (s.DeliveredWood + s.DeliveredStone) / (float)Math.Max(1, s.RequiredWood + s.RequiredStone);
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Materials"), matRatio, AccentMoss);
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Progress"), s.BuildProgress, AccentGold);
                    _btnInspectCancelBuild.Visibility = ViewStates.Visible;
                    _inspectActionsRow.Visibility = ViewStates.Visible;
                }
                else if (s.Kind == StructureKind.StockpileDepot)
                {
                    string resTag = loc.T("CA.Demo.Inspect.ReservedTag");
                    _inspectSubtitle.Text = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{loc.T("CA.Demo.Hud.Meals")}: {w.CookedMeals} · {loc.T("CA.Demo.Hud.RawFood")}: {w.RawFoodPortions} ({w.ComputeUsableFoodReserveDays():F1}{loc.T("CA.Demo.Hud.DaysShort")})\n" +
                        $"{loc.T("CA.Demo.Hud.Wood")}: {w.WoodStockpile} (+{w.Ledger.GetReserved(ResourceKind.Wood)} {resTag}) · {loc.T("CA.Demo.Hud.Stone")}: {w.StoneStockpile} (+{w.Ledger.GetReserved(ResourceKind.Stone)} {resTag}) · {loc.T("CA.Demo.Hud.Med")}: {w.MedicineUnits}");
                }
                else if (s.Kind == StructureKind.HearthKitchen)
                {
                    int used = w.Jobs.CountReservations(JobReservationSlotKind.Workstation, s.Id);
                    string recipe = FormatTemplate(loc.T("CA.Demo.Inspect.HearthRecipeFmt"), used, SimulationCatalog.HearthWorkstationSlots);
                    _inspectSubtitle.Text = $"{recipe}\n{loc.T("CA.Demo.Hud.Meals")}: {w.CookedMeals} · {loc.T("CA.Demo.Hud.RawFood")}: {w.RawFoodPortions}";
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Status"), s.Integrity, AccentMoss);
                }
                else if (s.Kind == StructureKind.CropPlot)
                {
                    string cropState = !s.IsSown ? loc.T("CA.Demo.Inspect.Unsown")
                        : (s.GrowthProgress >= 0.94f ? loc.T("CA.Demo.Inspect.Ripe") : loc.T("CA.Demo.Inspect.Growing"));
                    _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Status")}: {cropState} ({(int)(s.GrowthProgress * 100f)}%)";
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Progress"), s.GrowthProgress, s.GrowthProgress >= 0.94f ? AccentGold : AccentMoss);
                }
                else if (s.Kind == StructureKind.ShelterCabin)
                {
                    int sleepers = w.Jobs.CountReservations(JobReservationSlotKind.BedSlot, s.Id);
                    int cap = SimulationCatalog.GetStructureSpec(StructureKind.ShelterCabin).BedCapacity;
                    _inspectSubtitle.Text = $"{loc.T("CA.Demo.Hud.Beds")}: {FormatTemplate(loc.T("CA.Demo.Inspect.Occupied"), sleepers, cap)}";
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Status"), s.Integrity, AccentMoss);
                }
                else if (s.Kind == StructureKind.MedicalTent)
                {
                    int patients = w.Jobs.CountReservations(JobReservationSlotKind.BedSlot, s.Id);
                    _inspectSubtitle.Text = loc.T("CA.Demo.Inspect.MedicalInfoFmt")
                        .Replace("{0}", w.MedicineUnits.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                        .Replace("{1}", w.CountBleedingColonists().ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                        .Replace("{2}", patients.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Status"), s.Integrity, AccentMoss);
                }
                else if (s.Kind == StructureKind.Watchtower)
                {
                    int defPct = (int)MathF.Round(w.ComputePerimeterDefenseReadiness() * 100f);
                    _inspectSubtitle.Text = FormatTemplate(loc.T("CA.Demo.Inspect.TowerInfoFmt"), defPct, w.CountCompletedWatchtowers());
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Hud.Defense"), w.ComputePerimeterDefenseReadiness(), AccentGold);
                }
                else
                {
                    _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Status")}: {(int)(s.Integrity * 100f)}%";
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Status"), s.Integrity, AccentMoss);
                }

                _inspectCardScroll.Visibility = ViewStates.Visible;
                break;
            }

            case InspectionTargetKind.ResourceNode:
            {
                ResourceNode2D? n = w.FindResourceNodeById(target.EntityId);
                if (n is null) { _inspectCardScroll.Visibility = ViewStates.Gone; return; }
                _inspectTitle.Text = loc.T($"CA.Demo.Resource.{n.Kind}");
                if (n.IsDepleted)
                {
                    _inspectSubtitle.Text = n.Kind == ResourceNodeKind.StoneBoulder
                        ? loc.T("CA.Demo.Resource.DepletedFinite")
                        : FormatTemplate(loc.T("CA.Demo.Resource.Regrowing"), (int)MathF.Round(n.RegrowthProgress * 100f), 0);
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Progress"), n.Kind == ResourceNodeKind.StoneBoulder ? 0f : n.RegrowthProgress, AccentGold);
                }
                else
                {
                    _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Yield")}: {n.RemainingYield}/{n.MaxYield}";
                    AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Yield"), n.MaxYield > 0 ? (float)n.RemainingYield / n.MaxYield : 0f, AccentMoss);
                }

                _inspectCardScroll.Visibility = ViewStates.Visible;
                break;
            }

            case InspectionTargetKind.FireHazard:
            {
                FireHazard2D? f = w.FindFireById(target.EntityId);
                if (f is null) { _inspectCardScroll.Visibility = ViewStates.Gone; return; }
                _inspectTitle.Text = loc.T("CA.Demo.Entity.FireHazard");
                _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Intensity")}: {(int)(Math.Clamp(f.Intensity, 0f, 1f) * 100f)}%";
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Intensity"), Math.Clamp(f.Intensity, 0f, 1f), AccentCrisis);
                _inspectCardScroll.Visibility = ViewStates.Visible;
                break;
            }

            case InspectionTargetKind.Raider:
            {
                Raider2D? r = w.FindRaiderById(target.EntityId);
                if (r is null) { _inspectCardScroll.Visibility = ViewStates.Gone; return; }
                _inspectTitle.Text = loc.T("CA.Demo.Entity.Raider");
                _inspectSubtitle.Text = $"{loc.T("CA.Demo.Inspect.Health")}: {(int)(r.Health * 100f)}%";
                AddNeedBar(_inspectMetersBox, loc.T("CA.Demo.Inspect.Health"), r.Health, AccentCrisis);
                _inspectCardScroll.Visibility = ViewStates.Visible;
                break;
            }
        }
    }

    /// <summary>Proper proportional weighted bar (fixes v0.2 170dp hardcoded fill truncation!).</summary>
    private void AddNeedBar(LinearLayout parent, string label, float fraction, Color fillColor)
    {
        float clamped = Math.Clamp(fraction, 0.0f, 1.0f);
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var rlp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        rlp.BottomMargin = Dp(5);
        row.LayoutParameters = rlp;
        row.SetGravity(GravityFlags.CenterVertical);

        var lbl = new TextView(this)
        {
            Text = $"{label} {(int)MathF.Round(clamped * 100f)}%",
            TextSize = 11.5f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
        };
        lbl.SetMinWidth(Dp(104));
        lbl.SetPadding(0, 0, Dp(8), 0);
        lbl.SetTextColor(TextSecondary);
        row.AddView(lbl);

        var track = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            WeightSum = 1.0f,
            LayoutParameters = new LinearLayout.LayoutParams(0, Dp(9), 1.0f),
        };
        track.Background = MakeRoundedBackground(SurfaceControlMuted, BorderSubtle, 4);

        if (clamped > 0.01f)
        {
            var barFill = new View(this)
            {
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, Math.Max(0.03f, clamped)),
            };
            barFill.Background = MakeRoundedBackground(fillColor, fillColor, 4);
            track.AddView(barFill);
        }

        row.AddView(track);
        parent.AddView(row);
    }

    private static string FormatTopSkillsLocalized(PioneerSkills s, StandaloneLocalizationProvider loc)
    {
        (string Key, int Level)[] all =
        [
            ("CA.Skill.Short.Gathering", s.Gathering),
            ("CA.Skill.Short.Farming", s.Farming),
            ("CA.Skill.Short.Cooking", s.Cooking),
            ("CA.Skill.Short.Construction", s.Construction),
            ("CA.Skill.Short.Medical", s.Medical),
            ("CA.Skill.Short.Defense", s.Defense),
        ];
        Array.Sort(all, static (a, b) => b.Level.CompareTo(a.Level));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{loc.T(all[0].Key)} {all[0].Level} · {loc.T(all[1].Key)} {all[1].Level} · {loc.T(all[2].Key)} {all[2].Level}");
    }

    private static string ResolveJobTargetLabel(ColonySettlement2D w, Inhabitant2D p, StandaloneLocalizationProvider loc)
    {
        if (p.AssignedEntityId < 0) return string.Empty;
        Structure2D? st = w.FindStructureById(p.AssignedEntityId);
        if (st is not null) return loc.T($"CA.Demo.Structure.{st.Kind}");
        ResourceNode2D? rn = w.FindResourceNodeById(p.AssignedEntityId);
        if (rn is not null) return loc.T($"CA.Demo.Resource.{rn.Kind}");
        if (w.FindFireById(p.AssignedEntityId) is not null) return loc.T("CA.Demo.Entity.FireHazard");
        if (w.FindRaiderById(p.AssignedEntityId) is not null) return loc.T("CA.Demo.Entity.Raider");
        Inhabitant2D? other = w.FindInhabitantById(p.AssignedEntityId);
        if (other is not null && other.PawnId != p.PawnId) return other.GetLocalizedName(loc.CurrentLanguageCode);
        return string.Empty;
    }

    private void ApplyOptionalStartupIntentAction(bool skipMenu)
    {
        if (skipMenu)
        {
            _inMainMenu = false;
            _mainMenuOverlay.Visibility = ViewStates.Gone;
            SetLiveHudVisibility(ViewStates.Visible);
        }
        else
        {
            _inMainMenu = true;
            _mainMenuOverlay.Visibility = ViewStates.Visible;
            SetLiveHudVisibility(ViewStates.Gone);
        }

#if DEBUG
        string? action = Intent?.GetStringExtra("action");
        if (!string.IsNullOrWhiteSpace(action))
        {
            if (string.Equals(action, "fire", StringComparison.OrdinalIgnoreCase))
            {
                _session.TriggerFireHazard();
                if (_session.World.Fires.Count > 0)
                {
                    _canvasView.FocusOnWorldTile(_session.World.Fires[0].TileX + 0.5f, _session.World.Fires[0].TileY + 0.5f, zoomInSlightly: false);
                }
            }
            else if (string.Equals(action, "raid", StringComparison.OrdinalIgnoreCase))
            {
                _session.TriggerPerimeterRaid();
                if (_session.World.Raiders.Count > 0)
                {
                    _canvasView.FocusOnWorldTile(_session.World.Raiders[0].X, _session.World.Raiders[0].Y, zoomInSlightly: false);
                }
            }
            else if (string.Equals(action, "military", StringComparison.OrdinalIgnoreCase)) _session.SelectStrategicGoal(ProfileId.MilitaryPower);
            else if (string.Equals(action, "load", StringComparison.OrdinalIgnoreCase))
            {
                string? p = TryGetManualSlotPath(0);
                if (!string.IsNullOrEmpty(p)) _session.TryLoadFromFileWithBackupFallback(p, out _);
            }
            else if (string.Equals(action, "save", StringComparison.OrdinalIgnoreCase))
            {
                // Debug-only harness action: never overwrite a populated user save slot silently!
                string? p = TryGetManualSlotPath(0);
                if (!string.IsNullOrEmpty(p) && !File.Exists(p)) TryManualSaveWithFeedback(p);
            }
            else if (string.Equals(action, "speed4x", StringComparison.OrdinalIgnoreCase)) _session.SetSpeed(SimulationSpeed.Ultra4x);
            else if (string.Equals(action, "shortage", StringComparison.OrdinalIgnoreCase))
            {
                _session.World.CookedMeals = 2;
                _session.World.RawFoodPortions = 2;
            }
        }

        string? zoomStr = Intent?.GetStringExtra("zoom");
        if (!string.IsNullOrWhiteSpace(zoomStr) && float.TryParse(zoomStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
        {
            _canvasView.SetZoomImmediate(z);
        }

        string? inspectPawnStr = Intent?.GetStringExtra("inspect_pawn");
        if (!string.IsNullOrWhiteSpace(inspectPawnStr) && int.TryParse(inspectPawnStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid))
        {
            Inhabitant2D? p = _session.World.FindInhabitantById(pid);
            if (p is null && pid >= 1 && pid <= _session.World.Inhabitants.Count)
            {
                p = _session.World.Inhabitants[pid - 1];
            }

            if (p is not null)
            {
                _session.GuideCompleted = true;
                _session.InspectEntity(InspectionTargetKind.Inhabitant, p.PawnId, p.X, p.Y);
                if (string.Equals(Intent?.GetStringExtra("follow"), "true", StringComparison.OrdinalIgnoreCase))
                {
                    _canvasView.FollowPawn(p.PawnId, zoomIn: true);
                }
                else
                {
                    _canvasView.FocusOnWorldTile(p.X, p.Y, zoomInSlightly: true);
                }
            }
        }

        string? inspectStructStr = Intent?.GetStringExtra("inspect_structure");
        if (!string.IsNullOrWhiteSpace(inspectStructStr) && int.TryParse(inspectStructStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sid))
        {
            Structure2D? st = _session.World.FindStructureById(sid);
            if (st is null && sid >= 1 && sid <= _session.World.Structures.Count)
            {
                st = _session.World.Structures[sid - 1];
            }

            if (st is not null)
            {
                _session.GuideCompleted = true;
                _session.InspectEntity(InspectionTargetKind.Structure, st.Id, st.TileX + 0.5f, st.TileY + 0.5f);
                _canvasView.FocusOnWorldTile(st.TileX + 0.5f, st.TileY + 0.5f, zoomInSlightly: true);
            }
        }

        string? open = Intent?.GetStringExtra("open");
        if (!string.IsNullOrWhiteSpace(open))
        {
            if (string.Equals(open, "goals", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.Goals);
            else if (string.Equals(open, "people", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.People);
            else if (string.Equals(open, "chronicle", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.Chronicle);
            else if (string.Equals(open, "overview", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.Overview);
            else if (string.Equals(open, "settings", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.Settings);
            else if (string.Equals(open, "saves", StringComparison.OrdinalIgnoreCase)) OpenSheet(ActiveSheet.SavedWorlds);
            else if (string.Equals(open, "dev", StringComparison.OrdinalIgnoreCase))
            {
                _devDiagnosticsExpanded = true;
                _devDiagnosticsBox.Visibility = ViewStates.Visible;
                OpenSheet(ActiveSheet.Settings);
            }
        }
#endif
    }

    private static SettlementPreset ParsePresetExtra(string? raw) =>
        Enum.TryParse(raw, ignoreCase: true, out SettlementPreset parsed) ? parsed : SettlementPreset.Starter6;

    private static int ParseIntExtra(string? raw, int fallback) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static string FormatTemplate(string template, int a, int b) =>
        template
            .Replace("{0}", a.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{1}", b.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private ScrollView CreateSheetScrollContainer()
    {
        // Put rounded frame + visible scrollbar on the outer ScrollView so landscape scrolling never clips borders!
        var scroll = new ScrollView(this)
        {
            Visibility = ViewStates.Gone,
            ScrollbarFadingEnabled = false,
            Background = MakeRoundedBackground(SurfaceCard, BorderSubtle, 14),
            ClipToOutline = true,
        };
        return scroll;
    }

    private LinearLayout CreateSheetInnerCard()
    {
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetPadding(Dp(14), Dp(12), Dp(14), Dp(14));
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

    /// <summary>Responsive wrapped button grid — eliminates hidden horizontal clipping across Goals, Settings &amp; Inspect!</summary>
    private void AddChipGrid(LinearLayout parent, int columns, params View[] chips)
    {
        int cols = Math.Max(1, columns);
        for (int i = 0; i < chips.Length; i += cols)
        {
            var row = MakeHorizontalRow();
            row.BaselineAligned = false;
            row.SetGravity(GravityFlags.CenterVertical);
            for (int c = 0; c < cols; c++)
            {
                int idx = i + c;
                if (idx < chips.Length)
                {
                    row.AddView(chips[idx]);
                }
                else
                {
                    row.AddView(new View(this) { LayoutParameters = new LinearLayout.LayoutParams(0, 1, 1f) });
                }
            }

            parent.AddView(row);
        }
    }

    private Button MakeBarButton(Action onClick, float weight)
    {
        var btn = new Button(this) { TextSize = 11.5f };
        btn.SetAllCaps(false);
        btn.SetMinWidth(Dp(48));
        btn.SetMinimumWidth(Dp(48));
        btn.SetMinHeight(Dp(48));
        btn.SetMinimumHeight(Dp(48));
        btn.SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));
        btn.SetTextColor(TextPrimary);
        btn.Click += (_, _) => onClick();
        _ = weight;
        return btn;
    }

    private Button MakeActionChip(string localizationKey, Color fillColor, Action onClick, float weight = 0f)
    {
        var btn = new Button(this) { TextSize = 12.0f };
        btn.SetAllCaps(false);
        btn.SetMinHeight(Dp(48));
        btn.SetMinimumHeight(Dp(48));
        var lp = weight > 0f
            ? new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, weight)
            : new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        lp.SetMargins(0, Dp(2), Dp(6), Dp(2));
        btn.LayoutParameters = lp;
        btn.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        btn.SetTextColor(TextPrimary);
        btn.Background = MakeRoundedBackground(fillColor, BorderSubtle, 10);
        btn.Click += (_, _) => onClick();
        _localizedRefreshCallbacks.Add(() =>
        {
            // Leave ContentDescription null so Android TalkBack always announces live dynamic btn.Text!
            btn.Text = _session.Localization.T(localizationKey);
        });
        return btn;
    }

    private Button MakeLiteralButton(string text, Color fillColor, Action onClick, float weight)
    {
        var btn = new Button(this) { Text = text, TextSize = 12.5f, ContentDescription = text };
        btn.SetAllCaps(false);
        btn.SetMinHeight(Dp(48));
        btn.SetMinimumHeight(Dp(48));
        var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, weight);
        lp.SetMargins(0, Dp(2), Dp(6), Dp(2));
        btn.LayoutParameters = lp;
        btn.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        btn.SetTextColor(TextPrimary);
        btn.Background = MakeRoundedBackground(fillColor, BorderSubtle, 10);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void StyleButton(Button btn, Color bg, bool selected)
    {
        int bgArgb = bg.ToArgb();
        if (_buttonStyleCache.TryGetValue(btn, out (int Argb, bool Selected) prev) &&
            prev.Argb == bgArgb &&
            prev.Selected == selected)
        {
            return;
        }

        _buttonStyleCache[btn] = (bgArgb, selected);
        btn.Selected = selected;
        // WCAG AA (>= 7.8:1) dark ink on warm gold active chips instead of low-contrast white-on-gold!
        btn.SetTextColor(bgArgb == AccentGold.ToArgb() ? TextDarkInk : TextPrimary);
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
