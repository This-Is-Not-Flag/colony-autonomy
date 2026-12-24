using System;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Profiles;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Scoring;

public enum ResponseCurveKind : byte
{
    Linear = 0,
    Power = 1,
    Logistic = 2,
    PiecewiseThreshold = 3,
}

/// <summary>
/// Pure normalized <c>[0.0 .. 1.0]</c> response curve evaluator.
/// Rejects or fails closed on <c>NaN</c> and <c>Infinity</c> inputs so non-finite floats never corrupt utility ordering.
/// </summary>
public readonly record struct ResponseCurve(
    ResponseCurveKind Kind,
    float MinInput,
    float MaxInput,
    float Parameter,
    bool Invert)
{
    public bool TryEvaluate(float rawInput, out float normalizedScore)
    {
        if ((byte)Kind > (byte)ResponseCurveKind.PiecewiseThreshold ||
            !float.IsFinite(rawInput) || !float.IsFinite(MinInput) || !float.IsFinite(MaxInput) ||
            !float.IsFinite(Parameter) || MaxInput <= MinInput)
        {
            normalizedScore = 0.0f;
            return false;
        }

        float t = Math.Clamp((rawInput - MinInput) / (MaxInput - MinInput), 0.0f, 1.0f);
        float y = Kind switch
        {
            ResponseCurveKind.Linear => t,
            ResponseCurveKind.Power => MathF.Pow(t, Math.Clamp(Parameter, 0.05f, 10.0f)),
            ResponseCurveKind.Logistic => EvaluateNormalizedLogistic(t, Math.Clamp(Parameter, 1.0f, 20.0f)),
            ResponseCurveKind.PiecewiseThreshold => t >= Math.Clamp(Parameter, 0.0f, 1.0f) ? 1.0f : (t * 0.25f),
            _ => t,
        };

        if (Invert)
        {
            y = 1.0f - y;
        }

        normalizedScore = float.IsFinite(y) ? Math.Clamp(y, 0.0f, 1.0f) : 0.0f;
        return true;
    }

    private static float EvaluateNormalizedLogistic(float t, float steepness)
    {
        float raw = 1.0f / (1.0f + MathF.Exp(-steepness * (t - 0.5f)));
        float lo = 1.0f / (1.0f + MathF.Exp(-steepness * -0.5f));
        float hi = 1.0f / (1.0f + MathF.Exp(-steepness * 0.5f));
        return Math.Clamp((raw - lo) / (hi - lo), 0.0f, 1.0f);
    }
}

/// <summary>Declarative metadata, hysteresis deadband, commitment window, canonical risk floor, and tie-break rank for a directive.</summary>
public readonly record struct DirectiveSpecification(
    DirectiveDomain Domain,
    int TieBreakPriorityRank,
    float EnterUtilityThreshold,
    float ExitUtilityThreshold,
    float ActiveHysteresisBonus,
    int MinimumCommitmentTicks,
    PermissionCategory RequiredPermissions,
    ColonyCapabilityFlags RequiredCapabilities,
    bool IsIrreversibleEndgame,
    float MinimumRiskLevel,
    string DirectiveLocalizationKey,
    string DefaultReasonKey);

public readonly record struct ScoredDirectiveCandidate(
    DirectiveDomain Domain,
    int TieBreakPriorityRank,
    float RawNeedUrgency,
    float ProfileWeight,
    float EffectiveUtilityScore,
    float PrimaryMetricValue,
    bool IsEligible,
    bool BlockedByPermission,
    bool BlockedByCapability,
    bool BlockedByUnknownOrStaleMetric,
    PolicyConstraintFlags Constraints,
    string ReasonLocalizationKey);

public readonly record struct ActiveDirectiveCommitment(
    DirectiveDomain Domain,
    long CommittedAtTick,
    long CommittedUntilTick)
{
    public static ActiveDirectiveCommitment None => new(DirectiveDomain.None, -1L, -1L);
    public bool IsActive => Domain != DirectiveDomain.None;
}

/// <summary>
/// Data-driven normalized Utility AI scorer with hysteresis deadbands, minimum commitment cooldowns,
/// policy/capability pre-filtering, contradiction detection, and deterministic tie-breaking.
/// </summary>
public sealed class UtilityScorer
{
    private const float TieEpsilon = 1e-6f;
    private const float EmergencyPreemptThreshold = 0.85f;

