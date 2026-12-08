using Gui.Worker;
using Gui.Runtime;
using Gui.Models;
using ProjectModel;
using Protocol;

namespace Gui.Views;

internal enum ScheduledRunDisposition { Invalid, Busy, Failed, CountdownRequired, Admitted }

internal sealed record ScheduledRunResult(
    ScheduledRunDisposition Disposition, Guid? RunId = null, string? Reason = null);

internal sealed record ForcedScheduledStartCountdown(string ConfigurationName, DateTimeOffset Deadline, Action Cancel);

public partial class MainWindow
{
    private static readonly TimeSpan ForcedStartDuration = TimeSpan.FromSeconds(10);
    private TaskCompletionSource<bool>? _forcedStartCountdown;
    private int _forcedStartsInProgress;
    private int _exitGeneration;
    private const string TrackedQuitReason = "命令行任务尚未结束，须等待退出";
    private string? ScheduledPriorityBlocker(RunOrchestration view) =>
        view.HasTrackedQuitRun ? TrackedQuitReason : _environment.ManualEndPending ? ManualEndReason : null;
    internal event EventHandler<ForcedScheduledStartCountdown>? ForcedScheduledStartPending;
    internal event EventHandler? ForcedScheduledStartEnded;

    private const string ScheduleLabel = "定时";

    private IEnumerable<(Guid Id, RunTrigger Trigger)> ActivityTargets(Guid targetId, RunTriggerKind kind)
    {
        if (_projectPlan is { } project && project.ConfigurationGroups.FirstOrDefault(g => g.Id == targetId) is { } group) {
            var participating = group.RunMembers(project.Configurations).ToArray();
            var members = participating.Length == 0 ? group.MemberIds : participating;
            for (var i = 0; i < members.Count; i++)
                yield return (members[i], new(kind, new(group.Name, i + 1, members.Count)));
        } else if (ConfigurationName(targetId) != null) {
            yield return (targetId, new(kind));
        }
    }

    private bool ReportScheduledStartFailure(IEnumerable<Guid> targets, string name, string reason,
        Exception? exception = null, string label = ScheduleLabel, Guid? runId = null, RunTrigger? trigger = null)
    {
        var message = $"「{name}」未能启动：{reason}";
        _logger.Error(message, exception);
        if (runId is { } submitted) {
            AddRunActivity(submitted, message, LogLevel.Error);
        } else {
            // Validation or preparation failed before submission. The attempted start has no Worker binding.
            foreach (var (id, targetTrigger) in targets.SelectMany(id => ActivityTargets(id, RunTriggerKind.Scheduled))) {
                var heading = new RunLogHeader(Guid.NewGuid(), trigger ?? targetTrigger, _scheduleClock.GetLocalNow()) {
                    Status = RunLogStatus.Failed
                };
                AddActivity(id, heading, new(heading.StartedAt, LogLevel.Error, message, heading.RunId));
            }
        }
        return Notify(new($"{label}任务未能启动", $"「{name}」：{reason}", true, "开始任务失败", exception));
    }

    private void ReportScheduledSkip(Guid targetId, string name, string reason, RunTriggerKind kind = RunTriggerKind.Scheduled)
    {
        _logger.Info($"跳过「{name}」：{reason}");
        foreach (var (id, trigger) in ActivityTargets(targetId, kind)) RecordSkippedRun(id, trigger, reason);
    }

    internal event EventHandler<RunSnapshot>? ScheduledRunCompleted;

    // Called on the GUI dispatcher. Invalid leaves the opportunity to the next candidate.
    internal Task<ScheduledRunResult> TryStartScheduledRunAsync(Guid configurationId, string? policyTime = null)
    {
        var force = _settings.ForceScheduledStart.Value;
        // A configuration deleted in the meantime keeps the name it was last known by.
        var known = configurationId.ToString();
        return TryStartScheduledAsync(() => known = ConfigurationName(configurationId) ?? known, force,
            (name, reason) => ReportScheduledSkip(configurationId, name, reason),
            name => ValidateScheduledStart(_projectPlan, configurationId, name, out _),
            (name, countdownElapsed, previous, exitGeneration) => StartScheduledRunInGateAsync(configurationId, name,
                policyTime, force, countdownElapsed, previous, exitGeneration));
    }

