using System;
using System.Collections.Generic;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Profiles;

/// <summary>Immutable catalog entry preserving all 26 CA-G01..CA-G26 strategic profile identities.</summary>
public sealed record StrategicProfileMetadata(
    ProfileId Id,
    string Name,
    string TitleLocalizationKey,
    ColonyCapabilityFlags RequiredDlcFlag,
    float DefaultRiskTolerance,
    PermissionCategory RecommendedPermissions,
    bool IsImplementedInCoreMvp);

/// <summary>Declarative domain weight parameterization evaluated by the single shared planning engine.</summary>
public sealed class StrategicProfileWeights
{
    public ProfileId Id { get; }
    public float MedicalCareWeight { get; }
    public float SafetyAndDefenseWeight { get; }
    public float FoodSecurityWeight { get; }
    public float ShelterAndBedsWeight { get; }
    public float OffensiveOperationsWeight { get; }
    public float EndgameActivationWeight { get; }
    public float IdleRecoveryWeight { get; }
    public float TargetNutritionDaysBuffer { get; }

    public StrategicProfileWeights(
        ProfileId id,
        float medicalCareWeight,
        float safetyAndDefenseWeight,
        float foodSecurityWeight,
        float shelterAndBedsWeight,
        float offensiveOperationsWeight,
        float endgameActivationWeight,
        float idleRecoveryWeight,
        float targetNutritionDaysBuffer)
    {
        Id = id;
        MedicalCareWeight = ValidateWeight(medicalCareWeight, nameof(medicalCareWeight));
        SafetyAndDefenseWeight = ValidateWeight(safetyAndDefenseWeight, nameof(safetyAndDefenseWeight));
        FoodSecurityWeight = ValidateWeight(foodSecurityWeight, nameof(foodSecurityWeight));
        ShelterAndBedsWeight = ValidateWeight(shelterAndBedsWeight, nameof(shelterAndBedsWeight));
        OffensiveOperationsWeight = ValidateWeight(offensiveOperationsWeight, nameof(offensiveOperationsWeight));
        EndgameActivationWeight = ValidateWeight(endgameActivationWeight, nameof(endgameActivationWeight));
        IdleRecoveryWeight = ValidateWeight(idleRecoveryWeight, nameof(idleRecoveryWeight));
        TargetNutritionDaysBuffer = ValidateWeight(targetNutritionDaysBuffer, nameof(targetNutritionDaysBuffer));
    }

    public float GetWeight(DirectiveDomain domain) => domain switch
    {
        DirectiveDomain.MedicalCare => MedicalCareWeight,
        DirectiveDomain.BasicSafetyAndDefense => SafetyAndDefenseWeight,
        DirectiveDomain.FoodSecurity => FoodSecurityWeight,
        DirectiveDomain.ShelterAndBeds => ShelterAndBedsWeight,
        DirectiveDomain.OffensiveOperations => OffensiveOperationsWeight,
        DirectiveDomain.EndgameActivation => EndgameActivationWeight,
        DirectiveDomain.IdleAndRecovery => IdleRecoveryWeight,
        _ => 0.0f,
    };

    private static float ValidateWeight(float value, string paramName)
    {
        if (!float.IsFinite(value) || value < 0.0f)
        {
            throw new ArgumentOutOfRangeException(paramName, "Profile weights must be finite and non-negative.");
        }

        return value;
    }
}

