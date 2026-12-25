using System;
using System.Collections.Generic;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Primitives;

namespace ColonyAutonomy.Simulation2D;

public enum TerrainKind : byte
{
    Meadow = 0,
    FertileSoil = 1,
    WaterCreek = 2,
    StoneRidge = 3,
    TimberGlade = 4,
    WorkedEarth = 5,
    WornPath = 6,
    ShallowFord = 7,
    CliffWall = 8,
}

public enum StructureKind : byte
{
    StockpileDepot = 0,
    HearthKitchen = 1,
    CropPlot = 2,
    ShelterCabin = 3,
    MedicalTent = 4,
    Watchtower = 5,
}

public enum ResourceNodeKind : byte
{
    TimberTree = 0,
    StoneBoulder = 1,
    WildBerryBush = 2,
}

public enum InhabitantActivity : byte
{
    Idle = 0,
    Moving = 1,
    ChoppingWood = 2,
    MiningStone = 3,
    ForagingBerries = 4,
    Hauling = 5,
    Farming = 6,
    Cooking = 7,
    Building = 8,
    ExtinguishingFire = 9,
    TendingWounded = 10,
    Defending = 11,
    Sheltering = 12,
    Resting = 13,
    Eating = 14,
    Socializing = 15,
    SowingCrop = 16,
    HarvestingCrop = 17,
}

public enum CargoKind : byte
{
    None = 0,
    Wood = 1,
    Stone = 2,
    RawFood = 3,
    CookedMeal = 4,
}

public enum WorkDirectiveOverride : byte
{
    Auto = 0,
    GatherMaterials = 1,
    FarmAndCook = 2,
    BuildStructures = 3,
    DefendPerimeter = 4,
}

public enum InhabitantManualOrder : byte
{
    Autonomous = 0,
    FocusGather = 1,
    FocusBuild = 2,
    RestAndHeal = 3,
}

public enum SettlementPreset : byte
{
    Starter6 = 0,
    Town15 = 1,
    Large30 = 2,
    Stress50 = 3,
}

public enum SimulationSpeed : byte
{
    Paused = 0,
    Normal1x = 1,
    Fast2x = 2,
    Ultra4x = 4,
}

public enum InspectionTargetKind : byte
{
    None = 0,
    Inhabitant = 1,
    Structure = 2,
    ResourceNode = 3,
    FireHazard = 4,
    Raider = 5,
}

public enum PioneerTrait : byte
{
    None = 0,
    Diligent = 1,
    Sociable = 2,
    Solitary = 3,
    Cautious = 4,
    Adaptable = 5,
    Methodical = 6,
}

public enum CauseOfDeath : byte
{
    None = 0,
    Starvation = 1,
    UntreatedInjury = 2,
}

public enum SkillKind : byte
{
    Gathering = 0,
    Farming = 1,
    Cooking = 2,
    Construction = 3,
    Medical = 4,
    Defense = 5,
}

public sealed class PioneerSkills
{
    public int Gathering { get; set; } = 5;
    public int Farming { get; set; } = 5;
    public int Cooking { get; set; } = 5;
    public int Construction { get; set; } = 5;
    public int Medical { get; set; } = 4;
    public int Defense { get; set; } = 4;

    public float GatheringXp { get; set; }
    public float FarmingXp { get; set; }
    public float CookingXp { get; set; }
    public float ConstructionXp { get; set; }
    public float MedicalXp { get; set; }
    public float DefenseXp { get; set; }

