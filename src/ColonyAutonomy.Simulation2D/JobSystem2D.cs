using System;
using System.Collections.Generic;

namespace ColonyAutonomy.Simulation2D;

public enum JobKind : byte
{
    None = 0,
    ExtinguishFire = 1,
    TendWounded = 2,
    DefendRaider = 3,
    ShelterFromRaid = 4,
    EatMeal = 5,
    RestAndRecover = 6,
    SocialRest = 7,
    CookMeals = 8,
    HarvestCrop = 9,
    SowOrTendCrop = 10,
    HaulBlueprintMaterials = 11,
    ConstructBlueprint = 12,
    ChopWood = 13,
    MineStone = 14,
    ForageBerries = 15,
    DeliverCarriedCargo = 16,
    GuardWatchtower = 17,
}

public enum JobLifecycleState : byte
{
    Candidate = 0,
    Reserved = 1,
    Travel = 2,
    Work = 3,
    Deliver = 4,
    Completed = 5,
    Cancelled = 6,
    FailedUnreachable = 7,
}

public enum JobReservationSlotKind : byte
{
    None = 0,
    ResourceNode = 1,
    CropPlot = 2,
    Workstation = 3,
    BedSlot = 4,
    BlueprintBuilder = 5,
    FireHazard = 6,
    MedicalPatient = 7,
    SocialPartner = 8,
}

public sealed class ActiveJob2D
{
    public int JobId { get; set; }
    public int PawnId { get; set; }
    public JobKind Kind { get; set; }
    public JobLifecycleState State { get; set; }
    public int TargetEntityId { get; set; } = -1;
    public int SecondaryEntityId { get; set; } = -1;
    public int TargetTileX { get; set; }
    public int TargetTileY { get; set; }
    public bool AllowTargetTile { get; set; }

    public JobReservationSlotKind SlotKind { get; set; }
    public int ReservedEntityId { get; set; } = -1;

    // Resource reservation tracking (strictly reconciled with InventoryLedger)
    public bool HasResourceReservation { get; set; }
    public ResourceKind ReservedResourceKind { get; set; }
    public int ReservedResourceAmount { get; set; }
    public bool ReservedMovedToInProgress { get; set; }

    public int RequiredWorkTicks { get; set; }
    public int CompletedWorkTicks { get; set; }
    public long StartedAtTick { get; set; }

    // Selection explainability factors [0..1]
    public float SelectedScore { get; set; }
    public float UrgencyFactor { get; set; }
    public float SkillFactor { get; set; }
    public float PreferenceFactor { get; set; }
    public float ProximityFactor { get; set; }
    public float ContinuityFactor { get; set; }
    public string SelectionReasonKey { get; set; } = string.Empty;

    public float WorkProgress => RequiredWorkTicks > 0
        ? Math.Clamp((float)CompletedWorkTicks / RequiredWorkTicks, 0.0f, 1.0f)
        : 0.0f;

    public ActiveJob2D Clone() => new()
    {
        JobId = JobId,
        PawnId = PawnId,
        Kind = Kind,
        State = State,
        TargetEntityId = TargetEntityId,
        SecondaryEntityId = SecondaryEntityId,
        TargetTileX = TargetTileX,
        TargetTileY = TargetTileY,
        AllowTargetTile = AllowTargetTile,
        SlotKind = SlotKind,
        ReservedEntityId = ReservedEntityId,
        HasResourceReservation = HasResourceReservation,
        ReservedResourceKind = ReservedResourceKind,
        ReservedResourceAmount = ReservedResourceAmount,
        ReservedMovedToInProgress = ReservedMovedToInProgress,
        RequiredWorkTicks = RequiredWorkTicks,
        CompletedWorkTicks = CompletedWorkTicks,
        StartedAtTick = StartedAtTick,
        SelectedScore = SelectedScore,
        UrgencyFactor = UrgencyFactor,
        SkillFactor = SkillFactor,
        PreferenceFactor = PreferenceFactor,
        ProximityFactor = ProximityFactor,
        ContinuityFactor = ContinuityFactor,
        SelectionReasonKey = SelectionReasonKey,
    };
}

