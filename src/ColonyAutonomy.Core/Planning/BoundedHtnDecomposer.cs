using System;
using System.Collections.Generic;
using System.Threading;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Planning;

/// <summary>Configurable bounds for shallow HTN decomposition (ADR-0004 default: depth &lt;= 3, expanded nodes &lt;= 32).</summary>
public readonly record struct HtnPlannerLimits(
    int MaxDepth,
    int MaxExpandedNodesPerSlice,
    int MaxProposalsPerPlan,
    int ProposalValidityHorizonTicks)
{
    public const int ArchitectureSafeMaxDepth = 6;
    public const int ArchitectureSafeMaxNodes = 128;

    public static HtnPlannerLimits CreateDefault() => new(
        MaxDepth: 3,
        MaxExpandedNodesPerSlice: 32,
        MaxProposalsPerPlan: 3,
        ProposalValidityHorizonTicks: 600);

    public HtnPlannerLimits Validate()
    {
        if (MaxDepth < 1 || MaxDepth > ArchitectureSafeMaxDepth)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDepth), $"MaxDepth must be between 1 and {ArchitectureSafeMaxDepth}.");
        }

        if (MaxExpandedNodesPerSlice < 1 || MaxExpandedNodesPerSlice > ArchitectureSafeMaxNodes)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxExpandedNodesPerSlice), $"MaxExpandedNodesPerSlice must be between 1 and {ArchitectureSafeMaxNodes}.");
        }

        if (MaxProposalsPerPlan < 1 || MaxProposalsPerPlan > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxProposalsPerPlan), "MaxProposalsPerPlan must be between 1 and 16.");
        }

        if (ProposalValidityHorizonTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(ProposalValidityHorizonTicks), "ProposalValidityHorizonTicks must be >= 1.");
        }

        return this;
    }
}

public enum HtnPlanOutcome : byte
{
    PlanFound = 0,
    NoApplicableMethod = 1,
    BlockedByPermission = 2,
    BlockedByCapability = 3,
    BlockedByBackoff = 4,
    CyclePrunedNoPlan = 5,
    DepthLimitReachedNoPlan = 6,
    DeferredNodeLimitReached = 7,
    Cancelled = 8,
}

/// <summary>Compact resumable cursor saved when a shallow HTN search hits its per-slice node cap mid-root-method.</summary>
public readonly record struct HtnResumeCursor(
    DirectiveDomain Domain,
    int NextRootMethodIndex,
    SnapshotGeneration SourceGeneration,
    long CreatedAtTick)
{
    public static HtnResumeCursor None => new(DirectiveDomain.None, 0, SnapshotGeneration.Zero, -1L);
    public bool IsActive => Domain != DirectiveDomain.None;
}

public delegate bool HtnPreconditionPredicate(in ColonyStateSnapshot snapshot, in ColonyPolicyConfig policy);

/// <summary>Declarative primitive task blueprint producing one typed high-level command proposal.</summary>
public sealed record HtnPrimitiveSpec(
    int TaskId,
    CommandKind CommandKind,
    WorkFocusTarget WorkFocus,
    int DefaultQuantity,
    MutationCostClass CostClass,
    PermissionCategory RequiredPermissions,
    ColonyCapabilityFlags RequiredCapabilities,
    bool IsIrreversibleEndgameAction,
    ExpectedStateGuard ExecutionGuard,
    string LocalizationKey,
    HtnPreconditionPredicate? Precondition = null);

/// <summary>Ordered decomposition branch of a compound HTN task.</summary>
public sealed record HtnMethodSpec(
    string MethodName,
    PermissionCategory RequiredPermissions,
    ColonyCapabilityFlags RequiredCapabilities,
    bool IsIrreversibleEndgameAction,
    HtnPreconditionPredicate? Precondition,
    int[] SubtaskIds);

/// <summary>Compound or primitive node in a declarative HTN task network.</summary>
public sealed class HtnTaskNode
{
    public int TaskId { get; }
    public string Name { get; }
    public bool IsPrimitive => Primitive is not null;
    public HtnPrimitiveSpec? Primitive { get; }
    public HtnMethodSpec[] Methods { get; }

    private HtnTaskNode(int taskId, string name, HtnPrimitiveSpec? primitive, HtnMethodSpec[] methods)
    {
        TaskId = taskId;
        Name = name;
        Primitive = primitive;
        Methods = methods;
    }

