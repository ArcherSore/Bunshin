using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Gui.Runtime;
using ProjectModel;
using Symbol = Wpf.Ui.Controls.SymbolRegular;
using WpfButton = System.Windows.Controls.Button;

namespace Gui.Views;

public partial class MainWindow
{
    private ConfigurationMenu? _configurationMenu;
    private ConfigurationNameEditing _configurationNameEditing = null!;
    private HashSet<Guid> _collapsedConfigurationGroups = [];

    private void InitializeConfigurationList()
    {
        var list = Sidebar.ConfigurationList;
        _collapsedConfigurationGroups = _settings.ReadCollapsedConfigurationGroups();
        _configurationNameEditing = new(this, (id, name, unattended) =>
            _projectPlan!.ConfigurationGroups.Any(g => g.Id == id)
                ? TaskPlanEditor.RenameConfigurationGroup(id, name, unattended)
                : TaskPlanEditor.RenameConfiguration(id, name, unattended));
        TaskPlanEditor.CommitConfigurationName = _configurationNameEditing.Commit;
        list.CanEdit = TaskPlanEditor.CanChangeConfiguration;
        list.CanRename = TaskPlanEditor.CanRenameOrDelete;
        list.LastRunFailed = id => _runRecords.For(id)?.State == Protocol.RunState.Failed;
        list.NameEditing = _configurationNameEditing;
        list.ConfigurationRequested += (_, id) => {
            if (TaskPlanEditor.ActivateConfiguration(id)) {
                DismissSidebarOverlay();
                if (_section != MainSection.Home) {
                    SwitchSection(MainSection.Home);
                }
            }
        };
        list.MenuRequested += (_, request) => OpenConfigurationMenu(request.Id, request.Anchor);
        list.MoveRequested += (_, request) => MoveSidebarConfiguration(request.Id, request.Index);
        list.GroupCollapseToggled += (_, id) => {
            if (!_collapsedConfigurationGroups.Remove(id)) {
                _collapsedConfigurationGroups.Add(id);
            }
            _settings.TrySaveCollapsedConfigurationGroups(_collapsedConfigurationGroups);
            RefreshSidebarSchedule();
        };
        list.DropRequested += (_, request) => DropSidebarConfiguration(request.Id, request.GroupId, request.Position);
        list.GroupMoveRequested += (_, request) => {
            if (TaskPlanEditor.CanChangeConfiguration()) TaskPlanEditor.MoveConfigurationGroup(request.Id, request.Position);
        };
        list.GroupAddRequested += (_, request) => OpenNewConfigurationMenu(request.Anchor, request.Id);
        list.GroupMenuRequested += (_, request) => OpenConfigurationGroupMenu(request.Id, request.Anchor);
        list.GroupRunToggled += (_, id) => ToggleGroupRun(id);
        Sidebar.NewConfigurationRequested += (_, anchor) => OpenNewConfigurationMenu(anchor);
        Header.CanOpenConfigurationMenu = TaskPlanEditor.CanChangeConfiguration;
        Header.CanRenameConfiguration = () =>
            _projectPlan is { } project && TaskPlanEditor.CanRenameOrDelete(project.ActiveConfigurationId);
        Header.ConfigurationRenameRequested += (_, _) => {
            if (_projectPlan is { } project && TaskPlanEditor.CanRenameOrDelete(project.ActiveConfigurationId)) {
                _configurationNameEditing.Begin(project.ActiveConfigurationId, Header.ConfigurationNameInput, ActiveConfigurationName);
            }
        };
        Header.ConfigurationMenuRequested += (_, anchor) => {
            if (_projectPlan is { } project) {
                OpenConfigurationMenu(project.ActiveConfigurationId, anchor);
            }
        };
    }

    internal void MoveSidebarConfiguration(Guid id, int index)
    {
        if (_projectPlan is not { } project) return;
        var members = project.ConfigurationGroups.SelectMany(group => group.MemberIds).ToHashSet();
        var order = project.Configurations.Select(c => c.Id).Where(c => !members.Contains(c)).ToList();
        var previous = order.IndexOf(id);
        if (previous < 0 || index < 0 || index >= order.Count || previous == index) return;
        TaskPlanEditor.MoveConfiguration(id, index);
    }

