using System;
using System.Collections.Generic;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;

namespace ColonyAutonomy.Simulation2D;

public sealed partial class ColonySettlement2D
{
    private readonly record struct JobCandidate(
        JobKind Kind,
        int TargetEntityId,
        int TargetTileX,
        int TargetTileY,
        bool AllowTargetTile,
        JobReservationSlotKind SlotKind,
        int ReservedEntityId,
        ResourceKind ReservedResourceKind,
        int ReservedResourceAmount,
        int RequiredWorkTicks,
        JobScoreBreakdown Score);

    private void StepInhabitant(Inhabitant2D pawn, AutonomyOperatingMode operatingMode, bool isEmergencyStopped)
    {
        // 1. Personal metabolism, trait modifiers, starvation & untreated bleeding mortality (NO artificial floor!)
        bool isWorking = pawn.Activity is not (InhabitantActivity.Idle or InhabitantActivity.Resting or InhabitantActivity.Socializing);
        float energyDrain = isWorking ? SimulationCatalog.EnergyDrainPerTickWorking : SimulationCatalog.EnergyDrainPerTickIdle;
        if (pawn.HasTrait(PioneerTrait.Diligent) && isWorking)
        {
            energyDrain *= 1.08f;
        }

        pawn.Hunger = Math.Max(0.0f, pawn.Hunger - SimulationCatalog.HungerDrainPerTick);
        pawn.Energy = Math.Max(0.0f, pawn.Energy - energyDrain);

        float socialDrain = SimulationCatalog.SocialDrainPerTickBase;
        if (pawn.HasTrait(PioneerTrait.Sociable)) socialDrain *= 1.25f;
        else if (pawn.HasTrait(PioneerTrait.Solitary)) socialDrain *= 0.55f;
        pawn.Social = Math.Max(0.0f, pawn.Social - socialDrain);

        // Starvation progression (grace period 1 day -> progressive health loss over ~2.5 days -> real death!)
        if (pawn.Hunger <= 0.01f)
        {
            pawn.TicksWithoutFood++;
            pawn.Mood = Math.Max(0.05f, pawn.Mood - 0.00025f);
            if (pawn.TicksWithoutFood == SimulationCatalog.StarvationDamageGraceTicks)
            {
                _chronicle.Record(
                    _gameTick,
                    ChroniclePriority.Critical,
                    ChronicleEventKind.StarvationAlert,
                    "CA.Chron.Starving",
                    focusKind: InspectionTargetKind.Inhabitant,
                    focusEntityId: pawn.PawnId,
                    focusX: pawn.X,
                    focusY: pawn.Y,
                    cooldownTicks: 900L,
                    subjectNameEn: pawn.DisplayNameEn,
                    subjectNameRu: pawn.DisplayNameRu);
            }

            if (pawn.TicksWithoutFood >= SimulationCatalog.StarvationDamageGraceTicks)
            {
                pawn.Health -= SimulationCatalog.StarvationHealthLossPerTick;
                if (pawn.Health <= 0.0f)
                {
                    KillInhabitant(pawn, CauseOfDeath.Starvation);
                    return;
                }
            }
        }
        else
        {
            if (pawn.TicksWithoutFood > 0)
            {
                pawn.TicksWithoutFood = Math.Max(0, pawn.TicksWithoutFood - 6);
            }
        }

        // Critical bleeding progression (fatal if untended — NO 0.15f immortality floor!)
        if (pawn.IsBleedingCritically)
        {
            pawn.Health -= SimulationCatalog.CriticalBleedingHealthLossPerTick;
            pawn.Mood = Math.Max(0.05f, pawn.Mood - 0.00022f);
            if (pawn.Health <= 0.0f)
            {
                KillInhabitant(pawn, CauseOfDeath.UntreatedInjury);
                return;
            }
        }
        else if (pawn.Health < 1.0f && pawn.Hunger > 0.20f)
        {
            float heal = pawn.Activity == InhabitantActivity.Resting
                ? SimulationCatalog.NaturalHealingPerTickInBed
                : SimulationCatalog.NaturalHealingPerTickAwake;
            pawn.Health = Math.Min(1.0f, pawn.Health + heal);
        }

        // Gentle mood equilibrium when fed and healthy
        if (!pawn.IsBleedingCritically && pawn.Hunger > 0.35f && pawn.Energy > 0.25f)
        {
            float targetMood = pawn.HasTrait(PioneerTrait.Methodical) ? 0.80f : 0.76f;
            if (pawn.Mood < targetMood)
            {
                pawn.Mood = Math.Min(targetMood, pawn.Mood + 0.00018f);
            }
        }

        // 2. Active job validation & hard-priority preemption check
        ActiveJob2D? currentJob = _jobs.FindJobForPawn(pawn.PawnId);
        if (currentJob is not null && !IsJobTargetStillValid(currentJob))
        {
            CancelPawnJob(pawn, unreachable: false, reason: "target_invalid");
            currentJob = null;
        }

        // Tiered preemption: Imminent Danger (3) > Critical Need Eat (2) > Rest (1) > Routine (0)
        int currentTier = currentJob is null ? 0 : JobCoordinator2D.GetJobPriorityTier(currentJob.Kind);
        if (currentTier < 3 && pawn.CarriedAmount == 0)
        {
            if (TryAssignHardPriorityJob(pawn, operatingMode, isEmergencyStopped, currentJob, currentTier))
            {
                currentJob = _jobs.FindJobForPawn(pawn.PawnId);
            }
        }

        // 3. If carrying cargo with no active Deliver job, assign DeliverCarriedCargo to Depot (bounded by backoff)
        if (currentJob is null && pawn.CarriedCargo != CargoKind.None && pawn.CarriedAmount > 0)
        {
            TryAssignDeliverCarriedCargoJob(pawn);
            currentJob = _jobs.FindJobForPawn(pawn.PawnId);
        }

        // 4. If still idle AND not holding undelivered cargo, pick next valid job (guard prevents cargo overwrite!)
        if (currentJob is null && pawn.CarriedAmount == 0)
        {
            TryAssignRoutineOrManualJob(pawn, operatingMode, isEmergencyStopped);
            currentJob = _jobs.FindJobForPawn(pawn.PawnId);
        }

        // 5. Execute active job lifecycle (Travel -> Work -> Deliver -> Complete) or gentle idle
        if (currentJob is not null)
        {
            ExecuteActiveJob(pawn, currentJob);
        }
        else
        {
            StepIdleOrSocialRest(pawn);
        }
    }

    private void KillInhabitant(Inhabitant2D pawn, CauseOfDeath cause)
    {
        CancelPawnJob(pawn, unreachable: false, reason: "pawn_died");

        if (pawn.CarriedCargo != CargoKind.None && pawn.CarriedAmount > 0)
        {
            ResourceKind res = InventoryLedger.CargoToResource(pawn.CarriedCargo);
            _ledger.TrySpoilOrLoseCarried(res, pawn.CarriedAmount, _gameTick, pawn.PawnId, "lost_on_death");
            pawn.CarriedCargo = CargoKind.None;
            pawn.CarriedAmount = 0;
        }

        pawn.Health = 0.0f;
        pawn.IsLiving = false;
        pawn.IsBleedingCritically = false;
        pawn.NeedsMedicalTending = false;
        pawn.DeathCause = cause;
        pawn.DeathTick = _gameTick;
        pawn.Activity = InhabitantActivity.Idle;
        pawn.ActiveJobId = -1;
        pawn.CurrentJobKind = JobKind.None;
        pawn.ActivePath.Clear();
        pawn.PathCursor = 0;
        pawn.SelectionReasonKey = cause == CauseOfDeath.Starvation ? "CA.Reason.DiedStarvation" : "CA.Reason.DiedInjury";
        pawn.AppendPersonalHistory(_gameTick, cause == CauseOfDeath.Starvation ? "CA.History.DiedStarvation" : "CA.History.DiedInjury");

        TotalColonistDeaths++;
        string chronKey = cause == CauseOfDeath.Starvation ? "CA.Chron.DiedStarvation" : "CA.Chron.DiedInjury";
        _chronicle.Record(
            _gameTick,
            ChroniclePriority.Milestone,
            ChronicleEventKind.ColonistDied,
            chronKey,
            paramA: LivingColonistCount,
            focusKind: InspectionTargetKind.Inhabitant,
            focusEntityId: pawn.PawnId,
            focusX: pawn.X,
            focusY: pawn.Y,
            cooldownTicks: 0L,
            subjectNameEn: pawn.DisplayNameEn,
            subjectNameRu: pawn.DisplayNameRu);
    }

    public void CancelAutonomousJobsForClassicMode() => CancelAutonomousRoutineJobs("classic_mode");

