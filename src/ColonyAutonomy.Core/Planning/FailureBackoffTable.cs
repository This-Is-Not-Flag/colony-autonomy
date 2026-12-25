using System;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Primitives;

namespace ColonyAutonomy.Core.Planning;

public readonly record struct FailureBackoffEntry(
    ActionSignatureKey Signature,
    int ConsecutiveFailures,
    long LastUpdatedTick,
    long NextRetryTick,
    ActionFeedbackOutcome LastOutcome);

/// <summary>
/// Fixed-capacity bounded exponential failure backoff and action cooldown tracker.
/// Prevents infinite retries of impossible actions while evicting oldest entries deterministically when full.
/// </summary>
public sealed class FailureBackoffTable
{
    private static readonly int[] ExponentialBackoffScheduleTicks = [250, 1_000, 5_000, 30_000];

    private readonly FailureBackoffEntry[] _entries;
    private int _count;

    public int Capacity => _entries.Length;
    public int Count => _count;
    public long TotalEvictions { get; private set; }

    public FailureBackoffTable(int capacity = 64)
    {
        if (capacity < 1 || capacity > 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "FailureBackoffTable capacity must be between 1 and 1024.");
        }

        _entries = new FailureBackoffEntry[capacity];
    }

    public bool IsBackedOffOrCoolingDown(ActionSignatureKey signature, long currentTick, out FailureBackoffEntry entry)
    {
        int idx = FindIndex(signature);
        if (idx < 0)
        {
            entry = default;
            return false;
        }

        entry = _entries[idx];
        return currentTick < entry.NextRetryTick;
    }

    public bool IsInFailureBackoff(ActionSignatureKey signature, long currentTick, out FailureBackoffEntry entry)
    {
        int idx = FindIndex(signature);
        if (idx < 0)
        {
            entry = default;
            return false;
        }

        entry = _entries[idx];
        return entry.ConsecutiveFailures > 0 && currentTick < entry.NextRetryTick;
    }

    public bool IsInProposalCooldown(ActionSignatureKey signature, long currentTick, out FailureBackoffEntry entry)
    {
        int idx = FindIndex(signature);
        if (idx < 0)
        {
            entry = default;
            return false;
        }

        entry = _entries[idx];
        return entry.ConsecutiveFailures == 0 && currentTick < entry.NextRetryTick;
    }

    public void RecordProposalCooldown(ActionSignatureKey signature, long currentTick, int cooldownTicks)
    {
        if (cooldownTicks <= 0)
        {
            return;
        }

        int idx = FindIndex(signature);
        if (idx >= 0)
        {
            FailureBackoffEntry existing = _entries[idx];
            if (existing.ConsecutiveFailures == 0 && existing.NextRetryTick > currentTick + cooldownTicks)
            {
                return;
            }

            if (existing.ConsecutiveFailures == 0)
            {
                _entries[idx] = new FailureBackoffEntry(
                    signature,
                    0,
                    currentTick,
                    currentTick + cooldownTicks,
                    ActionFeedbackOutcome.Succeeded);
            }

            return;
        }

        InsertOrReplaceOldest(new FailureBackoffEntry(
            signature,
            0,
            currentTick,
            currentTick + cooldownTicks,
            ActionFeedbackOutcome.Succeeded));
    }

    public FailureBackoffEntry RecordFeedback(in ActionExecutionFeedback feedback, int successCooldownTicks = 250)
    {
        if (!feedback.CommandId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(feedback), "Feedback CommandId must be non-zero.");
        }

        if (!EnumValidation.IsActionCommandKind(feedback.Signature.Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(feedback), "Feedback Signature.Kind must be a defined action CommandKind.");
        }

        if (!CommandPolicyRegistry.IsDefinedFeedbackOutcome(feedback.Outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(feedback), "Feedback Outcome is not a defined ActionFeedbackOutcome.");
        }

        if (feedback.ReportedAtTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(feedback), "Feedback ReportedAtTick must be >= 0.");
        }

        int idx = FindIndex(feedback.Signature);

        if (feedback.Outcome == ActionFeedbackOutcome.Succeeded)
        {
            var clean = new FailureBackoffEntry(
                feedback.Signature,
                ConsecutiveFailures: 0,
                LastUpdatedTick: feedback.ReportedAtTick,
                NextRetryTick: feedback.ReportedAtTick + Math.Max(0, successCooldownTicks),
                LastOutcome: ActionFeedbackOutcome.Succeeded);
            if (idx >= 0)
            {
                _entries[idx] = clean;
            }
            else if (successCooldownTicks > 0)
            {
                InsertOrReplaceOldest(clean);
            }

            return clean;
        }

        int newFailures = idx >= 0 ? (_entries[idx].ConsecutiveFailures + 1) : 1;
        int tierIdx = Math.Min(newFailures - 1, ExponentialBackoffScheduleTicks.Length - 1);
        int delayTicks = ExponentialBackoffScheduleTicks[tierIdx];
        var updated = new FailureBackoffEntry(
            feedback.Signature,
            ConsecutiveFailures: newFailures,
            LastUpdatedTick: feedback.ReportedAtTick,
            NextRetryTick: feedback.ReportedAtTick + delayTicks,
            LastOutcome: feedback.Outcome);

        if (idx >= 0)
        {
            _entries[idx] = updated;
        }
        else
        {
            InsertOrReplaceOldest(updated);
        }

        return updated;
    }

    public int CopyActiveEntriesTo(Span<FailureBackoffEntry> destination)
    {
        int toCopy = Math.Min(_count, destination.Length);
        _entries.AsSpan(0, toCopy).CopyTo(destination);
        return toCopy;
    }

    public void RestoreEntries(ReadOnlySpan<FailureBackoffEntry> entries)
    {
        Clear();
        int limit = Math.Min(entries.Length, _entries.Length);
        for (int i = 0; i < limit; i++)
        {
            _entries[i] = entries[i];
        }

        _count = limit;
    }

    public void Clear()
    {
        Array.Clear(_entries, 0, _count);
        _count = 0;
    }

    private int FindIndex(ActionSignatureKey signature)
    {
        for (int i = 0; i < _count; i++)
        {
            if (_entries[i].Signature == signature)
            {
                return i;
            }
        }

        return -1;
    }

    private void InsertOrReplaceOldest(in FailureBackoffEntry entry)
    {
        if (_count < _entries.Length)
        {
            _entries[_count++] = entry;
            return;
        }

        // Deterministic eviction: evict lowest LastUpdatedTick (tie-break by lowest index)
        int oldestIdx = 0;
        long oldestTick = _entries[0].LastUpdatedTick;
        for (int i = 1; i < _entries.Length; i++)
        {
            if (_entries[i].LastUpdatedTick < oldestTick)
            {
                oldestTick = _entries[i].LastUpdatedTick;
                oldestIdx = i;
            }
        }

        _entries[oldestIdx] = entry;
        TotalEvictions++;
    }
}
