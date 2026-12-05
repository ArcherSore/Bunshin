using System.Windows;
using System.Windows.Automation;
using Gui.Runtime;

namespace Gui.Views;

public partial class ConfigurationGroupHeader : System.Windows.Controls.UserControl
{
    public ConfigurationGroupHeader() => InitializeComponent();

    internal void Show(string name, bool collapsed)
    {
        NameLabel.Text = name;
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
        RunButton.ToolTip = running || runnable ? action : "组内没有参与运行的配置";
        ProgressLabel.Text = running ? $"{run!.Index + 1}/{run.Members.Length}" : string.Empty;
        ProgressLabel.Tag = running;
    }
}