    public static HtnTaskNode CreatePrimitive(HtnPrimitiveSpec spec) =>
        new(spec.TaskId, spec.LocalizationKey, spec, []);

    public static HtnTaskNode CreateCompound(int taskId, string name, params HtnMethodSpec[] methods) =>
        new(taskId, name, null, methods);
}

/// <summary>Immutable declarative HTN task graph indexed by dense integer TaskId for O(1) lookup.</summary>
public sealed class HtnTaskNetwork
{
    private readonly HtnTaskNode?[] _nodesById;
    private readonly int[] _rootTaskByDomain;

    public HtnTaskNetwork(IEnumerable<HtnTaskNode> nodes, IReadOnlyDictionary<DirectiveDomain, int> domainRoots)
    {
        int maxId = 0;
        var list = new List<HtnTaskNode>();
        foreach (HtnTaskNode node in nodes)
        {
            if (node.TaskId < 0 || node.TaskId > 512)
            {
                throw new ArgumentOutOfRangeException(nameof(nodes), "TaskId must be between 0 and 512.");
            }

            if (node.TaskId > maxId)
            {
                maxId = node.TaskId;
            }

            list.Add(node);
        }

        _nodesById = new HtnTaskNode?[maxId + 1];
        foreach (HtnTaskNode node in list)
        {
            if (_nodesById[node.TaskId] is not null)
            {
                throw new ArgumentException($"Duplicate HTN TaskId {node.TaskId}.", nameof(nodes));
            }

            _nodesById[node.TaskId] = node;
        }

        _rootTaskByDomain = new int[16];
        Array.Fill(_rootTaskByDomain, -1);
        foreach (KeyValuePair<DirectiveDomain, int> kv in domainRoots)
        {
            _rootTaskByDomain[(int)kv.Key] = kv.Value;
        }
    }

    public bool TryGetNode(int taskId, out HtnTaskNode node)
    {
        if ((uint)taskId < (uint)_nodesById.Length && _nodesById[taskId] is { } found)
        {
            node = found;
            return true;
        }

        node = null!;
        return false;
    }

    public int GetRootTaskId(DirectiveDomain domain)
    {
        int idx = (int)domain;
        return (uint)idx < (uint)_rootTaskByDomain.Length ? _rootTaskByDomain[idx] : -1;
    }

