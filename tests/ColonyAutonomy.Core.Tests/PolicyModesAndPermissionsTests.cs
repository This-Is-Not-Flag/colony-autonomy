using System;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Diagnostics;
using ColonyAutonomy.Core.Engine;
using ColonyAutonomy.Core.Policy;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.Scheduling;
using ColonyAutonomy.Core.Simulation;
using ColonyAutonomy.Core.State;
using Xunit;

namespace ColonyAutonomy.Core.Tests;

public sealed class PolicyModesAndPermissionsTests
{
    [Fact]
    public void ClassicAssistedObserverAndExperimenterModes_EnforceStrictDeliveryAndIsolationContracts()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 1000, 0);
        var detBudget = PlannerBudgetConfig.CreateDeterministicDefault();
        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), gameTick: 10, livingColonists: 8, nutritionDays: 3.0f, cookedMeals: 2);

        // 1. Classic Mode: zero scoring, zero proposals, rejects critical event enqueueing
        var classicEngine = new ColonyPlannerEngine(ColonyPolicyConfig.CreateClassicDefaults(), schedule, detBudget);
        Assert.False(classicEngine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, 1, 1.0f, 10));
        TickStepSummary classicStep = classicEngine.StepTick(in snap);
        Assert.Equal(0, classicStep.ProposalsEmitted);
        Assert.Equal(0, classicStep.DirectivesEvaluated);
        Assert.True(classicEngine.LastStepProposals.IsEmpty);

        // 2. Assisted Mode: emits proposals strictly as AdvisorySuggestionOnly (never executable mutations)
        ColonyPolicyConfig assistedPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults() with
        {
            Mode = AutonomyOperatingMode.Assisted,
            AssistedEnabledDomains = DirectiveDomainMask.FoodSecurity,
        };
        var assistedEngine = new ColonyPlannerEngine(assistedPolicy, schedule, detBudget);
        _ = assistedEngine.StepTick(in snap);
        Assert.False(assistedEngine.LastStepProposals.IsEmpty);
        foreach (ProposedCommand c in assistedEngine.LastStepProposals)
        {
            Assert.Equal(CommandDeliverySemantics.AdvisorySuggestionOnly, c.DeliveryMode);
            Assert.False(c.IsExecutableMutation);
            Assert.Equal(
                PreconditionValidationStatus.AdvisoryOnlyNotExecutable,
                c.Precondition.ValidateAtExecutionBoundary(in c, in snap, in assistedPolicy, ManualOverrideState.None));
        }

        // 3. Experimenter Mode: requires ExplicitExperimenterOptIn = true and tags proposals/records for isolation
        ColonyPolicyConfig invalidExp = ColonyPolicyConfig.CreateConservativeObserverDefaults() with
        {
            Mode = AutonomyOperatingMode.Experimenter,
            ExplicitExperimenterOptIn = false,
        };
        Assert.Throws<InvalidOperationException>(() => invalidExp.ValidateAndClamp());

        ColonyPolicyConfig validExp = invalidExp with { ExplicitExperimenterOptIn = true };
        var expEngine = new ColonyPlannerEngine(validExp, schedule, detBudget);
        _ = expEngine.StepTick(in snap);
        Assert.False(expEngine.LastStepProposals.IsEmpty);
        Assert.True(expEngine.LastStepProposals[0].IsExperimentalSessionTagged);
        Assert.True(expEngine.DecisionLedger.Latest.IsExperimentalSession);
    }

    [Fact]
    public void EmergencyInterrupts_NeverBypassExplicitUserPermissionDenialsOrEndgameHardGate()
    {
        var schedule = new PlannerScheduleConfig(60, 500, 17, 2500, 83, 15000, 197);
        // Conservative defaults deny Relocation, Expeditions, OffensiveOperations, and IrreversibleEndgameEvents
        ColonyPolicyConfig policy = ColonyPolicyConfig.CreateConservativeObserverDefaults(
            primaryProfile: ProfileId.Survival,
            terminalObjective: ObjectiveId.ConstructedStarshipLaunch);
        var engine = new ColonyPlannerEngine(policy, schedule, PlannerBudgetConfig.CreateDeterministicDefault());

        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1),
            new MapId(1),
            new SnapshotGeneration(1),
            gameTick: 5,
            livingColonists: 10,
            hostileThreatRatio: 0.90f,
            capabilities: ColonyCapabilityFlags.BaseSurvivalDefault | ColonyCapabilityFlags.Relocation | ColonyCapabilityFlags.Expeditions | ColonyCapabilityFlags.EndgameTriggers);

        // Queue unauthorized evacuation + unauthorized endgame trigger + permitted hostile-threat defense
        engine.EnqueueCriticalEvent(CriticalEventKind.EvacuationRequested, targetKey: 1, severityNormalized: 1.0f, currentTick: 5);
        engine.EnqueueCriticalEvent(CriticalEventKind.EndgameActivationRequested, targetKey: 1, severityNormalized: 1.0f, currentTick: 5);
        engine.EnqueueCriticalEvent(CriticalEventKind.HostileThreatDetected, targetKey: 2, severityNormalized: 0.95f, currentTick: 5);

        TickStepSummary step = engine.StepTick(in snap);
        Assert.Equal(3, step.CriticalEventsDrained);
        // Only the permitted on-map defense proposal is emitted!
        Assert.Equal(1, step.ProposalsEmitted);
        Assert.Equal(CommandKind.DraftDefensiveReadiness, engine.LastStepProposals[0].Kind);

        // Decision ledger explicitly recorded BlockedByPermission and IrreversibleEndgameHardGate on the denied T0 events
        Span<DecisionRecord> records = new DecisionRecord[8];
        int count = engine.DecisionLedger.CopyChronologicalTo(records);
        Assert.Equal(3, count);
        Assert.Equal(DecisionOutcome.BlockedByPermission, records[0].Outcome);
        Assert.Equal(CommandKind.RelocateColonyEvacuation, records[0].ChosenCommand);
        Assert.Equal(DecisionOutcome.BlockedByPermission, records[1].Outcome);
        Assert.True((records[1].ActiveConstraints & PolicyConstraintFlags.IrreversibleEndgameHardGate) != 0);
        Assert.Equal(DecisionOutcome.ProposedExecutable, records[2].Outcome);
    }

    [Fact]
    public void ContradictoryProfilePermissionsAndMissingDlcCapabilities_LogMilestoneAndFallbackSafely()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 1000, 0);
        var detBudget = PlannerBudgetConfig.CreateDeterministicDefault();

        // 1. CA-G06 Military Power with high surplus readiness (wants OffensiveOperations) while OffensiveOperations is DENIED
        ColonyPolicyConfig milDenied = ColonyPolicyConfig.CreateConservativeObserverDefaults(primaryProfile: ProfileId.MilitaryPower);
        var milEngine = new ColonyPlannerEngine(milDenied, schedule, detBudget);
        ColonyStateSnapshot surplusSnap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(1), new MapId(1), new SnapshotGeneration(1), gameTick: 10,
            livingColonists: 10, nutritionDays: 18.0f, enclosedBeds: 12, defenseReadiness: 0.95f,
            capabilities: ColonyCapabilityFlags.BaseSurvivalDefault | ColonyCapabilityFlags.Expeditions);

        TickStepSummary step = milEngine.StepTick(in surplusSnap);
        Assert.Equal(DecisionOutcome.ContradictionFallback, step.LastOutcome);
        Assert.True(milEngine.MilestoneLedger.Count >= 1);
        Assert.Equal(HistoricalMilestoneKind.PolicyContradictionDetected, milEngine.MilestoneLedger.Latest.Kind);
        foreach (ProposedCommand c in milEngine.LastStepProposals)
        {
            Assert.NotEqual(CommandKind.LaunchOffensiveExpedition, c.Kind);
        }

        // 2. Biotech profile CA-G18 Machine Civilization selected when DlcBiotech capability flag is absent
        ColonyPolicyConfig biotechPolicy = ColonyPolicyConfig.CreateConservativeObserverDefaults(primaryProfile: ProfileId.MachineCivilization);
        var dlcEngine = new ColonyPlannerEngine(biotechPolicy, schedule, detBudget);
        ColonyStateSnapshot noBiotechSnap = SyntheticScenarioHarness.CreateSnapshot(
            new WorldId(2), new MapId(1), new SnapshotGeneration(1), gameTick: 10,
            livingColonists: 8, nutritionDays: 3.0f, capabilities: ColonyCapabilityFlags.BaseSurvivalDefault);

        TickStepSummary dlcStep = dlcEngine.StepTick(in noBiotechSnap);
        Assert.Equal(DecisionOutcome.ContradictionFallback, dlcStep.LastOutcome);
        foreach (ProposedCommand c in dlcEngine.LastStepProposals)
        {
            Assert.False(c.IsExecutableMutation);
        }
    }

    [Fact]
    public void ManualDomainOverrideAndEmergencyStop_SuppressProposalsAndClearStateSafely()
    {
        var schedule = new PlannerScheduleConfig(60, 1, 0, 1, 0, 1000, 0);
        var engine = new ColonyPlannerEngine(
            initialPolicy: ColonyPolicyConfig.CreateConservativeObserverDefaults(),
            schedule: schedule,
            budget: PlannerBudgetConfig.CreateDeterministicDefault());
        var world = new WorldId(1);
        var map = new MapId(1);

        // Lock out FoodSecurity until tick 100; bed deficit still allowed
        engine.SetManualOverride(new ManualOverrideState(
            IsPausedByPlayer: false,
            IsEmergencyStopped: false,
            OverriddenDomains: DirectiveDomainMask.FoodSecurity,
            OverrideExpiresAtTick: 100L));

        ColonyStateSnapshot snap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(1), gameTick: 20, livingColonists: 8, nutritionDays: 2.0f, enclosedBeds: 4);
        _ = engine.StepTick(in snap);
        foreach (ProposedCommand c in engine.LastStepProposals)
        {
            Assert.NotEqual(DirectiveDomain.FoodSecurity, c.SourceDirective);
        }

        // At tick 120, manual override (100) has expired, while ShelterAndBeds remains in its 500-tick commitment window (20..520)
        ColonyStateSnapshot duringCommitment = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(2), gameTick: 120, livingColonists: 8, nutritionDays: 2.0f, enclosedBeds: 4);
        _ = engine.StepTick(in duringCommitment);
        Assert.Equal(DirectiveDomain.ShelterAndBeds, engine.ActiveCommitment.Domain);

        // Once both manual override (100) and ShelterAndBeds commitment window (520) expire at tick 550, FoodSecurity takes over
        ColonyStateSnapshot afterCommitment = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(3), gameTick: 550, livingColonists: 8, nutritionDays: 2.0f, enclosedBeds: 4);
        _ = engine.StepTick(in afterCommitment);
        Assert.Equal(DirectiveDomain.FoodSecurity, engine.LastStepProposals[0].SourceDirective);

        // EngageEmergencyStop clears pending queues and commitments
        engine.EnqueueCriticalEvent(CriticalEventKind.IndoorFireDetected, 1, 1.0f, 555);
        engine.EngageEmergencyStop(clearPendingQueuesAndCommitments: true, currentTick: 555);
        Assert.Equal(0, engine.EventQueue.Count);
        Assert.False(engine.ActiveCommitment.IsActive);

        ColonyStateSnapshot stoppedSnap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(4), gameTick: 560, livingColonists: 8, nutritionDays: 2.0f, enclosedBeds: 4);
        TickStepSummary stoppedStep = engine.StepTick(in stoppedSnap);
        Assert.Equal(0, stoppedStep.ProposalsEmitted);
        Assert.Equal(DecisionOutcome.BlockedByManualOverride, stoppedStep.LastOutcome);

        engine.ClearEmergencyStopAndResume();
        // At tick 570, the 120-tick proposal deduplication cooldown from tick 550 (550..670) prevents duplicate spam
        ColonyStateSnapshot coolingSnap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(5), gameTick: 570, livingColonists: 8, nutritionDays: 2.0f, enclosedBeds: 4);
        Assert.Equal(DecisionOutcome.BlockedByBackoff, engine.StepTick(in coolingSnap).LastOutcome);

        // Once the 120-tick proposal deduplication cooldown expires at tick 700, autonomous proposals resume cleanly
        ColonyStateSnapshot resumedSnap = SyntheticScenarioHarness.CreateSnapshot(
            world, map, new SnapshotGeneration(6), gameTick: 700, livingColonists: 8, nutritionDays: 2.0f, enclosedBeds: 4);
        Assert.True(engine.StepTick(in resumedSnap).ProposalsEmitted > 0);
    }
}
