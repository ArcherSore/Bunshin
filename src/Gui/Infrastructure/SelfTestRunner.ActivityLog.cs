using Gui.Models;
using Gui.Runtime;
using Gui.Views;
using Gui.Worker;
using ProjectModel;
using Protocol;

namespace Gui.Infrastructure;

// Each configuration keeps its own 运行动态, sectioned by Run, through switching, clearing and configuration edits.
internal static partial class SelfTestRunner
{
    // One configuration's 运行动态 messages, newest first.
    private static string[] ActivityOf(MainWindow window, Guid configurationId) =>
        [.. window.ActivityFor(configurationId).SelectMany(run => run.Entries).Select(entry => entry.Message)];

    private static bool IsSkipped(RunActivityView run, string reason, RunTriggerKind kind = RunTriggerKind.Scheduled) =>
        run.Heading is { Status: RunLogStatus.Skipped, Trigger: { } trigger } header && trigger.Kind == kind
        && header.StatusText == $"已跳过：{reason}" && run.Entries.Count == 0;

    private static void VerifyRunActivityTriggers(AppLogger logger, string directory)
    {
        void Check(string scenario, string expected, Action<GroupRunFixture> start, LaunchCommand? command = null)
        {
            GroupRunFixture? preparing = null;
            WithGroupRun(logger, Path.Combine(directory, scenario), f => {
                preparing = f;
                start(f);
                var member = AcceptGroupMember(f, 0);
                RunLogHeader Heading() =>
                    f.Window.ActivityFor(f.A).Single(run => run.Heading?.RunId == member.Run.RunId).Heading!;
                var heading = Heading();
                Require(heading.Title == $"{expected} · 07:59", $"{scenario} 的 Run 标题错误：{heading.Title}");
                FinishGroupMember(f, member, RunState.Cancelled);
                PumpUntil(() => Heading().Status == RunLogStatus.Stopped && f.Window.CurrentGroupRun is null,
                    "运行动态应显示本次 Run 已停止。");
            }, beforePrepare: _ => {
                ConnectTestDesktop(preparing!.Session, preparing.SessionId);
                return Task.CompletedTask;
            }, clock: new ScheduleTestClock(), launchCommand: command);
        }

        Check("manual", "手动", f => Click(f.Window, "StartPlanButton"));
        Check("scheduled", "定时", f => _ = f.Window.TryStartScheduledRunAsync(f.A));
        Check("scheduled-group", "配置组「日常组」第 1/1 项 · 定时", f => {
            f.Project.SetParticipatesInGroupRun(f.C, false);
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Scheduled);
        });
        Check("continue", "继续运行", f => {
            var task = f.Project.SelectedTaskNames.Single();
            var failed = ResultRun(RunState.Failed, (task, PlanItemState.Failed, 5));
            ClaimRun(f.Window, failed.RunId);
            SetOnboardingField(f.Window, "_workerSnapshot", new WorkerCoordinatorSnapshot(
                WorkerObservation.ChildSessionEnded, false,
                ScenarioWorker(f.Project.RuntimeProfileDigest) with { LastRun = failed }, "ended"));
            InvokeOnboarding(f.Window, "RefreshRuntimeControls");
            Require(f.Window.RuntimeSidebar.ContinueRunButton is { IsVisible: true, IsEnabled: true },
                "甲的上次运行失败后应可继续运行。");
            Click(f.Window, "ContinueRunButton");
        });