public readonly record struct JobScoreBreakdown(
    float TotalScore,
    float Urgency,
    float SkillFit,
    float Preference,
    float Proximity,
    float Continuity,
    string ReasonKey);

/// <summary>
/// Manages typed job identities, explicit per-entity capacity reservations, unreachable target retry backoff,
/// and normalized multi-factor job candidate scoring with hysteresis.
/// </summary>
public sealed class JobCoordinator2D
{
    private readonly List<ActiveJob2D> _activeJobs = new(64);
    private readonly Dictionary<(int PawnId, int TargetEntityId), long> _unreachableBackoffUntilTick = new();
    private int _nextJobId = 1;

    public IReadOnlyList<ActiveJob2D> ActiveJobs => _activeJobs;
    public int NextJobId => _nextJobId;
    public int TotalJobsCreated { get; private set; }
    public int TotalJobsCompleted { get; private set; }
    public int TotalJobsCancelled { get; private set; }
    public int TotalJobsFailedUnreachable { get; private set; }

    public void Clear()
    {
        _activeJobs.Clear();
        _unreachableBackoffUntilTick.Clear();
        _nextJobId = 1;
        TotalJobsCreated = 0;
        TotalJobsCompleted = 0;
        TotalJobsCancelled = 0;
        TotalJobsFailedUnreachable = 0;
    }

    public int AllocateJobId()
    {
        TotalJobsCreated++;
        return _nextJobId++;
    }

    public ActiveJob2D? FindJobForPawn(int pawnId)
    {
        for (int i = 0; i < _activeJobs.Count; i++)
        {
            if (_activeJobs[i].PawnId == pawnId)
            {
                return _activeJobs[i];
            }
        }

        return null;
    }

