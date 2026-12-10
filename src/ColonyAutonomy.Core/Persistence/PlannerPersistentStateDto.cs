using System;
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
    ulong NextCommandSequence,
    ulong NextDecisionSequence,
    ColonyPolicyConfig Policy,
    ManualOverrideState ManualOverride,
    ActiveDirectiveCommitment ActiveCommitment,
    ColonyCrisisFlags ActiveCrisisFlags,
    FailureBackoffEntry[] BackoffEntries,
    HistoricalMilestoneRecord[] Milestones)
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxPersistedBackoffEntries = 256;
    public const int MaxPersistedMilestones = 512;

    public void ValidateForRestore()
    {
        if (SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException($"Unsupported PlannerPersistentStateDto SchemaVersion {SchemaVersion} (expected {CurrentSchemaVersion}).");
        }

        if (LastProcessedTick < -1L)
        {
            throw new ArgumentOutOfRangeException(nameof(LastProcessedTick), "LastProcessedTick cannot be < -1.");
        }

        _ = Policy.ValidateAndClamp();

        if (BackoffEntries is null || BackoffEntries.Length > MaxPersistedBackoffEntries)
        {
            throw new ArgumentException($"BackoffEntries must be non-null and <= {MaxPersistedBackoffEntries} items.", nameof(BackoffEntries));
        }

        if (Milestones is null || Milestones.Length > MaxPersistedMilestones)
        {
            throw new ArgumentException($"Milestones must be non-null and <= {MaxPersistedMilestones} items.", nameof(Milestones));
        }
    }
}