    public static HtnTaskNetwork CreateDefaultSurvivalNetwork()
    {
        const int BedMaterialUnitCost = 45;

        // Primitives (IDs 1..15)
        var pHoldSteady = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 1,
            CommandKind: CommandKind.HoldSteadyRecovery,
            WorkFocus: WorkFocusTarget.HaulingAndCleaning,
            DefaultQuantity: 0,
            CostClass: MutationCostClass.ZeroMutationNoOp,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.None,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: ExpectedStateGuard.None,
            LocalizationKey: "CA.Command.HoldSteadyRecovery"));

        var pFocusDoctor = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 2,
            CommandKind: CommandKind.AdjustWorkPriorityFocus,
            WorkFocus: WorkFocusTarget.Doctoring,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.WorkPriorities,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.BleedingOrInjuredAboveZero, 0.0f),
            LocalizationKey: "CA.Command.FocusDoctoring"));

        var pMedicalTriage = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 3,
            CommandKind: CommandKind.PrioritizeMedicalTending,
            WorkFocus: WorkFocusTarget.Doctoring,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.MedicalTending,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.BleedingOrInjuredAboveZero, 0.0f),
            LocalizationKey: "CA.Command.PrioritizeMedicalTending"));

        var pFocusCooking = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 4,
            CommandKind: CommandKind.AdjustWorkPriorityFocus,
            WorkFocus: WorkFocusTarget.Cooking,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.WorkPriorities,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.NutritionDaysBelow, 15.0f),
            LocalizationKey: "CA.Command.FocusCooking"));

        var pEnsureMealBill = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 5,
            CommandKind: CommandKind.EnsureMealProductionBill,
            WorkFocus: WorkFocusTarget.Cooking,
            DefaultQuantity: 12,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.ProductionBills,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.NutritionDaysBelow, 15.0f),
            LocalizationKey: "CA.Command.EnsureMealProductionBill"));

        var pFocusGrowing = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 6,
            CommandKind: CommandKind.AdjustWorkPriorityFocus,
            WorkFocus: WorkFocusTarget.Growing,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.WorkPriorities,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.NutritionDaysBelow, 15.0f),
            LocalizationKey: "CA.Command.FocusGrowing"));

        var pExpandAgri = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 7,
            CommandKind: CommandKind.ExpandAgricultureTarget,
            WorkFocus: WorkFocusTarget.Growing,
            DefaultQuantity: 24,
            CostClass: MutationCostClass.SpatialOrReachabilityQuery,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.AgricultureZones,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.NutritionDaysBelow, 15.0f),
            LocalizationKey: "CA.Command.ExpandAgricultureTarget"));

        var pFocusConstruct = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 8,
            CommandKind: CommandKind.AdjustWorkPriorityFocus,
            WorkFocus: WorkFocusTarget.Construction,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.WorkPriorities,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.BedDeficitAboveZero, 0.0f),
            LocalizationKey: "CA.Command.FocusConstruction"));

        var pBuildBeds = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 9,
            CommandKind: CommandKind.BuildBasicShelterBeds,
            WorkFocus: WorkFocusTarget.Construction,
            DefaultQuantity: 2,
            CostClass: MutationCostClass.SpatialOrReachabilityQuery,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.ConstructionBlueprints,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.BuildingMaterialsAtLeast, BedMaterialUnitCost),
            LocalizationKey: "CA.Command.BuildBasicShelterBeds",
            Precondition: static (in ColonyStateSnapshot s, in ColonyPolicyConfig policy) =>
                s.Resources.BuildingMaterialsAvailable.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out int mats, out _)
                && mats >= BedMaterialUnitCost));

        var pGatherMaterials = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 10,
            CommandKind: CommandKind.AdjustWorkPriorityFocus,
            WorkFocus: WorkFocusTarget.MaterialGathering,
            DefaultQuantity: BedMaterialUnitCost,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.WorkPriorities | ColonyCapabilityFlags.MaterialGathering,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: ExpectedStateGuard.None,
            LocalizationKey: "CA.Command.FocusMaterialGathering"));

        var pExtinguishFire = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 11,
            CommandKind: CommandKind.ExtinguishCriticalFire,
            WorkFocus: WorkFocusTarget.Firefighting,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.BasicDefense,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.ActiveFireAboveZero, 0.0f),
            LocalizationKey: "CA.Command.ExtinguishCriticalFire"));

        var pRouteSafeArea = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 12,
            CommandKind: CommandKind.RouteCiviliansToSafeArea,
            WorkFocus: WorkFocusTarget.None,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.AllowedAreas,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.HostileThreatAbove, 0.05f),
            LocalizationKey: "CA.Command.RouteCiviliansToSafeArea"));

        var pDraftDefense = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 13,
            CommandKind: CommandKind.DraftDefensiveReadiness,
            WorkFocus: WorkFocusTarget.None,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.BasicDefense,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.HostileThreatAbove, 0.05f),
            LocalizationKey: "CA.Command.DraftDefensiveReadiness"));

        var pBuildPerimeter = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 14,
            CommandKind: CommandKind.BuildDefensivePerimeter,
            WorkFocus: WorkFocusTarget.Construction,
            DefaultQuantity: 4,
            CostClass: MutationCostClass.SpatialOrReachabilityQuery,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.BasicDefense | ColonyCapabilityFlags.ConstructionBlueprints,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: new ExpectedStateGuard(StateGuardKind.BuildingMaterialsAtLeast, BedMaterialUnitCost),
            LocalizationKey: "CA.Command.BuildDefensivePerimeter",
            Precondition: static (in ColonyStateSnapshot s, in ColonyPolicyConfig policy) =>
                s.Resources.BuildingMaterialsAvailable.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out int mats, out _)
                && mats >= BedMaterialUnitCost));

        var pOffensiveRaid = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 15,
            CommandKind: CommandKind.LaunchOffensiveExpedition,
            WorkFocus: WorkFocusTarget.None,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.SpatialOrReachabilityQuery,
            RequiredPermissions: PermissionCategory.OffensiveOperations | PermissionCategory.Expeditions,
            RequiredCapabilities: ColonyCapabilityFlags.Expeditions,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: ExpectedStateGuard.None,
            LocalizationKey: "CA.Command.LaunchOffensiveExpedition"));

        var pEndgameTrigger = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 16,
            CommandKind: CommandKind.TriggerIrreversibleEndgame,
            WorkFocus: WorkFocusTarget.None,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.SpatialOrReachabilityQuery,
            RequiredPermissions: PermissionCategory.IrreversibleEndgameEvents,
            RequiredCapabilities: ColonyCapabilityFlags.EndgameTriggers,
            IsIrreversibleEndgameAction: true,
            ExecutionGuard: ExpectedStateGuard.None,
            LocalizationKey: "CA.Command.TriggerIrreversibleEndgame"));

        // Intermediate Level-2 Compound Subtasks (depth 2 -> primitives at depth 3)
        var cCookExistingRawFood = HtnTaskNode.CreateCompound(
            20,
            "CookExistingRawFood",
            new HtnMethodSpec(
                "CookMealsAtStove",
                PermissionCategory.None,
                ColonyCapabilityFlags.WorkPriorities | ColonyCapabilityFlags.ProductionBills,
                false,
                static (in ColonyStateSnapshot s, in ColonyPolicyConfig policy) =>
                    s.Resources.RawFoodNutritionAvailable.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out float raw, out _) &&
                    s.Infrastructure.FunctionalCookingStations.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out int stoves, out _) &&
                    raw >= 2.0f && stoves >= 1,
                [4, 5]));

        var cGrowRawFood = HtnTaskNode.CreateCompound(
            21,
            "GrowRawFoodSupply",
            new HtnMethodSpec(
                "ExpandGrowingAndAssignGrowers",
                PermissionCategory.None,
                ColonyCapabilityFlags.WorkPriorities | ColonyCapabilityFlags.AgricultureZones,
                false,
                null,
                [6, 7]),
            new HtnMethodSpec(
                "FocusGrowingWorkOnlyFallback",
                PermissionCategory.None,
                ColonyCapabilityFlags.WorkPriorities,
                false,
                null,
                [6]));

        var cConstructBeds = HtnTaskNode.CreateCompound(
            22,
            "ConstructShelterBeds",
            new HtnMethodSpec(
                "PlaceBedsAndFocusBuilders",
                PermissionCategory.None,
                ColonyCapabilityFlags.ConstructionBlueprints | ColonyCapabilityFlags.WorkPriorities,
                false,
                static (in ColonyStateSnapshot s, in ColonyPolicyConfig policy) =>
                    s.Resources.BuildingMaterialsAvailable.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out int mats, out _)
                    && mats >= BedMaterialUnitCost,
                [8, 9]));

        var cAcquireMaterials = HtnTaskNode.CreateCompound(
            23,
            "AcquireBuildingMaterialsFallback",
            new HtnMethodSpec(
                "AssignMaterialGathering",
                PermissionCategory.None,
                ColonyCapabilityFlags.WorkPriorities | ColonyCapabilityFlags.MaterialGathering,
                false,
                null,
                [10]));

        // Root Domain Compound Tasks (IDs 101..107, depth 1)
        var rootMedical = HtnTaskNode.CreateCompound(
            101,
            "RootMedicalCare",
            new HtnMethodSpec(
                "TriageWithWorkFocus",
                PermissionCategory.None,
                ColonyCapabilityFlags.MedicalTending | ColonyCapabilityFlags.WorkPriorities,
                false,
                null,
                [2, 3]),
            new HtnMethodSpec(
                "TriageDirectOnly",
                PermissionCategory.None,
                ColonyCapabilityFlags.MedicalTending,
                false,
                null,
                [3]));

        var rootSafety = HtnTaskNode.CreateCompound(
            102,
            "RootBasicSafetyAndDefense",
            new HtnMethodSpec(
                "RespondToIndoorFire",
                PermissionCategory.None,
                ColonyCapabilityFlags.BasicDefense,
                false,
                static (in ColonyStateSnapshot s, in ColonyPolicyConfig policy) =>
                    s.Safety.ActiveIndoorFiresCount.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out int fires, out _)
                    && fires > 0,
                [11]),
            new HtnMethodSpec(
                "RespondToActiveHostiles",
                PermissionCategory.None,
                ColonyCapabilityFlags.BasicDefense | ColonyCapabilityFlags.AllowedAreas,
                false,
                static (in ColonyStateSnapshot s, in ColonyPolicyConfig policy) =>
                    s.Safety.ActiveHostileThreatRatio.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out float threat, out _)
                    && threat > 0.05f,
                [12, 13]),
            new HtnMethodSpec(
                "RespondToActiveHostilesNoAreaFallback",
                PermissionCategory.None,
                ColonyCapabilityFlags.BasicDefense,
                false,
                static (in ColonyStateSnapshot s, in ColonyPolicyConfig policy) =>
                    s.Safety.ActiveHostileThreatRatio.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out float threat, out _)
                    && threat > 0.05f,
                [13]),
            new HtnMethodSpec(
                "FortifyPerimeterWithMaterials",
                PermissionCategory.None,
                ColonyCapabilityFlags.BasicDefense | ColonyCapabilityFlags.ConstructionBlueprints,
                false,
                null,
                [14]),
            new HtnMethodSpec(
                "FortifyMaterialShortageFallback",
                PermissionCategory.None,
                ColonyCapabilityFlags.WorkPriorities | ColonyCapabilityFlags.MaterialGathering,
                false,
                null,
                [23]));

        var rootFood = HtnTaskNode.CreateCompound(
            103,
            "RootFoodSecurity",
            new HtnMethodSpec(
                "CookMealsWhenRawAvailableAndMealsLow",
                PermissionCategory.None,
                ColonyCapabilityFlags.WorkPriorities | ColonyCapabilityFlags.ProductionBills,
                false,
                static (in ColonyStateSnapshot s, in ColonyPolicyConfig policy) =>
                    s.Resources.CookedMealsAvailable.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out int meals, out _) &&
                    s.Population.LivingColonists.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out int pawns, out _) &&
                    meals < Math.Max(4, pawns * 2),
                [20]),
            new HtnMethodSpec(
                "ExpandRawFoodProduction",
                PermissionCategory.None,
                ColonyCapabilityFlags.WorkPriorities,
                false,
                null,
                [21]));

        var rootShelter = HtnTaskNode.CreateCompound(
            104,
            "RootShelterAndBeds",
            new HtnMethodSpec(
                "BuildBedsWhenMaterialsAvailable",
                PermissionCategory.None,
                ColonyCapabilityFlags.ConstructionBlueprints | ColonyCapabilityFlags.WorkPriorities,
                false,
                null,
                [22]),
            new HtnMethodSpec(
                "GatherMaterialsWhenBedConstructionBlocked",
                PermissionCategory.None,
                ColonyCapabilityFlags.WorkPriorities | ColonyCapabilityFlags.MaterialGathering,
                false,
                null,
                [23]));

        var rootOffense = HtnTaskNode.CreateCompound(
            105,
            "RootOffensiveOperations",
            new HtnMethodSpec(
                "StagePermittedOffensiveExpedition",
                PermissionCategory.OffensiveOperations | PermissionCategory.Expeditions,
                ColonyCapabilityFlags.Expeditions,
                false,
                null,
                [15]));

        var rootEndgame = HtnTaskNode.CreateCompound(
            106,
            "RootEndgameActivation",
            new HtnMethodSpec(
                "TriggerAuthorizedEndgame",
                PermissionCategory.IrreversibleEndgameEvents,
                ColonyCapabilityFlags.EndgameTriggers,
                true,
                null,
                [16]));

        var rootIdle = HtnTaskNode.CreateCompound(
            107,
            "RootIdleAndRecovery",
            new HtnMethodSpec(
                "HoldSteady",
                PermissionCategory.None,
                ColonyCapabilityFlags.None,
                false,
                null,
                [1]));

        HtnTaskNode[] allNodes =
        [
            pHoldSteady, pFocusDoctor, pMedicalTriage, pFocusCooking, pEnsureMealBill,
            pFocusGrowing, pExpandAgri, pFocusConstruct, pBuildBeds, pGatherMaterials,
            pExtinguishFire, pRouteSafeArea, pDraftDefense, pBuildPerimeter, pOffensiveRaid, pEndgameTrigger,
            cCookExistingRawFood, cGrowRawFood, cConstructBeds, cAcquireMaterials,
            rootMedical, rootSafety, rootFood, rootShelter, rootOffense, rootEndgame, rootIdle,
        ];

        var roots = new Dictionary<DirectiveDomain, int>
        {
            [DirectiveDomain.MedicalCare] = 101,
            [DirectiveDomain.BasicSafetyAndDefense] = 102,
            [DirectiveDomain.FoodSecurity] = 103,
            [DirectiveDomain.ShelterAndBeds] = 104,
            [DirectiveDomain.OffensiveOperations] = 105,
            [DirectiveDomain.EndgameActivation] = 106,
            [DirectiveDomain.IdleAndRecovery] = 107,
        };

        return new HtnTaskNetwork(allNodes, roots);
    }
}

