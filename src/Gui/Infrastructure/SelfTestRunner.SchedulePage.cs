using System.Reflection;
using System.Windows;
using Gui.Views;
using ProjectModel;
using Protocol;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    // The schedule page edits one configuration's policies on a shared week timeline and saves each change at once.
    private static void VerifySchedulePage(AppLogger logger, string directory)
    {
        var clock = new ScheduleTestClock();
        clock.Advance(new TimeSpan(2, 6, 0, 18)); // Wednesday 2026-11-18 14:00 in China Standard Time.
        WithRuntimeControlWindow(logger, directory, window => {
            var project = ProjectOf(window);
            var daily = project.ActiveConfigurationId;
            var workdays = project.AddSchedulePolicy(daily, "工作日早晚");
            project.UpdateSchedulePolicy(daily, workdays with { Times = [new(8, 0), new(20, 0)] });
            var empty = project.CreateConfiguration();
            var evening = project.AddSchedulePolicy(empty, "晚间");
            project.UpdateSchedulePolicy(empty, evening with { Times = [new(20, 0)] });
            project.ActivateConfiguration(daily);

            ClickOnboarding(window, "ScheduleNavigationItem");
            var view = (ScheduleView)window.FindName("ScheduleView");
            Require(view.IsVisible && !((UIElement)window.FindName("HomeView")).IsVisible
                && Named<RailItem>(window, "ScheduleNavigationItem").IsActive,
                "点击定时应切换到定时页。");
            var preview = (SchedulePreview)Field(view, "_preview")!;
            var b = project.Configurations.Single(c => c.Id == empty);
            Require(preview.NextRun is { Winner.Id: var winner, Time: var at } && winner == daily
                && at == new DateTime(2026, 11, 18, 20, 0, 0), "下次运行应是今天 20:00 的可运行配置。");
            Require(preview.ListState(b.Id).Outcome == ScheduleOutcome.Invalid
                && preview.Issues(preview.Target(b.Id)!, b.SchedulePolicies[0]).Any(issue => issue.Error),
                "无法运行的配置应在列表和编辑区预告，原因来自开始任务的校验。");
            project.ActivateConfiguration(empty);
            project.AddItem(PlanItemKind.MaaTask, project.Tasks[0].Name);
            project.ActivateConfiguration(daily);
            view.Refresh();
            preview = (SchedulePreview)Field(view, "_preview")!;
            b = project.Configurations.Single(c => c.Id == empty);
            Require(preview.ListState(b.Id).Outcome == ScheduleOutcome.Skip
                && preview.Issues(preview.Target(b.Id)!, b.SchedulePolicies[0]).Any(issue => !issue.Error),
                "同时到点、排在后面的配置应在列表和编辑区预告跳过。");
            var activePin = view.Timeline.Pins.First(pin => pin.Role == TimelinePinRole.Active && pin.Time == new TimeOnly(20, 0));
            var otherPin = view.Timeline.Pins.Single(pin => pin.TargetId == empty && pin.Day == activePin.Day);
            var timelineFlags = BindingFlags.Instance | BindingFlags.NonPublic;
            var pinPoint = (System.Windows.Point)typeof(ScheduleTimeline).GetMethod("PinPoint", timelineFlags)!
                .Invoke(view.Timeline, [otherPin])!;
            var hit = typeof(ScheduleTimeline).GetMethod("HitPin", timelineFlags)!.Invoke(view.Timeline, [pinPoint]);
            Require(Equals(hit, activePin), "重叠时间点应优先响应当前定时的拖动和双击。");
            var configuration = Named<System.Windows.Controls.Button>(view, "ConfigurationPicker");
            view.Measure(new System.Windows.Size(1000, 2000));
            view.Arrange(new Rect(0, 0, 1000, 2000));
            Require(configuration.ActualWidth < 300, "配置下拉按钮应按内容宽度显示，而不是铺满整行。");
            configuration.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var configurations = configuration.ContextMenu;
            Require(configurations is { IsOpen: true } && configurations.Items.Count == 2,
                "配置菜单应能打开并列出每份配置。");
            configurations!.IsOpen = false;

            Policies(project, daily, out var policy);
            Call(view, "Timeline_EmptyClicked", DayOfWeek.Wednesday, new TimeOnly(21, 0));
            Require(Policies(project, daily, out policy).Count == 1 && !policy.Times.Contains(new(21, 0)),
                "在当前定时包含的星期点击空白处，应先询问范围而不是直接改动。");
            ChooseScope(view, 2);
            Require(Policies(project, daily, out policy).Count == 1 && policy.Times.Contains(new(21, 0)),
                "选择勾选的星期都加，应把时间加入这条定时。");
            Call(view, "Timeline_EmptyClicked", DayOfWeek.Saturday, new TimeOnly(10, 0));
            var added = Policies(project, daily, out _).Single(p => p.Id != policy.Id);
            Require(added.Days.SequenceEqual([DayOfWeek.Saturday]) && added.Times.SequenceEqual([new TimeOnly(10, 0)]),
                "在当前定时不包含的星期点击，应新建一条只含该时间的定时。");

            var pin = (Func<Guid, TimeOnly, TimelinePin>)((id, time) => view.Timeline.Pins.First(p =>
                p.PolicyId == id && p.Time == time));
            Call(view, "Timeline_PinClicked", pin(policy.Id, new(21, 0)));
            Call(view, "Timeline_PinMoved", pin(policy.Id, new(21, 0)), new TimeOnly(21, 5));
            Require(Policies(project, daily, out policy).Count == 2 && policy.Times.Contains(new(21, 5))
                && !policy.Times.Contains(new(21, 0)), "拖动时间点应改成新时间。");
            ((System.Windows.Controls.TextBox)Field(view, "_timeEditor")!).Text = "21:07";
            Call(view, "CommitSelectedTime");
            Require(Policies(project, daily, out policy).Count == 2 && policy.Times.Contains(new(21, 7)),
                "精确时间应可改到任意分钟。");
            view.PolicyName.Text = "  ";
            Call(view, "CommitName");
            Require(Policies(project, daily, out policy).Count == 2 && policy.Name == "工作日早晚"
                && view.PolicyName.Text == "工作日早晚", "清空名称后离开输入框应恢复原名称。");
            Call(view, "Timeline_DayClicked", DayOfWeek.Monday);
            Require(Policies(project, daily, out policy).Count == 2 && !policy.Days.Contains(DayOfWeek.Monday),
                "点击星期应把这一天移出当前定时。");
            Call(view, "Timeline_PinDoubleClicked", view.Timeline.Pins.First(p => p.PolicyId == policy.Id
                && p.Day == DayOfWeek.Wednesday && p.Time == new TimeOnly(8, 0)));
            ChooseScope(view, 1);
            var split = Policies(project, daily, out policy);
            Require(!policy.Days.Contains(DayOfWeek.Wednesday) && policy.Times.Contains(new(8, 0))
                && split.Any(p => p.Days.SequenceEqual([DayOfWeek.Wednesday]) && !p.Times.Contains(new(8, 0))
                    && p.Times.Contains(new(20, 0))),
                "双击删除时只删周三，应把周三拆成一条不含该时间的定时，其他星期不变。");

            Call(view, "Timeline_PinClicked", view.Timeline.Pins.First(p => p.TargetId == empty));
            Require(view.Timeline.Pins.Where(p => p.Role != TimelinePinRole.Other).All(p => p.TargetId == empty),
                "点击其他配置的时间点应切换到该配置。");
            VerifyGroupSchedules(window, view, project, daily, empty);
            var header = Named<ShellHeader>(window, "Header");
            var status = Named<System.Windows.Controls.Button>(header, "ScheduleStatusLink");
            Require(status.IsVisible && status.IsEnabled, "定时页眉应显示可用的桌面分身状态入口。");
            status.RaiseEvent(
                new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Require(((UIElement)window.FindName("HomeView")).IsVisible && !view.IsVisible && !status.IsVisible,
                "点击定时页眉的状态入口应回到首页。");
        }, scheduleClock: clock);

        // A group is edited like a configuration and decides same-minute conflicts at its title's sidebar position.
        static void VerifyGroupSchedules(MainWindow window, ScheduleView view, ProjectPlanModule project, Guid daily,
            Guid member)
        {
            var third = project.CreateConfiguration();
            project.AddItem(PlanItemKind.MaaTask, project.Tasks[0].Name);
            foreach (var (id, days) in new[] { (daily, new[] { DayOfWeek.Wednesday, DayOfWeek.Thursday }),
                (third, [DayOfWeek.Wednesday]) }) {
                var afternoon = project.AddSchedulePolicy(id, "午后");
                project.UpdateSchedulePolicy(id, afternoon with { Days = days, Times = [new(15, 0)] });
            }
            var group = project.CreateConfigurationGroup(member);
            project.RenameConfigurationGroup(group, "小号");
            project.ActivateConfiguration(daily);
            Call(window, "RefreshSidebarSchedule");
            void ChooseGroupMenuItem(string name)
            {
                var header = window.Sidebar.ConfigurationList.Rows.Children.OfType<ConfigurationGroupHeader>().Single();
                using (var source = new System.Windows.Interop.HwndSource(new("schedule-group"))) {
                    header.ToggleButton.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                        System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Apps) {
                        RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent
                    });
                }
                var groupMenu = header.ToggleButton.ContextMenu!;
                InvokeConfigurationMenuItem(groupMenu.Items.OfType<System.Windows.Controls.MenuItem>()
                    .Single(item => item.Name == name));
                groupMenu.IsOpen = false;
            }
            ChooseGroupMenuItem("ScheduleConfigurationGroupMenuItem");
            Require(view.IsVisible && view.ConfigurationName.Text == "小号", "组右键「设置定时」应打开定时页并选中该组。");

            Call(view, "Timeline_EmptyClicked", DayOfWeek.Wednesday, new TimeOnly(15, 0));
            var groupPolicy = project.GetSchedulePolicies(group).Single();
            Require(Named<System.Windows.Controls.TextBlock>(window.Sidebar, "ScheduleNextRunText").Text == "今天 15:00"
                && view.NextRunDetail.Text.Contains("小号"), "侧边栏「定时」项和页首的下次运行应包含组的定时。");
            groupPolicy = groupPolicy with { Days = [DayOfWeek.Wednesday, DayOfWeek.Thursday] };
            project.UpdateSchedulePolicy(group, groupPolicy);
            view.Refresh();
            var preview = (SchedulePreview)Field(view, "_preview")!;
            string Name(Guid id) => project.Configurations.Single(c => c.Id == id).Name;
            Require(preview.Issues(preview.Target(group)!, groupPolicy).Select(issue => issue.Text)
                    .SequenceEqual([$"周三 15:00 同时到点的「{Name(daily)}」「{Name(third)}」将跳过。",
                        $"周四 15:00 同时到点的「{Name(daily)}」将跳过。"]),
                "同一时刻被跳过的对象相同的星期合成一条，不同的分行；组按标题位置排在未分组配置前。");
            var dailyPolicy = project.GetSchedulePolicies(daily).Single(p => p.Name == "午后");
            Require(preview.Issues(preview.Target(daily)!, dailyPolicy)
                    .Any(issue => issue.Text == "周三、四 15:00 与「小号」同时到点，本配置将跳过。"),
                "被跳过的配置应说明与哪个组同时到点。");
            var thirdPolicy = project.GetSchedulePolicies(third).Single(p => p.Name == "午后");
            project.UpdateSchedulePolicy(third, thirdPolicy with { Days = [DayOfWeek.Thursday] });
            view.Refresh();
            preview = (SchedulePreview)Field(view, "_preview")!;
            Require(preview.ConflictSummary(preview.Target(group)!, groupPolicy)
                    == $"「{Name(daily)}」「{Name(third)}」15:00 将跳过",
                "折叠摘要应列出该时刻所有星期里被跳过的对象。");
            project.UpdateSchedulePolicy(third, thirdPolicy);
            view.Refresh();
            preview = (SchedulePreview)Field(view, "_preview")!;
            Require(view.Timeline.Pins.Where(pin => pin.TargetId == group).All(pin => pin.Role != TimelinePinRole.Other)
                && view.Timeline.Pins.Where(pin => pin.TargetId != group).All(pin => pin.Role == TimelinePinRole.Other),
                "时间轴应把选中组的定时标为当前选中，其余为其他。");
            Require(((System.Windows.Controls.Panel)view.KeyCurrent.Parent).Children
                    .OfType<System.Windows.Controls.TextBlock>().Select(text => text.Text)
                    .SequenceEqual(["当前选中", "其他", "已停用", "现在"]),
                "图例只区分当前选中、其他和已停用。");

            var picker = Named<System.Windows.Controls.Button>(view, "ConfigurationPicker");
            picker.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var items = picker.ContextMenu!.Items.Cast<object>().ToArray();
            var menuItems = items.OfType<System.Windows.Controls.MenuItem>().ToArray();
            Require(items.Length == 5 && items[2] is System.Windows.Controls.Separator
                && menuItems.Select(item => item.Header).SequenceEqual(["小号", Name(member), Name(daily), Name(third)])
                && menuItems[0].Icon is not null && menuItems[1].Icon is null
                && menuItems[1].Padding.Left > menuItems[0].Padding.Left
                && Equals(menuItems[0].Tag, "今天 15:00") && Equals(menuItems[2].Tag, "今天 15:00 将跳过"),
                "下拉应按侧边栏排列组（带图标）、缩进的成员、分隔线和未分组配置，并显示下次运行或将跳过。");
            picker.ContextMenu.IsOpen = false;

            project.MoveConfigurationToGroup(member, null);
            view.Refresh();
            preview = (SchedulePreview)Field(view, "_preview")!;
            Require(preview.NextRun is { Winner.Id: var winner } && winner == daily
                && preview.ListState(group).Outcome == ScheduleOutcome.Invalid
                && preview.Issues(preview.Target(group)!, groupPolicy) is var groupIssues
                && groupIssues.Any(issue => issue.Error) && groupIssues.All(issue => !issue.Text.Contains("将跳过")),
                "没有成员可运行的组不获准，同一时刻由后面的配置运行；组只提示无法运行，不再说将跳过。");

            ChooseGroupMenuItem("DeleteConfigurationGroupMenuItem");
            Require(project.ConfigurationGroups.Count == 0 && view.ConfigurationName.Text != "小号",
                "在定时页选中的组被删除后，定时页应立即改选其他对象。");
            picker.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Require(picker.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().All(item => !Equals(item.Header, "小号")),
                "删除组后下拉不应再列出该组。");
            picker.ContextMenu.IsOpen = false;

            // Leaving a group puts the configuration first among the ungrouped, ahead of one due at the same minute.
            project.CreateConfigurationGroup(member);
            var memberPolicy = project.AddSchedulePolicy(member, "傍晚");
            project.UpdateSchedulePolicy(member, memberPolicy with { Days = [DayOfWeek.Wednesday], Times = [new(16, 0)] });
            project.UpdateSchedulePolicy(daily, dailyPolicy with { Times = [new(15, 0), new(16, 0)] });
            Call(window, "RefreshSidebarSchedule");
            var memberMenuButton = ConfigurationRows(window).Single(row => row.Id == member).MenuButton;
            ClickConfigurationButton(memberMenuButton);
            var memberMenu = memberMenuButton.ContextMenu!;
            InvokeConfigurationMenuItem(memberMenu.Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => item.Name == "RemoveFromConfigurationGroupMenuItem"));
            memberMenu.IsOpen = false;
            preview = (SchedulePreview)Field(view, "_preview")!;
            Require(preview.WinnerAt(DayOfWeek.Wednesday, new(16, 0))?.Id == member,
                "移出组的配置排到未分组最前后，定时页应按新顺序判定同一时刻谁运行。");
        }

        static IReadOnlyList<SchedulePolicy> Policies(ProjectPlanModule project, Guid id, out SchedulePolicy first)
        {
            var policies = project.GetSchedulePolicies(id);
            first = policies[0];
            return policies;
        }

        static void ChooseScope(ScheduleView view, int index)
        {
            var menu = (System.Windows.Controls.ContextMenu)Field(view, "_scopeMenu")!;
            ((System.Windows.Controls.MenuItem)menu.Items[index]).RaiseEvent(
                new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            menu.IsOpen = false;
        }

        static object? Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

        static void Call(object target, string name, params object[] arguments) =>
            target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, arguments);
    }
}
