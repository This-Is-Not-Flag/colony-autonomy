using System;
using System.Collections.Generic;
using System.Globalization;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;

namespace ColonyAutonomy.Simulation2D;

public enum ChroniclePriority : byte
{
    Info = 0,
    Action = 1,
    Milestone = 2,
    Critical = 3,
}

public enum ChronicleEventKind : byte
{
    ColonyFounded = 0,
    BlueprintPlaced = 1,
    StructureCompleted = 2,
    CropPlotExpanded = 3,
    FoodShortage = 4,
    FoodRecovered = 5,
    MaterialShortageBlocked = 6,
    FireOutbreak = 7,
    FireExtinguished = 8,
    RaidStarted = 9,
    RaidRepelled = 10,
    ColonistInjured = 11,
    ColonistTended = 12,
    StrategicGoalChanged = 13,
    ModeChanged = 14,
    ObserverIntervention = 15,
    ColonySaved = 16,
    ColonyLoaded = 17,
    ColonistDied = 18,
    StarvationAlert = 19,
    BlueprintCancelled = 20,
    SaveMigrated = 21,
    SocialBondMoment = 22,
}

public enum DayTimePhase : byte
{
    Dawn = 0,
    Morning = 1,
    Afternoon = 2,
    Dusk = 3,
    Night = 4,
}

public sealed class ChronicleEntry
{
    public int Id { get; set; }
    public long GameTick { get; set; }
    public ChroniclePriority Priority { get; set; }
    public ChronicleEventKind Kind { get; set; }
    public string SummaryKey { get; set; } = string.Empty;
    public int ParamA { get; set; }
    public int ParamB { get; set; }
    public string SubjectNameEn { get; set; } = string.Empty;
    public string SubjectNameRu { get; set; } = string.Empty;
    public InspectionTargetKind FocusKind { get; set; } = InspectionTargetKind.None;
    public int FocusEntityId { get; set; } = -1;
    public float FocusX { get; set; } = 15.0f;
    public float FocusY { get; set; } = 11.0f;

    public ChronicleEntry Clone() => new()
    {
        Id = Id,
        GameTick = GameTick,
        Priority = Priority,
        Kind = Kind,
        SummaryKey = SummaryKey,
        ParamA = ParamA,
        ParamB = ParamB,
        SubjectNameEn = SubjectNameEn,
        SubjectNameRu = SubjectNameRu,
        FocusKind = FocusKind,
        FocusEntityId = FocusEntityId,
        FocusX = FocusX,
        FocusY = FocusY,
    };
}

public readonly record struct ChronicleFocusResolution(
    float FocusX,
    float FocusY,
    InspectionTargetKind TargetKind,
    int TargetEntityId,
    bool EntityExists,
    bool FallbackToLastKnownLocation);

public readonly record struct ColonyCausalSummary(
    string ActiveGoalTitleKey,
    string TryingToDoKey,
    string WhyNowKey,
    int WhyParamA,
    int WhyParamB,
    string StatusOrBlockerKey,
    int ProgressPercent,
    bool IsCrisis,
    bool IsBlocked,
    bool HasManualOverride,
    int WorkersBuilding,
    int WorkersGathering,
    int WorkersFarming,
    int WorkersCooking,
    int WorkersEmergency,
    int WorkersResting,
    int WorkersIdle,
    float FocusX,
    float FocusY,
    float FoodReserveDays = 0.0f);

/// <summary>
/// Bounded, deduplicated, rate-limited chronicle of real settlement domain events paired with a durable
/// milestone archive (never lost when the 48-entry recent panel wraps) and safe map-focus resolution.
/// </summary>
public sealed class ColonyChronicle
{
    public const int MaxEntries = 48;
    public const int MaxDurableMilestones = 128;
    public const long DefaultDedupeCooldownTicks = 300L;
    public const long TicksPerDay = SimulationCatalog.TicksPerDay; // 3,600 ticks/day (120 real seconds @ 30 TPS)
    public const long LegacyV1TicksPerDay = SimulationCatalog.LegacyV1TicksPerDay;

    private readonly List<ChronicleEntry> _entries = new(MaxEntries);
    private readonly List<ChronicleEntry> _durableMilestones = new(32);
    private int _nextId = 1;

    public IReadOnlyList<ChronicleEntry> Entries => _entries;
    public IReadOnlyList<ChronicleEntry> DurableMilestones => _durableMilestones;

    public void Clear()
    {
        _entries.Clear();
        _durableMilestones.Clear();
        _nextId = 1;
    }

