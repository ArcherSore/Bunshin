using System.Windows;
using System.Windows.Automation;
using Gui.Themes;
using Gui.Views;
using Updates;

namespace Gui.Infrastructure;

internal static partial class SelfTestRunner
{
    private static void VerifyWindowShell(AppLogger logger, string testDirectory)
    {
        var directory = Path.Combine(testDirectory, "window-shell");
        var update = new TaskCompletionSource<EngineCheckResult>();
        var download = new TaskCompletionSource<EnginePrepareResult>();
        var clock = new ScheduleTestClock();
        RunOnboardingScenario(logger, directory, (window, _) => {
            window.Width = 1180;
            window.UpdateLayout();
            var sidebar = Named<ShellSidebar>(window, "Sidebar");
            var header = Named<ShellHeader>(window, "Header");
            var titleBar = Named<Wpf.Ui.Controls.TitleBar>(header, "TitleBar");
            Require(Math.Abs(sidebar.ActualWidth - 288) < PixelTolerance
                && Math.Abs(header.ActualHeight - 44) < PixelTolerance, "默认应显示完整侧栏和 44 DIP 页眉。");
            var captionButtons = SettingsVisualDescendants(titleBar).OfType<Wpf.Ui.Controls.TitleBarButton>()
                .Where(button => button.IsVisible).ToArray();
            Require(captionButtons.Length == 3 && captionButtons.All(button =>
                Math.Abs(button.ActualWidth - 46) < PixelTolerance && Math.Abs(button.ActualHeight - 44) < PixelTolerance),
                "页眉应显示三个完整尺寸的系统按钮。");

            var project = ProjectOf(window);
            var id = project.ActiveConfigurationId;
            var schedule = project.AddSchedulePolicy(id, "每天");
            var next = new TimeOnly(20, 39);
            project.UpdateSchedulePolicy(id, schedule with { Times = [next] });
            var activeName = project.Configurations.Single(configuration => configuration.Id == id).Name;
            foreach (var (name, view, title) in new[] {
                ("Schedule", "ScheduleView", "定时"), ("Help", "HelpView", "帮助"),
                ("Home", "HomeView", activeName)
            }) {
                var item = name == "Home" ? sidebar.Home : Named<RailItem>(sidebar, name + "NavigationItem");
                ClickConfigurationButton(item);
                PumpUntil(() => item.IsActive && Named<UIElement>(window, view).IsVisible
                    && AutomationProperties.GetName(titleBar) == title, $"{name} 应显示对应页面、页眉标题和选中状态。");
            }
            ClickOnboarding(window, "HelpNavigationItem");
            ClickOnboarding(window, "SettingsNavigationItem");
            Require(window.SettingsView.IsVisible && window.HelpView.IsVisible && !window.HelpView.IsEnabled
                && AutomationProperties.GetName(titleBar) == "帮助", "设置应覆盖进入前的页面并阻止后台交互。");
            ClickOnboarding(window.SettingsView, "CloseSettingsButton");
            Require(!window.SettingsView.IsVisible && window.HelpView.IsVisible && window.HelpView.IsEnabled,
                "关闭设置后应恢复进入设置前的页面交互。");
            Require(AutomationProperties.GetName(Named<RailItem>(sidebar, "ScheduleNavigationItem"))
                .Contains("20:39", StringComparison.Ordinal), "定时入口应显示下次运行时间。");

            ClickOnboarding(window, "UpdateNavigationItem");
            Require(Named<UIElement>(window, "UpdateOverlay").IsVisible, "侧栏更新入口应打开更新弹窗。");
            var checking = SettingsActionFor(window, "update.check").ExecuteAsync();
            var marker = Named<UIElement>(sidebar, "UpdateNavigationBadge");
            var progress = Named<UIElement>(sidebar, "UpdateNavigationLoading");
            Require(!marker.IsVisible && progress.IsVisible, "检查更新时应有加载指示。");
            update.SetResult(new EngineCheckResult("1.0.0", new EngineUpdate("2.0.0", "notes", "opaque")));
            PumpUntil(() => checking.IsCompleted, "更新检查应完成。");
            Require(marker.IsVisible && !progress.IsVisible, "发现新版本时应显示更新标记。");
            ClickOnboarding(window, "DownloadUpdateButton");
            Require(!marker.IsVisible && progress.IsVisible, "下载更新时应显示进度标记。");
            download.SetCanceled();
            PumpUntil(() => marker.IsVisible, "取消下载后应恢复新版本标记。");
            ClickOnboarding(window, "CloseUpdateButton");

            CaptureWindowShell(window, project, id);

            ClickOnboarding(window, "SidebarToggleButton");
            Require(sidebar.ActualWidth < 100, "侧栏按钮应收起到图标宽度。");
            Require(Named<UIElement>(sidebar, "UpdateNavigationCornerDot").IsVisible,
                "收起侧栏后仍应看到新版本标记。");
        }, checkForUpdate: (_, _, _) => update.Task, prepareUpdate: (_, _, _, _, _) => download.Task, scheduleClock: clock);

        RunOnboardingScenario(logger, directory, (window, _) => {
            window.Width = 1180;
            window.UpdateLayout();
            var sidebar = Named<ShellSidebar>(window, "Sidebar");
            Require(sidebar.ActualWidth < 100, "重开窗口后应恢复侧栏收起状态。");
            ClickOnboarding(window, "SidebarToggleButton");
            Require(Math.Abs(sidebar.ActualWidth - 288) < PixelTolerance, "再次点击按钮应展开侧栏。");
            window.Width = 920;
            window.UpdateLayout();
            Require(sidebar.ActualWidth < 100, "窄窗口应保留内容宽度并收起侧栏。");
            var home = Named<FrameworkElement>(window, "HomeView");
            var width = home.ActualWidth;
            ClickOnboarding(window, "SidebarToggleButton");
            Require(Math.Abs(sidebar.ActualWidth - 288) < PixelTolerance
                && Math.Abs(home.ActualWidth - width) < PixelTolerance, "窄窗口可展开侧栏且无须挤占首页。");
            ClickHome(window);
            Require(sidebar.ActualWidth < 100 && home.IsVisible, "窄窗口选择页面后应隐藏侧栏浮层。");

            var project = ProjectOf(window);
            var count = project.Configurations.Count;
            CreateEmptyConfigurationFromSidebar(window);
            var title = Named<System.Windows.Controls.TextBlock>(window.Header, "ConfigurationTitle");
            Require(project.Configurations.Count == count + 1 && title.Text
                == project.Configurations.Single(configuration => configuration.Id == project.ActiveConfigurationId).Name,
                "侧栏可新建配置，页眉随当前配置更新。");
        });
    }