    private static readonly DirectiveSpecification[] Specifications =
    [
        new(
            Domain: DirectiveDomain.MedicalCare,
            TieBreakPriorityRank: 1,
            EnterUtilityThreshold: 0.30f,
            ExitUtilityThreshold: 0.10f,
            ActiveHysteresisBonus: 0.06f,
            MinimumCommitmentTicks: 180,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.MedicalTending,
            IsIrreversibleEndgame: false,
            MinimumRiskLevel: 0.05f,
            DirectiveLocalizationKey: "CA.Directive.MedicalCare",
            DefaultReasonKey: "CA.Explain.Reason.MedicalNeed"),
        new(
            Domain: DirectiveDomain.BasicSafetyAndDefense,
            TieBreakPriorityRank: 2,
            EnterUtilityThreshold: 0.28f,
            ExitUtilityThreshold: 0.15f,
            ActiveHysteresisBonus: 0.05f,
            MinimumCommitmentTicks: 250,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.BasicDefense,
            IsIrreversibleEndgame: false,
            MinimumRiskLevel: 0.05f,
            DirectiveLocalizationKey: "CA.Directive.BasicSafetyAndDefense",
            DefaultReasonKey: "CA.Explain.Reason.SafetyOrThreat"),
        new(
            Domain: DirectiveDomain.FoodSecurity,
            TieBreakPriorityRank: 3,
            EnterUtilityThreshold: 0.25f,
            ExitUtilityThreshold: 0.12f,
            ActiveHysteresisBonus: 0.08f,
            MinimumCommitmentTicks: 500,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.WorkPriorities,
            IsIrreversibleEndgame: false,
            MinimumRiskLevel: 0.05f,
            DirectiveLocalizationKey: "CA.Directive.FoodSecurity",
            DefaultReasonKey: "CA.Explain.Reason.LowNutritionReserve"),
        new(
            Domain: DirectiveDomain.ShelterAndBeds,
            TieBreakPriorityRank: 4,
            EnterUtilityThreshold: 0.24f,
            ExitUtilityThreshold: 0.08f,
            ActiveHysteresisBonus: 0.06f,
            MinimumCommitmentTicks: 500,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.WorkPriorities,
            IsIrreversibleEndgame: false,
            MinimumRiskLevel: 0.05f,
            DirectiveLocalizationKey: "CA.Directive.ShelterAndBeds",
            DefaultReasonKey: "CA.Explain.Reason.BedOrShelterDeficit"),
        new(
            Domain: DirectiveDomain.OffensiveOperations,
            TieBreakPriorityRank: 5,
            EnterUtilityThreshold: 0.35f,
            ExitUtilityThreshold: 0.20f,
            ActiveHysteresisBonus: 0.04f,
            MinimumCommitmentTicks: 1000,
            RequiredPermissions: PermissionCategory.OffensiveOperations | PermissionCategory.Expeditions,
            RequiredCapabilities: ColonyCapabilityFlags.Expeditions,
            IsIrreversibleEndgame: false,
            MinimumRiskLevel: 0.55f,
            DirectiveLocalizationKey: "CA.Directive.OffensiveOperations",
            DefaultReasonKey: "CA.Explain.Reason.OffensiveReadinessSurplus"),
        new(
            Domain: DirectiveDomain.EndgameActivation,
            TieBreakPriorityRank: 6,
            EnterUtilityThreshold: 0.50f,
            ExitUtilityThreshold: 0.30f,
            ActiveHysteresisBonus: 0.02f,
            MinimumCommitmentTicks: 1000,
            RequiredPermissions: PermissionCategory.IrreversibleEndgameEvents,
            RequiredCapabilities: ColonyCapabilityFlags.EndgameTriggers,
            IsIrreversibleEndgame: true,
            MinimumRiskLevel: 0.75f,
            DirectiveLocalizationKey: "CA.Directive.EndgameActivation",
            DefaultReasonKey: "CA.Explain.Reason.EndgameReady"),
        new(
            Domain: DirectiveDomain.IdleAndRecovery,
            TieBreakPriorityRank: 7,
            EnterUtilityThreshold: 0.01f,
            ExitUtilityThreshold: 0.00f,
            ActiveHysteresisBonus: 0.01f,
            MinimumCommitmentTicks: 0,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.None,
            IsIrreversibleEndgame: false,
            MinimumRiskLevel: 0.00f,
            DirectiveLocalizationKey: "CA.Directive.IdleAndRecovery",
            DefaultReasonKey: "CA.Explain.Reason.ColonyStableHoldSteady"),
    ];

    public static int DirectiveCount => Specifications.Length;