    public bool Record(
        long gameTick,
        ChroniclePriority priority,
        ChronicleEventKind kind,
        string summaryKey,
        int paramA = 0,
        int paramB = 0,
        InspectionTargetKind focusKind = InspectionTargetKind.None,
        int focusEntityId = -1,
        float focusX = 15.0f,
        float focusY = 11.0f,
        long cooldownTicks = DefaultDedupeCooldownTicks,
        string subjectNameEn = "",
        string subjectNameRu = "")
    {
        // Deduplicate & rate-limit identical recent events so the chronicle stays readable and never spams
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            ChronicleEntry prev = _entries[i];
            if ((gameTick - prev.GameTick) > cooldownTicks)
            {
                break;
            }

            if (prev.Kind == kind &&
                string.Equals(prev.SummaryKey, summaryKey, StringComparison.Ordinal) &&
                (prev.FocusEntityId == focusEntityId || priority < ChroniclePriority.Critical))
            {
                return false;
            }
        }

        var entry = new ChronicleEntry
        {
            Id = _nextId++,
            GameTick = gameTick,
            Priority = priority,
            Kind = kind,
            SummaryKey = summaryKey,
            ParamA = paramA,
            ParamB = paramB,
            SubjectNameEn = subjectNameEn,
            SubjectNameRu = subjectNameRu,
            FocusKind = focusKind,
            FocusEntityId = focusEntityId,
            FocusX = focusX,
            FocusY = focusY,
        };

        if (_entries.Count >= MaxEntries)
        {
            _entries.RemoveAt(0);
        }

        _entries.Add(entry);

        if (IsDurableMilestone(priority, kind))
        {
            if (_durableMilestones.Count >= MaxDurableMilestones)
            {
                // Preserve ColonyFounded at index 0; evict oldest subsequent milestone only above 128 major milestones
                _durableMilestones.RemoveAt(_durableMilestones.Count > 1 && _durableMilestones[0].Kind == ChronicleEventKind.ColonyFounded ? 1 : 0);
            }

            _durableMilestones.Add(entry.Clone());
        }

