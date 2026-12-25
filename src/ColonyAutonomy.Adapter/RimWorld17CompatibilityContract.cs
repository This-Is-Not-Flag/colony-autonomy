using System;
using System.Collections.Generic;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Persistence;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Adapter;

/// <summary>Port17 upstream FrameRate.cs scheduling mode enum (0=Default, 1=Frames, 2=Ticks).</summary>
public enum Port17ScheduleMode : byte
{
    Default = 0,
    Frames = 1,
    Ticks = 2,
}

/// <summary>Immutable descriptor of the host RimWorld 1.7 / Port17 runtime environment checked before enabling autonomy.</summary>
public readonly record struct HostRuntimeDescriptor(
    string RimWorldVersionString,
    int DotNetMajorVersion,
    bool HasWaylithWindowing,
    bool IsAndroidPort17Host,
    int ModPrepRulesVersion,
    string HarmonyVersion,
    bool GodModeActive,
    bool UnofficialDrmEmulatorDetected,
    ColonyCapabilityFlags ExposedCapabilities)
{
    public const string DocumentedTargetVersion = "1.7.5028 rev893";
    public const string MinimumSupportedBuildPrefix = "1.7.";
    public const int MinimumDotNetMajor = 10;
    public const int DocumentedModPrepRulesVersion = 16;

    public static HostRuntimeDescriptor CreateDocumentedPort17SyntheticDefault(
        ColonyCapabilityFlags capabilities = ColonyCapabilityFlags.BaseSurvivalDefault | ColonyCapabilityFlags.ResearchSelection | ColonyCapabilityFlags.Trading | ColonyCapabilityFlags.Diplomacy) =>
        new(
            RimWorldVersionString: DocumentedTargetVersion,
            DotNetMajorVersion: MinimumDotNetMajor,
            HasWaylithWindowing: true,
            IsAndroidPort17Host: true,
            ModPrepRulesVersion: DocumentedModPrepRulesVersion,
            HarmonyVersion: "3.0.4",
            GodModeActive: false,
            UnofficialDrmEmulatorDetected: false,
            ExposedCapabilities: capabilities);
}

/// <summary>Fail-closed compatibility assessment returned by <see cref="RimWorld17CompatibilityValidator"/>.</summary>
public sealed record CompatibilityCheckResult(
    bool IsCompatible,
    bool IsExactDocumentedBuild,
    bool SupportsPort17PerformanceBridge,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Clean-room compatibility validator verifying that the host runtime satisfies the documented
/// RimWorld 1.7.5028 rev893 / Port17 v2026.12.05 (.NET 10, Waylith.Windowing, ModPrep v16, Harmony 3.0.4)
/// contract before enabling autonomous execution.
/// </summary>
public static class RimWorld17CompatibilityValidator
{
    public static CompatibilityCheckResult ValidateHostRuntime(in HostRuntimeDescriptor host)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        string version = (host.RimWorldVersionString ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(version) || !version.StartsWith(HostRuntimeDescriptor.MinimumSupportedBuildPrefix, StringComparison.Ordinal))
        {
            errors.Add($"Unsupported RimWorld version '{version}'; expected RimWorld 1.7.x (documented target: {HostRuntimeDescriptor.DocumentedTargetVersion}).");
        }

        bool exactBuild = string.Equals(version, HostRuntimeDescriptor.DocumentedTargetVersion, StringComparison.Ordinal);
        if (!exactBuild && errors.Count == 0)
        {
            warnings.Add($"RimWorld build '{version}' differs from documented Port17 v2026.12.05 target '{HostRuntimeDescriptor.DocumentedTargetVersion}'; verify ModPrep and Waylith API parity locally.");
        }

        if (host.DotNetMajorVersion < HostRuntimeDescriptor.MinimumDotNetMajor)
        {
            errors.Add($"Unsupported .NET runtime major version {host.DotNetMajorVersion}; RimWorld 1.7 / Port17 requires .NET {HostRuntimeDescriptor.MinimumDotNetMajor}+.");
        }

        if (!host.HasWaylithWindowing)
        {
            errors.Add("Waylith.Windowing compatibility layer is unavailable (required for RimWorld 1.7.5028+ / Port17 v2026.12.05).");
        }

        if (host.IsAndroidPort17Host && host.ModPrepRulesVersion < HostRuntimeDescriptor.DocumentedModPrepRulesVersion)
        {
            errors.Add($"Android Port17 ModPrep rules v{host.ModPrepRulesVersion} is older than documented v{HostRuntimeDescriptor.DocumentedModPrepRulesVersion}.");
        }

        string harmony = (host.HarmonyVersion ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(harmony) || !harmony.StartsWith("3.", StringComparison.Ordinal))
        {
            errors.Add($"Unsupported Harmony version '{harmony}'; RimWorld 1.7 / Port17 requires Harmony 3.0.4+.");
        }

        if (host.GodModeActive)
        {
            errors.Add("Legitimate gameplay red line violated: GodMode must remain disabled (godMode=false) for autonomous survival and observer runs.");
        }

        if (host.UnofficialDrmEmulatorDetected)
        {
            errors.Add("Refused host runtime reporting unofficial DRM bypass or Steam emulator artifacts.");
        }

        if ((host.ExposedCapabilities & ~ColonyCapabilityFlags.AllKnownCapabilities) != 0UL)
        {
            errors.Add("Host runtime reported undefined ColonyCapabilityFlags bits.");
        }
        else if ((host.ExposedCapabilities & ColonyCapabilityFlags.BaseSurvivalDefault) != ColonyCapabilityFlags.BaseSurvivalDefault)
        {
            warnings.Add("Host runtime exposes a reduced capability subset compared to BaseSurvivalDefault; planner will fail closed for missing domains.");
        }

        return new CompatibilityCheckResult(
            IsCompatible: errors.Count == 0,
            IsExactDocumentedBuild: exactBuild,
            SupportsPort17PerformanceBridge: host.IsAndroidPort17Host && errors.Count == 0,
            Errors: errors,
            Warnings: warnings);
    }
}