        void Launch(GroupRunFixture f)
        {
            ShowConfiguration(f.Window, f.A);
            var settings = SettingsPageFor(f.Window).Sections.SelectMany(section => section.Items).ToArray();
            var choice = settings.Single(item => item.Definition.ChoiceKey == "autorun.configuration").Choice!;
            choice.Selected = choice.Options.Single(option => option.Name == "甲");
            settings.Single(item => item.Definition.SettingKey == "autorun.onManualLaunch").Toggle!.Value = true;
            _ = f.Window.AutoRunOnLaunchAsync();
        }
        Check("settings", "启动时自动执行", Launch);
        Check("autostart", "开机自启", Launch, LaunchCommand.Parse(["--autostart"]));
        Check("quit", "开机自启", Launch, LaunchCommand.Parse(["-q"]));
    }

    private static void VerifyRunActivityQueuedTakeover(AppLogger logger, string directory)
    {
        var fixture = CreateProjectFixture(directory);
        var config = Path.Combine(fixture, "config");
        var project = ProjectPlanModule.Open(fixture, Path.Combine(config, "configurations.json"));
        var owner = project.ActiveConfigurationId;
        var ended = ResultRun(RunState.Cancelled, ("RealTask", PlanItemState.Cancelled, 5));
        var active = WorkerCoordinatorSelfTest.CreateActiveRun(new(ended.RunId, ended.Plan, ended.PlanDigest));
        var successor = ResultRun(RunState.Succeeded, ("Later", PlanItemState.Succeeded, 5));
        var trigger = new RunTrigger(RunTriggerKind.Manual, new("日常组", 1, 2));
        var startedAt = DateTimeOffset.Now.AddHours(-1);
        new RunRecords(config, logger).Claim(ended.RunId, owner, trigger, startedAt);
        WithFakeWorker(logger, Path.Combine(directory, "worker"), (coordinator, record, pipeName) => {
            WithRuntimeControlWindow(logger, directory, window => {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var token = timeout.Token;
                // Keep the dispatcher busy until both the cancelled Run and its successor have reached the coordinator.
                var pipe = Task.Run(() => WorkerCoordinatorSelfTest.OpenConnectionAsync(pipeName, record, 0, token,
                    activeRun: active)).GetAwaiter().GetResult();
                try {
                    var idle = WorkerCoordinatorSelfTest.CreateSnapshot(record, 0);
                    Task.Run(async () => {
                        await pipe.WriteAsync(StateEvent(idle with { StateRevision = 2, LastRun = ended }), token);
                        await pipe.WriteAsync(StateEvent(idle with { StateRevision = 3, LastRun = successor }), token);
                    }).GetAwaiter().GetResult();
                    Require(SpinWait.SpinUntil(() => coordinator.ReadPublishedSnapshot().WorkerSnapshot?.LastRun?.RunId
                        == successor.RunId, WaitLimitMilliseconds),
                        "窗口刷新前后继 Run 应已顶替 LastRun。");
                    PumpUntil(() => window.ActivityFor(owner) is [{ Heading: { Status: RunLogStatus.Stopped } heading,
                        Entries.Count: 0 }] && heading.RunId == ended.RunId && heading.Trigger == trigger
                        && heading.StartedAt == startedAt, "先后排队的接管和取消应保留完整标题，即使 LastRun 已被顶替。");
                    var reopened = new RunRecords(config, logger);
                    Require(reopened.ConfigurationForRun(ended.RunId) == null && reopened.For(owner)?.RunId == ended.RunId,
                        "收取同批证据后应正常保存接管 Run 的记录并删除 claim。");
                } finally {
                    Task.Run(async () => await pipe.DisposeAsync()).GetAwaiter().GetResult();
                }
            }, coordinator: coordinator);
        }, runtimeProfileDigest: project.RuntimeProfileDigest);
    }

    private static void VerifyRunActivityRecoveredLogs(AppLogger logger, string directory)
    {
        var fixture = CreateProjectFixture(directory);
        var config = Path.Combine(fixture, "config");
        var project = ProjectPlanModule.Open(fixture, Path.Combine(config, "configurations.json"));
        var owner = project.ActiveConfigurationId;
        var other = project.DuplicateConfiguration(owner);
        var active = WorkerCoordinatorSelfTest.CreateActiveRun(project.CreateRunStartAttempt(owner));
        var last = ResultRun(RunState.Succeeded, ("Earlier", PlanItemState.Succeeded, 5));
        var stale = Guid.NewGuid();
        var clock = new ScheduleTestClock();
        var records = new RunRecords(config, logger);
        records.Claim(last.RunId, other);
        records.Claim(stale, other);
        records.Claim(active.RunId, owner, new(RunTriggerKind.Scheduled, new("原组名", 2, 3)), clock.GetLocalNow());
        clock.Advance(TimeSpan.FromDays(1));
        WorkerLogEntry Entry(long sequence, Guid runId, string message) =>
            new(sequence, DateTime.UtcNow, "INFO", ProtocolConstants.RunLogSource, message, false, null, runId, null, null);
        WorkerLogEntry[] page = [Entry(1, last.RunId, "已结束的补回日志"), Entry(2, stale, "残留归属的补回日志"),
            Entry(3, active.RunId, "正在运行的补回日志")];
        var listed = true;
        var probe = new PresentationProbe();
        WithFakeWorker(logger, Path.Combine(directory, "worker"), (coordinator, record, pipeName) => {
            WithRuntimeControlWindow(logger, directory, window => {
                ShowConfiguration(window, other);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var token = timeout.Token;
                var pipe = Task.Run(() => WorkerCoordinatorSelfTest.OpenConnectionAsync(pipeName, record,
                    page.Length, token, activeRun: active, lastRun: last)).GetAwaiter().GetResult();
                try {
                    var request = Task.Run(() => WorkerCoordinatorSelfTest.ReadRequestAsync(pipe,
                        ProtocolOperations.LogGetSince, token)).GetAwaiter().GetResult();
                    PumpUntil(() => window.ActivityFor(owner) is [{ Heading.Title: "配置组「原组名」第 2/3 项 · 定时 · 昨天 07:59",
                        Entries.Count: 0 }], "没有日志时，应在原配置恢复组名、序号、触发方式和原开始时间。");
                    ShowConfiguration(window, owner);
                    Click(window, "ClearActivityButton");
                    InvokeOnboarding(window, "RefreshRuntimeControls");
                    Require(window.ActivityFor(owner).Count == 0, "清空后刷新不得凭 ActiveRun 重开空标题。");
                    Task.Run(() => pipe.WriteAsync(WireEnvelope.Response(request.Operation, request.RequestId!.Value,
                        new LogGetSinceResponse(page, 500, 1, page.Length, false, false, null, null)), token))
                        .GetAwaiter().GetResult();
                    PumpUntil(() => window.ActivityFor(owner) is [{ Heading.RunId: var id,
                        Entries: [{ Message: "正在运行的补回日志" }] }] && id == active.RunId, "接管段应只收到一次本 Run 的补回日志。");
                    Require(window.ActivityFor(other).Count == 0, "首次只见 LastRun 或残留 claim 的 Run 都不应开段。");
                    window.Hide();
                    var fault = WorkerCoordinatorSelfTest.CreateSnapshot(record, page.Length, active) with {
                        StateRevision = 2, WorkerState = WorkerState.Faulted
                    };
                    Task.Run(() => pipe.WriteAsync(StateEvent(fault), token)).GetAwaiter().GetResult();
                    PumpUntil(() => probe.Balloons.Count > 0, "接管期间的故障提醒应已交付。");
                } finally {
                    Task.Run(async () => await pipe.DisposeAsync()).GetAwaiter().GetResult();
                }
                PumpUntil(() => coordinator.Snapshot.Observation == WorkerObservation.IpcDisconnected,
                    "应先观察到 IPC 断开。");
                PumpOnboarding();
                Require(window.ActivityFor(owner) is [{ Heading.Status: RunLogStatus.Running }],
                    "仅断开 IPC 时标题应等待重连。");
                listed = false;
                PumpUntil(() => window.ActivityFor(owner) is [{ Heading.StatusText: "运行结果未确认" }],
                    "故障提醒交付后，接管的 Worker 退出仍应结算标题。");
                Require(ActivityOf(window, owner).SequenceEqual(["正在运行的补回日志"]) && window.ActivityFor(other).Count == 0,
                    "结算后只有接管 Run 的一条补回日志。");
            }, coordinator: coordinator, scheduleClock: clock, presentation: probe.Presentation);
        }, workerListed: () => listed, runtimeProfileDigest: project.RuntimeProfileDigest);
        var log = string.Join("\n", Directory.GetFiles(logger.LogDirectory, "*.log").Select(path => {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }));
        Require(page.All(entry => log.Contains($"[Worker] #{entry.Sequence} [{entry.Source}] {entry.Message}")),
            "同一补回页的所有日志都应写入文件。");
    }

    private static void VerifyRunActivity(AppLogger logger, string directory)
    {
        var clock = new ScheduleTestClock();
        clock.Advance(TimeSpan.FromSeconds(18)); // 11-16 08:00 locally.
        WithGroupRun(logger, directory, f => {
            void Log(GroupMember via, long sequence, GroupMember of, string message) =>
                Task.Run(() => via.Pipe.WriteAsync(WireEnvelope.Event(ProtocolOperations.LogEntry,
                    new LogEntryEvent(via.Record.WorkerInstanceId, new WorkerLogEntry(sequence, DateTime.UtcNow, "INFO",
                        ProtocolConstants.RunLogSource, message, false, null, of.Run.RunId,
                        of.Run.Items.Single().PlanItemId, "Task"))), f.Token)).GetAwaiter().GetResult();
            RunActivityView? RunOf(Guid configurationId, GroupMember member) =>
                f.Window.ActivityFor(configurationId).SingleOrDefault(run => run.Heading?.RunId == member.Run.RunId);
            bool Shows(GroupMember member) =>
                f.Window.LogLines.OfType<RunLogHeader>().Any(heading => heading.RunId == member.Run.RunId);

            // A runs, then C: each Run stays in its own configuration under a heading with its trigger and result.
            _ = f.Window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0);
            Log(a, 1, a, "甲的日志");
            PumpUntil(() => RunOf(f.A, a)?.Entries.Any(entry => entry.Message == "甲的日志") == true,
                "Worker 日志应按 RunId 进入所属配置的 Run 段落。");
            Require(Shows(a) && f.Window.LogLines.OfType<LogEntry>().Any(entry => entry.Message == "甲的日志"),
                "运行动态应显示激活配置的 Run 标题和日志。");
            FinishGroupMember(f, a, RunState.Succeeded);
            var c = AcceptGroupMember(f, 1);
            Log(c, 1, c, "丙的日志");
            // The Run of A has ended and its claim is gone, but a late log still finds it.
            Log(c, 2, a, "甲的迟到日志");
            PumpUntil(() => RunOf(f.C, c)?.Entries.Any(entry => entry.Message == "丙的日志") == true
                && RunOf(f.A, a)?.Entries.Any(entry => entry.Message == "甲的迟到日志") == true,
                "后一份配置的日志和前一次 Run 的迟到日志都应进入各自配置。");
            PumpUntil(() => RunOf(f.A, a)?.Heading?.Status == RunLogStatus.Succeeded, "A 的 Run 标题应显示已完成。");
            var aRun = RunOf(f.A, a)!;
            Require(aRun.Heading is { Title: "配置组「日常组」第 1/2 项 · 手动 · 08:00", StatusText: "已完成" }
                && aRun.Entries.Select(entry => entry.Message).SequenceEqual(["甲的迟到日志", "已关闭旧的桌面分身", "甲的日志"])
                && RunOf(f.C, a) is null && RunOf(f.A, c) is null && f.Window.ActivityFor(f.B).Count == 0,
                "运行 C 后 A 仍保留自己的 Run，标题写明触发方式、开始时间和结果，两份配置互不混入。");

            // The panel follows the active configuration.
            Require(Shows(a) && !Shows(c), "看 A 时只显示 A 的运行动态。");
            ShowConfiguration(f.Window, f.C);
            Require(Shows(c) && !Shows(a) && f.Window.LogLines.OfType<LogEntry>().All(entry => entry.RunId == c.Run.RunId), "切换激活配置后运行动态应随之切换。");

            // Clearing empties only the shown configuration; the Run still going reopens its section.
            Click(f.Window, "ClearActivityButton");
            Require(f.Window.ActivityFor(f.C).Count == 0 && f.Window.LogLines.Count == 0 && RunOf(f.A, a) is not null,
                "清空只清当前配置的运行动态。");
            Log(c, 3, c, "清空后的日志");
            PumpUntil(() => f.Window.ActivityFor(f.C) is [{ Heading.RunId: var reopened, Entries: [{ Message: "清空后的日志" }] }]
                && reopened == c.Run.RunId, "清空正在运行的配置后新日志应接着出现在它的 Run 下。");
            Require(Shows(c), "清空后新出现的 Run 段落应显示在运行动态里。");
            FinishGroupMember(f, c, RunState.Succeeded);
            PumpUntil(() => f.Window.CurrentGroupRun is null, "整组应结束。");

            // Renaming or leaving the group keeps the entries; a copy starts empty; deleting drops them.
            var kept = ActivityOf(f.Window, f.C);
            ProjectOf(f.Window).RenameConfigurationGroup(f.Group, "新组名");
            Require(f.Window.TaskPlanEditor.RenameConfiguration(f.C, "丙改", unattended: true), "应能改名丙。");
            ProjectOf(f.Window).MoveConfigurationToGroup(f.C, null);
            ShowConfiguration(f.Window, f.C);
            Require(ActivityOf(f.Window, f.C).SequenceEqual(kept), "改名、移出组不影响已有运行动态。");
            const string memberTitle = "配置组「日常组」第 2/2 项 · 手动 · ";
            string ShownTitle() => f.Window.LogLines.OfType<RunLogHeader>().Single().Title;
            Require(ShownTitle() == memberTitle + "08:00", "第二项应保留提交时的组名和组内序号。");
            clock.Advance(TimeSpan.FromHours(16));
            PumpUntil(() => ShownTitle() == memberTitle + "昨天 08:00", "面板保持打开跨午夜后，Run 标题应显示昨天。");
            clock.Advance(TimeSpan.FromDays(1));
            PumpUntil(() => ShownTitle() == memberTitle + "11-16 08:00", "再过一天，Run 标题应显示月日。");
            var before = ProjectOf(f.Window).Configurations.Select(configuration => configuration.Id).ToHashSet();
            Require(f.Window.TaskPlanEditor.DuplicateConfiguration(f.C), "应能复制丙。");
            var copy = ProjectOf(f.Window).Configurations.Single(configuration => !before.Contains(configuration.Id)).Id;
            Require(f.Window.ActivityFor(copy).Count == 0 && ActivityOf(f.Window, f.C).SequenceEqual(kept),
                "复制出的配置应从空白运行动态开始。");
            f.Window.TaskPlanEditor.DeleteConfiguration(f.A);
            Require(ProjectOf(f.Window).Configurations.All(configuration => configuration.Id != f.A)
                && f.Window.ActivityFor(f.A).Count == 0, "删除配置时应丢弃它的运行动态。");
            Log(c, 4, a, "删除后的迟到日志");
            PumpOnboarding(200);
            Require(f.Window.ActivityFor(f.A).Count == 0 && ProjectOf(f.Window).Configurations.All(configuration =>
                    !ActivityOf(f.Window, configuration.Id).Contains("删除后的迟到日志")),
                "已删除配置的 Run 的日志不应进入任何运行动态。");

            // A late log of a Run that has ended and was cleared reopens it under its heading, result kept.
            PumpUntil(() => RunOf(f.C, c)?.Heading?.Status == RunLogStatus.Succeeded, "C 的 Run 标题应显示已完成。");
            ShowConfiguration(f.Window, f.C);
            Click(f.Window, "ClearActivityButton");
            Require(f.Window.ActivityFor(f.C).Count == 0, "清空后 C 的运行动态应为空。");
            Log(c, 5, c, "清空后的迟到日志");
            PumpUntil(() => f.Window.ActivityFor(f.C) is [{ Heading: { Status: RunLogStatus.Succeeded } ended,
                Entries: [{ Message: "清空后的迟到日志" }] }] && ended.RunId == c.Run.RunId
                && ended.Title == memberTitle + "11-16 08:00",
                "清空已结束的 Run 后，迟到日志应回到它的标题下，标题保留结果。");
        }, clock: clock, scheduleTimer: new() { Interval = TimeSpan.FromMilliseconds(20) });
    }
}
