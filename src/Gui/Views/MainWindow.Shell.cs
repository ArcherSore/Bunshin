using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Gui.Views;

internal enum MainSection { Home, Schedule, Help }

public partial class MainWindow
{
    private bool _sidebarOverlayMode;

    private void InitializeShell()
    {
        InitializeSidebarResize();
        ShowSidebar(_settings.SidebarCollapsed.Value);
        Sidebar.SectionRequested += (_, section) => {
            DismissSidebarOverlay();
            SwitchSection(section);
        };
        Sidebar.SettingsRequested += (_, _) => {
            DismissSidebarOverlay();
            OpenSettings();
        };
        SettingsView.DismissRequested += (_, _) => CloseSettings();
        InitializeConfigurationList();
        Sidebar.UpdateRequested += (_, _) => {
            DismissSidebarOverlay();
            OpenUpdateDialog();
        };
        Sidebar.ToggleRequested += (_, _) => ToggleSidebar();
        Header.OpenDebugDirectoryRequested += (_, _) => TryOpenDirectory(Path.Combine(_applicationDirectory, "debug"), "调试目录");
        Header.ScheduleStatusRequested += (_, _) => SwitchSection(MainSection.Home);
        RegisterName("RuntimePanelToggleButton", Header.Actions);
        _settings.RuntimePanelCollapsed.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(_settings.RuntimePanelCollapsed.Value)) {
                UpdateRuntimePanelLayout();
            }
        };
        MainWindowContent.SizeChanged += (_, _) => UpdateRuntimePanelLayout();
        _scheduleTimer.Tick += (_, _) => RefreshSidebarSchedule();
        ScheduleView.PoliciesChanged += (_, _) => RefreshSidebarSchedule();
    }

    private void UpdateSidebarMode(double width)
    {
        if (_sidebarDrag is not null) {
            return;
        }
        var overlay = width < HomeView.ColumnDefinitions[0].MinWidth + ReservedRuntimeSidebarWidth + SidebarPreferredWidth;
        if (overlay == _sidebarOverlayMode) {
            return;
        }
        _sidebarOverlayMode = overlay;
        SidebarColumn.Width = overlay ? new GridLength(ShellSidebar.CompactWidth) : GridLength.Auto;
        Grid.SetColumnSpan(Sidebar, overlay ? 2 : 1);
        ShowSidebar(overlay || _settings.SidebarCollapsed.Value);
    }

    private bool RuntimePanelCollapsed => _runtimeSidebarDrag?.Collapsed ?? _settings.RuntimePanelCollapsed.Value;
    private bool OnboardingNeedsRuntimePanel => _onboardingActive && !_onboardingPaused
        && _onboardingStep == OnboardingStep.ShowDesktop;
    private bool RuntimePanelHidden => RuntimePanelCollapsed && !OnboardingNeedsRuntimePanel;
    private System.Windows.Controls.Button RuntimePanelToggleButton => (System.Windows.Controls.Button)Header.Actions!;

    private void RuntimePanelToggleButton_Click(object sender, RoutedEventArgs e)
    {
        CancelRuntimeSidebarDrag();
        _settings.RuntimePanelCollapsed.Value = !RuntimePanelCollapsed;
    }

    private void ShowRuntimePanelToggle(bool home)
    {
        RuntimePanelToggleButton.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        var label = RuntimePanelCollapsed ? "展开运行面板" : "收起运行面板";
        RuntimePanelToggleButton.ToolTip = label;
        AutomationProperties.SetName(RuntimePanelToggleButton, label);
        RuntimePanelToggleButton.Tag = !RuntimePanelCollapsed;
    }

    private void ToggleSidebar()
    {
        CancelSidebarDrag();
        var collapsed = !Sidebar.IsCollapsed;
        _settings.SidebarCollapsed.Value = collapsed;
        ShowSidebar(collapsed);
        if (_sidebarOverlayMode && !collapsed) {
            Sidebar.FocusToggle();
        }
    }

    private void ShowSidebar(bool collapsed)
    {
        Sidebar.IsCollapsed = collapsed;
        Sidebar.Width = collapsed ? ShellSidebar.CompactWidth : SidebarPreferredWidth;
        var overlayOpen = _sidebarOverlayMode && !collapsed;
        SidebarDismissLayer.Visibility = overlayOpen ? Visibility.Visible : Visibility.Collapsed;
        KeyboardNavigation.SetTabNavigation(Sidebar, overlayOpen ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Continue);
    }

    private bool DismissSidebarOverlay()
    {
        if (!_sidebarOverlayMode || Sidebar.IsCollapsed) {
            return false;
        }
        ShowSidebar(collapsed: true);
        return true;
    }

    private void SidebarDismissLayer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        DismissSidebarOverlay();
        Sidebar.FocusToggle();
        e.Handled = true;
    }

    private bool HandleSidebarShortcut(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.B && Keyboard.Modifiers == ModifierKeys.Control) {
            if (!e.IsRepeat) {
                ToggleSidebar();
            }
            return true;
        }
        if (e.Key == Key.Escape && !_configurationNameEditing.IsEditing && DismissSidebarOverlay()) {
            Sidebar.FocusToggle();
            return true;
        }
        return false;
    }

    private void RefreshShellTitles()
    {
        var configuration = _projectPlan is null ? null : ActiveConfigurationName;
        var title = _section switch {
            MainSection.Schedule => "定时",
            MainSection.Help => "帮助",
            _ => string.IsNullOrWhiteSpace(configuration) ? "首页" : configuration
        };
        var home = _section == MainSection.Home;
        Header.ShowPage(title, home, home && configuration is not null,
            showScheduleStatus: _section == MainSection.Schedule,
            showPageHeading: _section != MainSection.Help);
        RefreshSidebarSchedule();
    }

    private void RefreshSidebarSchedule()
    {
        if (_projectPlan is not { } project) {
            Sidebar.ShowConfigurations([], null, null, [], _collapsedConfigurationGroups);
            Sidebar.ShowNextRun(null);
            RuntimeSidebar.ShowSchedule(null, null, _scheduleClock.GetLocalNow().DateTime);
            return;
        }
        var preview = CreateSidebarSchedulePreview(project);
        Sidebar.ShowConfigurations(SidebarConfigurations(project), project.ActiveConfigurationId, preview,
            project.ConfigurationGroups, _collapsedConfigurationGroups);
        Sidebar.ShowNextRun(preview.NextRun is { } next ? SchedulePreview.WhenText(next.Time, preview.Now) : null);
        RuntimeSidebar.ShowSchedule(project.Configurations.FirstOrDefault(c => c.Id == project.ActiveConfigurationId),
            preview.NextRun, preview.Now);
        // The schedule page follows the same sidebar order, so it refreshes with the sidebar once that order is saved.
        if (ScheduleView.IsVisible) {
            ScheduleView.Refresh();
        }
    }

    private void RefreshOnboardingRuntimePanel()
    {
        RuntimeSidebar.RevealDesktopSection(OnboardingNeedsRuntimePanel);
        UpdateRuntimePanelLayout();
    }

    private SchedulePreview CreateSidebarSchedulePreview(ProjectModel.ProjectPlanModule project) =>
        new(ScheduleTargets(project), ScheduleInvalidReason, _scheduleClock.GetLocalNow().DateTime);
}
