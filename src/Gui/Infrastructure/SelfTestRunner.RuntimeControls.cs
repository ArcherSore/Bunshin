using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Gui.ChildSession;
using Gui.Runtime;
using ProjectModel;
using Protocol;
using Gui.Views;
using Gui.Worker;
using WpfButton = System.Windows.Controls.Button;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    // WPF snaps layout to device pixels, so a value can land up to one DIP away at any scale of 100% or more.
    private const double PixelTolerance = 1;
    // Only bounds how long a real failure takes to report; a slow machine must never hit it.
    private const int WaitLimitMilliseconds = 30000;
    private const uint ScenarioSessionId = 7;
    private static readonly Guid ScenarioWorkerId = new("7a0c0e3e-5d1f-4b8e-9a51-000000000007");
    private static readonly string[] RuntimeHeaderControls = [
        "RetryEnvironmentButton",
        "RecoverEnvironmentButton", "RuntimeHeaderProgressRing"
    ];

    // The window shows what a RuntimeControlState says, independent of how the state was derived.
    private static void VerifyRuntimeControlMapping(AppLogger logger, string testDirectory)
    {
        WithRuntimeControlWindow(logger, Path.Combine(testDirectory, "runtime-mapping"), window => {
            var idleDesktop = new DesktopToggle(DesktopAction.Show, false, DesktopStatus.NotRunning);
            foreach (var (action, control, enabled, progress) in new (RuntimeAction, string, bool, string?)[] {
                (new RuntimeAction.Prepare(true), "StartSessionMenuItem", true, null),
                (new RuntimeAction.Prepare(false), "StartSessionMenuItem", false, null),
                (new RuntimeAction.Retry(RetryTarget.Prepare, true), "RetryEnvironmentButton", true, null),
                (new RuntimeAction.Retry(RetryTarget.Start, true), "StartPlanButton", true, null),
                (new RuntimeAction.Retry(RetryTarget.Start, false), "StartPlanButton", false, null),
                (new RuntimeAction.Start(true), "StartPlanButton", true, null),
                (new RuntimeAction.Start(false), "StartPlanButton", false, null),
                (new RuntimeAction.Stop(true), "StopPlanButton", true, null),
                (new RuntimeAction.Stop(false), "StopPlanButton", false, null),
                (new RuntimeAction.Recover(true, RecoveryReason.WorkerLost), "RecoverEnvironmentButton", true, null),
                (new RuntimeAction.Recover(false, RecoveryReason.WorkerLost), "RecoverEnvironmentButton", false, null),
                (new RuntimeAction.InProgress(ProgressKind.PreparingEnvironment), "RuntimeHeaderProgressRing", true,
                    "正在准备运行环境"),
                (new RuntimeAction.InProgress(ProgressKind.StartingRun), "RuntimeHeaderProgressRing", true,
                    "正在开始任务"),
                (new RuntimeAction.InProgress(ProgressKind.StoppingRun), "RuntimeHeaderProgressRing", true,
                    "正在停止任务"),
                (new RuntimeAction.InProgress(ProgressKind.EndingEnvironment), "RuntimeHeaderProgressRing", true,
                    "正在结束桌面分身")
            }) {
                window.ApplyRuntimeControls(new RuntimeControlState(action, true, null, idleDesktop, true));
                var element = Named<FrameworkElement>(window, control);
                Require(HeaderShows(window, control, enabled)
                    && (progress is null || element.ToolTip is null && AutomationProperties.GetName(element) == progress),
                    $"{action} 的可用性或进度说明不符。");
            }

            // A blocked action says why, on hover and to screen readers; an enabled one needs no explanation.
            var reasons = new List<string>();
            foreach (var (action, control, explained) in new (RuntimeAction, string, bool)[] {
                (new RuntimeAction.Start(true), "StartPlanButton", false),
                (new RuntimeAction.Start(false, StartBlocker.CommandsUnavailable), "StartPlanButton", true),
                (new RuntimeAction.Start(false, StartBlocker.ProjectNotLoaded), "StartPlanButton", true),
                (new RuntimeAction.Start(false, StartBlocker.NoTasks), "StartPlanButton", true),
                (new RuntimeAction.Start(false, StartBlocker.ConfigurationInvalid), "StartPlanButton", true),
                (new RuntimeAction.Start(false, StartBlocker.RuntimeNotReady), "StartPlanButton", true),
                (new RuntimeAction.Retry(RetryTarget.Start, true), "StartPlanButton", false),
                (new RuntimeAction.Retry(RetryTarget.Start, false, StartBlocker.NoTasks), "StartPlanButton", true)
            }) {
                window.ApplyRuntimeControls(new RuntimeControlState(action, true, null, idleDesktop, true));
                var button = Named<FrameworkElement>(window, control);
                Require(button.ToolTip is string == explained && ToolTipService.GetShowOnDisabled(button)
                    && AutomationProperties.GetHelpText(button) == (button.ToolTip as string ?? ""),
                    $"{action} 的说明不符。");
                if (action is RuntimeAction.Start && explained) {
                    reasons.Add((string)button.ToolTip!);
                }
            }
            var other = new RunningConfiguration(Guid.NewGuid(), "另一份配置");
            window.ApplyRuntimeControls(new(new RuntimeAction.Stop(true), false, LockReason.RunActive, idleDesktop,
                true, Running: other, PlanAction: new RuntimeAction.Start(false, StartBlocker.RunningElsewhere)));
            var blocked = Named<FrameworkElement>(window, "StartPlanButton");
            Require(blocked.ToolTip as string == "正在运行「另一份配置」" && ToolTipService.GetShowOnDisabled(blocked)
                && AutomationProperties.GetHelpText(blocked) == (string)blocked.ToolTip!, "被运行中配置挡住时应说出它的名称。");
            reasons.Add((string)blocked.ToolTip!);
            Require(reasons.Distinct().Count() == reasons.Count, "不同的阻止原因应有不同的说明。");

            // After a failed Run the panel only repeats what blocks the next one; Run itself is the way to retry, so
            // the schedule header reads as it does for any ready Runtime Environment.
            (string, System.Windows.Media.Brush) ScheduleHeader() => (
                AutomationProperties.GetName(Named<WpfButton>(window, "ScheduleStatusLink")),
                Named<System.Windows.Shapes.Ellipse>(window, "ScheduleStatusDot").Fill);
            foreach (var blocker in new StartBlocker?[] { null, StartBlocker.NoTasks }) {
                window.ApplyRuntimeControls(new RuntimeControlState(
                    new RuntimeAction.Start(blocker is null, blocker), true, null, idleDesktop, true));
                var readyHeader = ScheduleHeader();
                window.ApplyRuntimeControls(new RuntimeControlState(
                    new RuntimeAction.Retry(RetryTarget.Start, blocker is null, blocker), true, null, idleDesktop,
                    true));
                var detail = Named<TextBlock>(window, "RuntimeStatusDetail");
                var reason = Named<FrameworkElement>(window, "StartPlanButton").ToolTip as string;
                Require(ShownHeaderControls(window).Length == 0 && detail.IsVisible == blocker is not null
                    && (blocker is null || detail.Text == reason), $"运行失败后的面板说明不符：{detail.Text}");
                Require(ScheduleHeader() == readyHeader, $"运行失败后的定时页眉应与就绪时一致：{ScheduleHeader().Item1}");
            }
            window.ApplyRuntimeControls(new RuntimeControlState(
                new RuntimeAction.Retry(RetryTarget.Prepare, true), true, null, idleDesktop, true));
            var failedHeader = ScheduleHeader();
            window.ApplyRuntimeControls(new RuntimeControlState(
                new RuntimeAction.Start(true), true, null, idleDesktop, true));
            Require(failedHeader != ScheduleHeader(), $"运行环境准备失败时定时页眉不应显示就绪：{failedHeader.Item1}");

            // Recovery always says why it is needed.
            foreach (var reason in Enum.GetValues<RecoveryReason>()) {
                foreach (var enabled in new[] { true, false }) {
                    window.ApplyRuntimeControls(new RuntimeControlState(
                        new RuntimeAction.Recover(enabled, reason), true, null, idleDesktop, true));
                    var button = Named<FrameworkElement>(window, "RecoverEnvironmentButton");
                    Require(button.ToolTip is string && ToolTipService.GetShowOnDisabled(button), $"{reason} 的恢复说明不符。");
                }
            }

            var state = new RuntimeControlState(new RuntimeAction.Prepare(true), true, null, idleDesktop, true);
            foreach (var (editable, lockReason) in new (bool, LockReason?)[] {
                (false, LockReason.RunActive), (false, LockReason.RuntimeBusy), (false, null), (true, null)
            }) {
                window.ApplyRuntimeControls(
                    state with { ConfigurationEditable = editable, ConfigurationLock = lockReason });
                Require(window.Sidebar.NewConfigurationItem.IsEnabled == editable
                    && Named<UIElement>(window, "ConfigurationLockBadge").IsVisible == lockReason is not null,
                    $"配置可编辑={editable}、锁定原因={lockReason} 的显示不符。");
            }
            // A Run locks only its own configuration: the others stay editable and show no lock.
            var active = ProjectOf(window).ActiveConfigurationId;
            foreach (var (runningId, locked) in new[] { (active, true), (Guid.NewGuid(), false) }) {
                window.ApplyRuntimeControls(state with {
                    Action = new RuntimeAction.Stop(true), ConfigurationEditable = false,
                    ConfigurationLock = LockReason.RunActive,
                    Running = new(runningId, "运行中的配置")
                });
                Require(window.Sidebar.NewConfigurationItem.IsEnabled && ConfigurationEditable(window) != locked
                    && Named<UIElement>(window, "ConfigurationLockBadge").IsVisible == locked,
                    $"运行中配置{(locked ? "是" : "不是")}激活配置时，锁定显示不符。");
            }

            VerifyUnconfirmedConfigurationMapping(window);

            // The header toggle always shows, even while it cannot be clicked, and names what a click does.
            foreach (var desktop in new DesktopToggle[] {
                new(DesktopAction.Show, false, DesktopStatus.NotRunning),
                new(DesktopAction.Hide, false, DesktopStatus.Connecting),
                new(DesktopAction.Show, true, DesktopStatus.Background),
                new(DesktopAction.Hide, true, DesktopStatus.Viewing),
                new(DesktopAction.Hide, true, DesktopStatus.Interactive),
                new(DesktopAction.Show, false, DesktopStatus.Disconnected)
            }) {
                window.ApplyRuntimeControls(state with { Desktop = desktop });
                PumpOnboarding();
                var button = Named<WpfButton>(window, "DesktopViewButton");
                Require(button.IsEnabled == desktop.Enabled && button.ToolTip is not null && button.IsVisible
                    && Named<TextBlock>(window, "DesktopViewText").Text
                        == (desktop.Action == DesktopAction.Hide ? "隐藏窗口" : "显示窗口"),
                    $"{desktop} 的分身按钮显示不符。");
            }
        });
    }

    private static void VerifyUnconfirmedConfigurationMapping(MainWindow window)
    {
        // Exercise the conclusion independently of the exit or successor evidence that normally accompanies it.
        var viewedId = ProjectOf(window).ActiveConfigurationId;
        var worker = ScenarioWorker("profile");
        var sample = ResultRun(RunState.Running, ("巡逻", PlanItemState.Running, null));
        var key = new RunKey(worker.WorkerInstanceId, sample.RunId);
        var connection = new WorkerConnectionId(worker.WorkerInstanceId, 1);
        var snapshot = new WorkerObservationBatch(connection, WorkerEvidenceKind.Snapshot,
            Current: new(WorkerObservation.Connected, true, worker, ""), ObservedSnapshot: worker);
        var connected = RunLifecycleReducer.Reduce(new(), new LifecycleEvent.Observed(snapshot)).State;
        foreach (var conclusion in new[] { StartConclusion.StartUnknown, StartConclusion.EndUnconfirmed }) {
            foreach (var configurationId in new[] { viewedId, Guid.NewGuid() }) {
                var intent = new RunIntent(Guid.NewGuid(), RunSource.Manual, "开始任务",
                    new(configurationId, 1, 1), "甲");
                var submission = new Submission(Guid.NewGuid(), intent.Id, key, sample.PlanDigest);
                var registered = RunLifecycleReducer.Reduce(connected, new LifecycleEvent.SubmissionStarted(
                    intent, key, submission, new(key.RunId, sample.Plan, sample.PlanDigest))).State;
                var settled = registered with { Runs = registered.Runs.SetItem(key,
                    registered.Runs[key] with { Conclusion = conclusion }) };
                var recovery = RunLifecycleReducer.Reduce(settled, new LifecycleEvent.Observed(
                    new(connection, WorkerEvidenceKind.Disconnected))).State;
                var inputs = new RuntimeControlInputs(ScenarioSession(ChildSessionState.Connected), recovery.Current,
                    new(true, 1, true, "profile"), PendingOperation.None, false, false, false, false,
                    new RunOrchestration(recovery).RunningConfiguration, viewedId);
                window.ApplyRuntimeControls(RuntimeControls.Derive(inputs));
                Require(ConfigurationEditable(window) == (configurationId != viewedId)
                    && window.Sidebar.NewConfigurationItem.IsEnabled && HeaderShows(window, "RecoverEnvironmentButton", true),
                    $"{conclusion} 无退出或后继证据时只应锁住甲，并保留环境恢复操作。");
                if (configurationId != viewedId) {
                    var button = Named<FrameworkElement>(window, "StartPlanButton");
                    Require(button.IsVisible && !button.IsEnabled && button.ToolTip as string == "正在运行「甲」",
                        "查看其他配置时应说明甲占用运行环境。");
                }
                var exited = RunLifecycleReducer.Reduce(recovery, new LifecycleEvent.Observed(
                    new(connection, WorkerEvidenceKind.ProcessExited))).State;
                window.ApplyRuntimeControls(RuntimeControls.Derive(inputs with {
                    Worker = exited.Current, Running = new RunOrchestration(exited).RunningConfiguration }));
                Require(ConfigurationEditable(window), "原 Worker 确认退出后应释放配置。");
            }
        }
    }

    private static void VerifyRuntimeControlScenarios()
    {
        var scenarios = RuntimeControlScenarios();
        var failures = new List<string>();
        foreach (var (name, inputs, expected) in scenarios) {
            var actual = RuntimeControls.Derive(inputs);
            if (actual != expected) {
                failures.Add($"{name}{Environment.NewLine}  expected {expected}{Environment.NewLine}"
                    + $"  actual   {actual}");
            }
            // While execution may not have ended, nothing may start, retry or prepare another Worker.
            var observed = inputs.Worker;
            var executionUnconfirmed = inputs.EndUnconfirmed
                || observed.Observation is WorkerObservation.IpcDisconnected or WorkerObservation.WorkerRecoveryConflict
                || observed.Observation is not (WorkerObservation.ChildSessionEnded or WorkerObservation.WorkerExited)
                && observed.WorkerSnapshot?.WorkerState == WorkerState.Faulted;
            if (executionUnconfirmed
                && actual.Action is RuntimeAction.Retry or RuntimeAction.Start or RuntimeAction.Prepare) {
                failures.Add($"{name}{Environment.NewLine}  执行终止未确认时不应提供 {actual.Action}");
            }
        }
        if (failures.Count != 0) {
            throw new InvalidOperationException(
                $"运行控制场景不符：{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
        }
    }

    // Each row states the controls a user sees for one situation; expected values come from the rules in #12.
    private static (string Name, RuntimeControlInputs Inputs, RuntimeControlState Expected)[]
        RuntimeControlScenarios()
    {
        const string digest = "scenario-digest";
        var ready = new ProjectReadiness(true, 1, true, digest);
        var idle = ScenarioWorker(digest);
        var running = ScenarioWorker(digest, active: RunState.Running);
        var start = new RuntimeControlInputs(ScenarioSession(ChildSessionState.Connected),
            Observed(WorkerObservation.Connected, idle), ready, PendingOperation.None, false, false, false, false);
        var stopped = start with {
            Session = ScenarioSession(ChildSessionState.NotRunning), Worker = WorkerCoordinatorSnapshot.Empty
        };
        // The toggle reports the Child Session; a connected one reads as connecting while preparation runs.
        var notRunning = new DesktopToggle(DesktopAction.Show, false, DesktopStatus.NotRunning);
        var connecting = new DesktopToggle(DesktopAction.Show, false, DesktopStatus.Connecting);
        var background = new DesktopToggle(DesktopAction.Show, true, DesktopStatus.Background);
        var waiting = background with { Enabled = false };
        var viewing = new DesktopToggle(DesktopAction.Hide, true, DesktopStatus.Viewing);
        var preparing = new RuntimeAction.InProgress(ProgressKind.PreparingEnvironment);
        var starting = new RuntimeAction.InProgress(ProgressKind.StartingRun);
        var stopping = new RuntimeAction.InProgress(ProgressKind.StoppingRun);
        var ending = new RuntimeAction.InProgress(ProgressKind.EndingEnvironment);
        var retryPrepare = new RuntimeAction.Retry(RetryTarget.Prepare, true);
        const LockReason runActive = LockReason.RunActive;
        const LockReason runtimeBusy = LockReason.RuntimeBusy;
        // The panel follows the Active Configuration; only the Running Configuration's own panel offers Stop.
        var a = new RunningConfiguration(Guid.NewGuid(), "甲");
        var nextTarget = Guid.NewGuid();
        var viewingA = start with { Worker = Observed(WorkerObservation.Connected, running), Running = a, ActiveConfigurationId = a.Id };
        return [
            ("无分身冷启动", stopped,
                new(new RuntimeAction.Prepare(true), true, null, notRunning, true)),
            ("恢复已有分身", stopped with {
                Session = ScenarioSession(ChildSessionState.Existing),
                PendingOperation = PendingOperation.RestoringSession
            }, new(preparing, true, null, connecting, false)),
            ("正在显示子桌面", start with { PendingOperation = PendingOperation.ShowingDesktop },
                new(BlockedStart(StartBlocker.CommandsUnavailable), false, runtimeBusy, waiting, false)),
            ("正在创建分身", stopped with {
                Session = ScenarioSession(ChildSessionState.Connecting),
                PendingOperation = PendingOperation.PreparingEnvironment
            }, new(preparing, true, null, connecting, false)),
            ("分身已连接，正在启动 Worker", start with {
                Worker = Observed(WorkerObservation.WorkerStarting, null),
                PendingOperation = PendingOperation.PreparingEnvironment
            }, new(preparing, true, null, connecting, false)),
            ("Worker 已连接但仍在启动", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, WorkerState.Starting))
            }, new(preparing, true, null, connecting with { Enabled = true }, true)),
            ("就绪，子桌面隐藏", start,
                new(new RuntimeAction.Start(true), true, null, background, true)),
            ("就绪，子桌面可见", start with { Session = start.Session with { PreviewVisible = true } },
                new(new RuntimeAction.Start(true), true, null, viewing, true)),
            ("准备并开始，看其他配置", stopped with {
                PendingOperation = PendingOperation.PreparingEnvironment, Running = a, ActiveConfigurationId = Guid.NewGuid()
            }, new(preparing, false, runActive, notRunning, false, Running: a,
                PlanAction: BlockedStart(StartBlocker.RunningElsewhere))),
            ("准备中，登录用的子桌面可见", start with {
                Session = start.Session with { PreviewVisible = true },
                PendingOperation = PendingOperation.PreparingEnvironment
            }, new(preparing, true, null, connecting with { Action = DesktopAction.Hide }, false)),
            ("大窗已允许操作", start with {
                Session = start.Session with { PreviewVisible = true, InputUnlocked = true }
            }, new(new RuntimeAction.Start(true), true, null, viewing with { Status = DesktopStatus.Interactive },
                true)),
            ("准备失败，Worker 已就绪", start with { EnvironmentPreparationFailed = true },
                new(retryPrepare, true, null, background, true)),
            ("准备失败，分身故障", stopped with {
                Session = ScenarioSession(ChildSessionState.Faulted), EnvironmentPreparationFailed = true
            }, new(retryPrepare, true, null, notRunning with { Status = DesktopStatus.Disconnected }, true)),
            ("配置无效", start with { Project = ready with { ConfigurationValid = false } },
                new(BlockedStart(StartBlocker.ConfigurationInvalid), true, null, background, true)),
            ("执行计划为空", start with { Project = ready with { SelectedTaskCount = 0 } },
                new(BlockedStart(StartBlocker.NoTasks), true, null, background, true)),
            ("项目未加载", stopped with { Project = ProjectReadiness.NotLoaded },
                new(new RuntimeAction.Prepare(false), false, null, notRunning, true)),
            ("Runtime Profile 不一致", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker("other-digest"))
            }, new(new RuntimeAction.Prepare(true), true, null, background, true)),
            ("正在开始任务", start with { PendingOperation = PendingOperation.StartingRun },
                new(starting, false, runActive, waiting, false)),
            ("Run 启动中", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, active: RunState.Starting))
            }, new(starting, false, runActive, background, true)),
            ("运行中", start with { Worker = Observed(WorkerObservation.Connected, running) },
                new(new RuntimeAction.Stop(true), false, runActive, background, true)),
            ("运行中，看运行中配置", viewingA,
                new(new RuntimeAction.Stop(true), false, runActive, background, true, Running: a)),
            ("运行中，看其他配置", viewingA with { ActiveConfigurationId = Guid.NewGuid() },
                new(new RuntimeAction.Stop(true), false, runActive, background, true, Running: a,
                    PlanAction: BlockedStart(StartBlocker.RunningElsewhere))),
            ("正在停止任务", start with {
                Worker = Observed(WorkerObservation.Connected, running), PendingOperation = PendingOperation.StoppingRun
            }, new(stopping, false, runActive, waiting, false)),
            ("Run 停止中", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, active: RunState.Stopping))
            }, new(stopping, false, runActive, background, true)),
            ("运行中 IPC 暂时断线", start with { Worker = Observed(WorkerObservation.IpcDisconnected, running) },
                new(Recover(RecoveryReason.WorkerLost), true, null, background, true)),
            // The recovery command stays available whichever configuration is on screen.
            ("运行中 IPC 暂时断线，看其他配置", viewingA with {
                Worker = Observed(WorkerObservation.IpcDisconnected, running), ActiveConfigurationId = Guid.NewGuid()
            }, new(Recover(RecoveryReason.WorkerLost), false, runActive, background, true, Running: a,
                PlanAction: BlockedStart(StartBlocker.RunningElsewhere))),
            ("空闲时 IPC 断线", start with { Worker = Observed(WorkerObservation.IpcDisconnected, idle) },
                new(Recover(RecoveryReason.WorkerLost), true, null, background, true)),
            ("快照断档等待刷新", start with {
                Worker = new WorkerCoordinatorSnapshot(WorkerObservation.Connected, false, idle, "scenario")
            }, new(new RuntimeAction.Prepare(true), false, runtimeBusy, background, true)),
            ("Worker 已退出", start with { Worker = Observed(WorkerObservation.WorkerExited, idle) },
                new(retryPrepare, true, null, background, true)),
            ("Worker 已退出，最后快照仍在运行", start with { Worker = Observed(WorkerObservation.WorkerExited, running) },
                new(retryPrepare, true, null, background, true)),
            ("Worker 恢复冲突", stopped with { Worker = Observed(WorkerObservation.WorkerRecoveryConflict, null) },
                new(Recover(RecoveryReason.WorkerLost), true, null, notRunning, true)),
            ("重启后恢复分身，Worker 恢复冲突", stopped with {
                Session = ScenarioSession(ChildSessionState.Existing),
                PendingOperation = PendingOperation.RestoringSession,
                Worker = Observed(WorkerObservation.WorkerRecoveryConflict, null)
            }, new(preparing, true, null, connecting, false)),
            ("上次结束未确认，分身已不存在", stopped with { EndUnconfirmed = true },
                new(Recover(RecoveryReason.EndUnconfirmed), true, null, notRunning, true)),
            ("结束未确认，Run 尚未结算", viewingA with { EndUnconfirmed = true },
                new(Recover(RecoveryReason.EndUnconfirmed), false, runActive, background, true, Running: a)),
            ("Worker 故障且停止未确认", viewingA with {
                Worker = Observed(WorkerObservation.Connected,
                    ScenarioWorker(digest, WorkerState.Faulted, active: RunState.Stopping))
            }, new(Recover(RecoveryReason.StopUnconfirmed), false, runActive, background, true, Running: a)),
            ("Worker 故障且 Run 仍在运行", start with {
                Worker = Observed(WorkerObservation.Connected,
                    ScenarioWorker(digest, WorkerState.Faulted, active: RunState.Running))
            }, new(Recover(RecoveryReason.StopUnconfirmed), true, null, background, true)),
            ("停止未确认后 IPC 断线", viewingA with {
                Worker = Observed(WorkerObservation.IpcDisconnected,
                    ScenarioWorker(digest, WorkerState.Faulted, active: RunState.Stopping))
            }, new(Recover(RecoveryReason.WorkerLost), false, runActive, background, true, Running: a)),
            ("清理失败后 Worker 故障", start with {
                Worker = Observed(WorkerObservation.Connected,
                    ScenarioWorker(digest, WorkerState.Faulted, last: RunState.Failed))
            }, new(Recover(RecoveryReason.RuntimeFaulted), true, null, background, true)),
            ("Worker 故障，提交的 Run 尚无结果", start with {
                Running = a, ActiveConfigurationId = a.Id,
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, WorkerState.Faulted))
            }, new(Recover(RecoveryReason.RuntimeFaulted), false, runActive, background, true, Running: a)),
            ("Worker 故障时退出中", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, WorkerState.Faulted)),
                Exiting = true
            }, new(new RuntimeAction.Recover(false, RecoveryReason.RuntimeFaulted), false, runtimeBusy, waiting,
                false, Exiting: true)),
            ("Worker 故障时正在显示子桌面", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, WorkerState.Faulted)),
                PendingOperation = PendingOperation.ShowingDesktop
            }, new(new RuntimeAction.Recover(false, RecoveryReason.RuntimeFaulted), true, null, waiting,
                false)),
            ("分身已结束，最后快照仍在运行", stopped with {
                Worker = Observed(WorkerObservation.ChildSessionEnded, running)
            }, new(new RuntimeAction.Prepare(true), true, null, notRunning, true)),
            ("分身已结束，最后快照仍在停止", stopped with {
                Worker = Observed(WorkerObservation.ChildSessionEnded,
                    ScenarioWorker(digest, active: RunState.Stopping))
            }, new(new RuntimeAction.Prepare(true), true, null, notRunning, true)),
            ("上次 Run 失败", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, last: RunState.Failed))
            }, new(new RuntimeAction.Retry(RetryTarget.Start, true), true, null, background, true)),
            ("上次 Run 失败且配置无效", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, last: RunState.Failed)),
                Project = ready with { ConfigurationValid = false }
            }, new(BlockedRetry(StartBlocker.ConfigurationInvalid), true, null, background, true)),
            ("上次 Run 失败且执行计划为空", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, last: RunState.Failed)),
                Project = ready with { SelectedTaskCount = 0 }
            }, new(BlockedRetry(StartBlocker.NoTasks), true, null, background, true)),
            ("上次 Run 失败且 Runtime Profile 不一致", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker("other-digest", last: RunState.Failed))
            }, new(retryPrepare, true, null, background, true)),
            ("上次 Run 失败且快照断档等待刷新", start with {
                Worker = new WorkerCoordinatorSnapshot(WorkerObservation.Connected, false,
                    ScenarioWorker(digest, last: RunState.Failed), "scenario")
            }, new(BlockedRetry(StartBlocker.RuntimeNotReady), false, runtimeBusy, background, true)),
            ("上次 Run 成功", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, last: RunState.Succeeded))
            }, new(new RuntimeAction.Start(true), true, null, background, true)),
            ("Worker 故障", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, WorkerState.Faulted))
            }, new(Recover(RecoveryReason.RuntimeFaulted), true, null, background, true)),
            ("Worker 依赖未就绪", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, WorkerState.NotReady))
            }, new(new RuntimeAction.Prepare(true), true, null, background, true)),
            ("退出中", start with { Exiting = true },
                new(BlockedStart(StartBlocker.CommandsUnavailable), false, runtimeBusy, waiting, false, Exiting: true)),
            ("退出中且运行中", start with { Worker = Observed(WorkerObservation.Connected, running), Exiting = true },
                new(new RuntimeAction.Stop(false), false, runActive, waiting, false, Exiting: true)),
            // Exiting locks every configuration, yet the other configuration's panel still waits for the Run.
            ("退出中且运行中，看其他配置", viewingA with { ActiveConfigurationId = Guid.NewGuid(), Exiting = true },
                new(new RuntimeAction.Stop(false), false, runActive, waiting, false, Running: a,
                    PlanAction: BlockedStart(StartBlocker.RunningElsewhere), Exiting: true)),
            ("正在结束分身", start with { Session = ScenarioSession(ChildSessionState.Disconnecting) },
                new(new RuntimeAction.Prepare(false), true, null,
                    waiting with { Status = DesktopStatus.Ending }, false)),
            ("正在结束运行环境", start with { Ending = true },
                new(ending, true, null, waiting, false)),
            ("运行中正在结束运行环境", viewingA with { Ending = true },
                new(ending, false, runActive, waiting, false, Running: a)),
            ("换场结束旧分身，看新目标", viewingA with {
                Ending = true, ActiveConfigurationId = nextTarget, ChangeOverTargetId = nextTarget
            }, new(ending, false, runActive, waiting, false, Running: a,
                PlanAction: BlockedStart(StartBlocker.RunningElsewhere), ChangeOverTargetId: nextTarget)),
            ("退出中结束分身，看其他配置", viewingA with { Ending = true, Exiting = true, ActiveConfigurationId = nextTarget },
                new(ending, false, runActive, waiting, false, Running: a, Exiting: true)),
            ("退出中正在结束运行环境", start with { Ending = true, Exiting = true },
                new(ending, false, runtimeBusy, waiting, false, Exiting: true)),
            ("项目未加载但仍在运行", start with {
                Worker = Observed(WorkerObservation.Connected, running), Project = ProjectReadiness.NotLoaded
            }, new(new RuntimeAction.Stop(true), false, null, background, true)),
            ("执行计划为空但仍在运行", start with {
                Worker = Observed(WorkerObservation.Connected, running), Project = ready with { SelectedTaskCount = 0 }
            }, new(new RuntimeAction.Stop(true), false, runActive, background, true)),
            ("Worker 属于其他 Child Session", start with {
                Worker = Observed(WorkerObservation.Connected, ScenarioWorker(digest, childSessionId: 8))
            }, new(new RuntimeAction.Start(true), true, null, background, true))
        ];

        static WorkerCoordinatorSnapshot Observed(WorkerObservation observation, WorkerSnapshot? snapshot) =>
            new(observation, observation == WorkerObservation.Connected, snapshot, "scenario");

        static RuntimeAction.Start BlockedStart(StartBlocker blocker) => new(false, blocker);

        static RuntimeAction.Retry BlockedRetry(StartBlocker blocker) => new(RetryTarget.Start, false, blocker);

        static RuntimeAction.Recover Recover(RecoveryReason reason) => new(true, reason);
    }

    private static ChildSessionSnapshot ScenarioSession(ChildSessionState state) => new(state,
        state == ChildSessionState.NotRunning ? null : ScenarioSessionId,
        state == ChildSessionState.Connected ? 1 : 0, "scenario");

    private static WorkerSnapshot ScenarioWorker(string digest, WorkerState state = WorkerState.Ready,
        RunState? active = null, RunState? last = null, uint childSessionId = ScenarioSessionId)
    {
        var empty = ProtocolJson.ToElement(new { });
        var itemId = new Guid("7a0c0e3e-5d1f-4b8e-9a51-0000000000a1");
        var plan = new RunPlan(ProtocolConstants.PlanVersion, DateTime.UnixEpoch,
            new ProjectProvenance("scenario", "1", 2, "scenario"), digest, empty,
            [new RunPlanItem(itemId, "Task", "Task", "Task", empty, empty)]);
        var activeItem = active == RunState.Starting ? PlanItemState.Starting : PlanItemState.Running;
        var lastItem = last switch {
            RunState.Succeeded => PlanItemState.Succeeded,
            RunState.Failed => PlanItemState.Failed,
            _ => PlanItemState.Cancelled
        };
        var available = new DependencyCheck(true, "scenario", null);
        return new WorkerSnapshot(ProtocolConstants.SnapshotVersion, DateTime.UnixEpoch, 1, ScenarioWorkerId,
            Environment.ProcessId, childSessionId, "scenario", ProtocolConstants.ProtocolVersion, digest,
            plan.Project, state, null, new DependencyStatus(DateTime.UnixEpoch, "scenario", "scenario",
                available, available, available),
            active ?? RunState.Idle, Run(active, activeItem), Run(last, lastItem), 0, 0);

        RunSnapshot? Run(RunState? runState, PlanItemState itemState) => runState is not { } value ? null
            : new RunSnapshot(Guid.NewGuid(), "scenario", value, DateTime.UnixEpoch, DateTime.UnixEpoch,
                null, null, itemId, 0, plan, [new PlanItemSnapshot(itemId, "Task", "Task", "Task", empty, empty,
                    itemState, DateTime.UnixEpoch, null, null, null, null)], null, null);
    }

    // Opens a real MainWindow off screen and lets its normal startup run; tests reach it only through its interface.
    private static void WithRuntimeControlWindow(AppLogger logger, string directory, Action<MainWindow> verify,
        ChildSessionManager? session = null, WorkerCoordinator? coordinator = null,
        Func<Func<Task>, Task>? runOperation = null, bool loadProject = true, RuntimeEnvironment? environment = null,
        Func<Task>? endEnvironment = null,
        Func<ProjectPlanModule, Func<MaaFrameworkOptions>, bool, Task>? prepareEnvironment = null,
        TimeProvider? scheduleClock = null, LaunchCommand? launchCommand = null,
        System.Windows.Threading.DispatcherTimer? scheduleTimer = null, Action? quitAfterRun = null,
        Func<IReadOnlyList<WorkerProcessEntry>>? captureProcesses = null, RunPresentation? presentation = null)
    {
        var projectDirectory = CreateProjectFixture(directory);
        if (!loadProject) {
            File.Delete(Path.Combine(projectDirectory, "interface.json"));
        }
        var configDirectory = Path.Combine(projectDirectory, "config");
        Directory.CreateDirectory(configDirectory);
        File.WriteAllText(Path.Combine(configDirectory, "update-check.txt"), "false");
        File.WriteAllText(Path.Combine(configDirectory, "onboarding.txt"), "1");
        using var ownedSession = session is null ? new SimulatedWts().CreateManager(logger) : null;
        var ownedCoordinator = coordinator is null
            ? new WorkerCoordinator(logger, Path.Combine(directory, "state"), "unused.exe",
                $"Gui.RuntimeControls.SelfTest.{Guid.NewGuid():N}", usePipeAcl: false, captureProcesses: captureProcesses)
            : null;
        var windowSession = session ?? ownedSession!;
        var windowCoordinator = coordinator ?? ownedCoordinator!;
        var window = new MainWindow(logger, windowSession, windowCoordinator,
            environment ?? WindowEnvironment(logger, windowSession, windowCoordinator, runOperation),
            () => Task.CompletedTask, endEnvironment ?? (() => Task.CompletedTask), _ => Task.CompletedTask,
            projectDirectory, checkForUpdate: OfflineUpdateCheck, prepareEnvironment: prepareEnvironment,
            autostart: InertAutostart(),
            scheduleClock: scheduleClock, launchCommand: launchCommand, scheduleTimer: scheduleTimer,
            quitAfterRun: quitAfterRun, presentation: presentation);
        var application = System.Windows.Application.Current;
        var shutdown = application.ShutdownMode;
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try {
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -32000;
            window.Top = -32000;
            if (launchCommand?.AutoStart == true) {
                window.StartInTray();
            } else {
                window.Show();
            }
            PumpOnboarding();
            verify(window);
        } finally {
            window.AllowClose();
            window.Close();
            PumpOnboarding();
            application.ShutdownMode = shutdown;
            if (ownedCoordinator is not null) {
                Task.Run(async () => await ownedCoordinator.DisposeAsync()).GetAwaiter().GetResult();
            }
        }
    }

    private static string[] ShownHeaderControls(MainWindow window) =>
        RuntimeHeaderControls.Where(name => Named<UIElement>(window, name).IsVisible).ToArray();

    private static T Named<T>(FrameworkElement owner, string name) where T : class =>
        (owner.FindName(name) ?? (owner is MainWindow window
            ? (window.FindName("Sidebar") as FrameworkElement)?.FindName(name) ?? window.TaskPlanEditor.FindName(name)
                ?? window.RuntimeSidebar.FindName(name) ?? window.Header.FindName(name) ?? window.UpdateDialog.FindName(name)
            : null)) as T
        ?? throw new InvalidOperationException($"{owner.GetType().Name} 缺少控件 {name}。");

    private static void Require(bool condition, string failure)
    {
        if (!condition) {
            throw new InvalidOperationException(failure);
        }
    }

    // For assertions that need real foreground or keyboard focus; only these failures are eligible for a focus re-run.
    private static void RequireFocus(bool condition, string failure)
    {
        if (!condition) {
            throw new FocusAssertionException(failure);
        }
    }

    private static void PumpUntilFocus(Func<bool> condition, string failure)
    {
        // The condition must be a pure focus/activation check; business conditions are asserted separately.
        // Only the timeout becomes a focus failure; exceptions raised while pumping propagate unchanged.
        PumpUntil(condition, failure, message => new FocusAssertionException(message));
    }
}
