using System;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Planning;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Scoring;

namespace ColonyAutonomy.Core.Persistence;

/// <summary>
/// Versioned, game-save-format-independent persistence contract for <see cref="ColonyAutonomy.Core"/>.
/// In CA-005, <c>ColonyAutonomy.Game</c>'s <c>GameComponent</c>/<c>MapComponent</c> maps this DTO to <c>Verse.Scribe</c>
/// XML nodes so removing the mod leaves vanilla RimWorld saves intact.
/// </summary>
public sealed record PlannerPersistentStateDto(
    int SchemaVersion,
    WorldId BoundWorldId,
    MapId BoundMapId,
    SnapshotGeneration LastAcceptedGeneration,
    long LastProcessedTick,
    AuthorityEpoch AuthorityEpoch,
    ulong NextCommandSequence,
    ulong NextDecisionSequence,
    ColonyPolicyConfig Policy,
    ManualOverrideState ManualOverride,
    ActiveDirectiveCommitment ActiveCommitment,
    ColonyCrisisFlags ActiveCrisisFlags,
    FailureBackoffEntry[] BackoffEntries,
    HistoricalMilestoneRecord[] Milestones,
    CriticalEvent[]? PendingCriticalEvents = null)
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxPersistedBackoffEntries = 256;
    public const int MaxPersistedMilestones = 512;
    public const int MaxPersistedCriticalEvents = 1024;

    public void ValidateForRestore()
    {
        if (SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException($"Unsupported PlannerPersistentStateDto SchemaVersion {SchemaVersion} (expected {CurrentSchemaVersion}).");
        }

        if ((BoundWorldId.IsValid != BoundMapId.IsValid) ||
            (!BoundWorldId.IsValid && LastAcceptedGeneration.IsValid))
        {
            throw new ArgumentException("Inconsistent BoundWorldId/BoundMapId/LastAcceptedGeneration tuple in persistent state.");
        }

        if (LastProcessedTick < -1L)
        {
            throw new ArgumentOutOfRangeException(nameof(LastProcessedTick), "LastProcessedTick cannot be < -1.");
        }

        _ = Policy.ValidateAndClamp();
        _ = ManualOverride.Validate();

        if (!EnumValidation.IsDefinedDirectiveDomain(ActiveCommitment.Domain))
        {
            throw new ArgumentOutOfRangeException(nameof(ActiveCommitment), "ActiveCommitment contains an undefined DirectiveDomain.");
        }

        if ((ActiveCrisisFlags & ~ColonyCrisisFlags.AllKnownCrises) != 0U)
        {
            throw new ArgumentOutOfRangeException(nameof(ActiveCrisisFlags), "ActiveCrisisFlags contains undefined crisis flag bits.");
        }

        if (BackoffEntries is null || BackoffEntries.Length > MaxPersistedBackoffEntries)
        {
            throw new ArgumentException($"BackoffEntries must be non-null and <= {MaxPersistedBackoffEntries} items.", nameof(BackoffEntries));
        }

        for (int i = 0; i < BackoffEntries.Length; i++)
        {
            ref readonly FailureBackoffEntry b = ref BackoffEntries[i];
            if (!EnumValidation.IsActionCommandKind(b.Signature.Kind) ||
                !CommandPolicyRegistry.IsDefinedFeedbackOutcome(b.LastOutcome) ||
                b.ConsecutiveFailures < 0 ||
                b.LastUpdatedTick < 0)
            {
                throw new ArgumentException($"Invalid FailureBackoffEntry at index {i}.", nameof(BackoffEntries));
            }
        }

        if (Milestones is null || Milestones.Length > MaxPersistedMilestones)
        {
            throw new ArgumentException($"Milestones must be non-null and <= {MaxPersistedMilestones} items.", nameof(Milestones));
        }

        for (int i = 0; i < Milestones.Length; i++)
        {
            ref readonly HistoricalMilestoneRecord m = ref Milestones[i];
            if ((byte)m.Kind > (byte)HistoricalMilestoneKind.ObjectiveCompleted ||
                m.Kind == HistoricalMilestoneKind.None ||
                m.GameTick < 0 ||
                !m.ActiveProfile.IsWellFormed ||
                !m.ActiveObjective.IsWellFormed ||
                !float.IsFinite(m.NumericParameter) ||
                string.IsNullOrWhiteSpace(m.LocalizationKey))
            {
                throw new ArgumentException($"Invalid HistoricalMilestoneRecord at index {i}.", nameof(Milestones));
            }
        }

        if (PendingCriticalEvents is not null)
        {
            if (PendingCriticalEvents.Length > MaxPersistedCriticalEvents)
            {
                throw new ArgumentException($"PendingCriticalEvents must be <= {MaxPersistedCriticalEvents} items.", nameof(PendingCriticalEvents));
            }

            for (int i = 0; i < PendingCriticalEvents.Length; i++)
            {
                ref readonly CriticalEvent ev = ref PendingCriticalEvents[i];
                if (!CriticalEventQueue.IsValidActiveEventKind(ev.Kind) ||
                    ev.EnqueuedAtTick < 0 ||
                    ev.CoalescedCount < 1 ||
                    !float.IsFinite(ev.SeverityNormalized) ||
                    ev.SeverityNormalized < 0.0f ||
                    ev.SeverityNormalized > 1.0f)
                {
                    throw new ArgumentException($"Invalid CriticalEvent at index {i}.", nameof(PendingCriticalEvents));
                }
            }
        }
    }
}
