using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Shapes;
using WpfButton = System.Windows.Controls.Button;

namespace Gui.Views;

// The window's header: the current page's title on the left, a host slot for page actions, system buttons on the right.
public partial class ShellHeader : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(
        nameof(Actions), typeof(object), typeof(ShellHeader));

    public ShellHeader() => InitializeComponent();

    // Buttons or other controls shown before the system buttons.
    public object? Actions
    {
        get => GetValue(ActionsProperty);
        set => SetValue(ActionsProperty, value);
    }

    internal event EventHandler? OpenDebugDirectoryRequested;
    internal event EventHandler? ScheduleStatusRequested;
    internal event EventHandler? ConfigurationRenameRequested;
    internal event EventHandler<WpfButton>? ConfigurationMenuRequested;
    internal Func<bool> CanOpenConfigurationMenu { get; set; } = () => false;
    internal Func<bool> CanRenameConfiguration { get; set; } = () => false;

    internal System.Windows.Controls.TextBox ConfigurationNameInput => ConfigurationNameEditor;

    // The running configuration still opens its menu but cannot be renamed.
    internal void AllowConfigurationMenu(bool menu, bool rename)
    {
        ConfigurationMenuButton.IsEnabled = menu;
        ConfigurationNameButton.IsEnabled = rename;
    }

    internal void ShowPage(string title, bool showHomeActions, bool showConfigurationMenu,
        bool showScheduleStatus = false, bool showPageHeading = true)
    {
        PageTitle.Text = title;
        PageTitle.Visibility = showPageHeading && !showConfigurationMenu ? Visibility.Visible : Visibility.Collapsed;
        HeadingDivider.Visibility = showPageHeading ? Visibility.Visible : Visibility.Collapsed;
        ConfigurationTitle.Text = title;
        ConfigurationTitleActions.Visibility = showConfigurationMenu ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(ConfigurationNameButton, $"重命名配置 {title}");
        AutomationProperties.SetName(TitleBar, title);
        OpenDebugDirectoryButton.Visibility = showHomeActions ? Visibility.Visible : Visibility.Collapsed;
        ScheduleStatusLink.Visibility = showScheduleStatus ? Visibility.Visible : Visibility.Collapsed;
        PageActions.Visibility = showScheduleStatus ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void SetScheduleStatus(string text, string? tone)
    {
        ScheduleStatusText.Text = text;
        ScheduleStatusDot.SetResourceReference(Shape.FillProperty, tone ?? "Brush.Transparent");
        ScheduleStatusDot.SetResourceReference(Shape.StrokeProperty, tone ?? "Brush.Text.Muted");
        AutomationProperties.SetName(ScheduleStatusLink, text);
    }

    private void ConfigurationMenu_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        e.Handled = !CanOpenConfigurationMenu();

    private void ConfigurationName_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        e.Handled = !CanRenameConfiguration();

    private void ConfigurationName_Click(object sender, RoutedEventArgs e) => ConfigurationRenameRequested?.Invoke(this, EventArgs.Empty);

    private void ConfigurationMenu_Click(object sender, RoutedEventArgs e) =>
        ConfigurationMenuRequested?.Invoke(this, ConfigurationMenuButton);

    private void OpenDebugDirectory_Click(object sender, RoutedEventArgs e) => OpenDebugDirectoryRequested?.Invoke(this, EventArgs.Empty);
    private void ScheduleStatus_Click(object sender, RoutedEventArgs e) =>
        ScheduleStatusRequested?.Invoke(this, EventArgs.Empty);
}