    /// <summary>Zero-allocation XP gain helper; returns true and sets <paramref name="newLevel"/> on level-up.</summary>
    public bool AddXp(SkillKind kind, float xpGain, out int newLevel)
    {
        newLevel = 0;
        switch (kind)
        {
            case SkillKind.Gathering:
                GatheringXp += xpGain;
                if (GatheringXp >= 100.0f && Gathering < 10) { GatheringXp -= 100.0f; Gathering++; newLevel = Gathering; return true; }
                return false;
            case SkillKind.Farming:
                FarmingXp += xpGain;
                if (FarmingXp >= 100.0f && Farming < 10) { FarmingXp -= 100.0f; Farming++; newLevel = Farming; return true; }
                return false;
            case SkillKind.Cooking:
                CookingXp += xpGain;
                if (CookingXp >= 100.0f && Cooking < 10) { CookingXp -= 100.0f; Cooking++; newLevel = Cooking; return true; }
                return false;
            case SkillKind.Construction:
                ConstructionXp += xpGain;
                if (ConstructionXp >= 100.0f && Construction < 10) { ConstructionXp -= 100.0f; Construction++; newLevel = Construction; return true; }
                return false;
            case SkillKind.Medical:
                MedicalXp += xpGain;
                if (MedicalXp >= 100.0f && Medical < 10) { MedicalXp -= 100.0f; Medical++; newLevel = Medical; return true; }
                return false;
            case SkillKind.Defense:
                DefenseXp += xpGain;
                if (DefenseXp >= 100.0f && Defense < 10) { DefenseXp -= 100.0f; Defense++; newLevel = Defense; return true; }
                return false;
            default:
                return false;
        }
    }

    public PioneerSkills Clone() => new()
    {
        Gathering = Gathering,
        Farming = Farming,
        Cooking = Cooking,
        Construction = Construction,
        Medical = Medical,
        Defense = Defense,
        GatheringXp = GatheringXp,
        FarmingXp = FarmingXp,
        CookingXp = CookingXp,
        ConstructionXp = ConstructionXp,
        MedicalXp = MedicalXp,
        DefenseXp = DefenseXp,
    };
}

public sealed class PersonalHistoryEntry
{
    public long GameTick { get; set; }
    public string EventKey { get; set; } = string.Empty;
    public int ParamA { get; set; }
    public string PartnerNameEn { get; set; } = string.Empty;
    public string PartnerNameRu { get; set; } = string.Empty;

    public PersonalHistoryEntry Clone() => new()
    {
        GameTick = GameTick,
        EventKey = EventKey,
        ParamA = ParamA,
        PartnerNameEn = PartnerNameEn,
        PartnerNameRu = PartnerNameRu,
    };
}

public sealed class Structure2D
{
    public int Id { get; set; }
    public StructureKind Kind { get; set; }
    public int TileX { get; set; }
    public int TileY { get; set; }
    public bool IsBlueprint { get; set; }
    public float BuildProgress { get; set; }
    public float Integrity { get; set; } = 1.0f;
    public float GrowthProgress { get; set; }

    // CA-S01 honest crop sowing and blueprint material reservation/delivery tracking
    public bool IsSown { get; set; } = true;
    public bool IsTendedThisCycle { get; set; }
    public int RequiredWood { get; set; }
    public int RequiredStone { get; set; }
    public int ReservedWood { get; set; }
    public int ReservedStone { get; set; }
    public int DeliveredWood { get; set; }
    public int DeliveredStone { get; set; }

    public bool HasAllMaterialsDelivered =>
        !IsBlueprint || (DeliveredWood >= RequiredWood && DeliveredStone >= RequiredStone);
}

public sealed class ResourceNode2D
{
    public int Id { get; set; }
    public ResourceNodeKind Kind { get; set; }
    public int TileX { get; set; }
    public int TileY { get; set; }
    public int RemainingYield { get; set; }
    public int MaxYield { get; set; }

    // Explicit regrowth state (StoneBoulder never regrows; TimberTree/WildBerryBush regrow slowly by rule)
    public bool IsDepleted => RemainingYield <= 0;
    public long DepletedAtTick { get; set; } = -1L;
    public float RegrowthProgress { get; set; }
}

public sealed class FireHazard2D
{
    public int Id { get; set; }
    public int TileX { get; set; }
    public int TileY { get; set; }
    public float Intensity { get; set; } = 1.0f;
    public int AgeTicks { get; set; }
}

public sealed class Raider2D
{
    public int Id { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Health { get; set; } = 1.0f;
    public float TargetX { get; set; }
    public float TargetY { get; set; }
}

public sealed class Inhabitant2D
{
    public const int MaxPersonalHistoryEntries = 16;

