using System;

namespace ColonyAutonomy.Simulation2D;

/// <summary>
/// Single authoritative data catalog for CA-S01 simulation timing, terrain movement costs,
/// structure costs/capacities, recipes, crop &amp; resource regrowth rules, pioneer archetypes,
/// trait modifiers, and survival/mortality calibration.
/// </summary>
public static class SimulationCatalog
{
    public const string BalanceCatalogVersion = "CA-S01-A-v1.0";

    // ---- Time Model (1 in-game day = 120 real seconds @ 30 TPS = 3,600 ticks/day) ----
    public const int BaseTicksPerSecond = 30;
    public const int HoursPerDay = 24;
    public const int TicksPerHour = 150;
    public const int TicksPerDay = HoursPerDay * TicksPerHour; // 3,600 ticks
    public const int LegacyV1TicksPerDay = 900;
    public const int LegacyToCurrentTickScale = TicksPerDay / LegacyV1TicksPerDay; // 4

    // ---- World Dimensions ----
    public const int DefaultMapWidth = 48;
    public const int DefaultMapHeight = 40;
    public const int MinValidMapSize = 8;
    public const int MaxValidMapSize = 128;

    // ---- Food & Nutrition Economy (Discrete Integer Portions) ----
    // 6 settlers * 2 prepared meals/day = 12 portions/day demand.
    public const float MealsPerColonistPerDay = 2.0f;
    public const float CookedMealHungerRestore = 0.55f;
    public const float RawFoodHungerRestore = 0.40f;
    public const float RawFoodMoodPenalty = 0.08f;
    public const float RawFoodNutritionEquivalence = 0.75f;
    // Daily hunger drain = 2.0 * 0.55 = 1.10 hunger units/day => 2.0 cooked meals/day.
    public const float HungerDrainPerTick = (MealsPerColonistPerDay * CookedMealHungerRestore) / TicksPerDay;
    public const float NormalEatHungerThreshold = 0.42f;
    public const float EmergencyRawEatHungerThreshold = 0.28f;
    public const float UrgentNeedHungerThreshold = 0.24f;

    // Starting food supply for Starter6: 24 cooked + 12 raw = 36 edible portions (~3.0 days)
    public const int StarterCookedMealsPerColonist = 4;
    public const int StarterRawFoodPerColonist = 2;

    // Food planning hysteresis (in reserve days of usable nutrition)
    public const float FoodUrgencyEnterReserveDays = 2.0f;
    public const float FoodCriticalReserveDays = 1.0f;
    public const float FoodUrgencyExitReserveDays = 3.2f;

    // ---- Hearth Kitchen Recipe (3 raw + 1 in-game hour -> 3 cooked portions) ----
    public const int HearthRecipeRawInputPortions = 3;
    public const int HearthRecipeCookedOutputPortions = 3;
    public const float HearthRecipeWorkHours = 1.0f;
    public const int HearthRecipeBaseWorkTicks = (int)(HearthRecipeWorkHours * TicksPerHour); // 150 ticks
    public const int HearthWorkstationSlots = 1;

    // ---- Renewable Harvest Cycle (8 fertile plots * 6 portions / 3 days = 16 portions/day max) ----
    public const int StarterCropPlotsFor6 = 8;
    public const float CropGrowthDaysFertile = 3.0f;
    public const float CropGrowthRatePerTickFertile = 1.0f / (CropGrowthDaysFertile * TicksPerDay);
    public const float CropNonFertileGrowthMultiplier = 0.65f;
    public const int CropHarvestRawPortions = 6;
    public const float CropSowWorkHours = 0.22f;
    public const float CropHarvestWorkHours = 0.32f;
    public const float CropTendWorkHours = 0.20f;
    public const float CropTendGrowthBonus = 0.08f;

    // ---- Resource Nodes & Regrowth Rules ----
    public const int TimberTreeMaxYield = 36;
    public const int TimberChopBatchSize = 12;
    public const float TimberChopWorkHours = 0.55f;
    public const int TimberRegrowthDelayTicks = 6 * TicksPerDay; // Renewable via slow 6-day regrowth

    public const int StoneBoulderMaxYield = 44;
    public const int StoneMineBatchSize = 11;
    public const float StoneMineWorkHours = 0.65f;
    // Stone deposits are strictly FINITE (never silently regrow!)

    public const int WildBerryBushMaxYield = 18;
    public const int WildBerryForageBatchSize = 6;
    public const float WildBerryForageWorkHours = 0.35f;
    public const int WildBerryRegrowthDelayTicks = 4 * TicksPerDay; // Explicit 4-day regrowth delay

