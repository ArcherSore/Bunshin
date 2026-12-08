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
    // TryStartScheduledRunAsync does; the remaining members follow. A busy environment is reported, not queued; a
    // forced scheduled start counts down before it replaces what runs.
    internal async Task<ScheduledRunResult> TryStartGroupRunAsync(Guid groupId, GroupRunMode mode)
    {
        var project = _projectPlan!;
        var group = project.ConfigurationGroups.Single(g => g.Id == groupId);
        ImmutableArray<Guid> members = [.. group.RunMembers(project.Configurations)];
        var scheduled = mode == GroupRunMode.Scheduled;
        if (members.IsEmpty) {
            if (scheduled) ReportScheduledSkip(group.Id, group.Name, NoRunMembersReason);
            return new(ScheduledRunDisposition.Invalid, Reason: NoRunMembersReason);
        }
        var start = new GroupRunState(Guid.NewGuid(), groupId, group.Name, mode, members, 0);
        var force = scheduled && _settings.ForceScheduledStart.Value;
        return await TryStartScheduledAsync(() => start.Name, force,
            (name, reason) => ReportScheduledSkip(groupId, name, reason, scheduled ? RunTriggerKind.Scheduled : RunTriggerKind.Manual),
            _ => ValidateGroupMembers(start),
            (_, countdownElapsed, previous, exitGeneration) =>
                StartGroupInGateAsync(start, previous, exitGeneration, force, countdownElapsed));
    }

    // Replacing what runs is destructive, so a group none of whose members can run reports each of them, returns the
    // last one's refusal and stays out. Null when some member can run.
    private ScheduledRunResult? ValidateGroupMembers(GroupRunState state)
    {
        var members = state.Members;
        if (members.Any(id => ScheduleInvalidReason(id) is null)) return null;
        ScheduledRunResult? refusal = null;
        for (var i = 0; i < members.Length; i++) {
            var id = members[i];
            refusal = ValidateScheduledStart(_projectPlan, id, ConfigurationName(id) ?? id.ToString(), out _,
                trigger: MemberTrigger(state, i));
        }
        return refusal;
    }

    // Stopping ends the group at once, whatever its member is doing. A member that has been submitted is stopped as
    // soon as the Stop control would allow it; a member being prepared is never submitted.
    internal void RequestGroupStop()
    {
        if (_lifecycle.Orchestration.Group is not { } group) return;
        EndGroupRun(group, "已停止");
        _groupMemberStop = group.Member;
        StopGroupMemberWhenStoppable();
    }

    // A Run whose group was stopped, until it is stopped or settles. Checked on every runtime refresh.
    private RunKey? _groupMemberStop;

    private void StopGroupMemberWhenStoppable()
    {
        if (_groupMemberStop is not { } key) return;
        if (_lifecycle.Orchestration.Lifecycle.Runs.GetValueOrDefault(key) is not { Settled: false }) {
            _groupMemberStop = null;
        } else if (CurrentControls.Action is RuntimeAction.Stop { Enabled: true }
            && _workerSnapshot.WorkerSnapshot?.ActiveRun?.RunId == key.RunId) {
            _groupMemberStop = null;
            StopRunButton_Click(this, new RoutedEventArgs());
        }
    }

    private async Task<ScheduledRunResult> StartGroupInGateAsync(GroupRunState start, ScheduledSettlement? previous,
        int exitGeneration, bool force, bool countdownElapsed)
    {
        var admission = await AdmitInGateAsync(start.Name, [start.GroupId], force, previous, exitGeneration,
            () => (null, start.Name));
        if (admission.Refused is { } refused) return refused;
        if (force && ForcedReplacement(admission, countdownElapsed) is { } notYet) return notYet;
        _lifecycle.SetGroup(start);
        // Once admitted, the group owns the opportunity whatever becomes of its members.
        var first = await DriveGroupAsync(start.RunId, null,
            () => RunMembersInGateAsync(start.RunId, exitGeneration, admission.HadSession, countdownElapsed ? start.Name : null));
        return new(ScheduledRunDisposition.Admitted, first.RunId, first.Reason);
    }

    // Each step of the driver ends with a newly submitted member or with the group over, however it leaves.
    private async Task<T> DriveGroupAsync<T>(Guid runId, RunKey? member, Func<Task<T>> step)
    {
        try {
            return await step();
        } finally {
            if (Owns(runId, out var state) && state.Member == member) EndGroupRun(state, "已中止");
        }
    }

    private static RunTrigger MemberTrigger(GroupRunState state, int index) =>
        new(state.Mode == GroupRunMode.Manual ? RunTriggerKind.Manual : RunTriggerKind.Scheduled,
            new(state.Name, index + 1, state.Members.Length));

    // Holds the gate from one member to the next until a member is submitted; an invalid member or a failed
    // preparation moves straight on to the next one.
    private async Task<ScheduledRunResult> RunMembersInGateAsync(Guid runId, int exitGeneration, bool hadSession,
        string? forcedBy = null)
    {
        string? forcedEntry = null;
        var result = new ScheduledRunResult(ScheduledRunDisposition.Busy, Reason: GroupStoppedReason);
        while (Owns(runId, out var state)) {
            var id = state.Members[state.Index];
            var label = GroupLabel(state.Mode);
            var name = ConfigurationName(id) ?? id.ToString();
            var project = _projectPlan;
            var last = state.Index == state.Members.Length - 1;
            var trigger = MemberTrigger(state, state.Index);
            if (ValidateScheduledStart(project, id, name, out var attempt, label, trigger) is { } invalid) {
                result = invalid;
            } else {
                name = ConfigurationName(id) ?? name;
                var changed = await ChangeOverAsync(project!, id, name, attempt!, hadSession, exitGeneration, startLine: null,
                    keepEnvironment: state.Mode == GroupRunMode.Manual || !last, trigger, label,
                    stopRequested: () => !Owns(runId, out _),
                    // The stop check just before leaves the group owned here.
                    submitting: key => _lifecycle.SetGroup(_lifecycle.Orchestration.Group! with { Member = key }),
                    forcedBy: forcedBy, forcedEntry: forcedEntry);
                forcedEntry = changed.ForcedEntry;
                forcedBy = null;
                result = changed.Result;
                if (result.RunId.HasValue) {
                    if (Owns(runId, out var current)) _ = FollowGroupMemberAsync(runId, current.Member!.Value, exitGeneration);
                    break;
                }
                if (changed.OldSessionUnconfirmed || result.Disposition == ScheduledRunDisposition.Busy
                    || ScheduledStartClosing(exitGeneration)) {
                    if (Owns(runId, out var current)) EndGroupRun(current, "已中止");
                    break;
                }
            }
            hadSession = _sessionManager.HasChildSession;
            if (!Owns(runId, out var now)) break;
            if (last) {
                EndGroupRun(now, "已结束");
                break;
            }
            _lifecycle.SetGroup(now with { Index = now.Index + 1 });
        }
        return result;
    }

    private Task FollowGroupMemberAsync(Guid runId, RunKey key, int exitGeneration) =>
        DriveGroupAsync(runId, key, async () => {
            var settled = await WaitForGroupMemberAsync(key);
            if (!Owns(runId, out var state)) return true;
            if (settled is { Admitted: true } or { TerminalState: not null })
                state = state with { LastExecutedMember = key };
            if (settled?.TerminalState == RunState.Cancelled) {
                EndGroupRun(state, "已停止");
                return true;
            }
            if (state.Index == state.Members.Length - 1) {
                EndGroupRun(state, "已结束");
                return true;
            }
            _lifecycle.SetGroup(state with { Index = state.Index + 1 });
            try {
                // Queued, so the gap between members cannot be taken by a start that would otherwise yield.
                await _environment.RunExclusiveAsync(() => NextMemberInGateAsync(runId, exitGeneration));
            } catch (OperationCanceledException) when (ScheduledStartClosing(exitGeneration)) {
                // The step's end below finishes the group.
            }
            return true;
        });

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

    // Completes once the Run has settled, or once its faulted Worker leaves the result unconfirmed: the reducer
    // reports that as "任务未能确认结束" and no later evidence settles it.
    private Task<TrackedRun?> WaitForGroupMemberAsync(RunKey key, bool untilAdmitted = false)
    {
        var settled = new TaskCompletionSource<TrackedRun?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            var run = _lifecycle.Orchestration.Lifecycle.Runs.GetValueOrDefault(key);
            if (run is { Settled: false, SeenFaulted: false } && !(untilAdmitted && run.Admitted)) return;
            _lifecycle.Changed -= Check;
            settled.SetResult(run);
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

    // During preparation Member still identifies the previous submission.
    private void EndGroupRun(GroupRunState state, string outcome)
    {
        _lifecycle.SetGroup(null);
        var message = $"整组「{state.Name}」{outcome}";
        _logger.Info(message);
        if (state.Member is { } member) _ = WriteOutcomeAsync(member);

        async Task WriteOutcomeAsync(RunKey submitted)
        {
            // Stop can arrive between sending run.start and receiving its acceptance or rejection.
            var run = await WaitForGroupMemberAsync(submitted, untilAdmitted: true);
            var last = run is { Admitted: true } or { TerminalState: not null } ? submitted : state.LastExecutedMember;
            if (last is { } actual) AddRunActivity(actual.RunId, message);
        }
    }
}
