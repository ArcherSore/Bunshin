using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Windows;
using Gui.Models;
using Gui.Runtime;
using Gui.Worker;
using Protocol;

namespace Gui.Views;

// Runs the participating members of a configuration group one after another, each through the scheduled
// change-over. RunOrchestration.Group is the only record of the run; this driver only moves it to the next member.
public partial class MainWindow
{
    private const string GroupStoppedReason = "已停止整组";

    internal GroupRunState? CurrentGroupRun => _lifecycle.Orchestration.Group;

    // Starts that only run when nothing else does give way to a forced scheduled start and to a group run.
    private bool StartsYield => _forcedStartsInProgress != 0 || _lifecycle.Orchestration.Group != null;

    private static string GroupLabel(GroupRunMode mode) => mode == GroupRunMode.Manual ? "配置组" : ScheduleLabel;

    // Called on the GUI dispatcher. Returns once the first member is submitted or the group could not start, as
    // TryStartScheduledRunAsync does; the remaining members follow. A busy environment is reported, not queued.
    internal async Task<ScheduledRunResult> TryStartGroupRunAsync(Guid groupId, GroupRunMode mode,
        string? policyTime = null)
    {
        var project = _projectPlan!;
        var group = project.ConfigurationGroups.Single(g => g.Id == groupId);
        ImmutableArray<Guid> members = [.. group.RunMembers(project.Configurations)];
        if (members.IsEmpty) return new(ScheduledRunDisposition.Invalid, Reason: "组内没有参与运行的配置");
        var start = new GroupRunState(Guid.NewGuid(), groupId, group.Name, mode, members, 0);
        var exitGeneration = _exitGeneration;
        var previous = _lifecycle.ReadOrchestration().Scheduled;
        ScheduledRunResult? result = null;
        if (!StartsYield) {
            await _environment.TryRunExclusiveAsync(async () =>
                result = await StartGroupInGateAsync(start, previous, exitGeneration, policyTime));
        }
        result ??= new(ScheduledRunDisposition.Busy, Reason: ScheduledStartClosing(exitGeneration)
            ? "应用正在退出" : "正在运行其他任务");
        if (mode == GroupRunMode.Manual && result.Disposition == ScheduledRunDisposition.Busy) {
            AddActivityEntry(new(_scheduleClock.GetLocalNow(), LogLevel.Info, $"跳过运行整组：{result.Reason}"));
        }
        return result;
    }

    internal void RequestGroupStop()
    {
        if (_lifecycle.Orchestration.Group is not { } group) return;
        _lifecycle.SetGroup(group with { StopRequested = true });
        StopRunButton_Click(this, new RoutedEventArgs());
    }

    private async Task<ScheduledRunResult> StartGroupInGateAsync(GroupRunState start, ScheduledSettlement? previous,
        int exitGeneration, string? policyTime)
    {
        var admission = await AdmitInGateAsync(start.Name, force: false, previous, exitGeneration,
            () => (null, start.Name));
        if (admission.Refused is { } refused) return refused;
        _lifecycle.SetGroup(start);
        // Once admitted, the group owns the opportunity whatever becomes of its members.
        var first = await RunMembersInGateAsync(start.RunId, exitGeneration, admission.HadSession, policyTime);
        return new(ScheduledRunDisposition.Admitted, first.RunId, first.Reason);
    }