    // ---- Rest, Energy, Social & Health / Mortality ----
    // ~16 productive hours awake -> ~8 hours rest (faster in real cabin bed!)
    public const float EnergyDrainPerTickWorking = 0.72f / TicksPerDay;
    public const float EnergyDrainPerTickIdle = 0.38f / TicksPerDay;
    public const float EnergyRestTrigger = 0.24f;
    public const float EnergyCriticalTrigger = 0.14f;
    public const float EnergyRestComplete = 0.90f;
    public const float EnergyRecoveryPerTickInBed = 1.0f / (6.5f * TicksPerHour);
    public const float EnergyRecoveryPerTickCampGround = 1.0f / (9.5f * TicksPerHour);

    public const float SocialDrainPerTickBase = 0.45f / TicksPerDay;
    public const float SocialChatTrigger = 0.62f;
    public const int SocialChatDurationTicks = 60; // 0.4 in-game hour
    public const float SocialChatNeedRestore = 0.34f;
    public const float SocialChatMoodRestore = 0.08f;

    // Starvation & Bleeding Mortality (NO artificial 0.15f immortality floor!)
    public const int StarvationDamageGraceTicks = TicksPerDay; // 1 full day without food -> capacity/mood drop first
    public const float StarvationHealthLossPerTick = 1.0f / (2.5f * TicksPerDay); // Fatal after ~3.5 days total without food
    public const float CriticalBleedingHealthLossPerTick = 0.00038f; // Fatal in ~17.5 in-game hours if untended
    public const float NaturalHealingPerTickAwake = 1.0f / (4.0f * TicksPerDay);
    public const float NaturalHealingPerTickInBed = 1.0f / (1.6f * TicksPerDay);
    public const float MedicalTendWorkHours = 0.35f;
    public const float MedicalTendHealWithMedicine = 0.32f;
    public const float MedicalTendHealFieldBandage = 0.16f;

    // ---- Movement & Job Scoring ----
    public const float BaseWalkSpeedTilesPerTick = 0.095f;
    public const float UrgentWalkSpeedTilesPerTick = 0.125f;
    public const int UnreachableTargetBackoffTicks = 180;
    public const int MaxJobCandidatesPerEval = 24;
    public const int MaxNewRoutineAStarSolvesPerTick = 6;

    // Normalized multi-factor candidate scoring weights (sum = 1.00)
    public const float WeightUrgency = 0.35f;
    public const float WeightSkillFit = 0.25f;
    public const float WeightPreference = 0.15f;
    public const float WeightProximity = 0.15f;
    public const float WeightContinuity = 0.10f;

    public readonly record struct StructureSpec(
        StructureKind Kind,
        int WoodCost,
        int StoneCost,
        float BuildWorkHours,
        int BedCapacity,
        int WorkerSlots,
        bool BlocksTraversal,
        bool HasDoorInteraction)
    {
        public int TotalMaterialCost => WoodCost + StoneCost;
        public int BuildWorkTicks => Math.Max(30, (int)MathF.Round(BuildWorkHours * TicksPerHour));
    }

    public readonly record struct PioneerArchetypeSpec(
        string NameEn,
        string NameRu,
        bool IsFemale,
        string RoleTitleKey,
        int RoleColorIndex,
        int GatheringSkill,
        int FarmingSkill,
        int CookingSkill,
        int ConstructionSkill,
        int MedicalSkill,
        int DefenseSkill,
        PioneerTrait TraitPrimary,
        PioneerTrait TraitSecondary);

    public static StructureSpec GetStructureSpec(StructureKind kind) => kind switch
    {
        StructureKind.StockpileDepot => new(kind, WoodCost: 25, StoneCost: 10, BuildWorkHours: 2.0f, BedCapacity: 0, WorkerSlots: 4, BlocksTraversal: true, HasDoorInteraction: true),
        StructureKind.HearthKitchen => new(kind, WoodCost: 25, StoneCost: 20, BuildWorkHours: 2.5f, BedCapacity: 0, WorkerSlots: HearthWorkstationSlots, BlocksTraversal: true, HasDoorInteraction: true),
        StructureKind.CropPlot => new(kind, WoodCost: 0, StoneCost: 0, BuildWorkHours: 0.25f, BedCapacity: 0, WorkerSlots: 1, BlocksTraversal: false, HasDoorInteraction: false),
        StructureKind.ShelterCabin => new(kind, WoodCost: 30, StoneCost: 10, BuildWorkHours: 2.6f, BedCapacity: 2, WorkerSlots: 2, BlocksTraversal: true, HasDoorInteraction: true),
        StructureKind.MedicalTent => new(kind, WoodCost: 25, StoneCost: 5, BuildWorkHours: 2.0f, BedCapacity: 2, WorkerSlots: 2, BlocksTraversal: true, HasDoorInteraction: true),
        StructureKind.Watchtower => new(kind, WoodCost: 25, StoneCost: 20, BuildWorkHours: 2.8f, BedCapacity: 0, WorkerSlots: 2, BlocksTraversal: true, HasDoorInteraction: true),
        _ => new(kind, WoodCost: 30, StoneCost: 10, BuildWorkHours: 2.5f, BedCapacity: 0, WorkerSlots: 1, BlocksTraversal: true, HasDoorInteraction: true),
    };

