using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using Gui.Runtime;

namespace Gui.Views;

public partial class ConfigurationGroupHeader : System.Windows.Controls.UserControl
{
    public ConfigurationGroupHeader()
    {
        InitializeComponent();
        HeaderContent.GotKeyboardFocus += (_, _) =>
            HeaderContent.Tag = InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        // Clicking the already-focused button doesn't raise GotKeyboardFocus again.
        HeaderContent.PreviewMouseDown += (_, _) => HeaderContent.Tag = false;
    }

    internal Guid Id { get; init; }

    internal void SetEditable(bool editable) => AddButton.IsEnabled = editable;

    internal void Show(string name, bool collapsed)
    {
        NameLabel.Text = name;
        AutomationProperties.SetName(AddButton, $"在组 {name} 中新建配置");
        AddButton.ToolTip = "在组中新建配置";
        ChevronRotation.Angle = collapsed ? -90 : 0;
        AutomationProperties.SetName(ToggleButton, name);
        AutomationProperties.SetItemStatus(ToggleButton, collapsed ? "已折叠" : "已展开");
    }

    // run is this group's run, if it is the one running.
    internal void ShowRun(bool runnable, GroupRunState? run)
    {
        var running = run is not null;
        RunButton.IsEnabled = running || runnable;
        PlayGlyph.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopGlyph.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        var action = running ? "停止整组" : "运行整组";
        AutomationProperties.SetName(RunButton, action);
        RunButton.ToolTip = running || runnable ? action : MainWindow.NoRunMembersReason;
    }

    // The dot sums up the failures a folded group hides. A running member is always the active one, which a folded
    // group still shows, so the dot is never green. The clock shows the group's own schedule.
    internal void ShowStatus(bool hiddenFailed, bool scheduled)
    {
        StatusDot.Tag = hiddenFailed ? "Failed" : null;
        ScheduleIndicator.Tag = scheduled;
        AutomationProperties.SetName(ToggleButton, hiddenFailed ? $"{NameLabel.Text}，组内有配置上次运行失败" : NameLabel.Text);
    }

    internal void ShowDragPlaceholder(bool show)
    {
        ToggleButton.Visibility = show ? System.Windows.Visibility.Hidden : System.Windows.Visibility.Visible;
        AddButton.IsHitTestVisible = !show;
        DragPlaceholder.Visibility = show ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    }
}
