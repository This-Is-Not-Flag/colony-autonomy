using System;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Commands;

/// <summary>Classifies game-thread execution cost to enforce structural per-tick mutation caps.</summary>
public enum MutationCostClass : byte
{
    ZeroMutationNoOp = 0,
    LightweightO1Update = 1,
    SpatialOrReachabilityQuery = 2,
}

/// <summary>Distinguishes executable autonomous proposals from Assisted-mode non-executing suggestions.</summary>
public enum CommandDeliverySemantics : byte
{
    AdvisorySuggestionOnly = 0,
    ExecutableInObserverMode = 1,
}

/// <summary>Execution-boundary validation outcomes checked by CA-005 adapters right before game mutation.</summary>
public enum PreconditionValidationStatus : byte
{
    ValidForExecution = 0,
    AdvisoryOnlyNotExecutable = 1,
    InvalidSnapshotIdentity = 2,
    WorldMismatch = 3,
    MapMismatch = 4,
    StaleSnapshotGeneration = 5,
    ExpiredProposalWindow = 6,
    PolicyOrPermissionRevoked = 7,
    RequiredCapabilityLost = 8,
    StateGuardNoLongerHolds = 9,
    MalformedProposalOrPolicy = 10,
    StaleAuthorityEpoch = 11,
    AlreadyConsumedOrSuperseded = 12,
}

public enum StateGuardKind : byte
{
    None = 0,
    NutritionDaysBelow = 1,
    BleedingOrInjuredAboveZero = 2,
    BedDeficitAboveZero = 3,
    ActiveFireAboveZero = 4,
    HostileThreatAbove = 5,
    BuildingMaterialsAtLeast = 6,
}

/// <summary>Canonical non-downgradable policy, capability, cost, and risk floor for a <see cref="CommandKind"/>.</summary>
public readonly record struct CanonicalCommandSpec(
    CommandKind Kind,
    PermissionCategory RequiredPermissions,
    ColonyCapabilityFlags RequiredCapabilities,
    MutationCostClass MinimumCostClass,
    bool IsIrreversibleEndgameAction,
    float MinimumRiskLevel);

/// <summary>
/// Authoritative command-kind policy registry enforced at BOTH proposal generation and execution boundaries.
/// Callers and custom HTN nodes may tighten requirements above canonical floors, but can NEVER downgrade
/// permissions, capabilities, irreversible-endgame flags, or risk levels for high-impact commands.
/// </summary>
public static class CommandPolicyRegistry
{
    public static bool IsDefinedCostClass(MutationCostClass costClass) =>
        (byte)costClass <= (byte)MutationCostClass.SpatialOrReachabilityQuery;

    public static bool IsDefinedDeliveryMode(CommandDeliverySemantics delivery) =>
        (byte)delivery <= (byte)CommandDeliverySemantics.ExecutableInObserverMode;

    public static bool IsDefinedStateGuardKind(StateGuardKind kind) =>
        (byte)kind <= (byte)StateGuardKind.BuildingMaterialsAtLeast;

    public static bool IsDefinedFeedbackOutcome(ActionFeedbackOutcome outcome) =>
        (byte)outcome <= (byte)ActionFeedbackOutcome.FailedRejectedByEngine;

    public static bool TryGetCanonicalSpec(
        CommandKind kind,
        WorkFocusTarget workFocus,
        out CanonicalCommandSpec spec)
    {
        if (!EnumValidation.IsActionCommandKind(kind) || !EnumValidation.IsDefinedWorkFocusTarget(workFocus))
        {
            spec = default;
            return false;
        }

        switch (kind)
        {
            case CommandKind.HoldSteadyRecovery:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.None,
                    MutationCostClass.ZeroMutationNoOp,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.00f);
                return true;

            case CommandKind.AdjustWorkPriorityFocus:
                if (workFocus == WorkFocusTarget.None)
                {
                    spec = default;
                    return false;
                }

                ColonyCapabilityFlags workCaps = workFocus == WorkFocusTarget.MaterialGathering
                    ? (ColonyCapabilityFlags.WorkPriorities | ColonyCapabilityFlags.MaterialGathering)
                    : ColonyCapabilityFlags.WorkPriorities;
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    workCaps,
                    MutationCostClass.LightweightO1Update,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.05f);
                return true;