/// <summary>
/// Bounded shallow HTN decomposer with stack-ancestry cycle pruning, failure-backoff fallback,
/// cooperative cancellation, and resumable root-method cursor on node-cap exhaustion.
/// </summary>
public sealed class BoundedHtnDecomposer
{
    private readonly HtnTaskNetwork _network;
    private readonly int[] _ancestryStack = new int[HtnPlannerLimits.ArchitectureSafeMaxDepth + 2];
    private readonly HtnPrimitiveSpec[] _stagedPrimitives = new HtnPrimitiveSpec[16];

    public BoundedHtnDecomposer(HtnTaskNetwork? network = null)
    {
        _network = network ?? HtnTaskNetwork.CreateDefaultSurvivalNetwork();
    }

    public HtnPlanOutcome Decompose(
        DirectiveDomain directive,
        float utilityScore,
        in ColonyStateSnapshot snapshot,
        in ColonyPolicyConfig policy,
        in ManualOverrideState manualOverride,
        in HtnPlannerLimits limits,
        FailureBackoffTable backoffTable,
        ref ulong nextCommandSequence,
        ref HtnResumeCursor resumeCursor,
        Span<ProposedCommand> outputBuffer,
        out int emittedCount,
        out int expandedNodes,
        CancellationToken cancellationToken = default)
    {
        emittedCount = 0;
        expandedNodes = 0;

        if (cancellationToken.IsCancellationRequested)
        {
            return HtnPlanOutcome.Cancelled;
        }

        int rootId = _network.GetRootTaskId(directive);
        if (rootId < 0 || !_network.TryGetNode(rootId, out HtnTaskNode rootNode))
        {
            return HtnPlanOutcome.NoApplicableMethod;
        }

        int startMethodIdx = 0;
        if (resumeCursor.IsActive &&
            resumeCursor.Domain == directive &&
            snapshot.Header.Generation.Value >= resumeCursor.SourceGeneration.Value &&
            (snapshot.Header.GameTick - resumeCursor.CreatedAtTick) <= snapshot.Header.MaxMetricStalenessTicks)
        {
            startMethodIdx = Math.Clamp(resumeCursor.NextRootMethodIndex, 0, rootNode.Methods.Length);
        }

        resumeCursor = HtnResumeCursor.None;
        expandedNodes = 1; // Root node expansion

        bool sawPermBlock = false;
        bool sawCapBlock = false;
        bool sawBackoff = false;
        bool sawCycle = false;
        bool sawDepthLimit = false;

        _ancestryStack[0] = rootId;

        for (int mIdx = startMethodIdx; mIdx < rootNode.Methods.Length; mIdx++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return HtnPlanOutcome.Cancelled;
            }

            if (expandedNodes >= limits.MaxExpandedNodesPerSlice)
            {
                resumeCursor = new HtnResumeCursor(directive, mIdx, snapshot.Header.Generation, snapshot.Header.GameTick);
                return HtnPlanOutcome.DeferredNodeLimitReached;
            }

            HtnMethodSpec method = rootNode.Methods[mIdx];
            int stagedCount = 0;
            MethodEvalStatus status = TryExpandMethod(
                method,
                depth: 1,
                in snapshot,
                in policy,
                in manualOverride,
                directive,
                in limits,
                backoffTable,
                ref expandedNodes,
                ref stagedCount,
                cancellationToken);

            if (status == MethodEvalStatus.Success && stagedCount > 0)
            {
                int toEmit = Math.Min(stagedCount, Math.Min(limits.MaxProposalsPerPlan, outputBuffer.Length));
                CommandDeliverySemantics delivery = policy.Mode == AutonomyOperatingMode.Assisted
                    ? CommandDeliverySemantics.AdvisorySuggestionOnly
                    : CommandDeliverySemantics.ExecutableInObserverMode;
                bool isExperimental = policy.Mode == AutonomyOperatingMode.Experimenter;

                for (int i = 0; i < toEmit; i++)
                {
                    HtnPrimitiveSpec prim = _stagedPrimitives[i];
                    nextCommandSequence = checked(nextCommandSequence + 1UL);
                    var sig = new ActionSignatureKey(prim.CommandKind, (int)directive, (int)prim.WorkFocus);
                    var precond = new CommandPrecondition(
                        ExpectedWorldId: snapshot.Header.WorldId,
                        ExpectedMapId: snapshot.Header.MapId,
                        MinimumGeneration: snapshot.Header.Generation,
                        MaximumGeneration: new SnapshotGeneration(snapshot.Header.Generation.Value + 4UL),
                        IssuedAtTick: snapshot.Header.GameTick,
                        ExpiresAtTick: snapshot.Header.GameTick + limits.ProposalValidityHorizonTicks,
                        Guard: prim.ExecutionGuard);

                    outputBuffer[i] = new ProposedCommand(
                        Id: new CommandId(nextCommandSequence),
                        Signature: sig,
                        SourceDirective: directive,
                        Kind: prim.CommandKind,
                        WorkFocus: prim.WorkFocus,
                        TargetQuantity: prim.DefaultQuantity,
                        CostClass: prim.CostClass,
                        DeliveryMode: delivery,
                        RequiredPermissions: prim.RequiredPermissions,
                        RequiredCapabilities: prim.RequiredCapabilities,
                        IsIrreversibleEndgameAction: prim.IsIrreversibleEndgameAction,
                        IsExperimentalSessionTagged: isExperimental,
                        UtilityScore: utilityScore,
                        LocalizationKey: prim.LocalizationKey,
                        Precondition: precond);
                }

                emittedCount = toEmit;
                return HtnPlanOutcome.PlanFound;
            }

            switch (status)
            {
                case MethodEvalStatus.Cancelled:
                    return HtnPlanOutcome.Cancelled;
                case MethodEvalStatus.NodeLimitReached:
                    int resumeAt = (mIdx + 1 < rootNode.Methods.Length) ? (mIdx + 1) : mIdx;
                    resumeCursor = new HtnResumeCursor(directive, resumeAt, snapshot.Header.Generation, snapshot.Header.GameTick);
                    return HtnPlanOutcome.DeferredNodeLimitReached;
                case MethodEvalStatus.BlockedPermission:
                    sawPermBlock = true;
                    break;
                case MethodEvalStatus.BlockedCapability:
                    sawCapBlock = true;
                    break;
                case MethodEvalStatus.BlockedBackoff:
                    sawBackoff = true;
                    break;
                case MethodEvalStatus.CycleDetected:
                    sawCycle = true;
                    break;
                case MethodEvalStatus.DepthLimitExceeded:
                    sawDepthLimit = true;
                    break;
            }
        }

