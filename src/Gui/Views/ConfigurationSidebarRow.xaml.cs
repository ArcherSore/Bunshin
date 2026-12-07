using System.Windows;
using System.Windows.Automation;

namespace Gui.Views;

public partial class ConfigurationSidebarRow : System.Windows.Controls.UserControl
{
    public ConfigurationSidebarRow() => InitializeComponent();

    internal Guid Id { get; init; }
    internal string ConfigurationName => NameLabel.Text;

    internal void Show(string name, bool active, bool running, bool lastRunFailed, bool scheduled, string? schedule,
        bool editable, bool selectable, string? lockReason, bool skippedByGroup = false)
    {
        NameLabel.Text = name;
        // A member left out of its group's run is shown faded.
        NameLabel.Opacity = skippedByGroup ? 0.5 : 1;
        SelectButton.Tag = Id;
        SelectButton.IsActive = active;
        SelectButton.IsEnabled = selectable;
        MenuButton.IsEnabled = editable;
        ScheduleIndicator.Tag = scheduled;
        StatusDot.Tag = running ? "Running" : lastRunFailed ? "Failed" : null;
        var detail = running ? $"{name}，运行中" : lastRunFailed ? $"{name}，上次运行失败" : name;
        if (skippedByGroup) {
            detail += "，不参与组运行";
        }
        if (scheduled) {
            detail += $"，{schedule ?? "已设定时"}";
        }
        if (lockReason is not null) {
            detail += $"，{lockReason}";
        }
        SelectButton.ToolTip = schedule is null ? lockReason
            : lockReason is null ? schedule : $"{schedule}\n{lockReason}";
        AutomationProperties.SetName(SelectButton, detail);
        MenuButton.ToolTip = "更多配置操作";
        AutomationProperties.SetName(MenuButton, $"管理配置 {name}");
    }

    internal void ShowDragPlaceholder(bool show)
    {
        SelectButton.Visibility = show ? Visibility.Hidden : Visibility.Visible;
        MenuButton.IsHitTestVisible = !show;
        DragPlaceholder.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
}