            case CommandKind.EnsureMealProductionBill:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.ProductionBills,
                    MutationCostClass.LightweightO1Update,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.05f);
                return true;

            case CommandKind.ExpandAgricultureTarget:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.AgricultureZones,
                    MutationCostClass.SpatialOrReachabilityQuery,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.10f);
                return true;

            case CommandKind.BuildBasicShelterBeds:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.ConstructionBlueprints,
                    MutationCostClass.SpatialOrReachabilityQuery,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.10f);
                return true;

            case CommandKind.PrioritizeMedicalTending:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.MedicalTending,
                    MutationCostClass.LightweightO1Update,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.05f);
                return true;

            case CommandKind.ExtinguishCriticalFire:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.BasicDefense,
                    MutationCostClass.LightweightO1Update,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.10f);
                return true;

            case CommandKind.RouteCiviliansToSafeArea:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.AllowedAreas,
                    MutationCostClass.LightweightO1Update,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.05f);
                return true;

            case CommandKind.DraftDefensiveReadiness:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.BasicDefense,
                    MutationCostClass.LightweightO1Update,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.15f);
                return true;

            case CommandKind.BuildDefensivePerimeter:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.None,
                    ColonyCapabilityFlags.BasicDefense | ColonyCapabilityFlags.ConstructionBlueprints,
                    MutationCostClass.SpatialOrReachabilityQuery,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.15f);
                return true;

            case CommandKind.LaunchOffensiveExpedition:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.OffensiveOperations | PermissionCategory.Expeditions,
                    ColonyCapabilityFlags.Expeditions,
                    MutationCostClass.SpatialOrReachabilityQuery,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.55f);
                return true;

            case CommandKind.RelocateColonyEvacuation:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.Relocation | PermissionCategory.Expeditions,
                    ColonyCapabilityFlags.Relocation | ColonyCapabilityFlags.Expeditions,
                    MutationCostClass.LightweightO1Update,
                    IsIrreversibleEndgameAction: false,
                    MinimumRiskLevel: 0.65f);
                return true;

            case CommandKind.TriggerIrreversibleEndgame:
                spec = new CanonicalCommandSpec(
                    kind,
                    PermissionCategory.IrreversibleEndgameEvents,
                    ColonyCapabilityFlags.EndgameTriggers,
                    MutationCostClass.LightweightO1Update,
                    IsIrreversibleEndgameAction: true,
                    MinimumRiskLevel: 0.75f);
                return true;

            default:
                spec = default;
                return false;
        }
    }

    public static bool ValidateProposalEnvelope(in ProposedCommand command, out CanonicalCommandSpec canonical)
    {
        if (!command.Id.IsValid ||
            !EnumValidation.IsActiveDirectiveDomain(command.SourceDirective) ||
            !IsDefinedCostClass(command.CostClass) ||
            !IsDefinedDeliveryMode(command.DeliveryMode) ||
            !PolicyEvaluator.IsValidPermissionMask(command.RequiredPermissions) ||
            !PolicyEvaluator.IsValidCapabilityMask(command.RequiredCapabilities) ||
            command.TargetQuantity < 0 ||
            command.Signature.Kind != command.Kind ||
            string.IsNullOrWhiteSpace(command.LocalizationKey) ||
            !float.IsFinite(command.ActionRiskLevel) || command.ActionRiskLevel < 0.0f || command.ActionRiskLevel > 1.0f ||
            !float.IsFinite(command.UtilityScore) || command.UtilityScore < 0.0f || command.UtilityScore > 1.0f ||
            !TryGetCanonicalSpec(command.Kind, command.WorkFocus, out canonical))
        {
            canonical = default;
            return false;
        }

        // Reject any tampered or downgraded proposal whose metadata understates canonical requirements
        if ((command.RequiredPermissions & canonical.RequiredPermissions) != canonical.RequiredPermissions ||
            (command.RequiredCapabilities & canonical.RequiredCapabilities) != canonical.RequiredCapabilities ||
            (canonical.IsIrreversibleEndgameAction && !command.IsIrreversibleEndgameAction) ||
            (byte)command.CostClass < (byte)canonical.MinimumCostClass ||
            command.ActionRiskLevel + 1e-6f < canonical.MinimumRiskLevel)
        {
            return false;
        }

        return true;
    }
}

