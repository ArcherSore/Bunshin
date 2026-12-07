using Gui.Runtime;
using ProjectModel;
using Protocol;

namespace Gui.Views;

public partial class MainWindow
{
    private IReadOnlyList<ScheduleTarget> ScheduleTargets(ProjectPlanModule project) =>
        ScheduleTarget.InSidebarOrder(project.ConfigurationGroups, project.Configurations);

    // A group without a member to run never wins its minute; the schedule page and the scheduled start say so alike.
    internal const string NoRunMembersReason = "组里没有参与运行的配置";

    // The schedule page predicts a configuration that cannot run with the same check a scheduled start uses.
    private string? ScheduleInvalidReason(Guid targetId)
    {
        if (_projectPlan is not { } project) {
            return "项目未加载";
        }
        if (project.ConfigurationGroups.SingleOrDefault(g => g.Id == targetId) is { } group) {
            return group.RunMembers(project.Configurations).Any() ? null : NoRunMembersReason;
        }
        try {
            CreateConfigurationAttempt(project, targetId);
            return null;
        } catch (Exception exception) {
            return exception.Message;
        }
    }

    // Unfixed invalid drafts block the configuration like they block Start, without saving them.
    private RunStartAttempt CreateConfigurationAttempt(ProjectPlanModule project, Guid configurationId,
        IReadOnlyList<(PlanItemKind Kind, string Name)>? tail = null) =>
        project.CreateRunStartAttempt(configurationId, inputErrors: TaskPlanEditor.InvalidInputs(configurationId),
            tail: tail);

    // A missing id must not throw: a configuration deleted in the meantime only loses its name in the log.
    private string? ConfigurationName(Guid id) =>
        _projectPlan?.Configurations.FirstOrDefault(item => item.Id == id)?.Name;

    internal RunningConfiguration? RunningConfiguration => _lifecycle.Orchestration.RunningConfiguration;

    private RunningConfiguration? ClaimedConfiguration(Guid runId) =>
        _runRecords.ConfigurationForRun(runId) is { } id && ConfigurationName(id) is { } name ? new(id, name) : null;

    private void ApplyScheduleHeaderStatus(StatusTone tone, string runStatus)
    {
        var suffix = RunningConfiguration is { } configuration ? $" · {configuration.Name}" : "";
        (string Text, string? Brush) status = tone switch {
            StatusTone.Busy => ($"桌面分身{runStatus}{suffix}", "Brush.Warning"),
            StatusTone.Run => ($"桌面分身运行中{suffix}", "Brush.Success"),
            StatusTone.Bad => ($"桌面分身{runStatus}{suffix}", "Brush.Error"),
            StatusTone.Ok => ("桌面分身已就绪", "Brush.Success"),
            _ => ("桌面分身未启动", null)
        };
        Header.SetScheduleStatus(status.Text, status.Brush);
    }
}