        if (sawCycle)
        {
            return HtnPlanOutcome.CyclePrunedNoPlan;
        }

        if (sawDepthLimit)
        {
            return HtnPlanOutcome.DepthLimitReachedNoPlan;
        }

        if (sawPermBlock)
        {
            return HtnPlanOutcome.BlockedByPermission;
        }

        if (sawCapBlock)
        {
            return HtnPlanOutcome.BlockedByCapability;
        }

        if (sawBackoff)
        {
            return HtnPlanOutcome.BlockedByBackoff;
        }

        return HtnPlanOutcome.NoApplicableMethod;
    }

    private enum MethodEvalStatus : byte
    {
        Success = 0,
        FailedPrecondition = 1,
        BlockedPermission = 2,
        BlockedCapability = 3,
        BlockedBackoff = 4,
        CycleDetected = 5,
        DepthLimitExceeded = 6,
        NodeLimitReached = 7,
        Cancelled = 8,
    }

    private MethodEvalStatus TryExpandMethod(
        HtnMethodSpec method,
        int depth,
        in ColonyStateSnapshot snapshot,
        in ColonyPolicyConfig policy,
        in ManualOverrideState manualOverride,
        DirectiveDomain directive,
        in HtnPlannerLimits limits,
        FailureBackoffTable backoffTable,
        ref int expandedNodes,
        ref int stagedCount,
        CancellationToken cancellationToken)
    {
        if (depth > limits.MaxDepth)
        {
            return MethodEvalStatus.DepthLimitExceeded;
        }

        PolicyGateVerdict methodGate = PolicyEvaluator.EvaluateActionGate(
            in policy,
            in manualOverride,
            in snapshot,
            directive,
            method.RequiredPermissions,
            method.RequiredCapabilities,
            method.IsIrreversibleEndgameAction);

        if (!methodGate.Allowed)
        {
            if ((methodGate.Constraints & PolicyConstraintFlags.MissingRuntimeCapability) != 0)
            {
                return MethodEvalStatus.BlockedCapability;
            }

            return MethodEvalStatus.BlockedPermission;
        }

        if (method.Precondition is not null && !method.Precondition(in snapshot, in policy))
        {
            return MethodEvalStatus.FailedPrecondition;
        }

        int savedStaged = stagedCount;
        for (int i = 0; i < method.SubtaskIds.Length; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                stagedCount = savedStaged;
                return MethodEvalStatus.Cancelled;
            }

            if (expandedNodes >= limits.MaxExpandedNodesPerSlice)
            {
                stagedCount = savedStaged;
                return MethodEvalStatus.NodeLimitReached;
            }

            int subId = method.SubtaskIds[i];
            expandedNodes++;

            if (!_network.TryGetNode(subId, out HtnTaskNode child))
            {
                stagedCount = savedStaged;
                return MethodEvalStatus.FailedPrecondition;
            }

            if (child.IsPrimitive)
            {
                MethodEvalStatus primStatus = TryStagePrimitive(
                    child.Primitive!,
                    depth,
                    in snapshot,
                    in policy,
                    in manualOverride,
                    directive,
                    in limits,
                    backoffTable,
                    ref stagedCount);

                if (primStatus != MethodEvalStatus.Success)
                {
                    stagedCount = savedStaged;
                    return primStatus;
                }
            }
            else
            {
                // Cycle check against active compound ancestry stack
                for (int a = 0; a < depth; a++)
                {
                    if (_ancestryStack[a] == subId)
                    {
                        stagedCount = savedStaged;
                        return MethodEvalStatus.CycleDetected;
                    }
                }

                if (depth + 1 > limits.MaxDepth)
                {
                    stagedCount = savedStaged;
                    return MethodEvalStatus.DepthLimitExceeded;
                }

                _ancestryStack[depth] = subId;
                MethodEvalStatus subResult = MethodEvalStatus.FailedPrecondition;
                for (int subM = 0; subM < child.Methods.Length; subM++)
                {
                    subResult = TryExpandMethod(
                        child.Methods[subM],
                        depth + 1,
                        in snapshot,
                        in policy,
                        in manualOverride,
                        directive,
                        in limits,
                        backoffTable,
                        ref expandedNodes,
                        ref stagedCount,
                        cancellationToken);

                    if (subResult is MethodEvalStatus.Success or MethodEvalStatus.Cancelled or MethodEvalStatus.NodeLimitReached)
                    {
                        break;
                    }
                }

                if (subResult != MethodEvalStatus.Success)
                {
                    stagedCount = savedStaged;
                    return subResult;
                }
            }
        }

        return MethodEvalStatus.Success;
    }

    private MethodEvalStatus TryStagePrimitive(
        HtnPrimitiveSpec prim,
        int depth,
        in ColonyStateSnapshot snapshot,
        in ColonyPolicyConfig policy,
        in ManualOverrideState manualOverride,
        DirectiveDomain directive,
        in HtnPlannerLimits limits,
        FailureBackoffTable backoffTable,
        ref int stagedCount)
    {
        if (depth > limits.MaxDepth)
        {
            return MethodEvalStatus.DepthLimitExceeded;
        }

        PolicyGateVerdict gate = PolicyEvaluator.EvaluateActionGate(
            in policy,
            in manualOverride,
            in snapshot,
            directive,
            prim.RequiredPermissions,
            prim.RequiredCapabilities,
            prim.IsIrreversibleEndgameAction);

        if (!gate.Allowed)
        {
            if ((gate.Constraints & PolicyConstraintFlags.MissingRuntimeCapability) != 0)
            {
                return MethodEvalStatus.BlockedCapability;
            }

            return MethodEvalStatus.BlockedPermission;
        }

        var sig = new ActionSignatureKey(prim.CommandKind, (int)directive, (int)prim.WorkFocus);
        if (prim.CostClass != MutationCostClass.ZeroMutationNoOp &&
            backoffTable.IsBackedOffOrCoolingDown(sig, snapshot.Header.GameTick, out _))
        {
            return MethodEvalStatus.BlockedBackoff;
        }

        if (prim.Precondition is not null && !prim.Precondition(in snapshot, in policy))
        {
            return MethodEvalStatus.FailedPrecondition;
        }

        if (stagedCount < _stagedPrimitives.Length)
        {
            _stagedPrimitives[stagedCount++] = prim;
        }

        return MethodEvalStatus.Success;
    }
}
