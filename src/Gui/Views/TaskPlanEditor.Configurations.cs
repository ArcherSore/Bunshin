using System.Windows.Input;
using Gui.Infrastructure;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace Gui.Views;

public sealed partial class TaskPlanEditor
{
    private bool _committingConfigurationInput;
    private Guid? _shownConfigurationId;

    internal Func<bool, bool>? CommitConfigurationName { get; set; }

    internal bool CommitFocusedConfigurationInput(bool unattended = false)
    {
        if (Keyboard.FocusedElement is WpfTextBox { Tag: OptionInputTag } editor) {
            return CommitOptionInput(editor, unattended);
        }
        return CommitConfigurationName?.Invoke(unattended) ?? true;
    }

    internal bool CanChangeConfiguration() => CanChangeConfiguration(allowInvalidDraft: false);

    private bool CanChangeConfiguration(bool allowInvalidDraft) => Project is not null && Editable
        && (CommitFocusedConfigurationInput() || allowInvalidDraft
            && Keyboard.FocusedElement is WpfTextBox { Tag: OptionInputTag tag } editor
            && _invalidInputDrafts.TryGetValue(tag.Key, out var draft) && draft.Text == GetInputText(editor));

    internal bool CreateEmptyConfiguration(Guid? groupId = null) => ChangeConfiguration(() => {
        var id = Project!.CreateConfiguration(groupId);
        _logger.Info($"已新建配置{AppLogger.Field("name", ConfigurationName(id))}"
            + (groupId is { } group ? AppLogger.Field("group", ConfigurationGroupName(group)) : ""));
    });

    internal bool CreatePresetConfiguration(string name, Guid? groupId = null) => ChangeConfiguration(() => {
        var id = Project!.CreateConfigurationFromPreset(name, groupId);
        _logger.Info($"已从预设新建配置{AppLogger.Field("preset", name)}"
            + AppLogger.Field("name", ConfigurationName(id))
            + (groupId is { } group ? AppLogger.Field("group", ConfigurationGroupName(group)) : ""));
    });

    internal Guid? CreateConfigurationGroup(Guid? withConfiguration)
    {
        Guid id = default;
        var changed = ChangeConfiguration(() => {
            id = Project!.CreateConfigurationGroup(withConfiguration);
            _logger.Info($"已新建配置组{AppLogger.Field("name", ConfigurationGroupName(id))}"
                + (withConfiguration is { } member ? AppLogger.Field("member", ConfigurationName(member)) : ""));
        }, groupsOnly: true);
        return changed ? id : null;
    }

    // A blank name abandons the edit, as for a configuration name.
    internal bool RenameConfigurationGroup(Guid id, string name, bool unattended) =>
        string.IsNullOrWhiteSpace(name) ? Project is not null && Editable : ChangeConfiguration(() => {
            var from = ConfigurationGroupName(id);
            Project!.RenameConfigurationGroup(id, name);
            if (from != name.Trim()) {
                _logger.Info($"已重命名配置组{AppLogger.Field("from", from)}{AppLogger.Field("to", name.Trim())}");
            }
        }, unattended ? System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw : null, groupsOnly: true);

    internal bool DeleteConfigurationGroup(Guid id) => ChangeConfiguration(() => {
        var name = ConfigurationGroupName(id);
        Project!.DeleteConfigurationGroup(id);
        _logger.Info($"已删除配置组{AppLogger.Field("name", name)}");
    }, groupsOnly: true);

    internal bool MoveConfigurationToGroup(Guid id, Guid? groupId, int? position = null) => ChangeConfiguration(() => {
        Project!.MoveConfigurationToGroup(id, groupId, position);
        _logger.Info($"已移动配置{AppLogger.Field("name", ConfigurationName(id))}"
            + AppLogger.Field("to", groupId is { } group ? ConfigurationGroupName(group) : "未分组"));
    }, groupsOnly: true);

    internal bool MoveConfiguration(Guid id, int position) => ChangeConfiguration(() => {
        Project!.MoveConfiguration(id, position);
        _logger.Info($"已调整配置顺序{AppLogger.Field("name", ConfigurationName(id))}"
            + AppLogger.Field("position", position + 1));
    }, groupsOnly: true);

    internal bool SetParticipatesInGroupRun(Guid id, bool participates) => ChangeConfiguration(() => {
        Project!.SetParticipatesInGroupRun(id, participates);
        _logger.Info($"已{(participates ? "加入" : "退出")}组运行{AppLogger.Field("name", ConfigurationName(id))}");
    }, groupsOnly: true);

    internal bool MoveConfigurationGroup(Guid id, int position) => ChangeConfiguration(() => {
        Project!.MoveConfigurationGroup(id, position);
        _logger.Info($"已调整配置组顺序{AppLogger.Field("name", ConfigurationGroupName(id))}"
            + AppLogger.Field("position", position + 1));
    }, groupsOnly: true);

    private string ConfigurationGroupName(Guid id) => Project!.ConfigurationGroups.Single(g => g.Id == id).Name;

    internal bool ActivateConfiguration(Guid id) => Project?.ActiveConfigurationId == id
        || ChangeConfiguration(() => {
            var from = Project!.ActiveConfigurationId;
            Project.ActivateConfiguration(id);
            _logger.Info($"已切换配置{AppLogger.Field("from", ConfigurationName(from))}"
                + AppLogger.Field("to", ConfigurationName(id)));
        }, allowInvalidDraft: true);

