using System;
using System.Diagnostics;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Core.Abstractions;

/// <summary>
/// Injectable monotonic timestamp source separating deterministic fake-clock tests
/// from real host <see cref="Stopwatch"/> profiling.
/// </summary>
public interface IMonotonicClock
{
    long FrequencyTicksPerSecond { get; }
    long GetTimestampTicks();

    double ElapsedMicroseconds(long startTicks, long endTicks)
    {
        if (endTicks <= startTicks || FrequencyTicksPerSecond <= 0)
        {
            return 0.0;
        }

        return ((endTicks - startTicks) * 1_000_000.0) / FrequencyTicksPerSecond;
    }
}

/// <summary>Production monotonic clock backed by high-resolution <see cref="Stopwatch.GetTimestamp"/>.</summary>
public sealed class SystemStopwatchClock : IMonotonicClock
{
    public static readonly SystemStopwatchClock Instance = new();
    public long FrequencyTicksPerSecond => Stopwatch.Frequency;
    public long GetTimestampTicks() => Stopwatch.GetTimestamp();
}

/// <summary>
/// Deterministic fake clock for unit tests verifying cooperative slice and per-frame budget deferral
/// independently of host CPU speed or OS scheduling jitter.
/// </summary>
public sealed class DeterministicFakeClock : IMonotonicClock
{
    private long _currentMicroseconds;
    private readonly long _autoAdvanceMicrosecondsPerRead;

    public DeterministicFakeClock(long initialMicroseconds = 0, long autoAdvanceMicrosecondsPerRead = 0)
    {
        if (initialMicroseconds < 0 || autoAdvanceMicrosecondsPerRead < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialMicroseconds), "Fake clock values must be non-negative.");
        }

        _currentMicroseconds = initialMicroseconds;
        _autoAdvanceMicrosecondsPerRead = autoAdvanceMicrosecondsPerRead;
    }

    public long FrequencyTicksPerSecond => 1_000_000L;

    public long CurrentMicroseconds => _currentMicroseconds;

    public long GetTimestampTicks()
    {
        long now = _currentMicroseconds;
        _currentMicroseconds = checked(_currentMicroseconds + _autoAdvanceMicrosecondsPerRead);
        return now;
    }

    public void AdvanceMicroseconds(long deltaMicroseconds)
    {
        if (deltaMicroseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaMicroseconds), "Monotonic clock cannot move backwards.");
        }

        _currentMicroseconds = checked(_currentMicroseconds + deltaMicroseconds);
    }
}

/// <summary>
/// Abstract read-only boundary contract to be implemented by <c>ColonyAutonomy.Game</c> in CA-005
/// strictly on the main RimWorld simulation thread.
/// </summary>
public interface IGameWorldReader
{
    ColonyStateSnapshot CaptureSnapshotSlice(int maxEntitiesToScan);
}

/// <summary>
/// Abstract execution boundary contract to be implemented by <c>ColonyAutonomy.Game</c> in CA-005
/// strictly on the main RimWorld simulation thread after re-verifying <see cref="CommandPrecondition"/>
/// and single-consumption authority via <see cref="Engine.ColonyPlannerEngine.TryConsumeProposalForExecution"/>.
/// </summary>
public interface IGameCommandExecutor
{
    ActionExecutionFeedback ValidateAndExecuteOnMainThread(
        in ProposedCommand proposal,
        in ColonyStateSnapshot liveSnapshot,
        in ColonyPolicyConfig livePolicy,
        in ManualOverrideState liveOverride,
        AuthorityEpoch liveAuthorityEpoch = default);
}

/// <summary>
/// Decision-source abstraction preserving CA-014 Artificial Society research isolation (SYSTEM_ARCHITECTURE.md §6)
/// so future emergent directive providers can supply utility weight adjustments without modifying core validation or HTN logic.
/// </summary>
public interface IStrategicDirectiveWeightProvider
{
    float GetDomainWeight(
        DirectiveDomain domain,
        in ColonyPolicyConfig policy,
        in ColonyStateSnapshot snapshot);
}
