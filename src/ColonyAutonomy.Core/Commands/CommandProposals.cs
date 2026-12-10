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

/// <summary>Compact state predicate re-checked on the main game thread before executing a proposal.</summary>
public readonly record struct ExpectedStateGuard(
    StateGuardKind Kind,
    float ThresholdValue)
{
    public static ExpectedStateGuard None => new(StateGuardKind.None, 0.0f);

    public bool Holds(in ColonyStateSnapshot snapshot)
    {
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
/// rejects stale-world, stale-map, superseded-generation, expired, or policy-revoked proposals fail-closed.
/// </summary>
public readonly record struct CommandPrecondition(
    WorldId ExpectedWorldId,
    MapId ExpectedMapId,
    SnapshotGeneration MinimumGeneration,
    SnapshotGeneration MaximumGeneration,
    long IssuedAtTick,
    long ExpiresAtTick,
    ExpectedStateGuard Guard)
{
    public PreconditionValidationStatus ValidateAtExecutionBoundary(
        in ProposedCommand command,
        in ColonyStateSnapshot liveSnapshot,
        in ColonyPolicyConfig livePolicy,
        in ManualOverrideState liveOverride)
    {
        if (command.DeliveryMode == CommandDeliverySemantics.AdvisorySuggestionOnly)
        {
            return PreconditionValidationStatus.AdvisoryOnlyNotExecutable;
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

        if (!liveSnapshot.HasCapabilities(command.RequiredCapabilities))
        {
            return PreconditionValidationStatus.RequiredCapabilityLost;
        }

        PolicyGateVerdict gate = PolicyEvaluator.EvaluateActionGate(
            in livePolicy,
            in liveOverride,
            in liveSnapshot,
            command.SourceDirective,
            command.RequiredPermissions,
            command.RequiredCapabilities,
            command.IsIrreversibleEndgameAction);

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

public readonly record struct ActionExecutionFeedback(
    CommandId CommandId,
    ActionSignatureKey Signature,
    ActionFeedbackOutcome Outcome,
    long ReportedAtTick);
