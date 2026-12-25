using System;

namespace ColonyAutonomy.Core.Scheduling;

/// <summary>Sticky colony-wide crisis flags raised when T0 emergency events arrive or overflow the bounded queue.</summary>
[Flags]
public enum ColonyCrisisFlags : uint
{
    None = 0U,
    ActiveRaidCrisis = 1U << 0,
    MassFireCrisis = 1U << 1,
    MassCasualtyCrisis = 1U << 2,
    CriticalStarvationCrisis = 1U << 3,
    ExtremeTemperatureCrisis = 1U << 4,

    AllKnownCrises =
        ActiveRaidCrisis |
        MassFireCrisis |
        MassCasualtyCrisis |
        CriticalStarvationCrisis |
        ExtremeTemperatureCrisis,
}

public enum CriticalEventKind : byte
{
    None = 0,
    HostileThreatDetected = 1,
    IndoorFireDetected = 2,
    LifeThreateningInjury = 3,
    CriticalStarvationAlert = 4,
    ExtremeTemperatureHazard = 5,
    EvacuationRequested = 6,
    EndgameActivationRequested = 7,
}

/// <summary>Value-type urgent event queued for T0 processing without bypassing policy permissions.</summary>
public readonly record struct CriticalEvent(
    CriticalEventKind Kind,
    int TargetKey,
    float SeverityNormalized,
    long EnqueuedAtTick,
    int CoalescedCount);

/// <summary>
/// Fixed-capacity deduplicating T0 event queue.
/// Coalesces duplicate <c>(Kind, TargetKey)</c> bursts in-place and promotes overflows into sticky
/// <see cref="ColonyCrisisFlags"/> so memory and per-tick draining remain strictly bounded.
/// </summary>
public sealed class CriticalEventQueue
{
    private readonly CriticalEvent[] _buffer;
    private int _head;
    private int _count;

    public int Capacity => _buffer.Length;
    public int Count => _count;
    public long TotalEnqueuedCount { get; private set; }
    public long TotalCoalescedCount { get; private set; }
    public long TotalOverflowCount { get; private set; }
    public ColonyCrisisFlags ActiveCrisisFlags { get; private set; }

    public CriticalEventQueue(int capacity = 32)
    {
        if (capacity < 1 || capacity > 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "CriticalEventQueue capacity must be between 1 and 1024.");
        }

