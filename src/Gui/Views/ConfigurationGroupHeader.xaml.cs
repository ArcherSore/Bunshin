using System.Windows.Automation;

namespace Gui.Views;

public partial class ConfigurationGroupHeader : System.Windows.Controls.UserControl
{
    public ConfigurationGroupHeader() => InitializeComponent();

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

    internal void ShowDragPlaceholder(bool show)
    {
        ToggleButton.Visibility = show ? System.Windows.Visibility.Hidden : System.Windows.Visibility.Visible;
        AddButton.IsHitTestVisible = !show;
        DragPlaceholder.Visibility = show ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    }
}
