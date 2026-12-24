using System;

namespace ColonyAutonomy.Core.Primitives;

/// <summary>Stable identifier for a game world instance, preventing cross-save stale proposals.</summary>
public readonly record struct WorldId(ulong Value) : IComparable<WorldId>
{
    public static WorldId Invalid => new(0UL);
    public bool IsValid => Value != 0UL;
    public int CompareTo(WorldId other) => Value.CompareTo(other.Value);
    public override string ToString() => $"World({Value})";
}

/// <summary>Stable identifier for a specific colony map within a world.</summary>
public readonly record struct MapId(uint Value) : IComparable<MapId>
{
    public static MapId Invalid => new(0U);
    public bool IsValid => Value != 0U;
    public int CompareTo(MapId other) => Value.CompareTo(other.Value);
    public override string ToString() => $"Map({Value})";
}

/// <summary>Monotonically advancing snapshot version counter per (WorldId, MapId).</summary>
public readonly record struct SnapshotGeneration(ulong Value) : IComparable<SnapshotGeneration>
{
    public static SnapshotGeneration Zero => new(0UL);
    public bool IsValid => Value != 0UL;
    public SnapshotGeneration Next() => new(checked(Value + 1UL));
    public int CompareTo(SnapshotGeneration other) => Value.CompareTo(other.Value);
    public override string ToString() => $"Gen({Value})";
}

/// <summary>Monotonic identifier assigned to an emitted command proposal.</summary>
public readonly record struct CommandId(ulong Sequence) : IComparable<CommandId>
{
    public bool IsValid => Sequence != 0UL;
    public int CompareTo(CommandId other) => Sequence.CompareTo(other.Sequence);
}

/// <summary>
/// Monotonically advancing authority epoch incremented whenever policy, profile, mode, manual override,
/// emergency stop/resume, world/map binding, or persistent-state restoration invalidates prior proposals.
/// </summary>
public readonly record struct AuthorityEpoch(ulong Value) : IComparable<AuthorityEpoch>
{
    public static AuthorityEpoch Invalid => new(0UL);
    public static AuthorityEpoch Initial => new(1UL);
    public bool IsValid => Value != 0UL;
    public AuthorityEpoch Next() => new(checked(Value + 1UL));
    public int CompareTo(AuthorityEpoch other) => Value.CompareTo(other.Value);
    public override string ToString() => $"Epoch({Value})";
}

/// <summary>Stable Strategic Development Profile identifier aligned with CA-G01 .. CA-G26.</summary>
public readonly record struct ProfileId : IComparable<ProfileId>
{
    public string Value { get; }

    public ProfileId(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Profile identifier cannot be null or whitespace.", nameof(value));
        }

        if (!IsValidCode(value))
        {
            throw new ArgumentException($"Invalid profile identifier '{value}'. Expected 'NONE' or 'CA-G01'..'CA-G26'.", nameof(value));
        }

        Value = string.Intern(value);
    }

    public bool IsWellFormed => Value is not null && IsValidCode(Value);
    public bool IsNone => string.IsNullOrEmpty(Value) || string.Equals(Value, "NONE", StringComparison.Ordinal);

    public static bool IsValidCode(string? code)
    {
        if (string.Equals(code, "NONE", StringComparison.Ordinal))
        {
            return true;
        }

        if (code is null || code.Length != 6 || !code.StartsWith("CA-G", StringComparison.Ordinal))
        {
            return false;
        }

        if (!char.IsAsciiDigit(code[4]) || !char.IsAsciiDigit(code[5]))
        {
            return false;
        }

        int num = ((code[4] - '0') * 10) + (code[5] - '0');
        return num >= 1 && num <= 26;
    }

    public int CompareTo(ProfileId other) => string.CompareOrdinal(Value, other.Value);
    public override string ToString() => Value ?? "NONE";

    public static readonly ProfileId None = new("NONE");
    public static readonly ProfileId Survival = new("CA-G01");
    public static readonly ProfileId UtopianSociety = new("CA-G02");
    public static readonly ProfileId TechnologicalCivilization = new("CA-G03");
    public static readonly ProfileId IndustrialPower = new("CA-G04");
    public static readonly ProfileId TradingRepublic = new("CA-G05");
    public static readonly ProfileId MilitaryPower = new("CA-G06");
    public static readonly ProfileId AgrarianSociety = new("CA-G07");
    public static readonly ProfileId Megacity = new("CA-G08");
    public static readonly ProfileId NomadicSociety = new("CA-G09");
    public static readonly ProfileId FreeDevelopment = new("CA-G10");
    public static readonly ProfileId Monarchy = new("CA-G11");
    public static readonly ProfileId PsionicCivilization = new("CA-G12");
    public static readonly ProfileId Theocracy = new("CA-G13");
    public static readonly ProfileId TranshumanistSociety = new("CA-G14");
    public static readonly ProfileId NatureOrientedSociety = new("CA-G15");
    public static readonly ProfileId UndergroundCivilization = new("CA-G16");
    public static readonly ProfileId RaiderSociety = new("CA-G17");
    public static readonly ProfileId MachineCivilization = new("CA-G18");
    public static readonly ProfileId GeneticEnhancement = new("CA-G19");
    public static readonly ProfileId GenerationalSociety = new("CA-G20");
    public static readonly ProfileId LongLivedSociety = new("CA-G21");
    public static readonly ProfileId AnomalyResearchComplex = new("CA-G22");
    public static readonly ProfileId VoidCult = new("CA-G23");
    public static readonly ProfileId MobileCivilization = new("CA-G24");
    public static readonly ProfileId SpaceExplorers = new("CA-G25");
    public static readonly ProfileId MechanoidHunters = new("CA-G26");
}