    private void CreateSidebarGroup(Guid? member)
    {
        if (TaskPlanEditor.CreateConfigurationGroup(member) is not { } id) return;
        if (Sidebar.IsCollapsed) {
            ShowSidebar(collapsed: false);
        }
        Sidebar.ConfigurationList.BeginRename(id);
        if (member is { } configuration) {
            Sidebar.ConfigurationList.RevealConfiguration(configuration);
        }
    }

    private void MoveConfigurationToSidebarGroup(Guid id, Guid? target, int? position = null)
    {
        if (!TaskPlanEditor.MoveConfigurationToGroup(id, target, position)) return;
        if (target is { } group) {
            if (Sidebar.IsCollapsed) {
                ShowSidebar(collapsed: false);
            }
            ExpandSidebarGroup(group);
        }
        Sidebar.ConfigurationList.RevealConfiguration(id);
    }

    private void ExpandSidebarGroup(Guid group)
    {
        if (_collapsedConfigurationGroups.Remove(group)) {
            _settings.TrySaveCollapsedConfigurationGroups(_collapsedConfigurationGroups);
            RefreshSidebarSchedule();
        }
    }

    private void DropSidebarConfiguration(Guid id, Guid? group, int position)
    {
        if (_projectPlan is not { } project || !TaskPlanEditor.CanChangeConfiguration()) return;
        if (group is null && !project.ConfigurationGroups.Any(g => g.MemberIds.Contains(id))) {
            MoveSidebarConfiguration(id, position);
        } else {
            MoveConfigurationToSidebarGroup(id, group, position);
        }
    }

