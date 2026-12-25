using System;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Profiles;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Policy;

/// <summary>Four operating modes preserved from CA-001 Section 19.</summary>
public enum AutonomyOperatingMode : byte
{
    /// <summary>Ordinary manual RimWorld gameplay; zero proposals or mutations emitted.</summary>
    Classic = 0,
    /// <summary>Advisory/selected-subsystem mode; core proposals are emitted strictly as non-executing suggestions.</summary>
    Assisted = 1,
    /// <summary>Autonomous colony-level proposals within observer-configured permissions and conservative defaults.</summary>
    Observer = 2,
    /// <summary>Isolated experimental mode; explicitly tags sessions and implements zero gameplay cheats in Core.</summary>
    Experimenter = 3,
}

/// <summary>9-category observer permission matrix from CA-001 Section 19.5.</summary>
[Flags]
public enum PermissionCategory : uint
{
    None = 0U,
    Recruitment = 1U << 0,
    Trade = 1U << 1,
    Diplomacy = 1U << 2,
    Expeditions = 1U << 3,
    OffensiveOperations = 1U << 4,
    GeneticModification = 1U << 5,
    IdeologicalChanges = 1U << 6,
    Relocation = 1U << 7,
    IrreversibleEndgameEvents = 1U << 8,

    /// <summary>Conservative Observer defaults: high-impact and irreversible actions remain DENIED.</summary>
    ConservativeObserverDefaults = Recruitment | Trade | Diplomacy,

    AllKnownPermissions =
        Recruitment |
        Trade |
        Diplomacy |
        Expeditions |
        OffensiveOperations |
        GeneticModification |
        IdeologicalChanges |
        Relocation |
        IrreversibleEndgameEvents,
}

/// <summary>Bitmask of directive domains enabled for suggestions in <see cref="AutonomyOperatingMode.Assisted"/>.</summary>
[Flags]
public enum DirectiveDomainMask : uint
{
    None = 0U,
    MedicalCare = 1U << (int)DirectiveDomain.MedicalCare,
    BasicSafetyAndDefense = 1U << (int)DirectiveDomain.BasicSafetyAndDefense,
    FoodSecurity = 1U << (int)DirectiveDomain.FoodSecurity,
    ShelterAndBeds = 1U << (int)DirectiveDomain.ShelterAndBeds,
    OffensiveOperations = 1U << (int)DirectiveDomain.OffensiveOperations,
    EndgameActivation = 1U << (int)DirectiveDomain.EndgameActivation,
    IdleAndRecovery = 1U << (int)DirectiveDomain.IdleAndRecovery,

    AllCoreSurvival = MedicalCare | BasicSafetyAndDefense | FoodSecurity | ShelterAndBeds | IdleAndRecovery,
    All = AllCoreSurvival | OffensiveOperations | EndgameActivation,
}

/// <summary>Structured bitmask recorded in DecisionRecord to explain active policy constraints.</summary>
[Flags]
public enum PolicyConstraintFlags : uint
{
    None = 0U,
    ClassicModeInactive = 1U << 0,
    AssistedModeAdvisoryOnly = 1U << 1,
    ExperimenterIsolationTagged = 1U << 2,
    PausedOrEmergencyStopped = 1U << 3,
    ManualDomainOverrideActive = 1U << 4,
    PermissionDenied = 1U << 5,
    IrreversibleEndgameHardGate = 1U << 6,
    MissingRuntimeCapability = 1U << 7,
    PopulationCeilingReached = 1U << 8,
    RiskToleranceExceeded = 1U << 9,
    InvalidPolicyConfiguration = 1U << 10,
    UnimplementedProfileUnavailable = 1U << 11,
}