    // The start of a configuration or a whole group: a busy environment is skipped, and a forced start counts down
    // before it replaces a running task. validate runs before the countdown; startInGate runs inside the gate.
    private async Task<ScheduledRunResult> TryStartScheduledAsync(Func<string> currentName, bool force,
        Action<string, string> reportSkip, Func<string, ScheduledRunResult?> validate,
        Func<string, bool, ScheduledSettlement?, int, Task<ScheduledRunResult>> startInGate)
    {
        var name = currentName();
        ScheduledRunResult? result = null;
        var view = _lifecycle.ReadOrchestration();
        if (ScheduledPriorityBlocker(view) is { } priorityReason) {
            reportSkip(name, priorityReason);
            return new(ScheduledRunDisposition.Busy, Reason: priorityReason);
        }
        if (_environment.EndUnconfirmed) {
            const string reason = "运行环境状态未知";
            reportSkip(name, reason);
            return new(ScheduledRunDisposition.Busy, Reason: reason);
        }
        var exitGeneration = _exitGeneration;
        var dueMinute = CurrentScheduleMinute();
        async Task StartInGateAsync(bool countdownElapsed)
        {
            result = await startInGate(name, countdownElapsed, view.Scheduled, exitGeneration);
        }
        if (force && !ScheduledStartClosing(exitGeneration)) {
            _forcedStartsInProgress++;
            try {
                // A group between members has no Active Run, but replacing it still stops a task.
                if (_workerCoordinator.Snapshot is { NoLiveAdmission: false, WorkerSnapshot.ActiveRun: not null }
                    || _lifecycle.Orchestration.Group != null) {
                    result = validate(name) ?? new(ScheduledRunDisposition.CountdownRequired);
                } else {
                    await _environment.RunExclusiveAsync(() => StartInGateAsync(false));
                }
                if (result?.Disposition == ScheduledRunDisposition.CountdownRequired) {
                    if (ScheduledPriorityBlocker(_lifecycle.ReadOrchestration()) is { } beforeCountdown) {
                        result = new(ScheduledRunDisposition.Busy, Reason: beforeCountdown);
                    } else if (CurrentScheduleMinute() != dueMinute) {
                        result = new(ScheduledRunDisposition.Busy, Reason: "当前时间已离开本次定时的分钟");
                    } else if (!ScheduledStartClosing(exitGeneration)) {
                        name = currentName();
                        if (await WaitForForcedScheduledStartAsync(name, reportSkip, exitGeneration)) {
                            await _environment.RunExclusiveAsync(() => StartInGateAsync(true));
                            if (result is { Disposition: ScheduledRunDisposition.Busy, Reason: { } reason }) {
                                reportSkip(name, reason);
                            }
                        }
                        // Once announced, even a cancelled or subsequently invalid start owns the minute.
                        result = new(ScheduledRunDisposition.Admitted, result.RunId, result.Reason);
                    } else {
                        result = new(ScheduledRunDisposition.Busy, Reason: "应用正在退出");
                    }
                }
            } catch (OperationCanceledException) when (ScheduledStartClosing(exitGeneration)) {
                result = new(ScheduledRunDisposition.Busy, Reason: "应用正在退出");
            } finally {
                // A cancelled countdown leaves the previous successful Run responsible for its own cleanup.
                if (--_forcedStartsInProgress == 0) _ = _lifecycle.DeliverScheduledCleanupAsync();
            }
        } else if (!force) {
            if (!StartsYield)
                await _environment.TryRunExclusiveAsync(() => StartInGateAsync(false));
        }
        result ??= new(ScheduledRunDisposition.Busy, Reason: ScheduledStartClosing(exitGeneration)
            ? "应用正在退出" : "正在运行其他任务");
        if (result.Disposition == ScheduledRunDisposition.Busy) {
            reportSkip(name, result.Reason!);
        }
        return result;
    }

