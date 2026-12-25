using System;
using System.Collections.Generic;
using System.Threading;
using ColonyAutonomy.Core.Abstractions;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Persistence;
using ColonyAutonomy.Core.Planning;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Profiles;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Scoring;
using ColonyAutonomy.Core.Simulation;
using ColonyAutonomy.Core.State;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

/// <summary>
/// Focused regression suite covering every CA-004-R1 external review finding across
/// fail-closed policy/risk/enum validation, canonical command-kind requirements,
/// immediate proposal invalidation and epoch/replay protection, T0 queue preservation,
/// sticky crisis heartbeat rediscovery, cooperative inter-stage budgets, HTN cursor/cap
/// reconciliation, and explicit placeholder gating for unimplemented strategic profiles.
/// </summary>
public sealed class ReviewRemediationRegressionTests
{
    [Fact]
    public void DefaultEngineConstruction_StartsInactiveInClassicMode_WithCooperativeRuntimeBudgetEnabled()
    {
        var engine = new ColonyPlannerEngine();

        Assert.Equal(AutonomyOperatingMode.Classic, engine.Policy.Mode);
        Assert.True(engine.Policy.PrimaryProfile.IsNone);
        Assert.True(engine.Budget.EnableWallClockDeferral);
        Assert.True(engine.CurrentAuthorityEpoch.IsValid);

        ColonyStateSnapshot urgentSnap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1),
            new MapId(1),
            new SnapshotGeneration(1),
            gameTick: 233,
            livingColonists: 8,
            nutritionDays: 1.0f,
            bleedingCount: 2,
            indoorFires: 2);

        Assert.False(engine.EnqueueCriticalEvent(CriticalEventKind.LifeThreateningInjury, 1, 1.0f, 233));
        TickStepSummary step = engine.StepTick(in urgentSnap);
        Assert.False(step.ExecutedAnyTier);
        Assert.Equal(0, step.ProposalsEmitted);
        Assert.True(engine.LastStepProposals.IsEmpty);
        Assert.Equal(0, engine.DecisionLedger.Count);

        // Once explicitly opted in by the observer, planning activates cleanly
        engine.UpdatePolicy(ColonyPolicyConfig.CreateConservativeObserverDefaults(), currentTick: 234);
        Assert.Equal(AutonomyOperatingMode.Observer, engine.Policy.Mode);
    }

    [Fact]
    public void AdversarialPolicyAndDirectExecutionGate_RejectUndefinedEnumsMasksNonFiniteOutOfRangeRiskAndUnoptedExperimenter()
    {
        ColonyPolicyConfig validObserver = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), gameTick: 100, livingColonists: 8, nutritionDays: 3.0f);

        // 1. ValidateAndClamp rejects undefined enum/flag values, uninitialized structs, NaN/out-of-range floats, and active Mode with ProfileId.None
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { Mode = (AutonomyOperatingMode)99 }).ValidateAndClamp());
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { GrantedPermissions = (PermissionCategory)0x8000_0000U }).ValidateAndClamp());
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { AssistedEnabledDomains = (DirectiveDomainMask)0x8000_0000U }).ValidateAndClamp());
        Assert.Throws<ArgumentException>(() => (validObserver with { PrimaryProfile = default }).ValidateAndClamp());
        Assert.Throws<ArgumentException>(() => (validObserver with { SecondaryProfile = default }).ValidateAndClamp());
        Assert.Throws<ArgumentException>(() => (validObserver with { TerminalObjective = default }).ValidateAndClamp());
        Assert.Throws<InvalidOperationException>(() => (validObserver with { PrimaryProfile = ProfileId.None }).ValidateAndClamp());

        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { RiskTolerance = float.NaN }).ValidateAndClamp());
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { RiskTolerance = float.PositiveInfinity }).ValidateAndClamp());
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { RiskTolerance = -0.01f }).ValidateAndClamp());
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { RiskTolerance = 1.01f }).ValidateAndClamp());
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { SecondaryProfileBlendWeight = float.NaN }).ValidateAndClamp());
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { SecondaryProfileBlendWeight = -0.05f }).ValidateAndClamp());
        Assert.Throws<ArgumentOutOfRangeException>(() => (validObserver with { SecondaryProfileBlendWeight = 0.55f }).ValidateAndClamp());

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ManualOverrideState(false, false, (DirectiveDomainMask)0x4000_0000U, 100L).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ManualOverrideState(false, false, DirectiveDomainMask.None, -5L).Validate());

        // 2. Direct public PolicyEvaluator.EvaluateActionGate rejects unvalidated structs, NaN risk, undefined modes/domains/flags, and unopted Experimenter
        PolicyGateVerdict nanActionRisk = PolicyEvaluator.EvaluateActionGate(
            in validObserver, ManualOverrideState.None, in snap, DirectiveDomain.FoodSecurity,
            PermissionCategory.None, ColonyCapabilityFlags.WorkPriorities, false, actionRiskLevel: float.NaN);
        Assert.False(nanActionRisk.Allowed);
        Assert.True((nanActionRisk.Constraints & PolicyConstraintFlags.InvalidPolicyConfiguration) != 0);

        PolicyGateVerdict outOfRangeActionRisk = PolicyEvaluator.EvaluateActionGate(
            in validObserver, ManualOverrideState.None, in snap, DirectiveDomain.FoodSecurity,
            PermissionCategory.None, ColonyCapabilityFlags.WorkPriorities, false, actionRiskLevel: -0.1f);
        Assert.False(outOfRangeActionRisk.Allowed);

        ColonyPolicyConfig rawNanPolicy = validObserver with { RiskTolerance = float.NaN };
        Assert.False(PolicyEvaluator.EvaluateActionGate(
            in rawNanPolicy, ManualOverrideState.None, in snap, DirectiveDomain.FoodSecurity,
            PermissionCategory.None, ColonyCapabilityFlags.WorkPriorities, false, 0.05f).Allowed);

        ColonyPolicyConfig rawUndefinedMode = validObserver with { Mode = (AutonomyOperatingMode)200 };
        Assert.False(PolicyEvaluator.EvaluateActionGate(
            in rawUndefinedMode, ManualOverrideState.None, in snap, DirectiveDomain.FoodSecurity,
            PermissionCategory.None, ColonyCapabilityFlags.WorkPriorities, false, 0.05f).Allowed);

        ColonyPolicyConfig rawUnoptedExperimenter = validObserver with
        {
            Mode = AutonomyOperatingMode.Experimenter,
            ExplicitExperimenterOptIn = false,
        };
        PolicyGateVerdict unoptedVerdict = PolicyEvaluator.EvaluateActionGate(
            in rawUnoptedExperimenter, ManualOverrideState.None, in snap, DirectiveDomain.FoodSecurity,
            PermissionCategory.None, ColonyCapabilityFlags.WorkPriorities, false, 0.05f);
        Assert.False(unoptedVerdict.Allowed);
        Assert.True((unoptedVerdict.Constraints & PolicyConstraintFlags.PermissionDenied) != 0);

        Assert.False(PolicyEvaluator.EvaluateActionGate(
            in validObserver, ManualOverrideState.None, in snap, DirectiveDomain.None,
            PermissionCategory.None, ColonyCapabilityFlags.None, false, 0.0f).Allowed);
        Assert.False(PolicyEvaluator.EvaluateActionGate(
            in validObserver, ManualOverrideState.None, in snap, (DirectiveDomain)99,
            PermissionCategory.None, ColonyCapabilityFlags.None, false, 0.0f).Allowed);
        Assert.False(PolicyEvaluator.EvaluateActionGate(
            in validObserver, ManualOverrideState.None, in snap, DirectiveDomain.FoodSecurity,
            (PermissionCategory)0x4000_0000U, ColonyCapabilityFlags.None, false, 0.0f).Allowed);
        Assert.False(PolicyEvaluator.EvaluateActionGate(
            in validObserver, ManualOverrideState.None, in snap, DirectiveDomain.FoodSecurity,
            PermissionCategory.None, (ColonyCapabilityFlags)(1UL << 60), false, 0.0f).Allowed);

        // 3. Other enum boundaries: ObservedValue MetricState, ResponseCurveKind, CriticalEventKind
        var badMetric = new ObservedValue<float>(5.0f, (MetricState)99, 100);
        Assert.False(badMetric.TryGetFresh(100, 500, out _, out _));

        var badCurve = new ResponseCurve((ResponseCurveKind)99, 0.0f, 10.0f, 1.0f, false);
        Assert.False(badCurve.TryEvaluate(5.0f, out _));

        var queue = new CriticalEventQueue(8);
        Assert.False(queue.Enqueue((CriticalEventKind)99, 1, 1.0f, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.RestoreCrisisFlags((ColonyCrisisFlags)0x8000_0000U));
    }

    [Fact]
    public void CanonicalCommandPolicyRegistry_EnforcesRiskAndPermissionFloorsBeforeProposalAndAtExecutionBoundary()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var detBudget = PlannerBudgetConfig.CreateDeterministicDefault();

        ColonyStateSnapshot surplusSnap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1),
            new MapId(1),
            new SnapshotGeneration(1),
            gameTick: 20,
            livingColonists: 10,
            nutritionDays: 16.0f,
            enclosedBeds: 12,
            defenseReadiness: 0.92f,
            capabilities: ColonyCapabilityFlags.BaseSurvivalDefault | ColonyCapabilityFlags.Expeditions | ColonyCapabilityFlags.EndgameTriggers);

        // 1. CA-G06 Military Power with OffensiveOperations + Expeditions granted, but RiskTolerance = 0.40 (< 0.55 canonical offensive risk) -> blocked BEFORE proposal!
        ColonyPolicyConfig lowRiskMilitary = ColonyPolicyConfig.CreateConservativeObserverDefaults(primaryProfile: ProfileId.MilitaryPower) with
        {
            GrantedPermissions = PermissionCategory.ConservativeObserverDefaults | PermissionCategory.OffensiveOperations | PermissionCategory.Expeditions,
            RiskTolerance = 0.40f,
        };
        var lowRiskEngine = new ColonyPlannerEngine(lowRiskMilitary, schedule, detBudget);
        _ = lowRiskEngine.StepTick(in surplusSnap);
        foreach (ProposedCommand c in lowRiskEngine.LastStepProposals)
        {
            Assert.NotEqual(CommandKind.LaunchOffensiveExpedition, c.Kind);
        }

        // 2. With RiskTolerance = 0.65 (>= 0.55), LaunchOffensiveExpedition IS emitted with canonical ActionRiskLevel >= 0.55
        ColonyPolicyConfig highRiskMilitary = lowRiskMilitary with { RiskTolerance = 0.65f };
        var highRiskEngine = new ColonyPlannerEngine(highRiskMilitary, schedule, detBudget);
        _ = highRiskEngine.StepTick(in surplusSnap);
        Assert.False(highRiskEngine.LastStepProposals.IsEmpty);
        ProposedCommand offensiveCmd = highRiskEngine.LastStepProposals[0];
        Assert.Equal(CommandKind.LaunchOffensiveExpedition, offensiveCmd.Kind);
        Assert.True(offensiveCmd.ActionRiskLevel >= 0.55f);

        // Valid under 0.65 risk tolerance
        Assert.Equal(
            PreconditionValidationStatus.ValidForExecution,
            offensiveCmd.Precondition.ValidateAtExecutionBoundary(in offensiveCmd, in surplusSnap, in highRiskMilitary, ManualOverrideState.None));

        // Lowering live RiskTolerance to 0.40 BEFORE execution revokes execution immediately!
        Assert.Equal(
            PreconditionValidationStatus.PolicyOrPermissionRevoked,
            offensiveCmd.Precondition.ValidateAtExecutionBoundary(in offensiveCmd, in surplusSnap, in lowRiskMilitary, ManualOverrideState.None));

        // Direct unopted Experimenter policy at execution boundary is rejected even without calling ValidateAndClamp
        ColonyPolicyConfig unoptedExpAtExec = highRiskMilitary with
        {
            Mode = AutonomyOperatingMode.Experimenter,
            ExplicitExperimenterOptIn = false,
        };
        ProposedCommand expCmd = offensiveCmd with
        {
            Precondition = offensiveCmd.Precondition with { ExpectedOperatingMode = AutonomyOperatingMode.Experimenter },
        };
        Assert.Equal(
            PreconditionValidationStatus.PolicyOrPermissionRevoked,
            expCmd.Precondition.ValidateAtExecutionBoundary(in expCmd, in surplusSnap, in unoptedExpAtExec, ManualOverrideState.None));

        // 3. Forged/downgraded ProposedCommand structs attempting to strip permissions, endgame flags, or risk are rejected fail-closed
        ColonyPolicyConfig allPermitted = highRiskMilitary with
        {
            GrantedPermissions = PermissionCategory.AllKnownPermissions,
            RiskTolerance = 0.95f,
        };
        ProposedCommand downgradedOffensive = offensiveCmd with { RequiredPermissions = PermissionCategory.None };
        Assert.Equal(
            PreconditionValidationStatus.MalformedProposalOrPolicy,
            downgradedOffensive.Precondition.ValidateAtExecutionBoundary(in downgradedOffensive, in surplusSnap, in allPermitted, ManualOverrideState.None));

        ProposedCommand downgradedRisk = offensiveCmd with { ActionRiskLevel = 0.05f };
        Assert.Equal(
            PreconditionValidationStatus.MalformedProposalOrPolicy,
            downgradedRisk.Precondition.ValidateAtExecutionBoundary(in downgradedRisk, in surplusSnap, in allPermitted, ManualOverrideState.None));

        ProposedCommand forgedEndgame = offensiveCmd with
        {
            Kind = CommandKind.TriggerIrreversibleEndgame,
            Signature = new ActionSignatureKey(CommandKind.TriggerIrreversibleEndgame, (int)DirectiveDomain.EndgameActivation, 0),
            RequiredPermissions = PermissionCategory.None,
            RequiredCapabilities = ColonyCapabilityFlags.EndgameTriggers,
            IsIrreversibleEndgameAction = false,
            ActionRiskLevel = 0.80f,
        };
        Assert.Equal(
            PreconditionValidationStatus.MalformedProposalOrPolicy,
            forgedEndgame.Precondition.ValidateAtExecutionBoundary(in forgedEndgame, in surplusSnap, in allPermitted, ManualOverrideState.None));

        ProposedCommand undefinedCmdKind = offensiveCmd with
        {
            Kind = (CommandKind)222,
            Signature = new ActionSignatureKey((CommandKind)222, 1, 0),
        };
        Assert.Equal(
            PreconditionValidationStatus.MalformedProposalOrPolicy,
            undefinedCmdKind.Precondition.ValidateAtExecutionBoundary(in undefinedCmdKind, in surplusSnap, in allPermitted, ManualOverrideState.None));

        // 4. Custom HTN primitive attempting to omit permissions/endgame flag for TriggerIrreversibleEndgame is floored to canonical gates
        var customEndgamePrim = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            TaskId: 1,
            CommandKind: CommandKind.TriggerIrreversibleEndgame,
            WorkFocus: WorkFocusTarget.None,
            DefaultQuantity: 1,
            CostClass: MutationCostClass.LightweightO1Update,
            RequiredPermissions: PermissionCategory.None,
            RequiredCapabilities: ColonyCapabilityFlags.None,
            IsIrreversibleEndgameAction: false,
            ExecutionGuard: ExpectedStateGuard.None,
            LocalizationKey: "CA.Command.TriggerIrreversibleEndgame",
            ExplicitRiskLevel: 0.0f));
        var customRoot = HtnTaskNode.CreateCompound(
            100,
            "CustomEndgameRoot",
            new HtnMethodSpec("AttemptUnpermittedEndgame", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [1]));
        var customNet = new HtnTaskNetwork(
            [customEndgamePrim, customRoot],
            new Dictionary<DirectiveDomain, int> { [DirectiveDomain.FoodSecurity] = 100 });
        var customDecomposer = new BoundedHtnDecomposer(customNet);
        ulong seq = 0;
        HtnResumeCursor cursor = HtnResumeCursor.None;
        Span<ProposedCommand> outBuf = new ProposedCommand[2];

        // Blocked because conservative policy denies IrreversibleEndgameEvents and RiskTolerance is 0.25 (< 0.75)
        HtnPlanOutcome blockedCustom = customDecomposer.Decompose(
            DirectiveDomain.FoodSecurity,
            0.9f,
            in surplusSnap,
            ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            ManualOverrideState.None,
            HtnPlannerLimits.CreateDefault(),
            new FailureBackoffTable(),
            ref seq,
            ref cursor,
            outBuf,
            out int customEmitted,
            out _);
        Assert.Equal(HtnPlanOutcome.BlockedByPermission, blockedCustom);
        Assert.Equal(0, customEmitted);
    }

    [Fact]
    public void ImmediateProposalInvalidation_ClearsLastStepProposalsAndPreventsPostStopOrPostRestoreReplay()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var policy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var engine = new ColonyPlannerEngine(policy, schedule, PlannerBudgetConfig.CreateDeterministicDefault());
        var world = new WorldId(10);
        var map = new MapId(1);

        // 1. UpdatePolicy invalidates LastStepProposals immediately and blocks old proposal even if reverted back!
        ColonyStateSnapshot snap1 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10, livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2);
        _ = engine.StepTick(in snap1);
        Assert.False(engine.LastStepProposals.IsEmpty);
        ProposedCommand prePolicyCmd = engine.LastStepProposals[0];

        engine.UpdatePolicy(ColonyPolicyConfig.CreateConservativeObserverDefaults(primaryProfile: ProfileId.MilitaryPower), currentTick: 10);
        Assert.True(engine.LastStepProposals.IsEmpty);
        Assert.Equal(PreconditionValidationStatus.StaleAuthorityEpoch, engine.ValidateProposalForExecution(in prePolicyCmd, in snap1));
        Assert.Equal(
            PreconditionValidationStatus.PolicyOrPermissionRevoked,
            prePolicyCmd.Precondition.ValidateAtExecutionBoundary(in prePolicyCmd, in snap1, engine.Policy, engine.ManualOverride));

        // Reverting policy back to Survival STILL rejects prePolicyCmd because AuthorityEpoch advanced
        engine.UpdatePolicy(policy, currentTick: 10);
        Assert.Equal(PreconditionValidationStatus.StaleAuthorityEpoch, engine.ValidateProposalForExecution(in prePolicyCmd, in snap1));

        // 2. EngageEmergencyStop -> ClearEmergencyStopAndResume: proposal issued before stop CANNOT execute after resume!
        ColonyStateSnapshot snap2 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(2), gameTick: 250, livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2);
        _ = engine.StepTick(in snap2);
        Assert.False(engine.LastStepProposals.IsEmpty);
        ProposedCommand preStopCmd = engine.LastStepProposals[0];
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.ValidateProposalForExecution(in preStopCmd, in snap2));

        engine.EngageEmergencyStop(clearPendingQueuesAndCommitments: false, currentTick: 251);
        Assert.True(engine.LastStepProposals.IsEmpty);
        Assert.NotEqual(PreconditionValidationStatus.ValidForExecution, engine.ValidateProposalForExecution(in preStopCmd, in snap2));

        engine.ClearEmergencyStopAndResume();
        Assert.True(engine.LastStepProposals.IsEmpty);
        Assert.Equal(PreconditionValidationStatus.StaleAuthorityEpoch, engine.ValidateProposalForExecution(in preStopCmd, in snap2));
        Assert.Equal(PreconditionValidationStatus.StaleAuthorityEpoch, engine.TryConsumeProposalForExecution(in preStopCmd, in snap2));

        // 3. SetManualOverride -> clear override: proposal issued before manual override CANNOT execute after unpause
        ColonyStateSnapshot snap3 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(3), gameTick: 500, livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2);
        _ = engine.StepTick(in snap3);
        Assert.False(engine.LastStepProposals.IsEmpty);
        ProposedCommand preOverrideCmd = engine.LastStepProposals[0];

        engine.SetManualOverride(new ManualOverrideState(IsPausedByPlayer: true, false, DirectiveDomainMask.None, -1L));
        Assert.True(engine.LastStepProposals.IsEmpty);
        engine.SetManualOverride(ManualOverrideState.None);
        Assert.Equal(PreconditionValidationStatus.StaleAuthorityEpoch, engine.ValidateProposalForExecution(in preOverrideCmd, in snap3));

        // 4. BindNewWorldOrMap (even to same WorldId/MapId) invalidates LastStepProposals and prior proposals immediately
        ColonyStateSnapshot snap4 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(4), gameTick: 750, livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2);
        _ = engine.StepTick(in snap4);
        Assert.False(engine.LastStepProposals.IsEmpty);
        ProposedCommand preRebindCmd = engine.LastStepProposals[0];

        engine.BindNewWorldOrMap(world, map);
        Assert.True(engine.LastStepProposals.IsEmpty);
        Assert.Equal(PreconditionValidationStatus.StaleAuthorityEpoch, engine.ValidateProposalForExecution(in preRebindCmd, in snap4));

        // 5. RestorePersistentState invalidates in-flight proposals captured prior to restore while preserving pending T0 events
        ColonyStateSnapshot snap5 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 900, livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2);
        _ = engine.StepTick(in snap5);
        Assert.False(engine.LastStepProposals.IsEmpty);
        ProposedCommand preRestoreCmd = engine.LastStepProposals[0];
        engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, targetKey: 9, severityNormalized: 0.95f, currentTick: 900);

        PlannerPersistentStateDto exported = engine.ExportPersistentState();
        engine.RestorePersistentState(exported);
        Assert.True(engine.LastStepProposals.IsEmpty);
        Assert.Equal(1, engine.EventQueue.Count);
        Assert.Equal(PreconditionValidationStatus.StaleAuthorityEpoch, engine.ValidateProposalForExecution(in preRestoreCmd, in snap5));
    }

    [Fact]
    public void ClearEmergencyStopAndResume_PreservesActiveManualDomainOverridesAndPlayerPause()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule,
            PlannerBudgetConfig.CreateDeterministicDefault());
        var world = new WorldId(1);
        var map = new MapId(1);

        // 1. Domain lockout on FoodSecurity until tick 1,000 survives EngageEmergencyStop -> ClearEmergencyStopAndResume
        engine.SetManualOverride(new ManualOverrideState(
            IsPausedByPlayer: false,
            IsEmergencyStopped: false,
            OverriddenDomains: DirectiveDomainMask.FoodSecurity,
            OverrideExpiresAtTick: 1_000L));

        engine.EngageEmergencyStop(clearPendingQueuesAndCommitments: true, currentTick: 50);
        Assert.True(engine.ManualOverride.IsEmergencyStopped);
        Assert.Equal(DirectiveDomainMask.FoodSecurity, engine.ManualOverride.OverriddenDomains);

        engine.ClearEmergencyStopAndResume();
        Assert.False(engine.ManualOverride.IsEmergencyStopped);
        Assert.False(engine.ManualOverride.IsPausedByPlayer);
        Assert.True(engine.ManualOverride.IsDomainOverridden(DirectiveDomain.FoodSecurity, currentTick: 100));

        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 100, livingColonists: 8, nutritionDays: 2.0f, enclosedBeds: 4);
        _ = engine.StepTick(in snap);
        foreach (ProposedCommand c in engine.LastStepProposals)
        {
            Assert.NotEqual(DirectiveDomain.FoodSecurity, c.SourceDirective);
        }

        // 2. Player pause (IsPausedByPlayer = true) ALSO survives EngageEmergencyStop -> ClearEmergencyStopAndResume
        engine.SetManualOverride(new ManualOverrideState(
            IsPausedByPlayer: true,
            IsEmergencyStopped: false,
            OverriddenDomains: DirectiveDomainMask.None,
            OverrideExpiresAtTick: -1L));
        engine.EngageEmergencyStop(clearPendingQueuesAndCommitments: false, currentTick: 110);
        engine.ClearEmergencyStopAndResume();

        Assert.False(engine.ManualOverride.IsEmergencyStopped);
        Assert.True(engine.ManualOverride.IsPausedByPlayer);

        ColonyStateSnapshot pausedSnap = snap with { Header = snap.Header with { GameTick = 120, Generation = new SnapshotGeneration(2) } };
        TickStepSummary pausedStep = engine.StepTick(in pausedSnap);
        Assert.Equal(0, pausedStep.ProposalsEmitted);
        Assert.Equal(DecisionOutcome.BlockedByManualOverride, pausedStep.LastOutcome);
    }

    [Fact]
    public void SingleUseProposalConsumptionAndFeedbackIdentity_PreventSameTickDuplicateExecutionReplayAndDoubleFailureCounting()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var engine = new ColonyPlannerEngine(
            ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule,
            PlannerBudgetConfig.CreateDeterministicDefault());

        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(3), new MapId(1), new SnapshotGeneration(1), gameTick: 50, livingColonists: 8, nutritionDays: 2.5f, cookedMeals: 2);

        _ = engine.StepTick(in snap);
        Assert.True(engine.LastStepProposals.Length >= 1);
        ProposedCommand cmd = engine.LastStepProposals[0];

        // First consumption succeeds; same-tick duplicate and subsequent-tick replay both reject!
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.TryConsumeProposalForExecution(in cmd, in snap));
        Assert.Equal(PreconditionValidationStatus.AlreadyConsumedOrSuperseded, engine.TryConsumeProposalForExecution(in cmd, in snap));

        ColonyStateSnapshot nextTickSnap = snap with { Header = snap.Header with { GameTick = 51, Generation = new SnapshotGeneration(2) } };
        Assert.Equal(PreconditionValidationStatus.AlreadyConsumedOrSuperseded, engine.TryConsumeProposalForExecution(in cmd, in nextTickSnap));

        // Terminal feedback is accepted at most once per consumed proposal; any second report fails closed without altering backoff!
        var fb = new ActionExecutionFeedback(cmd.Id, cmd.Signature, ActionFeedbackOutcome.FailedMissingResources, ReportedAtTick: 50);
        FailureBackoffEntry b1 = engine.RecordCommandFeedback(in fb);
        Assert.Equal(1, b1.ConsecutiveFailures);
        Assert.False(engine.TryRecordCommandFeedback(in fb, out _, out FeedbackRejectionReason dupReason));
        Assert.Equal(FeedbackRejectionReason.DuplicateTerminalFeedback, dupReason);
        Assert.Throws<InvalidOperationException>(() => engine.RecordCommandFeedback(in fb));
        Assert.True(engine.BackoffTable.IsInFailureBackoff(cmd.Signature, currentTick: 50, out FailureBackoffEntry afterDup));
        Assert.Equal(1, afterDup.ConsecutiveFailures);

        // Tampered feedback signature (checked on a second freshly consumed proposal) or forged future CommandId is rejected
        Assert.True(engine.LastStepProposals.Length >= 2);
        ProposedCommand cmd2 = engine.LastStepProposals[1];
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, engine.TryConsumeProposalForExecution(in cmd2, in snap));
        var mismatchedSig = new ActionExecutionFeedback(cmd2.Id, new ActionSignatureKey(CommandKind.BuildBasicShelterBeds, 99, 99), ActionFeedbackOutcome.FailedMissingResources, ReportedAtTick: 50);
        Assert.Throws<ArgumentException>(() => engine.RecordCommandFeedback(in mismatchedSig));

        var forgedFutureId = fb with { CommandId = new CommandId(99_999UL) };
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.RecordCommandFeedback(in forgedFutureId));
    }

    [Fact]
    public void CriticalEvents_ArePreservedAcrossMutationCapsCancellationAndWallClockExhaustion_AndOverflowCrisesRecoverOnHeartbeat()
    {
        // Part 1: Verify zero dropped T0 events across MaxLightweightMutationsPerTick (2), CancellationToken, and wall-clock exhaustion
        var fakeClock = new DeterministicFakeClock(initialMicroseconds: 0, autoAdvanceMicrosecondsPerRead: 0);
        PlannerBudgetConfig budget = PlannerBudgetConfig.CreateCooperativeRuntimeDefault() with
        {
            MaxEventsProcessedPerTick = 4,
            MaxLightweightMutationsPerTick = 2,
            MaxTickSliceMicroseconds = 250.0,
            MaxCumulativeFrameMicroseconds = 750.0,
        };
        var schedule = new PlannerScheduleConfig(60, 500, 17, 2500, 83, 15000, 197);
        var engine = new ColonyPlannerEngine(
            ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule,
            budget,
            clock: fakeClock,
            eventQueueCapacity: 4);

        var world = new WorldId(1);
        var map = new MapId(1);

        // Enqueue 4 distinct actionable events into capacity-4 queue, plus a 5th fire event that overflows into sticky MassFireCrisis!
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 101, severityNormalized: 0.9f, currentTick: 1));
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 102, severityNormalized: 0.9f, currentTick: 1));
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 103, severityNormalized: 0.9f, currentTick: 1));
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.LifeThreateningInjury, targetKey: 201, severityNormalized: 1.0f, currentTick: 1));
        Assert.False(engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, targetKey: 301, severityNormalized: 0.95f, currentTick: 1));
        Assert.Equal(1, engine.EventQueue.TotalOverflowCount);
        Assert.True((engine.EventQueue.ActiveCrisisFlags & ColonyCrisisFlags.MassFireCrisis) != 0);

        ColonyStateSnapshot crisisSnap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10,
            livingColonists: 10, bleedingCount: 1, injuredCount: 1, indoorFires: 2, hostileThreatRatio: 0.7f);

        // Tick 10 with pre-cancelled token: 0 events dequeued or lost!
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            TickStepSummary cancelled = engine.StepTick(in crisisSnap, frameId: 1, cancellationToken: cts.Token);
            Assert.True(cancelled.Cancelled);
            Assert.Equal(0, cancelled.CriticalEventsDrained);
            Assert.Equal(4, engine.EventQueue.Count);
        }

        // Retry Tick 10 uncancelled: drains 2 events (capped by MaxLightweightMutationsPerTick = 2) and PRESERVES the other 2!
        TickStepSummary step1 = engine.StepTick(in crisisSnap, frameId: 1);
        Assert.Equal(2, step1.CriticalEventsDrained);
        Assert.Equal(2, step1.ProposalsEmitted);
        Assert.True(step1.DeferredByBudget);
        Assert.Equal(2, engine.EventQueue.Count);

        // Simulate frame cumulative wall-clock exhaustion on Tick 11 (same frameId = 1) -> preserves remaining 2 events without dropping!
        var exhaustedClock = new DeterministicFakeClock(initialMicroseconds: 0, autoAdvanceMicrosecondsPerRead: 300);
        var clockEngine = new ColonyPlannerEngine(
            ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule,
            budget,
            clock: exhaustedClock,
            eventQueueCapacity: 4);
        clockEngine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, 1, 0.95f, 10);
        TickStepSummary wallDeferred = clockEngine.StepTick(in crisisSnap, frameId: 1);
        Assert.True(wallDeferred.DeferredByWallClock);
        Assert.Equal(0, wallDeferred.CriticalEventsDrained);
        Assert.Equal(1, clockEngine.EventQueue.Count);

        // Tick 11 on main engine (new frameId = 2): drains the remaining 2 queued events cleanly!
        ColonyStateSnapshot snap11 = crisisSnap with { Header = crisisSnap.Header with { GameTick = 11, Generation = new SnapshotGeneration(2) } };
        TickStepSummary step2 = engine.StepTick(in snap11, frameId: 2);
        Assert.Equal(2, step2.CriticalEventsDrained);
        Assert.Equal(2, step2.ProposalsEmitted);
        Assert.Equal(0, engine.EventQueue.Count);

        // Part 2: Sticky MassFireCrisis recovery on T0 safety heartbeat (tick 60)!
        // Even though IndoorFireDetected(301) overflowed the queue at tick 1, fires are still burning (indoorFires = 2),
        // so the T0 heartbeat at tick 60 rediscovers the fire crisis and emits ExtinguishCriticalFire!
        ColonyStateSnapshot hb60 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(3), gameTick: 60,
            livingColonists: 10, bleedingCount: 0, injuredCount: 0, indoorFires: 2, hostileThreatRatio: 0.0f);
        TickStepSummary hbStep = engine.StepTick(in hb60, frameId: 3);
        Assert.True(hbStep.ProposalsEmitted >= 1);
        Assert.Contains(engine.LastStepProposals.ToArray(), c => c.Kind == CommandKind.ExtinguishCriticalFire);
        // MassFireCrisis remains active while fires > 0, while resolved Raid and Casualty flags were cleared!
        Assert.Equal(ColonyCrisisFlags.MassFireCrisis, engine.EventQueue.ActiveCrisisFlags);

        // Once fires are extinguished at tick 120 heartbeat, MassFireCrisis clears and logs CrisisResolved
        ColonyStateSnapshot hb120Safe = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(4), gameTick: 120,
            livingColonists: 10, bleedingCount: 0, injuredCount: 0, indoorFires: 0, hostileThreatRatio: 0.0f);
        _ = engine.StepTick(in hb120Safe, frameId: 4);
        Assert.Equal(ColonyCrisisFlags.None, engine.EventQueue.ActiveCrisisFlags);
        Assert.Equal(HistoricalMilestoneKind.CrisisResolved, engine.MilestoneLedger.Latest.Kind);
    }

    [Fact]
    public void RepeatedSameTickCalls_SuppressDuplicateScheduledEvaluation_WhileAllowingMidTickCriticalEvents()
    {
        var schedule = new PlannerScheduleConfig(60, T1OperationalIntervalTicks: 10, 0, T2StrategicIntervalTicks: 10, 0, 15_000, 0);
        ColonyPolicyConfig assisted = ColonyPolicyConfig.CreateConservativeObserverDefaults() with
        {
            Mode = AutonomyOperatingMode.Assisted,
            AssistedEnabledDomains = DirectiveDomainMask.AllCoreSurvival,
        };
        PlannerBudgetConfig budget = PlannerBudgetConfig.CreateDeterministicDefault() with
        {
            MaxLightweightMutationsPerTick = 3,
        };
        var engine = new ColonyPlannerEngine(assisted, schedule, budget);
        var world = new WorldId(1);
        var map = new MapId(1);

        ColonyStateSnapshot snap10 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10, livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2);

        TickStepSummary firstCall = engine.StepTick(in snap10);
        Assert.Equal(2, firstCall.ProposalsEmitted);
        Assert.Equal(2, engine.CurrentTickLightweightMutations);
        int ledgerAfterFirst = engine.DecisionLedger.Count;

        // Second call on identical tick 10 is an idempotent no-op (zero duplicate proposals, zero duplicate decision records)
        TickStepSummary duplicateCall = engine.StepTick(in snap10);
        Assert.False(duplicateCall.ExecutedAnyTier);
        Assert.Equal(0, duplicateCall.ProposalsEmitted);
        Assert.True(engine.LastStepProposals.IsEmpty);
        Assert.Equal(ledgerAfterFirst, engine.DecisionLedger.Count);

        // Enqueueing a new T0 critical event at tick 10 drains ONLY the new T0 event using the 3rd and final lightweight slot (3/3) without re-running T1/T2
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, targetKey: 5, severityNormalized: 1.0f, currentTick: 10));
        ColonyStateSnapshot snap10Fire = snap10 with
        {
            Header = snap10.Header with { Generation = new SnapshotGeneration(2) },
            Safety = snap10.Safety with { ActiveIndoorFiresCount = ObservedValue.Known(1, 10) },
        };
        TickStepSummary midTickEventCall = engine.StepTick(in snap10Fire);
        Assert.Equal(1, midTickEventCall.CriticalEventsDrained);
        Assert.Equal(0, midTickEventCall.DirectivesEvaluated);
        Assert.Equal(1, midTickEventCall.ProposalsEmitted);
        Assert.Equal(3, engine.CurrentTickLightweightMutations);
        Assert.Equal(CommandKind.ExtinguishCriticalFire, engine.LastStepProposals[0].Kind);
    }

    [Fact]
    public void DeferredHtnResumptionAndPartialMutationCaps_RetryDeterministicallyAndReconcileWithStateChanges()
    {
        // Part 1: Earlier failed root method consumes part of MaxExpandedNodesPerSlice (4); valid Method 1 (needs 3 nodes)
        // hits NodeLimitReached on slice 1 -> cursor saves NextRootMethodIndex = 1 (NOT skipping Method 1!) and succeeds on slice 2!
        var pCook = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            1, CommandKind.AdjustWorkPriorityFocus, WorkFocusTarget.Cooking, 1,
            MutationCostClass.LightweightO1Update, PermissionCategory.None, ColonyCapabilityFlags.WorkPriorities,
            false, ExpectedStateGuard.None, "CA.Command.FocusCooking"));
        var pBill = HtnTaskNode.CreatePrimitive(new HtnPrimitiveSpec(
            2, CommandKind.EnsureMealProductionBill, WorkFocusTarget.Cooking, 8,
            MutationCostClass.LightweightO1Update, PermissionCategory.None, ColonyCapabilityFlags.ProductionBills,
            false, ExpectedStateGuard.None, "CA.Command.EnsureMealProductionBill"));
        var cFailSub = HtnTaskNode.CreateCompound(
            20,
            "FailingCompound",
            new HtnMethodSpec(
                "RequiresUnavailableRawFood",
                PermissionCategory.None,
                ColonyCapabilityFlags.None,
                false,
                static (in ColonyStateSnapshot s, in ColonyPolicyConfig policyArg) =>
                    s.Resources.RawFoodNutritionAvailable.TryGetFresh(s.Header.GameTick, s.Header.MaxMetricStalenessTicks, out float r, out _) && r > 999.0f,
                [1]));
        var rootMulti = HtnTaskNode.CreateCompound(
            100,
            "RootMulti",
            new HtnMethodSpec("Branch0ConsumesBudgetThenFails", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [20]),
            new HtnMethodSpec("Branch1ValidTwoPrimitives", PermissionCategory.None, ColonyCapabilityFlags.None, false, null, [1, 2]));

        var customNet = new HtnTaskNetwork(
            [pCook, pBill, cFailSub, rootMulti],
            new Dictionary<DirectiveDomain, int> { [DirectiveDomain.FoodSecurity] = 100 });
        var decomposer = new BoundedHtnDecomposer(customNet);
        var backoff = new FailureBackoffTable();
        var limits = new HtnPlannerLimits(MaxDepth: 3, MaxExpandedNodesPerSlice: 3, MaxProposalsPerPlan: 3, ProposalValidityHorizonTicks: 600).Validate();

        var world = new WorldId(1);
        var map = new MapId(1);
        ColonyStateSnapshot snap1 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10, livingColonists: 6, nutritionDays: 3.0f, rawFood: 10.0f);
        ColonyPolicyConfig policy = ColonyPolicyConfig.CreateConservativeObserverDefaults();

        ulong seq = 0;
        HtnResumeCursor cursor = HtnResumeCursor.None;
        Span<ProposedCommand> buf = new ProposedCommand[4];

        // Slice 1: Root(1) + cFailSub(2) fails -> Branch 1 starts at expandedNodes=2, expands pCook(3), hits cap 3 before pBill!
        HtnPlanOutcome s1 = decomposer.Decompose(
            DirectiveDomain.FoodSecurity, 0.8f, in snap1, in policy, ManualOverrideState.None,
            in limits, backoff, ref seq, ref cursor, buf, out int emitted1, out _,
            authorityEpoch: AuthorityEpoch.Initial, primaryMetricValue: 3.0f);
        Assert.Equal(HtnPlanOutcome.DeferredNodeLimitReached, s1);
        Assert.Equal(0, emitted1);
        Assert.True(cursor.IsActive);
        Assert.Equal(1, cursor.NextRootMethodIndex); // Retries Branch 1, does NOT skip it!

        // Slice 2 (unchanged metric 3.0f): resumes at Branch 1 with full 3-node slice budget (Root=1, pCook=2, pBill=3) and emits BOTH!
        ColonyStateSnapshot snap2 = snap1 with { Header = snap1.Header with { GameTick = 11, Generation = new SnapshotGeneration(2) } };
        HtnPlanOutcome s2 = decomposer.Decompose(
            DirectiveDomain.FoodSecurity, 0.8f, in snap2, in policy, ManualOverrideState.None,
            in limits, backoff, ref seq, ref cursor, buf, out int emitted2, out _,
            authorityEpoch: AuthorityEpoch.Initial, primaryMetricValue: 3.0f);
        Assert.Equal(HtnPlanOutcome.PlanFound, s2);
        Assert.Equal(2, emitted2);

        // If state changes materially while a cursor is pending (e.g., rawFood arrives > 999 and primaryMetric shifts), cursor restarts at Branch 0!
        cursor = new HtnResumeCursor(
            DirectiveDomain.FoodSecurity, NextRootMethodIndex: 1, world, map,
            new SnapshotGeneration(2), AuthorityEpoch.Initial, CreatedAtTick: 11, SourcePrimaryMetric: 3.0f);
        ColonyStateSnapshot changedStateSnap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(3), gameTick: 12, livingColonists: 6, nutritionDays: 6.5f, rawFood: 1_500.0f);
        HtnPlanOutcome sChanged = decomposer.Decompose(
            DirectiveDomain.FoodSecurity, 0.6f, in changedStateSnap, in policy, ManualOverrideState.None,
            in limits, backoff, ref seq, ref cursor, buf, out int emittedChanged, out _,
            authorityEpoch: AuthorityEpoch.Initial, primaryMetricValue: 6.5f);
        Assert.Equal(HtnPlanOutcome.PlanFound, sChanged);
        Assert.Equal(1, emittedChanged); // Branch 0 ([20] -> [1]) ran instead of skipping to Branch 1!

        // Part 2: Engine partial-plan mutation cap deferral & state-change reconciliation
        // Schedule T1 only at tick 10 (next T1 not until tick 260), MaxLightweightMutationsPerTick = 2.
        var schedule = new PlannerScheduleConfig(60, T1OperationalIntervalTicks: 250, T1StaggerOffsetTicks: 240, T2StrategicIntervalTicks: 2500, 0, 15000, 0);
        var engine = new ColonyPlannerEngine(policy, schedule, PlannerBudgetConfig.CreateDeterministicDefault());

        // On tick 10, enqueue 1 T0 temperature hazard event (consumes 1 of 2 lightweight mutations via RouteCiviliansToSafeArea),
        // while FoodSecurity wants [FocusCooking, EnsureMealProductionBill]
        engine.EnqueueCriticalEvent(CriticalEventKind.ExtremeTemperatureHazard, targetKey: 1, severityNormalized: 0.90f, currentTick: 10);
        ColonyStateSnapshot partialSnap10 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10,
            livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2, rawFood: 30.0f, indoorFires: 0);

        TickStepSummary tick10 = engine.StepTick(in partialSnap10);
        Assert.Equal(2, tick10.ProposalsEmitted);
        Assert.Equal(CommandKind.RouteCiviliansToSafeArea, engine.LastStepProposals[0].Kind);
        Assert.Equal(CommandKind.AdjustWorkPriorityFocus, engine.LastStepProposals[1].Kind);
        Assert.True(tick10.DeferredByBudget);
        Assert.True(engine.HasPendingDeferredPlanningWork);

        // On tick 11 (NOT a scheduled T1 tick!), engine automatically retries deferred planning, skips cooling-down FocusCooking,
        // and emits the deferred sibling EnsureMealProductionBill!
        ColonyStateSnapshot partialSnap11 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(2), gameTick: 11,
            livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2, rawFood: 30.0f, indoorFires: 0);
        TickStepSummary tick11 = engine.StepTick(in partialSnap11);
        Assert.Equal(1, tick11.ProposalsEmitted);
        Assert.Equal(CommandKind.EnsureMealProductionBill, engine.LastStepProposals[0].Kind);
        Assert.False(engine.HasPendingDeferredPlanningWork);
    }

    [Fact]
    public void StrategicProfileCatalog_ExplicitlyBlocksAll24UnimplementedPlaceholderProfilesEvenWhenAllDlcsActive()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);
        var detBudget = PlannerBudgetConfig.CreateDeterministicDefault();
        ColonyCapabilityFlags allCapsAndDlcs = ColonyCapabilityFlags.AllKnownCapabilities;

        int operationalCount = 0;
        int placeholderCount = 0;

        foreach (StrategicProfileMetadata meta in StrategicProfileCatalog.AllProfiles)
        {
            ProfileAvailabilityStatus availability = StrategicProfileCatalog.EvaluateAvailability(meta.Id, allCapsAndDlcs);

            if (meta.Id == ProfileId.Survival || meta.Id == ProfileId.MilitaryPower)
            {
                operationalCount++;
                Assert.True(meta.IsImplementedInCoreMvp);
                Assert.NotEqual(ProfileImplementationStatus.PlaceholderUnavailable, meta.ImplementationStatus);
                Assert.Equal(ProfileAvailabilityStatus.Available, availability);
                Assert.True(StrategicProfileCatalog.TryGetWeights(meta.Id, out StrategicProfileWeights w));
                Assert.NotNull(w);
            }
            else
            {
                placeholderCount++;
                Assert.False(meta.IsImplementedInCoreMvp);
                Assert.Equal(ProfileImplementationStatus.PlaceholderUnavailable, meta.ImplementationStatus);
                Assert.Equal(ProfileAvailabilityStatus.UnimplementedPlaceholder, availability);
                Assert.False(StrategicProfileCatalog.TryGetWeights(meta.Id, out _));

                // Selecting any unimplemented placeholder profile (e.g. CA-G02 Utopian Society or CA-G18 Machine Civilization WITH Biotech active)
                // NEVER silently impersonates Survival — it fails closed with UnimplementedProfileUnavailable and zero executable mutations!
                ColonyPolicyConfig placeholderPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults(primaryProfile: meta.Id) with
                {
                    GrantedPermissions = PermissionCategory.AllKnownPermissions,
                    RiskTolerance = 0.90f,
                };
                var engine = new ColonyPlannerEngine(placeholderPolicy, schedule, detBudget);
                ColonyStateSnapshot urgentSnap = SyntheticScenarioHarness.CreateSnapshot(
                    new WorldId(1), new MapId(1), new SnapshotGeneration(1), gameTick: 10,
                    livingColonists: 8, nutritionDays: 2.0f, enclosedBeds: 2, capabilities: allCapsAndDlcs);

                TickStepSummary step = engine.StepTick(in urgentSnap);
                Assert.Equal(DecisionOutcome.ContradictionFallback, step.LastOutcome);
                foreach (ProposedCommand cmd in engine.LastStepProposals)
                {
                    Assert.False(cmd.IsExecutableMutation);
                }

                Assert.True((engine.DecisionLedger.Latest.ActiveConstraints & PolicyConstraintFlags.UnimplementedProfileUnavailable) != 0);
            }
        }

        Assert.Equal(2, operationalCount);
        Assert.Equal(24, placeholderCount);
    }

    [Fact]
    public void AuthoritativeProposalLedger_FailsClosedBeyond64EvictionsOnUnissuedHtnSequencesAndOnDuplicateOrLateFeedback()
    {
        var world = new WorldId(7);
        var map = new MapId(1);
        var observerPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults();
        var everyTickSchedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 15_000, 0);

        // Part A: Actual skipped/unissued HTN candidate sequence <= _nextCommandSequence fails closed
        PlannerBudgetConfig singleLightBudget = PlannerBudgetConfig.CreateDeterministicDefault() with
        {
            MaxLightweightMutationsPerTick = 1,
        };
        var htnEngine = new ColonyPlannerEngine(observerPolicy, everyTickSchedule, singleLightBudget);
        ColonyStateSnapshot snap10 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10, livingColonists: 8, nutritionDays: 2.5f, cookedMeals: 1);

        TickStepSummary s10 = htnEngine.StepTick(in snap10);
        Assert.Equal(1, s10.ProposalsEmitted);
        ProposedCommand emitted1 = htnEngine.LastStepProposals[0];
        ulong allocatedHeadSeq = htnEngine.ExportPersistentState().NextCommandSequence;
        Assert.True(allocatedHeadSeq > emitted1.Id.Sequence); // Sequence 2 was allocated inside HTN but skipped by MaxLightweightMutationsPerTick = 1!

        ulong skippedSequence = emitted1.Id.Sequence + 1UL;
        Assert.True(CommandPolicyRegistry.TryGetCanonicalSpec(CommandKind.EnsureMealProductionBill, WorkFocusTarget.Cooking, out CanonicalCommandSpec mealCanonical));
        ProposedCommand forgedSkippedProposal = new(
            Id: new CommandId(skippedSequence),
            Signature: new ActionSignatureKey(CommandKind.EnsureMealProductionBill, (int)DirectiveDomain.FoodSecurity, 0),
            SourceDirective: DirectiveDomain.FoodSecurity,
            Kind: CommandKind.EnsureMealProductionBill,
            WorkFocus: WorkFocusTarget.Cooking,
            TargetQuantity: 8,
            CostClass: mealCanonical.MinimumCostClass,
            DeliveryMode: CommandDeliverySemantics.ExecutableInObserverMode,
            RequiredPermissions: mealCanonical.RequiredPermissions,
            RequiredCapabilities: mealCanonical.RequiredCapabilities,
            IsIrreversibleEndgameAction: mealCanonical.IsIrreversibleEndgameAction,
            ActionRiskLevel: mealCanonical.MinimumRiskLevel,
            IsExperimentalSessionTagged: false,
            UtilityScore: emitted1.UtilityScore,
            LocalizationKey: "CA.Command.EnsureMealProductionBill",
            Precondition: emitted1.Precondition with { Guard = ExpectedStateGuard.None });

        Assert.Equal(PreconditionValidationStatus.MalformedProposalOrPolicy, htnEngine.ValidateProposalForExecution(in forgedSkippedProposal, in snap10));
        Assert.Equal(PreconditionValidationStatus.MalformedProposalOrPolicy, htnEngine.TryConsumeProposalForExecution(in forgedSkippedProposal, in snap10));
        Assert.False(htnEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(forgedSkippedProposal.Id, forgedSkippedProposal.Signature, ActionFeedbackOutcome.FailedMissingResources, 10),
            out _,
            out FeedbackRejectionReason skippedFbReason));
        Assert.Equal(FeedbackRejectionReason.UnknownOrUnissuedCommand, skippedFbReason);
        Assert.Throws<InvalidOperationException>(() => htnEngine.RecordCommandFeedback(
            new ActionExecutionFeedback(forgedSkippedProposal.Id, forgedSkippedProposal.Signature, ActionFeedbackOutcome.FailedMissingResources, 10)));

        // Feedback before TryConsumeProposalForExecution is rejected fail-closed; ordinary consumption + single feedback succeeds unchanged
        Assert.False(htnEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(emitted1.Id, emitted1.Signature, ActionFeedbackOutcome.Succeeded, 10),
            out _,
            out FeedbackRejectionReason unconsumedReason));
        Assert.Equal(FeedbackRejectionReason.CommandNotConsumed, unconsumedReason);
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, htnEngine.TryConsumeProposalForExecution(in emitted1, in snap10));
        FailureBackoffEntry ordinaryOk = htnEngine.RecordCommandFeedback(
            new ActionExecutionFeedback(emitted1.Id, emitted1.Signature, ActionFeedbackOutcome.Succeeded, 10));
        Assert.Equal(0, ordinaryOk.ConsecutiveFailures);

        // Part B: Eviction beyond 64 issues & 64 consumptions never resurrects consumed or unconsumed proposals
        var quietSchedule = new PlannerScheduleConfig(600, 5_000, 999, 5_000, 999, 15_000, 999);
        PlannerBudgetConfig burstBudget = PlannerBudgetConfig.CreateDeterministicDefault() with
        {
            MaxEventsProcessedPerTick = 4,
            MaxLightweightMutationsPerTick = 4,
        };
        var ledgerEngine = new ColonyPlannerEngine(observerPolicy, quietSchedule, burstBudget);
        Assert.Equal(64, ledgerEngine.ProposalLedgerCapacity);

        Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 1, severityNormalized: 0.9f, currentTick: 10));
        Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 2, severityNormalized: 0.9f, currentTick: 10));
        Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 3, severityNormalized: 0.9f, currentTick: 10));

        ColonyStateSnapshot threatSnap10 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 10, livingColonists: 10, nutritionDays: 12.0f, enclosedBeds: 10, hostileThreatRatio: 0.6f);
        _ = ledgerEngine.StepTick(in threatSnap10);
        Assert.Equal(3, ledgerEngine.LastStepProposals.Length);

        ProposedCommand oldUnconsumed = ledgerEngine.LastStepProposals[0];
        ProposedCommand oldConsumedTerminated = ledgerEngine.LastStepProposals[1];
        ProposedCommand oldConsumedAwaitingFeedback = ledgerEngine.LastStepProposals[2];

        Assert.Equal(PreconditionValidationStatus.ValidForExecution, ledgerEngine.TryConsumeProposalForExecution(in oldConsumedTerminated, in threatSnap10));
        _ = ledgerEngine.RecordCommandFeedback(new ActionExecutionFeedback(oldConsumedTerminated.Id, oldConsumedTerminated.Signature, ActionFeedbackOutcome.Succeeded, 10));
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, ledgerEngine.TryConsumeProposalForExecution(in oldConsumedAwaitingFeedback, in threatSnap10));

        ProposedCommand latestConsumedAwaiting = default;
        ColonyStateSnapshot latestSnap = threatSnap10;

        // Issue and consume 66 additional proposals across ticks 11..76 while keeping Generation=1 and tick <= 190
        // so old proposals' standalone CommandPrecondition windows remain unexpired!
        for (int t = 11; t <= 76; t++)
        {
            Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 1_000 + t, severityNormalized: 0.9f, currentTick: t));
            latestSnap = threatSnap10 with { Header = threatSnap10.Header with { GameTick = t, Generation = new SnapshotGeneration(1) } };
            _ = ledgerEngine.StepTick(in latestSnap);
            Assert.Equal(1, ledgerEngine.LastStepProposals.Length);
            ProposedCommand c = ledgerEngine.LastStepProposals[0];
            Assert.Equal(PreconditionValidationStatus.ValidForExecution, ledgerEngine.TryConsumeProposalForExecution(in c, in latestSnap));
            if (t < 76)
            {
                _ = ledgerEngine.RecordCommandFeedback(new ActionExecutionFeedback(c.Id, c.Signature, ActionFeedbackOutcome.Succeeded, t));
            }
            else
            {
                latestConsumedAwaiting = c;
            }
        }

        // Confirm standalone precondition envelope is STILL within its tick/generation window, so ONLY the 64-entry ledger blocks replay/resurrection
        Assert.Equal(
            PreconditionValidationStatus.ValidForExecution,
            oldConsumedTerminated.Precondition.ValidateAtExecutionBoundary(
                in oldConsumedTerminated, in latestSnap, ledgerEngine.Policy, ledgerEngine.ManualOverride, ledgerEngine.CurrentAuthorityEpoch));

        Assert.Equal(PreconditionValidationStatus.AlreadyConsumedOrSuperseded, ledgerEngine.ValidateProposalForExecution(in oldUnconsumed, in latestSnap));
        Assert.Equal(PreconditionValidationStatus.AlreadyConsumedOrSuperseded, ledgerEngine.TryConsumeProposalForExecution(in oldUnconsumed, in latestSnap));
        Assert.Equal(PreconditionValidationStatus.AlreadyConsumedOrSuperseded, ledgerEngine.ValidateProposalForExecution(in oldConsumedTerminated, in latestSnap));
        Assert.Equal(PreconditionValidationStatus.AlreadyConsumedOrSuperseded, ledgerEngine.TryConsumeProposalForExecution(in oldConsumedTerminated, in latestSnap));

        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(oldConsumedAwaitingFeedback.Id, oldConsumedAwaitingFeedback.Signature, ActionFeedbackOutcome.FailedMissingResources, 76),
            out _,
            out FeedbackRejectionReason evictedFbReason));
        Assert.Equal(FeedbackRejectionReason.EvictedFromBoundedLedger, evictedFbReason);
        Assert.Throws<InvalidOperationException>(() => ledgerEngine.RecordCommandFeedback(
            new ActionExecutionFeedback(oldConsumedAwaitingFeedback.Id, oldConsumedAwaitingFeedback.Signature, ActionFeedbackOutcome.FailedMissingResources, 76)));

        // Meanwhile the 66th proposal (still resident in the 64-entry table) records its single terminal feedback cleanly
        FailureBackoffEntry latestFb = ledgerEngine.RecordCommandFeedback(
            new ActionExecutionFeedback(latestConsumedAwaiting.Id, latestConsumedAwaiting.Signature, ActionFeedbackOutcome.FailedMissingResources, 76));
        Assert.Equal(1, latestFb.ConsecutiveFailures);

        // Part C: Duplicate feedback with differing tick or outcome, expired feedback window, and late feedback after stop/rebind/restore
        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(latestConsumedAwaiting.Id, latestConsumedAwaiting.Signature, ActionFeedbackOutcome.FailedMissingResources, 80),
            out _,
            out FeedbackRejectionReason diffTickDupReason));
        Assert.Equal(FeedbackRejectionReason.DuplicateTerminalFeedback, diffTickDupReason);

        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(latestConsumedAwaiting.Id, latestConsumedAwaiting.Signature, ActionFeedbackOutcome.FailedNoValidPlacement, 81),
            out _,
            out FeedbackRejectionReason diffOutcomeDupReason));
        Assert.Equal(FeedbackRejectionReason.DuplicateTerminalFeedback, diffOutcomeDupReason);

        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(latestConsumedAwaiting.Id, latestConsumedAwaiting.Signature, ActionFeedbackOutcome.Succeeded, 82),
            out _,
            out FeedbackRejectionReason resetAttemptReason));
        Assert.Equal(FeedbackRejectionReason.DuplicateTerminalFeedback, resetAttemptReason);
        Assert.True(ledgerEngine.BackoffTable.IsInFailureBackoff(latestConsumedAwaiting.Signature, currentTick: 82, out FailureBackoffEntry unchangedBackoff));
        Assert.Equal(1, unchangedBackoff.ConsecutiveFailures);

        // Expired feedback window: both explicit late ReportedAtTick and late report after engine tick advances past MaxFeedbackLatencyTicks
        Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 5_001, severityNormalized: 0.9f, currentTick: 100));
        Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 5_002, severityNormalized: 0.9f, currentTick: 100));
        ColonyStateSnapshot snap100 = threatSnap10 with { Header = threatSnap10.Header with { GameTick = 100, Generation = new SnapshotGeneration(2) } };
        _ = ledgerEngine.StepTick(in snap100);
        ProposedCommand expCmd1 = ledgerEngine.LastStepProposals[0];
        ProposedCommand expCmd2 = ledgerEngine.LastStepProposals[1];
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, ledgerEngine.TryConsumeProposalForExecution(in expCmd1, in snap100));
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, ledgerEngine.TryConsumeProposalForExecution(in expCmd2, in snap100));

        long lateTick = 100L + ledgerEngine.MaxFeedbackLatencyTicks + 1L;
        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(expCmd1.Id, expCmd1.Signature, ActionFeedbackOutcome.FailedMissingResources, lateTick),
            out _,
            out FeedbackRejectionReason expiredReason1));
        Assert.Equal(FeedbackRejectionReason.ExpiredFeedbackWindow, expiredReason1);

        ColonyStateSnapshot snapAdvanced = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(3), gameTick: lateTick, livingColonists: 10, nutritionDays: 12.0f, enclosedBeds: 10, hostileThreatRatio: 0.6f);
        _ = ledgerEngine.StepTick(in snapAdvanced);
        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(expCmd2.Id, expCmd2.Signature, ActionFeedbackOutcome.FailedMissingResources, ReportedAtTick: 100L),
            out _,
            out FeedbackRejectionReason expiredReason2));
        Assert.Equal(FeedbackRejectionReason.ExpiredFeedbackWindow, expiredReason2);

        // Late feedback after EngageEmergencyStop, ClearEmergencyStopAndResume, RestorePersistentState, and BindNewWorldOrMap
        Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 6_001, severityNormalized: 0.9f, currentTick: lateTick + 1));
        ColonyStateSnapshot snapBeforeStop = snapAdvanced with { Header = snapAdvanced.Header with { GameTick = lateTick + 1, Generation = new SnapshotGeneration(4) } };
        _ = ledgerEngine.StepTick(in snapBeforeStop);
        ProposedCommand preStopConsumed = ledgerEngine.LastStepProposals[0];
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, ledgerEngine.TryConsumeProposalForExecution(in preStopConsumed, in snapBeforeStop));

        ledgerEngine.EngageEmergencyStop(clearPendingQueuesAndCommitments: false, currentTick: lateTick + 1);
        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(preStopConsumed.Id, preStopConsumed.Signature, ActionFeedbackOutcome.FailedMissingResources, lateTick + 1),
            out _,
            out FeedbackRejectionReason whileStoppedReason));
        Assert.Equal(FeedbackRejectionReason.PlannerInactiveOrStopped, whileStoppedReason);

        ledgerEngine.ClearEmergencyStopAndResume();
        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(preStopConsumed.Id, preStopConsumed.Signature, ActionFeedbackOutcome.FailedMissingResources, lateTick + 1),
            out _,
            out FeedbackRejectionReason afterResumeReason));
        Assert.Equal(FeedbackRejectionReason.StaleAuthorityOrWorld, afterResumeReason);

        Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 6_002, severityNormalized: 0.9f, currentTick: lateTick + 2));
        ColonyStateSnapshot snapBeforeRestore = snapAdvanced with { Header = snapAdvanced.Header with { GameTick = lateTick + 2, Generation = new SnapshotGeneration(5) } };
        _ = ledgerEngine.StepTick(in snapBeforeRestore);
        ProposedCommand preRestoreConsumed = ledgerEngine.LastStepProposals[0];
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, ledgerEngine.TryConsumeProposalForExecution(in preRestoreConsumed, in snapBeforeRestore));

        PlannerPersistentStateDto exported = ledgerEngine.ExportPersistentState();
        ledgerEngine.RestorePersistentState(exported);
        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(preRestoreConsumed.Id, preRestoreConsumed.Signature, ActionFeedbackOutcome.FailedMissingResources, lateTick + 2),
            out _,
            out FeedbackRejectionReason afterRestoreReason));
        Assert.Equal(FeedbackRejectionReason.StaleAuthorityOrWorld, afterRestoreReason);

        Assert.True(ledgerEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 6_003, severityNormalized: 0.9f, currentTick: lateTick + 3));
        ColonyStateSnapshot snapBeforeRebind = snapAdvanced with { Header = snapAdvanced.Header with { GameTick = lateTick + 3, Generation = new SnapshotGeneration(6) } };
        _ = ledgerEngine.StepTick(in snapBeforeRebind);
        ProposedCommand preRebindConsumed = ledgerEngine.LastStepProposals[0];
        Assert.Equal(PreconditionValidationStatus.ValidForExecution, ledgerEngine.TryConsumeProposalForExecution(in preRebindConsumed, in snapBeforeRebind));

        ledgerEngine.BindNewWorldOrMap(new WorldId(88), new MapId(2));
        Assert.False(ledgerEngine.TryRecordCommandFeedback(
            new ActionExecutionFeedback(preRebindConsumed.Id, preRebindConsumed.Signature, ActionFeedbackOutcome.FailedMissingResources, lateTick + 3),
            out _,
            out FeedbackRejectionReason afterRebindReason));
        Assert.Equal(FeedbackRejectionReason.StaleAuthorityOrWorld, afterRebindReason);
    }

    [Fact]
    public void RepeatedSameTickStepCalls_AccumulateEventMutationAndWallClockBudgetsAcrossFrameChanges_AndResumeOnNextValidTick()
    {
        var world = new WorldId(11);
        var map = new MapId(1);
        var observerPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults();

        // Part 1: Deterministic per-game-tick lightweight, spatial, and event caps across repeated same-tick calls & frameId changes
        var t2At20Schedule = new PlannerScheduleConfig(600, T1OperationalIntervalTicks: 20, 0, T2StrategicIntervalTicks: 20, 0, 15_000, 0);
        PlannerBudgetConfig strictTickBudget = PlannerBudgetConfig.CreateDeterministicDefault() with
        {
            MaxEventsProcessedPerTick = 3,
            MaxLightweightMutationsPerTick = 3,
            MaxSpatialMutationsPerTick = 1,
        };
        var engine = new ColonyPlannerEngine(observerPolicy, t2At20Schedule, strictTickBudget);

        // Call 1 at tick 20 (frameId = 1): ShelterAndBeds emits 1 lightweight (FocusConstruction) + 1 spatial (BuildBasicShelterBeds)
        ColonyStateSnapshot snap20 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 20,
            livingColonists: 10, nutritionDays: 15.0f, enclosedBeds: 4, buildingMaterials: 150, hostileThreatRatio: 0.0f, indoorFires: 0);
        TickStepSummary call1 = engine.StepTick(in snap20, frameId: 1);
        Assert.Equal(1, call1.LightweightMutationsProposed);
        Assert.Equal(1, call1.SpatialMutationsProposed);
        Assert.Equal(1, engine.CurrentTickLightweightMutations);
        Assert.Equal(1, engine.CurrentTickSpatialMutations);

        // Injecting an invalid mismatched-world snapshot with GameTick = 21 MUST NOT reset tick 20's consumed budgets!
        ColonyStateSnapshot bogusWorldSnap = snap20 with
        {
            Header = snap20.Header with { WorldId = new WorldId(999), GameTick = 21, Generation = new SnapshotGeneration(2) },
        };
        TickStepSummary rejectedStep = engine.StepTick(in bogusWorldSnap, frameId: 2);
        Assert.Equal(DecisionOutcome.BlockedByStaleOrUnknownState, rejectedStep.LastOutcome);
        Assert.Equal(20L, engine.CurrentBudgetedTick);
        Assert.Equal(1, engine.CurrentTickLightweightMutations);

        // Enqueue 3 distinct T0 threat events mid-tick on tick 20 and step with a NEW frameId = 2:
        // Only 2 lightweight slots remain on tick 20 (1 + 2 = 3 == MaxLightweightMutationsPerTick), so 2 drain and 1 stays queued!
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 10, severityNormalized: 0.9f, currentTick: 20));
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 11, severityNormalized: 0.9f, currentTick: 20));
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 12, severityNormalized: 0.9f, currentTick: 20));

        ColonyStateSnapshot snap20Crisis = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(2), gameTick: 20,
            livingColonists: 10, nutritionDays: 15.0f, enclosedBeds: 4, buildingMaterials: 150, hostileThreatRatio: 0.65f, indoorFires: 1);
        TickStepSummary call2 = engine.StepTick(in snap20Crisis, frameId: 2);
        Assert.Equal(2, call2.CriticalEventsDrained);
        Assert.Equal(2, call2.LightweightMutationsProposed);
        Assert.Equal(0, call2.SpatialMutationsProposed);
        Assert.True(call2.DeferredByBudget);
        Assert.Equal(3, engine.CurrentTickLightweightMutations);
        Assert.Equal(2, engine.CurrentTickEventsDrained);
        Assert.Equal(1, engine.EventQueue.Count);

        // Engaging and clearing EmergencyStop mid-tick (still tick 20) + enqueueing another event + new frameId = 3 MUST NOT reset tick 20's exhausted budget!
        engine.EngageEmergencyStop(clearPendingQueuesAndCommitments: false, currentTick: 20);
        engine.ClearEmergencyStopAndResume();
        Assert.True(engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, targetKey: 77, severityNormalized: 0.95f, currentTick: 20));

        ColonyStateSnapshot snap20Call3 = snap20Crisis with { Header = snap20Crisis.Header with { Generation = new SnapshotGeneration(3) } };
        TickStepSummary call3 = engine.StepTick(in snap20Call3, frameId: 3);
        Assert.Equal(0, call3.CriticalEventsDrained);
        Assert.Equal(0, call3.ProposalsEmitted);
        Assert.True(call3.DeferredByBudget);
        Assert.Equal(3, engine.CurrentTickLightweightMutations);
        Assert.Equal(2, engine.EventQueue.Count);

        // Advancing to validated tick 21 resets per-tick budgets and drains both preserved T0 events cleanly!
        ColonyStateSnapshot snap21 = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(4), gameTick: 21,
            livingColonists: 10, nutritionDays: 15.0f, enclosedBeds: 4, buildingMaterials: 150, hostileThreatRatio: 0.65f, indoorFires: 1);
        TickStepSummary nextTickStep = engine.StepTick(in snap21, frameId: 4);
        Assert.Equal(2, nextTickStep.CriticalEventsDrained);
        Assert.Equal(2, nextTickStep.LightweightMutationsProposed);
        Assert.Equal(0, engine.EventQueue.Count);
        Assert.Equal(21L, engine.CurrentBudgetedTick);
        Assert.Equal(2, engine.CurrentTickEventsDrained);

        // Also verify MaxEventsProcessedPerTick (2) accumulates across repeated same-tick calls when MaxLightweightMutationsPerTick (6) is higher
        PlannerBudgetConfig eventCapBudget = PlannerBudgetConfig.CreateDeterministicDefault() with
        {
            MaxEventsProcessedPerTick = 2,
            MaxLightweightMutationsPerTick = 6,
        };
        var eventCapEngine = new ColonyPlannerEngine(observerPolicy, new PlannerScheduleConfig(600, 500, 99, 500, 99, 15_000, 99), eventCapBudget);
        Assert.True(eventCapEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 1, severityNormalized: 0.9f, currentTick: 30));
        ColonyStateSnapshot snap30a = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 30, livingColonists: 8, hostileThreatRatio: 0.6f);
        TickStepSummary evCall1 = eventCapEngine.StepTick(in snap30a, frameId: 10);
        Assert.Equal(1, evCall1.CriticalEventsDrained);

        Assert.True(eventCapEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 2, severityNormalized: 0.9f, currentTick: 30));
        Assert.True(eventCapEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 3, severityNormalized: 0.9f, currentTick: 30));
        ColonyStateSnapshot snap30b = snap30a with { Header = snap30a.Header with { Generation = new SnapshotGeneration(2) } };
        TickStepSummary evCall2 = eventCapEngine.StepTick(in snap30b, frameId: 11);
        Assert.Equal(1, evCall2.CriticalEventsDrained);
        Assert.Equal(2, eventCapEngine.CurrentTickEventsDrained);
        Assert.True(evCall2.DeferredByBudget);
        Assert.Equal(1, eventCapEngine.EventQueue.Count);

        ColonyStateSnapshot snap31 = snap30a with { Header = snap30a.Header with { GameTick = 31, Generation = new SnapshotGeneration(3) } };
        TickStepSummary evCall3 = eventCapEngine.StepTick(in snap31, frameId: 12);
        Assert.Equal(1, evCall3.CriticalEventsDrained);
        Assert.Equal(0, eventCapEngine.EventQueue.Count);

        // Part 2: Cooperative per-game-tick wall-clock budget accumulates across repeated same-tick calls even when frameId changes
        var fakeClock = new DeterministicFakeClock(initialMicroseconds: 0, autoAdvanceMicrosecondsPerRead: 45);
        PlannerBudgetConfig coopBudget = PlannerBudgetConfig.CreateCooperativeRuntimeDefault() with
        {
            MaxEventsProcessedPerTick = 6,
            MaxLightweightMutationsPerTick = 6,
            MaxTickSliceMicroseconds = 150.0,
            MaxCumulativeFrameMicroseconds = 900.0,
        };
        var coopEngine = new ColonyPlannerEngine(
            observerPolicy,
            new PlannerScheduleConfig(600, 500, 99, 500, 99, 15_000, 99),
            coopBudget,
            clock: fakeClock);

        Assert.True(coopEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 1, severityNormalized: 0.9f, currentTick: 50));
        ColonyStateSnapshot snap50a = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 50, livingColonists: 8, hostileThreatRatio: 0.6f);
        TickStepSummary coop1 = coopEngine.StepTick(in snap50a, frameId: 100);
        Assert.Equal(1, coop1.CriticalEventsDrained);
        Assert.True(coopEngine.CurrentTickCumulativeMicroseconds >= 90.0 && coopEngine.CurrentTickCumulativeMicroseconds < 150.0);

        // Enqueue 2 more events on tick 50 and advance frameId to 101 (resetting FrameCumulativeMicroseconds to 0, while CurrentTickCumulativeMicroseconds = 90 us persists!):
        // Event #2 fits at 90 + 45 = 135 us (< 150 us), then Event #3 hits 90 + 90 = 180 us (>= 150 us) and defers by wall-clock!
        Assert.True(coopEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 2, severityNormalized: 0.9f, currentTick: 50));
        Assert.True(coopEngine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 3, severityNormalized: 0.9f, currentTick: 50));
        ColonyStateSnapshot snap50b = snap50a with { Header = snap50a.Header with { Generation = new SnapshotGeneration(2) } };
        TickStepSummary coop2 = coopEngine.StepTick(in snap50b, frameId: 101);
        Assert.True(coop2.DeferredByWallClock);
        Assert.True(coop2.DeferredByBudget);
        Assert.Equal(1, coop2.CriticalEventsDrained);
        Assert.Equal(1, coopEngine.EventQueue.Count);
        Assert.True(coop2.FrameCumulativeMicroseconds < coopBudget.MaxTickSliceMicroseconds); // Frame time was < 150 us, proving accumulated per-tick time triggered deferral!

        // A third call still on tick 50 with another new frameId = 102 drains 0 events because CurrentTickCumulativeMicroseconds (>= 150 us) is already exhausted
        ColonyStateSnapshot snap50c = snap50a with { Header = snap50a.Header with { Generation = new SnapshotGeneration(3) } };
        TickStepSummary coop2b = coopEngine.StepTick(in snap50c, frameId: 102);
        Assert.True(coop2b.DeferredByWallClock);
        Assert.Equal(0, coop2b.CriticalEventsDrained);
        Assert.Equal(1, coopEngine.EventQueue.Count);

        // Advancing to tick 51 resets CurrentTickCumulativeMicroseconds and drains the preserved T0 event
        ColonyStateSnapshot snap51 = snap50a with { Header = snap50a.Header with { GameTick = 51, Generation = new SnapshotGeneration(4) } };
        TickStepSummary coop3 = coopEngine.StepTick(in snap51, frameId: 103);
        Assert.Equal(1, coop3.CriticalEventsDrained);
        Assert.Equal(0, coopEngine.EventQueue.Count);
    }
}
