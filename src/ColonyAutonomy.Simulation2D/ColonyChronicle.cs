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
    public InspectionTargetKind FocusKind { get; set; } = InspectionTargetKind.None;
    public int FocusEntityId { get; set; } = -1;
    public float FocusX { get; set; } = 15.0f;
    public float FocusY { get; set; } = 11.0f;
}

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
    float FocusY);

/// <summary>
/// Bounded, deduplicated, rate-limited chronicle of real settlement domain events with map-focus coordinates
/// so players can trace cause-and-effect and tap any entry to pan directly to the relevant entity.
/// </summary>
public sealed class ColonyChronicle
{
    public const int MaxEntries = 48;
    public const long DefaultDedupeCooldownTicks = 150L;
    public const long TicksPerDay = 900L;

    private readonly List<ChronicleEntry> _entries = new(MaxEntries);
    private int _nextId = 1;

    public IReadOnlyList<ChronicleEntry> Entries => _entries;

    public void Clear()
    {
        _entries.Clear();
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
        long cooldownTicks = DefaultDedupeCooldownTicks)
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

        if (_entries.Count >= MaxEntries)
        {
            _entries.RemoveAt(0);
        }

        _entries.Add(new ChronicleEntry
        {
            Id = _nextId++,
            GameTick = gameTick,
            Priority = priority,
            Kind = kind,
            SummaryKey = summaryKey,
            ParamA = paramA,
            ParamB = paramB,
            FocusKind = focusKind,
            FocusEntityId = focusEntityId,
            FocusX = focusX,
            FocusY = focusY,
        });
        return true;
    }

    public List<ChronicleEntry> ExportSnapshot()
    {
        var copy = new List<ChronicleEntry>(_entries.Count);
        for (int i = 0; i < _entries.Count; i++)
        {
            ChronicleEntry e = _entries[i];
            copy.Add(new ChronicleEntry
            {
                Id = e.Id,
                GameTick = e.GameTick,
                Priority = e.Priority,
                Kind = e.Kind,
                SummaryKey = e.SummaryKey,
                ParamA = e.ParamA,
                ParamB = e.ParamB,
                FocusKind = e.FocusKind,
                FocusEntityId = e.FocusEntityId,
                FocusX = e.FocusX,
                FocusY = e.FocusY,
            });
        }

        return copy;
    }

    public void RestoreSnapshot(IReadOnlyList<ChronicleEntry>? saved)
    {
        _entries.Clear();
        _nextId = 1;
        if (saved is null)
        {
            return;
        }

        int start = Math.Max(0, saved.Count - MaxEntries);
        for (int i = start; i < saved.Count; i++)
        {
            ChronicleEntry e = saved[i];
            _entries.Add(new ChronicleEntry
            {
                Id = e.Id,
                GameTick = e.GameTick,
                Priority = e.Priority,
                Kind = e.Kind,
                SummaryKey = e.SummaryKey,
                ParamA = e.ParamA,
                ParamB = e.ParamB,
                FocusKind = e.FocusKind,
                FocusEntityId = e.FocusEntityId,
                FocusX = e.FocusX,
                FocusY = e.FocusY,
            });
            if (e.Id >= _nextId)
            {
                _nextId = e.Id + 1;
            }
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
            >= 8 and < 13 => DayTimePhase.Morning,
            >= 13 and < 18 => DayTimePhase.Afternoon,
            >= 18 and < 21 => DayTimePhase.Dusk,
            _ => DayTimePhase.Night,
        };

        // Subtle atmospheric tint factor (0 = crisp daylight, 0.25 = warm dusk, 0.40 = soft moonlight — always readable!)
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
        return template
            .Replace("{0}", entry.ParamA.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{1}", entry.ParamB.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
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
                case InhabitantActivity.Farming: farm++; break;
                case InhabitantActivity.Cooking: cook++; break;
                case InhabitantActivity.ExtinguishingFire:
                case InhabitantActivity.TendingWounded:
                case InhabitantActivity.Defending:
                case InhabitantActivity.Sheltering: emg++; break;
                case InhabitantActivity.Resting: rest++; break;
                default: idle++; break;
            }
        }

        string goalKey = policy.PrimaryProfile.IsNone
            ? "CA.Profile.CA_G01.Title"
            : $"CA.Profile.{policy.PrimaryProfile.Value.Replace('-', '_')}.Title";
        bool hasManual = world.ManualWorkDirective != WorkDirectiveOverride.Auto;

        // 1. Emergency stop takes top precedence
        if (manualOverride.IsEmergencyStopped)
        {
            return new ColonyCausalSummary(
                goalKey,
                "CA.Causal.Try.Stopped",
                "CA.Causal.Why.EmergencyStop",
                0,
                0,
                "CA.Causal.State.BlockedStop",
                0,
                IsCrisis: false,
                IsBlocked: true,
                HasManualOverride: true,
                bld, gath, farm, cook, emg, rest, idle,
                15.0f, 11.0f);
        }

        // 2. Classic mode (autonomy intentionally disabled)
        if (policy.Mode == AutonomyOperatingMode.Classic)
        {
            return new ColonyCausalSummary(
                goalKey,
                "CA.Causal.Try.ClassicManual",
                "CA.Causal.Why.ClassicOff",
                0,
                0,
                "CA.Causal.State.ManualOnly",
                0,
                IsCrisis: false,
                IsBlocked: false,
                HasManualOverride: hasManual,
                bld, gath, farm, cook, emg, rest, idle,
                15.0f, 11.0f);
        }

        // 3. Active fire crisis
        if (world.Fires.Count > 0)
        {
            FireHazard2D f = world.Fires[0];
            return new ColonyCausalSummary(
                goalKey,
                "CA.Causal.Try.FightFire",
                "CA.Causal.Why.FireActive",
                world.Fires.Count,
                0,
                "CA.Causal.State.CrisisResponding",
                (int)MathF.Round((1.0f - Math.Clamp(f.Intensity, 0f, 1f)) * 100f),
                IsCrisis: true,
                IsBlocked: false,
                HasManualOverride: hasManual,
                bld, gath, farm, cook, emg, rest, idle,
                f.TileX + 0.5f, f.TileY + 0.5f);
        }

        // 4. Active raid or bleeding colonist
        int bleeding = world.CountBleedingColonists();
        if (world.Raiders.Count > 0 || bleeding > 0)
        {
            float fx = world.Raiders.Count > 0 ? world.Raiders[0].X : 17.5f;
            float fy = world.Raiders.Count > 0 ? world.Raiders[0].Y : 11.5f;
            return new ColonyCausalSummary(
                goalKey,
                world.Raiders.Count > 0 ? "CA.Causal.Try.DefendAndHeal" : "CA.Causal.Try.TreatWounded",
                world.Raiders.Count > 0 ? "CA.Causal.Why.RaidActive" : "CA.Causal.Why.Wounded",
                world.Raiders.Count > 0 ? world.Raiders.Count : bleeding,
                bleeding,
                "CA.Causal.State.CrisisResponding",
                0,
                IsCrisis: true,
                IsBlocked: false,
                HasManualOverride: hasManual,
                bld, gath, farm, cook, emg, rest, idle,
                fx, fy);
        }

        // 5. Observer manual work override
        if (hasManual)
        {
            return new ColonyCausalSummary(
                goalKey,
                $"CA.Demo.Directive.{world.ManualWorkDirective}",
                "CA.Causal.Why.ManualDirective",
                0,
                0,
                "CA.Causal.State.OverrideActive",
                0,
                IsCrisis: false,
                IsBlocked: false,
                HasManualOverride: true,
                bld, gath, farm, cook, emg, rest, idle,
                15.0f, 11.0f);
        }

        // 6. Active blueprint construction in progress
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
            int pct = (int)MathF.Round(activeBp.BuildProgress * 100f);
            bool isTower = activeBp.Kind == StructureKind.Watchtower;
            return new ColonyCausalSummary(
                goalKey,
                isTower ? "CA.Causal.Try.BuildDefense" : "CA.Causal.Try.BuildShelter",
                isTower ? "CA.Causal.Why.DefenseGap" : "CA.Causal.Why.BedShortage",
                isTower ? (int)MathF.Round(world.ComputePerimeterDefenseReadiness() * 100f) : beds,
                pop,
                "CA.Causal.State.BuildProgress",
                pct,
                IsCrisis: false,
                IsBlocked: false,
                HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle,
                activeBp.TileX + 0.5f, activeBp.TileY + 0.5f);
        }

        // 7. Blocked by missing materials when shelter or defense is needed
        if ((beds < pop && world.TotalBuildingMaterials < ColonySettlement2D.ShelterCabinMaterialCost) ||
            (policy.PrimaryProfile == ProfileId.MilitaryPower && world.TotalBuildingMaterials < ColonySettlement2D.WatchtowerMaterialCost))
        {
            int needed = beds < pop ? ColonySettlement2D.ShelterCabinMaterialCost : ColonySettlement2D.WatchtowerMaterialCost;
            return new ColonyCausalSummary(
                goalKey,
                "CA.Causal.Try.GatherForBuild",
                "CA.Causal.Why.NeedMaterials",
                world.TotalBuildingMaterials,
                needed,
                "CA.Causal.State.BlockedMaterials",
                Math.Clamp((world.TotalBuildingMaterials * 100) / Math.Max(1, needed), 0, 100),
                IsCrisis: false,
                IsBlocked: true,
                HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle,
                15.5f, 11.5f);
        }

        // 8. Bed shortage waiting for next planner build step
        if (beds < pop)
        {
            return new ColonyCausalSummary(
                goalKey,
                "CA.Causal.Try.BuildShelter",
                "CA.Causal.Why.BedShortage",
                beds,
                pop,
                "CA.Causal.State.PreparingPlan",
                Math.Clamp((beds * 100) / pop, 0, 100),
                IsCrisis: false,
                IsBlocked: false,
                HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle,
                15.5f, 9.0f);
        }

        // 9. Food security & cooking focus
        float totalNutrition = (world.CookedMeals * 0.9f) + world.RawFoodNutrition;
        float daysFood = totalNutrition / (pop * 1.6f);
        if (daysFood < 8.0f || world.ActiveWorkFocus == WorkFocusTarget.Cooking || world.ActiveWorkFocus == WorkFocusTarget.Growing)
        {
            return new ColonyCausalSummary(
                goalKey,
                "CA.Causal.Try.SecureFood",
                "CA.Causal.Why.FoodBuffer",
                world.CookedMeals,
                (int)MathF.Round(daysFood),
                "CA.Causal.State.ActiveWork",
                Math.Clamp((int)MathF.Round((daysFood / 12.0f) * 100f), 0, 100),
                IsCrisis: false,
                IsBlocked: false,
                HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle,
                11.5f, 14.5f);
        }

        // 10. Military goal perimeter strengthening
        if (policy.PrimaryProfile == ProfileId.MilitaryPower && world.ComputePerimeterDefenseReadiness() < 0.85f)
        {
            int defPct = (int)MathF.Round(world.ComputePerimeterDefenseReadiness() * 100f);
            return new ColonyCausalSummary(
                goalKey,
                "CA.Causal.Try.BuildDefense",
                "CA.Causal.Why.DefenseGap",
                defPct,
                85,
                "CA.Causal.State.ActiveWork",
                defPct,
                IsCrisis: false,
                IsBlocked: false,
                HasManualOverride: false,
                bld, gath, farm, cook, emg, rest, idle,
                15.5f, 4.5f);
        }

        // 11. Steady balanced settlement growth
        return new ColonyCausalSummary(
            goalKey,
            "CA.Causal.Try.SteadyGrowth",
            "CA.Causal.Why.StableNeeds",
            world.TotalBuildingMaterials,
            world.CookedMeals,
            "CA.Causal.State.Balanced",
            100,
            IsCrisis: false,
            IsBlocked: false,
            HasManualOverride: false,
            bld, gath, farm, cook, emg, rest, idle,
            15.5f, 11.5f);
    }
}