    // A group's + offers the same choices as the sidebar's New configuration and adds the result to the group's end.
    private void OpenNewConfigurationMenu(WpfButton anchor, Guid? group = null)
    {
        if (!TaskPlanEditor.CanChangeGroup(group) || _projectPlan is not { } project) {
            return;
        }
        var menu = group is null ? new ConfigurationMenu { MinWidth = 254, HorizontalOffset = -1 }
            : new ConfigurationMenu { HorizontalOffset = -9 };
        menu.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "Brush.Surface.Popover");
        void Created(bool changed)
        {
            if (changed && group is { } target) {
                ExpandSidebarGroup(target);
                Sidebar.ConfigurationList.RevealConfiguration(project.ActiveConfigurationId);
            }
            ShowNewConfiguration(changed);
        }
        var empty = menu.Item("新建空配置", Symbol.Document16, action: () =>
            Created(TaskPlanEditor.CreateEmptyConfiguration(group)));
        empty.Name = "CreateEmptyConfigurationMenuItem";
        menu.Items.Add(empty);
        if (project.Presets.Count != 0) {
            var presets = menu.Item("从预设新建", Symbol.Apps16);
            presets.Name = "CreatePresetConfigurationMenuItem";
            var caption = menu.Item("项目预设");
            caption.Height = 24;
            caption.IsEnabled = false;
            presets.Items.Add(caption);
            foreach (var preset in project.Presets) {
                var item = menu.Item(preset.Label, action: () =>
                    Created(TaskPlanEditor.CreatePresetConfiguration(preset.Name, group)));
                AutomationProperties.SetName(item, $"从预设新建配置：{preset.Label}");
                presets.Items.Add(item);
            }
            menu.Items.Add(presets);
        }
        if (group is null) {
            menu.Items.Add(new Separator());
            var createGroup = menu.Item("新建组", Symbol.FolderAdd16, action: () => CreateSidebarGroup(null));
            createGroup.Name = "CreateGroupMenuItem";
            menu.Items.Add(createGroup);
        }
        ShowConfigurationMenu(menu, anchor);
    }

    private void ShowNewConfiguration(bool changed)
    {
        if (changed) {
            DismissSidebarOverlay();
            if (_section != MainSection.Home) {
                SwitchSection(MainSection.Home);
            }
            Sidebar.Home.Focus();
        }
    }

    private void OpenConfigurationMenu(Guid id, WpfButton anchor)
    {
        if (!TaskPlanEditor.CanChangeConfiguration() || _projectPlan is not { } project
            || project.Configurations.FirstOrDefault(c => c.Id == id) is not { } configuration) {
            return;
        }
        // The running configuration keeps its name and stays; everything else about it may change. A whole-group run
        // also keeps its group's members, their order and their participation as they are.
        var ownEditable = CurrentControls.CanEdit(id);
        var current = project.ConfigurationGroups.SingleOrDefault(g => g.MemberIds.Contains(id));
        var membershipEditable = CurrentControls.CanChangeGroup(current?.Id);
        var menu = new ConfigurationMenu { HorizontalOffset = -9 };
        var rename = menu.Item("重命名", Symbol.Edit16, "F2", () => {
            if (!TaskPlanEditor.CanRenameOrDelete(id)) return;
            if (id == project.ActiveConfigurationId && Sidebar.ConfigurationList.ActiveButton is null) {
                _configurationNameEditing.Begin(id, Header.ConfigurationNameInput, configuration.Name);
                return;
            }
            if (Sidebar.IsCollapsed) {
                ShowSidebar(collapsed: false);
            }
            Sidebar.ConfigurationList.BeginRename(id);
        });
        rename.Name = "RenameConfigurationMenuItem";
        rename.IsEnabled = ownEditable;
        menu.Items.Add(rename);
        var duplicate = menu.Item("创建副本", Symbol.Copy16, action: () =>
            ShowNewConfiguration(TaskPlanEditor.DuplicateConfiguration(id)));
        duplicate.Name = "DuplicateConfigurationMenuItem";
        duplicate.IsEnabled = membershipEditable;
        menu.Items.Add(duplicate);
        menu.Items.Add(ScheduleMenuItem(menu, project, id, "ScheduleConfigurationMenuItem"));
        menu.Items.Add(new Separator());
        var move = menu.Item("移到组", Symbol.Folder16);
        move.Name = "MoveToConfigurationGroupMenuItem";
        move.IsEnabled = membershipEditable;
        foreach (var group in project.ConfigurationGroups) {
            var selected = group.Id == current?.Id;
            var item = menu.Item(group.Name, selected ? Symbol.Checkmark16 : null,
                action: () => MoveConfigurationToSidebarGroup(id, group.Id));
            item.IsChecked = selected;
            item.IsEnabled = !selected && CurrentControls.CanChangeGroup(group.Id);
            move.Items.Add(item);
        }
        if (move.Items.Count > 0) move.Items.Add(new Separator());
        var create = menu.Item("新建组…", Symbol.FolderAdd16, action: () => CreateSidebarGroup(id));
        create.Name = "CreateConfigurationGroupMenuItem";
        move.Items.Add(create);
        menu.Items.Add(move);
        if (current is not null) {
            var remove = menu.Item("移出组", Symbol.FolderArrowUp16, action: () => MoveConfigurationToSidebarGroup(id, null));
            remove.Name = "RemoveFromConfigurationGroupMenuItem";
            remove.IsEnabled = membershipEditable;
            menu.Items.Add(remove);
            var participates = configuration.ParticipatesInGroupRun;
            var participation = menu.Item("参与组运行", participates ? Symbol.Checkmark16 : null,
                action: () => TaskPlanEditor.SetParticipatesInGroupRun(id, !participates));
            participation.Name = "ParticipateInGroupRunMenuItem";
            participation.IsChecked = participates;
            participation.IsEnabled = membershipEditable;
            menu.Items.Add(participation);
        }
        menu.Items.Add(new Separator());
        var delete = menu.Item("删除", Symbol.Delete16, action: () => TaskPlanEditor.DeleteConfiguration(id),
            destructive: true);
        delete.Name = "DeleteConfigurationMenuItem";
        delete.IsEnabled = ownEditable && membershipEditable && project.Configurations.Count > 1;
        menu.Items.Add(delete);
        ShowConfigurationMenu(menu, anchor);
    }

    // While a group runs its menu stays open to stopping it, even though the configurations are locked.
    private void OpenConfigurationGroupMenu(Guid id, WpfButton anchor)
    {
        var running = _lifecycle.Orchestration.Group?.GroupId == id;
        var editable = TaskPlanEditor.CanChangeConfiguration();
        if (!editable && !running) return;
        var project = _projectPlan!;
        var group = project.ConfigurationGroups.Single(g => g.Id == id);
        var menu = new ConfigurationMenu();
        var run = running ? menu.Item("停止整组", action: RequestGroupStop)
            : menu.Item("运行整组", action: () => ToggleGroupRun(id));
        run.Name = "RunConfigurationGroupMenuItem";
        run.IsEnabled = running || group.RunMembers(project.Configurations).Any();
        menu.Items.Add(run);
        menu.Items.Add(new Separator());
        var rename = menu.Item("重命名", Symbol.Edit16, "F2", () => Sidebar.ConfigurationList.BeginRename(id));
        rename.Name = "RenameConfigurationGroupMenuItem";
        rename.IsEnabled = editable;
        menu.Items.Add(rename);
        menu.Items.Add(ScheduleMenuItem(menu, _projectPlan, id, "ScheduleConfigurationGroupMenuItem"));
        menu.Items.Add(new Separator());
        var delete = menu.Item("删除组", Symbol.Delete16, action: () => TaskPlanEditor.DeleteConfigurationGroup(id),
            destructive: true);
        delete.Name = "DeleteConfigurationGroupMenuItem";
        delete.IsEnabled = editable && !running;
        menu.Items.Add(delete);
        ShowConfigurationMenu(menu, anchor);
    }

    private void ToggleGroupRun(Guid id)
    {
        if (_lifecycle.Orchestration.Group?.GroupId == id) {
            RequestGroupStop();
        } else {
            _ = TryStartGroupRunAsync(id, GroupRunMode.Manual);
        }
    }

    // Opens the schedule page on a configuration or a group; the note is the target's next scheduled run.
    private System.Windows.Controls.MenuItem ScheduleMenuItem(ConfigurationMenu menu, ProjectPlanModule project,
        Guid id, string name)
    {
        var schedule = CreateSidebarSchedulePreview(project).ListState(id);
        var item = menu.Item("设置定时", Symbol.Clock16, schedule.Outcome is not null ? schedule.Text : null, () => {
            DismissSidebarOverlay();
            ScheduleView.ShowTarget(id);
            SwitchSection(MainSection.Schedule);
        });
        item.Name = name;
        return item;
    }

    private void ShowConfigurationMenu(ConfigurationMenu menu, WpfButton anchor)
    {
        if (_configurationMenu is { } previous) {
            previous.IsOpen = false;
        }
        _configurationMenu = menu;
        anchor.ContextMenu = menu;
        menu.PlacementTarget = anchor;
        menu.Closed += (_, _) => {
            if (ReferenceEquals(_configurationMenu, menu)) {
                _configurationMenu = null;
            }
            if (ReferenceEquals(anchor.ContextMenu, menu)) {
                anchor.ContextMenu = null;
            }
        };
        menu.IsOpen = true;
    }

    // A Run locks only its own configuration, so a menu or a rename of another one survives its updates.
    private void ApplyConfigurationLockToShell(RuntimeControlState state)
    {
        var editable = state.CanChangeConfigurations;
        if (!editable || _configurationNameEditing.EditingId is { } editing && !state.CanEdit(editing)) {
            _configurationNameEditing.Cancel();
        }
        if (!editable && _configurationMenu is { } menu) {
            menu.IsOpen = false;
        }
        Sidebar.ApplyConfigurationLock(state);
        Header.AllowConfigurationMenu(editable,
            _projectPlan is { } project && state.CanEdit(project.ActiveConfigurationId));
    }
}