        _buffer = new CriticalEvent[capacity];
    }

    public static bool IsValidActiveEventKind(CriticalEventKind kind) =>
        kind >= CriticalEventKind.HostileThreatDetected &&
        kind <= CriticalEventKind.EndgameActivationRequested;

    public bool Enqueue(CriticalEventKind kind, int targetKey, float severityNormalized, long currentTick)
    {
        if (!IsValidActiveEventKind(kind) || currentTick < 0)
        {
            return false;
        }

        float clampedSeverity = float.IsFinite(severityNormalized)
            ? Math.Clamp(severityNormalized, 0.0f, 1.0f)
            : 1.0f;

        TotalEnqueuedCount++;
        ActiveCrisisFlags |= MapKindToCrisisFlag(kind);

        // 1. Coalesce in-place if (Kind, TargetKey) is already queued
        for (int i = 0; i < _count; i++)
        {
            int slot = (_head + i) % _buffer.Length;
            ref CriticalEvent existing = ref _buffer[slot];
            if (existing.Kind == kind && existing.TargetKey == targetKey)
            {
                existing = new CriticalEvent(
                    kind,
                    targetKey,
                    Math.Max(existing.SeverityNormalized, clampedSeverity),
                    Math.Max(existing.EnqueuedAtTick, currentTick),
                    existing.CoalescedCount + 1);
                TotalCoalescedCount++;
                return true;
            }
        }

        // 2. Bounded overflow policy: raise sticky crisis flag and record overflow count without reallocating
        if (_count >= _buffer.Length)
        {
            TotalOverflowCount++;
            return false;
        }

        int writeIdx = (_head + _count) % _buffer.Length;
        _buffer[writeIdx] = new CriticalEvent(kind, targetKey, clampedSeverity, currentTick, 1);
        _count++;
        return true;
    }

    public bool TryPeek(out CriticalEvent item)
    {
        if (_count == 0)
        {
            item = default;
            return false;
        }

        item = _buffer[_head];
        return true;
    }

    public bool TryDequeue(out CriticalEvent item)
    {
        if (_count == 0)
        {
            item = default;
            return false;
        }

        item = _buffer[_head];
        _buffer[_head] = default;
        _head = (_head + 1) % _buffer.Length;
        _count--;
        return true;
    }

    public int CopyPendingTo(Span<CriticalEvent> destination)
    {
        int toCopy = Math.Min(_count, destination.Length);
        for (int i = 0; i < toCopy; i++)
        {
            destination[i] = _buffer[(_head + i) % _buffer.Length];
        }

        return toCopy;
    }

    public void RestorePendingEvents(ReadOnlySpan<CriticalEvent> events)
    {
        Array.Clear(_buffer, 0, _buffer.Length);
        _head = 0;
        _count = 0;
        for (int i = 0; i < events.Length; i++)
        {
            ref readonly CriticalEvent ev = ref events[i];
            if (!IsValidActiveEventKind(ev.Kind) || ev.EnqueuedAtTick < 0)
            {
                throw new ArgumentException($"Invalid CriticalEvent during restore at index {i}.", nameof(events));
            }

            if (_count < _buffer.Length)
            {
                _buffer[_count++] = ev;
            }
            else
            {
                TotalOverflowCount++;
            }

            ActiveCrisisFlags |= MapKindToCrisisFlag(ev.Kind);
        }
    }

    public void ClearResolvedCrises(ColonyCrisisFlags maskToClear) =>
        ActiveCrisisFlags &= ~(maskToClear & ColonyCrisisFlags.AllKnownCrises);

    public void RestoreCrisisFlags(ColonyCrisisFlags flags)
    {
        if ((flags & ~ColonyCrisisFlags.AllKnownCrises) != 0U)
        {
            throw new ArgumentOutOfRangeException(nameof(flags), "ActiveCrisisFlags contains undefined crisis flag bits.");
        }

        ActiveCrisisFlags = flags;
    }

    public void ClearAll()
    {
        Array.Clear(_buffer, 0, _buffer.Length);
        _head = 0;
        _count = 0;
        ActiveCrisisFlags = ColonyCrisisFlags.None;
    }

    public static ColonyCrisisFlags MapKindToCrisisFlag(CriticalEventKind kind) => kind switch
    {
        CriticalEventKind.HostileThreatDetected => ColonyCrisisFlags.ActiveRaidCrisis,
        CriticalEventKind.IndoorFireDetected => ColonyCrisisFlags.MassFireCrisis,
        CriticalEventKind.LifeThreateningInjury => ColonyCrisisFlags.MassCasualtyCrisis,
        CriticalEventKind.CriticalStarvationAlert => ColonyCrisisFlags.CriticalStarvationCrisis,
        CriticalEventKind.ExtremeTemperatureHazard => ColonyCrisisFlags.ExtremeTemperatureCrisis,
        _ => ColonyCrisisFlags.None,
    };
}

public enum ScheduleTier : byte
{
    T0CriticalEvents = 0,
    T1Operational = 1,
    T2Strategic = 2,
    T3SocialAnalytics = 3,
    T4HistoricalMilestone = 4,
    T5ObserverVisualization = 5,
}

