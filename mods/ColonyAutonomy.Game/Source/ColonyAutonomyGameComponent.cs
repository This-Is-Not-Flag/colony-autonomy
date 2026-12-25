// Clean-room RimWorld 1.7 main-thread Mod and GameComponent bridge skeleton.
// Compiled locally ONLY against a verified, legally acquired RIMWORLD_DIR (1.7.5028 rev893).
// Runtime execution on RimWorld 1.7 and physical Android Port17 remains LOCAL_REQUIRED / NOT_TESTED.

using System;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;
using ColonyAutonomy.Observer;
using Verse;

namespace ColonyAutonomy.Game;

/// <summary>RimWorld 1.7 mod entry point initializing clean-room metadata logging without mutating vanilla defs.</summary>
public sealed class ColonyAutonomyMod : Mod
{
    public const string ModVersion = "0.1.0-prototype";

    public ColonyAutonomyMod(ModContentPack content) : base(content)
    {
        string rwVersion = "unknown";
        try
        {
            rwVersion = VersionControl.CurrentVersionString ?? "unknown";
        }
        catch (Exception)
        {
            // Keep initialization diagnostic non-fatal.
        }

        Log.Message($"[ColonyAutonomy] initialized version={ModVersion} runtime={Environment.Version} rimworld={rwVersion}");
    }
}

/// <summary>
/// Single-main-thread RimWorld 1.7 <see cref="GameComponent"/> wiring <see cref="SynchronousMainThreadAdapter"/>
/// and <see cref="ObserverController"/> to <c>GameComponentTick</c> and clean-removable <c>Verse.Scribe</c> persistence.
/// Starts inactive in <c>Classic</c> mode until explicitly enabled by the observer.
/// </summary>
public sealed class ColonyAutonomyGameComponent : GameComponent, ISaveStatePersistenceBridge
{
    private SynchronousMainThreadAdapter? _adapter;
    private ObserverController? _observer;
    private string _serializedEnvelope = string.Empty;
    private long _frameCounter;

    public ObserverController? Observer => _observer;

    public ColonyAutonomyGameComponent(Verse.Game game)
    {
    }

    public override void FinalizeInit()
    {
        base.FinalizeInit();
        EnsureInitialized();
        if (_adapter is not null && !string.IsNullOrWhiteSpace(_serializedEnvelope))
        {
            try
            {
                _adapter.ImportPersistentEnvelopeJson(_serializedEnvelope);
            }
            catch (Exception ex)
            {
                Log.Warning($"[ColonyAutonomy] ignored incompatible persisted state; reverting to Classic defaults ({ex.Message})");
                _serializedEnvelope = string.Empty;
            }
        }
    }

    public override void GameComponentTick()
    {
        base.GameComponentTick();
        if (_adapter is null || _observer is null)
        {
            return;
        }

        _frameCounter++;
        _adapter.StepAndExecuteOnMainThread(
            frameId: _frameCounter,
            observerPanelOpen: _observer.IsObserverPanelOpen);
    }

    public override void ExposeData()
    {
        base.ExposeData();
        if (Scribe.mode == LoadSaveMode.Saving && _adapter is not null)
        {
            _serializedEnvelope = _adapter.ExportPersistentEnvelopeJson();
        }

        Scribe_Values.Look(ref _serializedEnvelope, "colonyAutonomyAdapterStateJson", string.Empty);
    }

    public void WriteSerializedState(string key, string utf8Payload) => _serializedEnvelope = utf8Payload;

    public bool TryReadSerializedState(string key, out string utf8Payload)
    {
        utf8Payload = _serializedEnvelope;
        return !string.IsNullOrWhiteSpace(utf8Payload);
    }

    public void ClearSerializedState(string key) => _serializedEnvelope = string.Empty;

    private void EnsureInitialized()
    {
        if (_adapter is not null)
        {
            return;
        }

        var port17Bridge = new Port17ReflectionBridge();
        string rwVersion = VersionControl.CurrentVersionString ?? "unknown";
        var hostDesc = new HostRuntimeDescriptor(
            RimWorldVersionString: rwVersion,
            DotNetMajorVersion: Environment.Version.Major,
            HasWaylithWindowing: Type.GetType("Waylith.Windowing.Window, Waylith.Windowing", throwOnError: false) is not null,
            IsAndroidPort17Host: port17Bridge.IsPort17RuntimePresent,
            ModPrepRulesVersion: HostRuntimeDescriptor.DocumentedModPrepRulesVersion,
            HarmonyVersion: "3.0.4",
            GodModeActive: DebugSettings.godMode,
            UnofficialDrmEmulatorDetected: false,
            ExposedCapabilities: ColonyCapabilityFlags.BaseSurvivalDefault);

        CompatibilityCheckResult compat = RimWorld17CompatibilityValidator.ValidateHostRuntime(in hostDesc);
        if (!compat.IsCompatible)
        {
            Log.Warning("[ColonyAutonomy] compatibility gate held autonomy inactive: " + string.Join("; ", compat.Errors));
            return;
        }

        var engine = new ColonyPlannerEngine();
        var readerAndSink = new ReadOnlySafeBootstrapBridge();
        _adapter = new SynchronousMainThreadAdapter(engine, readerAndSink, readerAndSink, hostDesc);
        var perf = new PerformanceProfileCoordinator(port17Bridge);
        _observer = new ObserverController(_adapter, perf);
    }

    /// <summary>
    /// Fail-closed bootstrap bridge keeping game mutations disabled until RimWorld 1.7 live map bindings
    /// are verified locally in CA-005 against a lawful RIMWORLD_DIR installation.
    /// </summary>
    private sealed class ReadOnlySafeBootstrapBridge : IGameWorldReader, IMainThreadActionSink
    {
        public ColonyStateSnapshot CaptureSnapshotSlice(int maxEntitiesToScan) => default;

        public ActionFeedbackOutcome ExecuteLegitimateAction(
            in ProposedCommand proposal,
            in ColonyStateSnapshot liveSnapshot,
            in ExecutionLeaseToken lease) =>
            ActionFeedbackOutcome.FailedCapabilityUnavailable;
    }
}
