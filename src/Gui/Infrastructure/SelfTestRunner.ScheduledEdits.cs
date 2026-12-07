using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using Gui.Models;
using Gui.Views;
using Protocol;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    private static void VerifyScheduledReadOnlyConfiguration(AppLogger logger, string directory)
    {
        WithGroupRun(logger, directory, f => {
            var root = Path.Combine(directory, "project");
            var path = Path.Combine(root, "config", "configurations.json");
            f.Project.SetInputValue(f.C, "ServerRange", "server_range", "202");
            // Reads are allowed, but an activation would have to replace this file.
            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var saved = File.ReadAllBytes(path);
            var start = f.Window.TryStartScheduledRunAsync(f.C);
            var member = AcceptGroupMember(f, 0);
            PumpUntil(() => start.IsCompleted && f.Window.Header.ScheduleStatusText.Text == "桌面分身运行中 · 丙",
                "定时 Run 应已开始，页头应显示丙。");
            Require(start.Result.RunId == member.Run.RunId, "启动回执应对应丙的 Run。");
            RequireServerRange(member.Run, "202");
            RequireViewing(f.Window, root, f.A);
            FinishGroupMember(f, member, RunState.Succeeded);
            var config = Path.Combine(root, "config");
            PumpUntil(() => !f.Session.HasChildSession && f.Window.RunningConfiguration is null
                && new RunRecords(config, logger).For(f.C)?.RunId == member.Run.RunId, "丙的成功终态应写入丙的记录。");
            Require(new RunRecords(config, logger).For(f.A) is null && saved.SequenceEqual(File.ReadAllBytes(path)),
                "定时运行另一份配置应保留甲的记录和原配置文件。");
            RequireViewing(f.Window, root, f.A);
        });
    }

    private static void VerifyScheduledFocusedInput(AppLogger logger, string directory)
    {
        WithGroupRun(logger, directory, f => {
            var window = f.Window;
            SetExpandedTask(window, "RealTask");
            InvokeEditor(window, "RenderTaskPlan");
            var editor = ConfigurationDescendants(window.TaskPlanEditor.PlanItemsPanel).OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box) == "Server range · Server");
            window.Activate();
            RequireFocus(ReferenceEquals(Keyboard.Focus(editor), editor), "定时到点前参数输入框应持有焦点。");
            editor.Text = "303";
            var start = window.TryStartScheduledRunAsync(f.A);
            var member = AcceptGroupMember(f, 0);
            PumpUntil(() => start.IsCompleted, "应已提交激活配置的定时 Run。");
            RequireServerRange(member.Run, "303");
            RequireViewing(window, Path.Combine(directory, "project"), f.A);
            FinishGroupMember(f, member, RunState.Cancelled);
            PumpUntil(() => window.RunningConfiguration is null, "取消终态应释放运行中配置。");
        });
    }

    private static void VerifyScheduledEdits(AppLogger logger, string directory)
    {
        RunOnboardingScenario(logger, directory, (window, projectDirectory) => {
            CompleteOnboardingStartup(window);
            EndTour(window);
            var project = ProjectOf(window);
            var id = project.ActiveConfigurationId;
            var other = project.CreateConfiguration();
            project.AddItem(PlanItemKind.MaaTask, "Plain");
            project.ActivateConfiguration(id);
            project.AddItem(PlanItemKind.MaaTask, "Plain");
            OpenScheduledTask(window);
            var editor = ConfigurationDescendants(Named<DependencyObject>(window, "PlanItemsPanel"))
                .OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Recipient");
            window.Activate();
            RequireFocus(ReferenceEquals(Keyboard.Focus(editor), editor), "切换前应正在编辑原配置的参数。");
            editor.Text = " ";
            ScheduledRunDisposition Start(Guid target)
            {
                var start = window.TryStartScheduledRunAsync(target);
                PumpUntil(() => start.IsCompleted, "定时配置校验和模拟准备必须返回。");
                return start.Result.Disposition;
            }
            Require(Start(other) == ScheduledRunDisposition.Admitted && project.ActiveConfigurationId == id,
                "定时启动其他配置时，当前无效输入应保留为草稿，侧栏和磁盘上的激活配置都应保持原样。");
            RequireViewing(window, projectDirectory, id);
            ShowConfiguration(window, other);
            Require(Start(id) == ScheduledRunDisposition.Invalid && project.ActiveConfigurationId == other,
                "非当前配置中可以执行到的无效输入也应阻止该配置运行。");
            ShowConfiguration(window, id);
            Require(Start(id) == ScheduledRunDisposition.Invalid, "当前可执行任务中的无效输入应阻止定时执行。");
            project.SetSelectedCase("Mode", "Minimal");
            Require(Start(id) == ScheduledRunDisposition.Admitted, "已离开的分支中的旧草稿不应阻止定时执行。");
            project.SetSelectedCase("Mode", "Default");
            project.SetItemEnabled(PlanItemKind.MaaTask, "RealTask", false);
            Require(Start(id) == ScheduledRunDisposition.Admitted, "临时取消执行的任务中的草稿不得影响其他任务。");
            project.RemoveItem(PlanItemKind.MaaTask, "RealTask");
            Require(Start(id) == ScheduledRunDisposition.Admitted, "被移除任务的草稿不得影响剩余任务。");
        }, beforeLoad: projectDirectory => {
            AddRequiredInput(projectDirectory);
            var file = Path.Combine(projectDirectory, "interface.json");
            var definition = JsonNode.Parse(File.ReadAllText(file))!;
            definition["option"]!["Recipient"]!["inputs"]![0]!["default"] = "valid";
            definition["option"]!["Mode"]!["cases"]![0]!["option"] = new JsonArray("Recipient");
            definition["task"]![0]!["option"] = new JsonArray("Mode");
            var plain = definition["task"]![0]!.DeepClone();
            plain["name"] = "Plain";
            plain["option"] = new JsonArray();
            definition["task"]!.AsArray().Add(plain);
            File.WriteAllText(file, definition.ToJsonString());
        }, prepareEnvironment: (_, _, _) => throw new InvalidOperationException("模拟准备到此结束"));

        foreach (var rename in new[] { false, true }) {
            var clock = new ScheduleTestClock();
            RunOnboardingScenario(logger, Path.Combine(directory, $"locked-{rename}"), (window, projectDirectory) => {
                CompleteOnboardingStartup(window);
                EndTour(window);
                var project = ProjectOf(window);
                var id = project.ActiveConfigurationId;
                var target = project.CreateConfiguration();
                project.AddItem(PlanItemKind.MaaTask, "RealTask");
                project.SetInputValue("Recipient", "recipient", "target");
                project.RenameConfiguration(target, "目标");
                project.AddSchedulePolicy(target, "工作日");
                var second = project.CreateConfiguration();
                project.AddItem(PlanItemKind.MaaTask, "RealTask");
                project.SetInputValue("Recipient", "recipient", "other");
                project.AddSchedulePolicy(second, "同刻");
                project.ActivateConfiguration(id);
                project.RenameConfiguration(id, "日常");
                project.SetInputValue("Recipient", "recipient", "saved");
                OpenScheduledTask(window);
                window.Activate();
                window.UpdateLayout();
                TextBox editor;
                if (rename) {
                    var row = ConfigurationRows(window).Single(row => row.Id == id);
                    row.SelectButton.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(row.SelectButton), 0, Key.F2) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    editor = row.NameEditor;
                    PumpUntil(() => editor.IsKeyboardFocused, "重命名后应聚焦侧栏名称输入框。");
                } else {
                    editor = ConfigurationDescendants(Named<DependencyObject>(window, "PlanItemsPanel"))
                        .OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Recipient");
                }
                RequireFocus(ReferenceEquals(Keyboard.Focus(editor), editor), "模拟定时触发时用户应仍在编辑相关字段。");
                editor.Text = "changed";
                var failures = new List<string>();
                window.NotificationRequested += (_, n) => failures.Add(n.Title + " / " + n.Message);
                using (File.Open(Path.Combine(projectDirectory, "config", "configurations.json"),
                    FileMode.Open, FileAccess.Read, FileShare.Read)) {
                    clock.Advance(TimeSpan.FromMinutes(1));
                    window.CheckScheduledRunsAsync().GetAwaiter().GetResult();
                    Require(project.ActiveConfigurationId == id && failures.Count == 1 && failures[0].Contains("日常"),
                        "保存当前配置失败时应保留编辑并只提醒一次，同刻的其余配置不能重试。");
                }
                var next = window.TryStartScheduledRunAsync(target);
                PumpUntil(() => next.IsCompleted, "配置恢复可写后，仍在编辑的值应能保存并用于本次启动。");
                Require(next.Result.Disposition == ScheduledRunDisposition.Admitted && (rename
                    ? project.Configurations.Single(c => c.Id == id).Name == "changed"
                    : project.CreateRunStartAttempt(id).Plan.Items.Single().PipelineOverride.GetRawText()
                        .Contains("changed")), "保存恢复后应使用用户当前的编辑值。");
            }, beforeLoad: AddRequiredInput, scheduleClock: clock,
                prepareEnvironment: (_, _, _) => throw new InvalidOperationException("模拟准备结束"));
        }
    }

    private static void OpenScheduledTask(MainWindow window)
    {
        window.UpdateLayout();
        var controls = ConfigurationDescendants(Named<DependencyObject>(window, "PlanItemsPanel")).ToList();
        if (controls.OfType<TextBox>().Any(box => AutomationProperties.GetName(box) == "Recipient")) {
            return;
        }
        var label = ProjectOf(window).SelectedItems.Single(task => task.Name == "RealTask").Label;
        var header = controls.OfType<Button>().Single(b => AutomationProperties.GetName(b).StartsWith(label));
        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
    }
}