/// <summary>Staggered multi-frequency T0..T3 scheduling configuration from SYSTEM_ARCHITECTURE.md §4.3.</summary>
public readonly record struct PlannerScheduleConfig(
    int T0SafetyHeartbeatIntervalTicks,
    int T1OperationalIntervalTicks,
    int T1StaggerOffsetTicks,
    int T2StrategicIntervalTicks,
    int T2StaggerOffsetTicks,
    int T3AnalyticsIntervalTicks,
    int T3StaggerOffsetTicks)
{
    public static PlannerScheduleConfig CreateDefault() => new(
        T0SafetyHeartbeatIntervalTicks: 60,
        T1OperationalIntervalTicks: 250,
        T1StaggerOffsetTicks: 17,
        T2StrategicIntervalTicks: 2_500,
        T2StaggerOffsetTicks: 83,
        T3AnalyticsIntervalTicks: 15_000,
        T3StaggerOffsetTicks: 197);

    public PlannerScheduleConfig Validate()
    {
        if (T0SafetyHeartbeatIntervalTicks < 1 ||
            T1OperationalIntervalTicks < 1 ||
            T2StrategicIntervalTicks < 1 ||
            T3AnalyticsIntervalTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(T0SafetyHeartbeatIntervalTicks), "Schedule intervals must be >= 1 tick.");
        }

        if (T1StaggerOffsetTicks < 0 || T2StaggerOffsetTicks < 0 || T3StaggerOffsetTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(T1StaggerOffsetTicks), "Stagger offsets must be >= 0.");
        }

        return this;
    }

    public bool IsTierDue(ScheduleTier tier, long gameTick) => tier switch
    {
        ScheduleTier.T0CriticalEvents => (gameTick % T0SafetyHeartbeatIntervalTicks) == 0,
        ScheduleTier.T1Operational => ((gameTick + T1StaggerOffsetTicks) % T1OperationalIntervalTicks) == 0,
        ScheduleTier.T2Strategic => ((gameTick + T2StaggerOffsetTicks) % T2StrategicIntervalTicks) == 0,
        ScheduleTier.T3SocialAnalytics => ((gameTick + T3StaggerOffsetTicks) % T3AnalyticsIntervalTicks) == 0,
        _ => false,
    };
}

/// <summary>
/// Structural operation caps and optional cooperative monotonic-clock budgets.
/// Deterministic replay mode (<see cref="EnableWallClockDeferral"/> = <c>false</c>) uses strictly operation counts;
/// cooperative runtime mode (<c>true</c>) additionally defers non-critical T1..T3 slices when tick/frame clock caps are reached.
/// </summary>
public readonly record struct PlannerBudgetConfig(
    int MaxEventsProcessedPerTick,
    int MaxEntitiesScannedPerSlice,
    int MaxHtnNodesPerSlice,
    int MaxLightweightMutationsPerTick,
    int MaxSpatialMutationsPerTick,
    bool EnableWallClockDeferral,
    double MaxTickSliceMicroseconds,
    double MaxCumulativeFrameMicroseconds)
{
    public static PlannerBudgetConfig CreateDeterministicDefault() => new(
        MaxEventsProcessedPerTick: 4,
        MaxEntitiesScannedPerSlice: 16,
        MaxHtnNodesPerSlice: 32,
        MaxLightweightMutationsPerTick: 2,
        MaxSpatialMutationsPerTick: 1,
        EnableWallClockDeferral: false,
        MaxTickSliceMicroseconds: 250.0,
        MaxCumulativeFrameMicroseconds: 750.0);

    public static PlannerBudgetConfig CreateCooperativeRuntimeDefault() =>
        CreateDeterministicDefault() with { EnableWallClockDeferral = true };

    public PlannerBudgetConfig Validate()
    {
        if (MaxEventsProcessedPerTick < 1 ||
            MaxEntitiesScannedPerSlice < 1 ||
            MaxHtnNodesPerSlice < 1 ||
            MaxLightweightMutationsPerTick < 1 ||
            MaxSpatialMutationsPerTick < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEventsProcessedPerTick), "Operation caps must all be >= 1.");
        }

        if (!double.IsFinite(MaxTickSliceMicroseconds) || MaxTickSliceMicroseconds <= 0.0 ||
            !double.IsFinite(MaxCumulativeFrameMicroseconds) || MaxCumulativeFrameMicroseconds <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTickSliceMicroseconds), "Microsecond budgets must be finite and > 0.");
        }

        return this;
    }
}