    private static void CaptureWindowShell(MainWindow window, ProjectModel.ProjectPlanModule project, Guid configurationId)
    {
        var screenshots = Environment.GetEnvironmentVariable("BUNSHIN_PANEL_SCREENSHOTS");
        if (string.IsNullOrEmpty(screenshots)) {
            return;
        }
        Directory.CreateDirectory(screenshots);
        window.Width = 1440;
        window.Height = 900;
        project.RenameConfiguration(configurationId, "一键日常");
        // A group with two members above the ungrouped configuration, so the shots show a group title.
        var group = project.CreateConfigurationGroup();
        project.RenameConfigurationGroup(group, "蹲体力药水");
        foreach (var name in new[] { "希露菲的崽", "希露菲的宝" }) {
            var member = project.CreateConfiguration(group);
            project.RenameConfiguration(member, name);
        }
        project.ActivateConfiguration(configurationId);
        InvokeEditor(window, "RenderTaskPlan");
        ClickHome(window);
        var themes = ((App)System.Windows.Application.Current).Themes;
        var desktop = new DesktopToggle(DesktopAction.Show, true, DesktopStatus.Background);
        try {
            foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark }) {
                themes.Apply(mode);
                window.ApplyRuntimeControls(new(new RuntimeAction.Start(true), true, null, desktop, true));
                Capture("idle");
                window.ApplyRuntimeControls(new(new RuntimeAction.Stop(true), false, LockReason.RunActive, desktop, true));
                Capture("running");

                void Capture(string state)
                {
                    window.UpdateLayout();
                    SaveScreenshot(window, Path.Combine(screenshots, $"shell-{mode.ToString().ToLowerInvariant()}-{state}.png"));
                }
            }
            ClickOnboarding(window, "SidebarToggleButton");
            SaveScreenshot(window, Path.Combine(screenshots, "shell-dark-collapsed.png"));
            ClickOnboarding(window, "SidebarToggleButton");
        } finally {
            themes.Apply(AppThemeMode.Light);
        }
    }
}