    private async Task<bool> WaitForForcedScheduledStartAsync(string name, Action<string, string> reportSkip,
        int exitGeneration)
    {
        var elapsed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _forcedStartCountdown = elapsed;
        var countdownRun = CurrentRunAtRisk() ?? _lifecycle.Orchestration.Group?.LastExecutedMember?.RunId;
        var deadline = _scheduleClock.GetLocalNow() + ForcedStartDuration;
        using var timer = _scheduleClock.CreateTimer(_ => elapsed.TrySetResult(true), null, ForcedStartDuration,
            Timeout.InfiniteTimeSpan);
        try {
            _logger.Info($"「{name}」到点，开始强制启动倒计时");
            Notify(new("强制定时启动", $"10 秒后将停止当前任务，并启动「{name}」。点击打开窗口可取消", false));
            ForcedScheduledStartPending?.Invoke(this, new(name, deadline, () => elapsed.TrySetResult(false)));
            if (await elapsed.Task) {
                return !ScheduledStartClosing(exitGeneration);
            }
            if ((CurrentRunAtRisk() ?? countdownRun) is { } current) AddRunActivity(current, $"已取消「{name}」的强制启动");
            reportSkip(name, "已取消强制启动");
            return false;
        } finally {
            _forcedStartCountdown = null;
            ForcedScheduledStartEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool ScheduledStartClosing(int generation) =>
        _exitInProgress || _allowClose || _environment.Closing || generation != _exitGeneration;

    private ScheduledRunResult? ValidateScheduledStart(ProjectPlanModule? project, Guid configurationId, string name,
        out RunStartAttempt? attempt, string label = ScheduleLabel, RunTrigger? trigger = null)
    {
        attempt = null;
        if (project is null || project.ConfigurationsUnreadable) {
            const string detail = "无法读取任务配置。";
            ReportScheduledStartFailure([configurationId], name, detail, label: label, trigger: trigger);
            return new(ScheduledRunDisposition.Failed, Reason: detail);
        }
        var active = configurationId == project.ActiveConfigurationId;
        if (active) {
            if (SaveEditor() is { } failure) {
                return failure;
            }
            name = ActiveConfigurationName;
        }
        try {
            attempt = CreateConfigurationAttempt(project, configurationId);
        } catch (Exception exception) {
            var reason = exception.Message.TrimEnd().TrimEnd('。')
                .Replace("请先勾选要执行的任务或前置任务", "执行计划为空").Replace("Run Plan", "执行计划");
            ReportScheduledStartFailure([configurationId], name, reason, exception, label, trigger: trigger);
            return new(ScheduledRunDisposition.Invalid, Reason: exception.Message);
        }

        return active ? null : SaveEditor();

        ScheduledRunResult? SaveEditor()
        {
            try {
                TaskPlanEditor.CommitFocusedConfigurationInput(unattended: true);
                return null;
            } catch (Exception error) {
                var reason = $"无法保存配置「{ActiveConfigurationName}」";
                ReportScheduledStartFailure([configurationId], name, reason, error, label, trigger: trigger);
                return new(ScheduledRunDisposition.Failed, Reason: reason);
            }
        }
    }

    private async Task<ScheduledRunResult> StartScheduledRunInGateAsync(Guid configurationId, string name,
        string? policyTime, bool force, bool countdownElapsed, ScheduledSettlement? previous, int exitGeneration)
    {
        ProjectPlanModule? project = null;
        RunStartAttempt? attempt = null;
        var admission = await AdmitInGateAsync(name, [configurationId], force, previous, exitGeneration, () => {
            // Manual preparation can reload the project during the countdown or while we wait for admission.
            project = _projectPlan;
            return (ValidateScheduledStart(project, configurationId, name, out attempt),
                ConfigurationName(configurationId) ?? name);
        });
        if (admission.Refused is { } refused) return refused;
        name = admission.Name;
        if (force && ForcedReplacement(admission, countdownElapsed) is { } notYet) return notYet;
        if (ScheduledPriorityBlocker(_lifecycle.ReadOrchestration()) is { } beforeReplacement)
            return new(ScheduledRunDisposition.Busy, Reason: beforeReplacement);
        var changed = await ChangeOverAsync(project!, configurationId, name, attempt!, admission.HadSession,
            exitGeneration, policyTime is null ? $"启动「{name}」" : $"启动「{name}」（{policyTime}）",
            keepEnvironment: false, trigger: new(RunTriggerKind.Scheduled), forcedBy: countdownElapsed ? name : null);
        return changed.Result;
    }

    private sealed record GateAdmission(ScheduledRunResult? Refused, string Name, bool HadSession,
        WorkerCoordinatorSnapshot Current, Guid? PendingStart);

    // Admission inside the gate, shared by a single configuration and a whole group. validate runs once the
    // previous Run is settled and returns the start's failure, if any, and its current name.
    private async Task<GateAdmission> AdmitInGateAsync(string name, IReadOnlyList<Guid> targets, bool force,
        ScheduledSettlement? previous, int exitGeneration, Func<(ScheduledRunResult? Failure, string Name)> validate)
    {
        GateAdmission Refuse(ScheduledRunResult result) => new(result, name, false, WorkerCoordinatorSnapshot.Empty, null);
        GateAdmission Busy(string reason) => Refuse(new(ScheduledRunDisposition.Busy, Reason: reason));
        if (ScheduledPriorityBlocker(_lifecycle.ReadOrchestration()) is { } priorityReason)
            return Busy(priorityReason);
        if (ScheduledStartClosing(exitGeneration)) {
            return Busy("应用正在退出");
        }
        if (!force && OperationOrExitInProgress)
            return Busy("正在运行其他任务");
        if (force) {
            await _lifecycle.ConfirmPendingStartAsync();
        } else if (_environment.ScheduledRunBlocker(out _, out _) is { } blocker) {
            return Busy(blocker);
        }
        // The clock may run ahead of the dispatcher's snapshot callback. Consume the old Run before replacing it.
        var own = _lifecycle.ReadOrchestration().Scheduled;
        async Task<ScheduledRunResult?> SettlePreviousAsync(ScheduledSettlement? settlement)
        {
            if (settlement is { NeedsCleanup: true }) {
                await _lifecycle.IssuePendingPresentationsAsync();
                await EndScheduledRunInGateAsync(settlement);
            }
            await _lifecycle.IssuePendingPresentationsAsync();
            if (!force && _lifecycle.Orchestration.ManualErrorPending)
                return new(ScheduledRunDisposition.Busy, Reason: "正在运行其他任务");
            if (ScheduledStartClosing(exitGeneration))
                return new(ScheduledRunDisposition.Busy, Reason: "运行环境状态未知");
            if (force && _environment.EndUnconfirmed && _lifecycle.Orchestration.Scheduled is { Failure: { } error } failed
                && failed != previous) {
                const string reason = "旧的桌面分身未能关闭";
                ReportScheduledStartFailure(targets, name, reason, error);
                return new(ScheduledRunDisposition.Admitted, Reason: reason);
            }
            if (_environment.EndUnconfirmed)
                return new(ScheduledRunDisposition.Busy, Reason: "运行环境状态未知");
            return null;
        }
        if (await SettlePreviousAsync(own) is { } settled) return Refuse(settled);
        var (failure, validName) = validate();
        if (failure is not null) {
            return Refuse(failure);
        }
        name = validName;
        var hadSession = false;
        if (!force && _environment.ScheduledRunBlocker(out _, out hadSession) is { } changed) {
            return Busy(changed);
        }
        if (force) hadSession = _sessionManager.HasChildSession;
        var (current, pendingStart) = _environment.ReadRunObservation();
        var admission = _lifecycle.Orchestration;
        if (!force && admission.ManualErrorPending)
            return Busy("正在运行其他任务");
        // The last synchronous session inspection can itself observe the previous Run finishing.
        if (admission.Scheduled is { NeedsCleanup: true } late && own?.NeedsCleanup != true) {
            if (await SettlePreviousAsync(late) is { } result) return Refuse(result);
            if (!force && _environment.ScheduledRunBlocker(out _, out hadSession) is { } blockerAfterCleanup)
                return Busy(blockerAfterCleanup);
            if (force) hadSession = _sessionManager.HasChildSession;
            (current, pendingStart) = _environment.ReadRunObservation();
        }
        return new(null, name, hadSession, current, pendingStart);
    }

    // The one place a forced start decides to replace what runs: a task at risk needs the countdown first. Once it
    // goes ahead, a group run ends here, before the change-over stops its member.
    private ScheduledRunResult? ForcedReplacement(GateAdmission admission, bool countdownElapsed)
    {
        var current = admission.Current;
        var active = current.NoLiveAdmission ? null : current.WorkerSnapshot?.ActiveRun;
        // An ordered read can fail on disconnect. The outstanding start may still be running.
        var atRisk = active?.RunId ?? admission.PendingStart;
        if (!countdownElapsed && atRisk.HasValue) {
            return new(ScheduledRunDisposition.CountdownRequired);
        }
        if (!countdownElapsed && admission.HadSession && current.LiveAdmissionWithoutFreshSnapshot) {
            return new(ScheduledRunDisposition.Busy, Reason: "尚未确认当前任务状态");
        }
        if (_lifecycle.Orchestration.Group is { } group) EndGroupRun(group, "已中止");
        return null;
    }

    private Guid? CurrentRunAtRisk()
    {
        var (view, pending) = _environment.ReadRunObservation();
        return (view.NoLiveAdmission ? null : view.WorkerSnapshot?.ActiveRun?.RunId) ?? pending;
    }

    private string? RecordForcedStop(Guid runId, string? displacedName, string forcedBy, EnvironmentEndOutcome outcome)
    {
        // A Run can finish on its own during teardown. Its heading keeps that evidence after the Worker retires.
        var status = _activity.StatusFor(runId);
        if (status is RunLogStatus.Succeeded or RunLogStatus.Failed
            || outcome != EnvironmentEndOutcome.Ended && status != RunLogStatus.Stopped) return null;

        _activity.Conclude(runId, RunLogStatus.Stopped);
        _observedActivity = null;
        ObserveActivity();
        AddRunActivity(runId, $"被「{forcedBy}」的强制定时停止");
        return displacedName is null ? "到点，强制停止当前任务" : $"到点，强制停止「{displacedName}」";
    }

    private sealed record ChangeOverResult(ScheduledRunResult Result, bool OldSessionUnconfirmed, string? ForcedEntry);

    // Confirms the old Child Session ended, prepares a new one and submits the Run.
    // A group passes stopRequested, checked where a priority request would also prevent the submission, and learns
    // the submitted Run's key through submitting.
    private async Task<ChangeOverResult> ChangeOverAsync(ProjectPlanModule project, Guid configurationId, string name,
        RunStartAttempt attempt, bool hadSession, int exitGeneration, string? startLine, bool keepEnvironment,
        RunTrigger trigger, string label = ScheduleLabel, Func<bool>? stopRequested = null, Action<RunKey>? submitting = null,
        string? forcedBy = null, string? forcedEntry = null)
    {
        Guid? submitted = null;
        var intent = CreateRunIntent(RunSource.Scheduled, configurationId, name) with {
            KeepEnvironment = keepEnvironment, Label = label
        };
        var endingOldSession = false;
        ChangeOverResult Done(ScheduledRunResult result) => new(result, endingOldSession, forcedEntry);
        SetPendingOperation(PendingOperation.PreparingEnvironment, scheduled: true, changeOverTargetId: configurationId);
        try {
            if (startLine != null) _logger.Info(startLine);
            var displaced = forcedBy is null ? null : CurrentRunAtRisk();
            var displacedName = displaced is { } old && _activity.ConfigurationOf(old) is { } id
                ? ConfigurationName(id) : null;
            var oldRun = hadSession ? _workerCoordinator.Snapshot.WorkerSnapshot?.LastRun?.RunId : null;
            endingOldSession = true;
            var ended = await _environment.EndWhileExclusiveAsync();
            if (ended.Outcome == EnvironmentEndOutcome.Ended) await _lifecycle.IssuePendingPresentationsAsync();
            if (displaced is { } stopped)
                forcedEntry = RecordForcedStop(stopped, displacedName, forcedBy!, ended.Outcome);
            if (ended.Outcome != EnvironmentEndOutcome.Ended) {
                throw ended.Error ?? new InvalidOperationException("旧桌面分身未确认结束。");
            }
            if (ScheduledPriorityBlocker(_lifecycle.ReadOrchestration()) is { } afterEnd)
                return Done(new(ScheduledRunDisposition.Busy, Reason: afterEnd));
            endingOldSession = false;
            if (hadSession) {
                _logger.Info("已关闭旧的桌面分身");
                if (displaced is null && oldRun is { } previousRun) AddRunActivity(previousRun, "已关闭旧的桌面分身");
            }
            if (ScheduledStartClosing(exitGeneration)) return Done(new(ScheduledRunDisposition.Admitted));
            Task submission;
            _lifecycle.BeginPreparation(intent);
            try {
                await PrepareProjectEnvironmentAsync(project, showDesktop: false);
                if (ScheduledStartClosing(exitGeneration) || !await WaitForRunStartAsync(scheduled: true)
                    || ScheduledStartClosing(exitGeneration)) return Done(new(ScheduledRunDisposition.Admitted));
                if (ScheduledPriorityBlocker(_lifecycle.ReadOrchestration()) is { } beforeSend)
                    return Done(new(ScheduledRunDisposition.Busy, Reason: beforeSend));
                if (stopRequested?.Invoke() == true)
                    return Done(new(ScheduledRunDisposition.Busy, Reason: GroupStoppedReason));
                var worker = _workerCoordinator.Snapshot.WorkerSnapshot
                    ?? throw new InvalidOperationException("Worker 快照已失效。");
                var key = new RunKey(worker.WorkerInstanceId, attempt.RunId);
                submitted = attempt.RunId;
                submitting?.Invoke(key);
                submission = SubmitRunAsync(intent, key, attempt, trigger, forcedEntry);
            } finally {
                _lifecycle.EndPreparation();
            }
            await submission;
            return Done(new(ScheduledRunDisposition.Admitted, submitted));
        } catch (OperationCanceledException) when (ScheduledStartClosing(exitGeneration) && !submitted.HasValue) {
            return Done(new(ScheduledRunDisposition.Admitted, Reason: "应用正在退出"));
        } catch (Exception exception) {
            var detail = exception switch {
                TimeoutException => "等待运行环境响应超时",
                UnauthorizedAccessException => "没有访问运行环境的权限",
                _ when submitted.HasValue => "任务提交未成功",
                _ when exception.Message.Contains("Worker") => "运行组件未能就绪",
                _ => exception.Message.TrimEnd().TrimEnd('。')
            };
            var reason = endingOldSession ? "旧的桌面分身未能关闭" : $"桌面分身启动失败（{detail}）";
            ReportScheduledStartFailure([configurationId], name, reason, exception, label, submitted, trigger);
            return Done(new(ScheduledRunDisposition.Admitted, submitted, exception.Message));
        } finally {
            SetPendingOperation(PendingOperation.None, scheduled: true);
        }
    }

    private async Task EndScheduledRunInGateAsync(ScheduledSettlement own)
    {
        var view = _lifecycle.ReadOrchestration();
        if (_lifecycle.PendingScheduledCleanup?.Key != own.Key || ScheduledPriorityBlocker(view) != null
            || _exitInProgress || _environment.Closing || _environment.EndUnconfirmed) return;
        uint? OwnedSession() => _environment.SuccessfulRunSession(own.Key.WorkerInstanceId, own.Key.RunId);
        EnvironmentEndResult ended;
        try {
            ended = await _environment.EndVerifiedWhileExclusiveAsync(OwnedSession);
        } catch (Exception error) {
            ended = EnvironmentEndResult.Unconfirmed(error);
        }
        if (ended.Error is { } failure) {
            _lifecycle.SetCleanup(own.Key, CleanupStage.Finished, failure);
            _logger.Error($"定时执行「{own.Name}」未能关闭桌面分身。", failure);
            const string reason = "任务已完成，桌面分身未能关闭";
            AddRunActivity(own.Key.RunId, reason, LogLevel.Error);
            _lifecycle.Apply(new LifecycleEvent.CleanupFailed(own.Key, own.Name, reason));
        }
    }

    private async Task EndScheduledRunAsync(ScheduledSettlement own)
    {
        if (_forcedStartsInProgress != 0 || _exitInProgress || _environment.Closing || _environment.EndUnconfirmed
            || ScheduledPriorityBlocker(_lifecycle.Orchestration) != null) return;
        var exitGeneration = _exitGeneration;
        _lifecycle.SetCleanup(own.Key, CleanupStage.WaitingForGate);
        try {
            await _environment.RunExclusiveAsync(() => _forcedStartsInProgress == 0
                ? EndScheduledRunInGateAsync(own) : Task.CompletedTask);
        } catch (OperationCanceledException) when (_environment.Closing || exitGeneration != _exitGeneration) {
            // ClosingCancelled resumes this request if the original environment still exists.
        } finally {
            if (_lifecycle.Orchestration.Scheduled is { Cleanup: CleanupStage.WaitingForGate } queued && queued.Key == own.Key)
                _lifecycle.SetCleanup(own.Key, CleanupStage.Pending);
            if (exitGeneration != _exitGeneration) await _lifecycle.DeliverScheduledCleanupAsync();
        }
    }
}
