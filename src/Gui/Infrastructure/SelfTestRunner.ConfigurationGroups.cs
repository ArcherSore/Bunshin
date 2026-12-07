using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Gui.Views;
using ProjectModel;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    private static void CheckSidebarGroupActions(MainWindow window, ProjectPlanModule project)
    {
        var list = window.Sidebar.ConfigurationList;
        var rows = list.Rows.Children;
        var active = project.ActiveConfigurationId;
        var loose = project.Configurations.Single(c => c.Id != active).Id;
        using var source = new HwndSource(new HwndSourceParameters("sidebar-groups"));
        void Press(UIElement element, Key key) =>
            element.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
        Require(rows.Count == 2 && rows.OfType<ConfigurationSidebarRow>().Count() == 2,
            "没有组时只显示配置行。");
        window.MoveSidebarConfiguration(loose, 0);
        ClickConfigurationButton(window.Sidebar.NewGroupButton);
        var header = rows.OfType<ConfigurationGroupHeader>().Single();
        Require(project.ConfigurationGroups.Single().MemberIds.Count == 0 && rows[0] == header
            && header.NameEditor.Visibility == Visibility.Visible, "新建空组应排在顶部并进入重命名。");
        void KeepsExpandedTask(Action change, string message)
        {
            SetExpandedTask(window, "RealTask");
            change();
            Require(Equals(EditorField("_expandedTask").GetValue(window.TaskPlanEditor),
                (Protocol.PlanItemKind.MaaTask, "RealTask")), message);
        }
        header.NameEditor.Text = "早班";
        KeepsExpandedTask(() => Press(header.NameEditor, Key.Enter), "改组名不应收起当前任务的参数面板。");
        Press(header.ToggleButton, Key.F2);
        Require(header.NameEditor.Visibility == Visibility.Visible, "F2 应打开组名编辑器。");
        header.NameEditor.Text = "  ";
        Require(window.TaskPlanEditor.CommitFocusedConfigurationInput(unattended: true)
            && project.ConfigurationGroups.Single().Name == "早班" && header.NameEditor.Visibility == Visibility.Collapsed,
            "空白组名与空白配置名一样放弃修改，不得阻塞定时前的提交。");
        Press(header.ToggleButton, Key.F2);
        header.NameEditor.Text = "取消";
        Press(header.NameEditor, Key.Escape);
        Require(project.ConfigurationGroups.Single().Name == "早班" && header.NameEditor.Visibility == Visibility.Collapsed,
            "Enter 保存的新组名应在取消下一次编辑后保留。");

        RailItem SelectButton(Guid id) => ConfigurationRows(window).Single(row => row.Id == id).SelectButton;
        ContextMenu OpenMenu(Guid id)
        {
            var button = ConfigurationRows(window).Single(row => row.Id == id).MenuButton;
            ClickConfigurationButton(button);
            return button.ContextMenu!;
        }
        static MenuItem Item(ItemsControl parent, string name) =>
            parent.Items.OfType<MenuItem>().Single(item => item.Name == name);
        var menu = OpenMenu(active);
        KeepsExpandedTask(() => InvokeConfigurationMenuItem(
            Item(menu, "MoveToConfigurationGroupMenuItem").Items.OfType<MenuItem>().First()),
            "移动配置进组不应收起当前任务的参数面板。");
        menu.IsOpen = false;
        list.Rows.Measure(new System.Windows.Size(256, double.PositiveInfinity));
        list.Rows.Arrange(new Rect(0, 0, 256, list.Rows.DesiredSize.Height));
        Require(rows[0] == header && rows[1] is ConfigurationSidebarRow member && member.Id == active
            && rows[2] is System.Windows.Controls.TextBlock && rows[3] is ConfigurationSidebarRow ungrouped
            && ungrouped.Id == loose && Math.Abs(member.TranslatePoint(default, list.Rows).X
                - ungrouped.TranslatePoint(default, list.Rows).X) <= PixelTolerance,
            "组标题、成员（与未分组配置左对齐，不缩进）、未分组标题和未分组配置应依次显示。");
        Press(SelectButton(active), Key.End);
        Require(project.ActiveConfigurationId == loose, "End 应越过未分组标题到最后的配置。");
        Press(SelectButton(loose), Key.Up);
        Require(project.ActiveConfigurationId == active, "向上应越过标题到上一份可见配置。");
        ClickConfigurationButton(header.ToggleButton);
        Require(ConfigurationRows(window).Select(row => row.Id).SequenceEqual([active, loose]),
            "折叠组应在组标题下保留当前选中的成员。");
        Press(SelectButton(loose), Key.Home);
        Require(project.ActiveConfigurationId == active, "Home 应落到折叠组中选中的成员。");
        Press(SelectButton(active), Key.Down);
        Require(project.ActiveConfigurationId == loose && ConfigurationRows(window).Single().Id == loose,
            "选中别的配置后，折叠组应隐藏原来选中的成员。");
        window.SetPendingOperation(PendingOperation.PreparingEnvironment);
        Press(header.ToggleButton, Key.Apps);
        Require(!window.Sidebar.NewGroupButton.IsEnabled && header.ToggleButton.ContextMenu is null
            && ConfigurationRows(window).Single().Id == loose, "准备环境时不可新建或管理组。");
        ClickConfigurationButton(header.ToggleButton);
        Require(ConfigurationRows(window).First().Id == active, "锁定时仍应能展开组。");
        window.SetPendingOperation(PendingOperation.None);
        ClickConfiguration(window, active);

        menu = OpenMenu(active);
        var move = Item(menu, "MoveToConfigurationGroupMenuItem");
        Require(!move.Items.OfType<MenuItem>().First().IsEnabled && move.Items.OfType<MenuItem>().First().IsChecked,
            "当前配置组在移动菜单中应勾选且禁用。");
        InvokeConfigurationMenuItem(Item(move, "CreateConfigurationGroupMenuItem"));
        menu.IsOpen = false;
        var other = rows.OfType<ConfigurationGroupHeader>().Last();
        Require(other.NameEditor.Visibility == Visibility.Visible && project.ConfigurationGroups.Last().MemberIds.SequenceEqual([active]),
            "通过配置菜单新建组应移入成员并开始编辑组名。");
        Press(other.NameEditor, Key.Escape);
        menu = OpenMenu(active);
        InvokeConfigurationMenuItem(Item(menu, "RemoveFromConfigurationGroupMenuItem"));
        menu.IsOpen = false;
        Require(ConfigurationRows(window).Select(row => row.Id).SequenceEqual([active, loose])
            && project.ConfigurationGroups.All(g => g.MemberIds.Count == 0), "移出配置应放回未分组最前。");

        Press(other.ToggleButton, Key.Apps);
        menu = other.ToggleButton.ContextMenu!;
        InvokeConfigurationMenuItem(Item(menu, "RenameConfigurationGroupMenuItem"));
        menu.IsOpen = false;
        Require(other.NameEditor.Visibility == Visibility.Visible, "组菜单应能启动重命名。");
        Press(other.NameEditor, Key.Escape);
        CreateEmptyConfigurationFromSidebar(window);
        var third = project.ActiveConfigurationId;
        foreach (var memberId in new[] { third, loose }) {
            menu = OpenMenu(memberId);
            InvokeConfigurationMenuItem(Item(menu, "MoveToConfigurationGroupMenuItem").Items.OfType<MenuItem>().ElementAt(1));
            menu.IsOpen = false;
        }
        ClickConfiguration(window, active);
        Press(other.ToggleButton, Key.Apps);
        menu = other.ToggleButton.ContextMenu!;
        InvokeConfigurationMenuItem(Item(menu, "DeleteConfigurationGroupMenuItem"));
        menu.IsOpen = false;
        Require(rows.OfType<ConfigurationGroupHeader>().Single() == header
            && ConfigurationRows(window).Select(row => row.Id).SequenceEqual([third, loose, active]),
            "删除组应立即依成员顺序将全部配置放到未分组最前。");

        ClickConfigurationButton(header.ToggleButton);
        menu = OpenMenu(active);
        InvokeConfigurationMenuItem(Item(menu, "MoveToConfigurationGroupMenuItem").Items.OfType<MenuItem>().First());
        menu.IsOpen = false;
        Require(ConfigurationRows(window).First().Id == active, "移入折叠组应展开并显示成员。");
        ClickConfigurationButton(header.ToggleButton);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint hwnd, int message, nint wParam, nint lParam);

    private static void CheckSidebarGroupFocus(MainWindow window)
    {
        var project = ProjectOf(window);
        project.CreateConfigurationGroup();
        SetExpandedTask(window, "RealTask");
        InvokeEditor(window, "RenderTaskPlan");
        window.Sidebar.IsCollapsed = false;
        window.UpdateLayout();
        var header = window.Sidebar.ConfigurationList.Rows.Children.OfType<ConfigurationGroupHeader>().Single();
        var source = (HwndSource)PresentationSource.FromVisual(window)!;
        const int mouseMove = 0x0200, mouseDown = 0x0201, mouseUp = 0x0202, mouseLeave = 0x02A3;
        const int keyDown = 0x0100, keyUp = 0x0101;
        void Press(Key key)
        {
            var vk = KeyInterop.VirtualKeyFromKey(key);
            SendMessageW(source.Handle, keyDown, vk, 0);
            SendMessageW(source.Handle, keyUp, vk, 0);
        }

        // Direct mouse input to the off-screen window without moving the desktop pointer.
        void ClickAndLeave(System.Windows.Controls.Button button)
        {
            var center = new System.Windows.Point(button.ActualWidth / 2, button.ActualHeight / 2);
            var pixel = source.CompositionTarget.TransformToDevice.Transform(button.TranslatePoint(center, window));
            var location = ((int)pixel.Y << 16) | (int)pixel.X;
            button.CaptureMouse();
            SendMessageW(source.Handle, mouseMove, 0, location);
            Require(header.IsMouseOver && header.RunButton.Opacity == 1 && header.AddButton.Opacity == 1,
                "悬停组标题应显示运行和新建按钮。");
            SendMessageW(source.Handle, mouseDown, 1, location);
            SendMessageW(source.Handle, mouseUp, 0, location);
            button.ReleaseMouseCapture();
            SendMessageW(source.Handle, mouseLeave, 0, 0);
        }

        window.Activate();
        RequireFocus(ConfigurationRows(window).Single().SelectButton.Focus(), "点击组标题前应能聚焦组外的配置。");
        ClickAndLeave(header.ToggleButton);
        RequireFocus(header.ToggleButton.IsKeyboardFocused, "鼠标点击组标题应将键盘焦点从配置行移到组标题。");
        Require(!header.IsMouseOver && header.RunButton.Opacity == 0 && header.AddButton.Opacity == 0,
            "鼠标移开后组标题应保留焦点并隐藏两个操作按钮。");
        Press(Key.F2);
        PumpUntilFocus(() => header.NameEditor.IsKeyboardFocused, "点击组标题后按 F2 应编辑组名。");
        Press(Key.Escape);

        var server = ConfigurationDescendants(window.TaskPlanEditor).OfType<System.Windows.Controls.TextBox>()
            .Single(input => System.Windows.Automation.AutomationProperties.GetName(input) == "Server range · Server");
        RequireFocus(server.Focus(), "应能聚焦任务选项输入框。");
        var saved = server.Text;
        server.Text = "978-,";
        ClickAndLeave(header.AddButton);
        RequireFocus(server.IsKeyboardFocused, "非法选项应阻止点击组内新建按钮并保留输入焦点。");
        Press(Key.Escape);
        Require(server.Text == saved, "Esc 应恢复有效的选项值。");
        ClickAndLeave(header.ToggleButton);
        Press(Key.Tab);
        RequireFocus(header.AddButton.IsKeyboardFocused, "点击被拦截后，从空组标题按 Tab 仍应能到达新建按钮。");
        Require(header.AddButton.Opacity == 1 && header.RunButton.Opacity == 1, "键盘导航进入组标题应显示两个操作按钮。");
    }

    // The window is never shown, so the list is laid out by hand and positions are read in the list's own coordinates.
    private static void VerifySidebarGroupArrangement(AppLogger logger, string testDirectory, string projectDirectory)
    {
        var project = ProjectPlanModule.Open(projectDirectory, Path.Combine(testDirectory, "sidebar-arrange.json"));
        var preferences = Path.Combine(testDirectory, "sidebar-arrange-preferences");
        var a = project.ActiveConfigurationId;
        var b = project.CreateConfiguration();
        var c = project.CreateConfiguration();
        var early = project.CreateConfigurationGroup();
        var late = project.CreateConfigurationGroup();
        project.ActivateConfiguration(a);
        Guid[] expected = [];
        WithPlanWindow(logger, testDirectory, project, (window, _) => {
            InvokeEditor(window, "RenderTaskPlan");
            window.Sidebar.IsCollapsed = false;
            var list = window.Sidebar.ConfigurationList;
            Guid[] Display()
            {
                // Without a presentation source a change doesn't mark the ancestors, so they are marked by hand.
                for (System.Windows.DependencyObject? node = list.Rows; node is not null && node != list.Parent;
                    node = System.Windows.Media.VisualTreeHelper.GetParent(node)) {
                    (node as System.Windows.UIElement)?.InvalidateMeasure();
                }
                list.Measure(new System.Windows.Size(256, 4000));
                list.Arrange(new System.Windows.Rect(0, 0, 256, 4000));
                return [.. list.Rows.Children.OfType<System.Windows.FrameworkElement>().Select(element => element switch {
                    Views.ConfigurationSidebarRow row => row.Id,
                    Views.ConfigurationGroupHeader header => header.Id,
                    _ => Guid.Empty
                })];
            }
            System.Windows.FrameworkElement Item(Guid id)
            {
                Display();
                return list.Rows.Children.OfType<System.Windows.FrameworkElement>().Single(element =>
                    element is Views.ConfigurationSidebarRow row && row.Id == id
                    || element is Views.ConfigurationGroupHeader header && header.Id == id);
            }
            // A fraction of an item's height, 0 at its top edge and 1 at its bottom edge.
            double At(Guid id, double fraction) => Item(id).TranslatePoint(
                new System.Windows.Point(0, Item(id).ActualHeight * fraction), list.DragFeedback).Y;
            Guid[] Members(Guid group) => [.. project.ConfigurationGroups.Single(g => g.Id == group).MemberIds];
            void Drag(Guid id, double y, bool group = false) => list.DropAt(id, group, y);

            Require(Display().SequenceEqual([early, late, Guid.Empty, a, b, c]), "组在前，未分组配置在后。");
            Drag(a, At(early, 0.5));
            Drag(b, At(late, 0.5));
            Drag(c, At(early, 0.5));
            Require(Members(early).SequenceEqual([a, c]) && Members(late).SequenceEqual([b])
                && Display().SequenceEqual([early, a, c, late, b, Guid.Empty]),
                "拖到组标题上应移入该组末尾；有组时即使没有未分组配置也显示未分组标题。");
            var caption = list.Rows.Children.OfType<System.Windows.Controls.TextBlock>().Single();
            double CaptionAt(double fraction) =>
                caption.TranslatePoint(new System.Windows.Point(0, caption.ActualHeight * fraction), list.DragFeedback).Y;
            Drag(c, At(b, 0.75));
            Require(Members(early).SequenceEqual([a]) && Members(late).SequenceEqual([b, c]),
                "拖到最后一个成员的下半应排到该组末尾，而不是移出组。");
            Drag(c, CaptionAt(0.5));
            Require(Members(early).SequenceEqual([a]) && Members(late).SequenceEqual([b])
                && Display().SequenceEqual([early, a, late, b, Guid.Empty, c]),
                "所有配置都在组里时，拖到未分组标题上应移出组。");
            Drag(c, At(early, 0.5));
            Require(Members(early).SequenceEqual([a, c]), "拖回组标题应放回该组末尾。");
            Drag(c, At(a, 0.25));
            Require(Members(early).SequenceEqual([c, a]), "拖到成员上半应排到它前面。");
            Drag(a, At(b, 0.25));
            Require(Members(early).SequenceEqual([c]) && Members(late).SequenceEqual([a, b]), "应能把成员拖到另一组的指定位置。");
            Drag(a, At(b, 0.75));
            Require(Members(late).SequenceEqual([b, a]), "拖到组内最后成员的下半应留在该组末尾。");
            Drag(b, At(a, 1) + 40);
            Require(Members(late).SequenceEqual([a]) && project.ConfigurationGroups.All(g => !g.MemberIds.Contains(b))
                && Display().SequenceEqual([early, c, late, a, Guid.Empty, b]), "拖到列表最下方应移出到未分组末尾。");
            Drag(c, At(b, 0.25));
            Require(Members(early).Length == 0 && Display().SequenceEqual([early, late, a, Guid.Empty, c, b]),
                "拖到未分组配置上半应移出组并排在它前面。");
            Drag(late, At(early, 0.25), group: true);
            Require(project.ConfigurationGroups.Select(g => g.Id).SequenceEqual([late, early])
                && Display().SequenceEqual([late, a, early, Guid.Empty, c, b]), "拖动组标题应调整组的顺序。");

            var top = window.Sidebar.NewConfigurationItem;
            ClickConfigurationButton(top);
            string[] choices = [.. top.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Name)];
            top.ContextMenu.IsOpen = false;
            var add = ((Views.ConfigurationGroupHeader)Item(late)).AddButton;
            ClickConfigurationButton(add);
            var addMenu = add.ContextMenu ?? throw new InvalidOperationException("组标题的 + 应打开新建配置菜单。");
            Require(addMenu.Items.OfType<MenuItem>().Select(item => item.Name).SequenceEqual(choices),
                "组标题的 + 应提供与顶部新建配置相同的选项。");
            InvokeConfigurationMenuItem(addMenu.Items.OfType<MenuItem>().Single(item => item.Name == "CreateEmptyConfigurationMenuItem"));
            addMenu.IsOpen = false;
            var created = project.ActiveConfigurationId;
            Require(Members(late).SequenceEqual([a, created]) && Display().SequenceEqual([late, a, created, early, Guid.Empty, c, b]),
                "组标题的 + 应在该组末尾新建并选中配置。");
            var menu = ConfigurationRows(window).Single(row => row.Id == a).MenuButton;
            ClickConfigurationButton(menu);
            InvokeConfigurationMenuItem(menu.ContextMenu!.Items.OfType<MenuItem>()
                .Single(item => item.Name == "DuplicateConfigurationMenuItem"));
            menu.ContextMenu!.IsOpen = false;
            var copy = project.ActiveConfigurationId;
            Require(Members(late).SequenceEqual([a, copy, created]) && Display().SequenceEqual([late, a, copy, created, early, Guid.Empty, c, b]),
                "组内配置的副本应紧跟原配置显示在同一组。");

            window.SetPendingOperation(PendingOperation.PreparingEnvironment);
            Require(!((Views.ConfigurationGroupHeader)Item(late)).AddButton.IsEnabled, "准备环境时不可在组内新建配置。");
            window.SetPendingOperation(PendingOperation.None);
            expected = Display();
        }, applicationDirectory: preferences);
        project = ProjectPlanModule.Open(projectDirectory, Path.Combine(testDirectory, "sidebar-arrange.json"));
        WithPlanWindow(logger, testDirectory, project, (window, _) => {
            InvokeEditor(window, "RenderTaskPlan");
            var list = window.Sidebar.ConfigurationList;
            Require(list.Rows.Children.OfType<System.Windows.FrameworkElement>().Select(element => element switch {
                Views.ConfigurationSidebarRow row => row.Id,
                Views.ConfigurationGroupHeader header => header.Id,
                _ => Guid.Empty
            }).SequenceEqual(expected), "重开配置文件应保持组、成员和未分组的顺序。");
        }, applicationDirectory: preferences);
    }

    private static void VerifyConfigurationGroupFallback(string testDirectory, string projectDirectory)
    {
        var member = Guid.NewGuid();
        var group = new ConfigurationGroup { Id = Guid.NewGuid(), Name = "早班", MemberIds = [member] };
        var other = new ConfigurationGroup { Id = Guid.NewGuid(), Name = "晚班" };
        void Check(string example, params ConfigurationGroup[] groups)
        {
            var directory = Path.Combine(testDirectory, example);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "configurations.json");
            var original = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ConfigurationSet {
                ActiveConfigurationId = member, Configurations = [new TaskConfiguration {
                    Id = member, Name = "小号", SelectedTasks = ["RealTask"]
                }], ConfigurationGroups = groups
            });
            File.WriteAllBytes(path, original);
            var project = ProjectPlanModule.Open(projectDirectory, path);
            Require(project.LoadWarning is not null && project.Configurations.Single().SelectedTasks.Count == 0
                && project.ConfigurationGroups.Count == 0 && Directory.GetFiles(directory).Length == 1
                && File.ReadAllBytes(path).SequenceEqual(original), "非法组数据应提示并保留原文件。");
            project.CreateConfiguration();
            var backup = Directory.GetFiles(directory, "configurations.invalid-*.json").Single();
            Require(File.ReadAllBytes(backup).SequenceEqual(original), "首次保存应备份非法组数据。");
        }
        Check("shared-member", group, other with { MemberIds = [member] });
        Check("missing-member", group with { MemberIds = [Guid.NewGuid()] });
        Check("duplicate-group", group, other with { Id = group.Id });
    }

    private static void VerifyConfigurationGroups(string testDirectory, string projectDirectory)
    {
        var path = Path.Combine(testDirectory, "groups.json");
        ProjectPlanModule Open() => ProjectPlanModule.Open(projectDirectory, path);
        var project = Open();
        var first = project.ActiveConfigurationId;
        var second = project.CreateConfiguration();
        var morning = project.CreateConfigurationGroup();
        project.MoveConfigurationToGroup(second, morning);
        project.MoveConfigurationToGroup(first, morning);
        project.RenameConfigurationGroup(morning, "  早班  ");
        try {
            project.RenameConfigurationGroup(morning, "  ");
            throw new InvalidOperationException("应拒绝空白组名。");
        } catch (InvalidDataException) {
            // Reopening below also checks that the rejected name wasn't saved.
        }
        project = Open();
        var group = project.ConfigurationGroups.Single();
        Require(group.Id == morning && group.Name == "早班" && group.MemberIds.SequenceEqual([second, first]),
            "重开后应恢复组名和移入顺序。");

        var evening = project.CreateConfigurationGroup(second);
        project = Open();
        Require(project.ConfigurationGroups.Select(g => g.Id).SequenceEqual([morning, evening])
            && project.ConfigurationGroups[0].MemberIds.SequenceEqual([first])
            && project.ConfigurationGroups[1].MemberIds.SequenceEqual([second]),
            "从配置新建组后，它应从原组移入末尾的新组。");
        project.MoveConfigurationToGroup(first, evening);
        Require(project.ConfigurationGroups[0].MemberIds.Count == 0
            && project.ConfigurationGroups[1].MemberIds.SequenceEqual([second, first]),
            "移到已有组应追加到末尾并保留空组。");
        project.MoveConfigurationToGroup(second, null);
        Require(project.ConfigurationGroups.All(g => !g.MemberIds.Contains(second)), "移出后应回到未分组。");

        project.MoveConfigurationToGroup(second, evening);
        var policy = project.AddSchedulePolicy(first, "定时");
        project.DeleteConfigurationGroup(evening);
        project = Open();
        Require(project.ConfigurationGroups.Single().Id == morning && project.ConfigurationGroups[0].MemberIds.Count == 0
            && project.Configurations.Select(c => c.Id).SequenceEqual([first, second])
            && project.Configurations[0].SelectedTasks.SequenceEqual(["RealTask"])
            && project.GetSchedulePolicies(first).Single().Id == policy.Id, "删除组应保留配置、任务和定时。");

        project.MoveConfigurationToGroup(second, morning);
        project.DeleteConfiguration(second);
        project = Open();
        Require(project.Configurations.Single().Id == first && project.ConfigurationGroups.Single().Id == morning
            && project.ConfigurationGroups[0].MemberIds.Count == 0, "删除最后一个成员配置应保留空组。");
    }

    private static void VerifyConfigurationGroupOrdering(string testDirectory, string projectDirectory)
    {
        var path = Path.Combine(testDirectory, "group-ordering.json");
        ProjectPlanModule Open() => ProjectPlanModule.Open(projectDirectory, path);
        var project = Open();
        var a = project.ActiveConfigurationId;
        var b = project.CreateConfiguration();
        var c = project.CreateConfiguration();
        var morning = project.CreateConfigurationGroup();
        var evening = project.CreateConfigurationGroup();
        foreach (var id in new[] { a, b, c }) {
            project.MoveConfigurationToGroup(id, morning);
        }
        project.MoveConfigurationToGroup(c, morning, 0);
        project.MoveConfigurationToGroup(c, morning, 1);
        project.MoveConfigurationToGroup(a, evening, 0);
        project.MoveConfigurationToGroup(b, evening, 0);
        project = Open();
        Require(project.ConfigurationGroups[0].MemberIds.SequenceEqual([c])
            && project.ConfigurationGroups[1].MemberIds.SequenceEqual([b, a]),
            "拖入组的指定位置、组内重排和跨组移动后，重开应保持成员顺序。");

        project.MoveConfigurationGroup(evening, 0);
        project = Open();
        Require(project.ConfigurationGroups.Select(g => g.Id).SequenceEqual([evening, morning])
            && project.ConfigurationGroups[0].MemberIds.SequenceEqual([b, a]), "重排组后，重开应保持组的顺序和成员。");

        var inGroup = project.CreateConfiguration(evening);
        Require(project.ConfigurationGroups[0].MemberIds.SequenceEqual([b, a, inGroup])
            && project.ActiveConfigurationId == inGroup, "在组内新建配置应追加到该组末尾并选中。");

        var copy = project.DuplicateConfiguration(b);
        project = Open();
        Require(project.ConfigurationGroups[0].MemberIds.SequenceEqual([b, copy, a, inGroup])
            && project.Configurations.Single(item => item.Id == copy).Name == "配置 2 副本",
            "组内配置的副本应紧跟原配置并属于同一组。");
        var loose = project.CreateConfiguration();
        var tail = project.CreateConfiguration();
        var looseCopy = project.DuplicateConfiguration(loose);
        project = Open();
        Require(project.ConfigurationGroups.All(g => !g.MemberIds.Contains(looseCopy))
            && project.Configurations.Select(item => item.Id).SkipWhile(id => id != loose).Take(3)
                .SequenceEqual([loose, looseCopy, tail]),
            "未分组配置的副本仍是未分组，并紧跟原配置。");
        project.DeleteConfiguration(tail);

        // The configurations list keeps the order of the ungrouped section, so the sidebar and same-minute schedules
        // read it from the Configuration Set.
        Guid[] Ungrouped() => [.. project.Configurations.Select(item => item.Id)
            .Where(id => !project.ConfigurationGroups.Any(g => g.MemberIds.Contains(id)))];
        project.MoveConfiguration(looseCopy, 0);
        project.MoveConfigurationToGroup(c, null, 1);
        project.MoveConfigurationToGroup(a, null);
        project = Open();
        Require(Ungrouped().SequenceEqual([a, looseCopy, c, loose]),
            "未分组内重排、移出组到指定位置或最前后，重开应保持未分组顺序。");
        project.DeleteConfigurationGroup(evening);
        project = Open();
        Require(project.Configurations.Select(item => item.Id).SequenceEqual([b, copy, inGroup, a, looseCopy, c, loose]),
            "删除组后成员应依组内顺序回到未分组最前。");
    }
}
