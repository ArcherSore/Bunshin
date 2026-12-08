using System.Diagnostics;
using System.IO;
using System.Windows;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using System.Windows.Input;
using System.Windows.Interop;
using Gui.ChildSession;
using Gui.Models;
using Gui.Runtime;
using Gui.Views;
using Gui.Worker;
using ProjectModel;
using Protocol;

namespace Gui.Infrastructure;

// A run of a whole configuration group: each participating member gets its own Child Session and Worker in turn.
internal static partial class SelfTestRunner
{
    private sealed class GroupRunFixture
    {
        internal required MainWindow Window { get; init; }
        internal required ProjectPlanModule Project { get; init; }
        internal required SimulatedWts Wts { get; init; }
        internal required ChildSessionManager Session { get; init; }
        internal required WorkerCoordinator Coordinator { get; init; }
        internal required RuntimeEnvironment Runtime { get; init; }
        internal required CancellationToken Token { get; init; }
        internal required uint SessionId { get; init; }
        // Configurations in the order their environment was prepared, and the Workers each preparation launched.
        internal required List<Guid> Prepared { get; init; }
        internal required List<Task<(ProtocolConnection Pipe, WorkerAdmissionRecord Record)>> Workers { get; init; }
        internal readonly List<string> Notices = [];
        internal Guid A, B, C, Group;
        internal bool PreparedOverOldSession;

        // One configuration's 运行动态, oldest first.
        internal string[] Activity(Guid id) => [.. ActivityOf(Window, id).Reverse()];
    }

    private static void RequireViewing(MainWindow window, string projectDirectory, Guid id)
    {
        var path = Path.Combine(projectDirectory, "config", "configurations.json");
        using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
        Require(ProjectOf(window).ActiveConfigurationId == id && window.Sidebar.ConfigurationList.ActiveConfigurationId == id
            && saved.RootElement.GetProperty("ActiveConfigurationId").GetGuid() == id,
            "执行目标改变时，工作区、侧栏和持久化的激活配置应保持用户的选择。");
    }

    private static RunningConfiguration PreparingConfiguration(ProjectPlanModule project) =>
        System.Windows.Application.Current.Windows.OfType<MainWindow>().Single(w => ProjectOf(w) == project)
            .RunningConfiguration ?? throw new InvalidOperationException("准备 Run 时应能读取目标配置。");

    private sealed record GroupMember(ProtocolConnection Pipe, WorkerAdmissionRecord Record, RunSnapshot Run);

    private static void VerifyGroupRun(AppLogger logger, string directory)
    {
        // A, then C: B does not take part. Editing the group after the start changes nothing about this run.
        var releaseC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cWaiting = false;
        WithGroupRun(logger, Path.Combine(directory, "order"), f => {
            f.Project.SetInputValue(f.A, "ServerRange", "server_range", "101");
            f.Project.SetInputValue(f.C, "ServerRange", "server_range", "303");
            var start = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0);
            PumpUntil(() => start.IsCompleted, "第一项提交后运行整组应返回。");
            Require(start.Result is { Disposition: ScheduledRunDisposition.Admitted, RunId: { } first } && first == a.Run.RunId
                && f.Window.CurrentGroupRun is { Index: 0, Members.Length: 2 }, "运行整组应先提交组内第一项。");
            RequireViewing(f.Window, Path.Combine(directory, "order", "project"), f.A);
            RequireServerRange(a.Run, "101");
            f.Project.MoveConfigurationToGroup(f.C, null);
            f.Project.SetParticipatesInGroupRun(f.B, true);
            ExpectGroupBusy(f);
            FinishGroupMember(f, a, RunState.Succeeded);
            PumpUntil(() => cWaiting, "A 结束后应换场到 C。");
            Require(f.Window.TaskPlanEditor.CanRenameOrDelete(f.A) && !f.Window.TaskPlanEditor.CanRenameOrDelete(f.C)
                && !f.Window.TaskPlanEditor.CanChangeGroup(f.Group),
                "换场准备丙时，甲应可编辑，丙和整组结构仍只读。");
            ExpectGroupBusy(f);
            releaseC.SetResult();
            var c = AcceptGroupMember(f, 1);
            RequireViewing(f.Window, Path.Combine(directory, "order", "project"), f.A);
            RequireServerRange(c.Run, "303");
            PumpUntil(() => f.Window.Header.ScheduleStatusText.Text == "桌面分身运行中 · 丙",
                "第二个成员的运行状态应显示丙。");
            Require(ConfigurationRows(f.Window).Single(r => r.Id == f.C).StatusDot.Tag is "Running"
                && ConfigurationRows(f.Window).Single(r => r.Id == f.A).StatusDot.Tag is null,
                "运行状态点应从甲移到丙，选中项仍是甲。");
            FinishGroupMember(f, c, RunState.Succeeded);
            PumpUntil(() => f.Window.CurrentGroupRun is null, "最后一项结束后整组应结束。");
            RunRecords Records() => new(Path.Combine(directory, "order", "project", "config"), logger);
            PumpUntil(() => Records().For(f.C)?.RunId == c.Run.RunId, "C 的结果应写入它自己的运行记录。");
            var records = Records();
            Require(f.Prepared.SequenceEqual([f.A, f.C]) && f.Project.ActiveConfigurationId == f.A
                && !f.PreparedOverOldSession && f.Wts.LogoffAttempts.SequenceEqual([f.SessionId]),
                "整组应按开始时的顺序跳过不参与的配置，保留用户选择，每项都先关闭旧分身再准备。");
            Require(records.For(f.A)?.RunId == a.Run.RunId && records.For(f.B) is null,
                "每项结果应写入该配置自己的运行记录。");
            Require(f.Session.HasChildSession && !f.Activity(f.A).Contains("全部完成，已关闭桌面分身") && !f.Activity(f.C).Contains("全部完成，已关闭桌面分身"),
                "手动运行整组结束后应保留最后一项的分身。");
            static bool Milestone(string line) => line.StartsWith("启动「") || line.StartsWith("整组「");
            Require(!f.Activity(f.A).Any(Milestone) && f.Activity(f.C).Where(Milestone).SequenceEqual(["整组「日常组」已结束"])
                && f.Window.ActivityFor(f.C).Single(run => run.Heading.RunId == c.Run.RunId).Entries[0].Message == "整组「日常组」已结束",
                "成员标题已有序号，整组结束只在最后运行的丙的 Run 末尾出现一次。");
        }, beforePrepare: async name => {
            if (name != "丙") return;
            cWaiting = true;
            await releaseC.Task;
        });

