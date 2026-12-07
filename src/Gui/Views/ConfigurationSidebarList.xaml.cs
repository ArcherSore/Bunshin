using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Gui.Runtime;
using ProjectModel;
using WpfButton = System.Windows.Controls.Button;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfPoint = System.Windows.Point;

namespace Gui.Views;

public partial class ConfigurationSidebarList : System.Windows.Controls.UserControl
{
    private const string DragFormat = "Bunshin.Configuration";
    private const string GroupDragFormat = "Bunshin.ConfigurationGroup";
    private const double DragScrollEdge = 24;
    private readonly Dictionary<Guid, ConfigurationSidebarRow> _rows = [];
    private readonly Dictionary<Guid, ConfigurationGroupHeader> _headers = [];
    private readonly List<ConfigurationSidebarRow> _ungroupedRows = [];
    private readonly TextBlock _ungroupedCaption = new() {
        Text = "未分组", FontSize = 12, Height = 28, Margin = new Thickness(8, 10, 0, 0),
        Padding = new Thickness(0, 5, 0, 0)
    };
    private readonly DispatcherTimer _dragScroll = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly Dictionary<Guid, (Guid? Group, int Index)> _placement = [];
    private IReadOnlyList<TaskConfiguration> _configurations = [];
    private IReadOnlyList<ConfigurationGroup> _groups = [];
    private IReadOnlySet<Guid> _collapsed = new HashSet<Guid>();
    private HashSet<Guid> _groupMembers = [];
    private GroupRunState? _groupRun;
    private SchedulePreview? _schedule;
    private bool _homeActive;
    private Guid? _runningConfigurationId;
    private bool _editable;
    private LockReason? _lockReason;
    private Guid? _lockedConfigurationId;
    private FrameworkElement? _pressed;
    private FrameworkElement? _dragging;
    private WpfPoint _pressPoint;
    private WpfPoint? _dragPoint;

    public ConfigurationSidebarList()
    {
        InitializeComponent();
        _ungroupedCaption.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Muted");
        _dragScroll.Tick += (_, _) => ScrollWhileDragging();
        IsVisibleChanged += (_, _) => {
            if (IsVisible) {
                RevealActive();
            } else {
                _pressed = null;
            }
        };
    }

    // Whether configurations may be switched, created, reordered and grouped; committing a focused input first.
    internal Func<bool> CanEdit { get; set; } = () => false;
    // Whether one configuration may be renamed, which its own Run prevents.
    internal Func<Guid, bool> CanRename { get; set; } = _ => false;
    // Whether the configuration's latest Run failed; read on every refresh.
    internal Func<Guid, bool> LastRunFailed { get; set; } = _ => false;
    internal ConfigurationNameEditing? NameEditing { get; set; }
    internal event EventHandler<Guid>? ConfigurationRequested;
    internal event EventHandler<(Guid Id, WpfButton Anchor)>? MenuRequested;
    internal event EventHandler<(Guid Id, int Index)>? MoveRequested;
    internal event EventHandler<(Guid Id, WpfButton Anchor)>? GroupMenuRequested;
    internal event EventHandler<Guid>? GroupCollapseToggled;
    internal event EventHandler<Guid>? GroupRunToggled;
    internal event EventHandler<(Guid Id, WpfButton Anchor)>? GroupAddRequested;
    // Position counts the target section's members after the dragged item has left its old place.
    internal event EventHandler<(Guid Id, Guid? GroupId, int Position)>? DropRequested;
    internal event EventHandler<(Guid Id, int Position)>? GroupMoveRequested;

    internal Guid? ActiveConfigurationId { get; private set; }
    internal RailItem? ActiveButton => ActiveConfigurationId is { } id && _rows[id].Parent == Rows
        ? _rows[id].SelectButton : null;

