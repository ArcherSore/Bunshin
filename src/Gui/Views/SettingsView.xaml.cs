using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Gui.Settings;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfPasswordBox = Wpf.Ui.Controls.PasswordBox;

namespace Gui.Views;

public partial class SettingsView : System.Windows.Controls.UserControl
{
    // A section landed on from the list keeps this gap above it, and counts as current once it passes the line.
    private const double SectionTopGap = 20;
    private const double CurrentSectionLine = 34;
    private const double ContentBottomMargin = 32;

    private readonly Dictionary<WpfPasswordBox, (SettingsMaskedInput Model, PropertyChangedEventHandler Handler)> _maskedInputs = [];
    private bool _followingScroll;
    internal event EventHandler? DismissRequested;

    public SettingsView()
    {
        InitializeComponent();
    }

    internal void FocusDefault() => CloseSettingsButton.Focus();

    // Selects the section holding the input, scrolls the input into view and focuses it.
    internal void FocusMaskedInput(SettingsMaskedInput model)
    {
        UpdateLayout();
        if (FindMaskedInput(SectionList, model) is not { } box) {
            return;
        }
        var section = Enumerable.Range(0, SectionList.Items.Count)
            .FirstOrDefault(index => SectionAt(index)?.IsAncestorOf(box) == true, -1);
        if (section >= 0) {
            SectionNavigation.SelectedIndex = section;
            UpdateLayout();
        }
        box.BringIntoView();
        box.Focus();
    }

    private static WpfPasswordBox? FindMaskedInput(DependencyObject parent, SettingsMaskedInput model)
    {
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); index++) {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is WpfPasswordBox { DataContext: SettingsItemModel { MaskedInput: { } input } } box
                && ReferenceEquals(input, model)) {
                return box;
            }
            if (FindMaskedInput(child, model) is { } found) {
                return found;
            }
        }
        return null;
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => DismissRequested?.Invoke(this, EventArgs.Empty);

    private void MaskedInput_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfPasswordBox box || box.DataContext is not SettingsItemModel { MaskedInput: { } model }) {
            return;
        }
        DetachMaskedInput(box);
        SyncMaskedInput(box, model);
        PropertyChangedEventHandler handler = (_, args) => {
            if (args.PropertyName == nameof(SettingsMaskedInput.Value)) {
                SyncMaskedInput(box, model);
            }
        };
        model.PropertyChanged += handler;
        _maskedInputs[box] = (model, handler);
    }

    private void MaskedInput_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is WpfPasswordBox box) {
            DetachMaskedInput(box);
        }
    }

    private void MaskedInput_PreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not WpfPasswordBox box
            || box.DataContext is not SettingsItemModel { MaskedInput: { } model }) {
            return;
        }
        e.Handled = true;
        CommitMaskedInput(box, model);
    }

    private void MaskedInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not WpfPasswordBox box || box.IsKeyboardFocusWithin
            || box.DataContext is not SettingsItemModel { MaskedInput: { } model }) {
            return;
        }
        CommitMaskedInput(box, model);
    }

    private void MaskedInputLink_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkContentElement)?.DataContext is SettingsItemModel { MaskedInput: { } linkModel, Definition.LinkUrl: { } linkUrl }) {
            linkModel.OpenLink(linkUrl);
        } else if ((sender as FrameworkElement)?.DataContext is SettingsItemModel { MaskedInput: { } model, Definition.LinkUrl: { } url }) {
            model.OpenLink(url);
        }
    }

    private void DetachMaskedInput(WpfPasswordBox box)
    {
        if (_maskedInputs.Remove(box, out var entry)) {
            entry.Model.PropertyChanged -= entry.Handler;
        }
    }

    private static void CommitMaskedInput(WpfPasswordBox box, SettingsMaskedInput model)
    {
        model.Commit(box.Password);
        SyncMaskedInput(box, model);
    }

    private static void SyncMaskedInput(WpfPasswordBox box, SettingsMaskedInput model)
    {
        if (!string.Equals(box.Password, model.Value, StringComparison.Ordinal)) {
            box.Password = model.Value;
        }
    }

    private void SettingsSection_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_followingScroll) {
            ScrollToSection(SectionNavigation.SelectedIndex);
        }
    }

    private void SelectedSection_Click(object sender, WpfMouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { IsSelected: true }) {
            ScrollToSection(SectionNavigation.SelectedIndex);
        }
    }

    private void ScrollToSection(int index)
    {
        if (index >= 0 && SectionAt(index) is { } section) {
            SectionScroller.ScrollToVerticalOffset(SectionScroller.VerticalOffset + TopOf(section) - SectionTopGap);
        }
    }

    private void SectionScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SectionScroller)) { return; }
        var count = SectionList.Items.Count;
        if (SectionAt(count - 1) is not { } last) { return; }
        // The last section stays tall enough to reach the top, so every list entry has a place to land.
        last.MinHeight = Math.Max(0, e.ViewportHeight - SectionTopGap - ContentBottomMargin);
        if (SectionNavigation.SelectedIndex is >= 0 and var selected) {
            if (e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0) {
                ScrollToSection(selected);
                return;
            }
            if (e.VerticalChange == 0) {
                return;
            }
        }
        var current = Enumerable.Range(0, count)
            .LastOrDefault(index => SectionAt(index) is { } section && TopOf(section) <= CurrentSectionLine);
        if (SectionNavigation.SelectedIndex != current) {
            _followingScroll = true;
            SectionNavigation.SelectedIndex = current;
            SectionNavigation.ScrollIntoView(SectionNavigation.SelectedItem);
            _followingScroll = false;
        }
    }

    private FrameworkElement? SectionAt(int index)
        => SectionList.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;

    private double TopOf(FrameworkElement section) => section.TranslatePoint(default, SectionScroller).Y;
}