    public static DirectiveSpecification GetSpecification(DirectiveDomain domain)
    {
        for (int i = 0; i < Specifications.Length; i++)
        {
            if (Specifications[i].Domain == domain)
            {
                return Specifications[i];
            }
        }

        return Specifications[^1];
    }

    /// <summary>
    /// Scores all directives into a caller-supplied buffer (<c>Length &gt;= DirectiveCount</c>) without heap allocations,
    /// returning the deterministically selected winner and top rejected alternative.
    /// </summary>
    public void EvaluateDirectives(
        in ColonyStateSnapshot snapshot,
        in ColonyPolicyConfig policy,
        in ManualOverrideState manualOverride,
        ColonyCrisisFlags activeCrises,
        in ActiveDirectiveCommitment currentCommitment,
        IStrategicDirectiveWeightProvider? customWeightProvider,
        Span<ScoredDirectiveCandidate> destination,
        out ScoredDirectiveCandidate winner,
        out ScoredDirectiveCandidate topRejected,
        out bool policyContradictionDetected,
        out bool staleOrUnknownMetricEncountered)
    {
        if (destination.Length < Specifications.Length)
        {
            throw new ArgumentException($"Destination buffer must hold at least {Specifications.Length} candidates.", nameof(destination));
        }

        policyContradictionDetected = false;
        staleOrUnknownMetricEncountered = false;

        ProfileAvailabilityStatus primaryAvailability = StrategicProfileCatalog.EvaluateAvailability(policy.PrimaryProfile, snapshot.Capabilities);
        bool primaryMissingDlc = primaryAvailability == ProfileAvailabilityStatus.MissingRequiredDlc;
        bool primaryUnimplemented = primaryAvailability == ProfileAvailabilityStatus.UnimplementedPlaceholder ||
                                    (!StrategicProfileCatalog.IsOperationalInCore(policy.PrimaryProfile) && !policy.PrimaryProfile.IsNone);
        if (primaryMissingDlc || primaryUnimplemented)
        {
            policyContradictionDetected = true;
        }

        for (int i = 0; i < Specifications.Length; i++)
        {
            ref readonly DirectiveSpecification spec = ref Specifications[i];
            bool unimplementedBlocked = false;
            bool missingDlcBlocked = false;

            float weight = customWeightProvider is not null
                ? customWeightProvider.GetDomainWeight(spec.Domain, in policy, in snapshot)
                : StrategicProfileCatalog.EvaluateBlendedWeight(
                    spec.Domain,
                    in policy,
                    snapshot.Capabilities,
                    out unimplementedBlocked,
                    out missingDlcBlocked);

            if (unimplementedBlocked || missingDlcBlocked)
            {
                policyContradictionDetected = true;
            }

            if (!float.IsFinite(weight) || weight < 0.0f)
            {
                weight = 0.0f;
            }

            bool metricOk = TryMeasureDomainNeed(
                spec.Domain,
                in snapshot,
                in policy,
                activeCrises,
                out float rawUrgency,
                out float primaryMetric,
                out string reasonKey);

            if (!metricOk && spec.Domain != DirectiveDomain.IdleAndRecovery)
            {
                staleOrUnknownMetricEncountered = true;
            }

            PolicyGateVerdict gate = PolicyEvaluator.EvaluateActionGate(
                in policy,
                in manualOverride,
                in snapshot,
                spec.Domain,
                spec.RequiredPermissions,
                spec.RequiredCapabilities,
                spec.IsIrreversibleEndgame,
                spec.MinimumRiskLevel);

            if (primaryMissingDlc && spec.Domain != DirectiveDomain.IdleAndRecovery)
            {
                gate = new PolicyGateVerdict(
                    false,
                    gate.AdvisoryOnly,
                    gate.Constraints | PolicyConstraintFlags.MissingRuntimeCapability);
            }

            if ((primaryUnimplemented || unimplementedBlocked) && spec.Domain != DirectiveDomain.IdleAndRecovery)
            {
                reasonKey = "CA.Explain.Reason.ProfileUnimplementedInCore";
                gate = new PolicyGateVerdict(
                    false,
                    gate.AdvisoryOnly,
                    gate.Constraints | PolicyConstraintFlags.UnimplementedProfileUnavailable);
            }

            bool blockedByPerm = (gate.Constraints & PermissionCategoryToConstraintFlag(gate.Constraints)) != 0;
            bool blockedByCap = (gate.Constraints & PolicyConstraintFlags.MissingRuntimeCapability) != 0;

            // Detect explicit profile/objective vs. denied permission contradiction when desire is active
            if (weight > 0.0f && rawUrgency >= spec.EnterUtilityThreshold && blockedByPerm)
            {
                policyContradictionDetected = true;
            }

            float baseScore = Math.Clamp(rawUrgency * weight, 0.0f, 1.0f);
            bool isCommittedDomain = currentCommitment.Domain == spec.Domain;
            float threshold = isCommittedDomain ? spec.ExitUtilityThreshold : spec.EnterUtilityThreshold;
            float effectiveScore = baseScore;
            if (isCommittedDomain && baseScore >= spec.ExitUtilityThreshold && spec.Domain != DirectiveDomain.IdleAndRecovery)
            {
                effectiveScore = Math.Clamp(baseScore + spec.ActiveHysteresisBonus, 0.0f, 1.0f);
            }

            bool eligible = metricOk && gate.Allowed && weight > 0.0f && effectiveScore >= threshold;

            destination[i] = new ScoredDirectiveCandidate(
                Domain: spec.Domain,
                TieBreakPriorityRank: spec.TieBreakPriorityRank,
                RawNeedUrgency: rawUrgency,
                ProfileWeight: weight,
                EffectiveUtilityScore: eligible ? effectiveScore : baseScore,
                PrimaryMetricValue: primaryMetric,
                IsEligible: eligible,
                BlockedByPermission: blockedByPerm,
                BlockedByCapability: blockedByCap,
                BlockedByUnknownOrStaleMetric: !metricOk,
                Constraints: gate.Constraints,
                ReasonLocalizationKey: reasonKey);
        }

        // Select winning eligible candidate with deterministic tie-breaking and minimum-commitment respect
        int winnerIdx = -1;
        for (int i = 0; i < Specifications.Length; i++)
        {
            if (!destination[i].IsEligible)
            {
                continue;
            }

            if (winnerIdx < 0 || IsStrictlyPreferred(in destination[i], in destination[winnerIdx]))
            {
                winnerIdx = i;
            }
        }

        // Enforce minimum commitment window: keep committed directive if still eligible and not preempted by an emergency
        if (currentCommitment.IsActive &&
            snapshot.Header.GameTick < currentCommitment.CommittedUntilTick &&
            winnerIdx >= 0 &&
            destination[winnerIdx].Domain != currentCommitment.Domain &&
            destination[winnerIdx].RawNeedUrgency < EmergencyPreemptThreshold)
        {
            for (int i = 0; i < Specifications.Length; i++)
            {
                if (destination[i].Domain == currentCommitment.Domain && destination[i].IsEligible)
                {
                    winnerIdx = i;
                    break;
                }
            }
        }

        if (winnerIdx < 0)
        {
            // Safe fallback to IdleAndRecovery entry (last slot)
            winner = destination[Specifications.Length - 1];
            winnerIdx = Specifications.Length - 1;
        }
        else
        {
            winner = destination[winnerIdx];
        }

        if (winner.Domain == DirectiveDomain.IdleAndRecovery)
        {
            PolicyConstraintFlags profileConstraints = PolicyConstraintFlags.None;
            if (primaryUnimplemented)
            {
                profileConstraints |= PolicyConstraintFlags.UnimplementedProfileUnavailable;
            }

            if (primaryMissingDlc)
            {
                profileConstraints |= PolicyConstraintFlags.MissingRuntimeCapability;
            }

            for (int i = 0; i < Specifications.Length - 1; i++)
            {
                profileConstraints |= destination[i].Constraints &
                    (PolicyConstraintFlags.UnimplementedProfileUnavailable | PolicyConstraintFlags.MissingRuntimeCapability);
            }

            if (profileConstraints != PolicyConstraintFlags.None)
            {
                string fallbackReason = (profileConstraints & PolicyConstraintFlags.UnimplementedProfileUnavailable) != 0
                    ? "CA.Explain.Reason.ProfileUnimplementedInCore"
                    : winner.ReasonLocalizationKey;
                winner = winner with
                {
                    Constraints = winner.Constraints | profileConstraints,
                    ReasonLocalizationKey = fallbackReason,
                };
            }
        }

        // Identify highest-scoring non-winning candidate (including blocked high-desire directives for explainability!)
        int rejectedIdx = -1;
        for (int i = 0; i < Specifications.Length; i++)
        {
            if (i == winnerIdx || destination[i].Domain == DirectiveDomain.IdleAndRecovery)
            {
                continue;
            }

            if (destination[i].EffectiveUtilityScore <= 0.0f)
            {
                continue;
            }

            if (rejectedIdx < 0 || IsStrictlyPreferred(in destination[i], in destination[rejectedIdx]))
            {
                rejectedIdx = i;
            }
        }

        topRejected = rejectedIdx >= 0
            ? destination[rejectedIdx]
            : new ScoredDirectiveCandidate(
                DirectiveDomain.None,
                99,
                0.0f,
                0.0f,
                0.0f,
                0.0f,
                false,
                false,
                false,
                false,
                PolicyConstraintFlags.None,
                "CA.Explain.Reason.None");
    }

