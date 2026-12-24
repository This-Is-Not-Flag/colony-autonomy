using System;

namespace ColonyAutonomy.Core.State;

/// <summary>Explicitly distinguishes missing/unobserved metrics from measured zero values.</summary>
public enum MetricState : byte
{
    /// <summary>Default uninitialized state: value has NOT been observed and must never be treated as zero.</summary>
    Unknown = 0,
    /// <summary>Metric was observed at <see cref="ObservedValue{T}.ObservedAtTick"/>.</summary>
    Valid = 1,
    /// <summary>Subsystem or capability is absent/disabled in the current runtime session.</summary>
    Unavailable = 2,
}

/// <summary>Diagnostic reason why an observed metric failed freshness or validity checks.</summary>
public enum ObservationIssue : byte
{
    None = 0,
    Unknown = 1,
    Unavailable = 2,
    Stale = 3,
    FutureTimestamp = 4,
    NonFinite = 5,
}

/// <summary>
/// Value-type wrapper around a colony metric where <c>default</c> is strictly <see cref="MetricState.Unknown"/>,
/// preventing missing observations from silently evaluating as <c>0</c>.
/// </summary>
public readonly record struct ObservedValue<T>(
    T RawValue,
    MetricState State,
    long ObservedAtTick)
    where T : struct
{
    public bool IsKnown => State == MetricState.Valid;

    public bool TryGetFresh(
        long currentTick,
        long maxStalenessTicks,
        out T value,
        out ObservationIssue issue)
    {
        if (State == MetricState.Unknown)
        {
            value = default;
            issue = ObservationIssue.Unknown;
            return false;
        }

        if (State == MetricState.Unavailable)
        {
            value = default;
            issue = ObservationIssue.Unavailable;
            return false;
        }

        if (State != MetricState.Valid)
        {
            value = default;
            issue = ObservationIssue.Unknown;
            return false;
        }

        if (ObservedAtTick < 0 || ObservedAtTick > currentTick)
        {
            value = default;
            issue = ObservationIssue.FutureTimestamp;
            return false;
        }

        if (maxStalenessTicks >= 0 && (currentTick - ObservedAtTick) > maxStalenessTicks)
        {
            value = default;
            issue = ObservationIssue.Stale;
            return false;
        }

        if (RawValue is float f && !float.IsFinite(f))
        {
            value = default;
            issue = ObservationIssue.NonFinite;
            return false;
        }

        if (RawValue is double d && !double.IsFinite(d))
        {
            value = default;
            issue = ObservationIssue.NonFinite;
            return false;
        }

        value = RawValue;
        issue = ObservationIssue.None;
        return true;
    }
}

public static class ObservedValue
{
    public static ObservedValue<T> Unknown<T>()
        where T : struct => default;

    public static ObservedValue<T> Unavailable<T>(long observedAtTick = 0)
        where T : struct => new(default, MetricState.Unavailable, observedAtTick);

    public static ObservedValue<int> Known(int value, long observedAtTick)
    {
        if (observedAtTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(observedAtTick), "Observation tick must be non-negative.");
        }

        return new ObservedValue<int>(value, MetricState.Valid, observedAtTick);
    }

    public static ObservedValue<float> Known(float value, long observedAtTick)
    {
        if (observedAtTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(observedAtTick), "Observation tick must be non-negative.");
        }

        if (!float.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Observed float metric must be finite (NaN/Infinity prohibited).");
        }

        return new ObservedValue<float>(value, MetricState.Valid, observedAtTick);
    }

    public static ObservedValue<bool> Known(bool value, long observedAtTick)
    {
        if (observedAtTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(observedAtTick), "Observation tick must be non-negative.");
        }

        return new ObservedValue<bool>(value, MetricState.Valid, observedAtTick);
    }
}
