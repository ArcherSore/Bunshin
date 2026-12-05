using System.Windows.Automation;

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
}