/// <summary>
/// Registry preserving all 26 Strategic Profile IDs (CA-G01..CA-G26) while implementing representative
/// parameterizations for <c>CA-G01 (Survival)</c> and illustrative <c>CA-G06 (Military Power)</c> in CA-004.
/// </summary>
public static class StrategicProfileCatalog
{
    private static readonly StrategicProfileMetadata[] AllMetadataArray =
    [
        new(ProfileId.Survival, "Survival", "CA.Profile.CA_G01.Title", ColonyCapabilityFlags.None, 0.20f, PermissionCategory.None, IsImplementedInCoreMvp: true),
        new(ProfileId.UtopianSociety, "Utopian Society", "CA.Profile.CA_G02.Title", ColonyCapabilityFlags.None, 0.25f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.TechnologicalCivilization, "Technological Civilization", "CA.Profile.CA_G03.Title", ColonyCapabilityFlags.None, 0.45f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.IndustrialPower, "Industrial Power", "CA.Profile.CA_G04.Title", ColonyCapabilityFlags.None, 0.50f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.TradingRepublic, "Trading Republic", "CA.Profile.CA_G05.Title", ColonyCapabilityFlags.None, 0.50f, PermissionCategory.Trade | PermissionCategory.Diplomacy, IsImplementedInCoreMvp: false),
        new(ProfileId.MilitaryPower, "Military Power", "CA.Profile.CA_G06.Title", ColonyCapabilityFlags.None, 0.60f, PermissionCategory.OffensiveOperations, IsImplementedInCoreMvp: true),
        new(ProfileId.AgrarianSociety, "Agrarian Society", "CA.Profile.CA_G07.Title", ColonyCapabilityFlags.None, 0.25f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.Megacity, "Megacity", "CA.Profile.CA_G08.Title", ColonyCapabilityFlags.None, 0.50f, PermissionCategory.Recruitment, IsImplementedInCoreMvp: false),
        new(ProfileId.NomadicSociety, "Nomadic Society", "CA.Profile.CA_G09.Title", ColonyCapabilityFlags.None, 0.70f, PermissionCategory.Expeditions | PermissionCategory.Relocation, IsImplementedInCoreMvp: false),
        new(ProfileId.FreeDevelopment, "Free Development", "CA.Profile.CA_G10.Title", ColonyCapabilityFlags.None, 0.40f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.Monarchy, "Monarchy", "CA.Profile.CA_G11.Title", ColonyCapabilityFlags.DlcRoyalty, 0.45f, PermissionCategory.Diplomacy, IsImplementedInCoreMvp: false),
        new(ProfileId.PsionicCivilization, "Psionic Civilization", "CA.Profile.CA_G12.Title", ColonyCapabilityFlags.DlcRoyalty, 0.45f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.Theocracy, "Theocracy", "CA.Profile.CA_G13.Title", ColonyCapabilityFlags.DlcIdeology, 0.40f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.TranshumanistSociety, "Transhumanist Society", "CA.Profile.CA_G14.Title", ColonyCapabilityFlags.DlcIdeology, 0.50f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.NatureOrientedSociety, "Nature-Oriented Society", "CA.Profile.CA_G15.Title", ColonyCapabilityFlags.DlcIdeology, 0.30f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.UndergroundCivilization, "Underground Civilization", "CA.Profile.CA_G16.Title", ColonyCapabilityFlags.DlcIdeology, 0.35f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.RaiderSociety, "Raider Society", "CA.Profile.CA_G17.Title", ColonyCapabilityFlags.DlcIdeology, 0.80f, PermissionCategory.Expeditions | PermissionCategory.OffensiveOperations, IsImplementedInCoreMvp: false),
        new(ProfileId.MachineCivilization, "Machine Civilization", "CA.Profile.CA_G18.Title", ColonyCapabilityFlags.DlcBiotech, 0.50f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.GeneticEnhancement, "Genetic Enhancement", "CA.Profile.CA_G19.Title", ColonyCapabilityFlags.DlcBiotech, 0.50f, PermissionCategory.GeneticModification, IsImplementedInCoreMvp: false),
        new(ProfileId.GenerationalSociety, "Generational Society", "CA.Profile.CA_G20.Title", ColonyCapabilityFlags.DlcBiotech, 0.30f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.LongLivedSociety, "Long-Lived Society", "CA.Profile.CA_G21.Title", ColonyCapabilityFlags.DlcBiotech, 0.40f, PermissionCategory.GeneticModification, IsImplementedInCoreMvp: false),
        new(ProfileId.AnomalyResearchComplex, "Anomaly Research Complex", "CA.Profile.CA_G22.Title", ColonyCapabilityFlags.DlcAnomaly, 0.55f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.VoidCult, "Void Cult", "CA.Profile.CA_G23.Title", ColonyCapabilityFlags.DlcAnomaly, 0.85f, PermissionCategory.None, IsImplementedInCoreMvp: false),
        new(ProfileId.MobileCivilization, "Mobile Civilization", "CA.Profile.CA_G24.Title", ColonyCapabilityFlags.DlcOdyssey, 0.65f, PermissionCategory.Expeditions | PermissionCategory.Relocation, IsImplementedInCoreMvp: false),
        new(ProfileId.SpaceExplorers, "Space Explorers", "CA.Profile.CA_G25.Title", ColonyCapabilityFlags.DlcOdyssey, 0.70f, PermissionCategory.Expeditions, IsImplementedInCoreMvp: false),
        new(ProfileId.MechanoidHunters, "Mechanoid Hunters", "CA.Profile.CA_G26.Title", ColonyCapabilityFlags.DlcOdyssey, 0.75f, PermissionCategory.Expeditions | PermissionCategory.OffensiveOperations, IsImplementedInCoreMvp: false),
    ];

