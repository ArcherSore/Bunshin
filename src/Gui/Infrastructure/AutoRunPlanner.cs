using ProjectModel;
using Gui.Views;
using Gui.Worker;

namespace Gui.Infrastructure;

internal sealed record AutoRunTarget(Guid Id, string Name)
{
    internal static AutoRunTarget[] Of(ProjectPlanModule project) =>
        project.Configurations.Select(item => new AutoRunTarget(item.Id, item.Name)).ToArray();
}

// SkipReason is set when the launch asked for an auto-run that cannot happen; it is for the log. Notice is set when
// the command line asked for it, so nobody is watching and the user is told too; the other skips are normal.
internal sealed record AutoRunDecision(Guid? ConfigurationId, string? SkipReason = null, string? Notice = null,
    Guid? SkippedConfigurationId = null);

// Decides, for one launch, whether to start a Task Configuration by itself and which one.
internal static class AutoRunPlanner
{
    internal static bool RuntimeAllows(RuntimeAction action, WorkerCoordinatorSnapshot worker) =>
        action switch {
            RuntimeAction.Prepare { Enabled: true } => worker.NoLiveAdmissionOrFreshIdle,
            RuntimeAction.Start { Enabled: true } or RuntimeAction.Retry { Target: RetryTarget.Start, Enabled: true } => true,
            RuntimeAction.Start { Blocker: StartBlocker.NoTasks or StartBlocker.ConfigurationInvalid }
                or RuntimeAction.Retry { Target: RetryTarget.Start,
                    Blocker: StartBlocker.NoTasks or StartBlocker.ConfigurationInvalid } => worker.FreshIdle,
            _ => false
        };

    // --instance only applies to --autostart, and a selector that does not resolve to exactly one configuration
    // never falls back to the configured one: a script must not run the wrong configuration.
    internal static AutoRunDecision Decide(LaunchCommand command, Guid? configured, bool onManualLaunch,
        IReadOnlyList<AutoRunTarget> configurations, bool canStart, bool endUnconfirmed = false)
    {
        if (!command.AutoStart && !onManualLaunch) {
            return Skip(null);
        }
        var byInstance = command.AutoStart && command.Instance is not null;
        var target = byInstance
            ? Resolve(command.Instance!, configurations)
            : configurations.FirstOrDefault(item => item.Id == configured);
        if (target is not null) {
            var reason = endUnconfirmed ? "运行环境状态未知" : "运行环境未就绪或正被占用";
            return canStart ? new AutoRunDecision(target.Id)
                : new AutoRunDecision(null, $"配置“{target.Name}”当前不能准备或开始任务，{reason}",
                    command.AutoStart ? $"运行环境暂时无法开始任务，未执行“{target.Name}”。" : null, target.Id);
        }
        return byInstance
            ? Skip($"--instance \"{command.Instance}\" 没有匹配到唯一的配置",
                $"没有找到唯一的配置“{command.Instance}”，未执行任务。")
            : Skip("没有选择要自动执行的配置，或所选配置已不存在");
    }

    private static AutoRunDecision Skip(string? reason, string? notice = null) => new(null, reason, notice);

    private static AutoRunTarget? Resolve(string selector, IReadOnlyList<AutoRunTarget> configurations)
    {
        if (Guid.TryParse(selector, out var id) && configurations.FirstOrDefault(item => item.Id == id) is { } byId) {
            return byId;
        }
        var named = configurations.Where(item => item.Name == selector).ToArray();
        return named.Length == 1 ? named[0] : null;
    }
}
