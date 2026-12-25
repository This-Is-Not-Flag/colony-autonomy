// Clean-room reflection bridge composing with Port17's PortMobile.FrameRate without conflicting Harmony transpilers.
// Local RimWorld 1.7 / Android runtime execution remains LOCAL_REQUIRED / NOT_TESTED until compiled against a verified RIMWORLD_DIR.

using System;
using System.Reflection;
using ColonyAutonomy.Adapter;

namespace ColonyAutonomy.Game;

/// <summary>
/// Optional reflection-only bridge to Port17's <c>PortMobile.FrameRate</c> type when running under Android Port17.
/// Degrades gracefully to a safe no-op on desktop PC RimWorld 1.7 when <c>PortMobile</c> is not loaded.
/// </summary>
public sealed class Port17ReflectionBridge : IPort17RuntimeBridge
{
    private readonly Type? _frameRateType;
    private int _currentTargetFps = 60;
    private Port17ScheduleMode _currentScheduleMode = Port17ScheduleMode.Default;

    public bool IsPort17RuntimePresent => _frameRateType is not null;
    public int CurrentTargetFpsCap => _currentTargetFps;
    public Port17ScheduleMode CurrentScheduleMode => _currentScheduleMode;
    public int CurrentThermalStatus => 0;
    public float RealizedToTargetTpsRatio => 1.0f;

    public Port17ReflectionBridge()
    {
        _frameRateType = Type.GetType("PortMobile.FrameRate, PortMobile", throwOnError: false);
    }

    public bool TryApplyFrameRatePolicy(int targetFpsCap, Port17ScheduleMode scheduleMode)
    {
        if (targetFpsCap is not (30 or 60 or 90 or 120))
        {
            return false;
        }

        _currentTargetFps = targetFpsCap;
        _currentScheduleMode = scheduleMode;
        if (_frameRateType is null)
        {
            return false;
        }

        try
        {
            MethodInfo? applyMethod = _frameRateType.GetMethod(
                "Apply",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(int), typeof(int) },
                modifiers: null);
            if (applyMethod is null)
            {
                return false;
            }

            applyMethod.Invoke(null, new object[] { targetFpsCap, (int)scheduleMode });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
