using System;
using ColonyAutonomy.Adapter;

namespace ColonyAutonomy.Observer;

/// <summary>Five planned Android performance profiles documented in SYSTEM_ARCHITECTURE.md §3.2.</summary>
public enum AndroidPerformanceProfile : byte
{
    Economy = 0,
    Balanced = 1,
    Performance = 2,
    SimulationPriority = 3,
    Adaptive = 4,
}

/// <summary>Applied runtime rendering/scheduling parameters pushed through <see cref="IPort17RuntimeBridge"/>.</summary>
public readonly record struct AppliedPerformanceProfileSettings(
    AndroidPerformanceProfile Profile,
    int TargetFpsCap,
    Port17ScheduleMode ScheduleMode,
    float AiCadenceMultiplier,
    int ObserverUiRefreshHz,
    bool AdaptiveThrottleActive,
    bool AppliedToPort17Bridge);

/// <summary>
/// Coordinates Colony Autonomy's 5 performance profiles with Port17's <c>FrameRate.cs</c>
/// (<c>30/60/90/120</c> FPS and <c>Default/Frames/Ticks</c> tick scheduling) and adaptive thermal/TPS hysteresis.
/// </summary>
public sealed class PerformanceProfileCoordinator
{
    public const int AdaptiveThermalTriggerStatus = 2;
    public const int AdaptiveThermalRecoverStatus = 0;
    public const float AdaptiveLowTpsTriggerRatio = 0.85f;
    public const float AdaptiveRecoverTpsRatio = 0.95f;
    public const long AdaptiveMinHoldTicks = 600L;

    private readonly IPort17RuntimeBridge _bridge;
    private AndroidPerformanceProfile _selectedProfile = AndroidPerformanceProfile.Balanced;
    private bool _adaptiveThrottled;
    private long _lastAdaptiveTransitionTick = -AdaptiveMinHoldTicks;
    private AppliedPerformanceProfileSettings _currentSettings;

    public AndroidPerformanceProfile SelectedProfile => _selectedProfile;
    public bool IsAdaptiveThrottled => _adaptiveThrottled;
    public AppliedPerformanceProfileSettings CurrentSettings => _currentSettings;

    public PerformanceProfileCoordinator(IPort17RuntimeBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _currentSettings = ApplyProfileInternal(AndroidPerformanceProfile.Balanced, throttled: false);
    }

    public AppliedPerformanceProfileSettings SelectProfile(AndroidPerformanceProfile profile, long currentTick = 0)
    {
        if ((byte)profile > (byte)AndroidPerformanceProfile.Adaptive)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), $"Undefined AndroidPerformanceProfile '{profile}'.");
        }

        _selectedProfile = profile;
        if (profile != AndroidPerformanceProfile.Adaptive)
        {
            _adaptiveThrottled = false;
            _currentSettings = ApplyProfileInternal(profile, throttled: false);
            return _currentSettings;
        }

        _lastAdaptiveTransitionTick = currentTick - AdaptiveMinHoldTicks;
        return EvaluateAdaptiveTelemetry(currentTick);
    }

    /// <summary>
    /// Evaluates live Port17 thermal status and realized-to-target TPS ratio when <see cref="AndroidPerformanceProfile.Adaptive"/>
    /// is selected, applying hysteresis so FPS/cadence do not oscillate rapidly under borderline thermal load.
    /// </summary>
    public AppliedPerformanceProfileSettings EvaluateAdaptiveTelemetry(long currentTick)
    {
        if (_selectedProfile != AndroidPerformanceProfile.Adaptive)
        {
            return _currentSettings;
        }

        int thermal = _bridge.CurrentThermalStatus;
        float tpsRatio = _bridge.RealizedToTargetTpsRatio;
        bool shouldThrottle = thermal >= AdaptiveThermalTriggerStatus ||
                              (float.IsFinite(tpsRatio) && tpsRatio < AdaptiveLowTpsTriggerRatio);
        bool canRecover = thermal <= AdaptiveThermalRecoverStatus &&
                          (!float.IsFinite(tpsRatio) || tpsRatio >= AdaptiveRecoverTpsRatio);

        if (!_adaptiveThrottled && shouldThrottle)
        {
            _adaptiveThrottled = true;
            _lastAdaptiveTransitionTick = currentTick;
            _currentSettings = ApplyProfileInternal(AndroidPerformanceProfile.Adaptive, throttled: true);
        }
        else if (_adaptiveThrottled && canRecover && (currentTick - _lastAdaptiveTransitionTick) >= AdaptiveMinHoldTicks)
        {
            _adaptiveThrottled = false;
            _lastAdaptiveTransitionTick = currentTick;
            _currentSettings = ApplyProfileInternal(AndroidPerformanceProfile.Adaptive, throttled: false);
        }
        else if (_currentSettings.Profile != AndroidPerformanceProfile.Adaptive)
        {
            _currentSettings = ApplyProfileInternal(AndroidPerformanceProfile.Adaptive, throttled: _adaptiveThrottled);
        }

        return _currentSettings;
    }

    private AppliedPerformanceProfileSettings ApplyProfileInternal(AndroidPerformanceProfile profile, bool throttled)
    {
        (int fps, Port17ScheduleMode sched, float cadence, int uiHz) = profile switch
        {
            AndroidPerformanceProfile.Economy => (30, Port17ScheduleMode.Frames, 1.5f, 1),
            AndroidPerformanceProfile.Balanced => (60, Port17ScheduleMode.Default, 1.0f, 2),
            AndroidPerformanceProfile.Performance => (90, Port17ScheduleMode.Frames, 1.0f, 4),
            AndroidPerformanceProfile.SimulationPriority => (30, Port17ScheduleMode.Ticks, 1.0f, 1),
            AndroidPerformanceProfile.Adaptive when throttled => (30, Port17ScheduleMode.Frames, 2.0f, 1),
            AndroidPerformanceProfile.Adaptive => (60, Port17ScheduleMode.Default, 1.0f, 2),
            _ => (60, Port17ScheduleMode.Default, 1.0f, 2),
        };

        bool applied = _bridge.TryApplyFrameRatePolicy(fps, sched);
        return new AppliedPerformanceProfileSettings(
            Profile: profile,
            TargetFpsCap: fps,
            ScheduleMode: sched,
            AiCadenceMultiplier: cadence,
            ObserverUiRefreshHz: uiHz,
            AdaptiveThrottleActive: throttled,
            AppliedToPort17Bridge: applied);
    }
}