    internal void ShowConfigurations(IReadOnlyList<TaskConfiguration> configurations, Guid? active, SchedulePreview? schedule,
        IReadOnlyList<ConfigurationGroup> groups, IReadOnlySet<Guid> collapsed)
    {
        var reveal = active != ActiveConfigurationId;
        _configurations = configurations;
        _groups = groups;
        _collapsed = collapsed;
        _schedule = schedule;
        ActiveConfigurationId = active;
        foreach (var removed in _rows.Keys.Except(configurations.Select(c => c.Id)).ToArray()) {
            var row = _rows[removed];
            NameEditing?.Cancel(row.NameEditor);
            Rows.Children.Remove(row);
            _rows.Remove(removed);
        }
        foreach (var configuration in configurations) {
            if (!_rows.ContainsKey(configuration.Id)) {
                _rows.Add(configuration.Id, CreateRow(configuration.Id));
            }
        }
        foreach (var removed in _headers.Keys.Except(groups.Select(g => g.Id)).ToArray()) {
            NameEditing?.Cancel(_headers[removed].NameEditor);
            Rows.Children.Remove(_headers[removed]);
            _headers.Remove(removed);
        }

        _placement.Clear();
        var ordered = new List<UIElement>();
        var members = new HashSet<Guid>();
        foreach (var group in groups) {
            if (!_headers.TryGetValue(group.Id, out var header)) {
                header = CreateGroupHeader(group.Id);
                _headers.Add(group.Id, header);
            }
            var folded = collapsed.Contains(group.Id);
            header.Show(group.Name, folded);
            ordered.Add(header);
            header.ShowRun(group.RunMembers(configurations).Any(), _groupRun?.GroupId == group.Id ? _groupRun : null);
            members.UnionWith(group.MemberIds);
            for (var index = 0; index < group.MemberIds.Count; index++) {
                _placement[group.MemberIds[index]] = (group.Id, index);
            }
            // A folded group still shows its active member under the title, as Claude Desktop does.
            foreach (var id in group.MemberIds.Where(id => !folded || id == active)) {
                ordered.Add(_rows[id]);
            }
        }
        _groupMembers = members;
        _ungroupedRows.Clear();
        foreach (var configuration in configurations.Where(c => !members.Contains(c.Id))) {
            var row = _rows[configuration.Id];
            _placement[configuration.Id] = (null, _ungroupedRows.Count);
            _ungroupedRows.Add(row);
        }
        if (groups.Count != 0) {
            ordered.Add(_ungroupedCaption);
        }
        ordered.AddRange(_ungroupedRows);
        foreach (var hidden in Rows.Children.Cast<UIElement>().Except(ordered).ToArray()) {
            Rows.Children.Remove(hidden);
        }
        for (var index = 0; index < ordered.Count; index++) {
            var element = ordered[index];
            if (Rows.Children.IndexOf(element) != index) {
                Rows.Children.Remove(element);
                Rows.Children.Insert(index, element);
            }
        }
        KeyboardNavigation.SetTabNavigation(Rows, groups.Count == 0
            ? KeyboardNavigationMode.Once : KeyboardNavigationMode.Continue);
        RefreshRows();
        if (reveal) {
            RevealActive();
        }
    }

    internal void MarkHome(bool active)
    {
        _homeActive = active;
        RefreshRows();
    }

    internal void ShowRunning(Guid? configurationId)
    {
        _runningConfigurationId = configurationId;
        RefreshRows();
    }

    internal void ShowGroupRun(GroupRunState? run)
    {
        if (run == _groupRun) return;
        _groupRun = run;
        foreach (var group in _groups) {
            _headers[group.Id].ShowRun(group.RunMembers(_configurations).Any(), run?.GroupId == group.Id ? run : null);
        }
        RefreshRows();
    }

    internal void ApplyLock(bool editable, LockReason? reason, Guid? locked)
    {
        if (_editable == editable && _lockReason == reason && _lockedConfigurationId == locked) {
            return;
        }
        _editable = editable;
        _lockReason = reason;
        _lockedConfigurationId = locked;
        RefreshRows();
    }

    internal bool BeginRename(Guid id)
    {
        if (_headers.ContainsKey(id) ? !CanEdit() : !CanRename(id)) return false;
        _pressed = null;
        if (_headers.TryGetValue(id, out var header)) {
            NameEditing?.Begin(id, header.NameEditor, header.NameLabel.Text);
        } else {
            var row = _rows[id];
            NameEditing?.Begin(id, row.NameEditor, row.ConfigurationName);
        }
        return true;
    }