/// <summary>Stable Terminal Objective identifier aligned with TERMINAL_OBJECTIVES.md.</summary>
public readonly record struct ObjectiveId : IComparable<ObjectiveId>
{
    public string Value { get; }

    public ObjectiveId(string value)
    {
        if (!IsValidCode(value))
        {
            throw new ArgumentException($"Invalid terminal objective identifier '{value}'.", nameof(value));
        }

        Value = string.Intern(value);
    }

    public bool IsWellFormed => Value is not null && IsValidCode(Value);
    public bool IsNone => string.IsNullOrEmpty(Value) || string.Equals(Value, "NONE", StringComparison.Ordinal);
    public bool IsOfficialEndgame => Value is not null && Value.StartsWith("CA-OBJ-END-", StringComparison.Ordinal);

    public static bool IsValidCode(string? code)
    {
        if (string.Equals(code, "NONE", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        bool validPrefix = code.StartsWith("CA-OBJ-END-", StringComparison.Ordinal) ||
                           code.StartsWith("CA-OBJ-CUS-", StringComparison.Ordinal);
        if (!validPrefix || code.Length <= 11)
        {
            return false;
        }

        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            if (!char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c) && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    public int CompareTo(ObjectiveId other) => string.CompareOrdinal(Value, other.Value);
    public override string ToString() => Value ?? "NONE";

    public static readonly ObjectiveId None = new("NONE");
    public static readonly ObjectiveId IndefiniteDevelopment = new("CA-OBJ-CUS-INDEFINITE");
    public static readonly ObjectiveId SurviveYears = new("CA-OBJ-CUS-SURVIVE-YEARS");
    public static readonly ObjectiveId TargetPopulation = new("CA-OBJ-CUS-POPULATION");
    public static readonly ObjectiveId ConstructedStarshipLaunch = new("CA-OBJ-END-SHIP-BUILD");
}

/// <summary>Colony-level management domains evaluated by Utility AI and shallow HTN.</summary>
public enum DirectiveDomain : byte
{
    None = 0,
    MedicalCare = 1,
    BasicSafetyAndDefense = 2,
    FoodSecurity = 3,
    ShelterAndBeds = 4,
    OffensiveOperations = 5,
    EndgameActivation = 6,
    IdleAndRecovery = 7,
}

/// <summary>Abstract colony work focus categories mapped to game WorkTypeDefs in CA-005.</summary>
public enum WorkFocusTarget : byte
{
    None = 0,
    Doctoring = 1,
    Firefighting = 2,
    Cooking = 3,
    Growing = 4,
    Construction = 5,
    MaterialGathering = 6,
    HaulingAndCleaning = 7,
}

/// <summary>Typed high-level command proposal kinds emitted by ColonyAutonomy.Core.</summary>
public enum CommandKind : byte
{
    None = 0,
    HoldSteadyRecovery = 1,
    AdjustWorkPriorityFocus = 2,
    EnsureMealProductionBill = 3,
    ExpandAgricultureTarget = 4,
    BuildBasicShelterBeds = 5,
    PrioritizeMedicalTending = 6,
    ExtinguishCriticalFire = 7,
    RouteCiviliansToSafeArea = 8,
    DraftDefensiveReadiness = 9,
    BuildDefensivePerimeter = 10,
    LaunchOffensiveExpedition = 11,
    RelocateColonyEvacuation = 12,
    TriggerIrreversibleEndgame = 13,
}

/// <summary>Zero-allocation enum range checks rejecting undefined cast values fail-closed.</summary>
public static class EnumValidation
{
    public static bool IsDefinedDirectiveDomain(DirectiveDomain domain) =>
        (byte)domain <= (byte)DirectiveDomain.IdleAndRecovery;

    public static bool IsActiveDirectiveDomain(DirectiveDomain domain) =>
        domain >= DirectiveDomain.MedicalCare && domain <= DirectiveDomain.IdleAndRecovery;

    public static bool IsDefinedWorkFocusTarget(WorkFocusTarget focus) =>
        (byte)focus <= (byte)WorkFocusTarget.HaulingAndCleaning;

    public static bool IsDefinedCommandKind(CommandKind kind) =>
        (byte)kind <= (byte)CommandKind.TriggerIrreversibleEndgame;

    public static bool IsActionCommandKind(CommandKind kind) =>
        kind >= CommandKind.HoldSteadyRecovery && kind <= CommandKind.TriggerIrreversibleEndgame;
}

/// <summary>Value-type deterministic action identity used for deduplication, cooldowns, and failure backoff.</summary>
public readonly record struct ActionSignatureKey(
    CommandKind Kind,
    int TargetDomainCode,
    int TargetSubKey) : IComparable<ActionSignatureKey>
{
    public int CompareTo(ActionSignatureKey other)
    {
        int cmp = ((byte)Kind).CompareTo((byte)other.Kind);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = TargetDomainCode.CompareTo(other.TargetDomainCode);
        return cmp != 0 ? cmp : TargetSubKey.CompareTo(other.TargetSubKey);
    }
}
