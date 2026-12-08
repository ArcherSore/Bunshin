using System.Windows;
using Gui.Models;
using Gui.Views;
using Gui.Worker;
using Protocol;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    private static void VerifyForcedScheduledStart(AppLogger logger, string directory)
    {
        foreach (var scenario in new[] { "disabled", "cancel", "timeout" }) {
            var root = Path.Combine(directory, scenario);
            var settings = CreateIdleSettings(CreateProjectFixture(root), logger);
            settings.ForceScheduledStart.Value = scenario != "disabled";
            var clock = new ScheduleTestClock();
            var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            WithRunningFakeWorker(logger, Path.Combine(root, "old-worker"), async (worker, token) => {
                await claimed.Task.WaitAsync(token);
                var log = new WorkerLogEntry(1, DateTime.UtcNow, "INFO", ProtocolConstants.RunLogSource,
                    "原任务正在运行", false, null, worker.ActiveRun.RunId, null, null);
                var workerId = worker.Coordinator.Snapshot.WorkerSnapshot!.WorkerInstanceId;
                await worker.Pipe.WriteAsync(WireEnvelope.Event(ProtocolOperations.LogEntry,
                    new LogEntryEvent(workerId, log)), token);
                if (scenario != "timeout") return;
                var stop = await WorkerCoordinatorSelfTest.ReadRequestAsync(worker.Pipe, ProtocolOperations.RunStop,
                    token, worker.Coordinator.Snapshot.WorkerSnapshot);
                Require(ProtocolJson.Deserialize<RunStopRequest>(stop.Data).RunId == worker.ActiveRun.RunId,
                    "到期时应停止原先运行中的任务。");
                await ReplyToFakeWorkerStopAsync(worker, stop, token);
            }, coordinator => {
                AwaitRunningWorker(coordinator);
                var old = coordinator.Snapshot.WorkerSnapshot!;
                var oldRunId = old.ActiveRun!.RunId;
                var wts = new SimulatedWts();
                RunState? terminalAtLogoff = null;
                wts.DuringLogoff = _ => terminalAtLogoff = coordinator.Snapshot.WorkerSnapshot?.LastRun?.State;
                using var session = wts.CreateManager(logger);
                var preparations = new List<Guid>();
                WithRuntimeControlWindow(logger, root, window => {
                    wts.ReportedId = old.ChildSessionId;
                    wts.Sessions.Add(old.ChildSessionId);
                    var project = ProjectOf(window);
                    var first = project.ActiveConfigurationId;
                    project.RenameConfiguration(first, "第一班");
                    var task = project.SelectedTaskNames.First();
                    var firstPolicy = project.AddSchedulePolicy(first, "早班");
                    if (scenario == "disabled") {
                        project.UpdateSchedulePolicy(first, firstPolicy with { Times = [new(8, 0), new(8, 1)] });
                    }
                    var second = project.CreateConfiguration();
                    project.RenameConfiguration(second, "第二班");
                    project.AddItem(PlanItemKind.MaaTask, task);
                    project.AddSchedulePolicy(second, "早班");
                    var displaced = project.CreateConfiguration();
                    project.RenameConfiguration(displaced, "原任务");
                    project.ActivateConfiguration(displaced);
                    ClaimRun(window, oldRunId);
                    InvokeOnboarding(window, "RefreshRuntimeControls");
                    claimed.SetResult();
                    PumpUntil(() => window.ActivityFor(displaced) is [{ Heading.RunId: var id,
                        Entries: [{ Message: "原任务正在运行" }] }] && id == oldRunId,
                        "原任务的 Worker 日志应进入所属配置。");
                    project.ActivateConfiguration(scenario == "disabled" ? second : first);
                    var notices = new List<RunTerminalNotification>();
                    var hiddenAtWarning = false;
                    window.NotificationRequested += (_, n) => {
                        notices.Add(n);
                        if (!n.Failed) {
                            hiddenAtWarning = !window.IsVisible;
                        }
                    };
                    var countdowns = new List<ForcedScheduledStartCountdown>();
                    // The unattended case has no countdown UI installed.
                    if (scenario != "timeout") {
                        window.ForcedScheduledStartPending += (_, c) => {
                            Require(!window.IsVisible, "倒计时开始时主窗口应仍在托盘中。");
                            countdowns.Add(c);
                        };
                    }
                    var ended = 0;
                    window.ForcedScheduledStartEnded += (_, _) => ended++;
                    bool Skipped(Guid id, string reason) => window.ActivityFor(id) is [var run] && IsSkipped(run, reason);
                    bool DialogShown() =>
                        Named<UIElement>(window, "ForcedStartOverlay").Visibility == Visibility.Visible;
                    window.Hide();
                    clock.Advance(TimeSpan.FromSeconds(scenario == "timeout" ? 73 : 60));
                    var check = window.CheckScheduledRunsAsync();
                    if (scenario == "disabled") {
                        PumpUntil(() => check.IsCompleted, "关闭强制后遇忙应立即跳过。");
                        Require(Skipped(first, "正在运行其他任务") && countdowns.Count == 0 && notices.Count == 0,
                            "默认忙碌跳过应有记录且无倒计时或系统提示。");
                        Require(Skipped(second, "正在运行其他任务")
                            && project.ActiveConfigurationId == second,
                            "同批后续候选也应在运行动态中记明忙原因，保留当前配置。");
                    } else {
                        PumpUntil(() => notices.Any(n => !n.Failed), "强制启动前应发出系统提示。");
                        var warning = notices.Single(n => !n.Failed).Message;
                        Require(hiddenAtWarning && !window.IsVisible && warning.Contains("10 秒")
                            && warning.Contains("第一班") && warning.Contains("点击打开窗口可取消"),
                            "主窗口在托盘时，提示应说明何时顶替、目标配置和取消入口。");
                        PumpUntil(DialogShown, "倒计时期间主窗口内应已备好倒计时对话框。");
                        var dialogText = string.Concat(window.ForcedStartDialog.MessageText.Inlines
                            .OfType<System.Windows.Documents.Run>().Select(run => run.Text));
                        Require(dialogText.Contains("第一班"), "倒计时对话框应指明即将启动的配置。");
                        if (scenario == "cancel") {
                            Require(countdowns is [{ ConfigurationName: "第一班" } countdown]
                                && countdown.Deadline == clock.GetLocalNow().AddSeconds(10),
                                "同刻只为首份获准的配置倒计时，并向界面提供截止时间。");
                            window.Show();
                            var overlay = Named<FrameworkElement>(window, "ForcedStartOverlay");
                            var overlayRoot = Named<FrameworkElement>(window, "WindowOverlayRoot");
                            PumpUntil(() => overlay.IsVisible && overlay.ActualWidth > 0, "恢复窗口后应显示倒计时遮罩。");
                            var scrimPoint = new System.Windows.Point(
                                overlayRoot.ActualWidth / 8, overlayRoot.ActualHeight / 2);
                            var hit = overlayRoot.InputHitTest(scrimPoint) as DependencyObject;
                            Require(hit == overlay || hit is not null && overlay.IsAncestorOf(hit),
                                "点击对话框外的遮罩不能命中底层主窗口控件。");
                            ClickOnboarding(window.ForcedStartDialog, "CancelButton");
                        } else {
                            clock.Advance(TimeSpan.FromSeconds(9));
                            Require(!check.IsCompleted && wts.LogoffAttempts.Count == 0
                                && coordinator.Snapshot.WorkerSnapshot?.ActiveRun?.RunId == old.ActiveRun!.RunId,
                                "跨分钟后仍应保留完整的十秒取消机会。");
                            Require(DialogShown(), "到期前倒计时对话框应保持显示。");
                            clock.Advance(TimeSpan.FromSeconds(1));
                        }
                        PumpUntil(() => check.IsCompleted, "取消或到期后应处理完这组机会。");
                        PumpUntil(() => !DialogShown(), "取消或到期后倒计时对话框应关闭。");
                        Require(ended == 1 && Skipped(second, "与「第一班」同时到点"),
                            "一次倒计时只结束一次，同时命中的其余配置应说明胜出者。");
                    }
                    check.GetAwaiter().GetResult();
                    if (scenario == "timeout") {
                        Require(terminalAtLogoff == RunState.Cancelled && preparations.SequenceEqual([first])
                            && wts.LogoffAttempts.SequenceEqual([old.ChildSessionId]),
                            "无人取消时应先停止旧 Run，再结束旧分身，并从新的环境准备目标配置。");
                        Require(window.ActivityFor(displaced) is [{ Heading: { RunId: var stoppedId, StatusText: "已停止" },
                            Entries: [{ Message: "被「第一班」的强制定时停止" }, { Message: "原任务正在运行" }] }]
                            && stoppedId == oldRunId, "单份定时顶替后，原 Run 应显示已停止并说明原因。");
                    } else {
                        window.CheckScheduledRunsAsync().GetAwaiter().GetResult();
                        Require(preparations.Count == 0 && wts.LogoffAttempts.Count == 0
                            && coordinator.Snapshot.WorkerSnapshot?.ActiveRun?.RunId == old.ActiveRun!.RunId,
                            "跳过或取消后应保留当前任务，本分钟不能再次启动。");
                        Require(scenario != "cancel" || countdowns.Count == 1 && Skipped(first, "已取消强制启动"),
                            "取消强制启动应记录原因且不再倒计时。");
                        if (scenario == "cancel") {
                            Require(window.ActivityFor(displaced) is [{ Heading: { RunId: var keptId, Status: RunLogStatus.Running },
                                Entries: [{ Message: "已取消「第一班」的强制启动" }, { Message: "原任务正在运行" }] }]
                                && keptId == oldRunId, "取消时应在仍在运行的原 Run 内记录取消原因。");
                        }
                        if (scenario == "disabled") {
                            clock.Advance(TimeSpan.FromMinutes(1));
                            var single = window.CheckScheduledRunsAsync();
                            PumpUntil(() => single.IsCompleted, "下一分钟仅第一班到点时也应立即跳过。");
                            single.GetAwaiter().GetResult();
                            var activity = new[] { first, second }.SelectMany(window.ActivityFor)
                                .Where(run => run.Heading.StartedAt == clock.GetLocalNow()).ToArray();
                            Require(activity is [var skip] && IsSkipped(skip, "正在运行其他任务")
                                && skip.Heading.Title == $"定时 · {clock.GetLocalNow():HH:mm} · 已跳过：正在运行其他任务"
                                && window.ActivityFor(first)[0].Heading.RunId == skip.Heading.RunId
                                && notices.Count == 0 && wts.LogoffAttempts.Count == 0,
                                "已有任务运行时，唯一候选的忙原因也应进入当分钟的运行动态。");
                        }
                    }
                }, session: session, coordinator: coordinator, scheduleClock: clock,
                    environment: CreateEnvironment(logger, session, coordinator),
                    prepareEnvironment: (project, _, _) => {
                        preparations.Add(PreparingConfiguration(project).Id);
                        throw new InvalidOperationException("到达新的准备流程");
                    });
            });
        }
        VerifyIdleForcedSchedule(logger, Path.Combine(directory, "idle"));
        VerifyForcedScheduleAfterReload(logger, Path.Combine(directory, "reload"));
        foreach (var scenario in Enum.GetValues<ContendedSchedule>()) {
            VerifyContendedForcedSchedule(logger, Path.Combine(directory, scenario.ToString()), scenario);
        }
    }

    private static void VerifyIdleForcedSchedule(AppLogger logger, string root)
    {
        var settings = CreateIdleSettings(CreateProjectFixture(root), logger);
        settings.ForceScheduledStart.Value = true;
        var clock = new ScheduleTestClock();
        var preparations = new List<Guid>();
        WithRuntimeControlWindow(logger, root, window => {
            var project = ProjectOf(window);
            var target = project.ActiveConfigurationId;
            var policy = project.AddSchedulePolicy(target, "早班");
            project.UpdateSchedulePolicy(target, policy with { Times = [new(8, 0), new(8, 1)] });
            var countdowns = 0;
            window.ForcedScheduledStartPending += (_, _) => countdowns++;
            window.SetExitInProgress(true);
            clock.Advance(TimeSpan.FromMinutes(1));
            var closing = window.CheckScheduledRunsAsync();
            PumpUntil(() => closing.IsCompleted, "退出时到点应跳过本次机会。");
            Require(preparations.Count == 0 && countdowns == 0, "退出时不能执行强制定时启动。");
            window.SetExitInProgress(false);
            clock.Advance(TimeSpan.FromMinutes(1));
            var idle = window.CheckScheduledRunsAsync();
            PumpUntil(() => idle.IsCompleted, "没有 Active Run 时应立即开始准备。");
            Require(preparations.SequenceEqual([target]) && countdowns == 0, "空闲的定时配置不应等待十秒。");
        }, scheduleClock: clock, prepareEnvironment: (project, _, _) => {
            preparations.Add(PreparingConfiguration(project).Id);
            throw new InvalidOperationException("到达空闲环境的准备流程");
        });
    }
}
