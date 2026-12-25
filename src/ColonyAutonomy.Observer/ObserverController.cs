using System;
using System.Collections.Generic;
using System.Globalization;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Profiles;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Observer;

/// <summary>Result of an observer control mutation (profile selection, mode switch, permission toggle).</summary>
public readonly record struct ObserverActionResult(
    bool Succeeded,
    string StatusLocalizationKey,
    string DiagnosticDetail);

/// <summary>Lazy formatted UI row produced ONLY when the Observer Decision Inspector panel is open (T5).</summary>
public readonly record struct FormattedDecisionRow(
    ulong SequenceId,
    long GameTick,
    string ProfileTitle,
    string CommandTitle,
    string OutcomeTitle,
    string ReasonText,
    float UtilityScore,
    bool IsExperimentalSession);

/// <summary>Lazy formatted milestone timeline row produced ONLY when the Observer panel is open (T5).</summary>
public readonly record struct FormattedMilestoneRow(
    long GameTick,
    HistoricalMilestoneKind Kind,
    string ProfileTitle,
    string MessageText,
    float NumericParameter);

/// <summary>
/// Clean-room mobile Observer Mode control plane coordinating operating modes, conservative 9-category
/// permissions (with mandatory two-step confirmation for <see cref="PermissionCategory.IrreversibleEndgameEvents"/>),
/// strategic profile availability checks, emergency stop / manual overrides, performance profiles, and a
/// zero-work-when-closed Decision Inspector view-model.
/// </summary>
public sealed class ObserverController
{
    public const long EndgameConfirmationValidityTicks = 600L;
    public const int MinimumTouchTargetHeightPx = 36;

    private readonly SynchronousMainThreadAdapter _adapter;
    private readonly PerformanceProfileCoordinator _performanceCoordinator;
    private LocalizationCatalog? _localization;

    private bool _isObserverPanelOpen;
    private long _lastInspectorRefreshTick = -10_000L;
    private ulong _armedEndgameToken;
    private long _armedEndgameExpiresAtTick = -1L;

    // Preallocated snapshot buffer for lazy T5 UI formatting only when panel is open
    private readonly DecisionRecord[] _decisionCopyScratch = new DecisionRecord[64];
    private readonly HistoricalMilestoneRecord[] _milestoneCopyScratch = new HistoricalMilestoneRecord[32];
    private readonly List<FormattedDecisionRow> _formattedDecisions = new(64);
    private readonly List<FormattedMilestoneRow> _formattedMilestones = new(32);

    public SynchronousMainThreadAdapter Adapter => _adapter;
    public PerformanceProfileCoordinator Performance => _performanceCoordinator;
    public bool IsObserverPanelOpen => _isObserverPanelOpen;
    public long TotalInspectorRefreshes { get; private set; }
    public IReadOnlyList<FormattedDecisionRow> FormattedDecisions => _formattedDecisions;
    public IReadOnlyList<FormattedMilestoneRow> FormattedMilestones => _formattedMilestones;

