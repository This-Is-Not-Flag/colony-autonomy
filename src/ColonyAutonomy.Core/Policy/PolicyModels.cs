using System;
using ColonyAutonomy.Core.Primitives;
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
}

/// <summary>Observer policy and permission configuration evaluated prior to emitting any proposal.</summary>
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
        if (!float.IsFinite(RiskTolerance))
        {
            throw new ArgumentOutOfRangeException(nameof(RiskTolerance), "RiskTolerance must be finite.");
        }

        if (!float.IsFinite(SecondaryProfileBlendWeight))
        {
            throw new ArgumentOutOfRangeException(nameof(SecondaryProfileBlendWeight), "SecondaryProfileBlendWeight must be finite.");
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
            RiskTolerance = Math.Clamp(RiskTolerance, 0.0f, 1.0f),
            SecondaryProfileBlendWeight = SecondaryProfile.IsNone ? 0.0f : Math.Clamp(SecondaryProfileBlendWeight, 0.0f, 0.5f),
        };
    }

    public bool HasPermission(PermissionCategory required) =>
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

    public bool IsDomainOverridden(DirectiveDomain domain, long currentTick)
    {
        if (domain == DirectiveDomain.None)
        {
            return false;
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
/// Pure policy &amp; permission gate evaluator.
/// Enforces conservative defaults and guarantees that emergencies NEVER bypass explicit user permission denials.
/// </summary>
public static class PolicyEvaluator
{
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
        PolicyConstraintFlags flags = PolicyConstraintFlags.None;

        if (policy.Mode == AutonomyOperatingMode.Experimenter)
        {
            flags |= PolicyConstraintFlags.ExperimenterIsolationTagged;
        }

        if (policy.Mode == AutonomyOperatingMode.Classic)
        {
            return new PolicyGateVerdict(false, false, flags | PolicyConstraintFlags.ClassicModeInactive);
        }

        if (manualOverride.IsPausedByPlayer || manualOverride.IsEmergencyStopped)
        {
            return new PolicyGateVerdict(false, false, flags | PolicyConstraintFlags.PausedOrEmergencyStopped);
        }

        if (manualOverride.IsDomainOverridden(domain, snapshot.Header.GameTick))
        {
            return new PolicyGateVerdict(false, false, flags | PolicyConstraintFlags.ManualDomainOverrideActive);
        }

        if (policy.Mode == AutonomyOperatingMode.Assisted)
        {
            flags |= PolicyConstraintFlags.AssistedModeAdvisoryOnly;
            DirectiveDomainMask bit = (DirectiveDomainMask)(1U << (int)domain);
            if ((policy.AssistedEnabledDomains & bit) == 0)
            {
                return new PolicyGateVerdict(false, true, flags | PolicyConstraintFlags.ManualDomainOverrideActive);
            }
        }

        if (!snapshot.HasCapabilities(requiredCapabilities))
        {
            return new PolicyGateVerdict(false, policy.Mode == AutonomyOperatingMode.Assisted, flags | PolicyConstraintFlags.MissingRuntimeCapability);
        }

        // Hard invariant: neither routine directives NOR emergency T0 interrupts may override denied permissions
        // or the irreversible endgame authorization gate.
        if (isIrreversibleEndgameAction && !policy.HasPermission(PermissionCategory.IrreversibleEndgameEvents))
        {
            return new PolicyGateVerdict(
                false,
                policy.Mode == AutonomyOperatingMode.Assisted,
                flags | PolicyConstraintFlags.PermissionDenied | PolicyConstraintFlags.IrreversibleEndgameHardGate);
        }

        if (requiredPermissions != PermissionCategory.None && !policy.HasPermission(requiredPermissions))
        {
            return new PolicyGateVerdict(
                false,
                policy.Mode == AutonomyOperatingMode.Assisted,
                flags | PolicyConstraintFlags.PermissionDenied);
        }

        if (float.IsFinite(actionRiskLevel) && actionRiskLevel > policy.RiskTolerance + 1e-6f)
        {
            return new PolicyGateVerdict(
                false,
                policy.Mode == AutonomyOperatingMode.Assisted,
                flags | PolicyConstraintFlags.RiskToleranceExceeded);
        }

        bool advisoryOnly = policy.Mode == AutonomyOperatingMode.Assisted;
        return new PolicyGateVerdict(true, advisoryOnly, flags);
    }
}