    internal bool DuplicateConfiguration(Guid id) => ChangeConfiguration(() => {
        var copy = Project!.DuplicateConfiguration(id);
        _logger.Info($"已创建配置副本{AppLogger.Field("from", ConfigurationName(id))}"
            + AppLogger.Field("name", ConfigurationName(copy)));
    });

    internal void DeleteConfiguration(Guid id) => ChangeConfiguration(() => {
        var name = ConfigurationName(id);
        if (Project!.DeleteConfiguration(id)) {
            _logger.Info($"已删除配置{AppLogger.Field("name", name)}"
                + AppLogger.Field("active", ConfigurationName(Project.ActiveConfigurationId)));
            ConfigurationDeleted?.Invoke(this, id);
        }
    });

    internal bool RenameConfiguration(Guid id, string name, bool unattended)
    {
        if (!Editable || Project is not { } project) {
            return false;
        }
        if (string.IsNullOrWhiteSpace(name)) {
            return true;
        }
        try {
            var from = ConfigurationName(id);
            project.RenameConfiguration(id, name);
            if (ConfigurationName(id) != from) {
                _logger.Info($"已重命名配置{AppLogger.Field("from", from)}"
                    + AppLogger.Field("to", ConfigurationName(id)));
            }
            ConfigurationsRendered?.Invoke(this, project);
            return true;
        } catch (Exception exception) when (!unattended) {
            _editFailed("保存配置名称失败", exception);
            return false;
        }
    }

    private string? ConfigurationName(Guid id) =>
        Project?.Configurations.FirstOrDefault(item => item.Id == id)?.Name;

    // A scheduled start has already saved the activation, so the workspace only follows it.
    internal void RenderActivatedConfiguration(Guid configurationId) =>
        RenderConfigurationChange(_shownConfigurationId != configurationId);

    private void RenderConfigurationChange(bool switched)
    {
        if (switched) {
            _addedSinceShelfOpened.Clear();
            UpdateAddedTasks();
        }
        PlanEdited?.Invoke(this, EventArgs.Empty);
        _expandedTask = null;
        _pressedPlanHeader = null;
        ClearPlanDragFeedback();
        RenderTaskPlan();
    }

    // An unattended activation supplies its own failure reporting, without a dialog nobody can answer.
    // Configuration groups change only the sidebar, so the shown plan and its expanded task stay as they are.
    internal bool ChangeConfiguration(Action change, Action<Exception>? unattendedFailure = null,
        bool allowInvalidDraft = false, bool groupsOnly = false)
    {
        try {
            if (!CanChangeConfiguration(allowInvalidDraft)) {
                unattendedFailure?.Invoke(new InvalidOperationException("无法切换到所选配置。"));
                return false;
            }
            var project = Project!;
            var previous = project.ActiveConfigurationId;
            change();
            if (groupsOnly) {
                ConfigurationsRendered?.Invoke(this, project);
                RefreshConfigurationValidity(project);
            } else {
                RenderConfigurationChange(project.ActiveConfigurationId != previous);
            }
            return true;
        } catch (Exception exception) {
            if (unattendedFailure is not null) {
                unattendedFailure(exception);
            } else {
                HandleProjectEditError("保存任务配置失败", exception);
            }
            return false;
        }
    }

    private bool CommitOptionInput(WpfTextBox textBox, bool unattended = false)
    {
        var text = GetInputText(textBox);
        if (_updatingOptionEditors || _committingConfigurationInput || !Editable
            || textBox.Tag is not OptionInputTag tag || tag.Submitted && text == tag.Value) {
            return true;
        }
        if (_invalidInputDrafts.TryGetValue(tag.Key, out var draft) && draft.Text == text) {
            return false;
        }
        _committingConfigurationInput = true;
        try {
            if (Project!.CheckInputValue(tag.OptionName, tag.InputName, text) is { } problem) {
                // A rejected value is a typo, not a failure: keep the text and explain it under the field.
                // The saved value is unchanged; the draft survives re-rendering until it is fixed or Esc restores it.
                var message = tag.PatternMessage ?? problem;
                _invalidInputDrafts[tag.Key] = new InputDraft(text, message);
                ShowOptionInputError(textBox, message);
                RefreshParameterDisplays();
                _logger.Info($"input 未通过校验，未保存：option={tag.OptionName}，input={tag.InputName}。 ");
                return false;
            }
            Project.SetInputValue(tag.ConfigurationId, tag.OptionName, tag.InputName, text);
            _invalidInputDrafts.Remove(tag.Key);
            textBox.Tag = tag with { Value = text, Submitted = true };
            PlanEdited?.Invoke(this, EventArgs.Empty);
            ShowOptionInputError(textBox, null);
            RefreshAfterOptionSaved();
            return true;
        } catch (Exception exception) when (!unattended) {
            SetInputText(textBox, tag.Value);
            textBox.Tag = tag with { Submitted = true };
            _editFailed("保存 input option 失败", exception);
            ShowProjectValidationError(exception);
            return false;
        } finally {
            _committingConfigurationInput = false;
        }
    }
}
