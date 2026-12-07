using System.Windows;
using System.Windows.Input;
using Gui.Runtime;
using Gui.Views;
using Gui.Worker;
using Protocol;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBox = System.Windows.Controls.TextBox;

namespace Gui.Infrastructure;

// #253: a whole-group run locks its group's structure, while the members that are not running stay editable.
internal static partial class SelfTestRunner
{
    private static void VerifyGroupStructureLock(AppLogger logger, string directory)
    {
        // 戊 is ungrouped; 己 is the only member of 小号组, which never runs.
        WithGroupRun(logger, Path.Combine(directory, "run"), f => {
            var window = f.Window;
            var editor = window.TaskPlanEditor;
            var project = f.Project;
            var list = window.Sidebar.ConfigurationList;
            var loose = AddLoose(f);
            var member = project.CreateConfiguration();
            project.RenameConfiguration(member, "己");
            var other = project.CreateConfigurationGroup(member);
            project.RenameConfigurationGroup(other, "小号组");
            ShowConfiguration(window, f.A);
            InvokeOnboarding(window, "RefreshSidebarSchedule");
            window.Sidebar.IsCollapsed = false;
            var configurationCount = project.Configurations.Count;

            ConfigurationSidebarRow Row(Guid id) => ConfigurationRows(window).Single(r => r.Id == id);
            ConfigurationGroupHeader Header(Guid id) =>
                list.Rows.Children.OfType<ConfigurationGroupHeader>().Single(h => h.Id == id);
            Guid[] Members(Guid group) => [.. project.ConfigurationGroups.Single(g => g.Id == group).MemberIds];
            bool Participates(Guid id) => project.Configurations.Single(c => c.Id == id).ParticipatesInGroupRun;
            string? SavedServer(Guid id) => project.Configurations.Single(c => c.Id == id).ExplicitOptions
                .TryGetValue("ServerRange", out var option)
                    ? option.GetProperty("Inputs").GetProperty("server_range").GetString() : null;
            ContextMenu Menu(Guid id)
            {
                var button = Row(id).MenuButton;
                ClickConfigurationButton(button);
                return button.ContextMenu ?? throw new InvalidOperationException("配置菜单未打开。");
            }
            static MenuItem MenuEntry(ContextMenu menu, string name) => menu.Items.OfType<MenuItem>().Single(i => i.Name == name);
            static bool Enabled(ContextMenu menu, string name) => MenuEntry(menu, name).IsEnabled;
            static MenuItem GroupChoice(ContextMenu menu, string group) => MenuEntry(menu, "MoveToConfigurationGroupMenuItem")
                .Items.OfType<MenuItem>().Single(i => i.Header as string == group);
            // Whether any menu item that changes the structure of the group the configuration belongs to is offered.
            static bool StructureEnabled(ContextMenu menu) => Enabled(menu, "DuplicateConfigurationMenuItem")
                || Enabled(menu, "MoveToConfigurationGroupMenuItem") || Enabled(menu, "RemoveFromConfigurationGroupMenuItem")
                || Enabled(menu, "ParticipateInGroupRunMenuItem") || Enabled(menu, "DeleteConfigurationMenuItem");
            void View(Guid id)
            {
                ClickConfiguration(window, id);
                PumpUntil(() => project.ActiveConfigurationId == id, "整组运行中应能切换到任意配置。");
                window.UpdateLayout();
            }
            TextBox ServerInput()
            {
                SetExpandedTask(window, "RealTask");
                InvokeEditor(window, "RenderTaskPlan");
                return ConfigurationDescendants(editor).OfType<TextBox>()
                    .Single(input => System.Windows.Automation.AutomationProperties.GetName(input) == "Server range · Server");
            }
            void EditServer(Guid id, string value, Guid leaveTo)
            {
                View(id);
                var input = ServerInput();
                input.Text = value;
                input.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, input, Row(leaveTo).SelectButton) {
                    RoutedEvent = Keyboard.LostKeyboardFocusEvent
                });
            }
            // The window is never shown, so the list is laid out by hand and positions are read in the list's own coordinates.
            FrameworkElement Element(Guid id)
            {
                for (DependencyObject? node = list.Rows; node is not null && node != list.Parent;
                    node = System.Windows.Media.VisualTreeHelper.GetParent(node)) {
                    (node as UIElement)?.InvalidateMeasure();
                }
                list.Measure(new System.Windows.Size(256, 4000));
                list.Arrange(new Rect(0, 0, 256, 4000));
                return list.Rows.Children.OfType<FrameworkElement>().Single(element =>
                    element is ConfigurationSidebarRow row && row.Id == id
                    || element is ConfigurationGroupHeader header && header.Id == id);
            }
            double At(Guid id, double fraction) => Element(id).TranslatePoint(
                new System.Windows.Point(0, Element(id).ActualHeight * fraction), list.DragFeedback).Y;

            _ = window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0);
            PumpUntil(() => window.CurrentGroupRun is { Index: 0 } && window.RunningConfiguration?.Id == f.A
                && editor.CanChangeConfiguration(), "整组运行第一项后应仍可切换配置。");

