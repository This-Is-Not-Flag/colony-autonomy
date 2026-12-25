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

    private StandaloneColonySession _session = null!;
    private ColonyCanvasView _canvasView = null!;

    private TextView _resourceBarText = null!;
    private TextView _statusBannerText = null!;
    private TextView _telemetryPillText = null!;

    private Button _btnPause = null!;
    private Button _btn1x = null!;
    private Button _btn2x = null!;
    private Button _btn4x = null!;
    private Button _btnOrders = null!;
    private Button _btnInspector = null!;
    private Button _btnSave = null!;
    private Button _btnLoad = null!;
    private Button _btnLang = null!;
    private Button _btnStop = null!;

    private ScrollView _ordersDrawer = null!;
    private ScrollView _inspectorDrawer = null!;
    private LinearLayout _inspectorBody = null!;
    private TextView _inspectorTelemetryText = null!;
    private TextView _inspectorDecisionsText = null!;

    private LinearLayout _inspectCard = null!;
    private TextView _inspectTitle = null!;
    private TextView _inspectDetails = null!;
    private LinearLayout _inspectOrderRow = null!;
    private Button _btnOrderAuto = null!;
    private Button _btnOrderGather = null!;
    private Button _btnOrderBuild = null!;
    private Button _btnOrderRest = null!;
    private Button _btnInspectClose = null!;

    // Orders panel dynamic controls refreshed on language / state change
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

        _session = new StandaloneColonySession(
            preset: initialPreset,
            seed: 20261225,
            initialLanguageCode: initialLang,
            startInObserverMode: true);

        // Restore autosave if launching cleanly without an explicit preset/action test extra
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
                Log.Warn(LogTag, $"Skipped corrupted autosave: {ex.Message}");
            }
        }

        BuildUserInterface();
        ApplyOptionalStartupIntentAction();
        RefreshAllLocalizedText();
        RefreshHud(force: true);

        Log.Info(LogTag, $"Started ColonyAutonomy2D preset={_session.World.Preset} pop={_session.World.ColonistCount} lang={_session.Localization.CurrentLanguageCode}");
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
        if (!_frameLoopActive)
        {
            return;
        }

        if (_lastFrameNanos == 0L)
        {
            _lastFrameNanos = frameTimeNanos;
            _lastRenderNanos = frameTimeNanos;
        }

        // Honor selected PerformanceProfile target FPS cap (e.g. Economy / Sim Priority 30 FPS)
        int fpsCap = Math.Clamp(_session.Performance.CurrentSettings.TargetFpsCap, 30, 120);
        long minFrameIntervalNanos = fpsCap <= 30 ? 31_000_000L : 14_000_000L;
        if ((frameTimeNanos - _lastRenderNanos) >= minFrameIntervalNanos)
        {
            double dtSeconds = (frameTimeNanos - _lastFrameNanos) / 1_000_000_000.0;
            _lastFrameNanos = frameTimeNanos;
            _lastRenderNanos = frameTimeNanos;

            bool inspectorOpen = _inspectorDrawer.Visibility == ViewStates.Visible;
            _session.StepFrame(dtSeconds, inspectorOpen);
            _canvasView.Invalidate();

            long nowMs = SystemClock.UptimeMillis();
            if ((nowMs - _lastHudRefreshMillis) >= 220L)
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
                        $"TELEMETRY tag={t.SourceClassification} pop={t.ColonistCount} tick={t.GameTick} fps={t.MeasuredFps:F1} frame_ms={t.LastFrameMs:F2} sim_tps={t.MeasuredSimTps:F1} sim_tick_ms={t.LastSimTickMs:F3} planner_ms={t.LastPlannerStepMs:F3} meals={_session.World.CookedMeals} wood={_session.World.WoodStockpile} stone={_session.World.StoneStockpile} beds={_session.World.CountEnclosedBeds()} built={_session.World.TotalStructuresBuilt} fires_out={_session.World.TotalFiresExtinguished} raiders_repelled={_session.World.TotalRaidersRepelled}"));
            }
        }

        Choreographer.Instance?.PostFrameCallback(this);
    }

    private void BuildUserInterface()
    {
        var root = new FrameLayout(this)
        {
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        root.SetBackgroundColor(Color.Rgb(17, 26, 22));

        // 1. Fullscreen 2D settlement canvas behind HUD overlays
        _canvasView = new ColonyCanvasView(this, _session)
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        _canvasView.WorldTileTapped += (wx, wy) =>
        {
            _session.InspectAtWorldTile(wx, wy);
            RefreshInspectionCard();
        };
        root.AddView(_canvasView);

        // 2. Top compact translucent HUD container (with safe status-bar top padding)
        int topSafePadding = Dp(34);
        var topHud = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top),
        };
        topHud.SetBackgroundColor(Color.Argb(214, 14, 22, 18));
        topHud.SetPadding(Dp(10), topSafePadding, Dp(10), Dp(6));

        // Row 1: Resource strip + Telemetry pill
        var row1 = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _resourceBarText = new TextView(this)
        {
            TextSize = 12.5f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f),
        };
        _resourceBarText.SetTextColor(Color.Rgb(236, 246, 238));
        _resourceBarText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        row1.AddView(_resourceBarText);

        _telemetryPillText = new TextView(this)
        {
            TextSize = 11.0f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
        };
        _telemetryPillText.SetTextColor(Color.Rgb(138, 224, 252));
        _telemetryPillText.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
        _telemetryPillText.Background = MakePillBackground(Color.Argb(180, 26, 46, 56), Color.Rgb(64, 142, 172));
        row1.AddView(_telemetryPillText);
        topHud.AddView(row1);

        // Row 2: Status / Advisory compact line
        _statusBannerText = new TextView(this)
        {
            TextSize = 11.5f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _statusBannerText.SetTextColor(Color.Rgb(186, 226, 198));
        _statusBannerText.SetPadding(0, Dp(2), 0, Dp(4));
        topHud.AddView(_statusBannerText);

        // Row 3 (Top): Compact Speed + Save/Load + Language row (all visible without scrolling!)
        var speedRow = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _btnPause = MakeToolbarButton(speedRow, () => { _session.SetSpeed(SimulationSpeed.Paused); RefreshHud(true); }, weight: 0.9f);
        _btn1x = MakeToolbarButton(speedRow, () => { _session.SetSpeed(SimulationSpeed.Normal1x); RefreshHud(true); }, weight: 0.9f);
        _btn2x = MakeToolbarButton(speedRow, () => { _session.SetSpeed(SimulationSpeed.Fast2x); RefreshHud(true); }, weight: 0.9f);
        _btn4x = MakeToolbarButton(speedRow, () => { _session.SetSpeed(SimulationSpeed.Ultra4x); RefreshHud(true); }, weight: 0.9f);
        _btnSave = MakeToolbarButton(speedRow, () =>
        {
            _session.SaveToFile(ManualSavePath);
            RefreshHud(true);
        }, weight: 1.15f);
        _btnLoad = MakeToolbarButton(speedRow, () =>
        {
            _session.TryLoadFromFile(ManualSavePath);
            RefreshAllLocalizedText();
            RefreshHud(true);
            _canvasView.Invalidate();
        }, weight: 1.15f);
        _btnLang = MakeToolbarButton(speedRow, () =>
        {
            _session.ToggleLanguage();
            RefreshAllLocalizedText();
            RefreshHud(true);
            _canvasView.Invalidate();
        }, weight: 0.95f);

        topHud.AddView(speedRow);
        root.AddView(topHud);

        // 2b. Thumb-reachable Bottom Dock: Orders, Activity, Emergency STOP (100% visible without scrolling!)
        var bottomDock = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom),
        };
        bottomDock.SetBackgroundColor(Color.Argb(224, 14, 22, 18));
        bottomDock.SetPadding(Dp(10), Dp(6), Dp(10), Dp(26));

        _btnOrders = MakeToolbarButton(bottomDock, ToggleOrdersDrawer, weight: 1.15f);
        _btnInspector = MakeToolbarButton(bottomDock, ToggleInspectorDrawer, weight: 1.15f);
        _btnStop = MakeToolbarButton(bottomDock, () =>
        {
            if (_session.Planner.ManualOverride.IsEmergencyStopped)
            {
                _session.ResumeFromEmergencyStop();
            }
            else
            {
                _session.EngageEmergencyStop();
            }

            RefreshHud(true);
        }, weight: 1.0f);
        root.AddView(bottomDock);

        // 3. Orders & Interventions slide-over drawer (initially hidden)
        _ordersDrawer = BuildOrdersDrawer();
        root.AddView(_ordersDrawer);

        // 4. Decision Inspector & Telemetry drawer (initially hidden — zero work when closed!)
        _inspectorDrawer = BuildInspectorDrawer();
        root.AddView(_inspectorDrawer);

        // 5. Tap-to-Inspect Bottom Card (initially hidden; opens on tapping inhabitant/structure/node)
        _inspectCard = BuildInspectionCard();
        root.AddView(_inspectCard);

        SetContentView(root);
    }

    private ScrollView BuildOrdersDrawer()
    {
        var scroll = new ScrollView(this)
        {
            Visibility = ViewStates.Gone,
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent,
                GravityFlags.Bottom),
        };
        var lp = (FrameLayout.LayoutParams)scroll.LayoutParameters;
        lp.SetMargins(Dp(10), Dp(148), Dp(10), Dp(78));

        var panel = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
        };
        panel.SetPadding(Dp(12), Dp(10), Dp(12), Dp(12));
        panel.Background = MakePillBackground(Color.Argb(238, 17, 27, 23), Color.Rgb(68, 114, 92));

        // Header + Close
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var title = MakeSectionTitle("CA.Demo.Btn.Controls");
        title.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f);
        header.AddView(title);
        var closeBtn = MakeChipButton("CA.Demo.Btn.Close", Color.Rgb(62, 74, 70), () => _ordersDrawer.Visibility = ViewStates.Gone);
        header.AddView(closeBtn);
        panel.AddView(header);

        // Section 1: Autonomy Mode
        panel.AddView(MakeSectionTitle("CA.Demo.Section.Mode"));
        AddScrollableRow(
            panel,
            MakeChipButton("CA.Mode.Observer", Color.Rgb(38, 114, 78), () => { _session.SetOperatingMode(AutonomyOperatingMode.Observer); RefreshHud(true); }),
            MakeChipButton("CA.Mode.Assisted", Color.Rgb(52, 96, 134), () => { _session.SetOperatingMode(AutonomyOperatingMode.Assisted); RefreshHud(true); }),
            MakeChipButton("CA.Mode.Classic", Color.Rgb(84, 84, 88), () => { _session.SetOperatingMode(AutonomyOperatingMode.Classic); RefreshHud(true); }));

        // Section 2: Implemented Strategic Goals + honest fail-closed placeholder test
        panel.AddView(MakeSectionTitle("CA.Demo.Section.Goal"));
        AddScrollableRow(
            panel,
            MakeChipButton("CA.Profile.CA_G01.Title", Color.Rgb(42, 122, 82), () => { _session.SelectStrategicGoal(ProfileId.Survival); RefreshHud(true); }),
            MakeChipButton("CA.Profile.CA_G06.Title", Color.Rgb(142, 74, 52), () => { _session.SelectStrategicGoal(ProfileId.MilitaryPower); RefreshHud(true); }),
            MakeChipButton("CA.Profile.CA_G03.Title", Color.Rgb(62, 62, 68), () => { _session.SelectStrategicGoal(ProfileId.TechnologicalCivilization); RefreshHud(true); }));

        var goalHint = new TextView(this) { TextSize = 10.5f };
        goalHint.SetTextColor(Color.Rgb(160, 180, 170));
        _localizedRefreshCallbacks.Add(() => goalHint.Text = _session.Localization.T("CA.Demo.Status.GoalUnavailableHint"));
        panel.AddView(goalHint);

        // Section 3: Observer Work Override
        panel.AddView(MakeSectionTitle("CA.Demo.Section.Directive"));
        AddScrollableRow(
            panel,
            MakeChipButton("CA.Demo.Directive.Auto", Color.Rgb(46, 102, 86), () => { _session.SetWorkDirective(WorkDirectiveOverride.Auto); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Directive.GatherMaterials", Color.Rgb(118, 90, 48), () => { _session.SetWorkDirective(WorkDirectiveOverride.GatherMaterials); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Directive.FarmAndCook", Color.Rgb(66, 118, 56), () => { _session.SetWorkDirective(WorkDirectiveOverride.FarmAndCook); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Directive.BuildStructures", Color.Rgb(58, 98, 146), () => { _session.SetWorkDirective(WorkDirectiveOverride.BuildStructures); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Directive.DefendPerimeter", Color.Rgb(138, 66, 66), () => { _session.SetWorkDirective(WorkDirectiveOverride.DefendPerimeter); RefreshHud(true); }));

        // Section 4: Live Interventions & Blueprints
        panel.AddView(MakeSectionTitle("CA.Demo.Section.Interventions"));
        AddScrollableRow(
            panel,
            MakeChipButton("CA.Demo.Btn.Fire", Color.Rgb(186, 82, 34), () => { _session.TriggerFireHazard(); _ordersDrawer.Visibility = ViewStates.Gone; RefreshHud(true); }),
            MakeChipButton("CA.Demo.Btn.Raid", Color.Rgb(166, 46, 52), () => { _session.TriggerPerimeterRaid(); _ordersDrawer.Visibility = ViewStates.Gone; RefreshHud(true); }),
            MakeChipButton("CA.Demo.Btn.QueueCabin", Color.Rgb(54, 110, 140), () => { _session.PlaceManualBlueprint(StructureKind.ShelterCabin); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Btn.QueueTower", Color.Rgb(98, 92, 138), () => { _session.PlaceManualBlueprint(StructureKind.Watchtower); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Btn.QueueCrop", Color.Rgb(68, 124, 62), () => { _session.PlaceManualBlueprint(StructureKind.CropPlot); RefreshHud(true); }));

        // Section 5: Observer Permissions
        panel.AddView(MakeSectionTitle("CA.Demo.Section.Permissions"));
        AddScrollableRow(
            panel,
            MakeChipButton("CA.Demo.Perm.Recruitment", Color.Rgb(64, 92, 114), () => { _session.TogglePermission(PermissionCategory.Recruitment); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Perm.Trade", Color.Rgb(62, 108, 72), () => { _session.TogglePermission(PermissionCategory.Trade); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Perm.Expeditions", Color.Rgb(118, 76, 62), () => { _session.TogglePermission(PermissionCategory.Expeditions); RefreshHud(true); }),
            MakeChipButton("CA.Demo.Perm.Offensive", Color.Rgb(110, 62, 82), () => { _session.TogglePermission(PermissionCategory.OffensiveOperations); RefreshHud(true); }));

        // Section 6: Performance Profiles & Population Scaling Presets
        panel.AddView(MakeSectionTitle("CA.Demo.Section.Perf"));
        AddScrollableRow(
            panel,
            MakeChipButton("CA.PerfProfile.Economy", Color.Rgb(58, 96, 86), () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Economy); RefreshHud(true); }),
            MakeChipButton("CA.PerfProfile.Balanced", Color.Rgb(48, 108, 118), () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Balanced); RefreshHud(true); }),
            MakeChipButton("CA.PerfProfile.SimulationPriority", Color.Rgb(92, 86, 128), () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.SimulationPriority); RefreshHud(true); }),
            MakeChipButton("CA.PerfProfile.Adaptive", Color.Rgb(112, 96, 56), () => { _session.SelectPerformanceProfile(AndroidPerformanceProfile.Adaptive); RefreshHud(true); }));

        AddScrollableRow(
            panel,
            MakeChipButton("CA.Demo.Preset.Starter6", Color.Rgb(54, 88, 72), () => ResetPreset(SettlementPreset.Starter6)),
            MakeChipButton("CA.Demo.Preset.Town15", Color.Rgb(54, 88, 72), () => ResetPreset(SettlementPreset.Town15)),
            MakeChipButton("CA.Demo.Preset.Large30", Color.Rgb(88, 78, 54), () => ResetPreset(SettlementPreset.Large30)),
            MakeChipButton("CA.Demo.Preset.Stress50", Color.Rgb(112, 66, 54), () => ResetPreset(SettlementPreset.Stress50)),
            MakeChipButton("CA.Demo.Btn.Center", Color.Rgb(62, 92, 112), () => { _canvasView.CenterOnSettlement(); _ordersDrawer.Visibility = ViewStates.Gone; }));

        scroll.AddView(panel);
        return scroll;
    }

    private ScrollView BuildInspectorDrawer()
    {
        var scroll = new ScrollView(this)
        {
            Visibility = ViewStates.Gone,
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent,
                GravityFlags.Bottom),
        };
        var lp = (FrameLayout.LayoutParams)scroll.LayoutParameters;
        lp.SetMargins(Dp(10), Dp(148), Dp(10), Dp(78));

        _inspectorBody = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _inspectorBody.SetPadding(Dp(12), Dp(10), Dp(12), Dp(12));
        _inspectorBody.Background = MakePillBackground(Color.Argb(238, 16, 24, 29), Color.Rgb(72, 134, 158));

        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var title = MakeSectionTitle("CA.Demo.Section.Decisions");
        title.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f);
        header.AddView(title);
        header.AddView(MakeChipButton("CA.Demo.Btn.Close", Color.Rgb(62, 74, 78), () =>
        {
            _inspectorDrawer.Visibility = ViewStates.Gone;
            _session.Observer.SetObserverPanelOpen(false);
        }));
        _inspectorBody.AddView(header);

        _inspectorBody.AddView(MakeSectionTitle("CA.Demo.Section.Telemetry"));
        _inspectorTelemetryText = new TextView(this) { TextSize = 11.5f };
        _inspectorTelemetryText.SetTextColor(Color.Rgb(152, 228, 250));
        _inspectorTelemetryText.SetPadding(0, Dp(2), 0, Dp(8));
        _inspectorBody.AddView(_inspectorTelemetryText);

        _inspectorDecisionsText = new TextView(this) { TextSize = 11.5f };
        _inspectorDecisionsText.SetTextColor(Color.Rgb(226, 238, 232));
        _inspectorBody.AddView(_inspectorDecisionsText);

        scroll.AddView(_inspectorBody);
        return scroll;
    }

    private LinearLayout BuildInspectionCard()
    {
        var card = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent,
                GravityFlags.Bottom),
        };
        var lp = (FrameLayout.LayoutParams)card.LayoutParameters;
        lp.SetMargins(Dp(10), 0, Dp(10), Dp(78));
        card.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        card.Background = MakePillBackground(Color.Argb(236, 18, 30, 26), Color.Rgb(79, 212, 245));

        var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _inspectTitle = new TextView(this)
        {
            TextSize = 14.5f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.0f),
        };
        _inspectTitle.SetTextColor(Color.Rgb(138, 238, 255));
        _inspectTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        head.AddView(_inspectTitle);

        _btnInspectClose = MakeChipButton("CA.Demo.Btn.Close", Color.Rgb(64, 78, 74), () =>
        {
            _session.ClearInspection();
            _inspectCard.Visibility = ViewStates.Gone;
            _canvasView.Invalidate();
        });
        head.AddView(_btnInspectClose);
        card.AddView(head);

        _inspectDetails = new TextView(this) { TextSize = 12.0f };
        _inspectDetails.SetTextColor(Color.Rgb(230, 240, 234));
        _inspectDetails.SetPadding(0, Dp(4), 0, Dp(6));
        card.AddView(_inspectDetails);

        var inspectScroll = new HorizontalScrollView(this)
        {
            HorizontalScrollBarEnabled = false,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        _inspectOrderRow = MakeWrapRow();
        _btnOrderAuto = MakeChipButton("CA.Demo.Order.Autonomous", Color.Rgb(46, 108, 86), () => ApplySelectedInhabitantOrder(InhabitantManualOrder.Autonomous));
        _btnOrderGather = MakeChipButton("CA.Demo.Order.FocusGather", Color.Rgb(126, 94, 48), () => ApplySelectedInhabitantOrder(InhabitantManualOrder.FocusGather));
        _btnOrderBuild = MakeChipButton("CA.Demo.Order.FocusBuild", Color.Rgb(58, 102, 148), () => ApplySelectedInhabitantOrder(InhabitantManualOrder.FocusBuild));
        _btnOrderRest = MakeChipButton("CA.Demo.Order.RestAndHeal", Color.Rgb(104, 78, 134), () => ApplySelectedInhabitantOrder(InhabitantManualOrder.RestAndHeal));
        _inspectOrderRow.AddView(_btnOrderAuto);
        _inspectOrderRow.AddView(_btnOrderGather);
        _inspectOrderRow.AddView(_btnOrderBuild);
        _inspectOrderRow.AddView(_btnOrderRest);
        inspectScroll.AddView(_inspectOrderRow);
        card.AddView(inspectScroll);

        return card;
    }

    private void ApplySelectedInhabitantOrder(InhabitantManualOrder order)
    {
        if (_session.ActiveInspection.Kind == InspectionTargetKind.Inhabitant)
        {
            _session.World.TrySetInhabitantManualOrder(_session.ActiveInspection.EntityId, order);
            RefreshInspectionCard();
        }
    }

    private void ToggleOrdersDrawer()
    {
        bool opening = _ordersDrawer.Visibility != ViewStates.Visible;
        _ordersDrawer.Visibility = opening ? ViewStates.Visible : ViewStates.Gone;
        if (opening)
        {
            _inspectorDrawer.Visibility = ViewStates.Gone;
            _session.Observer.SetObserverPanelOpen(false);
            _session.ClearInspection();
            _inspectCard.Visibility = ViewStates.Gone;
        }
    }

    private void ToggleInspectorDrawer()
    {
        bool opening = _inspectorDrawer.Visibility != ViewStates.Visible;
        _inspectorDrawer.Visibility = opening ? ViewStates.Visible : ViewStates.Gone;
        _session.Observer.SetObserverPanelOpen(opening);
        if (opening)
        {
            _ordersDrawer.Visibility = ViewStates.Gone;
            _session.ClearInspection();
            _inspectCard.Visibility = ViewStates.Gone;
            _session.Observer.RefreshInspectorIfOpen(_session.World.GameTick + 60);
            RefreshHud(force: true);
        }
    }

    private void ResetPreset(SettlementPreset preset)
    {
        _session.ResetColony(preset, 20261225 + (int)preset);
        _canvasView.CenterOnSettlement();
        _ordersDrawer.Visibility = ViewStates.Gone;
        RefreshHud(true);
    }

    private void RefreshAllLocalizedText()
    {
        StandaloneLocalizationProvider loc = _session.Localization;
        _btnPause.Text = "||";
        _btn1x.Text = loc.T("CA.Demo.Btn.Play1x");
        _btn2x.Text = loc.T("CA.Demo.Btn.Play2x");
        _btn4x.Text = loc.T("CA.Demo.Btn.Play4x");
        _btnOrders.Text = loc.T("CA.Demo.Btn.Controls");
        _btnInspector.Text = loc.T("CA.Demo.Btn.Inspector");
        _btnSave.Text = loc.T("CA.Demo.Btn.Save");
        _btnLoad.Text = loc.T("CA.Demo.Btn.Load");
        _btnLang.Text = loc.T("CA.Demo.LangToggle");

        for (int i = 0; i < _localizedRefreshCallbacks.Count; i++)
        {
            _localizedRefreshCallbacks[i]();
        }
    }

    private void RefreshHud(bool force)
    {
        ColonySettlement2D w = _session.World;
        StandaloneLocalizationProvider loc = _session.Localization;
        StandaloneTelemetrySample t = _session.CaptureTelemetrySample();

        int day = (int)(w.GameTick / 900L) + 1;
        int defPct = (int)MathF.Round(w.ComputePerimeterDefenseReadiness() * 100.0f);
        _resourceBarText.Text =
            $"{loc.T("CA.Demo.Hud.Pop")}:{w.LivingColonistCount}  " +
            $"{loc.T("CA.Demo.Hud.Meals")}:{w.CookedMeals}  " +
            $"{loc.T("CA.Demo.Hud.Wood")}:{w.WoodStockpile}  " +
            $"{loc.T("CA.Demo.Hud.Stone")}:{w.StoneStockpile}  " +
            $"{loc.T("CA.Demo.Hud.Beds")}:{w.CountEnclosedBeds()}/{w.LivingColonistCount}  " +
            $"{loc.T("CA.Demo.Hud.Defense")}:{defPct}%  " +
            $"{loc.T("CA.Demo.Hud.Day")}:{day}";

        _telemetryPillText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{t.MeasuredFps:F0} FPS | {t.MeasuredSimTps:F0} TPS");

        bool stopped = _session.Planner.ManualOverride.IsEmergencyStopped;
        string modeLabel = loc.T($"CA.Mode.{_session.Planner.Policy.Mode}");
        ProfileId activeGoal = _session.Planner.Policy.PrimaryProfile;
        string goalLabel = activeGoal.IsNone ? "-" : loc.T($"CA.Profile.{activeGoal.Value.Replace('-', '_')}.Title");

        if (stopped)
        {
            _statusBannerText.Text = loc.T("CA.Demo.Status.EmergencyStop");
            _statusBannerText.SetTextColor(Color.Rgb(255, 118, 118));
        }
        else if (_session.Planner.Policy.Mode == AutonomyOperatingMode.Assisted && _session.Adapter.LastAdvisoryProposals.Length > 0)
        {
            var adv = _session.Adapter.LastAdvisoryProposals[0];
            _statusBannerText.Text = $"{modeLabel} • {goalLabel} | {loc.T("CA.Demo.Status.AdvisoryBanner")}: {loc.T($"CA.Command.{adv.Kind}")}";
            _statusBannerText.SetTextColor(Color.Rgb(156, 224, 255));
        }
        else
        {
            _statusBannerText.Text = $"{modeLabel} • {goalLabel}  |  {loc.T(_session.LastStatusLocalizationKey)}";
            _statusBannerText.SetTextColor(Color.Rgb(186, 228, 198));
        }

        // Highlight active speed & emergency stop buttons
        StyleToolbarButton(_btnPause, _session.Speed == SimulationSpeed.Paused ? Color.Rgb(198, 128, 38) : Color.Rgb(38, 52, 46));
        StyleToolbarButton(_btn1x, _session.Speed == SimulationSpeed.Normal1x ? Color.Rgb(44, 134, 86) : Color.Rgb(38, 52, 46));
        StyleToolbarButton(_btn2x, _session.Speed == SimulationSpeed.Fast2x ? Color.Rgb(44, 134, 86) : Color.Rgb(38, 52, 46));
        StyleToolbarButton(_btn4x, _session.Speed == SimulationSpeed.Ultra4x ? Color.Rgb(44, 134, 86) : Color.Rgb(38, 52, 46));
        StyleToolbarButton(_btnOrders, _ordersDrawer.Visibility == ViewStates.Visible ? Color.Rgb(58, 116, 146) : Color.Rgb(42, 62, 56));
        StyleToolbarButton(_btnInspector, _inspectorDrawer.Visibility == ViewStates.Visible ? Color.Rgb(58, 116, 146) : Color.Rgb(42, 62, 56));
        StyleToolbarButton(_btnSave, Color.Rgb(46, 76, 92));
        StyleToolbarButton(_btnLoad, Color.Rgb(46, 76, 92));
        StyleToolbarButton(_btnLang, Color.Rgb(76, 66, 112));
        _btnStop.Text = stopped ? loc.T("CA.Demo.Btn.Resume") : loc.T("CA.Demo.Btn.Stop");
        StyleToolbarButton(_btnStop, stopped ? Color.Rgb(44, 148, 86) : Color.Rgb(176, 44, 48));

        if (_inspectCard.Visibility == ViewStates.Visible || force)
        {
            RefreshInspectionCard();
        }

        if (_inspectorDrawer.Visibility == ViewStates.Visible)
        {
            RefreshInspectorDrawer(in t);
        }
    }

    private void RefreshInspectionCard()
    {
        if (_ordersDrawer.Visibility == ViewStates.Visible || _inspectorDrawer.Visibility == ViewStates.Visible)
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
        string lang = loc.CurrentLanguageCode;

        switch (target.Kind)
        {
            case InspectionTargetKind.Inhabitant:
                Inhabitant2D? p = w.FindInhabitantById(target.EntityId);
                if (p is null)
                {
                    _inspectCard.Visibility = ViewStates.Gone;
                    return;
                }

                _inspectTitle.Text = $"{p.GetLocalizedName(lang)} — {loc.T($"CA.Demo.Activity.{p.Activity}")}";
                string bleedingFlag = p.IsBleedingCritically ? $"  [{loc.T("CA.Demo.Inspect.Bleeding")}]" : string.Empty;
                var skills = new StringBuilder();
                if (p.CanDoctor) skills.Append("Doc ");
                if (p.CanCook) skills.Append("Cook ");
                if (p.CanConstruct) skills.Append("Build ");
                if (p.CanGrow) skills.Append("Grow ");
                if (p.CanFight) skills.Append("Fight");

                _inspectDetails.Text =
                    $"{loc.T("CA.Demo.Inspect.Health")}: {(int)(p.Health * 100)}%   " +
                    $"{loc.T("CA.Demo.Inspect.Hunger")}: {(int)(p.Hunger * 100)}%   " +
                    $"{loc.T("CA.Demo.Inspect.Mood")}: {(int)(p.Mood * 100)}%{bleedingFlag}\n" +
                    $"{loc.T("CA.Demo.Inspect.Cargo")}: {loc.T($"CA.Demo.Cargo.{p.CarriedCargo}")}" +
                    (p.CarriedAmount > 0 ? $" ({p.CarriedAmount})" : string.Empty) +
                    $"   |   {loc.T("CA.Demo.Inspect.Skills")}: {skills.ToString().Trim()}";
                _inspectOrderRow.Visibility = ViewStates.Visible;
                _inspectCard.Visibility = ViewStates.Visible;
                break;

            case InspectionTargetKind.Structure:
                Structure2D? s = w.FindStructureById(target.EntityId);
                if (s is null)
                {
                    _inspectCard.Visibility = ViewStates.Gone;
                    return;
                }

                string sName = loc.T($"CA.Demo.Structure.{s.Kind}");
                _inspectTitle.Text = s.IsBlueprint ? $"{sName} ({loc.T("CA.Demo.Structure.Blueprint")})" : sName;
                int pct = s.IsBlueprint ? (int)(s.BuildProgress * 100f) : (s.Kind == StructureKind.CropPlot ? (int)(s.GrowthProgress * 100f) : (int)(s.Integrity * 100f));
                _inspectDetails.Text = $"{loc.T("CA.Demo.Inspect.Progress")}: {pct}%   •   Tile ({s.TileX}, {s.TileY})";
                _inspectOrderRow.Visibility = ViewStates.Gone;
                _inspectCard.Visibility = ViewStates.Visible;
                break;

            case InspectionTargetKind.ResourceNode:
                ResourceNode2D? n = w.FindResourceNodeById(target.EntityId);
                if (n is null)
                {
                    _inspectCard.Visibility = ViewStates.Gone;
                    return;
                }

                _inspectTitle.Text = loc.T($"CA.Demo.Resource.{n.Kind}");
                _inspectDetails.Text = $"{loc.T("CA.Demo.Inspect.Yield")}: {n.RemainingYield}/{n.MaxYield}   •   Tile ({n.TileX}, {n.TileY})";
                _inspectOrderRow.Visibility = ViewStates.Gone;
                _inspectCard.Visibility = ViewStates.Visible;
                break;

            case InspectionTargetKind.FireHazard:
                FireHazard2D? f = w.FindFireById(target.EntityId);
                if (f is null)
                {
                    _inspectCard.Visibility = ViewStates.Gone;
                    return;
                }

                _inspectTitle.Text = loc.T("CA.Demo.Entity.FireHazard");
                _inspectDetails.Text = $"{loc.T("CA.Demo.Inspect.Intensity")}: {(int)(f.Intensity * 100f)}%   •   Tile ({f.TileX}, {f.TileY})";
                _inspectOrderRow.Visibility = ViewStates.Gone;
                _inspectCard.Visibility = ViewStates.Visible;
                break;

            case InspectionTargetKind.Raider:
                Raider2D? r = w.FindRaiderById(target.EntityId);
                if (r is null)
                {
                    _inspectCard.Visibility = ViewStates.Gone;
                    return;
                }

                _inspectTitle.Text = loc.T("CA.Demo.Entity.Raider");
                _inspectDetails.Text = $"{loc.T("CA.Demo.Inspect.Health")}: {(int)(r.Health * 100f)}%";
                _inspectOrderRow.Visibility = ViewStates.Gone;
                _inspectCard.Visibility = ViewStates.Visible;
                break;
        }
    }

    private void RefreshInspectorDrawer(in StandaloneTelemetrySample t)
    {
        _inspectorTelemetryText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"[{t.SourceClassification}]\n" +
            $"FPS: {t.MeasuredFps:F1} (cap {t.TargetFpsCap}) | Frame: {t.LastFrameMs:F2} ms | Sim TPS: {t.MeasuredSimTps:F1}\n" +
            $"Sim Tick: {t.LastSimTickMs:F3} ms | Planner: {t.LastPlannerStepMs:F3} ms | Pop: {t.ColonistCount} | Nonce: {_session.Adapter.CurrentSessionNonce}");

        var sb = new StringBuilder();
        IReadOnlyList<FormattedDecisionRow> rows = _session.Observer.FormattedDecisions;
        int showCount = Math.Min(12, rows.Count);
        if (showCount == 0)
        {
            sb.Append("—");
        }
        else
        {
            for (int i = 0; i < showCount; i++)
            {
                FormattedDecisionRow row = rows[i];
                sb.Append('#').Append(row.SequenceId)
                  .Append(" [t=").Append(row.GameTick).Append("] ")
                  .Append(row.ProfileTitle).Append(" → ")
                  .Append(row.CommandTitle).Append(" (")
                  .Append(row.OutcomeTitle).Append(", ")
                  .Append(row.UtilityScore.ToString("F2", CultureInfo.InvariantCulture))
                  .AppendLine(")");
            }
        }

        _inspectorDecisionsText.Text = sb.ToString().TrimEnd();
    }

    private void ApplyOptionalStartupIntentAction()
    {
        string? action = Intent?.GetStringExtra("action");
        if (string.IsNullOrWhiteSpace(action))
        {
            return;
        }

        if (string.Equals(action, "fire", StringComparison.OrdinalIgnoreCase))
        {
            _session.TriggerFireHazard();
        }
        else if (string.Equals(action, "raid", StringComparison.OrdinalIgnoreCase))
        {
            _session.TriggerPerimeterRaid();
        }
        else if (string.Equals(action, "military", StringComparison.OrdinalIgnoreCase))
        {
            _session.SelectStrategicGoal(ProfileId.MilitaryPower);
        }
        else if (string.Equals(action, "load", StringComparison.OrdinalIgnoreCase))
        {
            _session.TryLoadFromFile(ManualSavePath);
        }
        else if (string.Equals(action, "speed4x", StringComparison.OrdinalIgnoreCase))
        {
            _session.SetSpeed(SimulationSpeed.Ultra4x);
        }
    }

    private static SettlementPreset ParsePresetExtra(string? raw) =>
        Enum.TryParse(raw, ignoreCase: true, out SettlementPreset parsed) ? parsed : SettlementPreset.Starter6;

    private TextView MakeSectionTitle(string localizationKey)
    {
        var tv = new TextView(this) { TextSize = 12.0f };
        tv.SetTextColor(Color.Rgb(168, 224, 192));
        tv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        tv.SetPadding(0, Dp(6), 0, Dp(3));
        _localizedRefreshCallbacks.Add(() => tv.Text = _session.Localization.T(localizationKey));
        return tv;
    }

    private void AddScrollableRow(LinearLayout parent, params View[] children)
    {
        var scroll = new HorizontalScrollView(this)
        {
            HorizontalScrollBarEnabled = false,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        var row = MakeWrapRow();
        for (int i = 0; i < children.Length; i++)
        {
            row.AddView(children[i]);
        }

        scroll.AddView(row);
        parent.AddView(scroll);
    }

    private LinearLayout MakeWrapRow()
    {
        var scroll = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        return scroll;
    }

    private Button MakeToolbarButton(LinearLayout parent, Action onClick, float weight = 0f)
    {
        var btn = new Button(this)
        {
            TextSize = 11.5f,
        };
        btn.SetAllCaps(false);
        btn.SetMinWidth(Dp(34));
        btn.SetMinimumWidth(Dp(34));
        btn.SetMinHeight(Dp(38));
        btn.SetMinimumHeight(Dp(38));
        var lp = weight > 0f
            ? new LinearLayout.LayoutParams(0, Dp(38), weight)
            : new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(38));
        lp.SetMargins(0, 0, Dp(4), 0);
        btn.LayoutParameters = lp;
        btn.SetPadding(Dp(4), 0, Dp(4), 0);
        btn.SetTextColor(Color.White);
        btn.Click += (_, _) => onClick();
        parent.AddView(btn);
        return btn;
    }

    private Button MakeChipButton(string localizationKey, Color fillColor, Action onClick)
    {
        var btn = new Button(this)
        {
            TextSize = 11.0f,
        };
        btn.SetAllCaps(false);
        btn.SetMinHeight(Dp(36));
        btn.SetMinimumHeight(Dp(36));
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(36));
        lp.SetMargins(0, Dp(2), Dp(5), Dp(2));
        btn.LayoutParameters = lp;
        btn.SetPadding(Dp(10), 0, Dp(10), 0);
        btn.SetTextColor(Color.White);
        btn.Background = MakePillBackground(fillColor, Color.Argb(120, 255, 255, 255));
        btn.Click += (_, _) => onClick();
        _localizedRefreshCallbacks.Add(() => btn.Text = _session.Localization.T(localizationKey));
        return btn;
    }

    private void StyleToolbarButton(Button btn, Color bg)
    {
        btn.Background = MakePillBackground(bg, Color.Argb(95, 255, 255, 255));
    }

    private GradientDrawable MakePillBackground(Color fill, Color stroke)
    {
        var gd = new GradientDrawable();
        gd.SetColor(fill);
        gd.SetCornerRadius(Dp(8));
        gd.SetStroke(Math.Max(1, Dp(1)), stroke);
        return gd;
    }

    private int Dp(int dp) => (int)MathF.Round(dp * (Resources?.DisplayMetrics?.Density ?? 2.5f));
}
