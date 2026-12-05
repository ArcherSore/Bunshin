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
    private const double DragScrollEdge = 24;
    private readonly Dictionary<Guid, ConfigurationSidebarRow> _rows = [];
    private readonly Dictionary<Guid, ConfigurationGroupHeader> _headers = [];
    private readonly List<ConfigurationSidebarRow> _ungroupedRows = [];
    private readonly TextBlock _ungroupedCaption = new() {
        Text = "未分组", FontSize = 12, Height = 28, Margin = new Thickness(8, 10, 0, 0),
        Padding = new Thickness(0, 5, 0, 0)
    };
    private readonly DispatcherTimer _dragScroll = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private IReadOnlyList<TaskConfiguration> _configurations = [];
    private IReadOnlyList<ConfigurationGroup> _groups = [];
    private HashSet<Guid> _groupMembers = [];
    private GroupRunState? _groupRun;
    private SchedulePreview? _schedule;
    private bool _homeActive;
    private bool _running;
    private bool _editable;
    private LockReason? _lockReason;
    private ConfigurationSidebarRow? _pressed;
    private ConfigurationSidebarRow? _dragging;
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

    internal Func<bool> CanEdit { get; set; } = () => false;
    internal ConfigurationNameEditing? NameEditing { get; set; }
    internal event EventHandler<Guid>? ConfigurationRequested;
    internal event EventHandler<(Guid Id, WpfButton Anchor)>? MenuRequested;
    internal event EventHandler<(Guid Id, int Index)>? MoveRequested;
    internal event EventHandler<(Guid Id, WpfButton Anchor)>? GroupMenuRequested;
    internal event EventHandler<Guid>? GroupCollapseToggled;
    internal event EventHandler<Guid>? GroupRunToggled;

    internal Guid? ActiveConfigurationId { get; private set; }
    internal RailItem? ActiveButton => ActiveConfigurationId is { } id && _rows[id].Parent == Rows
        ? _rows[id].SelectButton : null;

    internal void ShowConfigurations(IReadOnlyList<TaskConfiguration> configurations, Guid? active, SchedulePreview? schedule,
        IReadOnlyList<ConfigurationGroup> groups, IReadOnlySet<Guid> collapsed)
    {
        var reveal = active != ActiveConfigurationId;
        _configurations = configurations;
        _groups = groups;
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
            if (!folded) {
                foreach (var id in group.MemberIds) {
                    var row = _rows[id];
                    row.Margin = new Thickness(12, 0, 0, 2);
                    ordered.Add(row);
                }
            }
        }
        _groupMembers = members;
        _ungroupedRows.Clear();
        foreach (var configuration in configurations.Where(c => !members.Contains(c.Id))) {
            var row = _rows[configuration.Id];
            row.Margin = new Thickness(0, 0, 0, 2);
            _ungroupedRows.Add(row);
        }
        if (groups.Count != 0 && _ungroupedRows.Count != 0) {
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

    internal void ShowRunning(bool running)
    {
        _running = running;
        RefreshRows();
    }

    internal void ShowGroupRun(GroupRunState? run)
    {
        if (run == _groupRun) return;
        _groupRun = run;
        foreach (var group in _groups) {
            _headers[group.Id].ShowRun(group.RunMembers(_configurations).Any(), run?.GroupId == group.Id ? run : null);
        }
    }

    internal void ApplyLock(bool editable, LockReason? reason)
    {
        if (_editable == editable && _lockReason == reason) {
            return;
        }
        _editable = editable;
        _lockReason = reason;
        RefreshRows();
    }

    internal bool BeginRename(Guid id)
    {
        if (!CanEdit()) return false;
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
        var header = new ConfigurationGroupHeader();
        var button = header.ToggleButton;
        button.Click += (_, _) => GroupCollapseToggled?.Invoke(this, id);
        header.RunButton.Click += (_, _) => GroupRunToggled?.Invoke(this, id);
        button.PreviewMouseDoubleClick += (_, e) => {
            if (e.ChangedButton == MouseButton.Left && BeginRename(id)) {
                // The first click already toggled the section. Keep its original state while renaming.
                GroupCollapseToggled?.Invoke(this, id);
                e.Handled = true;
            }
        };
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
        foreach (var configuration in _configurations) {
            RefreshRow(configuration, _rows[configuration.Id]);
        }
    }

    private void RefreshRow(TaskConfiguration configuration, ConfigurationSidebarRow row)
    {
        var active = configuration.Id == ActiveConfigurationId;
        var scheduled = configuration.SchedulePolicies.Count != 0;
        var state = scheduled ? _schedule?.ListState(configuration) : null;
        var reason = _lockReason switch {
            LockReason.RunActive => "任务运行中，配置已锁定",
            null => null,
            _ => "运行环境处理中，配置暂时锁定"
        };
        row.Show(configuration.Name, _homeActive && active, _running && active, scheduled,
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
            _pressed = _ungroupedRows.Contains(row) && (ActiveConfigurationId == id || CanEdit()) ? row : null;
            if (_pressed is not null) {
                _pressPoint = e.GetPosition(this);
            }
        };
        row.SelectButton.PreviewMouseLeftButtonUp += (_, _) => _pressed = null;
        row.SelectButton.PreviewMouseMove += (_, e) => Row_MouseMove(row, e);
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

    private void Row_MouseMove(ConfigurationSidebarRow row, System.Windows.Input.MouseEventArgs e)
    {
        if (_pressed != row || e.LeftButton != MouseButtonState.Pressed || _dragging is not null
            || _ungroupedRows.Count < 2) {
            return;
        }
        var point = e.GetPosition(this);
        if (Math.Abs(point.X - _pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(point.Y - _pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance) {
            return;
        }
        _pressed = null;
        if (!CanEdit()) {
            return;
        }
        _dragging = row;
        row.SelectButton.ReleaseMouseCapture();
        row.ShowDragPlaceholder(true);
        try {
            DragDrop.DoDragDrop(this, new System.Windows.DataObject(DragFormat, row.Id), WpfDragDropEffects.Move);
        } finally {
            row.ShowDragPlaceholder(false);
            ClearDragFeedback();
            _dragging = null;
        }
    }

    private void List_DragOver(object sender, WpfDragEventArgs e)
    {
        if (DraggedRow(e) is null) {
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
        if (DraggedRow(e) is not { } row || !CanEdit()) {
            e.Effects = WpfDragDropEffects.None;
        } else {
            var from = _ungroupedRows.IndexOf(row);
            var insertion = InsertionIndex(e.GetPosition(DragFeedback).Y);
            var target = insertion > from ? insertion - 1 : insertion;
            if (target != from) {
                MoveRequested?.Invoke(this, (row.Id, target));
            }
            e.Effects = WpfDragDropEffects.Move;
        }
        ClearDragFeedback();
        e.Handled = true;
    }

    private ConfigurationSidebarRow? DraggedRow(WpfDragEventArgs e) =>
        _editable && _dragging is { } row && Equals(e.Data.GetData(DragFormat, false), row.Id)
        && e.GetPosition(_ungroupedRows[0]).Y >= 0 ? row : null;

    private int InsertionIndex(double y)
    {
        for (var index = 0; index < _ungroupedRows.Count; index++) {
            var row = _ungroupedRows[index];
            if (y < row.TranslatePoint(new WpfPoint(0, row.ActualHeight / 2), DragFeedback).Y) {
                return index;
            }
        }
        return _ungroupedRows.Count;
    }

    private void ShowDragFeedback(WpfPoint point)
    {
        if (_dragging is not { } dragged) {
            return;
        }
        var insertion = InsertionIndex(point.Y);
        var last = insertion == _ungroupedRows.Count;
        var row = _ungroupedRows[last ? insertion - 1 : insertion];
        DragFeedback.Show(dragged.ConfigurationName, point, row.ActualWidth, row, last);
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