            // Menus: nothing in the running group can move, join, leave, change participation or be deleted. Only the
            // running member cannot be renamed.
            var menus = new[] { f.A, f.B, f.C }.Select(id => {
                var opened = Menu(id);
                var result = (structure: StructureEnabled(opened), rename: Enabled(opened, "RenameConfigurationMenuItem"));
                opened.IsOpen = false;
                return result;
            }).ToArray();
            Require(menus.All(m => !m.structure) && !menus[0].rename && menus[1].rename && menus[2].rename,
                "整组运行中，组内成员的复制、移组、移出、参与组运行和删除应不可用，未运行的成员仍可重命名。");
            var menu = Menu(loose);
            Require(!GroupChoice(menu, "日常组").IsEnabled && GroupChoice(menu, "小号组").IsEnabled
                && Enabled(menu, "MoveToConfigurationGroupMenuItem") && Enabled(menu, "DuplicateConfigurationMenuItem")
                && Enabled(menu, "DeleteConfigurationMenuItem"),
                "整组运行中，未分组的配置不能移入运行中的组，但能移入其他组，其余菜单项不受影响。");
            menu.IsOpen = false;
            menu = Menu(member);
            Require(!GroupChoice(menu, "日常组").IsEnabled && Enabled(menu, "RemoveFromConfigurationGroupMenuItem")
                && Enabled(menu, "ParticipateInGroupRunMenuItem") && Enabled(menu, "DuplicateConfigurationMenuItem")
                && Enabled(menu, "DeleteConfigurationMenuItem"), "其他组的成员菜单不应受整组运行影响。");
            menu.IsOpen = false;
            var groupMenu = OpenGroupMenu(Header(f.Group));
            Require(MenuEntry(groupMenu, "RunConfigurationGroupMenuItem").Header as string == "停止整组"
                && Enabled(groupMenu, "RenameConfigurationGroupMenuItem") && !Enabled(groupMenu, "DeleteConfigurationGroupMenuItem"),
                "运行中的组菜单应可重命名、停止，不可删除。");
            groupMenu.IsOpen = false;
            groupMenu = OpenGroupMenu(Header(other));
            Require(Enabled(groupMenu, "RenameConfigurationGroupMenuItem") && Enabled(groupMenu, "DeleteConfigurationGroupMenuItem"),
                "其他组的菜单不应受整组运行影响。");
            groupMenu.IsOpen = false;
            Require(!Header(f.Group).AddButton.IsEnabled && Header(other).AddButton.IsEnabled,
                "运行中的组不能再新建成员，其他组可以。");
            ClickConfigurationButton(Header(f.Group).AddButton);
            Require(Header(f.Group).AddButton.ContextMenu is null && window.CurrentGroupRun is not null,
                "即使点到了新建按钮，也不应为运行中的组打开新建菜单。");