    private static readonly Dictionary<ProfileId, StrategicProfileMetadata> MetadataById = BuildMetadataIndex();

    public static readonly StrategicProfileWeights SurvivalWeights = new(
        id: ProfileId.Survival,
        medicalCareWeight: 1.00f,
        safetyAndDefenseWeight: 0.90f,
        foodSecurityWeight: 0.95f,
        shelterAndBedsWeight: 0.75f,
        offensiveOperationsWeight: 0.00f,
        endgameActivationWeight: 0.15f,
        idleRecoveryWeight: 0.12f,
        targetNutritionDaysBuffer: 15.0f);

    /// <summary>
    /// Illustrative contrasting profile sharing the exact same scoring &amp; HTN core:
    /// emphasizes homeland defensive readiness and optional offensive staging (gated by OffensiveOperations permission).
    /// </summary>
    public static readonly StrategicProfileWeights MilitaryPowerWeights = new(
        id: ProfileId.MilitaryPower,
        medicalCareWeight: 1.00f,
        safetyAndDefenseWeight: 1.00f,
        foodSecurityWeight: 0.80f,
        shelterAndBedsWeight: 0.65f,
        offensiveOperationsWeight: 0.55f,
        endgameActivationWeight: 0.15f,
        idleRecoveryWeight: 0.10f,
        targetNutritionDaysBuffer: 12.0f);

    public static IReadOnlyList<StrategicProfileMetadata> AllProfiles => AllMetadataArray;

    public static bool TryGetMetadata(ProfileId id, out StrategicProfileMetadata metadata) =>
        MetadataById.TryGetValue(id, out metadata!);

    public static bool TryGetWeights(ProfileId id, out StrategicProfileWeights weights)
    {
        if (id == ProfileId.Survival)
        {
            weights = SurvivalWeights;
            return true;
        }

        if (id == ProfileId.MilitaryPower)
        {
            weights = MilitaryPowerWeights;
            return true;
        }

        weights = SurvivalWeights;
        return false;
    }

    public static float EvaluateBlendedWeight(
        DirectiveDomain domain,
        in ColonyPolicyConfig policy,
        out bool unsupportedPrimaryFallbackUsed,
        out bool missingDlcBlocked)
    {
        unsupportedPrimaryFallbackUsed = false;
        missingDlcBlocked = false;

        if (!TryGetWeights(policy.PrimaryProfile, out StrategicProfileWeights primary))
        {
            unsupportedPrimaryFallbackUsed = !policy.PrimaryProfile.IsNone;
            primary = SurvivalWeights;
        }

        float primaryW = primary.GetWeight(domain);
        if (policy.SecondaryProfile.IsNone || policy.SecondaryProfileBlendWeight <= 0.0f)
        {
            return primaryW;
        }

        if (!TryGetWeights(policy.SecondaryProfile, out StrategicProfileWeights secondary))
        {
            return primaryW;
        }

        float blend = Math.Clamp(policy.SecondaryProfileBlendWeight, 0.0f, 0.5f);
        return ((1.0f - blend) * primaryW) + (blend * secondary.GetWeight(domain));
    }

    public static float GetTargetNutritionDays(in ColonyPolicyConfig policy)
    {
        if (TryGetWeights(policy.PrimaryProfile, out StrategicProfileWeights primary))
        {
            return primary.TargetNutritionDaysBuffer;
        }

        return SurvivalWeights.TargetNutritionDaysBuffer;
    }

    private static Dictionary<ProfileId, StrategicProfileMetadata> BuildMetadataIndex()
    {
        var map = new Dictionary<ProfileId, StrategicProfileMetadata>(AllMetadataArray.Length);
        foreach (StrategicProfileMetadata item in AllMetadataArray)
        {
            map[item.Id] = item;
        }

        return map;
    }
}