/// <summary>
/// Monotonic live-session execution lease binding a single consumed <see cref="ProposedCommand"/> to the
/// live adapter session nonce, planner authority epoch, world/map identity, and consumption tick.
/// Never resets on older-save reload, closing the CA-004-R2 older-save sequence-reuse gap.
/// </summary>
public readonly record struct ExecutionLeaseToken(
    ulong SessionNonce,
    AuthorityEpoch AuthorityEpoch,
    WorldId WorldId,
    MapId MapId,
    CommandId CommandId,
    ActionSignatureKey Signature,
    long ConsumedAtTick)
{
    public bool IsValid =>
        SessionNonce != 0UL &&
        AuthorityEpoch.IsValid &&
        WorldId.IsValid &&
        MapId.IsValid &&
        CommandId.IsValid &&
        ConsumedAtTick >= 0;
}

/// <summary>Clean-room main-thread execution sink implemented by the RimWorld 1.7 mod or synthetic simulator.</summary>
public interface IMainThreadActionSink
{
    ActionFeedbackOutcome ExecuteLegitimateAction(
        in ProposedCommand proposal,
        in ColonyStateSnapshot liveSnapshot,
        in ExecutionLeaseToken lease);
}

/// <summary>Clean-room reflection/runtime bridge composing with Port17's FrameRate and thermal telemetry.</summary>
public interface IPort17RuntimeBridge
{
    bool IsPort17RuntimePresent { get; }
    int CurrentTargetFpsCap { get; }
    Port17ScheduleMode CurrentScheduleMode { get; }
    int CurrentThermalStatus { get; }
    float RealizedToTargetTpsRatio { get; }

    bool TryApplyFrameRatePolicy(int targetFpsCap, Port17ScheduleMode scheduleMode);
}

/// <summary>Clean-room save/load persistence port mapped to Verse.Scribe in RimWorld 1.7 or memory slots in tests.</summary>
public interface ISaveStatePersistenceBridge
{
    void WriteSerializedState(string key, string utf8Payload);
    bool TryReadSerializedState(string key, out string utf8Payload);
    void ClearSerializedState(string key);
}

/// <summary>Result code for adapter-level scoped feedback reporting.</summary>
public enum ScopedFeedbackStatus : byte
{
    Accepted = 0,
    RejectedMalformedLease = 1,
    RejectedStaleSessionOrSaveReload = 2,
    RejectedStaleEpochOrWorld = 3,
    RejectedByPlannerCore = 4,
    RejectedWrongThread = 5,
}

/// <summary>Per-tick execution summary returned by <see cref="SynchronousMainThreadAdapter.StepAndExecuteOnMainThread"/>.</summary>
public readonly record struct AdapterTickOutcome(
    long GameTick,
    long FrameId,
    ulong SessionNonce,
    AuthorityEpoch AuthorityEpoch,
    TickStepSummary PlannerSummary,
    int AdvisoryProposalsCaptured,
    int ExecutableProposalsAttempted,
    int ExecutableProposalsSucceeded,
    int ExecutableProposalsFailed,
    int ExecutableProposalsRejectedAtBoundary,
    bool SkippedClassicInactive);
