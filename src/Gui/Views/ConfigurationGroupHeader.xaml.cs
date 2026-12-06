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
        // A mouse press acts without taking focus, so the actions and the focus ring leave with the pointer;
        // Tab still reaches every button.
        foreach (var button in new[] { ToggleButton, RunButton, AddButton }) {
            button.PreviewMouseLeftButtonDown += (_, _) => button.Focusable = button.IsKeyboardFocused;
            button.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => button.Focusable = true),
                handledEventsToo: true);
        }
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
        ProgressLabel.Text = running ? $"{run!.Index + 1}/{run.Members.Length}" : string.Empty;
        ProgressLabel.Tag = running;
    }

    internal void ShowDragPlaceholder(bool show)
    {
        ToggleButton.Visibility = show ? System.Windows.Visibility.Hidden : System.Windows.Visibility.Visible;
        AddButton.IsHitTestVisible = !show;
        DragPlaceholder.Visibility = show ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    }
}