            // The editing methods refuse by themselves, because a menu opened earlier is not rebuilt.
            Guid[] before = [f.A, f.B, f.C];
            Require(!editor.MoveConfigurationToGroup(loose, f.Group) && !editor.MoveConfigurationToGroup(f.C, null)
                && !editor.MoveConfigurationToGroup(f.C, f.Group, 0) && !editor.MoveConfigurationToGroup(f.C, other)
                && !editor.MoveConfigurationToGroup(member, f.Group)
                && !editor.SetParticipatesInGroupRun(f.B, true) && !editor.SetParticipatesInGroupRun(f.C, false)
                && !editor.DuplicateConfiguration(f.C) && !editor.CreateEmptyConfiguration(f.Group)
                && editor.CreateConfigurationGroup(f.C) is null && !editor.DeleteConfigurationGroup(f.Group),
                "整组运行中，编辑方法应拒绝改变该组的结构。");
            editor.DeleteConfiguration(f.C);
            editor.DeleteConfiguration(f.B);
            Require(Members(f.Group).SequenceEqual(before) && Members(other).SequenceEqual([member])
                && !Participates(f.B) && Participates(f.C) && project.Configurations.Count == configurationCount
                && project.ConfigurationGroups.Count == 2, "被拒绝的编辑不应改变任何配置或组。");

            // The sidebar itself refuses to start dragging a member of the running group and to accept a drop into it.
            Require(list.InRunningGroup(Row(f.A)) && list.InRunningGroup(Row(f.C)) && !list.InRunningGroup(Row(loose))
                && !list.InRunningGroup(Row(member)), "运行中组的成员不应能开始拖动，其他配置可以。");
            Require(!list.CanDropAt(At(f.Group, 0.5)) && !list.CanDropAt(At(f.A, 0.25)) && !list.CanDropAt(At(f.C, 0.75))
                && list.CanDropAt(At(other, 0.5)) && list.CanDropAt(At(loose, 0.25)),
                "不应能拖放到运行中的组，其他组和未分组仍可。");
            // Dropping reaches the same methods through the sidebar's drop.
            list.DropAt(loose, false, At(f.Group, 0.5));
            list.DropAt(f.C, false, At(f.A, 0.25));
            list.DropAt(f.C, false, At(other, 0.5));
            list.DropAt(f.A, false, At(loose, 0.25));
            Require(Members(f.Group).SequenceEqual(before) && Members(other).SequenceEqual([member]),
                "拖放不应把配置移入、移出或在运行中的组内排序。");
            list.DropAt(loose, false, At(other, 0.5));
            Require(Members(other).SequenceEqual([member, loose]) && Members(f.Group).SequenceEqual(before),
                "其他组仍可拖入配置。");
            Require(editor.SetParticipatesInGroupRun(member, false) && !Participates(member)
                && editor.SetParticipatesInGroupRun(member, true) && editor.MoveConfigurationToGroup(loose, null)
                && Members(other).SequenceEqual([member]), "其他组的成员应仍可改参与组运行、移出组。");

            // The group can be renamed, and a member that has not run can be edited and is read when its turn comes.
            Require(editor.RenameConfigurationGroup(f.Group, "早班组", unattended: true)
                && Header(f.Group).NameLabel.Text == "早班组", "整组运行中应可重命名该组。");
            Require(editor.RenameConfigurationGroup(f.Group, "日常组", unattended: true), "应能改回组名。");
            var aServer = SavedServer(f.A);
            EditServer(f.C, "303", f.A);
            View(f.A);
            Require(SavedServer(f.C) == "303" && SavedServer(f.A) == aServer && !ConfigurationEditable(window)
                && LockText(window) == "任务运行中，配置已锁定", "还没轮到的成员应可编辑，正在运行的成员只读。");

            FinishGroupMember(f, a, RunState.Succeeded);
            var third = AcceptGroupMember(f, 1);
            RequireServerRange(third.Run, "303");
            PumpUntil(() => window.CurrentGroupRun is { Index: 1 } && window.RunningConfiguration?.Id == f.C
                && editor.CanChangeConfiguration(), "第二项运行后应可切换配置。");
            Require(window.CurrentGroupRun!.GroupId == f.Group, "第二项仍属于整组运行。");