    public int CountReservations(JobReservationSlotKind slotKind, int entityId, int excludePawnId = -1)
    {
        if (slotKind == JobReservationSlotKind.None || entityId < 0)
        {
            return 0;
        }

        int count = 0;
        for (int i = 0; i < _activeJobs.Count; i++)
        {
            ActiveJob2D job = _activeJobs[i];
            if (job.PawnId == excludePawnId) continue;
            if (job.SlotKind == slotKind && job.ReservedEntityId == entityId)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>Sums reserved blueprint haul amounts claimed by haulers still travelling to Depot (before pickup).</summary>
    public int CountHaulClaimedAtDepotForBlueprint(int blueprintId, ResourceKind resourceKind, int excludePawnId = -1)
    {
        int total = 0;
        for (int i = 0; i < _activeJobs.Count; i++)
        {
            ActiveJob2D job = _activeJobs[i];
            if (job.PawnId == excludePawnId) continue;
            if (job.Kind == JobKind.HaulBlueprintMaterials &&
                job.TargetEntityId == blueprintId &&
                job.ReservedResourceKind == resourceKind &&
                job.State is JobLifecycleState.Reserved or JobLifecycleState.Travel)
            {
                total += job.ReservedResourceAmount;
            }
        }

        return total;
    }

    /// <summary>Sums blueprint materials currently carried in Deliver state (already decremented from bp.Reserved).</summary>
    public int CountHaulCarriedForBlueprint(int blueprintId, ResourceKind resourceKind, int excludePawnId = -1)
    {
        int total = 0;
        for (int i = 0; i < _activeJobs.Count; i++)
        {
            ActiveJob2D job = _activeJobs[i];
            if (job.PawnId == excludePawnId) continue;
            if (job.Kind == JobKind.HaulBlueprintMaterials &&
                job.TargetEntityId == blueprintId &&
                job.ReservedResourceKind == resourceKind &&
                job.State == JobLifecycleState.Deliver)
            {
                total += job.ReservedResourceAmount;
            }
        }

        return total;
    }

    public bool HasCapacity(JobReservationSlotKind slotKind, int entityId, int maxCapacity, int excludePawnId = -1) =>
        CountReservations(slotKind, entityId, excludePawnId) < maxCapacity;

    public bool IsTargetInBackoff(int pawnId, int targetEntityId, long currentTick)
    {
        if (targetEntityId < 0) return false;
        if (_unreachableBackoffUntilTick.TryGetValue((pawnId, targetEntityId), out long untilTick))
        {
            if (currentTick < untilTick)
            {
                return true;
            }

            _unreachableBackoffUntilTick.Remove((pawnId, targetEntityId));
        }

        return false;
    }

    public void MarkTargetUnreachable(int pawnId, int targetEntityId, long currentTick)
    {
        if (targetEntityId < 0) return;
        _unreachableBackoffUntilTick[(pawnId, targetEntityId)] = currentTick + SimulationCatalog.UnreachableTargetBackoffTicks;
    }

    public void ClearAllBackoff() => _unreachableBackoffUntilTick.Clear();

    public void RegisterJob(ActiveJob2D job)
    {
        // Enforce single active job per pawn
        for (int i = _activeJobs.Count - 1; i >= 0; i--)
        {
            if (_activeJobs[i].PawnId == job.PawnId)
            {
                _activeJobs.RemoveAt(i);
            }
        }

        _activeJobs.Add(job);
    }

    public void RemoveCompletedJob(ActiveJob2D job)
    {
        job.State = JobLifecycleState.Completed;
        _activeJobs.Remove(job);
        TotalJobsCompleted++;
    }

    public void RemoveCancelledJob(ActiveJob2D job, bool unreachable)
    {
        job.State = unreachable ? JobLifecycleState.FailedUnreachable : JobLifecycleState.Cancelled;
        _activeJobs.Remove(job);
        if (unreachable)
        {
            TotalJobsFailedUnreachable++;
        }
        else
        {
            TotalJobsCancelled++;
        }
    }

    public List<ActiveJob2D> ExportSnapshot()
    {
        var list = new List<ActiveJob2D>(_activeJobs.Count);
        for (int i = 0; i < _activeJobs.Count; i++)
        {
            list.Add(_activeJobs[i].Clone());
        }

        return list;
    }

    public List<UnreachableBackoffSaveDto> ExportBackoffs(long currentTick)
    {
        var list = new List<UnreachableBackoffSaveDto>();
        foreach (KeyValuePair<(int PawnId, int TargetEntityId), long> kv in _unreachableBackoffUntilTick)
        {
            if (kv.Value > currentTick)
            {
                list.Add(new UnreachableBackoffSaveDto
                {
                    PawnId = kv.Key.PawnId,
                    TargetEntityId = kv.Key.TargetEntityId,
                    UntilTick = kv.Value,
                });
            }
        }

        list.Sort(static (a, b) =>
        {
            int cmp = a.PawnId.CompareTo(b.PawnId);
            return cmp != 0 ? cmp : a.TargetEntityId.CompareTo(b.TargetEntityId);
        });
        return list;
    }

    public void RestoreSnapshot(
        IReadOnlyList<ActiveJob2D>? savedJobs,
        IReadOnlyList<UnreachableBackoffSaveDto>? savedBackoffs,
        int nextJobId,
        int totalCreated,
        int totalCompleted,
        int totalCancelled,
        int totalFailedUnreachable)
    {
        _activeJobs.Clear();
        _unreachableBackoffUntilTick.Clear();
        int maxId = Math.Max(1, nextJobId);
        if (savedJobs is not null)
        {
            for (int i = 0; i < savedJobs.Count; i++)
            {
                ActiveJob2D copy = savedJobs[i].Clone();
                _activeJobs.Add(copy);
                if (copy.JobId >= maxId)
                {
                    maxId = copy.JobId + 1;
                }
            }
        }

        if (savedBackoffs is not null)
        {
            for (int i = 0; i < savedBackoffs.Count; i++)
            {
                UnreachableBackoffSaveDto b = savedBackoffs[i];
                if (b is not null && b.PawnId > 0 && b.TargetEntityId >= 0 && b.UntilTick > 0L)
                {
                    _unreachableBackoffUntilTick[(b.PawnId, b.TargetEntityId)] = b.UntilTick;
                }
            }
        }

        _nextJobId = maxId;
        TotalJobsCreated = Math.Max(0, totalCreated);
        TotalJobsCompleted = Math.Max(0, totalCompleted);
        TotalJobsCancelled = Math.Max(0, totalCancelled);
        TotalJobsFailedUnreachable = Math.Max(0, totalFailedUnreachable);
    }

    /// <summary>
    /// Normalized multi-factor candidate score:
    /// <c>0.35*urgency + 0.25*skillFit + 0.15*preference + 0.15*proximity + 0.10*continuity</c>.
    /// </summary>
    public static JobScoreBreakdown EvaluateCandidateScore(
        float urgency,
        float skillFit,
        float preference,
        float pathDistanceTiles,
        bool matchesPreviousJobCategory,
        bool isMethodical,
        string reasonKey)
    {
        float u = Math.Clamp(urgency, 0.0f, 1.0f);
        float s = Math.Clamp(skillFit, 0.0f, 1.0f);
        float p = Math.Clamp(preference, 0.0f, 1.0f);
        float d = Math.Clamp(1.0f / (1.0f + (MathF.Max(0.0f, pathDistanceTiles) / 18.0f)), 0.0f, 1.0f);
        float c = matchesPreviousJobCategory ? (isMethodical ? 1.0f : 0.85f) : 0.0f;

        float total =
            (SimulationCatalog.WeightUrgency * u) +
            (SimulationCatalog.WeightSkillFit * s) +
            (SimulationCatalog.WeightPreference * p) +
            (SimulationCatalog.WeightProximity * d) +
            (SimulationCatalog.WeightContinuity * c);

        if (matchesPreviousJobCategory && isMethodical)
        {
            total = Math.Clamp(total + 0.04f, 0.0f, 1.0f);
        }

        return new JobScoreBreakdown(
            TotalScore: Math.Clamp(total, 0.0f, 1.0f),
            Urgency: u,
            SkillFit: s,
            Preference: p,
            Proximity: d,
            Continuity: c,
            ReasonKey: reasonKey);
    }

    /// <summary>
    /// Tiered job preemption hierarchy:
    /// 3 = Imminent Danger (Fire, Bleeding Triage, Raid Defense/Shelter),
    /// 2 = Critical Individual Need (EatMeal),
    /// 1 = Personal Recovery (RestAndRecover),
    /// 0 = Routine / Opportunistic work.
    /// </summary>
    public static int GetJobPriorityTier(JobKind kind) => kind switch
    {
        JobKind.ExtinguishFire or JobKind.TendWounded or JobKind.DefendRaider or JobKind.ShelterFromRaid => 3,
        JobKind.EatMeal => 2,
        JobKind.RestAndRecover => 1,
        _ => 0,
    };

    public static bool IsHardPriorityJob(JobKind kind) => GetJobPriorityTier(kind) >= 1;

    public static int GetJobCategoryId(JobKind kind) => kind switch
    {
        JobKind.CookMeals => 1,
        JobKind.HarvestCrop or JobKind.SowOrTendCrop => 2,
        JobKind.HaulBlueprintMaterials or JobKind.ConstructBlueprint => 3,
        JobKind.ChopWood or JobKind.MineStone or JobKind.ForageBerries => 4,
        JobKind.TendWounded => 5,
        JobKind.DefendRaider or JobKind.GuardWatchtower => 6,
        _ => 0,
    };
}
