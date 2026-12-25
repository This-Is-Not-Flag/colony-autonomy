using System;
using System.Globalization;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;

namespace ColonyAutonomy.Core.Diagnostics;

/// <summary>
/// Preallocated fixed-capacity generic ring buffer with O(1) wrap-around overwrite and zero-allocation span export.
/// </summary>
public sealed class BoundedRingBuffer<T>
    where T : struct
{
    private readonly T[] _buffer;
    private int _head;
    private int _count;

    public int Capacity => _buffer.Length;
    public int Count => _count;
    public long TotalAppendedCount { get; private set; }
    public long OverwrittenCount { get; private set; }

    public BoundedRingBuffer(int capacity)
    {
        if (capacity < 1 || capacity > 16_384)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "BoundedRingBuffer capacity must be between 1 and 16384.");
        }

        _buffer = new T[capacity];
    }

    public void Append(in T item)
    {
        TotalAppendedCount++;
        if (_count < _buffer.Length)
        {
            int writeIdx = (_head + _count) % _buffer.Length;
            _buffer[writeIdx] = item;
            _count++;
            return;
        }

        _buffer[_head] = item;
        _head = (_head + 1) % _buffer.Length;
        OverwrittenCount++;
    }

    public T GetChronologicalAt(int index)
    {
        if ((uint)index >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return _buffer[(_head + index) % _buffer.Length];
    }

    public T Latest
    {
        get
        {
            if (_count == 0)
            {
                throw new InvalidOperationException("Ring buffer is empty.");
            }

            return GetChronologicalAt(_count - 1);
        }
    }

    public int CopyChronologicalTo(Span<T> destination)
    {
        int toCopy = Math.Min(_count, destination.Length);
        int startLogical = _count - toCopy;
        for (int i = 0; i < toCopy; i++)
        {
            destination[i] = _buffer[(_head + startLogical + i) % _buffer.Length];
        }

        return toCopy;
    }

    public void Clear()
    {
        Array.Clear(_buffer, 0, _buffer.Length);
        _head = 0;
        _count = 0;
    }
}

public enum DecisionOutcome : byte
{
    NoOpHoldSteady = 0,
    ProposedExecutable = 1,
    ProposedAdvisoryOnly = 2,
    BlockedByPermission = 3,
    BlockedByMissingCapability = 4,
    BlockedByBackoff = 5,
    BlockedByStaleOrUnknownState = 6,
    BlockedByManualOverride = 7,
    DeferredByBudget = 8,
    ContradictionFallback = 9,
}

/// <summary>
/// Compact value-type decision explanation record using pre-interned localization keys and numeric fields
/// so steady-state tick processing incurs zero string formatting or heap allocations.
/// </summary>
public readonly record struct DecisionRecord(
    ulong SequenceId,
    long GameTick,
    SnapshotGeneration SnapshotGeneration,
    ProfileId ActiveProfile,
    ObjectiveId ActiveObjective,
    AutonomyOperatingMode OperatingMode,
    DirectiveDomain SelectedDirective,
    CommandKind ChosenCommand,
    float PrimaryMetricValue,
    float SelectedUtilityScore,
    PolicyConstraintFlags ActiveConstraints,
    DirectiveDomain TopRejectedDirective,
    float TopRejectedScore,
    DecisionOutcome Outcome,
    string ReasonLocalizationKey,
    bool IsExperimentalSession);

public enum HistoricalMilestoneKind : byte
{
    None = 0,
    OperatingModeChanged = 1,
    CrisisActivated = 2,
    CrisisResolved = 3,
    PolicyContradictionDetected = 4,
    EmergencyStopEngaged = 5,
    ObjectiveCompleted = 6,
}

public readonly record struct HistoricalMilestoneRecord(
    long GameTick,
    HistoricalMilestoneKind Kind,
    ProfileId ActiveProfile,
    ObjectiveId ActiveObjective,
    string LocalizationKey,
    float NumericParameter);

/// <summary>
/// Lazy T5 formatting utility invoked ONLY when the Observer Decision Inspector UI or a diagnostic test
/// explicitly requests formatted text — never executed on simulation tick hot paths.
/// </summary>
public static class DecisionExplanationFormatter
{
    public static string FormatCompactSummary(in DecisionRecord record) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"[t={record.GameTick} gen={record.SnapshotGeneration.Value} mode={record.OperatingMode} profile={record.ActiveProfile}] " +
            $"directive={record.SelectedDirective} (u={record.SelectedUtilityScore:F3}, metric={record.PrimaryMetricValue:F2}) -> " +
            $"cmd={record.ChosenCommand} [{record.Outcome}] reason={record.ReasonLocalizationKey} " +
            $"rejected={record.TopRejectedDirective}({record.TopRejectedScore:F3}) constraints={record.ActiveConstraints}");
}
