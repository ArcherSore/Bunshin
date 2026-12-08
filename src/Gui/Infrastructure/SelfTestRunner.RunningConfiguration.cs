using System.Reflection;
using System.Windows;
using System.Windows.Input;
using Gui.Models;
using Gui.Views;
using Protocol;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using WpfButton = System.Windows.Controls.Button;

namespace Gui.Infrastructure;

// #252: a Run locks only its own configuration, and the panel follows the configuration on screen.
internal static partial class SelfTestRunner
{
    private static void VerifyRunningConfigurationLock(AppLogger logger, string directory)
    {
        GroupRunFixture? fixture = null;
        WithGroupRun(logger, directory, f => {
            fixture = f;
            var window = f.Window;
            var start = Named<WpfButton>(window, "StartPlanButton");
            var stop = Named<WpfButton>(window, "StopPlanButton");
            var continueRun = Named<WpfButton>(window, "ContinueRunButton");
            var toggle = Named<WpfButton>(window, "RunResultSectionToggle");
            var headerName = Named<UIElement>(window.Header, "ConfigurationNameButton");
            var headerMenu = Named<UIElement>(window.Header, "ConfigurationMenuButton");
            var header = window.Sidebar.ConfigurationList.Rows.Children.OfType<ConfigurationGroupHeader>().Single();
            ConfigurationSidebarRow Row(Guid id) => ConfigurationRows(window).Single(r => r.Id == id);
            string? SavedServer(Guid id) => ProjectOf(window).Configurations.Single(c => c.Id == id).ExplicitOptions
                .TryGetValue("ServerRange", out var option)
                    ? option.GetProperty("Inputs").GetProperty("server_range").GetString() : null;
            ContextMenu Menu(Guid id)
            {
                var button = Row(id).MenuButton;
                ClickConfigurationButton(button);
                return button.ContextMenu ?? throw new InvalidOperationException("配置菜单未打开。");
            }
            static bool Enabled(ContextMenu menu, string name) =>
                menu.Items.OfType<MenuItem>().Single(item => item.Name == name).IsEnabled;
            void View(Guid id)
            {
                ClickConfiguration(window, id);
                PumpUntil(() => ProjectOf(window).ActiveConfigurationId == id, "运行中应能切换到任意配置。");
                window.UpdateLayout();
            }
            TextBox ServerInput()
            {
                SetExpandedTask(window, "RealTask");
                InvokeEditor(window, "RenderTaskPlan");
                return ConfigurationDescendants(window.TaskPlanEditor).OfType<TextBox>()
                    .Single(input => System.Windows.Automation.AutomationProperties.GetName(input) == "Server range · Server");
            }
            void Leave(TextBox input, Guid to) => input.RaiseEvent(new KeyboardFocusChangedEventArgs(
                Keyboard.PrimaryDevice, 0, input, Row(to).SelectButton) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            void PressKey(UIElement element, Key key) => element.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                Keyboard.PrimaryDevice, PresentationSource.FromVisual(element), 0, key) {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });

            // B has a record of its own from an earlier Run.
            var records = (RunRecords)typeof(MainWindow)
                .GetField("_runRecords", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var earlier = ResultRun(RunState.Failed, ("RealTask", PlanItemState.Failed, 5));
            records.Claim(earlier.RunId, f.B, new(RunTriggerKind.Manual), DateTimeOffset.Now);
            records.Observe(earlier.RunId, earlier);
            View(f.B);
            var bRecord = ShownRunRecord(window);
            Require(bRecord.Length != 0, "乙应显示自己的运行记录。");
            View(f.A);

            Click(window, "StartPlanButton");
            var a = AcceptGroupMember(f, 0);
            PumpUntil(() => HeaderShows(window, "StopPlanButton", enabled: true) && window.RunningConfiguration?.Id == f.A,
                "手动运行甲后应可停止。");
            Require(!ConfigurationEditable(window) && LockText(window) == "任务运行中，配置已锁定"
                && window.Sidebar.NewConfigurationItem.IsEnabled && headerMenu.IsEnabled && !headerName.IsEnabled,
                "运行中配置应只读，新建配置和配置菜单仍可用。");

            // The running configuration cannot be renamed or deleted; copying and grouping it still work.
            var menu = Menu(f.A);
            Require(!Enabled(menu, "RenameConfigurationMenuItem") && !Enabled(menu, "DeleteConfigurationMenuItem")
                && Enabled(menu, "DuplicateConfigurationMenuItem") && Enabled(menu, "MoveToConfigurationGroupMenuItem")
                && Enabled(menu, "RemoveFromConfigurationGroupMenuItem"),
                "运行中配置的菜单应禁用重命名和删除，保留复制和移组。");
            menu.IsOpen = false;
            var rowA = Row(f.A);
            PressKey(rowA.SelectButton, Key.F2);
            rowA.SelectButton.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) {
                RoutedEvent = System.Windows.Controls.Control.MouseDoubleClickEvent
            });
            Require(rowA.NameEditor.Visibility != Visibility.Visible, "F2 和双击不应重命名运行中的配置。");
            // Viewing A, a menu or a rename of B survives the Run's refreshes.
            menu = Menu(f.B);
            InvokeOnboarding(window, "RefreshRuntimeControls");
            Require(menu.IsOpen, "运行中的刷新不应关闭其他配置的菜单。");
            menu.IsOpen = false;
            Require(window.Sidebar.ConfigurationList.BeginRename(f.B), "运行中应能重命名其他配置。");
            InvokeOnboarding(window, "RefreshRuntimeControls");
            Require(Row(f.B).NameEditor.Visibility == Visibility.Visible, "运行中的刷新不应取消其他配置的改名。");
            PressKey(Row(f.B).NameEditor, Key.Escape);

            // Another configuration is fully editable while the panel waits for A.
            View(f.B);
            Require(ConfigurationEditable(window) && LockText(window) is null && headerName.IsEnabled
                && start.IsVisible && !start.IsEnabled && start.ToolTip as string == "正在运行「甲」" && !stop.IsVisible
                && ShownRunRecord(window) == bRecord && toggle.Content as string == "上次运行",
                "看其他配置时应显示它自己的记录，开始被运行中配置挡住，没有停止按钮。");
            Require(continueRun.IsVisible && !continueRun.IsEnabled && continueRun.ToolTip as string == "正在运行「甲」",
                "继续运行应跟随开始按钮。");
            Require(Named<TextBlock>(window, "RuntimeStatusText").Text == "运行中"
                && Named<FrameworkElement>(window, "EndEnvironmentMenuItem").ToolTip as string == "请先停止任务",
                "桌面分身状态和结束运行环境不随配置改变。");
            menu = Menu(f.A);
            Require(!Enabled(menu, "RenameConfigurationMenuItem") && !Enabled(menu, "DeleteConfigurationMenuItem"),
                "看其他配置时运行中配置仍不能重命名或删除。");
            menu.IsOpen = false;
            menu = Menu(f.B);
            Require(Enabled(menu, "RenameConfigurationMenuItem") && Enabled(menu, "DeleteConfigurationMenuItem")
                && Enabled(menu, "DuplicateConfigurationMenuItem"), "非运行中配置的菜单应全部可用。");
            menu.IsOpen = false;

            // An input is written to the configuration it came from, and an invalid draft survives switching.
            var aServer = SavedServer(f.A);
            var server = ServerInput();
            server.Text = "979";
            Leave(server, f.A);
            View(f.A);
            Require(SavedServer(f.B) == "979" && SavedServer(f.A) == aServer, "运行中修改其他配置的参数应保存到该配置。");
            View(f.B);
            server = ServerInput();
            server.Text = "978-,";
            Leave(server, f.A);
            View(f.A);
            View(f.B);
            server = ServerInput();
            Require(server.Text == "978-," && SavedServer(f.B) == "979" && SavedServer(f.A) == aServer,
                "无效草稿应在切换后保留，且不写入任何配置。");
            server.Text = "979";
            Leave(server, f.A);

            // A folded group shows that a member it hides is running.
            ClickConfigurationButton(header.ToggleButton);
            Require(header.StatusDot.Tag is "Running" && ConfigurationRows(window).All(r => r.Id != f.A),
                "折叠的组应显示被藏起来的运行中成员。");
            ClickConfigurationButton(header.ToggleButton);
            Require(header.StatusDot.Tag is null && Row(f.A).StatusDot.Tag is "Running"
                && ConfigurationRows(window).Where(r => r.Id != f.A).All(r => r.StatusDot.Tag is not "Running"),
                "展开后只有运行中的配置显示绿点。");

            View(f.A);
            Require(HeaderShows(window, "StopPlanButton", enabled: true) && toggle.Content as string == "本次运行"
                && LockText(window) == "任务运行中，配置已锁定" && !ConfigurationEditable(window),
                "切回运行中配置应显示本次运行和停止按钮。");

            // Once A ends the panel goes back to the usual rules for the configuration on screen.
            View(f.B);
            FinishGroupMember(f, a, RunState.Succeeded);
            PumpUntil(() => window.RunningConfiguration is null && start.IsEnabled, "甲结束后乙应可开始。");
            Require(start.IsVisible && !stop.IsVisible && ShownRunRecord(window) == bRecord
                && continueRun.IsVisible && continueRun.IsEnabled && continueRun.ToolTip as string == "从「RealTask」开始",
                "甲结束后乙的面板应回到它自己的记录，继续运行按乙的计划。");
            View(f.A);
            Require(ConfigurationEditable(window) && headerName.IsEnabled && toggle.Content as string == "上次运行",
                "甲结束后应可编辑并显示上次运行。");
        }, beforePrepare: _ => {
            // A manual start submits only to a connected Child Session; group runs skip that check.
            ShowConnectedDesktop(fixture!.Window, fixture.Session, fixture.SessionId);
            return Task.CompletedTask;
        });
    }
}