        return true;
    }

    public static bool IsDurableMilestone(ChroniclePriority priority, ChronicleEventKind kind) =>
        priority == ChroniclePriority.Milestone ||
        kind is ChronicleEventKind.ColonyFounded or
            ChronicleEventKind.StructureCompleted or
            ChronicleEventKind.ColonistDied or
            ChronicleEventKind.FoodShortage or
            ChronicleEventKind.FoodRecovered or
            ChronicleEventKind.FireExtinguished or
            ChronicleEventKind.RaidRepelled or
            ChronicleEventKind.StrategicGoalChanged or
            ChronicleEventKind.SaveMigrated;

    public List<ChronicleEntry> ExportSnapshot()
    {
        var copy = new List<ChronicleEntry>(_entries.Count);
        for (int i = 0; i < _entries.Count; i++)
        {
            copy.Add(_entries[i].Clone());
        }

        return copy;
    }

    public List<ChronicleEntry> ExportDurableMilestones()
    {
        var copy = new List<ChronicleEntry>(_durableMilestones.Count);
        for (int i = 0; i < _durableMilestones.Count; i++)
        {
            copy.Add(_durableMilestones[i].Clone());
        }

        return copy;
    }

    public void RestoreSnapshot(
        IReadOnlyList<ChronicleEntry>? savedRecent,
        IReadOnlyList<ChronicleEntry>? savedMilestones = null,
        long tickScaleFactor = 1L)
    {
        _entries.Clear();
        _durableMilestones.Clear();
        _nextId = 1;
        long scale = Math.Max(1L, tickScaleFactor);

        if (savedRecent is not null)
        {
            int start = Math.Max(0, savedRecent.Count - MaxEntries);
            for (int i = start; i < savedRecent.Count; i++)
            {
                if (savedRecent[i] is null) continue;
                ChronicleEntry copy = savedRecent[i].Clone();
                copy.GameTick = checked(Math.Max(0L, copy.GameTick) * scale);
                _entries.Add(copy);
                if (copy.Id >= _nextId) _nextId = copy.Id + 1;
            }
        }

        if (savedMilestones is not null)
        {
            int start = Math.Max(0, savedMilestones.Count - MaxDurableMilestones);
            for (int i = start; i < savedMilestones.Count; i++)
            {
                if (savedMilestones[i] is null) continue;
                ChronicleEntry copy = savedMilestones[i].Clone();
                copy.GameTick = checked(Math.Max(0L, copy.GameTick) * scale);
                _durableMilestones.Add(copy);
                if (copy.Id >= _nextId) _nextId = copy.Id + 1;
            }
        }
        else
        {
            // Backfill durable milestones cleanly when migrating legacy v1 saves
            for (int i = 0; i < _entries.Count; i++)
            {
                if (IsDurableMilestone(_entries[i].Priority, _entries[i].Kind))
                {
                    _durableMilestones.Add(_entries[i].Clone());
                }
            }
        }
    }

    /// <summary>
    /// Resolves a Chronicle entry's map focus safely, tracking moving entities while alive and
    /// falling back gracefully to last known coordinates when an entity has died or disappeared.
    /// </summary>
    public static ChronicleFocusResolution ResolveFocusTarget(ChronicleEntry entry, ColonySettlement2D world)
    {
        float clampX = Math.Clamp(entry.FocusX, 1.5f, world.MapWidth - 1.5f);
        float clampY = Math.Clamp(entry.FocusY, 1.5f, world.MapHeight - 1.5f);

        switch (entry.FocusKind)
        {
            case InspectionTargetKind.Inhabitant:
            {
                Inhabitant2D? p = world.FindInhabitantById(entry.FocusEntityId);
                if (p is not null && p.IsLiving)
                {
                    return new ChronicleFocusResolution(p.X, p.Y, InspectionTargetKind.Inhabitant, p.PawnId, EntityExists: true, FallbackToLastKnownLocation: false);
                }

                if (p is not null)
                {
                    return new ChronicleFocusResolution(p.X, p.Y, InspectionTargetKind.None, -1, EntityExists: false, FallbackToLastKnownLocation: true);
                }

                return new ChronicleFocusResolution(clampX, clampY, InspectionTargetKind.None, -1, EntityExists: false, FallbackToLastKnownLocation: true);
            }

            case InspectionTargetKind.Structure:
            {
                Structure2D? s = world.FindStructureById(entry.FocusEntityId);
                if (s is not null)
                {
                    return new ChronicleFocusResolution(s.TileX + 0.5f, s.TileY + 0.5f, InspectionTargetKind.Structure, s.Id, EntityExists: true, FallbackToLastKnownLocation: false);
                }

                return new ChronicleFocusResolution(clampX, clampY, InspectionTargetKind.None, -1, EntityExists: false, FallbackToLastKnownLocation: true);
            }

            case InspectionTargetKind.ResourceNode:
            {
                ResourceNode2D? n = world.FindResourceNodeById(entry.FocusEntityId);
                if (n is not null)
                {
                    return new ChronicleFocusResolution(n.TileX + 0.5f, n.TileY + 0.5f, InspectionTargetKind.ResourceNode, n.Id, EntityExists: true, FallbackToLastKnownLocation: false);
                }

                return new ChronicleFocusResolution(clampX, clampY, InspectionTargetKind.None, -1, EntityExists: false, FallbackToLastKnownLocation: true);
            }

            case InspectionTargetKind.FireHazard:
            {
                FireHazard2D? f = world.FindFireById(entry.FocusEntityId);
                if (f is not null)
                {
                    return new ChronicleFocusResolution(f.TileX + 0.5f, f.TileY + 0.5f, InspectionTargetKind.FireHazard, f.Id, EntityExists: true, FallbackToLastKnownLocation: false);
                }

                return new ChronicleFocusResolution(clampX, clampY, InspectionTargetKind.None, -1, EntityExists: false, FallbackToLastKnownLocation: true);
            }

            case InspectionTargetKind.Raider:
            {
                Raider2D? r = world.FindRaiderById(entry.FocusEntityId);
                if (r is not null)
                {
                    return new ChronicleFocusResolution(r.X, r.Y, InspectionTargetKind.Raider, r.Id, EntityExists: true, FallbackToLastKnownLocation: false);
                }

                return new ChronicleFocusResolution(clampX, clampY, InspectionTargetKind.None, -1, EntityExists: false, FallbackToLastKnownLocation: true);
            }

            default:
                return new ChronicleFocusResolution(clampX, clampY, InspectionTargetKind.None, -1, EntityExists: false, FallbackToLastKnownLocation: false);
        }
    }

    public static (int DayNumber, int HourOfDay, DayTimePhase Phase, float WarmTwilightAmount) ComputeCalendar(long gameTick)
    {
        long safeTick = Math.Max(0L, gameTick);
        int day = (int)(safeTick / TicksPerDay) + 1;
        float dayFrac = (safeTick % TicksPerDay) / (float)TicksPerDay;
        // Start Day 1 at 08:00 morning light so initial visual presentation is warm and crisp
        float hourFloat = ((dayFrac * 24.0f) + 8.0f) % 24.0f;
        int hour = (int)hourFloat;

        DayTimePhase phase = hour switch
        {
            >= 5 and < 8 => DayTimePhase.Dawn,
            >= 8 and < 12 => DayTimePhase.Morning,
            >= 12 and < 18 => DayTimePhase.Afternoon,
            >= 18 and < 21 => DayTimePhase.Dusk,
            _ => DayTimePhase.Night,
        };

        float twilight = phase switch
        {
            DayTimePhase.Morning or DayTimePhase.Afternoon => 0.0f,
            DayTimePhase.Dawn => 0.14f,
            DayTimePhase.Dusk => 0.22f,
            _ => 0.34f,
        };

        return (day, hour, phase, twilight);
    }

    public static string FormatTimestamp(long gameTick, StandaloneLocalizationProvider loc)
    {
        (int day, int hour, _, _) = ComputeCalendar(gameTick);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{loc.T("CA.Demo.Hud.Day")} {day} · {hour:00}:00");
    }

    public static string FormatEntryText(ChronicleEntry entry, StandaloneLocalizationProvider loc)
    {
        string template = loc.T(entry.SummaryKey);
        string subject = loc.IsRussian && !string.IsNullOrEmpty(entry.SubjectNameRu)
            ? entry.SubjectNameRu
            : entry.SubjectNameEn;
        return template
            .Replace("{0}", entry.ParamA.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{1}", entry.ParamB.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{name}", subject, StringComparison.Ordinal);
    }

    public static ColonyCausalSummary BuildCausalSummary(
        ColonySettlement2D world,
        in ColonyPolicyConfig policy,
        in ManualOverrideState manualOverride)
    {
        int bld = 0, gath = 0, farm = 0, cook = 0, emg = 0, rest = 0, idle = 0;
        IReadOnlyList<Inhabitant2D> pawns = world.Inhabitants;
        for (int i = 0; i < pawns.Count; i++)
        {
            Inhabitant2D p = pawns[i];
            if (!p.IsLiving) continue;
            switch (p.Activity)
            {
                case InhabitantActivity.Building: bld++; break;
                case InhabitantActivity.ChoppingWood:
                case InhabitantActivity.MiningStone:
                case InhabitantActivity.ForagingBerries:
                case InhabitantActivity.Hauling: gath++; break;
                case InhabitantActivity.Farming:
                case InhabitantActivity.SowingCrop:
                case InhabitantActivity.HarvestingCrop: farm++; break;
                case InhabitantActivity.Cooking: cook++; break;
                case InhabitantActivity.ExtinguishingFire:
                case InhabitantActivity.TendingWounded:
                case InhabitantActivity.Defending:
                case InhabitantActivity.Sheltering: emg++; break;
                case InhabitantActivity.Resting:
                case InhabitantActivity.Eating:
                case InhabitantActivity.Socializing: rest++; break;
                default: idle++; break;
            }
        }

        string goalKey = policy.PrimaryProfile.IsNone
            ? "CA.Profile.CA_G01.Title"
            : $"CA.Profile.{policy.PrimaryProfile.Value.Replace('-', '_')}.Title";
        bool hasManual = world.ManualWorkDirective != WorkDirectiveOverride.Auto;
        float reserveDays = world.ComputeUsableFoodReserveDays();
        float hubX = world.SettlementCenterX;
        float hubY = world.SettlementCenterY;

        if (manualOverride.IsEmergencyStopped)
        {
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.Stopped", "CA.Causal.Why.EmergencyStop", 0, 0,
                "CA.Causal.State.BlockedStop", 0, IsCrisis: false, IsBlocked: true, HasManualOverride: true,
                bld, gath, farm, cook, emg, rest, idle, hubX, hubY, reserveDays);
        }

        if (policy.Mode == AutonomyOperatingMode.Classic)
        {
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.ClassicManual", "CA.Causal.Why.ClassicOff", 0, 0,
                "CA.Causal.State.ManualOnly", 0, IsCrisis: false, IsBlocked: false, HasManualOverride: hasManual,
                bld, gath, farm, cook, emg, rest, idle, hubX, hubY, reserveDays);
        }

        if (world.Fires.Count > 0)
        {
            FireHazard2D f = world.Fires[0];
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.FightFire", "CA.Causal.Why.FireActive", world.Fires.Count, 0,
                "CA.Causal.State.CrisisResponding", (int)MathF.Round((1.0f - Math.Clamp(f.Intensity, 0f, 1f)) * 100f),
                IsCrisis: true, IsBlocked: false, HasManualOverride: hasManual,
                bld, gath, farm, cook, emg, rest, idle, f.TileX + 0.5f, f.TileY + 0.5f, reserveDays);
        }

        int bleeding = world.CountBleedingColonists();
        if (world.Raiders.Count > 0 || bleeding > 0)
        {
            float fx = world.Raiders.Count > 0 ? world.Raiders[0].X : hubX;
            float fy = world.Raiders.Count > 0 ? world.Raiders[0].Y : hubY;
            return new ColonyCausalSummary(
                goalKey,
                world.Raiders.Count > 0 ? "CA.Causal.Try.DefendAndHeal" : "CA.Causal.Try.TreatWounded",
                world.Raiders.Count > 0 ? "CA.Causal.Why.RaidActive" : "CA.Causal.Why.Wounded",
                world.Raiders.Count > 0 ? world.Raiders.Count : bleeding,
                bleeding,
                "CA.Causal.State.CrisisResponding", 0,
                IsCrisis: true, IsBlocked: false, HasManualOverride: hasManual,
                bld, gath, farm, cook, emg, rest, idle, fx, fy, reserveDays);
        }

        if (world.LivingColonistCount == 0)
        {
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.ColonyLost", "CA.Causal.Why.NoSurvivors", 0, 0,
                "CA.Causal.State.Defeated", 0, IsCrisis: true, IsBlocked: true, HasManualOverride: hasManual,
                bld, gath, farm, cook, emg, rest, idle, hubX, hubY, reserveDays);
        }

        if (hasManual)
        {
            return new ColonyCausalSummary(
                goalKey, $"CA.Demo.Directive.{world.ManualWorkDirective}", "CA.Causal.Why.ManualDirective", 0, 0,
                "CA.Causal.State.OverrideActive", 0, IsCrisis: false, IsBlocked: false, HasManualOverride: true,
                bld, gath, farm, cook, emg, rest, idle, hubX, hubY, reserveDays);
        }

        // Urgent food shortage takes top non-combat attention when below critical threshold (<= 1.0 day)
        if (reserveDays <= SimulationCatalog.FoodCriticalReserveDays)
        {
            Structure2D? hearth = world.FindPrimaryStructureOrNull(StructureKind.HearthKitchen) ?? (world.Structures.Count > 0 ? world.Structures[0] : null);
            float fx = hearth is not null ? hearth.TileX + 0.5f : hubX;
            float fy = hearth is not null ? hearth.TileY + 0.5f : hubY;
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.SecureFood", "CA.Causal.Why.FoodCritical",
                world.CookedMeals, world.RawFoodPortions,
                "CA.Causal.State.CrisisResponding",
                Math.Clamp((int)MathF.Round((reserveDays / SimulationCatalog.FoodUrgencyExitReserveDays) * 100f), 0, 100),
                IsCrisis: true, IsBlocked: world.CookedMeals == 0 && world.RawFoodPortions == 0, HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle, fx, fy, reserveDays);
        }

        // Active blueprint construction in progress
        Structure2D? activeBp = null;
        for (int i = 0; i < world.Structures.Count; i++)
        {
            if (world.Structures[i].IsBlueprint)
            {
                activeBp = world.Structures[i];
                break;
            }
        }

        int beds = world.CountEnclosedBeds();
        int pop = Math.Max(1, world.LivingColonistCount);
        if (activeBp is not null)
        {
            int matTotal = Math.Max(1, activeBp.RequiredWood + activeBp.RequiredStone);
            int matDelivered = activeBp.DeliveredWood + activeBp.DeliveredStone;
            int pct = activeBp.HasAllMaterialsDelivered
                ? (int)MathF.Round(activeBp.BuildProgress * 100f)
                : (int)MathF.Round(((float)matDelivered / matTotal) * 40f);
            bool isTower = activeBp.Kind == StructureKind.Watchtower;
            bool isHearth = activeBp.Kind == StructureKind.HearthKitchen;
            return new ColonyCausalSummary(
                goalKey,
                isTower ? "CA.Causal.Try.BuildDefense" : (isHearth ? "CA.Causal.Try.BuildHearth" : "CA.Causal.Try.BuildShelter"),
                isTower ? "CA.Causal.Why.DefenseGap" : (isHearth ? "CA.Causal.Why.CookCapacity" : "CA.Causal.Why.BedShortage"),
                isTower ? (int)MathF.Round(world.ComputePerimeterDefenseReadiness() * 100f) : beds,
                pop,
                activeBp.HasAllMaterialsDelivered ? "CA.Causal.State.BuildProgress" : "CA.Causal.State.HaulingMaterials",
                pct,
                IsCrisis: false, IsBlocked: false, HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle,
                activeBp.TileX + 0.5f, activeBp.TileY + 0.5f, reserveDays);
        }

        // Blocked by missing materials when shelter or defense is needed
        var cabinSpec = SimulationCatalog.GetStructureSpec(StructureKind.ShelterCabin);
        var towerSpec = SimulationCatalog.GetStructureSpec(StructureKind.Watchtower);
        bool needBeds = beds < pop;
        bool needCabinMats = needBeds && (world.WoodStockpile < cabinSpec.WoodCost || world.StoneStockpile < cabinSpec.StoneCost);
        bool needTowerMats = policy.PrimaryProfile == ProfileId.MilitaryPower &&
                             world.ComputePerimeterDefenseReadiness() < 0.85f &&
                             (world.WoodStockpile < towerSpec.WoodCost || world.StoneStockpile < towerSpec.StoneCost);
        if (needCabinMats || needTowerMats)
        {
            int needed = needCabinMats ? cabinSpec.TotalMaterialCost : towerSpec.TotalMaterialCost;
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.GatherForBuild", "CA.Causal.Why.NeedMaterials",
                world.TotalBuildingMaterials, needed,
                "CA.Causal.State.BlockedMaterials",
                Math.Clamp((world.TotalBuildingMaterials * 100) / Math.Max(1, needed), 0, 100),
                IsCrisis: false, IsBlocked: true, HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle, hubX, hubY, reserveDays);
        }

        if (needBeds)
        {
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.BuildShelter", "CA.Causal.Why.BedShortage",
                beds, pop,
                policy.Mode == AutonomyOperatingMode.Assisted ? "CA.Causal.State.AssistedAdvisory" : "CA.Causal.State.PreparingPlan",
                Math.Clamp((beds * 100) / pop, 0, 100),
                IsCrisis: false, IsBlocked: false, HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle, hubX, hubY - 2.0f, reserveDays);
        }

        if (world.FoodUrgencyActive || reserveDays < SimulationCatalog.FoodUrgencyExitReserveDays)
        {
            Structure2D? hearth = world.FindPrimaryStructureOrNull(StructureKind.HearthKitchen) ?? (world.Structures.Count > 0 ? world.Structures[0] : null);
            float fx = hearth is not null ? hearth.TileX + 0.5f : hubX;
            float fy = hearth is not null ? hearth.TileY + 0.5f : hubY;
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.SecureFood", "CA.Causal.Why.FoodBuffer",
                world.CookedMeals, (int)MathF.Round(reserveDays),
                "CA.Causal.State.ActiveWork",
                Math.Clamp((int)MathF.Round((reserveDays / 5.0f) * 100f), 0, 100),
                IsCrisis: false, IsBlocked: false, HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle, fx, fy, reserveDays);
        }

        if (policy.PrimaryProfile == ProfileId.MilitaryPower && world.ComputePerimeterDefenseReadiness() < 0.85f)
        {
            int defPct = (int)MathF.Round(world.ComputePerimeterDefenseReadiness() * 100f);
            return new ColonyCausalSummary(
                goalKey, "CA.Causal.Try.BuildDefense", "CA.Causal.Why.DefenseGap",
                defPct, 85,
                "CA.Causal.State.ActiveWork", defPct,
                IsCrisis: false, IsBlocked: false, HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle, hubX, Math.Max(3.0f, hubY - 7.0f), reserveDays);
        }

        return new ColonyCausalSummary(
            goalKey, "CA.Causal.Try.SteadyGrowth", "CA.Causal.Why.StableNeeds",
            world.TotalBuildingMaterials, world.CookedMeals,
            "CA.Causal.State.Balanced", 100,
            IsCrisis: false, IsBlocked: false, HasManualOverride: false,
            bld, gath, farm, cook, emg, rest, idle, hubX, hubY, reserveDays);
    }
}