        // A failure moves on to the next member, after A's failure notice has gone out.
        WithGroupRun(logger, Path.Combine(directory, "failed"), f => {
            ShowConfiguration(f.Window, f.C);
            f.Window.Hide();
            var failedBeforeC = false;
            f.Window.NotificationRequested += (_, n) => {
                if (n.Title == "「甲」运行失败") failedBeforeC = f.Project.ActiveConfigurationId == f.C && f.Prepared.Count == 1;
            };
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            FinishGroupMember(f, AcceptGroupMember(f, 0), RunState.Failed);
            FinishGroupMember(f, AcceptGroupMember(f, 1), RunState.Succeeded);
            PumpUntil(() => f.Window.CurrentGroupRun is null, "失败后整组应继续到结束。");
            Require(failedBeforeC && f.Prepared.SequenceEqual([f.A, f.C]), "A 失败后应先交付提醒，再换场运行 C。");

            // The failed configuration shows a red dot; a folded group sums up only the members it hides.
            var failedRow = ConfigurationRows(f.Window).Single(r => r.Id == f.A);
            PumpUntil(() => failedRow.StatusDot.Tag is "Failed", "失败的配置应显示红点。");
            Require(failedRow.StatusDot.Visibility == Visibility.Visible
                && ConfigurationRows(f.Window).Where(r => r != failedRow).All(r => r.StatusDot.Tag is null),
                "只有失败的配置显示红点。");
            var header = f.Window.Sidebar.ConfigurationList.Rows.Children.OfType<ConfigurationGroupHeader>().Single();
            Require(header.StatusDot.Tag is null, "展开的组标题不汇总状态。");
            ClickConfigurationButton(header.ToggleButton);
            Require(header.StatusDot.Tag is "Failed" && header.StatusDot.Visibility == Visibility.Visible,
                "折叠的组应汇总被藏起来的失败成员。");
            ClickConfigurationButton(header.ToggleButton);
            ClickConfiguration(f.Window, f.A);
            PumpUntil(() => f.Project.ActiveConfigurationId == f.A, "应能选中失败的配置。");
            ClickConfigurationButton(header.ToggleButton);
            Require(header.StatusDot.Tag is null && ConfigurationRows(f.Window).Any(r => r.Id == f.A),
                "失败的成员仍显示在折叠的组下时，组标题不再汇总它。");
        });

        // A rejected submission has its own failure; the group ends on the last member that actually ran.
        foreach (var rejectLast in new[] { false, true }) {
            WithGroupRun(logger, Path.Combine(directory, rejectLast ? "rejected-last" : "rejected"), f => {
                f.Window.Hide();
                _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
                var index = rejectLast ? 1 : 0;
                if (rejectLast) FinishGroupMember(f, AcceptGroupMember(f, 0), RunState.Succeeded);
                PumpUntil(() => f.Workers.Count > index && f.Workers[index].IsCompleted, "应为成员启动新的 Worker。");
                var pipe = f.Workers[index].GetAwaiter().GetResult().Pipe;
                var rejected = Task.Run(async () => {
                    var start = await WorkerCoordinatorSelfTest.ReadRequestAsync(pipe, ProtocolOperations.RunStart, f.Token);
                    await pipe.WriteAsync(WireEnvelope.Failure(start.Operation, start.RequestId!.Value,
                        "worker_busy", "模拟明确拒绝"), f.Token);
                });
                PumpUntil(() => rejected.IsCompleted, "成员应提交 Run。");
                rejected.GetAwaiter().GetResult();
                if (!rejectLast) FinishGroupMember(f, AcceptGroupMember(f, 1), RunState.Succeeded);
                PumpUntil(() => f.Window.CurrentGroupRun is null && f.Notices.Any(n => n.Contains("未能启动")),
                    "成员被拒绝后应交付失败提醒并结束整组。");
                var (failed, ran) = rejectLast ? (f.C, f.A) : (f.A, f.C);
                Require(f.Window.ActivityFor(failed) is [{ Heading: { Status: RunLogStatus.Failed } header, Entries: var errors }]
                    && header.Title == $"配置组「日常组」第 {index + 1}/2 项 · 手动 · {header.TimeText}"
                    && errors.Any(e => e.Message.Contains("未能启动")) && errors.All(e => !e.Message.StartsWith("整组"))
                    && !f.Activity(ran).Any(line => line.Contains("未能启动"))
                    && f.Activity(ran).Last() == "整组「日常组」已结束"
                    && f.Notices.Where(n => n.Contains("未能启动")).All(n => n.StartsWith("配置组任务未能启动")),
                    "启动失败归被拒绝的成员，整组结束只在最后实际运行成员的 Run 末尾。");
            });
        }