    public static bool IsTerrainWalkable(TerrainKind terrain) =>
        terrain is not (TerrainKind.WaterCreek or TerrainKind.CliffWall);

    public static float GetTerrainMoveCost(TerrainKind terrain) => terrain switch
    {
        TerrainKind.WornPath => 0.80f,
        TerrainKind.WorkedEarth => 0.90f,
        TerrainKind.Meadow => 1.00f,
        TerrainKind.FertileSoil => 1.08f,
        TerrainKind.TimberGlade => 1.18f,
        TerrainKind.StoneRidge => 1.32f,
        TerrainKind.ShallowFord => 1.48f,
        TerrainKind.WaterCreek => float.PositiveInfinity,
        TerrainKind.CliffWall => float.PositiveInfinity,
        _ => 1.00f,
    };

    // Six distinct initial pioneer combinations (4+ distinct work role types + generalist)
    public static readonly PioneerArchetypeSpec[] StarterSixArchetypes =
    [
        new("Elena", "Елена", true, "CA.Role.Healer", 0, GatheringSkill: 6, FarmingSkill: 4, CookingSkill: 4, ConstructionSkill: 3, MedicalSkill: 8, DefenseSkill: 3, PioneerTrait.Cautious, PioneerTrait.Sociable),
        new("Tarek", "Тарек", false, "CA.Role.Cook", 1, GatheringSkill: 4, FarmingSkill: 5, CookingSkill: 8, ConstructionSkill: 3, MedicalSkill: 5, DefenseSkill: 3, PioneerTrait.Methodical, PioneerTrait.Sociable),
        new("Bram", "Брам", false, "CA.Role.Builder", 2, GatheringSkill: 6, FarmingSkill: 3, CookingSkill: 2, ConstructionSkill: 8, MedicalSkill: 2, DefenseSkill: 5, PioneerTrait.Diligent, PioneerTrait.Solitary),
        new("Nora", "Нора", true, "CA.Role.Farmer", 3, GatheringSkill: 6, FarmingSkill: 8, CookingSkill: 5, ConstructionSkill: 3, MedicalSkill: 3, DefenseSkill: 3, PioneerTrait.Diligent, PioneerTrait.Adaptable),
        new("Soren", "Сорен", false, "CA.Role.Scout", 4, GatheringSkill: 7, FarmingSkill: 3, CookingSkill: 2, ConstructionSkill: 5, MedicalSkill: 3, DefenseSkill: 8, PioneerTrait.Cautious, PioneerTrait.Solitary),
        new("Mila", "Мила", true, "CA.Role.Generalist", 5, GatheringSkill: 6, FarmingSkill: 6, CookingSkill: 6, ConstructionSkill: 6, MedicalSkill: 5, DefenseSkill: 5, PioneerTrait.Adaptable, PioneerTrait.Methodical),
    ];

    public static readonly (string En, string Ru, bool IsFemale)[] ExtendedPioneerNames =
    [
        ("Anya", "Аня", true),
        ("Kael", "Каэль", false),
        ("Vera", "Вера", true),
        ("Orin", "Орин", false),
        ("Lina", "Лина", true),
        ("Dax", "Дакс", false),
        ("Iris", "Ирис", true),
        ("Marek", "Марек", false),
        ("Tessa", "Тесса", true),
        ("Lukas", "Лукас", false),
    ];

    public static float ComputeSkillSpeedMultiplier(int skillLevel)
    {
        int clamped = Math.Clamp(skillLevel, 1, 10);
        // Skill 1 => 0.72x, Skill 5 => 1.00x, Skill 8 => 1.24x, Skill 10 => 1.40x
        return 0.64f + (clamped * 0.076f);
    }

    public static float NormalizeSkill(int skillLevel) => Math.Clamp(skillLevel, 1, 10) / 10.0f;
}