    public ObserverController(
        SynchronousMainThreadAdapter adapter,
        PerformanceProfileCoordinator performanceCoordinator,
        LocalizationCatalog? localization = null)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(performanceCoordinator);
        _adapter = adapter;
        _performanceCoordinator = performanceCoordinator;
        _localization = localization;
    }

    public void SetLocalization(LocalizationCatalog? catalog) => _localization = catalog;

    public void SetObserverPanelOpen(bool open)
    {
        _isObserverPanelOpen = open;
        if (!open)
        {
            _formattedDecisions.Clear();
            _formattedMilestones.Clear();
        }
    }

    public ObserverActionResult SetOperatingMode(
        AutonomyOperatingMode mode,
        ProfileId? primaryProfile = null,
        bool explicitExperimenterOptIn = false)
    {
        if (!PolicyEvaluator.IsDefinedOperatingMode(mode))
        {
            return new ObserverActionResult(false, "CA.UI.Error.InvalidMode", $"Undefined operating mode '{mode}'.");
        }

        if (mode == AutonomyOperatingMode.Experimenter && !explicitExperimenterOptIn)
        {
            return new ObserverActionResult(
                false,
                "CA.UI.Error.ExperimenterOptInRequired",
                "Experimenter mode requires explicit user opt-in confirmation.");
        }

        ColonyPolicyConfig current = _adapter.Engine.Policy;
        if (mode == AutonomyOperatingMode.Classic)
        {
            ColonyPolicyConfig classic = current with
            {
                Mode = AutonomyOperatingMode.Classic,
                ExplicitExperimenterOptIn = false,
            };
            _adapter.UpdatePolicy(in classic);
            DisarmEndgameConfirmation();
            return new ObserverActionResult(true, "CA.Mode.Classic", "Switched to Classic Mode (autonomy inactive).");
        }

        ProfileId chosenProfile = primaryProfile ?? (current.PrimaryProfile.IsNone ? ProfileId.Survival : current.PrimaryProfile);
        ProfileAvailabilityStatus availability = StrategicProfileCatalog.EvaluateAvailability(
            chosenProfile,
            _adapter.HostRuntime.ExposedCapabilities);
        if (availability != ProfileAvailabilityStatus.Available)
        {
            return new ObserverActionResult(
                false,
                "CA.UI.Error.ProfileUnavailable",
                $"Profile '{chosenProfile}' is unavailable ({availability}); only operational profiles can be activated.");
        }

        PermissionCategory perms = current.GrantedPermissions == PermissionCategory.None
            ? PermissionCategory.ConservativeObserverDefaults
            : current.GrantedPermissions;
        DirectiveDomainMask domains = current.AssistedEnabledDomains == DirectiveDomainMask.None
            ? DirectiveDomainMask.AllCoreSurvival
            : current.AssistedEnabledDomains;
        ObjectiveId objective = current.TerminalObjective.IsNone
            ? ObjectiveId.IndefiniteDevelopment
            : current.TerminalObjective;

        ColonyPolicyConfig updated = current with
        {
            Mode = mode,
            PrimaryProfile = chosenProfile,
            TerminalObjective = objective,
            GrantedPermissions = perms,
            AssistedEnabledDomains = domains,
            ExplicitExperimenterOptIn = mode == AutonomyOperatingMode.Experimenter && explicitExperimenterOptIn,
        };
        _adapter.UpdatePolicy(in updated);
        DisarmEndgameConfirmation();
        return new ObserverActionResult(true, $"CA.Mode.{mode}", $"Operating mode set to {mode} with profile {chosenProfile}.");
    }

    public ObserverActionResult SelectPrimaryProfile(ProfileId profileId)
    {
        ProfileAvailabilityStatus status = StrategicProfileCatalog.EvaluateAvailability(
            profileId,
            _adapter.HostRuntime.ExposedCapabilities);
        if (status != ProfileAvailabilityStatus.Available)
        {
            return new ObserverActionResult(
                false,
                status == ProfileAvailabilityStatus.MissingRequiredDlc
                    ? "CA.UI.Error.ProfileMissingDlc"
                    : "CA.UI.Error.ProfileUnavailable",
                $"Refused selecting profile '{profileId}': {status}.");
        }

        ColonyPolicyConfig updated = _adapter.Engine.Policy with { PrimaryProfile = profileId };
        _adapter.UpdatePolicy(in updated);
        return new ObserverActionResult(true, "CA.UI.ProfileSelected", $"Selected operational profile {profileId}.");
    }

    /// <summary>
    /// Toggles any non-endgame permission category directly. Rejects direct activation of
    /// <see cref="PermissionCategory.IrreversibleEndgameEvents"/>, requiring two-step confirmation instead.
    /// </summary>
    public ObserverActionResult SetPermission(PermissionCategory category, bool allowed)
    {
        if (category == PermissionCategory.None || !PolicyEvaluator.IsValidPermissionMask(category))
        {
            return new ObserverActionResult(false, "CA.UI.Error.InvalidPermission", "Invalid or undefined permission category.");
        }

        if (allowed && (category & PermissionCategory.IrreversibleEndgameEvents) != 0)
        {
            return new ObserverActionResult(
                false,
                "CA.UI.Error.EndgameConfirmationRequired",
                "Irreversible endgame triggers require explicit two-step confirmation via ArmIrreversibleEndgameConfirmation + ConfirmIrreversibleEndgamePermission.");
        }

        ColonyPolicyConfig current = _adapter.Engine.Policy;
        PermissionCategory nextPerms = allowed
            ? (current.GrantedPermissions | category)
            : (current.GrantedPermissions & ~category);
        ColonyPolicyConfig updated = current with { GrantedPermissions = nextPerms };
        _adapter.UpdatePolicy(in updated);
        if (!allowed && (category & PermissionCategory.IrreversibleEndgameEvents) != 0)
        {
            DisarmEndgameConfirmation();
        }

        return new ObserverActionResult(true, "CA.UI.PermissionUpdated", $"Updated permission {category} = {allowed}.");
    }

    public ulong ArmIrreversibleEndgameConfirmation(long currentTick)
    {
        _armedEndgameToken = checked((_adapter.CurrentSessionNonce << 16) ^ ((ulong)Math.Max(1L, currentTick) & 0xFFFFUL) ^ 0x5A3CUL);
        if (_armedEndgameToken == 0UL)
        {
            _armedEndgameToken = 1UL;
        }

        _armedEndgameExpiresAtTick = checked(currentTick + EndgameConfirmationValidityTicks);
        return _armedEndgameToken;
    }

    public ObserverActionResult ConfirmIrreversibleEndgamePermission(ulong confirmationToken, long currentTick)
    {
        if (_armedEndgameToken == 0UL || confirmationToken != _armedEndgameToken || currentTick > _armedEndgameExpiresAtTick)
        {
            DisarmEndgameConfirmation();
            return new ObserverActionResult(
                false,
                "CA.UI.Error.EndgameConfirmationExpired",
                "Irreversible endgame confirmation token is missing, mismatched, or expired.");
        }

        DisarmEndgameConfirmation();
        ColonyPolicyConfig updated = _adapter.Engine.Policy with
        {
            GrantedPermissions = _adapter.Engine.Policy.GrantedPermissions | PermissionCategory.IrreversibleEndgameEvents,
        };
        _adapter.UpdatePolicy(in updated);
        return new ObserverActionResult(
            true,
            "CA.Permission.IrreversibleEndgameEvents",
            "Irreversible endgame events explicitly authorized by observer.");
    }

    public void EngageEmergencyStop(long currentTick)
    {
        DisarmEndgameConfirmation();
        _adapter.EngageEmergencyStop(currentTick);
    }

    public void ClearEmergencyStopAndResume() => _adapter.ClearEmergencyStopAndResume();

    public void SetPlayerPaused(bool paused)
    {
        ManualOverrideState next = _adapter.Engine.ManualOverride with { IsPausedByPlayer = paused };
        _adapter.SetManualOverride(in next);
    }

    public void SetManualDomainOverride(DirectiveDomainMask domains, long expiresAtTick = -1L)
    {
        ManualOverrideState next = _adapter.Engine.ManualOverride with
        {
            OverriddenDomains = domains,
            OverrideExpiresAtTick = expiresAtTick,
        };
        _adapter.SetManualOverride(in next);
    }

    /// <summary>
    /// Refreshes the Decision Inspector and milestone timeline ONLY while <see cref="IsObserverPanelOpen"/> is true
    /// and respecting the active performance profile's refresh rate (1..4 Hz; 0 work and 0 allocations when closed).
    /// </summary>
    public bool RefreshInspectorIfOpen(long currentTick, int maxDecisionRows = 32, int maxMilestoneRows = 16)
    {
        if (!_isObserverPanelOpen)
        {
            return false;
        }

        int hz = Math.Clamp(_performanceCoordinator.CurrentSettings.ObserverUiRefreshHz, 1, 4);
        long minIntervalTicks = Math.Max(15L, 60L / hz);
        if ((currentTick - _lastInspectorRefreshTick) < minIntervalTicks)
        {
            return false;
        }

        _lastInspectorRefreshTick = currentTick;
        TotalInspectorRefreshes++;

        int wantDecisions = Math.Clamp(maxDecisionRows, 1, _decisionCopyScratch.Length);
        int copiedDecisions = _adapter.Engine.DecisionLedger.CopyChronologicalTo(_decisionCopyScratch.AsSpan(0, wantDecisions));
        _formattedDecisions.Clear();
        for (int i = copiedDecisions - 1; i >= 0; i--)
        {
            ref readonly DecisionRecord rec = ref _decisionCopyScratch[i];
            string profileKey = StrategicProfileCatalog.TryGetMetadata(rec.ActiveProfile, out StrategicProfileMetadata meta)
                ? meta.TitleLocalizationKey
                : rec.ActiveProfile.ToString();
            _formattedDecisions.Add(new FormattedDecisionRow(
                SequenceId: rec.SequenceId,
                GameTick: rec.GameTick,
                ProfileTitle: ResolveText(profileKey),
                CommandTitle: ResolveText($"CA.Command.{rec.ChosenCommand}"),
                OutcomeTitle: ResolveText($"CA.Outcome.{rec.Outcome}"),
                ReasonText: ResolveText(rec.ReasonLocalizationKey),
                UtilityScore: rec.SelectedUtilityScore,
                IsExperimentalSession: rec.IsExperimentalSession));
        }

        int wantMilestones = Math.Clamp(maxMilestoneRows, 1, _milestoneCopyScratch.Length);
        int copiedMilestones = _adapter.Engine.MilestoneLedger.CopyChronologicalTo(_milestoneCopyScratch.AsSpan(0, wantMilestones));
        _formattedMilestones.Clear();
        for (int i = copiedMilestones - 1; i >= 0; i--)
        {
            ref readonly HistoricalMilestoneRecord m = ref _milestoneCopyScratch[i];
            string profileKey = StrategicProfileCatalog.TryGetMetadata(m.ActiveProfile, out StrategicProfileMetadata meta)
                ? meta.TitleLocalizationKey
                : m.ActiveProfile.ToString();
            string msg = string.Create(
                CultureInfo.InvariantCulture,
                $"{ResolveText(m.LocalizationKey)} ({m.NumericParameter:F2})");
            _formattedMilestones.Add(new FormattedMilestoneRow(
                GameTick: m.GameTick,
                Kind: m.Kind,
                ProfileTitle: ResolveText(profileKey),
                MessageText: msg,
                NumericParameter: m.NumericParameter));
        }

        return true;
    }

    private string ResolveText(string key) => _localization is not null ? _localization.Resolve(key) : key;

    private void DisarmEndgameConfirmation()
    {
        _armedEndgameToken = 0UL;
        _armedEndgameExpiresAtTick = -1L;
    }
}