    public int PawnId { get; set; }
    public string NameKey { get; set; } = string.Empty;
    public string DisplayNameEn { get; set; } = string.Empty;
    public string DisplayNameRu { get; set; } = string.Empty;
    public bool IsFemale { get; set; }
    public string RoleTitleKey { get; set; } = "CA.Role.Generalist";
    public int RoleColorIndex { get; set; }

    public float X { get; set; }
    public float Y { get; set; }
    public float TargetX { get; set; }
    public float TargetY { get; set; }
    public float FacingX { get; set; } = 1.0f;
    public float FacingY { get; set; } = 0.0f;

    public bool IsLiving { get; set; } = true;
    public CauseOfDeath DeathCause { get; set; } = CauseOfDeath.None;
    public long DeathTick { get; set; } = -1L;
    public bool IsBleedingCritically { get; set; }
    public bool NeedsMedicalTending { get; set; }
    public bool CanDoctor { get; set; }
    public bool CanCook { get; set; }
    public bool CanConstruct { get; set; }
    public bool CanGrow { get; set; }
    public bool CanFight { get; set; }

    public PioneerSkills Skills { get; set; } = new();
    public PioneerTrait TraitPrimary { get; set; } = PioneerTrait.None;
    public PioneerTrait TraitSecondary { get; set; } = PioneerTrait.None;

    public float Health { get; set; } = 1.0f;
    public float Hunger { get; set; } = 0.85f;
    public float Energy { get; set; } = 0.90f;
    public float Mood { get; set; } = 0.78f;
    public float Social { get; set; } = 0.80f;
    public int TicksWithoutFood { get; set; }

    public InhabitantActivity Activity { get; set; } = InhabitantActivity.Idle;
    public InhabitantManualOrder ManualOrder { get; set; } = InhabitantManualOrder.Autonomous;
    public CargoKind CarriedCargo { get; set; } = CargoKind.None;
    public int CarriedAmount { get; set; }
    public int AssignedEntityId { get; set; } = -1;
    public float TaskProgress { get; set; }

    // CA-S01 job explainability & live A* navigation path state
    public int ActiveJobId { get; set; } = -1;
    public JobKind CurrentJobKind { get; set; } = JobKind.None;
    public int LastCompletedJobCategory { get; set; }
    public float CurrentJobScore { get; set; }
    public string SelectionReasonKey { get; set; } = "CA.Reason.Idle";
    public int SocialPartnerPawnId { get; set; } = -1;

    public List<GridTile> ActivePath { get; set; } = [];
    public int PathCursor { get; set; }
    public int PathNavVersion { get; set; }
    public bool PathNeedsReplan { get; set; }

    public List<PersonalHistoryEntry> PersonalHistory { get; set; } = [];

    public bool HasTrait(PioneerTrait trait) => TraitPrimary == trait || TraitSecondary == trait;

    public void AppendPersonalHistory(long gameTick, string eventKey, int paramA = 0, string partnerEn = "", string partnerRu = "")
    {
        if (PersonalHistory.Count >= MaxPersonalHistoryEntries)
        {
            PersonalHistory.RemoveAt(0);
        }

        PersonalHistory.Add(new PersonalHistoryEntry
        {
            GameTick = gameTick,
            EventKey = eventKey,
            ParamA = paramA,
            PartnerNameEn = partnerEn,
            PartnerNameRu = partnerRu,
        });
    }

