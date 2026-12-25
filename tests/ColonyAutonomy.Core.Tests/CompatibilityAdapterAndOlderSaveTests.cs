using System;
using System.Threading;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Planning;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.State;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class CompatibilityAdapterAndOlderSaveTests
{
    [Fact]
    public void RimWorld17CompatibilityValidator_AcceptsDocumentedPort17Contract_AndFailsClosedOnViolations()
    {
        HostRuntimeDescriptor valid = HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault();
        CompatibilityCheckResult ok = RimWorld17CompatibilityValidator.ValidateHostRuntime(in valid);
        Assert.True(ok.IsCompatible);
        Assert.True(ok.IsExactDocumentedBuild);
        Assert.True(ok.SupportsPort17PerformanceBridge);
        Assert.Empty(ok.Errors);

        // Older RimWorld 1.6 rejected
        HostRuntimeDescriptor rw16 = valid with { RimWorldVersionString = "1.6.4400 rev100" };
        Assert.False(RimWorld17CompatibilityValidator.ValidateHostRuntime(in rw16).IsCompatible);

        // Missing Waylith.Windowing rejected
        HostRuntimeDescriptor noWindowing = valid with { HasWaylithWindowing = false };
        Assert.False(RimWorld17CompatibilityValidator.ValidateHostRuntime(in noWindowing).IsCompatible);

        // Outdated ModPrep (< v16) on Android rejected
        HostRuntimeDescriptor oldModPrep = valid with { ModPrepRulesVersion = 14 };
        Assert.False(RimWorld17CompatibilityValidator.ValidateHostRuntime(in oldModPrep).IsCompatible);

        // Harmony 2.x rejected
        HostRuntimeDescriptor oldHarmony = valid with { HarmonyVersion = "2.3.3" };
        Assert.False(RimWorld17CompatibilityValidator.ValidateHostRuntime(in oldHarmony).IsCompatible);

        // GodMode active rejected (legitimate gameplay red line)
        HostRuntimeDescriptor godMode = valid with { GodModeActive = true };
        Assert.False(RimWorld17CompatibilityValidator.ValidateHostRuntime(in godMode).IsCompatible);

        // Unofficial DRM emulator rejected
        HostRuntimeDescriptor drmBypass = valid with { UnofficialDrmEmulatorDetected = true };
        Assert.False(RimWorld17CompatibilityValidator.ValidateHostRuntime(in drmBypass).IsCompatible);

        // Adapter constructor refuses incompatible host fail-closed
        var world = new SyntheticColonyWorld(colonistCount: 6);
        var engine = new ColonyPlannerEngine(budget: PlannerBudgetConfig.CreateDeterministicDefault());
        Assert.Throws<InvalidOperationException>(() =>
            new SynchronousMainThreadAdapter(engine, world, world, drmBypass));
    }

    [Fact]
    public void RestoringOlderSave_ResetsSequence_YetRejectsDelayedFeedbackForReissuedCommandIdAndSignature()
    {
        // Mandatory CA-005 downstream integration regression from CA-004-R2 (issuecomment-8062666597):
        // Restoring an older save resets NextCommandSequence to the saved value. Even if the restored
        // timeline subsequently emits and consumes a new proposal with the EXACT SAME (CommandId, ActionSignatureKey),
        // delayed feedback carrying the pre-restore ExecutionLeaseToken MUST fail closed without mutating backoff.
        var world = new SyntheticColonyWorld(colonistCount: 10, seed: 4201)
        {
            ActiveIndoorFires = 0,
            CookedMeals = 40,
            RawFoodNutrition = 80.0f,
            EnclosedBeds = 10,
        };
        world.PrimeObserverFullCycle();

        var engine = new ColonyPlannerEngine(budget: PlannerBudgetConfig.CreateDeterministicDefault());
        var adapter = new SynchronousMainThreadAdapter(
            engine,
            world,
            world,
            HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault());

        adapter.BindNewWorldOrMap(world.WorldId, world.MapId);
        adapter.UpdatePolicy(ColonyPolicyConfig.CreateConservativeObserverDefaults(ProfileId.Survival));

        // 1. Save clean older checkpoint BEFORE any critical fire command is emitted
        adapter.SaveToPersistence(world);
        SyntheticWorldSaveSlot olderSaveSlot = world.CaptureWorldSaveSlot();

        // 2. Advance timeline and inject an indoor fire -> emit & manually consume proposal, capturing oldLease
        world.AdvanceSimulationTick(60);
        world.ActiveIndoorFires = 2;
        Assert.True(adapter.EnqueueCriticalEvent(
            CriticalEventKind.IndoorFireDetected, targetKey: 1, severityNormalized: 0.9f, currentTick: world.GameTick));

        ColonyStateSnapshot snapBeforeRestore = world.CaptureSnapshotSlice(16);
        TickStepSummary stepBefore = engine.StepTick(in snapBeforeRestore, frameId: 1);
        Assert.True(stepBefore.ProposalsEmitted >= 1);
        ProposedCommand oldProposal = engine.LastStepProposals[0];

        Assert.True(adapter.TryConsumeProposalWithLease(
            in oldProposal,
            in snapBeforeRestore,
            out ExecutionLeaseToken oldLease,
            out PreconditionValidationStatus oldConsumeStatus));
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, oldConsumeStatus);

        // 3. Restore the OLDER save (resets NextCommandSequence back to 0 and advances SessionNonce & AuthorityEpoch!)
        world.RestoreWorldSaveSlot(olderSaveSlot);
        Assert.True(adapter.TryLoadFromPersistence(world));
        Assert.True(adapter.CurrentSessionNonce > oldLease.SessionNonce);

        // 4. Advance the restored timeline identically so a NEW proposal is issued with the EXACT SAME CommandId & Signature!
        world.AdvanceSimulationTick(60);
        world.ActiveIndoorFires = 2;
        Assert.True(adapter.EnqueueCriticalEvent(
            CriticalEventKind.IndoorFireDetected, targetKey: 1, severityNormalized: 0.9f, currentTick: world.GameTick));

        ColonyStateSnapshot snapAfterRestore = world.CaptureSnapshotSlice(16);
        TickStepSummary stepAfter = engine.StepTick(in snapAfterRestore, frameId: 2);
        Assert.True(stepAfter.ProposalsEmitted >= 1);
        ProposedCommand reissuedProposal = engine.LastStepProposals[0];

        // Confirm sequence and signature collision actually occurred on the restored save!
        Assert.Equal(oldProposal.Id, reissuedProposal.Id);
        Assert.Equal(oldProposal.Signature, reissuedProposal.Signature);

        Assert.True(adapter.TryConsumeProposalWithLease(
            in reissuedProposal,
            in snapAfterRestore,
            out ExecutionLeaseToken newLease,
            out PreconditionValidationStatus newConsumeStatus));
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, newConsumeStatus);
        Assert.NotEqual(oldLease.SessionNonce, newLease.SessionNonce);

        // 5. Delayed failure feedback from pre-restore oldLease MUST be rejected fail-closed without polluting backoff!
        ScopedFeedbackStatus staleStatus = adapter.TryReportScopedFeedback(
            in oldLease,
            ActionFeedbackOutcome.FailedRejectedByEngine,
            reportedAtTick: snapAfterRestore.Header.GameTick,
            out _,
            out _);
        Assert.Equal(ScopedFeedbackStatus.RejectedStaleSessionOrSaveReload, staleStatus);
        Assert.False(engine.BackoffTable.IsInFailureBackoff(reissuedProposal.Signature, snapAfterRestore.Header.GameTick, out _));
        Assert.True(adapter.TotalStaleSessionFeedbackRejections >= 1);

        // 6. Legitimate synchronous feedback for newLease MUST still be accepted cleanly!
        ScopedFeedbackStatus freshStatus = adapter.TryReportScopedFeedback(
            in newLease,
            ActionFeedbackOutcome.Succeeded,
            reportedAtTick: snapAfterRestore.Header.GameTick,
            out FailureBackoffEntry acceptedEntry,
            out FeedbackRejectionReason coreReason);
        Assert.Equal(ScopedFeedbackStatus.Accepted, freshStatus);
        Assert.Equal(FeedbackRejectionReason.None, coreReason);
        Assert.Equal(ActionFeedbackOutcome.Succeeded, acceptedEntry.LastOutcome);
    }

    [Fact]
    public void Adapter_EnforcesMainThreadAffinity_ClassicZeroWork_AssistedAdvisory_AndSaveRoundTrip()
    {
        var world = new SyntheticColonyWorld(colonistCount: 8, seed: 5501)
        {
            CookedMeals = 0,
            RawFoodNutrition = 0.5f,
            ActiveMealBills = 0,
        };
        world.PrimeObserverFullCycle();

        var engine = new ColonyPlannerEngine(budget: PlannerBudgetConfig.CreateDeterministicDefault());
        var adapter = new SynchronousMainThreadAdapter(
            engine,
            world,
            world,
            HostRuntimeDescriptor.CreateDocumentedPort17SyntheticDefault());

        // 1. Default Classic mode executes 0 planner work and 0 game mutations
        AdapterTickOutcome classicOutcome = adapter.StepAndExecuteOnMainThread(frameId: 1);
        Assert.True(classicOutcome.SkippedClassicInactive);
        Assert.Equal(0, world.TotalAcceptedActions);

        // 2. Background thread invocation fails closed (without switching the test's own main thread)
        Exception? bgFailure = null;
        var bgThread = new Thread(() =>
        {
            try
            {
                Assert.Throws<InvalidOperationException>(() => adapter.StepAndExecuteOnMainThread(frameId: 2));
                var dummyLease = new ExecutionLeaseToken(1, AuthorityEpoch.Initial, world.WorldId, world.MapId, new CommandId(1), default, 0);
                ScopedFeedbackStatus wrongThread = adapter.TryReportScopedFeedback(
                    in dummyLease, ActionFeedbackOutcome.Succeeded, 1, out _, out _);
                Assert.Equal(ScopedFeedbackStatus.RejectedWrongThread, wrongThread);
            }
            catch (Exception ex)
            {
                bgFailure = ex;
            }
        });
        bgThread.Start();
        bgThread.Join();
        Assert.Null(bgFailure);

        // 3. Assisted mode captures advisory suggestions while executing ZERO mutations on the world
        ColonyPolicyConfig assisted = ColonyPolicyConfig.CreateConservativeObserverDefaults(ProfileId.Survival) with
        {
            Mode = AutonomyOperatingMode.Assisted,
        };
        adapter.UpdatePolicy(in assisted);
        int totalAdvisory = 0;
        for (int i = 0; i < 400; i++)
        {
            world.AdvanceSimulationTick();
            AdapterTickOutcome step = adapter.StepAndExecuteOnMainThread(frameId: i + 10);
            totalAdvisory += step.AdvisoryProposalsCaptured;
            Assert.Equal(0, step.ExecutableProposalsAttempted);
        }

        Assert.True(totalAdvisory > 0, "Expected Assisted mode to surface at least one advisory suggestion under food scarcity.");
        Assert.Equal(0, world.TotalAcceptedActions);

        // 4. Clean JSON save/load persistence round-trip preserves policy and advances SessionNonce
        string json = adapter.ExportPersistentEnvelopeJson();
        ulong nonceBefore = adapter.CurrentSessionNonce;
        adapter.ImportPersistentEnvelopeJson(json);
        Assert.Equal(AutonomyOperatingMode.Assisted, adapter.Engine.Policy.Mode);
        Assert.Equal(ProfileId.Survival, adapter.Engine.Policy.PrimaryProfile);
        Assert.True(adapter.CurrentSessionNonce > nonceBefore);
    }
}