            // 甲 has run and may be edited; 丙 is read-only, and the structure stays locked until the group ends.
            EditServer(f.A, "404", f.C);
            Require(ConfigurationEditable(window) && SavedServer(f.A) == "404", "已跑完的成员应可编辑。");
            View(f.C);
            Require(!ConfigurationEditable(window) && SavedServer(f.C) == "303", "正在运行的成员应只读。");
            menu = Menu(f.A);
            Require(!StructureEnabled(menu) && Enabled(menu, "RenameConfigurationMenuItem"),
                "整组运行到后面的成员时，已跑完成员的结构菜单仍应不可用，重命名可用。");
            menu.IsOpen = false;
            Require(!editor.MoveConfigurationToGroup(loose, f.Group) && !editor.SetParticipatesInGroupRun(f.A, false),
                "整组运行到后面的成员时，编辑方法仍应拒绝改变该组的结构。");

            FinishGroupMember(f, third, RunState.Succeeded);
            PumpUntil(() => window.CurrentGroupRun is null && window.RunningConfiguration is null
                && editor.CanChangeConfiguration(), "最后一项结束后整组应结束并可编辑。");
            menu = Menu(f.C);
            Require(Enabled(menu, "DuplicateConfigurationMenuItem") && Enabled(menu, "MoveToConfigurationGroupMenuItem")
                && Enabled(menu, "RemoveFromConfigurationGroupMenuItem") && Enabled(menu, "ParticipateInGroupRunMenuItem")
                && Enabled(menu, "DeleteConfigurationMenuItem"), "整组运行结束后成员菜单应全部可用。");
            menu.IsOpen = false;
            groupMenu = OpenGroupMenu(Header(f.Group));
            Require(Enabled(groupMenu, "DeleteConfigurationGroupMenuItem"), "整组运行结束后应可删除组。");
            groupMenu.IsOpen = false;
            Require(Header(f.Group).AddButton.IsEnabled && editor.SetParticipatesInGroupRun(f.B, true) && Participates(f.B)
                && editor.MoveConfigurationToGroup(loose, f.Group) && Members(f.Group).SequenceEqual([.. before, loose]),
                "整组运行结束后组结构应恢复可编辑。");
        });

        // Stopping the group gives the structure back once the stopped member has ended.
        WithGroupRun(logger, Path.Combine(directory, "stop"), f => {
            var window = f.Window;
            var loose = AddLoose(f);
            _ = window.TryStartGroupRunAsync(f.Group, GroupRunMode.Manual);
            var a = AcceptGroupMember(f, 0);
            PumpUntil(() => HeaderShows(window, "StopPlanButton", enabled: true), "A 运行中应可停止。");
            Require(!window.TaskPlanEditor.MoveConfigurationToGroup(loose, f.Group), "整组运行中不应移入运行中的组。");
            var header = window.Sidebar.ConfigurationList.Rows.Children.OfType<ConfigurationGroupHeader>().Single();
            var stopped = Task.Run(async () => {
                var stop = await WorkerCoordinatorSelfTest.ReadRequestAsync(a.Pipe, ProtocolOperations.RunStop, f.Token);
                await a.Pipe.WriteAsync(WireEnvelope.Response(stop.Operation, stop.RequestId!.Value,
                    new RunStopResponse("stop_requested")), f.Token);
            });
            ClickConfigurationButton(header.RunButton);
            PumpUntil(() => stopped.IsCompleted, "停止整组应停止当前项。");
            stopped.GetAwaiter().GetResult();
            FinishGroupMember(f, a, RunState.Cancelled);
            PumpUntil(() => window.CurrentGroupRun is null && window.RunningConfiguration is null
                && window.TaskPlanEditor.CanChangeConfiguration(), "当前项停止后整组应结束并可编辑。");
            Require(window.TaskPlanEditor.MoveConfigurationToGroup(loose, f.Group) && header.AddButton.IsEnabled,
                "停止整组后组结构应恢复可编辑。");
        });
    }
}