/// <summary>Observer policy and permission configuration evaluated prior to emitting or executing any proposal.</summary>
public readonly record struct ColonyPolicyConfig(
    AutonomyOperatingMode Mode,
    ProfileId PrimaryProfile,
    ProfileId SecondaryProfile,
    float SecondaryProfileBlendWeight,
    ObjectiveId TerminalObjective,
    PermissionCategory GrantedPermissions,
    DirectiveDomainMask AssistedEnabledDomains,
    float RiskTolerance,
    int TargetPopulation,
    int DeviceSafePopulationCap,
    bool ExplicitExperimenterOptIn)
{
    public static ColonyPolicyConfig CreateClassicDefaults() => new(
        Mode: AutonomyOperatingMode.Classic,
        PrimaryProfile: ProfileId.None,
        SecondaryProfile: ProfileId.None,
        SecondaryProfileBlendWeight: 0.0f,
        TerminalObjective: ObjectiveId.None,
        GrantedPermissions: PermissionCategory.None,
        AssistedEnabledDomains: DirectiveDomainMask.None,
        RiskTolerance: 0.20f,
        TargetPopulation: 12,
        DeviceSafePopulationCap: 30,
        ExplicitExperimenterOptIn: false);

    public static ColonyPolicyConfig CreateConservativeObserverDefaults(
        ProfileId? primaryProfile = null,
        ObjectiveId? terminalObjective = null) => new(
        Mode: AutonomyOperatingMode.Observer,
        PrimaryProfile: primaryProfile ?? ProfileId.Survival,
        SecondaryProfile: ProfileId.None,
        SecondaryProfileBlendWeight: 0.0f,
        TerminalObjective: terminalObjective ?? ObjectiveId.IndefiniteDevelopment,
        GrantedPermissions: PermissionCategory.ConservativeObserverDefaults,
        AssistedEnabledDomains: DirectiveDomainMask.AllCoreSurvival,
        RiskTolerance: 0.25f,
        TargetPopulation: 12,
        DeviceSafePopulationCap: 30,
        ExplicitExperimenterOptIn: false);

    public ColonyPolicyConfig ValidateAndClamp()
    {
        if (!PolicyEvaluator.IsDefinedOperatingMode(Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(Mode), $"Undefined AutonomyOperatingMode '{Mode}'.");
        }

        if (!PrimaryProfile.IsWellFormed)
        {
            throw new ArgumentException("PrimaryProfile must be an explicitly constructed ProfileId.", nameof(PrimaryProfile));
        }

        if (!SecondaryProfile.IsWellFormed)
        {
            throw new ArgumentException("SecondaryProfile must be an explicitly constructed ProfileId.", nameof(SecondaryProfile));
        }

        if (!TerminalObjective.IsWellFormed)
        {
            throw new ArgumentException("TerminalObjective must be an explicitly constructed ObjectiveId.", nameof(TerminalObjective));
        }

        if (Mode != AutonomyOperatingMode.Classic && PrimaryProfile.IsNone)
        {
            throw new InvalidOperationException("Active autonomy modes (Assisted, Observer, Experimenter) require an explicit PrimaryProfile.");
        }

        if (!PolicyEvaluator.IsValidPermissionMask(GrantedPermissions))
        {
            throw new ArgumentOutOfRangeException(nameof(GrantedPermissions), "GrantedPermissions contains undefined flag bits.");
        }

        if (!PolicyEvaluator.IsValidDomainMask(AssistedEnabledDomains))
        {
            throw new ArgumentOutOfRangeException(nameof(AssistedEnabledDomains), "AssistedEnabledDomains contains undefined flag bits.");
        }

        if (!float.IsFinite(RiskTolerance) || RiskTolerance < 0.0f || RiskTolerance > 1.0f)
        {
            throw new ArgumentOutOfRangeException(nameof(RiskTolerance), "RiskTolerance must be finite and within [0.0, 1.0].");
        }

        if (!float.IsFinite(SecondaryProfileBlendWeight) || SecondaryProfileBlendWeight < 0.0f || SecondaryProfileBlendWeight > 0.5f)
        {
            throw new ArgumentOutOfRangeException(nameof(SecondaryProfileBlendWeight), "SecondaryProfileBlendWeight must be finite and within [0.0, 0.5].");
        }

        if (TargetPopulation < 1 || DeviceSafePopulationCap < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(TargetPopulation), "Population bounds must be >= 1.");
        }

        if (Mode == AutonomyOperatingMode.Experimenter && !ExplicitExperimenterOptIn)
        {
            throw new InvalidOperationException("Experimenter mode requires ExplicitExperimenterOptIn = true.");
        }

        return this with
        {
            SecondaryProfileBlendWeight = SecondaryProfile.IsNone ? 0.0f : SecondaryProfileBlendWeight,
        };
    }

    public bool HasPermission(PermissionCategory required) =>
        PolicyEvaluator.IsValidPermissionMask(GrantedPermissions) &&
        PolicyEvaluator.IsValidPermissionMask(required) &&
        (GrantedPermissions & required) == required;
}

