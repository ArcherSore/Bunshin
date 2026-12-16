using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gui.ChildSession;
using Gui.Models;
using ProjectModel;
using Protocol;
using Gui.Views;
using Gui.Worker;
using Forms = System.Windows.Forms;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    private enum Group { Support, Project, RuntimeControls, Other }

    private sealed class Context(AppLogger logger, string directory)
    {
        internal AppLogger Logger => logger;
        internal string Directory => directory;
        internal string Project => field ??= CreateProjectFixture(directory);
    }

    private sealed record Check(Group Group, string Name, Action<Context> Body, bool RequiresFocus = false);

    // A check owns its directory, project fixture and logger, so it runs the same alone as in the full list.
    private static readonly Check[] Checks = [
        new(Group.Support, nameof(VerifyTerminalNotifications), c => VerifyTerminalNotifications(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyFileLogging), c => VerifyFileLogging(c.Directory)),
        new(Group.Support, nameof(VerifyUserProfileMasking), c => VerifyUserProfileMasking(c.Directory)),
        new(Group.Support, nameof(VerifyRunResultLog), c => VerifyRunResultLog(c.Directory)),
        new(Group.Support, nameof(VerifyWorkerStateLog), c => VerifyWorkerStateLog(c.Directory)),
        new(Group.Support, nameof(VerifyChildSessionLog), c => VerifyChildSessionLog(c.Directory)),
        new(Group.Support, nameof(VerifyDiagnosticPackage), c => VerifyDiagnosticPackage(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyDebugFileCleanup), c => VerifyDebugFileCleanup(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyDeclarativeSettings), c => VerifyDeclarativeSettings(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyDebugVersionDisablesUpdates),
            c => VerifyDebugVersionDisablesUpdates(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyUpdateChannel), c => VerifyUpdateChannel(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyMirrorChyanCdkSettings),
            c => VerifyMirrorChyanCdkSettings(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyMirrorChyanCdkRevisionAndLeakGuards),
            c => VerifyMirrorChyanCdkRevisionAndLeakGuards(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyUpdateWithoutDownloadPackage),
            c => VerifyUpdateWithoutDownloadPackage(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyUpdateDownloadSource), c => VerifyUpdateDownloadSource(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifySlowDownloadGuidance), c => VerifySlowDownloadGuidance(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyDownloadSourceSwitch), c => VerifyDownloadSourceSwitch(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyUpdateLog), c => VerifyUpdateLog(c.Directory)),
        new(Group.Support, nameof(VerifySettingsLog), c => VerifySettingsLog(c.Directory)),
        new(Group.Support, nameof(VerifyChildSessionCredentials),
            c => VerifyChildSessionCredentials(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyDiagnosticSettings), c => VerifyDiagnosticSettings(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifySettingsNavigation), c => VerifySettingsNavigation(c.Logger, c.Directory), RequiresFocus: true),
        new(Group.Support, nameof(VerifyProjectAboutContent), c => VerifyProjectAboutContent(c.Directory)),
        new(Group.Support, nameof(VerifyProjectAboutView), c => VerifyProjectAboutView(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyWindowPrompts), c => VerifyWindowPrompts(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyWindowShell), c => VerifyWindowShell(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyHelpPage), c => VerifyHelpPage(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyTrayMenu), _ => VerifyTrayMenu()),
        new(Group.Support, nameof(VerifyPreparationGuidance), _ => VerifyPreparationGuidance()),
        new(Group.Support, nameof(VerifyLaunchCommand), _ => VerifyLaunchCommand()),
        new(Group.Support, nameof(VerifyRunningCopies), _ => VerifyRunningCopies()),
        new(Group.Support, nameof(VerifyAutoRunPlanner), _ => VerifyAutoRunPlanner()),
        new(Group.Support, nameof(VerifyAutostartTask), _ => VerifyAutostartTask()),
        new(Group.Support, nameof(VerifyLaunchHelp), _ => VerifyLaunchHelp()),
        new(Group.Support, nameof(VerifyHelpOutput), _ => VerifyHelpOutput()),
        new(Group.Support, nameof(VerifyQuitAfterRunTerminals), c => VerifyQuitAfterRunTerminals(c.Logger, c.Directory)),
        new(Group.Project, "VerifyRunDeliveryTerminalDuringEnumeration", c =>
            VerifyScheduledTerminal(c.Logger, c.Directory, RunState.Failed, terminalDuringEnumeration: true)),
        new(Group.Project, "VerifyRunDeliveryCleanupCollision", c => {
            foreach (var (force, fail) in new[] { (false, false), (false, true), (true, true) })
                VerifyScheduledTerminal(c.Logger, Path.Combine(c.Directory, $"collision-{force}-{fail}"), RunState.Succeeded,
                    tickBeforeDispatch: true, forceCollision: force, failCleanup: fail);
        }),
        new(Group.Project, "VerifyRunDeliveryCleanupDuringExit", c =>
            VerifyScheduledTerminal(c.Logger, c.Directory, RunState.Succeeded, cleanupDuringExit: true)),
        new(Group.Project, "VerifyScheduledReconnectSettlement", c => {
            foreach (var fail in new[] { false, true })
                VerifyScheduledTerminal(c.Logger, Path.Combine(c.Directory, fail.ToString()), RunState.Succeeded,
                    tickBeforeDispatch: true, forceCollision: false, failCleanup: fail, order: SettlementOrder.Reconnect);
        }),
        new(Group.Project, "VerifyScheduledPreviewSettlement", c =>
            VerifyScheduledTerminal(c.Logger, c.Directory, RunState.Succeeded, order: SettlementOrder.Preview), RequiresFocus: true),
        new(Group.Project, "VerifyScheduledTraySettlement", c =>
            VerifyScheduledTerminal(c.Logger, c.Directory, RunState.Succeeded, order: SettlementOrder.Tray)),
        new(Group.Project, "VerifyQueuedScheduledCleanup", c => {
            foreach (var owner in new[] { SettlementOrder.UserExit, SettlementOrder.UserEnd })
                VerifyScheduledTerminal(c.Logger, Path.Combine(c.Directory, owner.ToString()), RunState.Succeeded, order: owner);
        }),
        new(Group.Project, "VerifyCleanupAfterForcedCountdown", c =>
            VerifyScheduledTerminal(c.Logger, c.Directory, RunState.Succeeded, order: SettlementOrder.ForcedCountdown)),
        new(Group.Project, "VerifyScheduledGapSettlement", c =>
            VerifyScheduledTerminal(c.Logger, c.Directory, RunState.Failed, tickBeforeDispatch: true, order: SettlementOrder.Gap)),
        new(Group.Project, "VerifyScheduledUpdateSettlement", c =>
            VerifyScheduledTerminal(c.Logger, c.Directory, RunState.Succeeded, order: SettlementOrder.Update)),
        new(Group.Project, "VerifyScheduledManualEndAfterUpdate", c =>
            VerifyScheduledTerminal(c.Logger, c.Directory, RunState.Succeeded, order: SettlementOrder.ManualEndAfterUpdate)),
        .. Enum.GetValues<WorkerCoordinatorSelfTest.ExitFrame>().Select(frame => new Check(
            Group.Project, $"VerifyWorkerExit{frame}", c => {
                var check = System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() =>
                    WorkerCoordinatorSelfTest.VerifyWorkerExitDrain(c.Logger, c.Directory, c.Project, frame)).Task.Unwrap();
                PumpUntil(() => check.IsCompleted, "Worker 退出后应完成末帧交付。");
                check.GetAwaiter().GetResult();
            })),
        new(Group.Project, nameof(WorkerCoordinatorSelfTest.VerifyTerminalDuringQueryWrite), c => {
            var check = System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() =>
                WorkerCoordinatorSelfTest.VerifyTerminalDuringQueryWrite(c.Logger, c.Directory, c.Project)).Task.Unwrap();
            PumpUntil(() => check.IsCompleted, "终态取消确认查询后应能继续启动。");
            check.GetAwaiter().GetResult();
        }),
        new(Group.Project, nameof(WorkerCoordinatorSelfTest.VerifySettledRunSnapshotRetry), c => {
            var check = System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() =>
                WorkerCoordinatorSelfTest.VerifySettledRunSnapshotRetry(c.Logger, c.Directory, c.Project)).Task.Unwrap();
            PumpUntil(() => check.IsCompleted, "跨号终态结算后，空闲连接应能自行恢复。");
            check.GetAwaiter().GetResult();
        }),
        new(Group.Project, "VerifyRunDeliveryForegroundFault", c =>
            VerifyManualSettlement(c.Logger, c.Directory, ManualSettlement.ForegroundFault), RequiresFocus: true),
        new(Group.Project, "VerifyRunDeliveryHiddenFailure", c => VerifyManualSettlement(c.Logger, c.Directory, ManualSettlement.HiddenFailure)),
        new(Group.Project, "VerifyRunDeliveryForcedQuery", c => VerifyManualSettlement(c.Logger, c.Directory, ManualSettlement.ForcedQuery)),
        new(Group.Project, "VerifyRunDeliveryNotRegistered", c => VerifyManualSettlement(c.Logger, c.Directory, ManualSettlement.NotRegistered)),
        new(Group.Project, "VerifyRunDeliveryDialogGate", c => VerifyManualSettlement(c.Logger, c.Directory, ManualSettlement.DialogGate)),
        new(Group.Project, "VerifyRunDeliveryOrdinaryDialog", c => VerifyManualSettlement(c.Logger, c.Directory, ManualSettlement.OrdinaryDialog)),
        new(Group.Project, "VerifyRunDeliveryHiddenRetry", c => VerifyRunDeliveryScenario(c.Logger, c.Directory, "hidden-retry")),
        new(Group.Project, "VerifyQuitRecoveryBeforeSchedule", c => {
            VerifyRunDeliveryScenario(c.Logger, Path.Combine(c.Directory, "force"), "quit-recovery", forceScheduledStart: true);
            VerifyRunDeliveryScenario(c.Logger, Path.Combine(c.Directory, "ordinary"), "quit-recovery");
        }),
        new(Group.Project, nameof(VerifyRunDeliveryScenarios), c => VerifyRunDeliveryScenarios(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyQuitAfterRunSubmission),
            c => VerifyQuitAfterRunSubmission(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduledCommandLineRun),
            c => VerifyScheduledCommandLineRun(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyStartupSettings), c => VerifyStartupSettings(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduledFocusedInput),
            c => VerifyScheduledFocusedInput(c.Logger, c.Directory), RequiresFocus: true),
        new(Group.Project, nameof(VerifyScheduledEdits), c => VerifyScheduledEdits(c.Logger, c.Directory), RequiresFocus: true),
        new(Group.Project, nameof(VerifyScheduledReadOnlyConfiguration),
            c => VerifyScheduledReadOnlyConfiguration(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduledIdleNotReady),
            c => VerifyScheduledIdleNotReady(c.Logger, c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyScheduledRun), c => VerifyScheduledRun(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyForcedScheduledStart), c => VerifyForcedScheduledStart(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyGroupRun), c => VerifyGroupRun(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyRunActivity), c => VerifyRunActivity(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyRunActivityTriggers), c => VerifyRunActivityTriggers(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyRunActivityRecoveredLogs), c => VerifyRunActivityRecoveredLogs(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyRunActivityQueuedTakeover), c => VerifyRunActivityQueuedTakeover(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyRunningConfigurationLock),
            c => VerifyRunningConfigurationLock(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyGroupStructureLock), c => VerifyGroupStructureLock(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduledGroupRun), c => VerifyScheduledGroupRun(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduledRunRecovery), c => VerifyScheduledRunRecovery(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduleAfterUnconfirmedEnd), c => VerifyScheduleAfterUnconfirmedEnd(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduledRunBeforeWorkerReconnect),
            c => VerifyScheduledRunBeforeWorkerReconnect(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduleClock), c => VerifyScheduleClock(c.Logger, c.Directory), RequiresFocus: true),
        new(Group.Project, nameof(VerifyScheduleClockSelection),
            c => VerifyScheduleClockSelection(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduleClockAtLogon), c => VerifyScheduleClockAtLogon(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyScheduleClockGroups), c => VerifyScheduleClockGroups(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyReadyAutoRun), c => VerifyReadyAutoRun(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyAutoRunOnLaunch), c => VerifyAutoRunOnLaunch(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyUnattendedStartupDialogs),
            c => VerifyUnattendedStartupDialogs(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyTelemetryGate), _ => VerifyTelemetryGate()),
        new(Group.Support, nameof(VerifyTelemetryPreference), c => VerifyTelemetryPreference(c.Logger, c.Directory)),
        new(Group.Support, nameof(VerifyGuiTelemetry), _ => VerifyGuiTelemetry()),

        new(Group.Project, nameof(VerifyPretaskModel), c => VerifyPretaskModel(c.Directory)),
        new(Group.Project, nameof(VerifyPretaskGuiWiring), c => VerifyPretaskGuiWiring(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyPresets), c => VerifyPresets(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyFirstConfiguration), c => VerifyFirstConfiguration(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifySchedulePolicies), c => VerifySchedulePolicies(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifySchedulePage), c => VerifySchedulePage(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyInvalidSchedulePolicies),
            c => VerifyInvalidSchedulePolicies(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyConfigurationGroupSchedulePolicies),
            c => VerifyConfigurationGroupSchedulePolicies(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyConfigurationGroupFallback),
            c => VerifyConfigurationGroupFallback(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyConfigurationGroups),
            c => VerifyConfigurationGroups(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifySidebarGroupArrangement),
            c => VerifySidebarGroupArrangement(c.Logger, c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyConfigurationGroupOrdering),
            c => VerifyConfigurationGroupOrdering(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyIndependentConfigurations),
            c => VerifyIndependentConfigurations(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyConfigurationFallback),
            c => VerifyConfigurationFallback(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyConfigurationStoreLog),
            c => VerifyConfigurationStoreLog(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyInvalidConfigurationIsolation),
            c => VerifyInvalidConfigurationIsolation(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyConfigurationSidebar),
            c => VerifyConfigurationSidebar(c.Logger, c.Directory, c.Project), RequiresFocus: true),
        new(Group.Project, nameof(VerifySidebarConfigurationOrder), c => VerifySidebarConfigurationOrder(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyConfigurationHeader), c => VerifyConfigurationHeader(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyBlankParameterLabels), c => VerifyBlankParameterLabels(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyDraftSummarySync), c => VerifyDraftSummarySync(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyEnterCommitsInput), c => VerifyEnterCommitsInput(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyParameterInspector), c => VerifyParameterInspector(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyPlanItemHeaders), c => VerifyPlanItemHeaders(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyParameterInspectorWindow),
            c => VerifyParameterInspectorWindow(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyCheckboxOptions), c => VerifyCheckboxOptions(c.Directory)),
        new(Group.Project, nameof(VerifyCheckboxEditor), c => VerifyCheckboxEditor(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyRequiredInputDefault), c => VerifyRequiredInputDefault(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyPasswordInput), c => VerifyPasswordInput(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyPasswordAndPathEditors),
            c => VerifyPasswordAndPathEditors(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyProjectPlan), c => VerifyProjectPlan(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyTaskCatalogVariants), c => VerifyTaskCatalogVariants(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyTaskGroups), c => VerifyTaskGroups(c.Directory, c.Project)),
        new(Group.Project, nameof(VerifyTaskShelfLayout), c => VerifyTaskShelfLayout(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyOnboarding), c => VerifyOnboarding(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyWelcomeContent), c => VerifyWelcomeContent(c.Directory)),
        new(Group.Project, nameof(VerifyWelcomeDialog), c => VerifyWelcomeDialog(c.Logger, c.Directory)),
        new(Group.Project, nameof(VerifyProjectImports), c => VerifyProjectImports(c.Directory)),
        new(Group.Project, nameof(VerifyProjectIdentityContent), c => VerifyProjectIdentityContent(c.Directory)),
        new(Group.Project, nameof(VerifyProjectMirrorChyan), c => VerifyProjectMirrorChyan(c.Directory)),
        new(Group.Project, nameof(VerifyProjectTelemetry), c => VerifyProjectTelemetry(c.Directory)),
        new(Group.Project, nameof(VerifyProjectIdentityWindow),
            c => VerifyProjectIdentityWindow(c.Logger, c.Directory)),

        new(Group.Other, nameof(VerifyThemeSwitch), c => VerifyThemeSwitch(c.Logger, c.Directory)),
        new(Group.Other, nameof(VerifyChildSessionPresence), c => VerifyChildSessionPresence(c.Logger)),
        new(Group.Other, nameof(VerifyRdpClientClsid), _ => VerifyRdpClientClsid()),
        new(Group.Other, nameof(VerifyChildSessionAudio), _ => VerifyChildSessionAudio()),
        new(Group.Other, nameof(VerifyRdpLogonEvents), _ => VerifyRdpLogonEvents()),
        new(Group.Other, nameof(VerifyTaskDescriptionMarkup), _ => VerifyTaskDescriptionMarkup()),
        new(Group.Other, nameof(VerifyParameterRowLayout), _ => VerifyParameterRowLayout()),
        new(Group.Other, nameof(VerifyUnsupportedProjectConstraints),
            c => VerifyUnsupportedProjectConstraints(c.Directory, c.Project)),
        new(Group.Other, nameof(VerifyInvalidProjectInterfaces),
            c => VerifyInvalidProjectInterfaces(c.Directory, c.Project)),
        new(Group.Other, nameof(VerifyRdpViewingModes), _ => VerifyRdpViewingModes(), RequiresFocus: true),
        new(Group.Other, nameof(VerifyWorkerLogSequenceTracker), _ => VerifyWorkerLogSequenceTracker()),
        new(Group.Other, nameof(VerifyRunLogRouting), c => VerifyRunLogRouting(c.Directory)),

        new(Group.RuntimeControls, nameof(VerifyRuntimeControlScenarios), _ => VerifyRuntimeControlScenarios()),
        new(Group.RuntimeControls, nameof(VerifyRunProgressScenarios), _ => VerifyRunProgressScenarios()),
        new(Group.RuntimeControls, nameof(VerifyRuntimeControlMapping),
            c => VerifyRuntimeControlMapping(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRuntimeSidebarResize),
            c => VerifyRuntimeSidebarResize(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRuntimePanelCollapse),
            c => VerifyRuntimePanelCollapse(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRuntimePanelSections),
            c => VerifyRuntimePanelSections(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRuntimeConsole), c => VerifyRuntimeConsole(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRunProgressWiring),
            c => VerifyRunProgressWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRunResultSection),
            c => VerifyRunResultSection(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyContinueRunWiring),
            c => VerifyContinueRunWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRunRecordPersistence),
            c => VerifyRunRecordPersistence(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRunRecordReconnect),
            c => VerifyRunRecordReconnect(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyLegacyRunRecordClaim),
            c => VerifyLegacyRunRecordClaim(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRunRecordOwnershipAfterReopen),
            c => VerifyRunRecordOwnershipAfterReopen(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRunRecordFileFailures),
            c => VerifyRunRecordFileFailures(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRunResultDate), c => VerifyRunResultDate(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyChildSessionEndResponsiveness),
            c => VerifyChildSessionEndResponsiveness(c.Logger)),
        new(Group.RuntimeControls, nameof(VerifyStartupAndExitWiring),
            c => VerifyStartupAndExitWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifySessionRestoreAndEndWiring),
            c => VerifySessionRestoreAndEndWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifySessionEndWithWorkerWiring),
            c => VerifySessionEndWithWorkerWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyFaultedSessionRetryWiring),
            c => VerifyFaultedSessionRetryWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyPrepareAndRunWiring),
            c => VerifyPrepareAndRunWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyWorkerStopWiring), c => VerifyWorkerStopWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyKilledWorkerWiring),
            c => VerifyKilledWorkerWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyStopUnconfirmedRecoveryWiring),
            c => VerifyStopUnconfirmedRecoveryWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyStopWithoutProjectWiring),
            c => VerifyStopWithoutProjectWiring(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRunResultLogWiring), c => VerifyRunResultLogWiring(c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyKilledWorkerLogWiring), c => VerifyKilledWorkerLogWiring(c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyEndStopsRunFirst), c => VerifyEndStopsRunFirst(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyEndAfterUnconfirmedStop),
            c => VerifyEndAfterUnconfirmedStop(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyEndWithFaultedWorker),
            c => VerifyEndWithFaultedWorker(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyStartEvidenceEnvironmentExit),
            c => VerifyStartEvidenceEnvironmentExit(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyEndWaitsForWorker),
            c => VerifyEndWaitsForWorker(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyEndUnconfirmed), c => VerifyEndUnconfirmed(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyEndConfirmation), c => VerifyEndConfirmation(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyEndHoldsGate), c => VerifyEndHoldsGate(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyVerifiedEndSkipsReplacedSession),
            c => VerifyVerifiedEndSkipsReplacedSession(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyRepeatedEndRequests),
            c => VerifyRepeatedEndRequests(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyExitDuringEndConfirmation),
            c => VerifyExitDuringEndConfirmation(c.Logger, c.Directory)),
        new(Group.RuntimeControls, nameof(VerifyEnvironmentClosing),
            c => VerifyEnvironmentClosing(c.Logger, c.Directory)),

        .. WorkerCoordinatorSelfTest.Checks.Select(check => new Check(Group.Other, $"WorkerCoordinator.{check.Name}",
            c => Task.Run(() => check.Body(c.Logger, c.Directory, c.Project)).GetAwaiter().GetResult()))
    ];

    internal static int Run(string[] args)
    {
        var groups = args.Contains("--support-only", StringComparer.Ordinal) ? new[] { Group.Support }
            : args.Contains("--project-only", StringComparer.Ordinal) ? new[] { Group.Support, Group.Project }
            : args.Contains("--runtime-controls-only", StringComparer.Ordinal) ? new[] { Group.RuntimeControls }
            : Enum.GetValues<Group>();
        // Nothing a self-test drives may ever reach a real telemetry service.
        TelemetryBuild.SelfTestProcess = true;
        // A thrown connection error can be caught by the window and shown in a blocking modal dialog.
        RdpActiveXHost.BeforeConnect = () => {
            Console.Error.WriteLine($"FAIL 自检尝试建立真实 RDP 连接，已阻止连接并终止自检。{Environment.NewLine}{Environment.StackTrace}");
            Environment.Exit(1);
        };
        var root = Path.Combine(Path.GetTempPath(), $"Bunshin-self-test-{Guid.NewGuid():N}");
        // Scenarios open and close windows in turn; closing the last of them must not end the run.
        System.Windows.Application.Current.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
        try {
            var selected = Checks.Where(check => groups.Contains(check.Group))
                .Select(check => (check.Name, (Action)(() => Execute(check, root))));
            if (groups.Contains(Group.Project)) {
                selected = RunLifecycleSelfTest.Cases.Select(test => (test.Method.Name, test)).Concat(selected);
            }
            return SelfTestSuite.Run("GUI SELF-TEST", selected, args, DescribeMachine(),
                args.Contains("--retry-focus") ? name => RetryFocusCheck(name, args) : null);
        } finally {
            try {
                Directory.Delete(root, recursive: true);
            } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                // The isolated temporary directory can be cleaned by the OS later.
            }
        }
    }

    private static bool RetryFocusCheck(string name, string[] args)
    {
        if (!Checks.Any(check => check.Name == name && check.RequiresFocus)) return false;

        var start = new System.Diagnostics.ProcessStartInfo("dotnet") {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { typeof(SelfTestRunner).Assembly.Location, "--self-test", "--only", name, "--focus-rerun" }
        };
        var worker = Array.IndexOf(args, "--worker-exe");
        if (worker >= 0 && worker + 1 < args.Length) {
            start.ArgumentList.Add("--worker-exe");
            start.ArgumentList.Add(args[worker + 1]);
        }
        using var child = System.Diagnostics.Process.Start(start)!;
        // Preserve both UTF-8 streams in verify.ps1's logs, including the isolated attempt's exception.
        Task.WaitAll(child.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput()),
            child.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError()));
        child.WaitForExit();
        var passed = child.ExitCode == 0;
        Console.WriteLine($"FOCUS-RERUN {(passed ? "PASS" : "FAIL")} {name}");
        return passed;
    }

    // Names what results depend on, and how far window-width checks can reach on this screen.
    private static string DescribeMachine()
    {
        if (Forms.Screen.PrimaryScreen is not { } screen) return "ENV 无主显示器";
        var workArea = System.Windows.SystemParameters.WorkArea;
        var scale = screen.Bounds.Width / System.Windows.SystemParameters.PrimaryScreenWidth;
        return $"ENV 工作区={workArea.Width}x{workArea.Height} DIP，缩放={scale:P0}，"
            + $"区域={System.Globalization.CultureInfo.CurrentCulture.Name}，"
            + $"动画={System.Windows.SystemParameters.ClientAreaAnimation}，"
            + $"窗口宽度测试覆盖到 {Math.Min(workArea.Width, 1440)} DIP";
    }

    private static void Execute(Check check, string root)
    {
        var directory = Path.Combine(root, check.Name);
        Directory.CreateDirectory(directory);
        using var logger = new AppLogger(Path.Combine(directory, "logs"));
        check.Body(new Context(logger, directory));
    }

    private static void VerifyProjectPlan(string testDirectory, string projectDirectory)
    {
        var configPath = Path.Combine(testDirectory, "configurations.json");
        var project = ProjectPlanModule.Open(projectDirectory, configPath);
        if (project.Tasks.Count != 1
            || project.Tasks[0].Name != "RealTask"
            || project.Tasks[0].Label != "Real task"
            || !project.Tasks[0].Description.StartsWith("A long task description", StringComparison.Ordinal)) {
            throw new InvalidOperationException("PI task catalog 验证失败。");
        }

        _ = project.AddItem(PlanItemKind.MaaTask, "RealTask");
        using (var configDocument = JsonDocument.Parse(File.ReadAllBytes(configPath))) {
            var root = configDocument.RootElement;
            if (root.GetProperty("SchemaVersion").GetInt32() != ConfigurationSet.CurrentSchemaVersion
                || root.GetProperty("Configurations")[0].GetProperty("SelectedTasks")[0].GetString() != "RealTask"
                || root.GetProperty("Configurations")[0].GetProperty("ExplicitOptions").EnumerateObject().Any()) {
                throw new InvalidOperationException(
                    $"任务配置SchemaVersion {ConfigurationSet.CurrentSchemaVersion} 验证失败。");
            }
        }

        var defaultConfiguration = project.GetConfiguration("RealTask");
        var defaultServer = defaultConfiguration.GlobalOptions.Single();
        var defaultMode = defaultConfiguration.TaskOptions.Single();
        if (defaultServer.Inputs.Single(input => input.Name == "server_range").Value != "978-1012"
            || defaultServer.IsExplicit
            || defaultMode.SelectedCase != "Default"
            || defaultMode.ActiveChildren.Single().SelectedCase != "On") {
            throw new InvalidOperationException("PI option editor 默认视图验证失败。");
        }

        var defaultAttempt = project.CreateRunStartAttempt(project.ActiveConfigurationId);
        var defaultPipeline = defaultAttempt.Plan.Items[0].PipelineOverride;
        if (defaultAttempt.Plan.Items.Count != 1
            || defaultAttempt.Plan.Items[0].TaskName != "RealTask"
            || defaultAttempt.Plan.ResolvedGlobalOptions.GetProperty("ServerRange")
                .GetProperty("server_range").GetString() != "978-1012"
            || defaultAttempt.Plan.Items[0].ResolvedOptions.GetProperty("Mode").GetString() != "Default"
            || defaultAttempt.Plan.Items[0].ResolvedOptions.GetProperty("Nested").GetString() != "On"
            || defaultPipeline.ValueKind != JsonValueKind.Array
            || defaultPipeline.GetArrayLength() != 4
            || !defaultPipeline[0].GetProperty("ScopeOrder").GetProperty("task").GetBoolean()
            || !defaultPipeline[1].GetProperty("ScopeOrder").GetProperty("global").GetBoolean()
            || !defaultPipeline[2].GetProperty("ScopeOrder").GetProperty("task_option").GetBoolean()
            || !defaultPipeline[3].GetProperty("ScopeOrder").GetProperty("nested").GetBoolean()
            || defaultPipeline[1].GetProperty("TypedValues").GetProperty("retry_count").GetInt32() != 3
            || !defaultPipeline[1].GetProperty("TypedValues").GetProperty("enabled").GetBoolean()
            || defaultPipeline[1].GetProperty("TypedValues").GetProperty("summary").GetString()
                != "978-1012:3:true"
            || defaultPipeline[0].GetProperty("SelfTestEntry").TryGetProperty("mode", out _)
            || defaultPipeline[2].GetProperty("SelfTestEntry").TryGetProperty("enabled", out _)
            || defaultAttempt.PlanDigest != CanonicalDigest.ComputePlanDigestV2(defaultAttempt.Plan)) {
            throw new InvalidOperationException("正式 PI Resolver / RunPlan / planDigest 验证失败。");
        }

        project.SetInputValue("ServerRange", "server_range", "978");
        project.SetSelectedCase("Nested", "Off");
        using (var configDocument = JsonDocument.Parse(File.ReadAllBytes(configPath))) {
            var explicitOptions = configDocument.RootElement.GetProperty("Configurations")[0]
                .GetProperty("ExplicitOptions");
            if (explicitOptions.GetProperty("ServerRange").GetProperty("Inputs")
                    .GetProperty("server_range").GetString() != "978"
                || explicitOptions.GetProperty("Nested").GetProperty("SelectedCase")
                    .GetString() != "Off") {
                throw new InvalidOperationException("任务配置explicit option 序列化验证失败。");
            }
        }

        var explicitAttempt = project.CreateRunStartAttempt(project.ActiveConfigurationId);
        var explicitPipeline = explicitAttempt.Plan.Items[0].PipelineOverride;
        var explicitServerRange = explicitPipeline[1]
            .GetProperty("ParseServer").GetProperty("recognition").GetProperty("param")
            .GetProperty("custom_recognition_param").GetString();
        if (explicitAttempt.Plan.ResolvedGlobalOptions.GetProperty("ServerRange")
                .GetProperty("server_range").GetString() != "978"
            || explicitAttempt.Plan.Items[0].ResolvedOptions.GetProperty("Nested").GetString() != "Off"
            || explicitServerRange != "978"
            || explicitPipeline.GetArrayLength() != 4
            || explicitPipeline[3].GetProperty("SelfTestEntry").GetProperty("nested").GetBoolean()
            || explicitPipeline[1].GetProperty("TypedValues").GetProperty("summary").GetString()
                != "978:3:true"
            || explicitAttempt.PlanDigest == defaultAttempt.PlanDigest) {
            throw new InvalidOperationException("PI explicit input/switch resolution 验证失败。");
        }

        project.SetSelectedCase("Mode", "Minimal");
        var dormantConfiguration = project.GetConfiguration("RealTask");
        if (dormantConfiguration.TaskOptions.Single().ActiveChildren.Count != 0) {
            throw new InvalidOperationException("PI nested option active graph 验证失败。");
        }
        using (var configDocument = JsonDocument.Parse(File.ReadAllBytes(configPath))) {
            if (configDocument.RootElement.GetProperty("Configurations")[0].GetProperty("ExplicitOptions")
                    .GetProperty("Nested").GetProperty("SelectedCase").GetString() != "Off") {
                throw new InvalidOperationException("任务配置dormant intent 保留验证失败。");
            }
        }
        var dormantAttempt = project.CreateRunStartAttempt(project.ActiveConfigurationId);
        if (dormantAttempt.Plan.Items[0].ResolvedOptions.TryGetProperty("Nested", out _)
            || dormantAttempt.Plan.Items[0].PipelineOverride.GetArrayLength() != 3) {
            throw new InvalidOperationException("Dormant option 不应进入 Run Plan。");
        }

        project.SetSelectedCase("Mode", "Default");
        var restoredAttempt = project.CreateRunStartAttempt(project.ActiveConfigurationId);
        if (restoredAttempt.Plan.Items[0].ResolvedOptions.GetProperty("Nested").GetString() != "Off"
            || restoredAttempt.Plan.Items[0].PipelineOverride[3]
                .GetProperty("SelfTestEntry").GetProperty("nested").GetBoolean()) {
            throw new InvalidOperationException("PI nested dormant intent 恢复验证失败。");
        }

        try {
            project.SetInputValue("ServerRange", "server_range", "not-a-server");
            throw new InvalidOperationException("PI input verify 未拒绝非法显式值。");
        } catch (InvalidDataException) {
            // Expected: invalid edits are not persisted.
        }
        VerifyRejectedInputEdit(project, "retry_count", "3.5");
        VerifyRejectedInputEdit(project, "enabled", "not-a-bool");
        var retainedInputs = project.GetConfiguration("RealTask").GlobalOptions.Single().Inputs
            .ToDictionary(input => input.Name, input => input.Value, StringComparer.Ordinal);
        if (retainedInputs["server_range"] != "978"
            || retainedInputs["retry_count"] != "3"
            || retainedInputs["enabled"] != "true") {
            throw new InvalidOperationException("非法显式值不应覆盖最后一次合法配置。");
        }

        var resetProject = ProjectPlanModule.Open(
            projectDirectory, Path.Combine(testDirectory, "default-configurations.json"));
        _ = resetProject.AddItem(PlanItemKind.MaaTask, "RealTask");
        var resetAttempt = resetProject.CreateRunStartAttempt(resetProject.ActiveConfigurationId);
        if (resetAttempt.Plan.ResolvedGlobalOptions.GetProperty("ServerRange")
                .GetProperty("server_range").GetString() != "978-1012"
            || resetAttempt.Plan.Items[0].ResolvedOptions.GetProperty("Mode").GetString() != "Default"
            || resetAttempt.Plan.Items[0].ResolvedOptions.GetProperty("Nested").GetString() != "On") {
            throw new InvalidOperationException("PI option 跟随项目默认验证失败。");
        }
    }

    private static void VerifyTaskCatalogVariants(string testDirectory, string sourceProjectDirectory)
    {
        var sourceInterface = File.ReadAllText(Path.Combine(sourceProjectDirectory, "interface.json"));
        var root = JsonNode.Parse(sourceInterface)?.AsObject()
                   ?? throw new InvalidOperationException("PI task catalog fixture 解析失败。");
        var tasks = root["task"]!.AsArray();
        tasks.Add(new JsonObject {
            ["name"] = "LongLabelTask",
            ["label"] = "A deliberately long task label that must remain available without truncation",
            ["description"] = null,
            ["entry"] = "LongLabelEntry",
            ["option"] = new JsonArray()
        });
        tasks.Add(new JsonObject {
            ["name"] = "MissingDescriptionTask",
            ["label"] = "Missing description",
            ["entry"] = "MissingDescriptionEntry",
            ["option"] = new JsonArray()
        });
        tasks.Add(new JsonObject {
            ["name"] = "WhitespaceDescriptionTask",
            ["label"] = "Whitespace description",
            ["description"] = "   ",
            ["entry"] = "WhitespaceDescriptionEntry",
            ["option"] = new JsonArray()
        });

        var projectDirectory = Path.Combine(testDirectory, "task-catalog-variants");
        Directory.CreateDirectory(projectDirectory);
        File.WriteAllText(Path.Combine(projectDirectory, "interface.json"), root.ToJsonString());
        var configPath = Path.Combine(projectDirectory, "configurations.json");
        var project = ProjectPlanModule.Open(projectDirectory, configPath);
        if (project.Tasks.Count != 4
            || project.Tasks.Select(task => task.Name).SequenceEqual(
                ["RealTask", "LongLabelTask", "MissingDescriptionTask", "WhitespaceDescriptionTask"]) is false
            || project.Tasks[1].Label.Length < 60
            || project.Tasks[1].Description.Length != 0
            || project.Tasks[2].Description.Length != 0
            || !string.IsNullOrWhiteSpace(project.Tasks[3].Description)) {
            throw new InvalidOperationException("PI task 顺序、长 label 或可选 description 验证失败。");
        }

        _ = project.AddItem(PlanItemKind.MaaTask, "RealTask");
        project.SetSelectedCase("Mode", "Minimal");
        _ = project.RemoveItem(PlanItemKind.MaaTask, "RealTask");
        _ = project.AddItem(PlanItemKind.MaaTask, "LongLabelTask");
        if (project.GetConfiguration("LongLabelTask").TaskOptions.Count != 0) {
            throw new InvalidOperationException("无 option task 不应生成 task editor。");
        }
        _ = project.RemoveItem(PlanItemKind.MaaTask, "LongLabelTask");
        _ = project.AddItem(PlanItemKind.MaaTask, "RealTask");
        if (project.GetConfiguration("RealTask").TaskOptions.Single().SelectedCase != "Minimal") {
            throw new InvalidOperationException("task selection 切换未保留显式 option intent。");
        }

        if (!project.AddItem(PlanItemKind.MaaTask, "LongLabelTask")
            || !project.AddItem(PlanItemKind.MaaTask, "MissingDescriptionTask")
            || !project.AddItem(PlanItemKind.MaaTask, "WhitespaceDescriptionTask")
            || project.AddItem(PlanItemKind.MaaTask, "RealTask")) {
            throw new InvalidOperationException("执行计划添加或重复任务约束验证失败。");
        }
        _ = project.MoveTask("WhitespaceDescriptionTask", 0);
        _ = project.MoveTask("MissingDescriptionTask", 1);
        var expected = new[] {
            "WhitespaceDescriptionTask", "MissingDescriptionTask", "RealTask", "LongLabelTask"
        };
        if (!project.SelectedTaskNames.SequenceEqual(expected)) {
            throw new InvalidOperationException("执行计划 reorder 结果验证失败。");
        }
        var attempt = project.CreateRunStartAttempt(project.ActiveConfigurationId);
        if (!attempt.Plan.Items.Select(item => item.TaskName).SequenceEqual(expected)) {
            throw new InvalidOperationException("Run Plan 未保持 SelectedTasks 执行顺序。");
        }

        var restored = ProjectPlanModule.Open(projectDirectory, configPath);
        if (!restored.SelectedTaskNames.SequenceEqual(expected)
            || restored.GetConfiguration("LongLabelTask").TaskOptions.Count != 0) {
            throw new InvalidOperationException("执行计划保存/恢复顺序验证失败。");
        }
        if (!restored.RemoveItem(PlanItemKind.MaaTask, "MissingDescriptionTask")
            || restored.RemoveItem(PlanItemKind.MaaTask, "MissingDescriptionTask")
            || !restored.SelectedTaskNames.SequenceEqual(
                ["WhitespaceDescriptionTask", "RealTask", "LongLabelTask"])) {
            throw new InvalidOperationException("执行计划删除与顺序保持验证失败。");
        }
        using var configDocument = JsonDocument.Parse(File.ReadAllBytes(configPath));
        var persisted = configDocument.RootElement.GetProperty("Configurations")[0].GetProperty("SelectedTasks")
            .EnumerateArray().Select(item => item.GetString()).ToArray();
        if (!persisted.SequenceEqual(new[] { "WhitespaceDescriptionTask", "RealTask", "LongLabelTask" })) {
            throw new InvalidOperationException("SelectedTasks 持久化顺序验证失败。");
        }
    }

    private static void VerifyTaskGroups(string testDirectory, string sourceProjectDirectory)
    {
        var source = File.ReadAllText(Path.Combine(sourceProjectDirectory, "interface.json"));
        var directory = Path.Combine(testDirectory, "task-groups");
        Directory.CreateDirectory(directory);
        var interfacePath = Path.Combine(directory, "interface.json");
        var configPath = Path.Combine(directory, "config.json");
        File.WriteAllText(interfacePath, source);
        var baseline = ProjectPlanModule.Open(directory, configPath);
        if (baseline.Groups.Count != 0 || baseline.Tasks.Any(task => task.Groups.Count != 0)) {
            throw new InvalidOperationException("未声明 group 的 PI 应提供空分组。");
        }
        var before = baseline.CreateRunStartAttempt(baseline.ActiveConfigurationId).Plan;
        var savedConfig = File.ReadAllText(configPath);
        var root = JsonNode.Parse(source)!.AsObject();
        root["group"] = new JsonArray(
            new JsonObject {
                ["name"] = "daily", ["label"] = "日常", ["description"] = "日常任务说明",
                ["icon"] = "groups/daily.png", ["default_expand"] = false
            },
            new JsonObject { ["name"] = "battle" },
            new JsonObject { ["name"] = "expanded", ["default_expand"] = true });
        root["task"]![0]!["group"] = new JsonArray("daily", "battle", "unknown");
        File.WriteAllText(interfacePath, root.ToJsonString());
        var grouped = ProjectPlanModule.Open(directory, configPath);
        if (!grouped.Groups.Select(group => group.Name).SequenceEqual(["daily", "battle", "expanded"])
            || grouped.Groups[0] != new ProjectTaskGroup("daily", "日常", "日常任务说明", "groups/daily.png", false)
            || grouped.Groups[1] != new ProjectTaskGroup("battle", "battle", "", null, true)
            || grouped.Groups[2] != new ProjectTaskGroup("expanded", "expanded", "", null, true)
            || !grouped.Tasks[0].Groups.SequenceEqual(["daily", "battle", "unknown"])) {
            throw new InvalidOperationException("group 展示元数据、默认值、顺序或多组引用丢失。");
        }
        var after = grouped.CreateRunStartAttempt(grouped.ActiveConfigurationId).Plan;
        if (before.RuntimeProfileDigest != after.RuntimeProfileDigest
            || before.Items[0].TaskName != after.Items[0].TaskName
            || before.Items[0].Entry != after.Items[0].Entry
            || before.Items[0].PipelineOverride.GetRawText() != after.Items[0].PipelineOverride.GetRawText()
            || File.ReadAllText(configPath) != savedConfig) {
            throw new InvalidOperationException("分组元数据不应改变执行内容或用户配置。");
        }
        root["group"] = new JsonArray();
        root["task"]![0]!["group"] = new JsonArray();
        File.WriteAllText(interfacePath, root.ToJsonString());
        var empty = ProjectPlanModule.Open(directory, configPath);
        if (empty.Groups.Count != 0 || empty.Tasks[0].Groups.Count != 0) {
            throw new InvalidOperationException("空 group 数组解析失败。");
        }

        VerifyRejectedProjectInterface(testDirectory, source, "invalid-group-array", "$.group",
            node => node["group"] = "daily");
        VerifyRejectedProjectInterface(testDirectory, source, "invalid-group-name", "name",
            node => node["group"] = new JsonArray(new JsonObject { ["name"] = "" }));
        VerifyRejectedProjectInterface(testDirectory, source, "duplicate-group", "重复 group.name",
            node => node["group"] = new JsonArray(
                new JsonObject { ["name"] = "daily" }, new JsonObject { ["name"] = "daily" }));
        VerifyRejectedProjectInterface(testDirectory, source, "invalid-group-expand", "default_expand",
            node => node["group"] = new JsonArray(
                new JsonObject { ["name"] = "daily", ["default_expand"] = "false" }));
        VerifyRejectedProjectInterface(testDirectory, source, "invalid-task-group", "$.task[0].group",
            node => node["task"]![0]!["group"] = "daily");
        VerifyRejectedProjectInterface(testDirectory, source, "invalid-task-group-item", "$.task[0].group",
            node => node["task"]![0]!["group"] = new JsonArray(123));
    }

    private static void VerifyTaskShelfLayout(AppLogger logger, string testDirectory)
    {
        RunOnboardingScenario(logger, Path.Combine(testDirectory, "grouped-shelf"), (window, directory) => {
            var workspace = (System.Windows.FrameworkElement)window.TaskPlanEditor.FindName("TaskWorkspacePanel");
            var shelf = (System.Windows.FrameworkElement)window.TaskPlanEditor.FindName("TaskShelfContent");
            var catalog = (System.Windows.Controls.StackPanel)window.TaskPlanEditor.FindName("AvailableTasksPanel");
            var catalogScroll =
                (System.Windows.Controls.ScrollViewer)window.TaskPlanEditor.FindName("AvailableTasksScroll");
            var planScroll = (System.Windows.Controls.ScrollViewer)window.TaskPlanEditor.FindName("PlanScroll");
            var search = (System.Windows.Controls.TextBox)window.TaskPlanEditor.FindName("TaskSearchBox");
            if (shelf.Visibility != System.Windows.Visibility.Collapsed) {
                throw new InvalidOperationException("添加任务面板应默认收起。");
            }
            // The shelf overlays the full plan viewport, so populate enough rows to make that viewport scroll.
            var project = ProjectOf(window);
            foreach (var index in Enumerable.Range(4, 16)) {
                project.AddItem(Protocol.PlanItemKind.MaaTask, $"Task{index}");
            }
            InvokeEditor(window, "RenderTaskPlan");
            ClickOnboarding(window, "TaskShelfHeaderButton");
            foreach (var width in new[] { 1440, 920 }) {
                window.Width = width;
                window.Height = width == 920 ? 640 : 900;
                PumpOnboarding();
                if (shelf.ActualHeight > Math.Min(762, workspace.ActualHeight - 32) + PixelTolerance
                    || planScroll.ActualHeight < 132 - PixelTolerance
                    || catalogScroll.ExtentWidth > catalogScroll.ViewportWidth + PixelTolerance) {
                    throw new InvalidOperationException("添加任务面板必须限高、独立滚动，并为执行计划保留最小高度。");
                }
                var planTop = planScroll.TranslatePoint(new System.Windows.Point(), workspace).Y;
                var planOffset = planScroll.VerticalOffset;
                catalogScroll.ScrollToBottom();
                PumpOnboarding();
                if (catalogScroll.ScrollableHeight > 0 && catalogScroll.VerticalOffset <= 0
                    || planScroll.VerticalOffset != planOffset
                    || Math.Abs(planScroll.TranslatePoint(new System.Windows.Point(), workspace).Y - planTop) > 1) {
                    throw new InvalidOperationException("滚动可用任务不得移动执行计划。");
                }
                catalogScroll.ScrollToTop();
                if (width == 920) {
                    planScroll.ScrollToBottom();
                    PumpOnboarding();
                    if (planScroll.VerticalOffset <= 0 || catalogScroll.VerticalOffset != 0) {
                        throw new InvalidOperationException("面板打开时执行计划仍须独立滚动。");
                    }
                    planScroll.ScrollToTop();
                }
            }
            var first = catalog.Children.OfType<System.Windows.Controls.Expander>().First();
            if (first.IsExpanded) {
                throw new InvalidOperationException("分类应遵循 default_expand=false。");
            }
            foreach (var group in catalog.Children.OfType<System.Windows.Controls.Expander>()) {
                group.IsExpanded = true;
            }
            PumpUntil(() => catalogScroll.ScrollableHeight > 0, "展开所有分类后，可用任务面板应可以独立滚动。");
            first.IsExpanded = false;
            search.Text = "RealTask";
            PumpOnboarding();
            var matches = catalog.Children.OfType<System.Windows.Controls.Expander>().ToArray();
            var chips = ConfigurationDescendants(catalog).OfType<System.Windows.Controls.Button>()
                .Where(button => button.Tag is ProjectTaskChoice).ToArray();
            if (matches.Length != 2 || matches.Any(section => !section.IsExpanded) || chips.Length != 2
                || chips.Any(chip => !chip.IsEnabled || !System.Windows.Automation.AutomationProperties.GetName(chip)
                    .StartsWith("已添加", StringComparison.Ordinal))
                || ((System.Windows.Controls.TextBlock)window.TaskPlanEditor.FindName("AvailableTaskCountText")).Text
                    != "1 / 38") {
                throw new InvalidOperationException("搜索应展开所有匹配分类、显示匹配数，多组任务共享已添加状态。");
            }
            var planItems = (System.Windows.Controls.Panel)window.TaskPlanEditor.FindName("PlanItemsPanel");
            var cards = planItems.Children.Count;
            chips[0].RaiseEvent(new System.Windows.RoutedEventArgs(
                System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            PumpOnboarding();
            if (planItems.Children.Count != cards) {
                throw new InvalidOperationException("点击已添加任务只应定位执行计划卡片，不能重复添加。");
            }
            search.Text = "no-such-task";
            PumpOnboarding();
            if (catalog.Children.Count != 1 || catalog.Children[0] is not System.Windows.Controls.TextBlock) {
                throw new InvalidOperationException("无搜索结果应显示空态。");
            }
            // Esc reaches the window from wherever focus is, here a plan card outside the panel.
            void Escape() => planItems.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, System.Windows.PresentationSource.FromVisual(window),
                0, System.Windows.Input.Key.Escape) {
                RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent
            });
            Escape();
            PumpOnboarding();
            if (shelf.Visibility != System.Windows.Visibility.Visible || search.Text.Length != 0) {
                throw new InvalidOperationException("第一次 Esc 只应清空搜索。");
            }
            first = catalog.Children.OfType<System.Windows.Controls.Expander>().First();
            if (first.IsExpanded) {
                throw new InvalidOperationException("清空搜索应恢复分类展开状态。");
            }
            first.IsExpanded = true;
            InvokeEditor(window, "RenderTaskPlan");
            PumpOnboarding();
            if (!catalog.Children.OfType<System.Windows.Controls.Expander>().First().IsExpanded) {
                throw new InvalidOperationException("刷新任务计划不应重置分类展开状态。");
            }
            catalog.Children.OfType<System.Windows.Controls.Expander>().First().IsExpanded = false;
            Escape();
            PumpOnboarding();
            if (shelf.Visibility != System.Windows.Visibility.Collapsed) {
                throw new InvalidOperationException("搜索为空时 Esc 应关闭添加任务面板。");
            }
            ClickOnboarding(window, "TaskShelfHeaderButton");
            search.Text = "RealTask";
            ClickOnboarding(window, "TaskShelfHeaderButton");
            if (search.Text.Length != 0 || shelf.Visibility != System.Windows.Visibility.Collapsed) {
                throw new InvalidOperationException("完成添加不得遗留隐藏的搜索筛选。");
            }

            ClickOnboarding(window, "TaskShelfHeaderButton");
            System.Windows.Controls.Button Chip(string label) => ConfigurationDescendants(catalog)
                .OfType<System.Windows.Controls.Button>().Single(button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == $"添加任务：{label}");
            var expanded = EditorField("_expandedTask");
            var expandedBefore = expanded.GetValue(window.TaskPlanEditor);
            foreach (var label in new[] { "日常任务 2", "日常任务 3" }) {
                Chip(label).RaiseEvent(new System.Windows.RoutedEventArgs(
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpOnboarding();
            }
            var addedBadge = (System.Windows.FrameworkElement)window.TaskPlanEditor.FindName("AddedTasksBadge");
            var added = planItems.Children.OfType<System.Windows.Controls.Border>()
                .Single(card => card.Tag is ProjectTaskChoice { Label: "日常任务 3" });
            var shown = added.TransformToAncestor(planScroll).TransformBounds(
                new System.Windows.Rect(0, 0, added.ActualWidth, added.ActualHeight));
            if (shown.Top < -PixelTolerance || shown.Bottom > planScroll.ViewportHeight + PixelTolerance) {
                throw new InvalidOperationException("新添加的任务应滚入视野。");
            }
            if (shelf.Visibility != System.Windows.Visibility.Visible || planItems.Children.Count <= cards
                || ((System.Windows.Controls.TextBlock)window.TaskPlanEditor.FindName("AddedTasksText")).Text
                    != "已添加 2 项"
                || addedBadge.ToolTip as string != "日常任务 2、日常任务 3"
                || !Equals(expanded.GetValue(window.TaskPlanEditor), expandedBefore)) {
                throw new InvalidOperationException("连续添加时面板保持打开、统计本次添加，且新任务不自动展开。");
            }
            ClickOnboarding(window, "TaskShelfHeaderButton");
            ClickOnboarding(window, "TaskShelfHeaderButton");
            if (addedBadge.Visibility != System.Windows.Visibility.Collapsed) {
                throw new InvalidOperationException("重新打开面板应重新统计本次添加。");
            }
            VerifyAddedTasksPerConfiguration(window);
            window.SetExitInProgress(true);
            if (shelf.Visibility != System.Windows.Visibility.Collapsed
                || ((System.Windows.UIElement)window.TaskPlanEditor.FindName("TaskShelfHeaderButton")).IsEnabled) {
                throw new InvalidOperationException("锁定时添加任务面板应收起且按钮禁用。");
            }
            window.SetExitInProgress(false);
            ClickOnboarding(window, "TaskShelfHeaderButton");
            var screenshotDirectory = Environment.GetEnvironmentVariable("BUNSHIN_TASK_SCREENSHOTS");
            if (!string.IsNullOrEmpty(screenshotDirectory)) {
                Directory.CreateDirectory(screenshotDirectory);
                foreach (var width in new[] { 920, 1440 }) {
                    window.Width = width;
                    window.Height = width == 920 ? 640 : 900;
                    PumpOnboarding();
                    RenderScreenshot(window, Path.Combine(screenshotDirectory, $"task-shelf-{width}.png"));
                }
            }
        }, directory => {
            var path = Path.Combine(directory, "interface.json");
            var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var groups = new JsonArray();
            for (var index = 0; index < 12; index++) {
                groups.Add(new JsonObject {
                    ["name"] = $"group{index}", ["label"] = $"任务分类 {index + 1}",
                    ["default_expand"] = index != 0
                });
            }
            root["group"] = groups;
            root["task"]![0]!["group"] = new JsonArray("group0", "group1");
            for (var index = 0; index < 36; index++) {
                root["task"]!.AsArray().Add(new JsonObject {
                    ["name"] = $"Task{index}", ["entry"] = $"Entry{index}",
                    ["label"] = index == 0 ? new string('长', 60) : $"日常任务 {index + 1}",
                    ["group"] = new JsonArray($"group{index % 12}")
                });
            }
            root["task"]!.AsArray().Add(new JsonObject {
                ["name"] = "Ungrouped", ["label"] = "未分组任务", ["entry"] = "Ungrouped",
                ["group"] = new JsonArray("unknown")
            });
            File.WriteAllText(path, root.ToJsonString());
        });
    }

    private static void VerifyTaskDescriptionMarkup()
    {
        var document = MarkdownDocument.Create(
            "# 标题\n\n普通段落 **粗体** *斜体* `code` [链接](https://example.com)  \n换行"
            + "\n\n- 第一项\n- 第二项\n\n3. 第三项\n4. 第四项", _ => { });
        var blocks = document.Blocks.ToArray();
        var heading = (System.Windows.Documents.Paragraph)blocks[0];
        var paragraph = (System.Windows.Documents.Paragraph)blocks[1];
        var inlines = paragraph.Inlines.ToArray();
        var unordered = (System.Windows.Documents.List)blocks[2];
        var ordered = (System.Windows.Documents.List)blocks[3];
        if (heading.FontSize <= document.FontSize || paragraph.LineHeight < document.FontSize
            || !inlines.Any(inline => inline.FontWeight == System.Windows.FontWeights.Bold)
            || !inlines.Any(inline => inline.FontStyle == System.Windows.FontStyles.Italic)
            || !inlines.OfType<System.Windows.Documents.Run>().Any(run => run.Text == "code")
            || !inlines.OfType<System.Windows.Documents.Hyperlink>().Any(link =>
                link.NavigateUri.AbsoluteUri == "https://example.com/")
            || !inlines.OfType<System.Windows.Documents.LineBreak>().Any()
            || unordered.MarkerStyle != System.Windows.TextMarkerStyle.Disc || unordered.ListItems.Count != 2
            || ordered.MarkerStyle != System.Windows.TextMarkerStyle.Decimal || ordered.StartIndex != 3) {
            throw new InvalidOperationException("任务说明 Markdown 标题、段落、强调、代码、链接或列表验证失败。");
        }
        const string legacy = "<span>旧说明</span><br>下一行";
        var legacyDocument = MarkdownDocument.Create(legacy, _ => { });
        var text = new System.Windows.Documents.TextRange(
            legacyDocument.ContentStart, legacyDocument.ContentEnd).Text.TrimEnd();
        if (text != legacy || MarkdownDocument.Create(string.Empty, _ => { }).Blocks.Count != 0) {
            throw new InvalidOperationException("旧 HTML 不应剥离标签或转换换行；空说明应为空文档。");
        }
    }

    private static void VerifyRejectedInputEdit(ProjectPlanModule project, string inputName, string invalidValue)
    {
        if (project.CheckInputValue("ServerRange", inputName, invalidValue) is null) {
            throw new InvalidOperationException($"PI input {inputName} 的单字段检查未拒绝非法值。");
        }
        try {
            project.SetInputValue("ServerRange", inputName, invalidValue);
            throw new InvalidOperationException($"PI input {inputName} 未拒绝非法显式值。");
        } catch (InvalidDataException) {
            // Expected: invalid edits are not persisted.
        }
    }

    private static void VerifyWorkerLogSequenceTracker()
    {
        var firstInstance = Guid.NewGuid();
        var secondInstance = Guid.NewGuid();
        var tracker = new WorkerLogSequenceTracker();
        if (!tracker.BeginWorkerInstance(firstInstance)
            || tracker.Observe(1) != WorkerLogSequenceDisposition.Contiguous
            || tracker.Observe(3) != WorkerLogSequenceDisposition.Gap
            || tracker.LastContiguousSequence != 1
            || tracker.HighestObservedSequence != 3
            || tracker.Observe(2) != WorkerLogSequenceDisposition.Contiguous
            || tracker.Observe(3) != WorkerLogSequenceDisposition.Contiguous
            || tracker.Observe(3) != WorkerLogSequenceDisposition.Duplicate) {
            throw new InvalidOperationException("Worker 日志连续 sequence 跟踪验证失败。 ");
        }
        if (tracker.BeginWorkerInstance(firstInstance) || tracker.LastContiguousSequence != 3) {
            throw new InvalidOperationException("同一 Worker Instance 不应重置 Log Transport Cursor。 ");
        }
        if (!tracker.BeginWorkerInstance(secondInstance)
            || tracker.LastContiguousSequence != 0
            || tracker.HighestObservedSequence != 0) {
            throw new InvalidOperationException("新 Worker Instance 未重置 Log Transport Cursor。 ");
        }
        if (tracker.Observe(1) != WorkerLogSequenceDisposition.Contiguous
            || tracker.LastContiguousSequence != 1) {
            throw new InvalidOperationException("新 Worker Instance 重置后首条日志未被接受。 ");
        }
        if (tracker.Observe(5) != WorkerLogSequenceDisposition.Gap
            || tracker.LastContiguousSequence != 1
            || tracker.HighestObservedSequence != 5) {
            throw new InvalidOperationException("新 Worker Instance 的 gap 检测或 target 跟踪失败。 ");
        }

        tracker.ObserveTarget(8);
        tracker.SkipToFirstAvailable(6);
        if (tracker.LastContiguousSequence != 5 || tracker.Observe(6) != WorkerLogSequenceDisposition.Contiguous) {
            throw new InvalidOperationException("Worker 日志 eviction gap 恢复验证失败。 ");
        }
    }

    private static void VerifyRunLogRouting(string testDirectory)
    {
        var logDirectory = Path.Combine(testDirectory, "run-log-routing");
        var logger = new AppLogger(logDirectory);
        if (TypeDescriptor.GetProperties(typeof(MainWindow))[nameof(MainWindow.LogLines)] is null) {
            throw new InvalidOperationException("GUI 运行日志集合无法被 WPF Binding 发现。 ");
        }

        var timestampUtc = new DateTime(2026, 8, 24, 6, 30, 0, DateTimeKind.Utc);
        var userEntry = new WorkerLogEntry(
            1, timestampUtc, "INFO", ProtocolConstants.RunLogSource, "用户日志",
            false, null, Guid.NewGuid(), Guid.NewGuid(), "Task");
        var diagnosticEntry = userEntry with { Sequence = 2, Source = "runtime.task" };
        var visibleEntries = new[] { userEntry, diagnosticEntry }
            .Select(entry => MainWindow.CreateUserFacingRunLogEntry(entry))
            .Where(entry => entry is not null)
            .Cast<LogEntry>()
            .ToArray();
        var expectedTimestamp = new DateTimeOffset(timestampUtc).ToLocalTime();
        if (visibleEntries.Length != 1
            || visibleEntries[0].Timestamp != expectedTimestamp
            || visibleEntries[0].Level != LogLevel.Info
            || visibleEntries[0].Message != userEntry.Message) {
            throw new InvalidOperationException("GUI 运行日志 source、timestamp 或 message 路由验证失败。 ");
        }

        VerifyRunLogGroups(userEntry);
        MainWindow.WriteWorkerDiagnosticLog(logger, userEntry);
        MainWindow.WriteWorkerDiagnosticLog(logger, diagnosticEntry);
        logger.Info("GUI diagnostic only");
        logger.Debug("self-test-debug");
        logger.Info("self-test-info");
        logger.Dispose();
        var logText = string.Join(
            Environment.NewLine, Directory.EnumerateFiles(logDirectory, "*.log").Select(File.ReadAllText));
        if (!Regex.IsMatch(logText, @"\[DEBUG\] \[T\d+\] \[[^\]]+\] self-test-debug")
            || !Regex.IsMatch(logText, @"\[INFO\] \[T\d+\] \[[^\]]+\] self-test-info")
            || !logText.Contains("[run] 用户日志", StringComparison.Ordinal)
            || !logText.Contains("[runtime.task] 用户日志", StringComparison.Ordinal)
            || !logText.Contains("GUI diagnostic only", StringComparison.Ordinal)) {
            throw new InvalidOperationException("DEBUG+ 文件日志验证失败。");
        }
    }

    // Run logs keep their Run and Plan Item, take the Run Plan's task label, and group by Plan Item newest first.
    private static void VerifyRunLogGroups(WorkerLogEntry template)
    {
        var runId = Guid.NewGuid();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var empty = JsonDocument.Parse("{}").RootElement.Clone();
        RunPlanItem Item(Guid id) => new(id, "Daily", "日常任务", "Entry", empty, empty);
        var plan = new RunPlan(1, DateTime.UtcNow, new ProjectProvenance("self-test", "1", 1, "self-test"),
            "self-test", empty, [Item(first), Item(second)]);
        var record = new WorkerAdmissionRecord(Guid.NewGuid(), "token", 1, Environment.ProcessId, "self-test",
            DateTime.UtcNow);
        var snapshot = WorkerCoordinatorSelfTest.CreateSnapshot(record, 0) with {
            LastRun = new RunSnapshot(runId, "digest", RunState.Succeeded, DateTime.UtcNow, null, null, null, null,
                null, plan, [], null, null)
        };
        LogEntry Create(Guid? planItemId, string? taskName) => MainWindow.CreateUserFacingRunLogEntry(template with {
            RunId = planItemId is null ? null : runId, PlanItemId = planItemId, TaskName = taskName
        }, snapshot)!;
        var firstLog = Create(first, "Daily");
        var secondLog = Create(second, "Daily");
        var fallback = Create(Guid.NewGuid(), "Fallback");
        var environment = Create(null, null);
        Require(firstLog.RunId == runId && firstLog.PlanItemId == first && firstLog.TaskLabel == "日常任务"
            && fallback.TaskLabel == "Fallback" && environment.TaskLabel is null && environment.PlanItemId is null,
            "运行日志必须保留 RunId 与 PlanItemId，标签按 Run Plan TaskLabel、TaskName 回退。");

        var feed = new RunLogFeed(capacity: 3);
        var items = feed.Items;
        var heading = new RunLogHeader(runId, new(RunTriggerKind.Manual), DateTimeOffset.Now);
        object[] Headings() => items.OfType<RunLogGroup>().ToArray();
        Require(feed.Add(firstLog, heading) == (0, 3) && feed.Add(firstLog with { Message = "later" }, heading) == (2, 1)
            && Equals(items[0], heading) && items[1] is RunLogGroup { PlanItemId: var top } && top == first
            && Headings().Length == 1 && items[2] is LogEntry { Message: "later" },
            "Run 标题在最上；同一 Plan Item 的新日志必须加入当前分组顶部，分组标题不重复。");
        Require(feed.Add(secondLog, heading) == (1, 2) && Headings().Length == 2 && Equals(items[0], heading),
            "同一 TaskName、不同 PlanItemId 必须在同一 Run 标题下产生不同分组。");
        var runLevel = firstLog with { PlanItemId = null, TaskLabel = null, Message = "环境" };
        feed.Add(runLevel, heading);
        Require(feed.EntryCount == 3 && Equals(items[0], heading) && items[1] is LogEntry { Message: "环境" }
            && items[^1] is LogEntry { Message: "later" } && Headings().Length == 2,
            "单次 Run 超过上限时只移除该 Run 最旧的日志，保留标题；没有 PlanItemId 的日志直接挂在 Run 标题下。");
        var next = new RunLogHeader(Guid.NewGuid(), new(RunTriggerKind.Scheduled), DateTimeOffset.Now);
        feed.Open(next);
        feed.Add(runLevel with { RunId = next.RunId, Message = "next" }, next);
        Require(feed.EntryCount == 1 && !items.Contains(heading) && feed.Read() is [{ Heading: var kept, Entries: [{ Message: "next" }] }]
            && kept == next, "超过上限时必须整段淘汰最旧的 Run。");
        feed.Clear();
        Require(items.Count == 0 && feed.EntryCount == 0 && feed.Read().Count == 0, "清空后所有 Run 都必须消失。");
        feed.Add(firstLog with { TaskLabel = "Daily" }, heading);
        feed.Add(firstLog, heading);
        Require(Headings().Length == 1 && items[1] is RunLogGroup { Label: "日常任务" },
            "分组标题在 Run Plan 标签可用后必须更新为该标签。");

        // A late entry goes back under its own Run.
        var wide = new RunLogFeed(capacity: 10);
        var later = new RunLogHeader(Guid.NewGuid(), new(RunTriggerKind.Manual), heading.StartedAt.AddSeconds(1));
        wide.Add(runLevel with { Message = "a1" }, heading);
        wide.Add(runLevel with { RunId = later.RunId, Message = "b1" }, later);
        Require(wide.Add(runLevel with { Message = "a2" }, heading) == (3, 1)
            && wide.Read() is [{ Heading: var newer }, { Heading: var older, Entries: [{ Message: "a2" }, { Message: "a1" }] }]
            && newer == later && older == heading, "迟到的日志必须回到它所属 Run 的段落。");

        // The store files a Run's entries by its binding, which clearing keeps and deleting the configuration drops.
        var activity = new RunActivity(capacity: 10);
        var (owner, other) = (Guid.NewGuid(), Guid.NewGuid());
        activity.Open(owner, heading);
        Require(activity.Add(environment) is null && activity.Add(runLevel with { RunId = Guid.NewGuid() }) is null
            && activity.Add(runLevel)?.ConfigurationId == owner && activity.Read(other).Count == 0,
            "Run 的日志只进入它所属的配置，无归属的 Run 不进任何运行动态。");
        activity.Clear(owner);
        Require(activity.Read(owner).Count == 0 && activity.Add(runLevel)?.ConfigurationId == owner
            && activity.Read(owner) is [{ Heading.RunId: var reopened, Entries.Count: 1 }] && reopened == runId,
            "清空后仍在运行的 Run 的新日志应接着出现在原配置。");
        // A Run that has ended reopens too, under its heading with its result.
        activity.Observe(id => id == runId ? snapshot.LastRun : null);
        activity.Clear(owner);
        Require(activity.Add(runLevel)?.ConfigurationId == owner
            && activity.Read(owner) is [{ Heading: { Status: RunLogStatus.Succeeded } ended, Entries.Count: 1 }] && ended.RunId == runId,
            "清空后到达的条目应在它所属 Run 的标题下重新出现，标题保留结果。");
        var full = new RunActivity(capacity: 2);
        var newest = new RunLogHeader(Guid.NewGuid(), new(RunTriggerKind.Scheduled), DateTimeOffset.Now);
        full.Open(owner, heading);
        full.Add(runLevel);
        full.Open(owner, newest);
        full.Add(runLevel with { RunId = newest.RunId });
        full.Add(runLevel with { RunId = newest.RunId, Message = "next" });
        Require(full.Read(owner) is [{ Heading: var survivor, Entries.Count: 2 }] && Equals(survivor, newest)
            && full.Add(runLevel with { Message = "迟到" }) is null && full.Read(owner) is [{ Entries.Count: 2 }],
            "被容量淘汰的 Run 的迟到日志不应重新插到最上面、挤掉更新的 Run。");
        var skipped = newest with { RunId = Guid.NewGuid(), Status = RunLogStatus.Skipped, SkipReason = "正在运行其他任务" };
        full.FeedFor(owner).Open(skipped);
        Require(full.Read(owner) is [{ Heading: var remainingSkip, Entries.Count: 0 }] && remainingSkip == skipped,
            "没有条目的已跳过标题占一个名额，容量不足时整段淘汰旧 Run。");
        // A Run reopened after a clear goes back below the newer Run, so the capacity takes it first.
        var ordered = new RunActivity(capacity: 3);
        var earlier = new RunLogHeader(Guid.NewGuid(), new(RunTriggerKind.Manual), DateTimeOffset.Now.AddMinutes(-5));
        var current = new RunLogHeader(Guid.NewGuid(), new(RunTriggerKind.Scheduled), DateTimeOffset.Now);
        ordered.Open(owner, earlier);
        ordered.Add(runLevel with { RunId = earlier.RunId });
        ordered.Open(owner, current);
        ordered.Add(runLevel with { RunId = current.RunId });
        ordered.Clear(owner);
        ordered.Add(runLevel with { RunId = current.RunId, Message = "c1" });
        ordered.Add(runLevel with { RunId = earlier.RunId, Message = "迟到" });
        var placed = ordered.Read(owner).Select(run => run.Heading?.RunId).ToArray();
        ordered.Add(runLevel with { RunId = current.RunId, Message = "c2" });
        ordered.Add(runLevel with { RunId = current.RunId, Message = "c3" });
        Require(placed.SequenceEqual([current.RunId, earlier.RunId])
            && ordered.Read(owner) is [{ Heading.RunId: var remaining, Entries.Count: 3 }] && remaining == current.RunId,
            "清空后重新出现的旧 Run 应按开始时间排在较新的 Run 之下，超出上限时先淘汰它而不是正在运行的 Run。");
        // A Run the lifecycle stopped tracking without a result shows what the notices say, not 进行中.
        var unsettled = new RunActivity(capacity: 10);
        var unknown = new RunLogHeader(Guid.NewGuid(), new(RunTriggerKind.Manual), DateTimeOffset.Now);
        var unconfirmed = new RunLogHeader(Guid.NewGuid(), new(RunTriggerKind.Scheduled), DateTimeOffset.Now);
        unsettled.Open(owner, unknown);
        unsettled.Open(owner, unconfirmed);
        unsettled.Conclude(unknown.RunId, RunLogStatus.StartUnknown);
        unsettled.Conclude(unconfirmed.RunId, RunLogStatus.Unconfirmed);
        // The lifecycle no longer reports either Run; a snapshot still showing one running does not undo its result.
        var stillReported = snapshot.LastRun! with { RunId = unconfirmed.RunId, State = RunState.Running };
        unsettled.Observe(id => id == unconfirmed.RunId ? stillReported : null);
        Require(unsettled.Read(owner) is [{ Heading.StatusText: "运行结果未确认" }, { Heading.StatusText: "启动结果未知" }],
            "生命周期以启动结果未知或运行结果未确认结束跟踪时，Run 标题应随之显示，不停在进行中。");
        activity.Forget(owner);
        Require(activity.Read(owner).Count == 0 && activity.Add(runLevel) is null,
            "删除配置后它的运行动态和 Run 归属都应丢弃。");
    }

    private static void VerifyUnsupportedProjectConstraints(string testDirectory, string sourceProjectDirectory)
    {
        var sourceInterface = File.ReadAllText(Path.Combine(sourceProjectDirectory, "interface.json"));
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "unsupported-controller-option",
            "当前 GUI 不支持 $.controller[0].option",
            root => root["controller"]!.AsArray()[0]!.AsObject()["option"] =
                new JsonArray("ServerRange"));
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "unsupported-resource-option",
            "当前 GUI 不支持 $.resource[0].option",
            root => root["resource"]!.AsArray()[0]!.AsObject()["option"] =
                new JsonArray("ServerRange"));
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "unsupported-resource-controller",
            "$.resource[0].controller",
            root => root["resource"]!.AsArray()[0]!.AsObject()["controller"] =
                new JsonArray("Win32"));
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "unsupported-task-controller",
            "$.task[0].controller",
            root => root["task"]!.AsArray()[0]!.AsObject()["controller"] =
                new JsonArray("Win32"));
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "unsupported-option-resource",
            "$.option.ServerRange.resource",
            root => root["option"]!.AsObject()["ServerRange"]!.AsObject()["resource"] =
                new JsonArray("Default"));
    }

    private static void VerifyInvalidProjectInterfaces(string testDirectory, string sourceProjectDirectory)
    {
        var emptyProjectDirectory = Path.Combine(testDirectory, "missing-interface");
        Directory.CreateDirectory(emptyProjectDirectory);
        try {
            _ = ProjectPlanModule.Open(
                emptyProjectDirectory, Path.Combine(emptyProjectDirectory, "configurations.json"));
            throw new InvalidOperationException("PI 未拒绝缺失 interface.json 的项目目录。");
        } catch (FileNotFoundException exception) when (
            exception.Message.Contains("安装目录缺少 interface.json", StringComparison.Ordinal)) {
            // Expected: clear installation-oriented error message.
        }

        var sourceInterface = File.ReadAllText(Path.Combine(sourceProjectDirectory, "interface.json"));
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-class-regex",
            "$.controller[0].win32.class_regex 不是合法正则表达式",
            root => root["controller"]!.AsArray()[0]!.AsObject()["win32"]!
                .AsObject()["class_regex"] = "(");
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-window-regex",
            "$.controller[0].win32.window_regex 不是合法正则表达式",
            root => root["controller"]!.AsArray()[0]!.AsObject()["win32"]!
                .AsObject()["window_regex"] = "[");
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-screencap-method",
            "$.controller[0].win32.screencap 不支持值 UnknownScreencap",
            root => root["controller"]!.AsArray()[0]!.AsObject()["win32"]!
                .AsObject()["screencap"] = "UnknownScreencap");
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-mouse-method",
            "$.controller[0].win32.mouse 不支持值 UnknownMouse",
            root => root["controller"]!.AsArray()[0]!.AsObject()["win32"]!
                .AsObject()["mouse"] = "UnknownMouse");
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-keyboard-method",
            "$.controller[0].win32.keyboard 不支持值 UnknownKeyboard",
            root => root["controller"]!.AsArray()[0]!.AsObject()["win32"]!
                .AsObject()["keyboard"] = "UnknownKeyboard");
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-input-cases",
            "input option $.option.ServerRange 不能声明 cases",
            root => root["option"]!.AsObject()["ServerRange"]!.AsObject()["cases"] =
                new JsonArray(new JsonObject { ["name"] = "Unexpected" }));
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-select-pipeline-override",
            "select option $.option.Mode 不能声明 pipeline_override",
            root => root["option"]!.AsObject()["Mode"]!.AsObject()["pipeline_override"] =
                new JsonObject { ["Unexpected"] = new JsonObject() });
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-default-case",
            "$.option.Mode.default_case",
            root => root["option"]!.AsObject()["Mode"]!.AsObject()["default_case"] =
                "Missing");
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-input-regex",
            "$.option.ServerRange.inputs[0].verify",
            root => root["option"]!.AsObject()["ServerRange"]!.AsObject()["inputs"]!
                .AsArray()[0]!.AsObject()["verify"] = "(");
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "invalid-input-default-type",
            "$.option.ServerRange.inputs[0].default 不是合法 int",
            root => root["option"]!.AsObject()["ServerRange"]!.AsObject()["inputs"]!
                .AsArray()[0]!.AsObject()["pipeline_type"] = "int");
        VerifyRejectedProjectInterface(
            testDirectory, sourceInterface,
            "inactive-option-cycle",
            "option 递归引用形成循环：Mode -> Mode",
            root =>
            {
                var cases = root["option"]!.AsObject()["Mode"]!.AsObject()["cases"]!.AsArray();
                var minimal = cases
                    .Select(item => item!.AsObject())
                    .Single(item => item["name"]!.GetValue<string>() == "Minimal");
                minimal["option"] = new JsonArray("Mode");
            });
    }

    private static void VerifyRejectedProjectInterface(
        string testDirectory, string sourceInterface, string fixtureName,
        string expectedError, Action<JsonObject> mutate)
    {
        var projectDirectory = Path.Combine(testDirectory, fixtureName);
        Directory.CreateDirectory(projectDirectory);
        var root = JsonNode.Parse(sourceInterface)?.AsObject()
                   ?? throw new InvalidOperationException("PI fail-closed fixture 解析失败。");
        mutate(root);
        File.WriteAllText(Path.Combine(projectDirectory, "interface.json"), root.ToJsonString());

        try {
            _ = ProjectPlanModule.Open(projectDirectory, Path.Combine(projectDirectory, "configurations.json"));
            throw new InvalidOperationException($"PI 未拒绝非法定义：{fixtureName}。");
        } catch (InvalidDataException exception)
              when (exception.Message.Contains(expectedError, StringComparison.Ordinal)) {
            // Expected: unsupported or invalid PI semantics fail closed with useful context.
        }
    }

    private static string CreateProjectFixture(string testDirectory)
    {
        var projectDirectory = Path.Combine(testDirectory, "project");
        Directory.CreateDirectory(Path.Combine(projectDirectory, "agent"));
        Directory.CreateDirectory(Path.Combine(projectDirectory, "resource"));
        File.WriteAllText(
            Path.Combine(projectDirectory, "interface.json"),
            """
            {
              "interface_version": 2,
              "name": "SelfTestProject",
              "version": "1.0.0",
              "github": "https://github.com/example/fixture",
              "controller": [{
                "name": "Win32",
                "type": "Win32",
                "option": [],
                "win32": {
                  "class_regex": ".*",
                  "window_regex": "SelfTestWindow",
                  "screencap": "PrintWindow",
                  "mouse": "Seize",
                  "keyboard": "Seize"
                }
              }],
              "resource": [{
                "name": "Default",
                "path": ["./resource"],
                "option": []
              }],
              "agent": {"child_exec": "python", "child_args": ["./agent/main.py"]},
              "global_option": ["ServerRange"],
              "task": [{
                "name": "RealTask",
                "label": "Real task",
                "description": "A long task description retained for multiline display on the Tasks page.",
                "entry": "SelfTestEntry",
                "option": ["Mode"],
                "pipeline_override": {
                  "SelfTestEntry": {"enabled": true},
                  "ScopeOrder": {"task": true}
                }
              }],
              "option": {
                "ServerRange": {
                  "type": "input",
                  "label": "Server range",
                  "description": "A long option description that wraps beside its editor without horizontal scrolling.",
                  "inputs": [
                    {
                      "name": "server_range",
                      "label": "Server",
                      "default": "978-1012",
                      "pipeline_type": "string",
                      "verify": "^(?:\\d+(?:-\\d+)?)(?:,\\d+(?:-\\d+)?)*$",
                      "pattern_msg": "Use ranges such as 978 or 978-1012"
                    },
                    {
                      "name": "retry_count",
                      "label": "Retry count",
                      "default": "3",
                      "pipeline_type": "int"
                    },
                    {
                      "name": "enabled",
                      "label": "Enabled",
                      "default": "true",
                      "pipeline_type": "bool"
                    }
                  ],
                  "pipeline_override": {
                    "ParseServer": {
                      "recognition": {
                        "type": "Custom",
                        "param": {"custom_recognition_param": "{server_range}"}
                      }
                    },
                    "TypedValues": {
                      "retry_count": "{retry_count}",
                      "enabled": "{enabled}",
                      "summary": "{server_range}:{retry_count}:{enabled}"
                    },
                    "ScopeOrder": {"global": true}
                  }
                },
                "Mode": {
                  "type": "select",
                  "description": "Choose how the task should run.",
                  "default_case": "Default",
                  "cases": [
                    {
                      "name": "Default",
                      "label": "Default mode",
                      "option": ["Nested"],
                      "pipeline_override": {
                        "SelfTestEntry": {"mode": "default"},
                        "ScopeOrder": {"task_option": true}
                      }
                    },
                    {
                      "name": "Minimal",
                      "label": "Minimal mode",
                      "pipeline_override": {"SelfTestEntry": {"mode": "minimal"}}
                    }
                  ]
                },
                "Nested": {
                  "type": "switch",
                  "default_case": "On",
                  "cases": [
                    {
                      "name": "On",
                      "pipeline_override": {
                        "SelfTestEntry": {"nested": true},
                        "ScopeOrder": {"nested": true}
                      }
                    },
                    {
                      "name": "Off",
                      "pipeline_override": {
                        "SelfTestEntry": {"nested": false},
                        "ScopeOrder": {"nested": false}
                      }
                    }
                  ]
                }
              }
            }
            """);
        return Path.GetFullPath(projectDirectory);
    }
}