    internal void RevealConfiguration(Guid id)
    {
        var row = _rows[id];
        row.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => row.BringIntoView());
    }

    private ConfigurationGroupHeader CreateGroupHeader(Guid id)
    {
        var header = new ConfigurationGroupHeader { Id = id };
        var button = header.ToggleButton;
        button.Click += (_, _) => GroupCollapseToggled?.Invoke(this, id);
        header.RunButton.Click += (_, _) => GroupRunToggled?.Invoke(this, id);
        header.AddButton.PreviewMouseLeftButtonDown += (_, e) => e.Handled = !CanEdit();
        header.AddButton.Click += (_, _) => GroupAddRequested?.Invoke(this, (id, header.AddButton));
        button.PreviewMouseLeftButtonDown += (_, e) => {
            _pressed = CanEdit() ? header : null;
            if (_pressed is not null) {
                _pressPoint = e.GetPosition(this);
            }
        };
        button.PreviewMouseLeftButtonUp += (_, _) => _pressed = null;
        button.PreviewMouseMove += (_, e) => Element_MouseMove(header, header.ToggleButton, e);
        button.PreviewMouseRightButtonUp += (_, e) => {
            GroupMenuRequested?.Invoke(this, (id, button));
            e.Handled = true;
        };
        button.PreviewKeyDown += (_, e) => {
            if (e.Key == Key.F2) {
                BeginRename(id);
                e.Handled = true;
            } else if (e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) {
                GroupMenuRequested?.Invoke(this, (id, button));
                e.Handled = true;
            }
        };
        return header;
    }

    private void RevealActive()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
            if (IsVisible) {
                ActiveButton?.BringIntoView();
            }
        });
    }

    private void RefreshRows()
    {
        foreach (var header in _headers.Values) {
            // A whole-group run keeps its group's members as they are, so nothing can be added to it.
            header.SetEditable(_editable && header.Id != _groupRun?.GroupId);
        }
        foreach (var group in _groups) {
            // A folded group still shows its active member, so only the others are summed up.
            var hidden = _collapsed.Contains(group.Id)
                ? group.MemberIds.Where(id => id != ActiveConfigurationId).ToArray() : [];
            _headers[group.Id].ShowStatus(hidden.Any(IsRunning), hidden.Any(LastRunFailed),
                group.SchedulePolicies.Count != 0);
        }
        foreach (var configuration in _configurations) {
            RefreshRow(configuration, _rows[configuration.Id]);
        }
    }

    private bool IsRunning(Guid id) => id == _runningConfigurationId;

    private void RefreshRow(TaskConfiguration configuration, ConfigurationSidebarRow row)
    {
        var active = configuration.Id == ActiveConfigurationId;
        var scheduled = configuration.SchedulePolicies.Count != 0;
        var state = scheduled ? _schedule?.ListState(configuration.Id) : null;
        // While only the running configuration is locked, only its row says so.
        var reason = _lockReason is null || _editable && configuration.Id != _lockedConfigurationId
            ? null : RuntimeControls.LockMessage(_lockReason);
        row.Show(configuration.Name, _homeActive && active, IsRunning(configuration.Id), LastRunFailed(configuration.Id), scheduled,
            state is { Outcome: not null } next ? $"下次定时 {next.Text}" : null, _editable, active || _editable, reason,
            skippedByGroup: _groupMembers.Contains(configuration.Id) && !configuration.ParticipatesInGroupRun);
    }

    private ConfigurationSidebarRow CreateRow(Guid id)
    {
        var row = new ConfigurationSidebarRow { Id = id };
        row.SelectButton.Click += (_, _) => {
            if (row.SelectButton.IsEnabled) {
                ConfigurationRequested?.Invoke(this, id);
            }
        };
        row.SelectButton.PreviewMouseLeftButtonDown += (_, e) => {
            // An invalid draft can block a reorder while the button still receives its normal click.
            _pressed = ActiveConfigurationId == id || CanEdit() ? row : null;
            if (_pressed is not null) {
                _pressPoint = e.GetPosition(this);
            }
        };
        row.SelectButton.PreviewMouseLeftButtonUp += (_, _) => _pressed = null;
        row.SelectButton.PreviewMouseMove += (_, e) => Element_MouseMove(row, row.SelectButton, e);
        row.SelectButton.MouseDoubleClick += (_, e) => {
            if (e.ChangedButton == MouseButton.Left) {
                BeginRename(id);
                e.Handled = true;
            }
        };
        row.SelectButton.PreviewMouseRightButtonUp += (_, e) => {
            MenuRequested?.Invoke(this, (id, row.MenuButton));
            e.Handled = true;
        };
        row.SelectButton.PreviewKeyDown += (_, e) => Row_KeyDown(row, e);
        row.MenuButton.PreviewMouseLeftButtonDown += (_, e) => e.Handled = !CanEdit();
        row.MenuButton.Click += (_, _) => MenuRequested?.Invoke(this, (id, row.MenuButton));
        return row;
    }

    private void Row_KeyDown(ConfigurationSidebarRow row, WpfKeyEventArgs e)
    {
        if (e.Key == Key.F2) {
            BeginRename(row.Id);
            e.Handled = true;
        } else if (e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) {
            MenuRequested?.Invoke(this, (row.Id, row.MenuButton));
            e.Handled = true;
        } else if (e.Key is Key.Up or Key.Down or Key.Home or Key.End) {
            var reorder = e.Key is Key.Up or Key.Down && Keyboard.Modifiers == ModifierKeys.Control;
            var rows = reorder ? _ungroupedRows : Rows.Children.OfType<ConfigurationSidebarRow>().ToList();
            var index = rows.IndexOf(row);
            if (index < 0) {
                e.Handled = true;
                return;
            }
            var next = e.Key switch {
                Key.Up => Math.Max(0, index - 1),
                Key.Down => Math.Min(rows.Count - 1, index + 1),
                Key.Home => 0,
                _ => rows.Count - 1
            };
            var target = rows[next];
            if (reorder) {
                if (index != next && CanEdit()) {
                    MoveRequested?.Invoke(this, (row.Id, next));
                    row.SelectButton.Focus();
                    row.BringIntoView();
                }
            } else if (target.SelectButton.IsEnabled) {
                ConfigurationRequested?.Invoke(this, target.Id);
                target.SelectButton.Focus();
                target.BringIntoView();
            } else {
                target.BringIntoView();
            }
            e.Handled = true;
        }
    }

    private readonly record struct DropPoint(Guid? Group, int Position, FrameworkElement Anchor, bool After);

    private Guid DraggedId => _dragging is ConfigurationGroupHeader header ? header.Id : ((ConfigurationSidebarRow)_dragging!).Id;

    private bool CanReorder(FrameworkElement element) => element is ConfigurationGroupHeader
        ? _groups.Count >= 2 : _groups.Count != 0 || _ungroupedRows.Count >= 2;

    private void Element_MouseMove(FrameworkElement element, WpfButton button, System.Windows.Input.MouseEventArgs e)
    {
        if (_pressed != element || e.LeftButton != MouseButtonState.Pressed || _dragging is not null
            || !CanReorder(element)) {
            return;
        }
        var point = e.GetPosition(this);
        if (Math.Abs(point.X - _pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(point.Y - _pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance) {
            return;
        }
        _pressed = null;
        if (!CanEdit() || element is ConfigurationSidebarRow row && InRunningGroup(row)) {
            return;
        }
        _dragging = element;
        button.ReleaseMouseCapture();
        ShowDragPlaceholder(true);
        try {
            DragDrop.DoDragDrop(this, new System.Windows.DataObject(
                element is ConfigurationGroupHeader ? GroupDragFormat : DragFormat, DraggedId), WpfDragDropEffects.Move);
        } finally {
            ShowDragPlaceholder(false);
            ClearDragFeedback();
            _dragging = null;
        }
    }

    private void ShowDragPlaceholder(bool show)
    {
        if (_dragging is ConfigurationGroupHeader header) {
            header.ShowDragPlaceholder(show);
        } else {
            ((ConfigurationSidebarRow)_dragging!).ShowDragPlaceholder(show);
        }
    }

    private void List_DragOver(object sender, WpfDragEventArgs e)
    {
        if (!IsDraggedHere(e) || !CanDropAt(e.GetPosition(DragFeedback).Y)) {
            ClearDragFeedback();
            e.Effects = WpfDragDropEffects.None;
        } else {
            _dragPoint = e.GetPosition(DragFeedback);
            ShowDragFeedback(_dragPoint.Value);
            _dragScroll.Start();
            e.Effects = WpfDragDropEffects.Move;
        }
        e.Handled = true;
    }

    private void List_DragLeave(object sender, WpfDragEventArgs e)
    {
        // DragLeave can bubble from a row even when the pointer is still over the list.
        var point = e.GetPosition(ConfigurationScroll);
        if (!new Rect(ConfigurationScroll.RenderSize).Contains(point)) {
            ClearDragFeedback();
        }
    }

    private void List_Drop(object sender, WpfDragEventArgs e)
    {
        if (!IsDraggedHere(e) || !CanEdit() || !CanDropAt(e.GetPosition(DragFeedback).Y)) {
            e.Effects = WpfDragDropEffects.None;
        } else {
            DropAt(DraggedId, _dragging is ConfigurationGroupHeader, e.GetPosition(DragFeedback).Y);
            e.Effects = WpfDragDropEffects.Move;
        }
        ClearDragFeedback();
        e.Handled = true;
    }

    // The height is measured in the list's own coordinates, as the pointer is during a drag.
    internal void DropAt(Guid id, bool isGroup, double y)
    {
        if (isGroup) {
            var from = _groups.ToList().FindIndex(group => group.Id == id);
            var position = GroupInsertion(y).Position;
            var target = position > from ? position - 1 : position;
            if (target != from) {
                GroupMoveRequested?.Invoke(this, (id, target));
            }
        } else {
            var point = ConfigurationDropPoint(y);
            var (group, index) = _placement[id];
            var target = group == point.Group && index < point.Position ? point.Position - 1 : point.Position;
            if (group != point.Group || target != index) {
                DropRequested?.Invoke(this, (id, point.Group, target));
            }
        }
    }

    private bool IsDraggedHere(WpfDragEventArgs e) => _editable && _dragging is not null
        && Equals(e.Data.GetData(_dragging is ConfigurationGroupHeader ? GroupDragFormat : DragFormat, false), DraggedId);

    // A whole-group run keeps its group's members as they are: none leaves, joins or changes place.
    internal bool InRunningGroup(ConfigurationSidebarRow row) => _groupRun is { } run && _placement[row.Id].Group == run.GroupId;

    internal bool CanDropAt(double y) => _dragging is ConfigurationGroupHeader || _groupRun is null
        || ConfigurationDropPoint(y).Group != _groupRun.GroupId;

    private DropPoint ConfigurationDropPoint(double y)
    {
        FrameworkElement? previous = null;
        foreach (FrameworkElement child in Rows.Children) {
            var top = child.TranslatePoint(default, DragFeedback).Y;
            if (child is ConfigurationSidebarRow row) {
                if (y < top + row.ActualHeight / 2) {
                    var (group, index) = _placement[row.Id];
                    return new DropPoint(group, index, row, false);
                }
            } else if (previous is not null && y < top) {
                return After(previous);
            } else if (y < top + child.ActualHeight) {
                return child is ConfigurationGroupHeader header ? EndOfGroup(header)
                    : new DropPoint(null, 0, child, true);
            }
            previous = child;
        }
        return previous is ConfigurationSidebarRow last && y < last.TranslatePoint(default, DragFeedback).Y + last.ActualHeight
            ? After(last) : new DropPoint(null, _ungroupedRows.Count, previous!, true);
    }

    private DropPoint After(FrameworkElement element)
    {
        if (element is not ConfigurationSidebarRow row) {
            return EndOfGroup((ConfigurationGroupHeader)element);
        }
        var (group, index) = _placement[row.Id];
        return new DropPoint(group, index + 1, row, true);
    }

    private DropPoint EndOfGroup(ConfigurationGroupHeader header) =>
        new(header.Id, _groups.Single(group => group.Id == header.Id).MemberIds.Count, LastVisible(header), true);

    private FrameworkElement LastVisible(ConfigurationGroupHeader header) =>
        _groups.Single(group => group.Id == header.Id).MemberIds.Select(id => _rows[id])
            .LastOrDefault(row => row.Parent == Rows) ?? (FrameworkElement)header;

    // Group slots follow the title lines, so a group being hovered counts as passed once the pointer is below its title.
    private DropPoint GroupInsertion(double y)
    {
        for (var index = 0; index < _groups.Count; index++) {
            var header = _headers[_groups[index].Id];
            if (y < header.TranslatePoint(default, DragFeedback).Y + header.ActualHeight / 2) {
                return new DropPoint(null, index, header, false);
            }
        }
        return new DropPoint(null, _groups.Count, LastVisible(_headers[_groups[^1].Id]), true);
    }

    private void ShowDragFeedback(WpfPoint point)
    {
        if (_dragging is not { } dragged) {
            return;
        }
        var drop = dragged is ConfigurationGroupHeader ? GroupInsertion(point.Y) : ConfigurationDropPoint(point.Y);
        DragFeedback.Show(dragged is ConfigurationGroupHeader header ? header.NameLabel.Text
            : ((ConfigurationSidebarRow)dragged).ConfigurationName, point, dragged.ActualWidth, drop.Anchor, drop.After);
    }

    private void ScrollWhileDragging()
    {
        if (_dragPoint is not { } point || !_editable) {
            return;
        }
        var delta = point.Y < DragScrollEdge ? -8
            : point.Y > ConfigurationScroll.ActualHeight - DragScrollEdge ? 8 : 0;
        if (delta != 0) {
            ConfigurationScroll.ScrollToVerticalOffset(ConfigurationScroll.VerticalOffset + delta);
            ShowDragFeedback(point);
        }
    }

    private void ClearDragFeedback()
    {
        _dragScroll.Stop();
        _dragPoint = null;
        DragFeedback.Visibility = Visibility.Collapsed;
    }
}