/// <summary>Tracks player pause, emergency stop, and per-domain manual overrides.</summary>
public readonly record struct ManualOverrideState(
    bool IsPausedByPlayer,
    bool IsEmergencyStopped,
    DirectiveDomainMask OverriddenDomains,
    long OverrideExpiresAtTick)
{
    public static ManualOverrideState None => new(false, false, DirectiveDomainMask.None, -1L);

    public ManualOverrideState Validate()
    {
        if (!PolicyEvaluator.IsValidDomainMask(OverriddenDomains))
        {
            throw new ArgumentOutOfRangeException(nameof(OverriddenDomains), "OverriddenDomains contains undefined flag bits.");
        }

        if (OverrideExpiresAtTick < -1L)
        {
            throw new ArgumentOutOfRangeException(nameof(OverrideExpiresAtTick), "OverrideExpiresAtTick must be >= -1.");
        }

        return this;
    }

    public bool IsDomainOverridden(DirectiveDomain domain, long currentTick)
    {
        if (!EnumValidation.IsActiveDirectiveDomain(domain))
        {
            return true;
        }

        if (!PolicyEvaluator.IsValidDomainMask(OverriddenDomains) || OverrideExpiresAtTick < -1L)
        {
            return true;
        }

        if (OverrideExpiresAtTick >= 0 && currentTick >= OverrideExpiresAtTick)
        {
            return false;
        }

        DirectiveDomainMask bit = (DirectiveDomainMask)(1U << (int)domain);
        return (OverriddenDomains & bit) != 0;
    }
}

public readonly record struct PolicyGateVerdict(
    bool Allowed,
    bool AdvisoryOnly,
    PolicyConstraintFlags Constraints);

/// <summary>
/// Pure fail-closed policy &amp; permission gate evaluator.
/// Rejects malformed enums/masks/risk values directly and guarantees that emergencies NEVER bypass explicit user permission denials.
/// </summary>
public static class PolicyEvaluator
{
    public static bool IsDefinedOperatingMode(AutonomyOperatingMode mode) =>
        (byte)mode <= (byte)AutonomyOperatingMode.Experimenter;

    public static bool IsValidPermissionMask(PermissionCategory mask) =>
        (mask & ~PermissionCategory.AllKnownPermissions) == 0U;

    public static bool IsValidDomainMask(DirectiveDomainMask mask) =>
        (mask & ~DirectiveDomainMask.All) == 0U;

    public static bool IsValidCapabilityMask(ColonyCapabilityFlags mask) =>
        (mask & ~ColonyCapabilityFlags.AllKnownCapabilities) == 0UL;

    public static bool IsStructurallyValidOverride(in ManualOverrideState manualOverride) =>
        IsValidDomainMask(manualOverride.OverriddenDomains) &&
        manualOverride.OverrideExpiresAtTick >= -1L;

    public static bool IsStructurallyValidPolicy(in ColonyPolicyConfig policy, out PolicyConstraintFlags errorFlags)
    {
        errorFlags = PolicyConstraintFlags.None;

        if (!IsDefinedOperatingMode(policy.Mode) ||
            !policy.PrimaryProfile.IsWellFormed ||
            !policy.SecondaryProfile.IsWellFormed ||
            !policy.TerminalObjective.IsWellFormed ||
            !IsValidPermissionMask(policy.GrantedPermissions) ||
            !IsValidDomainMask(policy.AssistedEnabledDomains) ||
            !float.IsFinite(policy.RiskTolerance) || policy.RiskTolerance < 0.0f || policy.RiskTolerance > 1.0f ||
            !float.IsFinite(policy.SecondaryProfileBlendWeight) || policy.SecondaryProfileBlendWeight < 0.0f || policy.SecondaryProfileBlendWeight > 0.5f ||
            policy.TargetPopulation < 1 ||
            policy.DeviceSafePopulationCap < 1)
        {
            errorFlags = PolicyConstraintFlags.InvalidPolicyConfiguration;
            return false;
        }

        if (policy.Mode != AutonomyOperatingMode.Classic && policy.PrimaryProfile.IsNone)
        {
            errorFlags = PolicyConstraintFlags.InvalidPolicyConfiguration;
            return false;
        }

        if (policy.Mode == AutonomyOperatingMode.Experimenter && !policy.ExplicitExperimenterOptIn)
        {
            errorFlags = PolicyConstraintFlags.InvalidPolicyConfiguration | PolicyConstraintFlags.PermissionDenied;
            return false;
        }

        return true;
    }