    public void CancelAutonomousRoutineJobs(string reason)
    {
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (!p.IsLiving || p.ManualOrder != InhabitantManualOrder.Autonomous) continue;
            ActiveJob2D? job = _jobs.FindJobForPawn(p.PawnId);
            if (job is null) continue;
            if (job.Kind is not (JobKind.EatMeal or JobKind.RestAndRecover or JobKind.DeliverCarriedCargo or JobKind.SocialRest))
            {
                CancelPawnJob(p, unreachable: false, reason: reason);
            }
        }
    }

    private void CancelPawnJob(Inhabitant2D pawn, bool unreachable, string reason)
    {
        ActiveJob2D? job = _jobs.FindJobForPawn(pawn.PawnId);
        if (job is null)
        {
            pawn.ActiveJobId = -1;
            pawn.CurrentJobKind = JobKind.None;
            pawn.AssignedEntityId = -1;
            pawn.TaskProgress = 0.0f;
            pawn.ActivePath.Clear();
            pawn.PathCursor = 0;
            return;
        }

        // Release any inventory reservation owned directly by this job (CookMeals, EatMeal)
        if (job.HasResourceReservation && job.ReservedResourceAmount > 0)
        {
            if (job.ReservedMovedToInProgress)
            {
                _ledger.TryReleaseInProgressToAvailable(job.ReservedResourceKind, job.ReservedResourceAmount, _gameTick, job.JobId, "cancel_job_release");
            }
            else
            {
                _ledger.TryReleaseReservationToAvailable(job.ReservedResourceKind, job.ReservedResourceAmount, _gameTick, job.JobId, "cancel_job_release");
            }

            job.HasResourceReservation = false;
            job.ReservedMovedToInProgress = false;
            job.ReservedResourceAmount = 0;
        }

        if (unreachable && job.TargetEntityId >= 0)
        {
            _jobs.MarkTargetUnreachable(pawn.PawnId, job.TargetEntityId, _gameTick);
        }

        _jobs.RemoveCancelledJob(job, unreachable);
        pawn.ActiveJobId = -1;
        pawn.CurrentJobKind = JobKind.None;
        pawn.AssignedEntityId = -1;
        pawn.SocialPartnerPawnId = -1;
        pawn.TaskProgress = 0.0f;
        pawn.ActivePath.Clear();
        pawn.PathCursor = 0;
        pawn.Activity = InhabitantActivity.Idle;
    }

    private bool IsJobTargetStillValid(ActiveJob2D job)
    {
        return job.Kind switch
        {
            JobKind.ExtinguishFire => FindFireById(job.TargetEntityId) is not null,
            JobKind.TendWounded => FindInhabitantById(job.TargetEntityId) is { IsLiving: true, IsBleedingCritically: true },
            JobKind.DefendRaider => FindRaiderById(job.TargetEntityId) is { Health: > 0.0f },
            JobKind.ShelterFromRaid => _raiders.Count > 0 && CiviliansSheltered,
            JobKind.CookMeals => FindStructureById(job.TargetEntityId) is { IsBlueprint: false, Kind: StructureKind.HearthKitchen },
            JobKind.HarvestCrop => (job.State == JobLifecycleState.Deliver && FindStructureById(job.TargetEntityId) is not null) ||
                                   FindStructureById(job.TargetEntityId) is { IsBlueprint: false, Kind: StructureKind.CropPlot, IsSown: true, GrowthProgress: >= 0.92f },
            JobKind.SowOrTendCrop => FindStructureById(job.TargetEntityId) is { IsBlueprint: false, Kind: StructureKind.CropPlot } plot && (!plot.IsSown || plot.GrowthProgress < 0.92f),
            JobKind.HaulBlueprintMaterials => FindStructureById(job.TargetEntityId) is { IsBlueprint: true } bp &&
                                              (job.State == JobLifecycleState.Deliver ||
                                               (job.ReservedResourceKind == ResourceKind.Wood ? bp.ReservedWood > 0 : bp.ReservedStone > 0)),
            JobKind.ConstructBlueprint => FindStructureById(job.TargetEntityId) is { IsBlueprint: true } bp && bp.HasAllMaterialsDelivered,
            JobKind.ChopWood or JobKind.MineStone or JobKind.ForageBerries =>
                job.State == JobLifecycleState.Deliver || FindResourceNodeById(job.TargetEntityId) is { RemainingYield: > 0 },
            JobKind.DeliverCarriedCargo => FindStructureById(job.TargetEntityId) is not null,
            JobKind.EatMeal or JobKind.RestAndRecover or JobKind.GuardWatchtower => FindStructureById(job.TargetEntityId) is not null,
            JobKind.SocialRest => FindInhabitantById(job.TargetEntityId) is { IsLiving: true },
            _ => false,
        };
    }

    private bool TryAssignHardPriorityJob(
        Inhabitant2D pawn,
        AutonomyOperatingMode operatingMode,
        bool isEmergencyStopped,
        ActiveJob2D? existingJob,
        int currentTier)
    {
        bool emergencyResponseAllowed = !isEmergencyStopped && operatingMode != AutonomyOperatingMode.Classic;
        bool manualAllowsEmergency = pawn.ManualOrder == InhabitantManualOrder.Autonomous;

        // Tier 3A: Imminent Fire Hazard (can preempt Routine, Rest, and Eat!)
        if (currentTier < 3 && emergencyResponseAllowed && manualAllowsEmergency && _fires.Count > 0)
        {
            FireHazard2D? fire = FindBestReachableFire(pawn);
            if (fire is not null && CanReachTargetTile(pawn, fire.TileX, fire.TileY, allowTargetTile: false, fire.Id))
            {
                if (existingJob is not null) CancelPawnJob(pawn, false, "preempt_fire");
                return TryCommitJob(
                    pawn,
                    JobKind.ExtinguishFire,
                    fire.Id,
                    fire.TileX,
                    fire.TileY,
                    allowTargetTile: false,
                    JobReservationSlotKind.FireHazard,
                    fire.Id,
                    requiredWorkTicks: 48,
                    new JobScoreBreakdown(1.0f, 1.0f, 0.8f, 0.8f, 0.9f, 0.0f, "CA.Reason.EmergencyFire"));
            }
        }

        // Tier 3B: Critical Medical Triage for Bleeding Colonist
        if (currentTier < 3 && emergencyResponseAllowed && !pawn.IsBleedingCritically && CountBleedingColonists() > 0 &&
            (pawn.CanDoctor || pawn.Skills.Medical >= 5))
        {
            Inhabitant2D? patient = FindBestReachableBleedingPatient(pawn);
            if (patient is not null)
            {
                int ptx = Math.Clamp((int)MathF.Floor(patient.X), 0, MapWidth - 1);
                int pty = Math.Clamp((int)MathF.Floor(patient.Y), 0, MapHeight - 1);
                if (CanReachTargetTile(pawn, ptx, pty, allowTargetTile: true, patient.PawnId))
                {
                    if (existingJob is not null) CancelPawnJob(pawn, false, "preempt_medical");
                    int workTicks = (int)MathF.Round((SimulationCatalog.MedicalTendWorkHours * SimulationCatalog.TicksPerHour) /
                        SimulationCatalog.ComputeSkillSpeedMultiplier(pawn.Skills.Medical));
                    return TryCommitJob(
                        pawn,
                        JobKind.TendWounded,
                        patient.PawnId,
                        ptx,
                        pty,
                        allowTargetTile: true,
                        JobReservationSlotKind.MedicalPatient,
                        patient.PawnId,
                        requiredWorkTicks: Math.Max(20, workTicks),
                        new JobScoreBreakdown(0.99f, 1.0f, SimulationCatalog.NormalizeSkill(pawn.Skills.Medical), 0.9f, 0.9f, 0.0f, "CA.Reason.EmergencyMedical"));
                }
            }
        }

        // Tier 3C: Active Perimeter Raid Defense or Civilian Sheltering
        if (currentTier < 3 && emergencyResponseAllowed && _raiders.Count > 0)
        {
            if (pawn.CanFight && !pawn.IsBleedingCritically &&
                (DefendersDrafted || ManualWorkDirective == WorkDirectiveOverride.DefendPerimeter || ActiveWorkFocus == WorkFocusTarget.None || pawn.Skills.Defense >= 5))
            {
                Raider2D? raider = FindNearestReachableRaider(pawn);
                if (raider is not null)
                {
                    int rtx = Math.Clamp((int)MathF.Floor(raider.X), 0, MapWidth - 1);
                    int rty = Math.Clamp((int)MathF.Floor(raider.Y), 0, MapHeight - 1);
                    if (CanReachTargetTile(pawn, rtx, rty, allowTargetTile: true, raider.Id))
                    {
                        if (existingJob is not null) CancelPawnJob(pawn, false, "preempt_raid");
                        return TryCommitJob(
                            pawn,
                            JobKind.DefendRaider,
                            raider.Id,
                            rtx,
                            rty,
                            allowTargetTile: true,
                            JobReservationSlotKind.None,
                            -1,
                            requiredWorkTicks: 60,
                            new JobScoreBreakdown(0.98f, 1.0f, SimulationCatalog.NormalizeSkill(pawn.Skills.Defense), 0.9f, 0.9f, 0.0f, "CA.Reason.EmergencyRaid"));
                    }
                }
            }
            else if (CiviliansSheltered)
            {
                Structure2D? safe = FindReachableStructureFallback(pawn, StructureKind.ShelterCabin, StructureKind.StockpileDepot, StructureKind.HearthKitchen);
                if (safe is not null)
                {
                    if (existingJob is not null) CancelPawnJob(pawn, false, "preempt_shelter");
                    return TryCommitJob(
                        pawn,
                        JobKind.ShelterFromRaid,
                        safe.Id,
                        safe.TileX,
                        safe.TileY,
                        allowTargetTile: false,
                        JobReservationSlotKind.None,
                        -1,
                        requiredWorkTicks: 60,
                        new JobScoreBreakdown(0.95f, 1.0f, 0.5f, 0.9f, 0.9f, 0.0f, "CA.Reason.EmergencyShelter"));
                }
            }
        }

        // Tier 2: Critical Personal Hunger -> Eat Meal (can preempt Routine AND RestAndRecover/RestAndHeal so resting pawns never starve!)
        float cautiousBonus = pawn.HasTrait(PioneerTrait.Cautious) ? 0.06f : 0.0f;
        bool mustEat = currentTier < 2 &&
                       (pawn.Hunger <= (SimulationCatalog.UrgentNeedHungerThreshold + cautiousBonus) ||
                        (existingJob is null && pawn.Hunger <= (SimulationCatalog.NormalEatHungerThreshold + cautiousBonus)));
        if (mustEat)
        {
            ResourceKind foodKind = ResourceKind.CookedMeal;
            bool canEat = CookedMeals > 0;
            if (!canEat && pawn.Hunger <= (SimulationCatalog.EmergencyRawEatHungerThreshold + cautiousBonus) && RawFoodPortions > 0)
            {
                foodKind = ResourceKind.RawFood;
                canEat = true;
            }

            if (canEat)
            {
                Structure2D? foodSite = FindReachableStructureFallback(pawn, StructureKind.HearthKitchen, StructureKind.StockpileDepot);
                if (foodSite is not null)
                {
                    if (existingJob is not null) CancelPawnJob(pawn, false, "preempt_eat");
                    if (_ledger.TryReserveFromAvailable(foodKind, 1, _gameTick, pawn.PawnId, "eat_reserve"))
                    {
                        bool started = TryCommitJob(
                            pawn,
                            JobKind.EatMeal,
                            foodSite.Id,
                            foodSite.TileX,
                            foodSite.TileY,
                            allowTargetTile: false,
                            JobReservationSlotKind.None,
                            -1,
                            requiredWorkTicks: 18,
                            new JobScoreBreakdown(0.94f, 0.96f, 0.5f, 0.9f, 0.9f, 0.0f,
                                foodKind == ResourceKind.RawFood ? "CA.Reason.EmergencyRawFood" : "CA.Reason.EatMeal"),
                            hasResourceRes: true,
                            resKind: foodKind,
                            resAmount: 1);
                        if (!started)
                        {
                            _ledger.TryReleaseReservationToAvailable(foodKind, 1, _gameTick, pawn.PawnId, "eat_reserve_rollback");
                        }
                        else
                        {
                            return true;
                        }
                    }
                }
            }
        }

        // Tier 1: Manual Rest/Heal, Critical Bleeding Patient Resting, or Critical Exhaustion (only preempts Routine tier 0)
        bool needRestNow = currentTier < 1 &&
                           (pawn.ManualOrder == InhabitantManualOrder.RestAndHeal ||
                            pawn.IsBleedingCritically ||
                            pawn.Energy <= (SimulationCatalog.EnergyCriticalTrigger + cautiousBonus) ||
                            (existingJob is null && pawn.Energy <= (SimulationCatalog.EnergyRestTrigger + cautiousBonus)));
        if (needRestNow)
        {
            Structure2D? restTarget = FindBestReachableRestStructure(pawn);
            if (restTarget is not null)
            {
                if (existingJob is not null) CancelPawnJob(pawn, false, "preempt_rest");
                JobReservationSlotKind slotKind = restTarget.Kind is StructureKind.ShelterCabin or StructureKind.MedicalTent
                    ? JobReservationSlotKind.BedSlot
                    : JobReservationSlotKind.None;
                int slotEntity = slotKind == JobReservationSlotKind.BedSlot ? restTarget.Id : -1;
                string reasonKey = pawn.ManualOrder == InhabitantManualOrder.RestAndHeal
                    ? "CA.Reason.ManualOrder"
                    : (pawn.IsBleedingCritically ? "CA.Reason.SeekCare" : "CA.Reason.RestNeed");
                return TryCommitJob(
                    pawn,
                    JobKind.RestAndRecover,
                    restTarget.Id,
                    restTarget.TileX,
                    restTarget.TileY,
                    allowTargetTile: false,
                    slotKind,
                    slotEntity,
                    requiredWorkTicks: 120,
                    new JobScoreBreakdown(0.92f, 0.92f, 0.5f, 0.8f, 0.8f, 0.0f, reasonKey));
            }
        }

        return false;
    }

    private void TryAssignDeliverCarriedCargoJob(Inhabitant2D pawn)
    {
        Structure2D? depot = FindPrimaryStructureOrNull(StructureKind.StockpileDepot);
        if (depot is null) return;
        if (_jobs.IsTargetInBackoff(pawn.PawnId, depot.Id, _gameTick)) return;
        TryCommitJob(
            pawn,
            JobKind.DeliverCarriedCargo,
            depot.Id,
            depot.TileX,
            depot.TileY,
            allowTargetTile: false,
            JobReservationSlotKind.None,
            -1,
            requiredWorkTicks: 8,
            new JobScoreBreakdown(0.88f, 0.88f, 0.6f, 0.7f, 0.9f, 1.0f, "CA.Reason.DeliverCargo"));
    }

    private bool CanReachTargetTile(Inhabitant2D pawn, int targetTileX, int targetTileY, bool allowTargetTile, int targetEntityId)
    {
        if (targetEntityId >= 0 && _jobs.IsTargetInBackoff(pawn.PawnId, targetEntityId, _gameTick))
        {
            return false;
        }

        GridTile start = _navigation.FindNearestWalkableTile(pawn.X, pawn.Y);
        if (_navigation.TryFindPathToEntity(start, new GridTile(targetTileX, targetTileY), allowTargetTile, _pathScratch, out _))
        {
            return true;
        }

        if (targetEntityId >= 0)
        {
            _jobs.MarkTargetUnreachable(pawn.PawnId, targetEntityId, _gameTick);
        }

        return false;
    }

    private Structure2D? FindReachableStructureFallback(Inhabitant2D pawn, params StructureKind[] preferenceOrder)
    {
        for (int k = 0; k < preferenceOrder.Length; k++)
        {
            StructureKind kind = preferenceOrder[k];
            Structure2D? best = null;
            float bestD2 = float.MaxValue;
            for (int i = 0; i < _structures.Count; i++)
            {
                Structure2D s = _structures[i];
                if (s.Kind != kind || s.IsBlueprint) continue;
                if (_jobs.IsTargetInBackoff(pawn.PawnId, s.Id, _gameTick)) continue;
                float dx = (s.TileX + 0.5f) - pawn.X;
                float dy = (s.TileY + 0.5f) - pawn.Y;
                float d2 = (dx * dx) + (dy * dy);
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    best = s;
                }
            }

            if (best is not null && CanReachTargetTile(pawn, best.TileX, best.TileY, allowTargetTile: false, best.Id))
            {
                return best;
            }
        }

        return null;
    }

    private void TryAssignRoutineOrManualJob(Inhabitant2D pawn, AutonomyOperatingMode operatingMode, bool isEmergencyStopped)
    {
        // Emergency stop halts all autonomous work except explicit per-inhabitant manual orders
        if (isEmergencyStopped && pawn.ManualOrder == InhabitantManualOrder.Autonomous)
        {
            return;
        }

        // Classic mode obeys explicit player-authorized work (manual orders, manual directive, or player-placed blueprints)
        bool classicMode = operatingMode == AutonomyOperatingMode.Classic;
        if (classicMode &&
            pawn.ManualOrder == InhabitantManualOrder.Autonomous &&
            ManualWorkDirective == WorkDirectiveOverride.Auto &&
            CountPendingBlueprints() == 0)
        {
            return;
        }

        // Respect per-tick routine A* solve budget to eliminate tick-1 thundering-herd spikes on 30/50 pawns
        if (_routineAStarBudgetRemaining <= 0)
        {
            return;
        }

        // Guard watchtower when DefendPerimeter manual directive is active
        if (ManualWorkDirective == WorkDirectiveOverride.DefendPerimeter && pawn.ManualOrder == InhabitantManualOrder.Autonomous)
        {
            Structure2D? tower = FindNearestBuiltStructure(StructureKind.Watchtower, pawn.X, pawn.Y);
            if (tower is not null && !_jobs.IsTargetInBackoff(pawn.PawnId, tower.Id, _gameTick))
            {
                _routineAStarBudgetRemaining--;
                TryCommitJob(
                    pawn,
                    JobKind.GuardWatchtower,
                    tower.Id,
                    tower.TileX,
                    tower.TileY,
                    allowTargetTile: false,
                    JobReservationSlotKind.None,
                    -1,
                    requiredWorkTicks: 180,
                    new JobScoreBreakdown(0.85f, 0.90f, SimulationCatalog.NormalizeSkill(pawn.Skills.Defense), 0.8f, 0.8f, 0.0f, "CA.Reason.ManualDirective"));
                return;
            }
        }

        // Reuse pre-allocated scratch candidate list (zero per-tick heap allocation!)
        _jobCandidatesScratch.Clear();
        CollectJobCandidates(pawn, classicMode, _jobCandidatesScratch);

        if (_jobCandidatesScratch.Count == 0)
        {
            return;
        }

        // Deterministic sort by TotalScore descending (tie-break by TargetEntityId)
        _jobCandidatesScratch.Sort(static (a, b) =>
        {
            int cmp = b.Score.TotalScore.CompareTo(a.Score.TotalScore);
            return cmp != 0 ? cmp : a.TargetEntityId.CompareTo(b.TargetEntityId);
        });

        for (int i = 0; i < _jobCandidatesScratch.Count && _routineAStarBudgetRemaining > 0; i++)
        {
            JobCandidate c = _jobCandidatesScratch[i];
            if (c.Kind == JobKind.CookMeals)
            {
                if (!_ledger.TryReserveFromAvailable(ResourceKind.RawFood, SimulationCatalog.HearthRecipeRawInputPortions, _gameTick, pawn.PawnId, "cook_reserve"))
                {
                    continue;
                }

                _routineAStarBudgetRemaining--;
                if (TryCommitJob(
                    pawn,
                    c.Kind,
                    c.TargetEntityId,
                    c.TargetTileX,
                    c.TargetTileY,
                    c.AllowTargetTile,
                    c.SlotKind,
                    c.ReservedEntityId,
                    c.RequiredWorkTicks,
                    c.Score,
                    hasResourceRes: true,
                    resKind: ResourceKind.RawFood,
                    resAmount: SimulationCatalog.HearthRecipeRawInputPortions))
                {
                    return;
                }

                _ledger.TryReleaseReservationToAvailable(ResourceKind.RawFood, SimulationCatalog.HearthRecipeRawInputPortions, _gameTick, pawn.PawnId, "cook_reserve_rollback");
                continue;
            }

            if (c.Kind == JobKind.HaulBlueprintMaterials)
            {
                Structure2D? depot = FindPrimaryStructureOrNull(StructureKind.StockpileDepot);
                if (depot is null || _jobs.IsTargetInBackoff(pawn.PawnId, depot.Id, _gameTick)) continue;
                _routineAStarBudgetRemaining--;
                if (TryCommitJob(
                    pawn,
                    c.Kind,
                    c.TargetEntityId,
                    depot.TileX,
                    depot.TileY,
                    allowTargetTile: false,
                    JobReservationSlotKind.None,
                    -1,
                    requiredWorkTicks: 10,
                    c.Score,
                    hasResourceRes: false,
                    resKind: c.ReservedResourceKind,
                    resAmount: c.ReservedResourceAmount,
                    secondaryEntityId: depot.Id))
                {
                    return;
                }

                continue;
            }

            _routineAStarBudgetRemaining--;
            if (TryCommitJob(
                pawn,
                c.Kind,
                c.TargetEntityId,
                c.TargetTileX,
                c.TargetTileY,
                c.AllowTargetTile,
                c.SlotKind,
                c.ReservedEntityId,
                c.RequiredWorkTicks,
                c.Score))
            {
                return;
            }
        }
    }

    private void CollectJobCandidates(Inhabitant2D pawn, bool classicMode, List<JobCandidate> candidates)
    {
        int living = Math.Max(1, LivingColonistCount);
        float reserveDays = ComputeUsableFoodReserveDays();
        bool isMethodical = pawn.HasTrait(PioneerTrait.Methodical);
        bool isAdaptable = pawn.HasTrait(PioneerTrait.Adaptable);
        bool isSolitary = pawn.HasTrait(PioneerTrait.Solitary);
        bool isDiligent = pawn.HasTrait(PioneerTrait.Diligent);

        bool manualGather = pawn.ManualOrder == InhabitantManualOrder.FocusGather || ManualWorkDirective == WorkDirectiveOverride.GatherMaterials;
        bool manualBuild = pawn.ManualOrder == InhabitantManualOrder.FocusBuild || ManualWorkDirective == WorkDirectiveOverride.BuildStructures;
        bool manualFood = ManualWorkDirective == WorkDirectiveOverride.FarmAndCook && pawn.ManualOrder == InhabitantManualOrder.Autonomous;

        // 1. Cooking candidate(s) — allowed in Classic when player sets FarmAndCook directive!
        if ((!classicMode || manualFood) && !manualGather && !manualBuild && RawFoodPortions >= SimulationCatalog.HearthRecipeRawInputPortions)
        {
            int desiredCooked = Math.Max(12, living * 4);
            if (CookedMeals < desiredCooked || manualFood || ActiveWorkFocus == WorkFocusTarget.Cooking)
            {
                for (int i = 0; i < _structures.Count && candidates.Count < SimulationCatalog.MaxJobCandidatesPerEval; i++)
                {
                    Structure2D hearth = _structures[i];
                    if (hearth.Kind != StructureKind.HearthKitchen || hearth.IsBlueprint) continue;
                    if (_jobs.IsTargetInBackoff(pawn.PawnId, hearth.Id, _gameTick)) continue;
                    if (!_jobs.HasCapacity(JobReservationSlotKind.Workstation, hearth.Id, SimulationCatalog.HearthWorkstationSlots, pawn.PawnId)) continue;

                    float urgency = manualFood ? 0.94f
                        : (CookedMeals < living ? 0.96f
                        : (CookedMeals < living * 2 ? 0.88f
                        : (_foodUrgencyActive ? 0.82f
                        : (ActiveWorkFocus == WorkFocusTarget.Cooking ? 0.76f : 0.64f))));
                    float skill = SimulationCatalog.NormalizeSkill(pawn.Skills.Cooking);
                    float pref = (pawn.Skills.Cooking >= 6 ? 0.85f : 0.40f) + (isAdaptable ? 0.12f : 0.0f);
                    float dist = Distance(pawn.X, pawn.Y, hearth.TileX + 0.5f, hearth.TileY + 0.5f);
                    string reason = manualFood ? "CA.Reason.ManualDirective"
                        : (CookedMeals < living * 2 ? "CA.Reason.UrgentFood" : "CA.Reason.BestCookSkill");
                    int workTicks = Math.Max(60, (int)MathF.Round(SimulationCatalog.HearthRecipeBaseWorkTicks /
                        (SimulationCatalog.ComputeSkillSpeedMultiplier(pawn.Skills.Cooking) * (isMethodical ? 1.12f : 1.0f))));
                    JobScoreBreakdown score = JobCoordinator2D.EvaluateCandidateScore(
                        urgency, skill, pref, dist,
                        pawn.LastCompletedJobCategory == JobCoordinator2D.GetJobCategoryId(JobKind.CookMeals),
                        isMethodical, reason);
                    candidates.Add(new JobCandidate(
                        JobKind.CookMeals, hearth.Id, hearth.TileX, hearth.TileY, false,
                        JobReservationSlotKind.Workstation, hearth.Id,
                        ResourceKind.RawFood, SimulationCatalog.HearthRecipeRawInputPortions, workTicks, score));
                }
            }
        }

        // 2. Blueprint material hauling & construction candidates (allowed in Classic too if player placed a blueprint!)
        if (!manualGather && !manualFood)
        {
            for (int i = 0; i < _structures.Count && candidates.Count < SimulationCatalog.MaxJobCandidatesPerEval; i++)
            {
                Structure2D bp = _structures[i];
                if (!bp.IsBlueprint) continue;
                if (_jobs.IsTargetInBackoff(pawn.PawnId, bp.Id, _gameTick)) continue;

                if (!bp.HasAllMaterialsDelivered)
                {
                    int woodClaimedAtDepot = _jobs.CountHaulClaimedAtDepotForBlueprint(bp.Id, ResourceKind.Wood, pawn.PawnId);
                    int stoneClaimedAtDepot = _jobs.CountHaulClaimedAtDepotForBlueprint(bp.Id, ResourceKind.Stone, pawn.PawnId);
                    int availResWood = bp.ReservedWood - woodClaimedAtDepot;
                    int availResStone = bp.ReservedStone - stoneClaimedAtDepot;

                    if (availResWood > 0 || availResStone > 0)
                    {
                        ResourceKind resKind = availResWood >= availResStone ? ResourceKind.Wood : ResourceKind.Stone;
                        int batch = Math.Min(15, resKind == ResourceKind.Wood ? availResWood : availResStone);
                        float urgency = manualBuild ? 0.92f : (ActiveWorkFocus == WorkFocusTarget.Construction ? 0.78f : 0.70f);
                        float skill = SimulationCatalog.NormalizeSkill(pawn.Skills.Construction);
                        float pref = (isDiligent ? 0.78f : 0.60f) + (isAdaptable ? 0.12f : 0.0f);
                        float dist = Distance(pawn.X, pawn.Y, SettlementCenterX, SettlementCenterY);
                        string reason = manualBuild ? "CA.Reason.ManualOrder" : "CA.Reason.HaulForBlueprint";
                        JobScoreBreakdown score = JobCoordinator2D.EvaluateCandidateScore(
                            urgency, skill, pref, dist,
                            pawn.LastCompletedJobCategory == JobCoordinator2D.GetJobCategoryId(JobKind.HaulBlueprintMaterials),
                            isMethodical, reason);
                        candidates.Add(new JobCandidate(
                            JobKind.HaulBlueprintMaterials, bp.Id, bp.TileX, bp.TileY, false,
                            JobReservationSlotKind.None, -1, resKind, batch, 10, score));
                    }
                }
                else if (_jobs.HasCapacity(JobReservationSlotKind.BlueprintBuilder, bp.Id, SimulationCatalog.GetStructureSpec(bp.Kind).WorkerSlots, pawn.PawnId))
                {
                    float urgency = manualBuild ? 0.95f : (ActiveWorkFocus == WorkFocusTarget.Construction ? 0.82f : 0.74f);
                    float skill = SimulationCatalog.NormalizeSkill(pawn.Skills.Construction);
                    float pref = (pawn.Skills.Construction >= 6 ? 0.88f : 0.45f) + (isDiligent ? 0.10f : 0.0f) + (isAdaptable ? 0.10f : 0.0f);
                    float dist = Distance(pawn.X, pawn.Y, bp.TileX + 0.5f, bp.TileY + 0.5f);
                    string reason = manualBuild ? "CA.Reason.ManualOrder" : "CA.Reason.BedShortageBuild";
                    int workTicks = SimulationCatalog.GetStructureSpec(bp.Kind).BuildWorkTicks;
                    JobScoreBreakdown score = JobCoordinator2D.EvaluateCandidateScore(
                        urgency, skill, pref, dist,
                        pawn.LastCompletedJobCategory == JobCoordinator2D.GetJobCategoryId(JobKind.ConstructBlueprint),
                        isMethodical, reason);
                    candidates.Add(new JobCandidate(
                        JobKind.ConstructBlueprint, bp.Id, bp.TileX, bp.TileY, false,
                        JobReservationSlotKind.BlueprintBuilder, bp.Id, ResourceKind.Wood, 0, workTicks, score));
                }
            }
        }

        // 3. Crop Harvesting & Sowing/Tending candidates (allowed in Classic when player sets FarmAndCook directive!)
        if ((!classicMode || manualFood) && !manualGather && !manualBuild)
        {
            int cropAdded = 0;
            for (int i = 0; i < _structures.Count && cropAdded < 6 && candidates.Count < SimulationCatalog.MaxJobCandidatesPerEval; i++)
            {
                Structure2D plot = _structures[i];
                if (plot.Kind != StructureKind.CropPlot || plot.IsBlueprint) continue;
                if (_jobs.IsTargetInBackoff(pawn.PawnId, plot.Id, _gameTick)) continue;
                if (!_jobs.HasCapacity(JobReservationSlotKind.CropPlot, plot.Id, 1, pawn.PawnId)) continue;

                float dist = Distance(pawn.X, pawn.Y, plot.TileX + 0.5f, plot.TileY + 0.5f);
                float skill = SimulationCatalog.NormalizeSkill(pawn.Skills.Farming);
                float pref = (pawn.Skills.Farming >= 6 ? 0.86f : 0.45f) + (isDiligent ? 0.08f : 0.0f) + (isAdaptable ? 0.10f : 0.0f);

                if (plot.IsSown && plot.GrowthProgress >= 0.94f)
                {
                    float urgency = manualFood ? 0.92f
                        : (RawFoodPortions < living * 2 ? 0.92f
                        : (_foodUrgencyActive ? 0.85f : 0.78f));
                    int workTicks = Math.Max(22, (int)MathF.Round((SimulationCatalog.CropHarvestWorkHours * SimulationCatalog.TicksPerHour) /
                        SimulationCatalog.ComputeSkillSpeedMultiplier(pawn.Skills.Farming)));
                    JobScoreBreakdown score = JobCoordinator2D.EvaluateCandidateScore(
                        urgency, skill, pref, dist,
                        pawn.LastCompletedJobCategory == JobCoordinator2D.GetJobCategoryId(JobKind.HarvestCrop),
                        isMethodical, manualFood ? "CA.Reason.ManualDirective" : "CA.Reason.HarvestRipeCrop");
                    candidates.Add(new JobCandidate(
                        JobKind.HarvestCrop, plot.Id, plot.TileX, plot.TileY, true,
                        JobReservationSlotKind.CropPlot, plot.Id, ResourceKind.RawFood, 0, workTicks, score));
                    cropAdded++;
                }
                else if (!plot.IsSown && (manualFood || RawFoodPortions < living * 12))
                {
                    float urgency = manualFood ? 0.88f : (_foodUrgencyActive || RawFoodPortions < living * 4 ? 0.80f : 0.72f);
                    int workTicks = Math.Max(18, (int)MathF.Round((SimulationCatalog.CropSowWorkHours * SimulationCatalog.TicksPerHour) /
                        SimulationCatalog.ComputeSkillSpeedMultiplier(pawn.Skills.Farming)));
                    JobScoreBreakdown score = JobCoordinator2D.EvaluateCandidateScore(
                        urgency, skill, pref, dist,
                        pawn.LastCompletedJobCategory == JobCoordinator2D.GetJobCategoryId(JobKind.SowOrTendCrop),
                        isMethodical, "CA.Reason.SowField");
                    candidates.Add(new JobCandidate(
                        JobKind.SowOrTendCrop, plot.Id, plot.TileX, plot.TileY, true,
                        JobReservationSlotKind.CropPlot, plot.Id, ResourceKind.RawFood, 0, workTicks, score));
                    cropAdded++;
                }
                else if (!plot.IsTendedThisCycle && (manualFood || ActiveWorkFocus == WorkFocusTarget.Growing || RawFoodPortions < living * 3) && plot.GrowthProgress < 0.85f)
                {
                    float urgency = manualFood ? 0.72f : 0.56f;
                    int workTicks = Math.Max(16, (int)MathF.Round((SimulationCatalog.CropTendWorkHours * SimulationCatalog.TicksPerHour) /
                        SimulationCatalog.ComputeSkillSpeedMultiplier(pawn.Skills.Farming)));
                    JobScoreBreakdown score = JobCoordinator2D.EvaluateCandidateScore(
                        urgency, skill, pref, dist,
                        pawn.LastCompletedJobCategory == JobCoordinator2D.GetJobCategoryId(JobKind.SowOrTendCrop),
                        isMethodical, "CA.Reason.TendCrops");
                    candidates.Add(new JobCandidate(
                        JobKind.SowOrTendCrop, plot.Id, plot.TileX, plot.TileY, true,
                        JobReservationSlotKind.CropPlot, plot.Id, ResourceKind.RawFood, 0, workTicks, score));
                    cropAdded++;
                }
            }
        }

        // 4. Gathering candidates (Timber, Finite Stone, Wild Berries)
        if (!classicMode || manualGather || manualFood)
        {
            bool needRawUrgently = RawFoodPortions < living * 2 || reserveDays <= SimulationCatalog.FoodUrgencyEnterReserveDays || manualFood;
            bool needWood = WoodStockpile < Math.Max(120, living * 18) || manualGather || ActiveWorkFocus == WorkFocusTarget.MaterialGathering;
            bool needStone = StoneStockpile < Math.Max(60, living * 10) || manualGather || ActiveWorkFocus == WorkFocusTarget.MaterialGathering;

            // Pick nearest few eligible nodes of each kind so candidate list stays tightly bounded
            AddClosestResourceCandidates(pawn, ResourceNodeKind.WildBerryBush, maxToAdd: 3, needRawUrgently, manualGather, manualFood, isSolitary, isDiligent, isAdaptable, isMethodical, candidates);
            if (needWood && !manualFood)
            {
                AddClosestResourceCandidates(pawn, ResourceNodeKind.TimberTree, maxToAdd: 3, needRawUrgently, manualGather, manualFood, isSolitary, isDiligent, isAdaptable, isMethodical, candidates);
            }

            if (needStone && !manualFood)
            {
                AddClosestResourceCandidates(pawn, ResourceNodeKind.StoneBoulder, maxToAdd: 3, needRawUrgently, manualGather, manualFood, isSolitary, isDiligent, isAdaptable, isMethodical, candidates);
            }
        }
    }

    private void AddClosestResourceCandidates(
        Inhabitant2D pawn,
        ResourceNodeKind kind,
        int maxToAdd,
        bool needRawUrgently,
        bool manualGather,
        bool manualFood,
        bool isSolitary,
        bool isDiligent,
        bool isAdaptable,
        bool isMethodical,
        List<JobCandidate> candidates)
    {
        if (kind == ResourceNodeKind.WildBerryBush && !needRawUrgently && !manualGather)
        {
            return;
        }

        // Select up to maxToAdd nearest unreserved available nodes of this kind
        int added = 0;
        Span<int> chosenIds = stackalloc int[3];
        for (int pick = 0; pick < maxToAdd && candidates.Count < SimulationCatalog.MaxJobCandidatesPerEval; pick++)
        {
            ResourceNode2D? best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                ResourceNode2D n = _resourceNodes[i];
                if (n.Kind != kind || n.RemainingYield <= 0) continue;
                if (_jobs.IsTargetInBackoff(pawn.PawnId, n.Id, _gameTick)) continue;
                if (!_jobs.HasCapacity(JobReservationSlotKind.ResourceNode, n.Id, 1, pawn.PawnId)) continue;

                bool alreadyPicked = false;
                for (int c = 0; c < added; c++)
                {
                    if (chosenIds[c] == n.Id) { alreadyPicked = true; break; }
                }

                if (alreadyPicked) continue;

                float d = Distance(pawn.X, pawn.Y, n.TileX + 0.5f, n.TileY + 0.5f);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = n;
                }
            }

            if (best is null) break;
            chosenIds[added++] = best.Id;

            JobKind jobKind = kind switch
            {
                ResourceNodeKind.TimberTree => JobKind.ChopWood,
                ResourceNodeKind.StoneBoulder => JobKind.MineStone,
                _ => JobKind.ForageBerries,
            };

            float urgency = kind switch
            {
                ResourceNodeKind.WildBerryBush => manualFood ? 0.82f : (RawFoodPortions < LivingColonistCount ? 0.88f : 0.68f),
                ResourceNodeKind.TimberTree => manualGather ? 0.90f : (WoodStockpile < 35 ? 0.78f : (ActiveWorkFocus == WorkFocusTarget.MaterialGathering ? 0.72f : 0.52f)),
                _ => manualGather ? 0.88f : (StoneStockpile < 20 ? 0.76f : (ActiveWorkFocus == WorkFocusTarget.MaterialGathering ? 0.70f : 0.48f)),
            };

            float skill = SimulationCatalog.NormalizeSkill(pawn.Skills.Gathering);
            float pref = (pawn.Skills.Gathering >= 6 ? 0.80f : 0.50f) + (isSolitary ? 0.12f : 0.0f) + (isDiligent ? 0.08f : 0.0f) + (isAdaptable ? 0.08f : 0.0f);
            float baseHours = kind switch
            {
                ResourceNodeKind.TimberTree => SimulationCatalog.TimberChopWorkHours,
                ResourceNodeKind.StoneBoulder => SimulationCatalog.StoneMineWorkHours,
                _ => SimulationCatalog.WildBerryForageWorkHours,
            };
            float mult = SimulationCatalog.ComputeSkillSpeedMultiplier(pawn.Skills.Gathering) *
                         (isDiligent ? 1.12f : 1.0f) *
                         (isSolitary ? 1.10f : 1.0f);
            int workTicks = Math.Max(20, (int)MathF.Round((baseHours * SimulationCatalog.TicksPerHour) / mult));
            string reason = manualGather ? "CA.Reason.ManualOrder"
                : (kind == ResourceNodeKind.WildBerryBush ? "CA.Reason.ForageFood" : "CA.Reason.GatherMaterials");

            JobScoreBreakdown score = JobCoordinator2D.EvaluateCandidateScore(
                urgency, skill, pref, bestDist,
                pawn.LastCompletedJobCategory == JobCoordinator2D.GetJobCategoryId(jobKind),
                isMethodical, reason);
            candidates.Add(new JobCandidate(
                jobKind,
                best.Id,
                best.TileX,
                best.TileY,
                AllowTargetTile: kind == ResourceNodeKind.WildBerryBush,
                JobReservationSlotKind.ResourceNode,
                best.Id,
                ResourceKind.Wood,
                0,
                workTicks,
                score));
        }
    }

    private bool TryCommitJob(
        Inhabitant2D pawn,
        JobKind kind,
        int targetEntityId,
        int targetTileX,
        int targetTileY,
        bool allowTargetTile,
        JobReservationSlotKind slotKind,
        int reservedEntityId,
        int requiredWorkTicks,
        JobScoreBreakdown score,
        bool hasResourceRes = false,
        ResourceKind resKind = ResourceKind.Wood,
        int resAmount = 0,
        int secondaryEntityId = -1)
    {
        GridTile start = _navigation.FindNearestWalkableTile(pawn.X, pawn.Y);
        if (!_navigation.TryFindPathToEntity(start, new GridTile(targetTileX, targetTileY), allowTargetTile, _pathScratch, out _))
        {
            _jobs.MarkTargetUnreachable(pawn.PawnId, targetEntityId, _gameTick);
            return false;
        }

        var job = new ActiveJob2D
        {
            JobId = _jobs.AllocateJobId(),
            PawnId = pawn.PawnId,
            Kind = kind,
            State = JobLifecycleState.Travel,
            TargetEntityId = targetEntityId,
            SecondaryEntityId = secondaryEntityId,
            TargetTileX = targetTileX,
            TargetTileY = targetTileY,
            AllowTargetTile = allowTargetTile,
            SlotKind = slotKind,
            ReservedEntityId = reservedEntityId,
            HasResourceReservation = hasResourceRes,
            ReservedResourceKind = resKind,
            ReservedResourceAmount = resAmount,
            RequiredWorkTicks = Math.Max(1, requiredWorkTicks),
            CompletedWorkTicks = 0,
            StartedAtTick = _gameTick,
            SelectedScore = score.TotalScore,
            UrgencyFactor = score.Urgency,
            SkillFactor = score.SkillFit,
            PreferenceFactor = score.Preference,
            ProximityFactor = score.Proximity,
            ContinuityFactor = score.Continuity,
            SelectionReasonKey = score.ReasonKey,
        };

        _jobs.RegisterJob(job);
        AssignPathToPawn(pawn, _pathScratch);
        pawn.ActiveJobId = job.JobId;
        pawn.CurrentJobKind = job.Kind;
        pawn.AssignedEntityId = targetEntityId;
        pawn.CurrentJobScore = score.TotalScore;
        pawn.SelectionReasonKey = score.ReasonKey;
        pawn.TaskProgress = 0.0f;
        pawn.Activity = MapJobKindToActivity(job.Kind, isDelivering: false);
        return true;
    }

    private void ExecuteActiveJob(Inhabitant2D pawn, ActiveJob2D job)
    {
        bool urgentMove = job.Kind is JobKind.ExtinguishFire or JobKind.TendWounded or JobKind.DefendRaider or JobKind.ShelterFromRaid;
        float speed = urgentMove ? SimulationCatalog.UrgentWalkSpeedTilesPerTick : SimulationCatalog.BaseWalkSpeedTilesPerTick;

        // Starvation slows work & movement honestly
        if (pawn.TicksWithoutFood >= SimulationCatalog.StarvationDamageGraceTicks)
        {
            speed *= 0.65f;
        }
        else if (pawn.Hunger <= 0.15f)
        {
            speed *= 0.85f;
        }

        // Dynamic moving target update for Raiders / Bleeding Patients
        if (job.State == JobLifecycleState.Travel)
        {
            if (job.Kind == JobKind.DefendRaider)
            {
                Raider2D? r = FindRaiderById(job.TargetEntityId);
                if (r is null) { CancelPawnJob(pawn, false, "raider_gone"); return; }
                int rx = Math.Clamp((int)MathF.Floor(r.X), 0, MapWidth - 1);
                int ry = Math.Clamp((int)MathF.Floor(r.Y), 0, MapHeight - 1);
                if (Math.Abs(rx - job.TargetTileX) >= 2 || Math.Abs(ry - job.TargetTileY) >= 2)
                {
                    job.TargetTileX = rx;
                    job.TargetTileY = ry;
                    pawn.PathNeedsReplan = true;
                }
            }
            else if (job.Kind == JobKind.TendWounded)
            {
                Inhabitant2D? patient = FindInhabitantById(job.TargetEntityId);
                if (patient is null || !patient.IsLiving || !patient.IsBleedingCritically)
                {
                    CancelPawnJob(pawn, false, "patient_resolved");
                    return;
                }

                int px = Math.Clamp((int)MathF.Floor(patient.X), 0, MapWidth - 1);
                int py = Math.Clamp((int)MathF.Floor(patient.Y), 0, MapHeight - 1);
                if (Math.Abs(px - job.TargetTileX) >= 2 || Math.Abs(py - job.TargetTileY) >= 2)
                {
                    job.TargetTileX = px;
                    job.TargetTileY = py;
                    pawn.PathNeedsReplan = true;
                }
            }
            else if (job.Kind == JobKind.SocialRest)
            {
                Inhabitant2D? partner = FindInhabitantById(job.TargetEntityId);
                if (partner is null || !partner.IsLiving)
                {
                    CancelPawnJob(pawn, false, "social_partner_gone");
                    return;
                }

                int sx = Math.Clamp((int)MathF.Floor(partner.X), 0, MapWidth - 1);
                int sy = Math.Clamp((int)MathF.Floor(partner.Y), 0, MapHeight - 1);
                if (Math.Abs(sx - job.TargetTileX) >= 2 || Math.Abs(sy - job.TargetTileY) >= 2)
                {
                    job.TargetTileX = sx;
                    job.TargetTileY = sy;
                    pawn.PathNeedsReplan = true;
                }
            }

            pawn.Activity = MapJobKindToActivity(job.Kind, isDelivering: false);
            PathFollowResult moveRes = StepAlongActivePath(pawn, job, speed);
            if (moveRes == PathFollowResult.BlockedUnreachable)
            {
                CancelPawnJob(pawn, unreachable: true, reason: "path_blocked");
                return;
            }

            if (moveRes == PathFollowResult.Arrived)
            {
                OnArrivedAtJobTarget(pawn, job);
            }

            return;
        }

        if (job.State == JobLifecycleState.Deliver)
        {
            pawn.Activity = InhabitantActivity.Hauling;
            PathFollowResult moveRes = StepAlongActivePath(pawn, job, speed);
            if (moveRes == PathFollowResult.BlockedUnreachable)
            {
                // Keep carried cargo safe; cancel delivery job so pawn re-evaluates route to Depot
                CancelPawnJob(pawn, unreachable: true, reason: "deliver_blocked");
                return;
            }

            if (moveRes == PathFollowResult.Arrived)
            {
                OnArrivedAtDeliveryTarget(pawn, job);
            }

            return;
        }

        if (job.State == JobLifecycleState.Work)
        {
            StepJobWork(pawn, job);
        }
    }

    private void OnArrivedAtJobTarget(Inhabitant2D pawn, ActiveJob2D job)
    {
        if (job.Kind == JobKind.CookMeals)
        {
            if (job.HasResourceReservation && !job.ReservedMovedToInProgress)
            {
                if (!_ledger.TryMoveReservedToInProgress(ResourceKind.RawFood, job.ReservedResourceAmount, _gameTick, job.JobId, "cook_start"))
                {
                    CancelPawnJob(pawn, false, "cook_input_missing");
                    return;
                }

                job.ReservedMovedToInProgress = true;
            }

            job.State = JobLifecycleState.Work;
            return;
        }

        if (job.Kind == JobKind.HaulBlueprintMaterials)
        {
            // Arrived at Depot: pick up reserved materials for blueprint and switch to Deliver -> Blueprint!
            Structure2D? bp = FindStructureById(job.TargetEntityId);
            if (bp is null || !bp.IsBlueprint)
            {
                CancelPawnJob(pawn, false, "bp_missing");
                return;
            }

            if (pawn.CarriedAmount > 0)
            {
                CancelPawnJob(pawn, false, "already_carrying");
                return;
            }

            int availReserved = job.ReservedResourceKind == ResourceKind.Wood ? bp.ReservedWood : bp.ReservedStone;
            int pickup = Math.Min(job.ReservedResourceAmount, availReserved);
            if (pickup <= 0 || !_ledger.TryMoveReservedToCarry(job.ReservedResourceKind, pickup, _gameTick, pawn.PawnId, "bp_haul_pickup"))
            {
                CancelPawnJob(pawn, false, "bp_reserved_empty");
                return;
            }

            if (job.ReservedResourceKind == ResourceKind.Wood) bp.ReservedWood -= pickup;
            else bp.ReservedStone -= pickup;

            pawn.CarriedCargo = InventoryLedger.ResourceToCargo(job.ReservedResourceKind);
            pawn.CarriedAmount = pickup;
            job.ReservedResourceAmount = pickup;
            job.TargetTileX = bp.TileX;
            job.TargetTileY = bp.TileY;
            job.AllowTargetTile = false;
            job.State = JobLifecycleState.Deliver;
            if (!TryReplanPathForJob(pawn, job))
            {
                CancelPawnJob(pawn, unreachable: true, reason: "bp_deliver_unreachable");
            }

            return;
        }

        if (job.Kind == JobKind.DeliverCarriedCargo)
        {
            DepositCarriedCargoToDepot(pawn, countAsFreshGather: false);
            CompletePawnJob(pawn, job);
            return;
        }

        job.State = JobLifecycleState.Work;
    }

    private void OnArrivedAtDeliveryTarget(Inhabitant2D pawn, ActiveJob2D job)
    {
        if (job.Kind == JobKind.HaulBlueprintMaterials)
        {
            Structure2D? bp = FindStructureById(job.TargetEntityId);
            if (bp is not null && bp.IsBlueprint && pawn.CarriedAmount > 0 && pawn.CarriedCargo != CargoKind.None)
            {
                ResourceKind res = InventoryLedger.CargoToResource(pawn.CarriedCargo);
                int amount = pawn.CarriedAmount;
                if (_ledger.TryDeliverCarryToInProgress(res, amount, _gameTick, bp.Id, "bp_deliver"))
                {
                    if (res == ResourceKind.Wood) bp.DeliveredWood += amount;
                    else if (res == ResourceKind.Stone) bp.DeliveredStone += amount;
                    pawn.CarriedCargo = CargoKind.None;
                    pawn.CarriedAmount = 0;
                    SpawnCue(bp.TileX + 0.5f, bp.TileY + 0.4f, 0xFFBCAA94, res == ResourceKind.Wood ? "CA.Demo.Cue.Wood" : "CA.Demo.Cue.Stone", amount);
                }
            }

            CompletePawnJob(pawn, job);
            return;
        }

        // Normal gathered cargo delivered to StockpileDepot
        DepositCarriedCargoToDepot(pawn, countAsFreshGather: true);
        CompletePawnJob(pawn, job);
    }

    private void StepJobWork(Inhabitant2D pawn, ActiveJob2D job)
    {
        pawn.Activity = MapJobKindToActivity(job.Kind, isDelivering: false);

        // Work efficiency modifier from starvation, fatigue, and injury (honest CA-S01 A2 coupling)
        int workStep = 1;
        if (pawn.TicksWithoutFood >= SimulationCatalog.StarvationDamageGraceTicks && (_gameTick & 1L) == 1L)
        {
            workStep = 0; // 50% capacity when severely starving
        }
        else if ((pawn.Hunger <= 0.15f || pawn.Energy <= 0.22f || pawn.Health < 0.65f) && (_gameTick % 4L) == 0L)
        {
            workStep = 0; // 75% capacity when very hungry, fatigued, or injured
        }

        switch (job.Kind)
        {
            case JobKind.EatMeal:
                job.CompletedWorkTicks++;
                pawn.TaskProgress = job.WorkProgress;
                if (job.CompletedWorkTicks >= job.RequiredWorkTicks)
                {
                    if (job.HasResourceReservation && _ledger.TryConsumeFromReserved(job.ReservedResourceKind, 1, _gameTick, pawn.PawnId, "eat_meal"))
                    {
                        job.HasResourceReservation = false;
                        job.ReservedResourceAmount = 0;
                        if (job.ReservedResourceKind == ResourceKind.CookedMeal)
                        {
                            pawn.Hunger = Math.Min(1.0f, pawn.Hunger + SimulationCatalog.CookedMealHungerRestore);
                            pawn.Mood = Math.Min(1.0f, pawn.Mood + 0.04f);
                        }
                        else
                        {
                            pawn.Hunger = Math.Min(1.0f, pawn.Hunger + SimulationCatalog.RawFoodHungerRestore);
                            pawn.Mood = Math.Max(0.08f, pawn.Mood - SimulationCatalog.RawFoodMoodPenalty);
                        }

                        pawn.TicksWithoutFood = 0;
                    }

                    CompletePawnJob(pawn, job);
                }

                return;

            case JobKind.RestAndRecover:
            {
                Structure2D? restSite = FindStructureById(job.TargetEntityId);
                bool inBed = restSite is not null && !restSite.IsBlueprint && restSite.Kind is StructureKind.ShelterCabin or StructureKind.MedicalTent;
                float rec = inBed ? SimulationCatalog.EnergyRecoveryPerTickInBed : SimulationCatalog.EnergyRecoveryPerTickCampGround;
                pawn.Energy = Math.Min(1.0f, pawn.Energy + rec);
                pawn.TaskProgress = pawn.Energy;
                if (pawn.Energy >= SimulationCatalog.EnergyRestComplete &&
                    !pawn.IsBleedingCritically &&
                    pawn.ManualOrder != InhabitantManualOrder.RestAndHeal)
                {
                    CompletePawnJob(pawn, job);
                }

                return;
            }

            case JobKind.SocialRest:
            {
                Inhabitant2D? partner = FindInhabitantById(job.TargetEntityId);
                if (partner is null || !partner.IsLiving)
                {
                    CancelPawnJob(pawn, false, "social_partner_gone");
                    return;
                }

                if (Distance(pawn.X, pawn.Y, partner.X, partner.Y) > 2.4f)
                {
                    job.TargetTileX = Math.Clamp((int)MathF.Floor(partner.X), 0, MapWidth - 1);
                    job.TargetTileY = Math.Clamp((int)MathF.Floor(partner.Y), 0, MapHeight - 1);
                    job.State = JobLifecycleState.Travel;
                    if (!TryReplanPathForJob(pawn, job)) CancelPawnJob(pawn, unreachable: true, reason: "social_partner_unreachable");
                    return;
                }

                pawn.SocialPartnerPawnId = partner.PawnId;
                job.CompletedWorkTicks++;
                pawn.TaskProgress = job.WorkProgress;
                if (job.CompletedWorkTicks >= job.RequiredWorkTicks)
                {
                    float moodGain = pawn.HasTrait(PioneerTrait.Sociable)
                        ? SimulationCatalog.SocialChatMoodRestore * 1.18f
                        : SimulationCatalog.SocialChatMoodRestore;
                    pawn.Social = Math.Min(1.0f, pawn.Social + SimulationCatalog.SocialChatNeedRestore);
                    pawn.Mood = Math.Min(1.0f, pawn.Mood + moodGain);
                    partner.Social = Math.Min(1.0f, partner.Social + (SimulationCatalog.SocialChatNeedRestore * 0.75f));
                    partner.Mood = Math.Min(1.0f, partner.Mood + (moodGain * 0.75f));
                    pawn.AppendPersonalHistory(_gameTick, "CA.History.SocialChat", partnerEn: partner.DisplayNameEn, partnerRu: partner.DisplayNameRu);
                    _chronicle.Record(
                        _gameTick,
                        ChroniclePriority.Info,
                        ChronicleEventKind.SocialBondMoment,
                        "CA.Chron.SocialChat",
                        focusKind: InspectionTargetKind.Inhabitant,
                        focusEntityId: pawn.PawnId,
                        focusX: pawn.X,
                        focusY: pawn.Y,
                        cooldownTicks: 1800L,
                        subjectNameEn: pawn.DisplayNameEn,
                        subjectNameRu: pawn.DisplayNameRu);
                    CompletePawnJob(pawn, job);
                }

                return;
            }

            case JobKind.ExtinguishFire:
            {
                FireHazard2D? fire = FindFireById(job.TargetEntityId);
                if (fire is null) { CompletePawnJob(pawn, job); return; }
                fire.Intensity -= 0.028f;
                pawn.TaskProgress = Math.Clamp(1.0f - fire.Intensity, 0.0f, 1.0f);
                if (fire.Intensity <= 0.0f)
                {
                    SpawnCue(fire.TileX + 0.5f, fire.TileY + 0.5f, 0xFF4FC3F7, "CA.Demo.Cue.FireOut", 1);
                    float fx = fire.TileX + 0.5f;
                    float fy = fire.TileY + 0.5f;
                    _fires.Remove(fire);
                    TotalFiresExtinguished++;
                    _chronicle.Record(
                        _gameTick,
                        ChroniclePriority.Milestone,
                        ChronicleEventKind.FireExtinguished,
                        "CA.Chron.FireOut",
                        paramA: TotalFiresExtinguished,
                        focusX: fx,
                        focusY: fy,
                        cooldownTicks: 20L);
                    CompletePawnJob(pawn, job);
                }

                return;
            }

            case JobKind.TendWounded:
            {
                Inhabitant2D? patient = FindInhabitantById(job.TargetEntityId);
                if (patient is null || !patient.IsLiving || !patient.IsBleedingCritically)
                {
                    CompletePawnJob(pawn, job);
                    return;
                }

                if (Distance(pawn.X, pawn.Y, patient.X, patient.Y) > 2.4f)
                {
                    job.TargetTileX = Math.Clamp((int)MathF.Floor(patient.X), 0, MapWidth - 1);
                    job.TargetTileY = Math.Clamp((int)MathF.Floor(patient.Y), 0, MapHeight - 1);
                    job.State = JobLifecycleState.Travel;
                    if (!TryReplanPathForJob(pawn, job)) CancelPawnJob(pawn, unreachable: true, reason: "patient_unreachable");
                    return;
                }

                job.CompletedWorkTicks++;
                pawn.TaskProgress = job.WorkProgress;
                if (job.CompletedWorkTicks >= job.RequiredWorkTicks)
                {
                    bool usedMed = _ledger.TryConsumeFromAvailable(ResourceKind.Medicine, 1, _gameTick, patient.PawnId, "tend_wound");
                    patient.IsBleedingCritically = false;
                    patient.NeedsMedicalTending = false;
                    patient.Health = Math.Min(1.0f, patient.Health + (usedMed ? SimulationCatalog.MedicalTendHealWithMedicine : SimulationCatalog.MedicalTendHealFieldBandage));
                    TotalWoundsTended++;
                    GrantSkillXp(pawn, SkillKind.Medical, 24.0f);
                    pawn.AppendPersonalHistory(_gameTick, "CA.History.Tended", partnerEn: patient.DisplayNameEn, partnerRu: patient.DisplayNameRu);
                    SpawnCue(patient.X, patient.Y, 0xFF81C784, "CA.Demo.Cue.Tended", 1);
                    _chronicle.Record(
                        _gameTick,
                        ChroniclePriority.Milestone,
                        ChronicleEventKind.ColonistTended,
                        "CA.Chron.Tended",
                        paramA: TotalWoundsTended,
                        focusKind: InspectionTargetKind.Inhabitant,
                        focusEntityId: patient.PawnId,
                        focusX: patient.X,
                        focusY: patient.Y,
                        cooldownTicks: 20L,
                        subjectNameEn: patient.DisplayNameEn,
                        subjectNameRu: patient.DisplayNameRu);
                    CompletePawnJob(pawn, job);
                }

                return;
            }

            case JobKind.DefendRaider:
            {
                Raider2D? raider = FindRaiderById(job.TargetEntityId);
                if (raider is null || raider.Health <= 0.0f) { CompletePawnJob(pawn, job); return; }
                if (Distance(pawn.X, pawn.Y, raider.X, raider.Y) > 2.2f)
                {
                    job.TargetTileX = Math.Clamp((int)MathF.Floor(raider.X), 0, MapWidth - 1);
                    job.TargetTileY = Math.Clamp((int)MathF.Floor(raider.Y), 0, MapHeight - 1);
                    job.State = JobLifecycleState.Travel;
                    if (!TryReplanPathForJob(pawn, job)) CancelPawnJob(pawn, unreachable: true, reason: "raider_unreachable");
                    return;
                }

                float dmg = 0.028f * SimulationCatalog.ComputeSkillSpeedMultiplier(pawn.Skills.Defense);
                raider.Health -= dmg;
                pawn.TaskProgress = Math.Clamp(1.0f - raider.Health, 0.0f, 1.0f);
                if (raider.Health <= 0.0f)
                {
                    GrantSkillXp(pawn, SkillKind.Defense, 20.0f);
                    CompletePawnJob(pawn, job);
                }

                return;
            }

            case JobKind.ShelterFromRaid:
                if (_raiders.Count == 0 || !CiviliansSheltered)
                {
                    CompletePawnJob(pawn, job);
                }

                return;

            case JobKind.GuardWatchtower:
                job.CompletedWorkTicks++;
                pawn.TaskProgress = job.WorkProgress;
                if (job.CompletedWorkTicks >= job.RequiredWorkTicks || ManualWorkDirective != WorkDirectiveOverride.DefendPerimeter)
                {
                    CompletePawnJob(pawn, job);
                }

                return;

            case JobKind.CookMeals:
                job.CompletedWorkTicks += workStep;
                pawn.TaskProgress = job.WorkProgress;
                if (job.CompletedWorkTicks >= job.RequiredWorkTicks)
                {
                    if (job.HasResourceReservation && job.ReservedMovedToInProgress &&
                        _ledger.TryConsumeInProgress(ResourceKind.RawFood, job.ReservedResourceAmount, _gameTick, job.JobId, "cook_complete"))
                    {
                        job.HasResourceReservation = false;
                        job.ReservedMovedToInProgress = false;
                        job.ReservedResourceAmount = 0;
                        int outMeals = SimulationCatalog.HearthRecipeCookedOutputPortions;
                        _ledger.ProduceToAvailable(ResourceKind.CookedMeal, outMeals, _gameTick, job.TargetEntityId, "cook_output");
                        GrantSkillXp(pawn, SkillKind.Cooking, 14.0f);
                        SpawnCue(pawn.X, pawn.Y - 0.3f, 0xFFFFB74D, "CA.Demo.Cue.Meals", outMeals);
                    }

                    CompletePawnJob(pawn, job);
                }

                return;

            case JobKind.HarvestCrop:
            {
                Structure2D? plot = FindStructureById(job.TargetEntityId);
                if (plot is null || plot.IsBlueprint || !plot.IsSown) { CancelPawnJob(pawn, false, "plot_gone"); return; }
                job.CompletedWorkTicks += workStep;
                pawn.TaskProgress = job.WorkProgress;
                if (job.CompletedWorkTicks >= job.RequiredWorkTicks)
                {
                    if (pawn.CarriedAmount > 0) { CancelPawnJob(pawn, false, "already_carrying"); return; }
                    plot.GrowthProgress = 0.0f;
                    plot.IsSown = false;
                    plot.IsTendedThisCycle = false;
                    int yield = SimulationCatalog.CropHarvestRawPortions;
                    _ledger.ProduceToCarry(ResourceKind.RawFood, yield, _gameTick, pawn.PawnId, "crop_harvest");
                    pawn.CarriedCargo = CargoKind.RawFood;
                    pawn.CarriedAmount = yield;
                    GrantSkillXp(pawn, SkillKind.Farming, 14.0f);
                    TransitionToDepotDelivery(pawn, job);
                }

                return;
            }

            case JobKind.SowOrTendCrop:
            {
                Structure2D? plot = FindStructureById(job.TargetEntityId);
                if (plot is null || plot.IsBlueprint) { CancelPawnJob(pawn, false, "plot_gone"); return; }
                job.CompletedWorkTicks += workStep;
                pawn.TaskProgress = job.WorkProgress;
                if (job.CompletedWorkTicks >= job.RequiredWorkTicks)
                {
                    if (!plot.IsSown)
                    {
                        plot.IsSown = true;
                        plot.IsTendedThisCycle = false;
                        plot.GrowthProgress = 0.05f;
                    }
                    else
                    {
                        plot.IsTendedThisCycle = true;
                        plot.GrowthProgress = Math.Min(0.92f, plot.GrowthProgress + SimulationCatalog.CropTendGrowthBonus);
                    }

                    GrantSkillXp(pawn, SkillKind.Farming, 10.0f);
                    CompletePawnJob(pawn, job);
                }

                return;
            }

            case JobKind.ConstructBlueprint:
            {
                Structure2D? bp = FindStructureById(job.TargetEntityId);
                if (bp is null || !bp.IsBlueprint) { CompletePawnJob(pawn, job); return; }
                if (!bp.HasAllMaterialsDelivered) { CancelPawnJob(pawn, false, "bp_missing_mats"); return; }

                if (workStep > 0)
                {
                    SimulationCatalog.StructureSpec spec = SimulationCatalog.GetStructureSpec(bp.Kind);
                    float speedMult = SimulationCatalog.ComputeSkillSpeedMultiplier(pawn.Skills.Construction) *
                                      (pawn.HasTrait(PioneerTrait.Diligent) ? 1.12f : 1.0f);
                    bp.BuildProgress = Math.Min(1.0f, bp.BuildProgress + (speedMult / spec.BuildWorkTicks));
                    pawn.TaskProgress = bp.BuildProgress;
                }

                if (bp.BuildProgress >= 1.0f)
                {
                    if (bp.DeliveredWood > 0)
                    {
                        _ledger.TryConsumeInProgress(ResourceKind.Wood, bp.DeliveredWood, _gameTick, bp.Id, "bp_built_wood");
                        bp.DeliveredWood = 0;
                    }

                    if (bp.DeliveredStone > 0)
                    {
                        _ledger.TryConsumeInProgress(ResourceKind.Stone, bp.DeliveredStone, _gameTick, bp.Id, "bp_built_stone");
                        bp.DeliveredStone = 0;
                    }

                    bp.IsBlueprint = false;
                    bp.Integrity = 1.0f;
                    TotalStructuresBuilt++;
                    RebuildNavigationGrid();
                    // Relocate any living inhabitant standing on the newly solid footprint to an adjacent walkable tile
                    if (SimulationCatalog.GetStructureSpec(bp.Kind).BlocksTraversal)
                    {
                        for (int k = 0; k < _inhabitants.Count; k++)
                        {
                            Inhabitant2D other = _inhabitants[k];
                            if (!other.IsLiving) continue;
                            if ((int)MathF.Floor(other.X) == bp.TileX && (int)MathF.Floor(other.Y) == bp.TileY)
                            {
                                GridTile safe = _navigation.FindNearestWalkableTile(other.X, other.Y);
                                other.X = safe.X + 0.5f;
                                other.Y = safe.Y + 0.5f;
                                other.PathNeedsReplan = true;
                            }
                        }
                    }

                    TerrainLayoutVersion++;
                    pawn.Mood = Math.Min(1.0f, pawn.Mood + 0.05f);
                    GrantSkillXp(pawn, SkillKind.Construction, 24.0f);
                    pawn.AppendPersonalHistory(_gameTick, "CA.History.BuiltStructure");
                    SpawnCue(bp.TileX + 0.5f, bp.TileY + 0.5f, 0xFFFFD54F, "CA.Demo.Cue.Built", 1);

                    string chronKey = bp.Kind switch
                    {
                        StructureKind.Watchtower => "CA.Chron.BuiltTower",
                        StructureKind.HearthKitchen => "CA.Chron.BuiltHearth",
                        _ => "CA.Chron.BuiltCabin",
                    };
                    _chronicle.Record(
                        _gameTick,
                        ChroniclePriority.Milestone,
                        ChronicleEventKind.StructureCompleted,
                        chronKey,
                        paramA: bp.Kind == StructureKind.Watchtower ? (int)MathF.Round(ComputePerimeterDefenseReadiness() * 100f) : CountEnclosedBeds(),
                        paramB: LivingColonistCount,
                        focusKind: InspectionTargetKind.Structure,
                        focusEntityId: bp.Id,
                        focusX: bp.TileX + 0.5f,
                        focusY: bp.TileY + 0.5f,
                        cooldownTicks: 10L);
                    CompletePawnJob(pawn, job);
                }

                return;
            }

            case JobKind.ChopWood:
            case JobKind.MineStone:
            case JobKind.ForageBerries:
            {
                ResourceNode2D? node = FindResourceNodeById(job.TargetEntityId);
                if (node is null || node.RemainingYield <= 0)
                {
                    CancelPawnJob(pawn, false, "node_depleted");
                    return;
                }

                job.CompletedWorkTicks += workStep;
                pawn.TaskProgress = job.WorkProgress;
                if (job.CompletedWorkTicks >= job.RequiredWorkTicks)
                {
                    if (pawn.CarriedAmount > 0) { CancelPawnJob(pawn, false, "already_carrying"); return; }
                    int batch = node.Kind switch
                    {
                        ResourceNodeKind.TimberTree => SimulationCatalog.TimberChopBatchSize,
                        ResourceNodeKind.StoneBoulder => SimulationCatalog.StoneMineBatchSize,
                        _ => SimulationCatalog.WildBerryForageBatchSize,
                    };
                    int harvest = Math.Min(batch, node.RemainingYield);
                    node.RemainingYield -= harvest;
                    if (node.RemainingYield <= 0)
                    {
                        node.DepletedAtTick = _gameTick;
                        node.RegrowthProgress = 0.0f;
                        if (node.Kind is ResourceNodeKind.TimberTree or ResourceNodeKind.StoneBoulder)
                        {
                            RebuildNavigationGrid();
                        }
                    }

                    ResourceKind res = node.Kind switch
                    {
                        ResourceNodeKind.TimberTree => ResourceKind.Wood,
                        ResourceNodeKind.StoneBoulder => ResourceKind.Stone,
                        _ => ResourceKind.RawFood,
                    };
                    _ledger.ProduceToCarry(res, harvest, _gameTick, pawn.PawnId, "gather_node");
                    pawn.CarriedCargo = InventoryLedger.ResourceToCargo(res);
                    pawn.CarriedAmount = harvest;
                    GrantSkillXp(pawn, SkillKind.Gathering, 14.0f);
                    TransitionToDepotDelivery(pawn, job);
                }

                return;
            }
        }
    }

    private void TransitionToDepotDelivery(Inhabitant2D pawn, ActiveJob2D job)
    {
        Structure2D? depot = FindPrimaryStructureOrNull(StructureKind.StockpileDepot);
        if (depot is null)
        {
            CompletePawnJob(pawn, job);
            return;
        }

        // Release resource/crop slot immediately once harvest finishes so another worker can sow/gather
        job.SlotKind = JobReservationSlotKind.None;
        job.ReservedEntityId = -1;
        job.TargetEntityId = depot.Id;
        job.TargetTileX = depot.TileX;
        job.TargetTileY = depot.TileY;
        job.AllowTargetTile = false;
        job.State = JobLifecycleState.Deliver;
        pawn.AssignedEntityId = depot.Id;
        pawn.TaskProgress = 0.0f;
        pawn.Activity = InhabitantActivity.Hauling;

        if (!TryReplanPathForJob(pawn, job))
        {
            CancelPawnJob(pawn, unreachable: true, reason: "depot_unreachable");
        }
    }

    private void DepositCarriedCargoToDepot(Inhabitant2D pawn, bool countAsFreshGather)
    {
        if (pawn.CarriedCargo == CargoKind.None || pawn.CarriedAmount <= 0) return;

        int amount = pawn.CarriedAmount;
        ResourceKind res = InventoryLedger.CargoToResource(pawn.CarriedCargo);
        if (_ledger.TryDeliverCarryToAvailable(res, amount, _gameTick, pawn.PawnId, "depot_deliver"))
        {
            if (countAsFreshGather)
            {
                TotalResourcesGathered += amount;
                (uint color, string key) = res switch
                {
                    ResourceKind.Wood => (0xFFBCAA94U, "CA.Demo.Cue.Wood"),
                    ResourceKind.Stone => (0xFFB0BEC5U, "CA.Demo.Cue.Stone"),
                    ResourceKind.RawFood => (0xFFA5D6A7U, "CA.Demo.Cue.Food"),
                    _ => (0xFFFFB74DU, "CA.Demo.Cue.Meals"),
                };
                SpawnCue(pawn.X, pawn.Y, color, key, amount);
            }

            pawn.CarriedCargo = CargoKind.None;
            pawn.CarriedAmount = 0;
        }
    }

    private void CompletePawnJob(Inhabitant2D pawn, ActiveJob2D job)
    {
        int cat = JobCoordinator2D.GetJobCategoryId(job.Kind);
        if (cat > 0)
        {
            pawn.LastCompletedJobCategory = cat;
        }

        _jobs.RemoveCompletedJob(job);
        pawn.ActiveJobId = -1;
        pawn.CurrentJobKind = JobKind.None;
        pawn.AssignedEntityId = -1;
        pawn.SocialPartnerPawnId = -1;
        pawn.TaskProgress = 0.0f;
        pawn.ActivePath.Clear();
        pawn.PathCursor = 0;
        pawn.Activity = InhabitantActivity.Idle;
    }

    private void StepIdleOrSocialRest(Inhabitant2D pawn)
    {
        // Try a genuine social chat interaction if social need is below threshold and a nearby living villager is off-duty/resting!
        if (pawn.Social < SimulationCatalog.SocialChatTrigger)
        {
            Inhabitant2D? partner = FindNearbySocialPartner(pawn);
            if (partner is not null)
            {
                if (TryCommitJob(
                    pawn,
                    JobKind.SocialRest,
                    partner.PawnId,
                    Math.Clamp((int)MathF.Floor(partner.X), 0, MapWidth - 1),
                    Math.Clamp((int)MathF.Floor(partner.Y), 0, MapHeight - 1),
                    allowTargetTile: true,
                    JobReservationSlotKind.SocialPartner,
                    partner.PawnId,
                    requiredWorkTicks: SimulationCatalog.SocialChatDurationTicks,
                    new JobScoreBreakdown(0.55f, 0.55f, 0.5f, pawn.HasTrait(PioneerTrait.Sociable) ? 0.95f : 0.65f, 0.90f, 0.0f, "CA.Reason.SocialChat")))
                {
                    return;
                }
            }
        }

        // Gentle bounded stroll near central clearing strictly on walkable tiles
        pawn.Activity = InhabitantActivity.Idle;
        pawn.SelectionReasonKey = "CA.Reason.Idle";
        if (pawn.ActivePath.Count == 0 || pawn.PathCursor >= pawn.ActivePath.Count)
        {
            if ((_gameTick + (pawn.PawnId * 17L)) % 150 == 0)
            {
                int cx = (int)MathF.Floor(SettlementCenterX);
                int cy = (int)MathF.Floor(SettlementCenterY);
                int gx = Math.Clamp(cx + (NextInt(9) - 4), 2, MapWidth - 4);
                int gy = Math.Clamp(cy + (NextInt(9) - 4), 2, MapHeight - 3);
                if (_navigation.IsWalkable(gx, gy))
                {
                    GridTile start = _navigation.FindNearestWalkableTile(pawn.X, pawn.Y);
                    if (_navigation.TryFindPathToEntity(start, new GridTile(gx, gy), true, _pathScratch, out _))
                    {
                        AssignPathToPawn(pawn, _pathScratch);
                    }
                }
            }
        }
        else
        {
            if (pawn.PathNeedsReplan ||
                (pawn.PathNavVersion != _navigation.NavVersion && !_navigation.IsRemainingPathStillClear(pawn.ActivePath, pawn.PathCursor)) ||
                !_navigation.IsWalkable(pawn.ActivePath[pawn.PathCursor].X, pawn.ActivePath[pawn.PathCursor].Y))
            {
                pawn.ActivePath.Clear();
                pawn.PathCursor = 0;
                pawn.PathNeedsReplan = false;
                return;
            }

            pawn.PathNavVersion = _navigation.NavVersion;
            StepWaypointRaw(pawn, 0.052f);
        }
    }

    private enum PathFollowResult : byte
    {
        Moving = 0,
        Arrived = 1,
        BlockedUnreachable = 2,
    }

    private PathFollowResult StepAlongActivePath(Inhabitant2D pawn, ActiveJob2D job, float speedPerTick)
    {
        bool needsReplan = pawn.PathNeedsReplan || pawn.ActivePath.Count == 0;
        if (!needsReplan && pawn.PathNavVersion != _navigation.NavVersion)
        {
            // O(pathLen) check: avoid global A* stampede when an unrelated tile changed elsewhere on the map!
            if (_navigation.IsRemainingPathStillClear(pawn.ActivePath, pawn.PathCursor))
            {
                pawn.PathNavVersion = _navigation.NavVersion;
            }
            else
            {
                needsReplan = true;
            }
        }

        if (needsReplan)
        {
            if (!TryReplanPathForJob(pawn, job))
            {
                return PathFollowResult.BlockedUnreachable;
            }
        }

        if (pawn.PathCursor < pawn.ActivePath.Count)
        {
            GridTile wp = pawn.ActivePath[pawn.PathCursor];
            if (!_navigation.IsWalkable(wp.X, wp.Y))
            {
                if (!TryReplanPathForJob(pawn, job))
                {
                    return PathFollowResult.BlockedUnreachable;
                }
            }
        }

        bool reachedEndOfSegment = pawn.PathCursor >= pawn.ActivePath.Count || StepWaypointRaw(pawn, speedPerTick);
        if (!reachedEndOfSegment)
        {
            return PathFollowResult.Moving;
        }

        // Verify actual proximity to the goal tile so >128-waypoint paths chain segments instead of arriving remotely!
        int curTileX = Math.Clamp((int)MathF.Floor(pawn.X), 0, MapWidth - 1);
        int curTileY = Math.Clamp((int)MathF.Floor(pawn.Y), 0, MapHeight - 1);
        int manhattan = Math.Abs(curTileX - job.TargetTileX) + Math.Abs(curTileY - job.TargetTileY);
        bool closeEnough = job.AllowTargetTile ? manhattan <= 1 : (Math.Abs(curTileX - job.TargetTileX) <= 1 && Math.Abs(curTileY - job.TargetTileY) <= 1 && manhattan <= 2);
        if (!closeEnough)
        {
            if (!TryReplanPathForJob(pawn, job))
            {
                return PathFollowResult.BlockedUnreachable;
            }

            return PathFollowResult.Moving;
        }

        return PathFollowResult.Arrived;
    }

    private bool StepWaypointRaw(Inhabitant2D pawn, float speedPerTick)
    {
        if (pawn.PathCursor >= pawn.ActivePath.Count)
        {
            return true;
        }

        GridTile wp = pawn.ActivePath[pawn.PathCursor];
        float tx = wp.X + 0.5f;
        float ty = wp.Y + 0.5f;
        pawn.TargetX = tx;
        pawn.TargetY = ty;

        int curX = Math.Clamp((int)MathF.Floor(pawn.X), 0, MapWidth - 1);
        int curY = Math.Clamp((int)MathF.Floor(pawn.Y), 0, MapHeight - 1);
        float moveCost = _navigation.GetMoveCost(curX, curY);
        float effectiveSpeed = float.IsFinite(moveCost) && moveCost > 0.1f
            ? speedPerTick / Math.Clamp(moveCost, 0.75f, 1.65f)
            : speedPerTick;

        float dx = tx - pawn.X;
        float dy = ty - pawn.Y;
        float lenSq = (dx * dx) + (dy * dy);
        if (lenSq > 0.001f)
        {
            float inv = 1.0f / MathF.Sqrt(lenSq);
            pawn.FacingX = dx * inv;
            pawn.FacingY = dy * inv;
        }

        MoveToward(pawn.X, pawn.Y, tx, ty, effectiveSpeed, out float nx, out float ny);
        pawn.X = nx;
        pawn.Y = ny;

        if (Distance(pawn.X, pawn.Y, tx, ty) <= 0.12f)
        {
            pawn.PathCursor++;
            if (pawn.PathCursor < pawn.ActivePath.Count)
            {
                GridTile nextWp = pawn.ActivePath[pawn.PathCursor];
                pawn.TargetX = nextWp.X + 0.5f;
                pawn.TargetY = nextWp.Y + 0.5f;
            }
        }

        return pawn.PathCursor >= pawn.ActivePath.Count;
    }

    private bool TryReplanPathForJob(Inhabitant2D pawn, ActiveJob2D job)
    {
        GridTile start = _navigation.FindNearestWalkableTile(pawn.X, pawn.Y);
        if (!_navigation.TryFindPathToEntity(start, new GridTile(job.TargetTileX, job.TargetTileY), job.AllowTargetTile, _pathScratch, out _))
        {
            return false;
        }

        AssignPathToPawn(pawn, _pathScratch);
        return true;
    }

    private void AssignPathToPawn(Inhabitant2D pawn, List<GridTile> waypoints)
    {
        pawn.ActivePath.Clear();
        for (int i = 0; i < waypoints.Count; i++)
        {
            pawn.ActivePath.Add(waypoints[i]);
        }

        // Skip waypoint 0 if we are already standing on that tile and there is a next step
        pawn.PathCursor = (waypoints.Count > 1 && Distance(pawn.X, pawn.Y, waypoints[0].X + 0.5f, waypoints[0].Y + 0.5f) < 0.45f) ? 1 : 0;
        pawn.PathNavVersion = _navigation.NavVersion;
        pawn.PathNeedsReplan = false;
        if (pawn.PathCursor < waypoints.Count)
        {
            pawn.TargetX = waypoints[pawn.PathCursor].X + 0.5f;
            pawn.TargetY = waypoints[pawn.PathCursor].Y + 0.5f;
        }
    }

    private void GrantSkillXp(Inhabitant2D pawn, SkillKind skillKind, float xpGain)
    {
        float mult = pawn.HasTrait(PioneerTrait.Adaptable) ? 1.20f : 1.0f;
        if (pawn.Skills.AddXp(skillKind, xpGain * mult, out int newLevel))
        {
            pawn.AppendPersonalHistory(_gameTick, "CA.History.SkillUp", paramA: newLevel);
        }
    }

    private FireHazard2D? FindBestReachableFire(Inhabitant2D pawn)
    {
        FireHazard2D? best = null;
        float bestDist = float.MaxValue;
        for (int i = 0; i < _fires.Count; i++)
        {
            FireHazard2D f = _fires[i];
            if (_jobs.IsTargetInBackoff(pawn.PawnId, f.Id, _gameTick)) continue;
            if (!_jobs.HasCapacity(JobReservationSlotKind.FireHazard, f.Id, 2, pawn.PawnId)) continue;
            float d = Distance(pawn.X, pawn.Y, f.TileX + 0.5f, f.TileY + 0.5f);
            if (d < bestDist) { bestDist = d; best = f; }
        }

        return best;
    }

    private Inhabitant2D? FindBestReachableBleedingPatient(Inhabitant2D doctor)
    {
        Inhabitant2D? best = null;
        float bestDist = float.MaxValue;
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            if (!p.IsLiving || !p.IsBleedingCritically || p.PawnId == doctor.PawnId) continue;
            if (_jobs.IsTargetInBackoff(doctor.PawnId, p.PawnId, _gameTick)) continue;
            if (!_jobs.HasCapacity(JobReservationSlotKind.MedicalPatient, p.PawnId, 1, doctor.PawnId)) continue;
            float d = Distance(doctor.X, doctor.Y, p.X, p.Y);
            if (d < bestDist) { bestDist = d; best = p; }
        }

        return best;
    }

    private Structure2D? FindBestReachableRestStructure(Inhabitant2D pawn)
    {
        if (pawn.IsBleedingCritically)
        {
            Structure2D? med = FindPrimaryStructureOrNull(StructureKind.MedicalTent);
            if (med is not null && CanReachTargetTile(pawn, med.TileX, med.TileY, allowTargetTile: false, med.Id))
            {
                return med;
            }
        }

        // Prefer a reachable ShelterCabin with an unreserved bed slot!
        int bedCap = SimulationCatalog.GetStructureSpec(StructureKind.ShelterCabin).BedCapacity;
        Structure2D? bestCabin = null;
        float bestDist = float.MaxValue;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind != StructureKind.ShelterCabin || s.IsBlueprint) continue;
            if (_jobs.IsTargetInBackoff(pawn.PawnId, s.Id, _gameTick)) continue;
            if (!_jobs.HasCapacity(JobReservationSlotKind.BedSlot, s.Id, bedCap, pawn.PawnId)) continue;
            float d = Distance(pawn.X, pawn.Y, s.TileX + 0.5f, s.TileY + 0.5f);
            if (d < bestDist) { bestDist = d; bestCabin = s; }
        }

        if (bestCabin is not null && CanReachTargetTile(pawn, bestCabin.TileX, bestCabin.TileY, allowTargetTile: false, bestCabin.Id))
        {
            return bestCabin;
        }

        return FindReachableStructureFallback(pawn, StructureKind.HearthKitchen, StructureKind.StockpileDepot, StructureKind.MedicalTent);
    }

    private Raider2D? FindNearestReachableRaider(Inhabitant2D pawn)
    {
        Raider2D? best = null;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < _raiders.Count; i++)
        {
            Raider2D r = _raiders[i];
            if (r.Health <= 0.0f) continue;
            if (_jobs.IsTargetInBackoff(pawn.PawnId, r.Id, _gameTick)) continue;
            float dx = r.X - pawn.X;
            float dy = r.Y - pawn.Y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD2) { bestD2 = d2; best = r; }
        }

        return best;
    }

    private Inhabitant2D? FindNearbySocialPartner(Inhabitant2D pawn)
    {
        Inhabitant2D? best = null;
        float bestDist = 5.5f;
        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D other = _inhabitants[i];
            if (!other.IsLiving || other.PawnId == pawn.PawnId || other.IsBleedingCritically) continue;
            if (other.Activity is not (InhabitantActivity.Idle or InhabitantActivity.Resting or InhabitantActivity.Eating or InhabitantActivity.Socializing)) continue;
            if (!_jobs.HasCapacity(JobReservationSlotKind.SocialPartner, other.PawnId, 1, pawn.PawnId)) continue;
            float d = Distance(pawn.X, pawn.Y, other.X, other.Y);
            if (d < bestDist) { bestDist = d; best = other; }
        }

        return best;
    }

    private Structure2D? FindNearestBuiltStructure(StructureKind kind, float x, float y)
    {
        Structure2D? best = null;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            if (s.Kind != kind || s.IsBlueprint) continue;
            float dx = (s.TileX + 0.5f) - x;
            float dy = (s.TileY + 0.5f) - y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD2) { bestD2 = d2; best = s; }
        }

        return best;
    }

    private Raider2D? FindNearestRaider(float x, float y)
    {
        Raider2D? best = null;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < _raiders.Count; i++)
        {
            Raider2D r = _raiders[i];
            if (r.Health <= 0.0f) continue;
            float dx = r.X - x;
            float dy = r.Y - y;
            float d2 = (dx * dx) + (dy * dy);
            if (d2 < bestD2) { bestD2 = d2; best = r; }
        }

        return best;
    }

    private static InhabitantActivity MapJobKindToActivity(JobKind kind, bool isDelivering)
    {
        if (isDelivering) return InhabitantActivity.Hauling;
        return kind switch
        {
            JobKind.ExtinguishFire => InhabitantActivity.ExtinguishingFire,
            JobKind.TendWounded => InhabitantActivity.TendingWounded,
            JobKind.DefendRaider or JobKind.GuardWatchtower => InhabitantActivity.Defending,
            JobKind.ShelterFromRaid => InhabitantActivity.Sheltering,
            JobKind.EatMeal => InhabitantActivity.Eating,
            JobKind.RestAndRecover => InhabitantActivity.Resting,
            JobKind.SocialRest => InhabitantActivity.Socializing,
            JobKind.CookMeals => InhabitantActivity.Cooking,
            JobKind.HarvestCrop => InhabitantActivity.HarvestingCrop,
            JobKind.SowOrTendCrop => InhabitantActivity.SowingCrop,
            JobKind.HaulBlueprintMaterials or JobKind.DeliverCarriedCargo => InhabitantActivity.Hauling,
            JobKind.ConstructBlueprint => InhabitantActivity.Building,
            JobKind.ChopWood => InhabitantActivity.ChoppingWood,
            JobKind.MineStone => InhabitantActivity.MiningStone,
            JobKind.ForageBerries => InhabitantActivity.ForagingBerries,
            _ => InhabitantActivity.Idle,
        };
    }
}