    // Holds the gate from one member to the next until a member is submitted; an invalid member or a failed
    // preparation moves straight on to the next one.
    private async Task<ScheduledRunResult> RunMembersInGateAsync(Guid runId, int exitGeneration, bool hadSession,
        string? policyTime = null)
    {
        var result = new ScheduledRunResult(ScheduledRunDisposition.Busy, Reason: GroupStoppedReason);
        while (Owns(runId, out var state)) {
            if (state.StopRequested) {
                EndGroupRun(state, "已停止");
                break;
            }
            var id = state.Members[state.Index];
            var label = GroupLabel(state.Mode);
            var name = ConfigurationName(id) ?? id.ToString();
            var project = _projectPlan;
            var last = state.Index == state.Members.Length - 1;
            if (ValidateScheduledStart(project, id, name, out var attempt, label) is { } invalid) {
                result = invalid;
            } else {
                name = ConfigurationName(id) ?? name;
                var progress = $"{state.Index + 1}/{state.Members.Length}";
                var changed = await ChangeOverAsync(project!, id, name, attempt!, hadSession, exitGeneration,
                    $"启动「{name}」（{(policyTime is null ? progress : $"{policyTime}，{progress}")}）",
                    keepEnvironment: state.Mode == GroupRunMode.Manual || !last, label,
                    () => !Owns(runId, out var current) || current.StopRequested);
                result = changed.Result;
                if (result.RunId.HasValue) {
                    _ = FollowGroupMemberAsync(runId, _lifecycle.Orchestration.Scheduled!.Key, exitGeneration);
                    break;
                }
                if (changed.OldSessionUnconfirmed || result.Disposition == ScheduledRunDisposition.Busy
                    || ScheduledStartClosing(exitGeneration)) {
                    if (Owns(runId, out var current)) {
                        EndGroupRun(current, result.Reason == GroupStoppedReason ? "已停止" : "已中止");
                    }
                    break;
                }
            }
            policyTime = null;
            hadSession = _sessionManager.HasChildSession;
            if (!Owns(runId, out var now) || now.StopRequested) continue;
            if (last) {
                EndGroupRun(now, "已结束");
                break;
            }
            _lifecycle.SetGroup(now with { Index = now.Index + 1 });
        }
        return result;
    }

    private async Task FollowGroupMemberAsync(Guid runId, RunKey key, int exitGeneration)
    {
        var terminal = await SettledAsync(key);
        if (!Owns(runId, out var state)) return;
        if (state.StopRequested || terminal == RunState.Cancelled) {
            EndGroupRun(state, "已停止");
            return;
        }
        if (state.Index == state.Members.Length - 1) {
            EndGroupRun(state, "已结束");
            return;
        }
        _lifecycle.SetGroup(state with { Index = state.Index + 1 });
        try {
            // Queued, so the gap between members cannot be taken by a start that would otherwise yield.
            await _environment.RunExclusiveAsync(() => NextMemberInGateAsync(runId, exitGeneration));
        } catch (OperationCanceledException) when (ScheduledStartClosing(exitGeneration)) {
            if (Owns(runId, out var current)) EndGroupRun(current, "已中止");
        }
    }

    private async Task NextMemberInGateAsync(Guid runId, int exitGeneration)
    {
        if (!Owns(runId, out var state)) return;
        if (ScheduledPriorityBlocker(_lifecycle.ReadOrchestration()) != null || ScheduledStartClosing(exitGeneration)
            || _environment.EndUnconfirmed) {
            EndGroupRun(state, "已中止");
            return;
        }
        // The previous member's result notice goes out before the next member is activated.
        await _lifecycle.IssuePendingPresentationsAsync();
        await RunMembersInGateAsync(runId, exitGeneration, _sessionManager.HasChildSession);
    }

    // Completes with the Run's terminal state, or null when it settled without one.
    private Task<RunState?> SettledAsync(RunKey key)
    {
        var settled = new TaskCompletionSource<RunState?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            var run = _lifecycle.Orchestration.Lifecycle.Runs.GetValueOrDefault(key);
            if (run is { Settled: false }) return;
            _lifecycle.Changed -= Check;
            settled.SetResult(run?.TerminalState);
        }
        _lifecycle.Changed += Check;
        Check();
        return settled.Task;
    }

    // Ending the environment outranks the group; once accepted the remaining members never start.
    private void AbortGroupRunForManualEnd()
    {
        if (_lifecycle.Orchestration.Group is { } group) EndGroupRun(group, "已中止");
    }

    private bool Owns(Guid runId, [NotNullWhen(true)] out GroupRunState? state)
    {
        state = _lifecycle.Orchestration.Group;
        return state?.RunId == runId;
    }

    private void EndGroupRun(GroupRunState state, string outcome)
    {
        _lifecycle.SetGroup(null);
        AddScheduleActivity($"整组「{state.Name}」{outcome}", label: GroupLabel(state.Mode));
    }
}