    public string GetLocalizedName(string languageCode) =>
        string.Equals(languageCode, "ru", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(DisplayNameRu)
            ? DisplayNameRu
            : DisplayNameEn;
}

public struct FloatingCue2D
{
    public bool Active;
    public float WorldX;
    public float WorldY;
    public int RemainingTicks;
    public uint ColorArgb;
    public string LabelKey;
    public int NumericAmount;
}

public readonly record struct SettlementInspectionTarget(
    InspectionTargetKind Kind,
    int EntityId,
    float WorldX,
    float WorldY);

public readonly record struct StandaloneTelemetrySample(
    string SourceClassification,
    double MeasuredFps,
    double LastFrameMs,
    double MeasuredSimTps,
    double LastSimTickMs,
    double LastPlannerStepMs,
    long GameTick,
    int ColonistCount,
    int TargetFpsCap,
    SimulationSpeed Speed,
    double EffectiveSpeedRatio = 1.0,
    bool IsSpeedThrottled = false);

public readonly record struct SaveSlotSummary(
    string SlotId,
    string FilePath,
    bool Exists,
    bool IsCorrupted,
    int SchemaVersion,
    int DayNumber,
    int LivingColonists,
    int TotalColonists,
    float ReserveDays,
    long SavedUtcUnixSeconds,
    string ErrorDetail);

public sealed class UnreachableBackoffSaveDto
{
    public int PawnId { get; set; }
    public int TargetEntityId { get; set; }
    public long UntilTick { get; set; }
}

public sealed class SettlementSaveDocument
{
    public const int LegacySchemaVersionV1 = 1;
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string BalanceCatalogVersion { get; set; } = SimulationCatalog.BalanceCatalogVersion;
    public int TicksPerDay { get; set; } = SimulationCatalog.TicksPerDay;
    public long SavedUtcUnixSeconds { get; set; }

    public int Seed { get; set; }
    public SettlementPreset Preset { get; set; }
    public ulong WorldId { get; set; }
    public uint MapId { get; set; }
    public long GameTick { get; set; }
    public ulong GenerationValue { get; set; }
    public uint RngState { get; set; }
    public int MapWidth { get; set; }
    public int MapHeight { get; set; }
    public byte[] Terrain { get; set; } = [];

    // Legacy v1 compatibility fields (also populated in v2 for quick inspection)
    public int CookedMeals { get; set; }
    public float RawFoodNutrition { get; set; }
    public int MedicineUnits { get; set; }
    public int WoodStockpile { get; set; }
    public int StoneStockpile { get; set; }
    public int ActiveMealBills { get; set; }
    public bool CiviliansSheltered { get; set; }
    public bool DefendersDrafted { get; set; }
    public bool FoodUrgencyActive { get; set; }
    public bool FoodShortageActive { get; set; }
    public WorkFocusTarget ActiveWorkFocus { get; set; }
    public WorkDirectiveOverride ManualWorkDirective { get; set; }

    public int TotalFiresExtinguished { get; set; }
    public int TotalWoundsTended { get; set; }
    public int TotalStructuresBuilt { get; set; }
    public int TotalRaidersRepelled { get; set; }
    public int TotalResourcesGathered { get; set; }
    public int TotalColonistDeaths { get; set; }
    public int TotalAcceptedActions { get; set; }
    public int TotalRejectedActions { get; set; }
    public int NextEntityId { get; set; }

    // CA-S01 conserved inventory & job/reservation state
    public List<ResourceBucketState>? InventoryBuckets { get; set; }
    public List<ActiveJob2D>? ActiveJobs { get; set; }
    public List<UnreachableBackoffSaveDto>? UnreachableBackoffs { get; set; }
    public int NextJobId { get; set; } = 1;
    public int TotalJobsCreated { get; set; }
    public int TotalJobsCompleted { get; set; }
    public int TotalJobsCancelled { get; set; }
    public int TotalJobsFailedUnreachable { get; set; }

    public List<Inhabitant2D> Inhabitants { get; set; } = [];
    public List<Structure2D> Structures { get; set; } = [];
    public List<ResourceNode2D> ResourceNodes { get; set; } = [];
    public List<FireHazard2D> Fires { get; set; } = [];
    public List<Raider2D> Raiders { get; set; } = [];

    public SimulationSpeed Speed { get; set; } = SimulationSpeed.Normal1x;
    public string LanguageCode { get; set; } = "en";
    public string PerformanceProfileName { get; set; } = "Balanced";
    public string AdapterStateJson { get; set; } = string.Empty;
    public List<ChronicleEntry>? ChronicleEntries { get; set; }
    public List<ChronicleEntry>? DurableMilestones { get; set; }
    public bool GuideCompleted { get; set; }
}