    public static PolicyGateVerdict EvaluateActionGate(
        in ColonyPolicyConfig policy,
        in ManualOverrideState manualOverride,
        in ColonyStateSnapshot snapshot,
        DirectiveDomain domain,
        PermissionCategory requiredPermissions,
        ColonyCapabilityFlags requiredCapabilities,
        bool isIrreversibleEndgameAction,
        float actionRiskLevel = 0.0f)
    {
        // 1. Fail-closed structural validation of all caller-supplied enum, bitmask, and risk parameters
        if (!IsStructurallyValidPolicy(in policy, out PolicyConstraintFlags policyErr))
        {
            return new PolicyGateVerdict(false, false, policyErr);
        }

        if (!IsStructurallyValidOverride(in manualOverride) ||
            !EnumValidation.IsActiveDirectiveDomain(domain) ||
            !IsValidPermissionMask(requiredPermissions) ||
            !IsValidCapabilityMask(requiredCapabilities) ||
            !snapshot.HasValidCapabilityMask)
        {
            return new PolicyGateVerdict(false, false, PolicyConstraintFlags.InvalidPolicyConfiguration);
        }

        if (!float.IsFinite(actionRiskLevel) || actionRiskLevel < 0.0f || actionRiskLevel > 1.0f)
        {
            return new PolicyGateVerdict(
                false,
                false,
                PolicyConstraintFlags.InvalidPolicyConfiguration | PolicyConstraintFlags.RiskToleranceExceeded);
        }

        PolicyConstraintFlags flags = PolicyConstraintFlags.None;

        if (policy.Mode == AutonomyOperatingMode.Experimenter)
        {
            flags |= PolicyConstraintFlags.ExperimenterIsolationTagged;
        }

        if (policy.Mode == AutonomyOperatingMode.Classic)
        {
            return new PolicyGateVerdict(false, false, flags | PolicyConstraintFlags.ClassicModeInactive);
        }

        bool advisoryOnly = policy.Mode == AutonomyOperatingMode.Assisted;
        if (advisoryOnly)
        {
            flags |= PolicyConstraintFlags.AssistedModeAdvisoryOnly;
        }

        if (manualOverride.IsPausedByPlayer || manualOverride.IsEmergencyStopped)
        {
            return new PolicyGateVerdict(false, false, flags | PolicyConstraintFlags.PausedOrEmergencyStopped);
        }

        if (manualOverride.IsDomainOverridden(domain, snapshot.Header.GameTick))
        {
            return new PolicyGateVerdict(false, false, flags | PolicyConstraintFlags.ManualDomainOverrideActive);
        }

        if (advisoryOnly)
        {
            DirectiveDomainMask bit = (DirectiveDomainMask)(1U << (int)domain);
            if ((policy.AssistedEnabledDomains & bit) == 0)
            {
                return new PolicyGateVerdict(false, true, flags | PolicyConstraintFlags.ManualDomainOverrideActive);
            }
        }

        // 2. Accumulate all capability, profile-availability, permission, endgame, and risk violations fail-closed
        PolicyConstraintFlags violations = PolicyConstraintFlags.None;

        if (domain != DirectiveDomain.IdleAndRecovery)
        {
            ProfileAvailabilityStatus primaryStatus = StrategicProfileCatalog.EvaluateAvailability(policy.PrimaryProfile, snapshot.Capabilities);
            if (primaryStatus == ProfileAvailabilityStatus.MissingRequiredDlc)
            {
                violations |= PolicyConstraintFlags.MissingRuntimeCapability;
            }

            if (!StrategicProfileCatalog.IsOperationalInCore(policy.PrimaryProfile))
            {
                violations |= PolicyConstraintFlags.UnimplementedProfileUnavailable;
            }

            if (!policy.SecondaryProfile.IsNone && policy.SecondaryProfileBlendWeight > 0.0f)
            {
                ProfileAvailabilityStatus secondaryStatus = StrategicProfileCatalog.EvaluateAvailability(policy.SecondaryProfile, snapshot.Capabilities);
                if (secondaryStatus == ProfileAvailabilityStatus.MissingRequiredDlc)
                {
                    violations |= PolicyConstraintFlags.MissingRuntimeCapability;
                }

                if (!StrategicProfileCatalog.IsOperationalInCore(policy.SecondaryProfile))
                {
                    violations |= PolicyConstraintFlags.UnimplementedProfileUnavailable;
                }
            }
        }

        if (!snapshot.HasCapabilities(requiredCapabilities))
        {
            violations |= PolicyConstraintFlags.MissingRuntimeCapability;
        }

        // Hard invariant: neither routine directives NOR emergency T0 interrupts may override denied permissions
        // or the irreversible endgame authorization gate.
        if (isIrreversibleEndgameAction && !policy.HasPermission(PermissionCategory.IrreversibleEndgameEvents))
        {
            violations |= PolicyConstraintFlags.PermissionDenied | PolicyConstraintFlags.IrreversibleEndgameHardGate;
        }

        if (requiredPermissions != PermissionCategory.None && !policy.HasPermission(requiredPermissions))
        {
            violations |= PolicyConstraintFlags.PermissionDenied;
        }

        if (actionRiskLevel > policy.RiskTolerance + 1e-6f)
        {
            violations |= PolicyConstraintFlags.RiskToleranceExceeded;
        }

        if (violations != PolicyConstraintFlags.None)
        {
            return new PolicyGateVerdict(false, advisoryOnly, flags | violations);
        }

        return new PolicyGateVerdict(true, advisoryOnly, flags);
    }
}
