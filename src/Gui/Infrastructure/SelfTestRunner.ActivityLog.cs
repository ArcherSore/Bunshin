using Gui.Models;
using Gui.Runtime;
using Gui.Views;
using Protocol;

namespace Gui.Infrastructure;

// Each configuration keeps its own 运行动态, sectioned by Run, through switching, clearing and configuration edits.
internal static partial class SelfTestRunner
{
    // One configuration's 运行动态 messages, newest first.
    private static string[] ActivityOf(MainWindow window, Guid configurationId) =>
        [.. window.ActivityFor(configurationId).SelectMany(run => run.Entries).Select(entry => entry.Message)];

    private static void VerifyRunActivity(AppLogger logger, string directory)
    {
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
            Require(aRun.Heading is { Trigger: "配置组", StatusText: "已完成" } heading
                && heading.StartedAt != default && aRun.Entries.Select(entry => entry.Message).SequenceEqual(["甲的迟到日志", "甲的日志"])
                && RunOf(f.C, a) is null && RunOf(f.A, c) is null && !ActivityOf(f.Window, f.B).Any(),
                "运行 C 后 A 仍保留自己的 Run，标题写明触发方式、开始时间和结果，两份配置互不混入。");

            // The panel follows the active configuration.
            Require(Shows(a) && !Shows(c), "看 A 时只显示 A 的运行动态。");
            ShowConfiguration(f.Window, f.C);
            Require(Shows(c) && !Shows(a) && f.Window.LogLines.OfType<LogEntry>().All(entry => entry.RunId == c.Run.RunId
                || entry.RunId is null), "切换激活配置后运行动态应随之切换。");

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
            Require(f.Window.TaskPlanEditor.RenameConfiguration(f.C, "丙改", unattended: true), "应能改名丙。");
            ProjectOf(f.Window).MoveConfigurationToGroup(f.C, null);
            ShowConfiguration(f.Window, f.C);
            Require(ActivityOf(f.Window, f.C).SequenceEqual(kept), "改名、移出组不影响已有运行动态。");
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
                Entries: [{ Message: "清空后的迟到日志" }] }] && ended.RunId == c.Run.RunId,
                "清空已结束的 Run 后，迟到日志应回到它的标题下，标题保留结果。");
        });
    }
}