    private static PolicyConstraintFlags PermissionCategoryToConstraintFlag(PolicyConstraintFlags flags) =>
        flags & (PolicyConstraintFlags.PermissionDenied | PolicyConstraintFlags.IrreversibleEndgameHardGate);

    private static bool IsStrictlyPreferred(in ScoredDirectiveCandidate a, in ScoredDirectiveCandidate b)
    {
        float diff = a.EffectiveUtilityScore - b.EffectiveUtilityScore;
        if (MathF.Abs(diff) > TieEpsilon)
        {
            return diff > 0.0f;
        }

        return a.TieBreakPriorityRank < b.TieBreakPriorityRank;
    }

    private static bool TryMeasureDomainNeed(
        DirectiveDomain domain,
        in ColonyStateSnapshot snapshot,
        in ColonyPolicyConfig policy,
        ColonyCrisisFlags activeCrises,
        out float urgency,
        out float primaryMetric,
        out string reasonKey)
    {
        long tick = snapshot.Header.GameTick;
        long maxStale = snapshot.Header.MaxMetricStalenessTicks;

        switch (domain)
        {
            case DirectiveDomain.MedicalCare:
            {
                if ((activeCrises & ColonyCrisisFlags.MassCasualtyCrisis) != 0)
                {
                    urgency = 1.0f;
                    primaryMetric = 1.0f;
                    reasonKey = "CA.Explain.Reason.CrisisBleedingEmergency";
                    return true;
                }

                if (!snapshot.Safety.LifeThreateningBleedingCount.TryGetFresh(tick, maxStale, out int bleed, out _) ||
                    !snapshot.Safety.UntreatedInjuredCount.TryGetFresh(tick, maxStale, out int injured, out _))
                {
                    urgency = 0.0f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.MetricUnknownOrStale";
                    return false;
                }

                if (bleed > 0)
                {
                    urgency = 1.0f;
                    primaryMetric = bleed;
                    reasonKey = "CA.Explain.Reason.LifeThreateningBleeding";
                    return true;
                }

                if (injured > 0)
                {
                    var curve = new ResponseCurve(ResponseCurveKind.Linear, 0.0f, 4.0f, 1.0f, Invert: false);
                    curve.TryEvaluate(injured, out urgency);
                    urgency = Math.Clamp(0.45f + (0.40f * urgency), 0.0f, 0.85f);
                    primaryMetric = injured;
                    reasonKey = "CA.Explain.Reason.UntreatedInjuries";
                    return true;
                }

                urgency = 0.0f;
                primaryMetric = 0.0f;
                reasonKey = "CA.Explain.Reason.AllColonistsHealthy";
                return true;
            }

            case DirectiveDomain.BasicSafetyAndDefense:
            {
                if ((activeCrises & (ColonyCrisisFlags.ActiveRaidCrisis | ColonyCrisisFlags.MassFireCrisis)) != 0)
                {
                    urgency = 0.98f;
                    primaryMetric = 1.0f;
                    reasonKey = "CA.Explain.Reason.ActiveRaidOrFireCrisis";
                    return true;
                }

                if (!snapshot.Safety.ActiveIndoorFiresCount.TryGetFresh(tick, maxStale, out int fires, out _) ||
                    !snapshot.Safety.ActiveHostileThreatRatio.TryGetFresh(tick, maxStale, out float threat, out _) ||
                    !snapshot.Safety.PerimeterDefenseReadiness.TryGetFresh(tick, maxStale, out float defense, out _))
                {
                    urgency = 0.0f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.MetricUnknownOrStale";
                    return false;
                }

                if (fires > 0)
                {
                    urgency = 0.96f;
                    primaryMetric = fires;
                    reasonKey = "CA.Explain.Reason.ActiveIndoorFire";
                    return true;
                }

                if (threat > 0.05f)
                {
                    urgency = Math.Clamp(0.75f + (0.25f * Math.Clamp(threat, 0.0f, 1.0f)), 0.0f, 1.0f);
                    primaryMetric = threat;
                    reasonKey = "CA.Explain.Reason.HostileThreatPresent";
                    return true;
                }

                var defCurve = new ResponseCurve(ResponseCurveKind.Linear, 0.0f, 0.85f, 1.0f, Invert: true);
                defCurve.TryEvaluate(defense, out float defDeficit);
                urgency = defDeficit * 0.65f;
                primaryMetric = defense;
                reasonKey = "CA.Explain.Reason.PerimeterReadinessGap";
                return true;
            }

            case DirectiveDomain.FoodSecurity:
            {
                if ((activeCrises & ColonyCrisisFlags.CriticalStarvationCrisis) != 0)
                {
                    urgency = 0.95f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.CriticalStarvation";
                    return true;
                }

                if (!snapshot.Resources.NutritionDaysRemaining.TryGetFresh(tick, maxStale, out float days, out _))
                {
                    urgency = 0.0f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.MetricUnknownOrStale";
                    return false;
                }

                float targetDays = StrategicProfileCatalog.GetTargetNutritionDays(in policy);
                var foodCurve = new ResponseCurve(ResponseCurveKind.Power, 0.0f, targetDays, 0.75f, Invert: true);
                foodCurve.TryEvaluate(days, out urgency);
                if (days < 1.5f)
                {
                    urgency = Math.Max(urgency, 0.92f);
                    reasonKey = "CA.Explain.Reason.CriticalStarvation";
                }
                else
                {
                    reasonKey = "CA.Explain.Reason.LowNutritionReserve";
                }

                primaryMetric = days;
                return true;
            }

            case DirectiveDomain.ShelterAndBeds:
            {
                if (!snapshot.Population.LivingColonists.TryGetFresh(tick, maxStale, out int colonists, out _) ||
                    !snapshot.Infrastructure.EnclosedBedsCount.TryGetFresh(tick, maxStale, out int beds, out _))
                {
                    urgency = 0.0f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.MetricUnknownOrStale";
                    return false;
                }

                if (colonists <= 0 || beds >= colonists)
                {
                    urgency = 0.0f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.ShelterSufficient";
                    return true;
                }

                int deficit = colonists - beds;
                float deficitRatio = Math.Clamp((float)deficit / colonists, 0.0f, 1.0f);
                urgency = Math.Clamp(0.35f + (0.55f * deficitRatio), 0.0f, 0.90f);
                primaryMetric = deficit;
                reasonKey = "CA.Explain.Reason.BedOrShelterDeficit";
                return true;
            }

            case DirectiveDomain.OffensiveOperations:
            {
                if (!snapshot.Safety.PerimeterDefenseReadiness.TryGetFresh(tick, maxStale, out float defense, out _) ||
                    !snapshot.Resources.NutritionDaysRemaining.TryGetFresh(tick, maxStale, out float foodDays, out _))
                {
                    urgency = 0.0f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.MetricUnknownOrStale";
                    return false;
                }

                if (defense >= 0.80f && foodDays >= 10.0f)
                {
                    urgency = 0.75f;
                    primaryMetric = defense;
                    reasonKey = "CA.Explain.Reason.OffensiveReadinessSurplus";
                    return true;
                }

                urgency = 0.0f;
                primaryMetric = defense;
                reasonKey = "CA.Explain.Reason.InsufficientSurplusForOffense";
                return true;
            }

            case DirectiveDomain.EndgameActivation:
            {
                if (!policy.TerminalObjective.IsOfficialEndgame)
                {
                    urgency = 0.0f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.NoOfficialEndgameSelected";
                    return true;
                }

                if (!snapshot.Safety.PerimeterDefenseReadiness.TryGetFresh(tick, maxStale, out float defense, out _) ||
                    !snapshot.Resources.NutritionDaysRemaining.TryGetFresh(tick, maxStale, out float foodDays, out _))
                {
                    urgency = 0.0f;
                    primaryMetric = 0.0f;
                    reasonKey = "CA.Explain.Reason.MetricUnknownOrStale";
                    return false;
                }

                urgency = (defense >= 0.85f && foodDays >= 12.0f) ? 0.90f : 0.0f;
                primaryMetric = defense;
                reasonKey = "CA.Explain.Reason.EndgameReady";
                return true;
            }

            case DirectiveDomain.IdleAndRecovery:
            default:
                urgency = 1.0f;
                primaryMetric = 1.0f;
                reasonKey = "CA.Explain.Reason.ColonyStableHoldSteady";
                return true;
        }
    }
}