/// <summary>Compact state predicate re-checked on the main game thread before executing a proposal.</summary>
public readonly record struct ExpectedStateGuard(
    StateGuardKind Kind,
    float ThresholdValue)
{
    public static ExpectedStateGuard None => new(StateGuardKind.None, 0.0f);

    public bool IsWellFormed =>
        CommandPolicyRegistry.IsDefinedStateGuardKind(Kind) &&
        float.IsFinite(ThresholdValue);

    public bool Holds(in ColonyStateSnapshot snapshot)
    {
        if (!IsWellFormed)
        {
            return false;
        }

        long tick = snapshot.Header.GameTick;
        long maxStale = snapshot.Header.MaxMetricStalenessTicks;
        switch (Kind)
        {
            case StateGuardKind.None:
                return true;

            case StateGuardKind.NutritionDaysBelow:
                return snapshot.Resources.NutritionDaysRemaining.TryGetFresh(tick, maxStale, out float days, out _)
                    && days < ThresholdValue;

            case StateGuardKind.BleedingOrInjuredAboveZero:
                bool hasBleed = snapshot.Safety.LifeThreateningBleedingCount.TryGetFresh(tick, maxStale, out int bleed, out _) && bleed > 0;
                bool hasInj = snapshot.Safety.UntreatedInjuredCount.TryGetFresh(tick, maxStale, out int inj, out _) && inj > 0;
                return hasBleed || hasInj;

            case StateGuardKind.BedDeficitAboveZero:
                return snapshot.Population.LivingColonists.TryGetFresh(tick, maxStale, out int living, out _)
                    && snapshot.Infrastructure.EnclosedBedsCount.TryGetFresh(tick, maxStale, out int beds, out _)
                    && beds < living;

            case StateGuardKind.ActiveFireAboveZero:
                return snapshot.Safety.ActiveIndoorFiresCount.TryGetFresh(tick, maxStale, out int fires, out _)
                    && fires > 0;

            case StateGuardKind.HostileThreatAbove:
                return snapshot.Safety.ActiveHostileThreatRatio.TryGetFresh(tick, maxStale, out float threat, out _)
                    && threat > ThresholdValue;

            case StateGuardKind.BuildingMaterialsAtLeast:
                return snapshot.Resources.BuildingMaterialsAvailable.TryGetFresh(tick, maxStale, out int mats, out _)
                    && mats >= (int)ThresholdValue;

            default:
                return false;
        }
    }
}

/// <summary>
/// Precondition envelope attached to every <see cref="ProposedCommand"/> so the main-thread game adapter
/// rejects stale-world, stale-map, superseded-generation, stale-epoch, expired, tampered, or policy-revoked proposals fail-closed.
/// </summary>
public readonly record struct CommandPrecondition(
    WorldId ExpectedWorldId,
    MapId ExpectedMapId,
    SnapshotGeneration MinimumGeneration,
    SnapshotGeneration MaximumGeneration,
    AuthorityEpoch ExpectedAuthorityEpoch,
    AutonomyOperatingMode ExpectedOperatingMode,
    ProfileId ExpectedPrimaryProfile,
    long IssuedAtTick,
    long ExpiresAtTick,
    ExpectedStateGuard Guard)
{
    public PreconditionValidationStatus ValidateAtExecutionBoundary(
        in ProposedCommand command,
        in ColonyStateSnapshot liveSnapshot,
        in ColonyPolicyConfig livePolicy,
        in ManualOverrideState liveOverride,
        AuthorityEpoch liveAuthorityEpoch = default)
    {
        // 1. Validate proposal and precondition structural & canonical integrity first
        if (!CommandPolicyRegistry.ValidateProposalEnvelope(in command, out CanonicalCommandSpec canonical) ||
            !ExpectedWorldId.IsValid ||
            !ExpectedMapId.IsValid ||
            !MinimumGeneration.IsValid ||
            (MaximumGeneration.IsValid && MaximumGeneration.Value < MinimumGeneration.Value) ||
            !ExpectedAuthorityEpoch.IsValid ||
            !PolicyEvaluator.IsDefinedOperatingMode(ExpectedOperatingMode) ||
            !ExpectedPrimaryProfile.IsWellFormed ||
            IssuedAtTick < 0 ||
            ExpiresAtTick < IssuedAtTick ||
            !Guard.IsWellFormed)
        {
            return PreconditionValidationStatus.MalformedProposalOrPolicy;
        }

        if (!PolicyEvaluator.IsStructurallyValidOverride(in liveOverride))
        {
            return PreconditionValidationStatus.MalformedProposalOrPolicy;
        }

        if (!PolicyEvaluator.IsStructurallyValidPolicy(in livePolicy, out PolicyConstraintFlags policyErr))
        {
            return (policyErr & PolicyConstraintFlags.PermissionDenied) != 0
                ? PreconditionValidationStatus.PolicyOrPermissionRevoked
                : PreconditionValidationStatus.MalformedProposalOrPolicy;
        }

        if (command.DeliveryMode == CommandDeliverySemantics.AdvisorySuggestionOnly)
        {
            return PreconditionValidationStatus.AdvisoryOnlyNotExecutable;
        }

        if (liveAuthorityEpoch.IsValid && liveAuthorityEpoch != ExpectedAuthorityEpoch)
        {
            return PreconditionValidationStatus.StaleAuthorityEpoch;
        }

        if (!liveSnapshot.HasValidIdentity)
        {
            return PreconditionValidationStatus.InvalidSnapshotIdentity;
        }

        if (liveSnapshot.Header.WorldId != ExpectedWorldId)
        {
            return PreconditionValidationStatus.WorldMismatch;
        }

        if (liveSnapshot.Header.MapId != ExpectedMapId)
        {
            return PreconditionValidationStatus.MapMismatch;
        }

        if (liveSnapshot.Header.Generation.Value < MinimumGeneration.Value ||
            (MaximumGeneration.IsValid && liveSnapshot.Header.Generation.Value > MaximumGeneration.Value))
        {
            return PreconditionValidationStatus.StaleSnapshotGeneration;
        }

        if (liveSnapshot.Header.GameTick < IssuedAtTick || liveSnapshot.Header.GameTick > ExpiresAtTick)
        {
            return PreconditionValidationStatus.ExpiredProposalWindow;
        }

        // Reject if mode or primary profile changed since proposal issuance (even without liveAuthorityEpoch)
        if (livePolicy.Mode != ExpectedOperatingMode || livePolicy.PrimaryProfile != ExpectedPrimaryProfile)
        {
            return PreconditionValidationStatus.PolicyOrPermissionRevoked;
        }

        PermissionCategory effectivePermissions = command.RequiredPermissions | canonical.RequiredPermissions;
        ColonyCapabilityFlags effectiveCapabilities = command.RequiredCapabilities | canonical.RequiredCapabilities;
        bool effectiveEndgame = command.IsIrreversibleEndgameAction || canonical.IsIrreversibleEndgameAction;
        float effectiveRisk = Math.Max(command.ActionRiskLevel, canonical.MinimumRiskLevel);

        if (!liveSnapshot.HasCapabilities(effectiveCapabilities))
        {
            return PreconditionValidationStatus.RequiredCapabilityLost;
        }

        PolicyGateVerdict gate = PolicyEvaluator.EvaluateActionGate(
            in livePolicy,
            in liveOverride,
            in liveSnapshot,
            command.SourceDirective,
            effectivePermissions,
            effectiveCapabilities,
            effectiveEndgame,
            effectiveRisk);

        if (!gate.Allowed || gate.AdvisoryOnly)
        {
            return PreconditionValidationStatus.PolicyOrPermissionRevoked;
        }

        if (!Guard.Holds(in liveSnapshot))
        {
            return PreconditionValidationStatus.StateGuardNoLongerHolds;
        }

        return PreconditionValidationStatus.ValidForExecution;
    }
}