        // Stopping from the group header while A runs stops A and leaves C unstarted and the environment in place.
        WithGroupRun(logger, Path.Combine(directory, "stop"), f => {
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0);
            PumpUntil(() => HeaderShows(f.Window, "StopPlanButton", enabled: true), "A 运行中应可停止。");
            var header = f.Window.Sidebar.ConfigurationList.Rows.Children.OfType<ConfigurationGroupHeader>().Single();
            Require(System.Windows.Automation.AutomationProperties.GetName(header.RunButton) == "停止整组"
                && header.StopGlyph.Visibility == Visibility.Visible, "运行中组标题应提供停止。");
            var runningRow = ConfigurationRows(f.Window).Single(r => r.Id == f.A);
            Require(runningRow.StatusDot.Tag is "Running" && runningRow.StatusDot.Visibility == Visibility.Visible
                && ConfigurationRows(f.Window).Where(r => r != runningRow).All(r => r.StatusDot.Tag is null),
                "运行中的配置应显示绿点，其他配置不显示状态点。");
            var menu = OpenGroupMenu(header);
            Require(menu.Items.OfType<MenuItem>().Single(i => i.Name == "RunConfigurationGroupMenuItem").Header as string == "停止整组"
                && !menu.Items.OfType<MenuItem>().Single(i => i.Name == "DeleteConfigurationGroupMenuItem").IsEnabled,
                "运行中的组菜单应提供停止整组，且不可删除组。");
            menu.IsOpen = false;
            var stopped = Task.Run(async () => {
                var stop = await WorkerCoordinatorSelfTest.ReadRequestAsync(a.Pipe, ProtocolOperations.RunStop, f.Token);
                await a.Pipe.WriteAsync(WireEnvelope.Response(stop.Operation, stop.RequestId!.Value,
                    new RunStopResponse("stop_requested")), f.Token);
            });
            ClickConfigurationButton(header.RunButton);
            PumpUntil(() => stopped.IsCompleted, "停止整组应停止当前项。");
            stopped.GetAwaiter().GetResult();
            FinishGroupMember(f, a, RunState.Cancelled);
            PumpUntil(() => f.Window.CurrentGroupRun is null, "当前项停止后整组应结束。");
            Require(f.Prepared.SequenceEqual([f.A]) && f.Session.HasChildSession && f.Wts.LogoffAttempts.Count == 0
                && f.Window.ActivityFor(f.A) is [{ Heading.RunId: var lastRun, Entries: [{ Message: "整组「日常组」已停止" }, ..] }]
                && lastRun == a.Run.RunId && f.Window.ActivityFor(f.C).Count == 0, "停止整组不再运行剩余项，并保留分身。");
            Require(header.PlayGlyph.Visibility == Visibility.Visible && header.RunButton.IsEnabled
                && header.StopGlyph.Visibility == Visibility.Collapsed, "整组结束后组标题应恢复运行整组。");
        });

        // Stopping while C is being prepared does not submit C.
        var releaseStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparingC = false;
        WithGroupRun(logger, Path.Combine(directory, "stop-preparing"), f => {
            var plans = new System.Collections.Concurrent.ConcurrentQueue<string>();
            void Record(object? _, LogEntry entry)
            {
                if (entry.Message.StartsWith("Run 计划", StringComparison.Ordinal)) plans.Enqueue(entry.Message);
            }
            logger.EntryWritten += Record;
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            FinishGroupMember(f, AcceptGroupMember(f, 0), RunState.Succeeded);
            PumpUntil(() => preparingC, "应开始准备 C。");
            f.Window.RequestGroupStop();
            Require(f.Window.CurrentGroupRun is null, "准备中点停止整组应立即结束整组。");
            releaseStopped.SetResult();
            var gateReleased = f.Runtime.RunExclusiveAsync(() => Task.CompletedTask);
            PumpUntil(() => gateReleased.IsCompleted, "准备续跑结束后应释放运行环境。");
            logger.EntryWritten -= Record;
            Require(plans.Count == 1 && f.Prepared.SequenceEqual([f.A, f.C]) && f.Activity(f.A).Contains("整组「日常组」已停止"),
                "准备中停止整组不应提交 C。");
        }, beforePrepare: async name => {
            if (name != "丙") return;
            preparingC = true;
            await releaseStopped.Task;
        });

        // Stopping after A's start was sent but before its reply still stops A once it runs.
        WithGroupRun(logger, Path.Combine(directory, "stop-starting"), f => {
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0, beforeReply: () => {
                f.Window.RequestGroupStop();
                Require(f.Window.CurrentGroupRun is null, "提交中点停止整组应立即结束整组。");
            });
            var stop = Task.Run(() => WorkerCoordinatorSelfTest.ReadRequestAsync(a.Pipe, ProtocolOperations.RunStop, f.Token));
            PumpUntil(() => stop.IsCompleted, "回执后应停止已提交的 A。");
            Require(ProtocolJson.Deserialize<RunStopRequest>(stop.Result.Data).RunId == a.Run.RunId
                && f.Prepared.SequenceEqual([f.A]), "停止整组后不应继续执行 A 或准备 C。");
        });

        // A Worker that faults with A still active leaves A's result unconfirmed: the group changes over to C.
        WithGroupRun(logger, Path.Combine(directory, "faulted"), f => {
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0);
            var keptOwnership = false;
            f.Wts.DuringLogoff = _ => f.Window.Dispatcher.Invoke(() => {
                var editor = f.Window.TaskPlanEditor;
                keptOwnership = f.Window.RunningConfiguration?.Id == f.A && !editor.CanRenameOrDelete(f.A)
                    && !editor.RenameConfiguration(f.C, "误改", unattended: true) && editor.CanRenameOrDelete(f.B);
            });
            var faulted = WorkerCoordinatorSelfTest.CreateSnapshot(a.Record, 0) with {
                StateRevision = 3, WorkerState = WorkerState.Faulted, RunState = RunState.Running, ActiveRun = a.Run
            };
            Task.Run(() => a.Pipe.WriteAsync(StateEvent(faulted), f.Token)).GetAwaiter().GetResult();
            FinishGroupMember(f, AcceptGroupMember(f, 1), RunState.Succeeded);
            PumpUntil(() => f.Window.CurrentGroupRun is null, "C 结束后整组应结束。");
            Require(keptOwnership, "注销期间应保留甲的运行归属，甲和换场目标丙只读，乙仍可编辑。");
            Require(f.Prepared.SequenceEqual([f.A, f.C]) && f.Wts.LogoffAttempts.SequenceEqual([f.SessionId]),
                "故障成员的结果无法确认时应换场继续下一项。");
        });

        // A Windows failure between members ends the group instead of leaving it busy.
        WithGroupRun(logger, Path.Combine(directory, "wts-failure"), f => {
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0);
            f.Wts.QueryFails = true;
            FinishGroupMember(f, a, RunState.Succeeded);
            PumpUntil(() => f.Window.CurrentGroupRun is null, "换场前查询分身失败后整组应结束。");
            f.Wts.QueryFails = false;
            Require(f.Prepared.SequenceEqual([f.A]) && f.Activity(f.A).Contains("整组「日常组」已中止"),
                "续跑失败时应中止剩余项并记明。");
        });

        // The old environment cannot be confirmed ended before C: the group stops there.
        WithGroupRun(logger, Path.Combine(directory, "logoff-failure"), f => {
            f.Window.Hide();
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0);
            f.Wts.DuringLogoff = _ => throw new IOException("模拟旧分身注销失败");
            FinishGroupMember(f, a, RunState.Succeeded);
            PumpUntil(() => f.Window.CurrentGroupRun is null, "旧分身未能关闭时整组应中止。");
            Require(f.Prepared.SequenceEqual([f.A]) && f.Notices.Count(n => n.Contains("旧的桌面分身未能关闭")) == 1
                && f.Activity(f.A).Contains("整组「日常组」已中止"), "换场未确认旧分身结束时应只报告一次并中止剩余项。");
        });

        // Ending the environment, exiting or closing for an update outranks the group.
        foreach (var interruption in new[] { "end", "exit", "closing" }) {
            WithGroupRun(logger, Path.Combine(directory, interruption), f => {
                _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
                var a = AcceptGroupMember(f, 0);
                if (interruption == "end") {
                    var stopped = Task.Run(async () => {
                        var stop = await WorkerCoordinatorSelfTest.ReadRequestAsync(a.Pipe, ProtocolOperations.RunStop, f.Token);
                        await a.Pipe.WriteAsync(WireEnvelope.Response(stop.Operation, stop.RequestId!.Value,
                            new RunStopResponse("stop_requested")), f.Token);
                    });
                    var end = f.Runtime.RequestEnd(() => true)!;
                    Require(f.Window.CurrentGroupRun is null, "确认结束桌面分身后应立即中止整组。");
                    PumpUntil(() => stopped.IsCompleted, "结束桌面分身应先停止当前项。");
                    FinishGroupMember(f, a, RunState.Cancelled);
                    PumpUntil(() => end.IsCompleted, "结束桌面分身应完成。");
                } else {
                    if (interruption == "exit") f.Window.SetExitInProgress(true);
                    else f.Runtime.Closing = true;
                    FinishGroupMember(f, a, RunState.Succeeded);
                    PumpUntil(() => f.Window.CurrentGroupRun is null, "退出或更新时整组应中止。");
                    if (interruption == "exit") f.Window.SetExitInProgress(false);
                    else f.Runtime.Closing = false;
                }
                Require(f.Prepared.SequenceEqual([f.A]), "结束分身、退出或更新时不应运行剩余项。");
            });
        }

        // A single Run already running: the group is refused at once and never queued.
        WithGroupRun(logger, Path.Combine(directory, "busy"), f => {
            var single = f.Window.TryStartScheduledRunAsync(f.A);
            var a = AcceptGroupMember(f, 0);
            PumpUntil(() => single.IsCompleted, "单份定时应已提交。");
            var group = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            Require(group.IsCompletedSuccessfully && group.Result.Disposition == ScheduledRunDisposition.Busy
                && new[] { f.A, f.C }.All(id => IsSkipped(f.Window.ActivityFor(id)[0], "正在运行其他任务", RunTriggerKind.Manual)), "环境忙时运行整组应立即跳过并记明原因。");
            FinishGroupMember(f, a, RunState.Succeeded);
            PumpUntil(() => !f.Session.HasChildSession, "单份定时成功后应收尾。");
            Require(f.Prepared.SequenceEqual([f.A]) && f.Window.CurrentGroupRun is null, "被拒绝的运行整组不应排队。");
        });

        // The scheduled mode, for #241: only the last member's success closes the environment.
        foreach (var last in new[] { RunState.Succeeded, RunState.Failed }) {
            WithGroupRun(logger, Path.Combine(directory, $"scheduled-{last}"), f => {
                f.Window.Hide();
                _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Scheduled);
                FinishGroupMember(f, AcceptGroupMember(f, 0), RunState.Succeeded);
                FinishGroupMember(f, AcceptGroupMember(f, 1), last);
                PumpUntil(() => f.Window.CurrentGroupRun is null, "定时整组应结束。");
                if (last == RunState.Succeeded) {
                    PumpUntil(() => !f.Session.HasChildSession && f.Activity(f.C).Contains("全部完成，已关闭桌面分身"),
                        "最后一项成功后应关闭分身。");
                    Require(f.Wts.LogoffAttempts.SequenceEqual([f.SessionId, f.SessionId])
                        && f.Activity(f.C).Count(line => line == "全部完成，已关闭桌面分身") == 1 && !f.Activity(f.A).Contains("全部完成，已关闭桌面分身"),
                        "定时整组只在最后一项成功后收尾一次，中间项由换场关闭。");
                } else {
                    PumpUntil(() => f.Notices.Any(n => n.StartsWith("「丙」运行失败")), "应交付最后一项的失败提醒。");
                    Require(f.Wts.LogoffAttempts.SequenceEqual([f.SessionId]) && f.Session.HasChildSession,
                        "最后一项失败时应保留现场。");
                }
            });
        }
    }

    // A group due on the schedule clock, for #241. 戊 is an ungrouped configuration with its own schedule.
    private static void VerifyScheduledGroupRun(AppLogger logger, string directory)
    {
        // The clock starts the group; only the last member's success closes the environment.
        foreach (var last in new[] { RunState.Succeeded, RunState.Failed }) {
            var clock = new ScheduleTestClock();
            WithGroupRun(logger, Path.Combine(directory, $"clock-{last}"), f => {
                f.Window.Hide();
                Schedule(f, f.Group, 0);
                clock.Advance(TimeSpan.FromMinutes(1));
                _ = f.Window.CheckScheduledRunsAsync();
                FinishGroupMember(f, AcceptGroupMember(f, 0), RunState.Succeeded);
                FinishGroupMember(f, AcceptGroupMember(f, 1), last);
                PumpUntil(() => f.Window.CurrentGroupRun is null, "定时整组应结束。");
                Require(f.Prepared.SequenceEqual([f.A, f.C]) && f.Window.ActivityFor(f.A) is [{ Heading.Title: "配置组「日常组」第 1/2 项 · 定时 · 08:00" }],
                    "到点的组应按顺序换场运行参与的成员。");
                if (last == RunState.Succeeded) {
                    PumpUntil(() => !f.Session.HasChildSession && f.Activity(f.C).Contains("全部完成，已关闭桌面分身"),
                        "最后一项成功后应关闭分身。");
                    Require(f.Wts.LogoffAttempts.SequenceEqual([f.SessionId, f.SessionId])
                        && f.Activity(f.C).Count(line => line == "全部完成，已关闭桌面分身") == 1 && !f.Activity(f.A).Contains("全部完成，已关闭桌面分身"), "定时整组只收尾一次。");
                } else {
                    PumpUntil(() => f.Notices.Any(n => n.StartsWith("「丙」运行失败")), "应交付最后一项的失败提醒。");
                    Require(f.Wts.LogoffAttempts.SequenceEqual([f.SessionId]) && f.Session.HasChildSession,
                        "最后一项失败时应保留现场。");
                }
            }, clock: clock);
        }

        // Without forced starts, a configuration due while the group runs or changes over is skipped for good.
        var releaseC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cWaiting = false;
        var busyClock = new ScheduleTestClock();
        WithGroupRun(logger, Path.Combine(directory, "busy"), f => {
            f.Window.Hide();
            Schedule(f, f.Group, 0);
            var loose = AddLoose(f);
            Schedule(f, loose, 1, 2);
            busyClock.Advance(TimeSpan.FromMinutes(1));
            _ = f.Window.CheckScheduledRunsAsync();
            var a = AcceptGroupMember(f, 0);
            int Skips() => f.Window.ActivityFor(loose).Count(run => IsSkipped(run, "正在运行其他任务"));
            busyClock.Advance(TimeSpan.FromMinutes(1));
            _ = f.Window.CheckScheduledRunsAsync();
            PumpUntil(() => Skips() == 1, "组运行中到点的配置应跳过并记明原因。");
            FinishGroupMember(f, a, RunState.Succeeded);
            PumpUntil(() => cWaiting, "A 结束后应换场到 C。");
            busyClock.Advance(TimeSpan.FromMinutes(1));
            _ = f.Window.CheckScheduledRunsAsync();
            PumpUntil(() => Skips() == 2, "组换场时到点的配置也应跳过。");
            releaseC.SetResult();
            FinishGroupMember(f, AcceptGroupMember(f, 1), RunState.Succeeded);
            PumpUntil(() => f.Window.CurrentGroupRun is null && !f.Session.HasChildSession, "定时整组应结束并收尾。");
            f.Window.CheckScheduledRunsAsync().GetAwaiter().GetResult();
            Require(f.Prepared.SequenceEqual([f.A, f.C]) && Skips() == 2, "跳过的配置在组结束后不应补跑。");
        }, beforePrepare: async name => {
            if (name != "丙") return;
            cWaiting = true;
            await releaseC.Task;
        }, clock: busyClock);

        // A forced start counts down, then stops the running member and ends the group; cancelling keeps it going.
        foreach (var cancel in new[] { false, true }) {
            var clock = new ScheduleTestClock();
            WithGroupRun(logger, Path.Combine(directory, cancel ? "forced-cancelled" : "forced"), f => {
                f.Window.Hide();
                Schedule(f, f.Group, 0);
                var x = AddLoose(f);
                Schedule(f, x, 1);
                var countdowns = Countdowns(f);
                clock.Advance(TimeSpan.FromMinutes(1));
                _ = f.Window.CheckScheduledRunsAsync();
                var a = AcceptGroupMember(f, 0);
                clock.Advance(TimeSpan.FromMinutes(1));
                _ = f.Window.CheckScheduledRunsAsync();
                PumpUntil(() => countdowns.Count == 1, "组运行中到点的强制定时应先倒计时。");
                if (cancel) {
                    countdowns[0].Cancel();
                    PumpUntil(() => f.Window.ActivityFor(x) is [var skipped] && IsSkipped(skipped, "已取消强制启动"),
                        "取消倒计时后，发起方应有一行已跳过的标题。");
                    Require(f.Window.ActivityFor(f.A) is [{ Heading.RunId: var kept,
                        Entries: [{ Message: "已取消「戊」的强制启动" }, ..] }] && kept == a.Run.RunId,
                        "被保留的 Run 末尾应说明取消了哪份配置的强制启动。");
                    FinishGroupMember(f, a, RunState.Succeeded);
                    FinishGroupMember(f, AcceptGroupMember(f, 1), RunState.Succeeded);
                    PumpUntil(() => f.Window.CurrentGroupRun is null, "取消倒计时后整组应继续到结束。");
                    Require(f.Prepared.SequenceEqual([f.A, f.C]) && !f.Activity(f.A).Contains("整组「日常组」已中止") && !f.Activity(f.C).Contains("整组「日常组」已中止"),
                        "取消强制启动后组应继续运行剩余项，不启动到点的配置。");
                    return;
                }
                ReplaceMember(f, a, clock);
                var replacement = AcceptGroupMember(f, 1);
                Require(f.Window.ActivityFor(f.A) is [{ Heading.StatusText: "已停止", Entries: [{ Message: "被「戊」的强制定时停止" }, ..] }]
                    && f.Window.ActivityFor(x) is [{ Heading.RunId: var newId, Entries: [.., { Message: "到点，强制停止「甲」" }] }]
                    && newId == replacement.Run.RunId, "顶替原因应在旧 Run 末尾和新 Run 首条分别出现。");
                Require(f.Prepared.SequenceEqual([f.A, x]) && f.Window.CurrentGroupRun is null
                    && f.Activity(f.A).Contains("整组「日常组」已中止"), "倒计时结束后应停止当前项、中止剩余项并启动到点的配置。");
            }, clock: clock, force: true);
        }

        // Between members there is no running task, but replacing the group still waits for the countdown.
        var releaseGap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gapWaiting = false;
        var gapClock = new ScheduleTestClock();
        WithGroupRun(logger, Path.Combine(directory, "forced-gap"), f => {
            f.Window.Hide();
            Schedule(f, f.Group, 0);
            var x = AddLoose(f);
            Schedule(f, x, 1);
            var countdowns = Countdowns(f);
            gapClock.Advance(TimeSpan.FromMinutes(1));
            _ = f.Window.CheckScheduledRunsAsync();
            FinishGroupMember(f, AcceptGroupMember(f, 0), RunState.Succeeded);
            PumpUntil(() => gapWaiting, "A 结束后应换场到 C。");
            gapClock.Advance(TimeSpan.FromMinutes(1));
            _ = f.Window.CheckScheduledRunsAsync();
            PumpUntil(() => countdowns.Count == 1, "换场中到点的强制定时应先倒计时。");
            releaseGap.SetResult();
            var c = AcceptGroupMember(f, 1);
            ReplaceMember(f, c, gapClock);
            AcceptGroupMember(f, 2);
            Require(f.Prepared.SequenceEqual([f.A, f.C, x]) && f.Activity(f.C).Contains("整组「日常组」已中止")
                && f.Activity(x).First() == "到点，强制停止「丙」" && f.Activity(f.C).Last() == "被「戊」的强制定时停止",
                "倒计时结束后应停止换场后的成员并启动到点的配置。");
        }, beforePrepare: async name => {
            if (name != "丙") return;
            gapWaiting = true;
            await releaseGap.Task;
        }, clock: gapClock, force: true);

        // A group due by force replaces a single scheduled Run, or another group, after the countdown.
        foreach (var replaced in new[] { "single", "group" }) {
            var clock = new ScheduleTestClock();
            WithGroupRun(logger, Path.Combine(directory, $"forced-over-{replaced}"), f => {
                f.Window.Hide();
                Schedule(f, f.Group, 0);
                var x = AddLoose(f);
                var other = default(Guid);
                if (replaced == "group") {
                    other = f.Project.CreateConfigurationGroup(x);
                    f.Project.RenameConfigurationGroup(other, "小号组");
                    _ = f.Window.TryStartGroupRunAsync(other, GroupRunMode.Scheduled);
                } else {
                    _ = f.Window.TryStartScheduledRunAsync(x);
                }
                var running = AcceptGroupMember(f, 0);
                var countdowns = Countdowns(f);
                clock.Advance(TimeSpan.FromMinutes(1));
                _ = f.Window.CheckScheduledRunsAsync();
                PumpUntil(() => countdowns.Count == 1, "到点的组应先倒计时再顶替。");
                ReplaceMember(f, running, clock);
                AcceptGroupMember(f, 1);
                Require(f.Prepared.SequenceEqual([x, f.A]) && f.Window.CurrentGroupRun?.GroupId == f.Group
                    && f.Activity(x).Last() == "被「日常组」的强制定时停止" && f.Activity(f.A).First() == "到点，强制停止「戊」"
                    && (replaced == "single" || f.Activity(x).Contains("整组「小号组」已中止")),
                    "倒计时结束后到点的组应顶替正在运行的任务。");
            }, clock: clock, force: true);
        }

        VerifyForcedGroupWithoutRunnableMembers(logger, directory);
    }

    // A forced group none of whose members can run is skipped without a countdown and leaves the running group alone.
    private static void VerifyForcedGroupWithoutRunnableMembers(AppLogger logger, string directory)
    {
        var clock = new ScheduleTestClock();
        WithGroupRun(logger, Path.Combine(directory, "forced-unrunnable"), f => {
            f.Window.Hide();
            var x = AddLoose(f);
            var other = f.Project.CreateConfigurationGroup(x);
            f.Project.RenameConfigurationGroup(other, "小号组");
            var task = f.Project.SelectedTaskNames.First();
            foreach (var member in new[] { f.C, f.A }) {
                f.Project.ActivateConfiguration(member);
                f.Project.RemoveItem(PlanItemKind.MaaTask, task);
            }
            Schedule(f, f.Group, 0);
            _ = f.Window.TryStartGroupRunAsync(other, GroupRunMode.Scheduled);
            AcceptGroupMember(f, 0);
            var countdowns = Countdowns(f);
            clock.Advance(TimeSpan.FromMinutes(1));
            _ = f.Window.CheckScheduledRunsAsync();
            PumpUntil(() => f.Activity(f.C).Any(line => line.StartsWith("「丙」未能启动")), "成员都无法运行的组到点应报告原因。");
            Require(countdowns.Count == 0 && f.Window.CurrentGroupRun?.GroupId == other && f.Prepared.SequenceEqual([x])
                && f.Activity(f.A).Any(line => line.StartsWith("「甲」未能启动")),
                "成员都无法运行的组不应倒计时，也不应中止正在运行的组。");
        }, clock: clock, force: true);
    }

    // 戊: an ungrouped configuration that can run. 甲 stays active.
    private static Guid AddLoose(GroupRunFixture f)
    {
        var task = f.Project.SelectedTaskNames.First();
        var id = f.Project.CreateConfiguration();
        f.Project.RenameConfiguration(id, "戊");
        f.Project.AddItem(PlanItemKind.MaaTask, task);
        f.Project.ActivateConfiguration(f.A);
        return id;
    }

    // One policy due on Monday at each of the given minutes past 08:00.
    private static void Schedule(GroupRunFixture f, Guid owner, params int[] minutes)
    {
        var policy = f.Project.AddSchedulePolicy(owner, "早班");
        f.Project.UpdateSchedulePolicy(owner, policy with { Times = [.. minutes.Select(m => new TimeOnly(8, m))] });
    }

    private static List<ForcedScheduledStartCountdown> Countdowns(GroupRunFixture f)
    {
        var countdowns = new List<ForcedScheduledStartCountdown>();
        f.Window.ForcedScheduledStartPending += (_, countdown) => countdowns.Add(countdown);
        return countdowns;
    }

    // Lets the countdown run out and answers the forced start's stop of the running member. The forced start may
    // first confirm the member's start with an ordered snapshot read, answered from the running snapshot.
    private static void ReplaceMember(GroupRunFixture f, GroupMember member, ScheduleTestClock clock)
    {
        var running = f.Coordinator.Snapshot.WorkerSnapshot;
        var stopped = Task.Run(async () => {
            var stop = await WorkerCoordinatorSelfTest.ReadRequestAsync(member.Pipe, ProtocolOperations.RunStop, f.Token,
                running);
            await member.Pipe.WriteAsync(WireEnvelope.Response(stop.Operation, stop.RequestId!.Value,
                new RunStopResponse("stop_requested")), f.Token);
        });
        clock.Advance(TimeSpan.FromSeconds(10));
        PumpUntil(() => stopped.IsCompleted, "倒计时结束后应停止当前项。");
        stopped.GetAwaiter().GetResult();
        FinishGroupMember(f, member, RunState.Cancelled);
    }

    // Another start while the group runs is refused at once, and a second click on the group is not queued.
    private static void ExpectGroupBusy(GroupRunFixture f)
    {
        var other = f.Window.TryStartScheduledRunAsync(f.B);
        Require(other.IsCompletedSuccessfully && other.Result is { Disposition: ScheduledRunDisposition.Busy,
            Reason: "正在运行其他任务" }, "整组期间普通定时应按忙跳过。");
        var again = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
        Require(again.IsCompletedSuccessfully && again.Result.Disposition == ScheduledRunDisposition.Busy
            && new[] { f.A, f.B }.All(id => IsSkipped(f.Window.ActivityFor(id)[0], "正在运行其他任务", RunTriggerKind.Manual)),
            "整组期间再次运行整组应立即跳过。");
    }

    private static ContextMenu OpenGroupMenu(ConfigurationGroupHeader header)
    {
        using var source = new HwndSource(new HwndSourceParameters("group-run"));
        header.ToggleButton.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Apps) {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
        return header.ToggleButton.ContextMenu ?? throw new InvalidOperationException("组菜单未打开。");
    }

    // Waits for the member's new Worker, accepts its start and reports it running.
    private static GroupMember AcceptGroupMember(GroupRunFixture f, int index, Action? beforeReply = null)
    {
        PumpUntil(() => f.Workers.Count > index && f.Workers[index].IsCompleted, $"第 {index + 1} 项应启动新的 Worker。");
        var (pipe, record) = f.Workers[index].GetAwaiter().GetResult();
        var request = Task.Run(() => WorkerCoordinatorSelfTest.ReadRequestAsync(pipe, ProtocolOperations.RunStart, f.Token));
        PumpUntil(() => request.IsCompleted, $"第 {index + 1} 项应提交 Run。");
        var payload = ProtocolJson.Deserialize<RunStartRequest>(request.Result.Data);
        var run = WorkerCoordinatorSelfTest.CreateActiveRun(new(payload.RunId, payload.Plan, payload.PlanDigest));
        var running = WorkerCoordinatorSelfTest.CreateSnapshot(record, 0) with {
            StateRevision = 2, RunState = RunState.Running, ActiveRun = run
        };
        beforeReply?.Invoke();
        Task.Run(async () => {
            await pipe.WriteAsync(StateEvent(running), f.Token);
            await pipe.WriteAsync(WireEnvelope.Response(ProtocolOperations.RunStart, request.Result.RequestId!.Value,
                new RunStartResponse("accepted")), f.Token);
        }).GetAwaiter().GetResult();
        AwaitWorker(f.Coordinator, s => s.WorkerSnapshot?.ActiveRun?.RunId == run.RunId, "应观察到该项运行中。");
        return new(pipe, record, run);
    }

    private static void RequireServerRange(RunSnapshot run, string expected) =>
        Require(run.Plan.ResolvedGlobalOptions.GetProperty("ServerRange").GetProperty("server_range").GetString() == expected,
            $"Worker 收到的服务器范围应为 {expected}。");

    private static void FinishGroupMember(GroupRunFixture f, GroupMember member, RunState state)
    {
        var item = member.Run.Items.Single();
        var done = member.Run with {
            State = state, EndedAtUtc = DateTime.UtcNow,
            Items = state == RunState.Failed ? [item with { State = PlanItemState.Failed }] : member.Run.Items,
            Error = state == RunState.Failed ? new("fixture", "计划项模拟失败") : null
        };
        var ended = WorkerCoordinatorSelfTest.CreateSnapshot(member.Record, 0) with { StateRevision = 3, LastRun = done };
        Task.Run(() => member.Pipe.WriteAsync(StateEvent(ended), f.Token)).GetAwaiter().GetResult();
        AwaitWorker(f.Coordinator, s => s.WorkerSnapshot?.LastRun?.RunId == done.RunId, "应观察到该项结束。");
    }

    // 甲, 乙 and 丙 form the group 日常组 in that order; 乙 does not take part. The window runs a real coordinator
    // whose Workers this process stands in for, one per preparation.
    private static void WithGroupRun(AppLogger logger, string directory, Action<GroupRunFixture> verify,
        Func<string, Task>? beforePrepare = null, ScheduleTestClock? clock = null, bool force = false,
        System.Windows.Threading.DispatcherTimer? scheduleTimer = null, LaunchCommand? launchCommand = null)
    {
        if (force) CreateIdleSettings(CreateProjectFixture(directory), logger).ForceScheduledStart.Value = true;
        using var process = Process.GetCurrentProcess();
        var sessionId = (uint)process.SessionId;
        var wts = new SimulatedWts();
        using var session = wts.CreateManager(logger);
        using var timeout = new CancellationTokenSource();
        var token = timeout.Token;
        var pipeName = $"Bunshin.GroupRun.SelfTest.{Guid.NewGuid():N}";
        WorkerAdmissionRecord? record = null;
        var digest = "";
        var workers = new List<Task<(ProtocolConnection Pipe, WorkerAdmissionRecord Record)>>();
        var prepared = new List<Guid>();
        var executable = process.MainModule!.FileName;
        var coordinator = new WorkerCoordinator(logger, Path.Combine(directory, "state"), executable,
            pipeName, usePipeAcl: false, captureProcesses: () =>
                record == null ? [] : [new(process.Id, sessionId, Path.GetFileName(executable))],
            launchWorker: (id, instance, secret, _, _) => {
                var admitted = new WorkerAdmissionRecord(instance, secret, id, Environment.ProcessId, digest, DateTime.UtcNow);
                record = admitted;
                lock (workers) {
                    workers.Add(Task.Run(async () =>
                        (await WorkerCoordinatorSelfTest.OpenConnectionAsync(pipeName, admitted, 0, token), admitted)));
                }
                return Task.FromResult(new VerifiedChildSessionProcessLaunch((uint)process.Id, id, null, null));
            });
        var environment = CreateEnvironment(logger, session, coordinator);
        GroupRunFixture? fixture = null;
        try {
            WithRuntimeControlWindow(logger, directory, window => {
                var project = ProjectOf(window);
                var task = project.SelectedTaskNames.First();
                var a = project.ActiveConfigurationId;
                project.RenameConfiguration(a, "甲");
                Guid Create(string name)
                {
                    var id = project.CreateConfiguration();
                    project.RenameConfiguration(id, name);
                    project.AddItem(PlanItemKind.MaaTask, task);
                    return id;
                }
                var b = Create("乙");
                var c = Create("丙");
                project.ActivateConfiguration(a);
                var group = project.CreateConfigurationGroup(a);
                project.RenameConfigurationGroup(group, "日常组");
                project.MoveConfigurationToGroup(b, group);
                project.MoveConfigurationToGroup(c, group);
                project.SetParticipatesInGroupRun(b, false);
                InvokeOnboarding(window, "RefreshSidebarSchedule");
                fixture = new() {
                    Window = window, Project = project, Wts = wts, Session = session, Coordinator = coordinator,
                    Runtime = environment, Token = token, SessionId = sessionId, Prepared = prepared, Workers = workers,
                    A = a, B = b, C = c, Group = group
                };
                window.NotificationRequested += (_, n) => fixture.Notices.Add(n.Title + " / " + n.Message);
                verify(fixture);
            }, session: session, coordinator: coordinator, environment: environment, scheduleClock: clock,
                scheduleTimer: scheduleTimer, launchCommand: launchCommand,
                prepareEnvironment: async (project, options, _) => {
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    prepared.Add(PreparingConfiguration(project).Id);
                    if (beforePrepare is not null) {
                        await beforePrepare(PreparingConfiguration(project).Name);
                    }
                    if (session.HasChildSession) fixture!.PreparedOverOldSession = true;
                    record = null;
                    wts.ReportedId = sessionId;
                    wts.Sessions.Add(sessionId);
                    digest = project.RuntimeProfileDigest;
                    await coordinator.PrepareWorkerAsync(sessionId, project, token, options());
                });
        } finally {
            timeout.Cancel();
            foreach (var worker in workers.Where(w => w.IsCompletedSuccessfully)) {
                worker.Result.Pipe.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            Task.Run(async () => await coordinator.DisposeAsync()).GetAwaiter().GetResult();
        }
    }

    // The run control on a group header follows its participating members; the toggle lives on members only.
    private static void CheckSidebarGroupRunControls(MainWindow window, ProjectPlanModule project)
    {
        var list = window.Sidebar.ConfigurationList;
        var header = list.Rows.Children.OfType<ConfigurationGroupHeader>().Single();
        var groupId = project.ConfigurationGroups.Single().Id;
        var member = project.ConfigurationGroups.Single().MemberIds.Single();
        var loose = project.Configurations.First(c => c.Id != member).Id;
        Require(header.RunButton.IsEnabled
            && System.Windows.Automation.AutomationProperties.GetName(header.RunButton) == "运行整组",
            "有参与成员的组应可运行整组。");
        ClickConfigurationButton(header.ToggleButton);
        ContextMenu MemberMenu(Guid id)
        {
            var button = ConfigurationRows(window).Single(row => row.Id == id).MenuButton;
            ClickConfigurationButton(button);
            return button.ContextMenu!;
        }
        MenuItem? Participation(ContextMenu menu) =>
            menu.Items.OfType<MenuItem>().SingleOrDefault(item => item.Name == "ParticipateInGroupRunMenuItem");
        var menu = MemberMenu(loose);
        Require(Participation(menu) is null, "未分组的配置没有参与组运行开关。");
        menu.IsOpen = false;
        menu = MemberMenu(member);
        Require(Participation(menu) is { IsChecked: true }, "组成员默认参与组运行。");
        InvokeConfigurationMenuItem(Participation(menu)!);
        menu.IsOpen = false;
        var row = ConfigurationRows(window).Single(r => r.Id == member);
        Require(!project.Configurations.Single(c => c.Id == member).ParticipatesInGroupRun
            && System.Windows.Automation.AutomationProperties.GetName(row.SelectButton).Contains("不参与组运行")
            && !header.RunButton.IsEnabled, "取消参与后成员应淡色显示，组内无参与成员时不可运行整组。");
        var groupMenu = OpenGroupMenu(header);
        Require(!groupMenu.Items.OfType<MenuItem>().Single(i => i.Name == "RunConfigurationGroupMenuItem").IsEnabled,
            "无参与成员时组菜单的运行整组不可用。");
        groupMenu.IsOpen = false;
        menu = MemberMenu(member);
        InvokeConfigurationMenuItem(Participation(menu)!);
        menu.IsOpen = false;
        Require(header.RunButton.IsEnabled && project.Configurations.Single(c => c.Id == member).ParticipatesInGroupRun,
            "恢复参与后应可再次运行整组。");
        ClickConfigurationButton(header.ToggleButton);

        ClickConfigurationButton(window.Sidebar.NewGroupButton);
        var empty = list.Rows.Children.OfType<ConfigurationGroupHeader>().Single(h => h != header);
        empty.NameEditor.Text = string.Empty;
        window.TaskPlanEditor.CommitFocusedConfigurationInput(unattended: true);
        Require(!empty.RunButton.IsEnabled, "空组不可运行整组。");
        groupMenu = OpenGroupMenu(empty);
        InvokeConfigurationMenuItem(groupMenu.Items.OfType<MenuItem>().Single(i => i.Name == "DeleteConfigurationGroupMenuItem"));
        groupMenu.IsOpen = false;
        Require(project.ConfigurationGroups.Single().Id == groupId, "删除空组后应只剩原组。");
    }
}