/// <summary>
/// Immutable value-type high-level command proposal emitted by <see cref="ColonyAutonomy.Core"/>.
/// Contains zero game-engine references and executes zero game state mutations inside Core.
/// </summary>
public readonly record struct ProposedCommand(
    CommandId Id,
    ActionSignatureKey Signature,
    DirectiveDomain SourceDirective,
    CommandKind Kind,
    WorkFocusTarget WorkFocus,
    int TargetQuantity,
    MutationCostClass CostClass,
    CommandDeliverySemantics DeliveryMode,
    PermissionCategory RequiredPermissions,
    ColonyCapabilityFlags RequiredCapabilities,
    bool IsIrreversibleEndgameAction,
    float ActionRiskLevel,
    bool IsExperimentalSessionTagged,
    float UtilityScore,
    string LocalizationKey,
    CommandPrecondition Precondition)
{
    public bool IsExecutableMutation =>
        DeliveryMode == CommandDeliverySemantics.ExecutableInObserverMode &&
        CostClass != MutationCostClass.ZeroMutationNoOp;
}

/// <summary>Feedback outcome returned by the game adapter (or synthetic harness) after validating/executing a proposal.</summary>
public enum ActionFeedbackOutcome : byte
{
    Succeeded = 0,
    FailedMissingResources = 1,
    FailedNoValidPlacement = 2,
    FailedCapabilityUnavailable = 3,
    FailedStalePrecondition = 4,
    FailedPermissionDenied = 5,
    FailedRejectedByEngine = 6,
}

/// <summary>Fail-closed rejection codes returned by <see cref="Engine.ColonyPlannerEngine.TryRecordCommandFeedback"/>.</summary>
public enum FeedbackRejectionReason : byte
{
    None = 0,
    MalformedFeedback = 1,
    PlannerInactiveOrStopped = 2,
    UnknownOrUnissuedCommand = 3,
    EvictedFromBoundedLedger = 4,
    StaleAuthorityOrWorld = 5,
    SignatureMismatch = 6,
    CommandNotConsumed = 7,
    DuplicateTerminalFeedback = 8,
    ExpiredFeedbackWindow = 9,
}

public readonly record struct ActionExecutionFeedback(
    CommandId CommandId,
    ActionSignatureKey Signature,
    ActionFeedbackOutcome Outcome,
    long ReportedAtTick)
{
    public static bool IsDefinedOutcome(ActionFeedbackOutcome outcome) =>
        (byte)outcome <= (byte)ActionFeedbackOutcome.FailedRejectedByEngine;
}
