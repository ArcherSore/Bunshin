using Gui.ChildSession;
using Gui.Infrastructure;
using ProjectModel;
using Protocol;
using Gui.Worker;

namespace Gui;

// The single owner of the Runtime Environment lifecycle: the application operation gate, preparing the environment
// and ending it. Callers keep their dialogs; WTS, RDP and Admission rules stay in ChildSessionManager and
// WorkerCoordinator.
internal sealed class RuntimeEnvironment
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AppLogger _logger;
    private readonly ChildSessionManager _session;
    private readonly WorkerCoordinator _coordinator;
    private readonly Func<int, CancellationToken, Task> _waitForWorkerExit;
    private readonly TimeSpan _waitLimit;
    private readonly Func<Func<Task>, Task>? _runExclusive;
    private enum ManualEndStage { None, Confirming, Accepted }
    private ManualEndStage _manualEnd;
    private int _closingGeneration;

    // The optional parameters are self-test seams. Production waits for the Worker process itself, allows 30 seconds
    // each for the Run to stop and for the Worker to exit, and serialises operations through its own gate.
    internal RuntimeEnvironment(
        AppLogger logger, ChildSessionManager session, WorkerCoordinator coordinator,
        Func<int, CancellationToken, Task>? waitForWorkerExit = null,
        TimeSpan? waitLimit = null, Func<Func<Task>, Task>? runExclusive = null)
    {
        _logger = logger;
        _session = session;
        _coordinator = coordinator;
        _waitForWorkerExit = waitForWorkerExit ?? WorkerAdmissionInspection.WaitForProcessExitAsync;
        _waitLimit = waitLimit ?? TimeSpan.FromSeconds(30);
        _runExclusive = runExclusive;
    }

    // Set while the application exits or hands off an install; operations that have not started are refused.
    internal bool Closing
    {
        get;
        set {
            // A cancelled exit also invalidates answers to confirmations that were already pending.
            if (value && !field) _closingGeneration++;
            field = value;
        }
    }

    // True from entering the gate to end the Runtime Environment until that end returns.
    internal bool Ending { get; private set; }

    // True after an end that could not confirm the Child Session and the Worker were gone, until one does.
    internal bool EndUnconfirmed { get; private set; }

    internal bool ManualEndPending => _manualEnd == ManualEndStage.Accepted;

    // Raised when Ending or EndUnconfirmed changes, on the thread running the end.
    internal event EventHandler? StateChanged;
    internal event Action? Ended;
    // Raised once the user has confirmed ending the environment, before the end waits for the gate.
    internal event Action? ManualEndAccepted;

    internal Task RunExclusiveAsync(Func<Task> operation) => RunGatedAsync(operation, refuseWhileClosing: true);

    // A scheduled opportunity expires when another operation already owns the gate.
    internal async Task<bool> TryRunExclusiveAsync(Func<Task> operation)
    {
        if (Closing || !_gate.Wait(0)) {
            return false;
        }
        try {
            await ExecuteExclusiveAsync(operation, refuseWhileClosing: true);
            return true;
        } finally {
            _gate.Release();
        }
    }

    internal Func<WorkerCoordinatorSnapshot, Guid?>? PendingLifecycleStart { private get; set; }

    internal (WorkerCoordinatorSnapshot State, Guid? PendingStart) ReadRunObservation()
    {
        var view = _coordinator.ReadPublishedSnapshot();
        return (view, PendingLifecycleStart?.Invoke(view));
    }

    internal string? ScheduledRunBlocker(out WorkerCoordinatorSnapshot observation, out bool hasSession)
    {
        observation = WorkerCoordinatorSnapshot.Empty;
        hasSession = false;
        if (Closing || EndUnconfirmed || Ending
            || _session.Snapshot.State is ChildSessionState.Connecting or ChildSessionState.Disconnecting) {
            return EndUnconfirmed ? "运行环境状态未知" : "正在运行其他任务";
        }
        try {
            var sessionId = _session.QueryChildSessionId(requireEnumeration: true);
            hasSession = sessionId.HasValue;
            var (current, awaitingStart) = ReadRunObservation();
            if (sessionId is uint id && current.NoLiveAdmission) {
                // With no live Admission a surviving, untracked Worker cannot be known idle.
                _coordinator.EnsureSessionHasNoWorker(id);
                (current, awaitingStart) = ReadRunObservation();
            }
            observation = current;
            if (current.NoLiveAdmission) {
                return null;
            }
            if (current is { Fresh: true, WorkerSnapshot.ActiveRun: not null }) {
                return "正在运行其他任务";
            }
            return awaitingStart is null && current is { FreshIdleForEnvironmentEnd: true, WorkerSnapshot: { } worker }
                && worker.ChildSessionId == sessionId
                ? null : "运行环境状态未知";
        } catch (Exception exception) {
            _logger.Warn("无法确认桌面分身空闲。", exception);
            return "运行环境状态未知";
        }
    }

    // Called inside the end so a queued cleanup cannot close a newer Run or Child Session. Returns the Child Session
    // that still holds that idle Run, or null when it cannot be verified.
    internal uint? SuccessfulRunSession(Guid workerId, Guid runId)
    {
        var sessionId = _session.QueryChildSessionId(requireEnumeration: true);
        var (current, awaitingStart) = ReadRunObservation();
        return !Closing && !EndUnconfirmed && awaitingStart is null
            && current is { FreshIdleForEnvironmentEnd: true,
                WorkerSnapshot: { LastRun: { State: RunState.Succeeded } last } idle }
            && idle.WorkerInstanceId == workerId && last.RunId == runId && sessionId == idle.ChildSessionId
            ? sessionId : null;
    }

    // Runs inside an exclusive operation the caller has already entered. The framework options are read once the
    // Child Session is connected, just before the Worker is prepared.
    internal async Task PrepareAsync(
        ProjectPlanModule project, Func<MaaFrameworkOptions> frameworkOptions, bool showDesktop)
    {
        uint sessionId;
        using (_logger.Scope("连接 Child Session")) {
            sessionId = await _session.EnsureConnectedAsync(showDesktop);
        }
        using (_logger.Scope("准备 Worker")) {
            await _coordinator.PrepareWorkerAsync(sessionId, project, frameworkOptions: frameworkOptions());
        }
        if (showDesktop) {
            _session.ShowPreview();
        }
        _logger.Info("运行环境已准备；可开始前置任务，或登录游戏后开始普通任务。");
    }

    // User exit asks before announcing that it is closing. Once accepted, teardown or install handoff stays
    // inside the gate so no queued operation can start between ending the environment and closing the GUI.
    internal Task<EnvironmentEndResult> EndAsync(
        Func<bool>? confirm = null, Func<EnvironmentEndResult, Task>? inGate = null, Action? onAccepted = null) =>
        EndWithConfirmationAsync(confirm is null ? null : () => Task.FromResult(confirm()), inGate, onAccepted);

    internal async Task<EnvironmentEndResult> EndWithConfirmationAsync(
        Func<Task<bool>>? confirm, Func<EnvironmentEndResult, Task>? inGate = null, Action? onAccepted = null)
    {
        if (confirm is not null && await ConfirmEndAsync(confirm) is { } refused) return refused;
        onAccepted?.Invoke();
        var result = EnvironmentEndResult.Ended;
        await RunGatedAsync(async () => {
            result = await EndWhileExclusiveAsync();
            if (inGate is not null) {
                await inGate(result);
            }
        }, refuseWhileClosing: false);
        return result;
    }

    // The tray and main window share one request through both the question and the wait for the gate.
    internal Task<EnvironmentEndResult>? RequestEnd(Func<bool> confirm) =>
        RequestEndWithConfirmation(() => Task.FromResult(confirm()));

    internal Task<EnvironmentEndResult>? RequestEndWithConfirmation(Func<Task<bool>> confirm)
    {
        if (_manualEnd != ManualEndStage.None) {
            _logger.Info("结束桌面分身：已有结束请求，忽略重复请求。");
            return null;
        }
        _manualEnd = ManualEndStage.Confirming;
        return RequestedEndAsync(confirm);
    }

    private async Task<EnvironmentEndResult> RequestedEndAsync(Func<Task<bool>> confirm)
    {
        try {
            ThrowIfRefused(refuseWhileClosing: true);
            var generation = _closingGeneration;
            if (await ConfirmEndAsync(confirm) is { } refused) return refused;
            _manualEnd = ManualEndStage.Accepted;
            ManualEndAccepted?.Invoke();
            var result = EnvironmentEndResult.Ended;
            await RunExclusiveAsync(async () => {
                if (generation != _closingGeneration) throw new OperationCanceledException("退出已取代排队的结束请求。");
                result = await EndWhileExclusiveAsync();
            });
            return result;
        } finally {
            _manualEnd = ManualEndStage.None;
        }
    }

    // An in-flight preparation may still create an environment before this request gets the gate.
    private async Task<EnvironmentEndResult?> ConfirmEndAsync(Func<Task<bool>> confirm)
    {
        try {
            if (_gate.CurrentCount != 0 && !HasEnvironment()) return null;
        } catch (Exception exception) {
            return Unconfirmed("无法确认桌面分身状态。", exception);
        }
        var generation = _closingGeneration;
        var accepted = await confirm();
        if (generation != _closingGeneration) return EnvironmentEndResult.Declined;
        if (accepted) return null;
        _logger.Info("结束桌面分身：用户取消。");
        return EnvironmentEndResult.Declined;
    }

    private bool HasEnvironment() => _session.HasChildSession || _coordinator.Snapshot.Observation
        is not (WorkerObservation.WorkerNotStarted or WorkerObservation.ChildSessionEnded);

    internal Task<EnvironmentEndResult> EndWhileExclusiveAsync() => EndExclusiveAsync(null);

    // The automatic end after a Run. verifyOwner, asked inside the gate, returns the Child Session it verified, or null
    // to decline; only that session is logged off, and one that has changed by the logoff is left running.
    internal Task<EnvironmentEndResult> EndVerifiedWhileExclusiveAsync(Func<uint?> verifyOwner) =>
        EndExclusiveAsync(verifyOwner);

    private async Task<EnvironmentEndResult> EndExclusiveAsync(Func<uint?>? verifyOwner)
    {
        SetState(ending: true, EndUnconfirmed);
        try {
            var result = await EndInGateAsync(verifyOwner);
            if (result.Outcome == EnvironmentEndOutcome.Ended) Ended?.Invoke();
            return result;
        } finally {
            SetState(ending: false, EndUnconfirmed);
        }
    }

    private async Task<EnvironmentEndResult> EndInGateAsync(Func<uint?>? verifyOwner)
    {
        bool hasEnvironment;
        try {
            // The gate is held, so this observes the state after any in-flight create, connect or launch operation.
            hasEnvironment = HasEnvironment();
        } catch (Exception exception) {
            return Unconfirmed("无法确认桌面分身状态。", exception);
        }
        if (!hasEnvironment) {
            _logger.Debug("结束桌面分身：没有需要结束的运行环境。");
            if (EndUnconfirmed && _session.Snapshot.State == ChildSessionState.Faulted) {
                _session.ConfirmNotRunning();
            }
            SetState(Ending, endUnconfirmed: false);
            return EnvironmentEndResult.Ended;
        }
        uint? verifiedSessionId = null;
        if (verifyOwner is not null) {
            if ((verifiedSessionId = verifyOwner()) is null) {
                _logger.Info("结束桌面分身：运行环境未通过核验，未结束。");
                return EnvironmentEndResult.Declined;
            }
        }

        using var exitWait = new CancellationTokenSource();
        var failure = "无法确认 Worker 已退出。";
        try {
            // Capture the already verified Worker before WTS teardown, so a reused PID cannot pass for its exit.
            var tracked = _coordinator.TrackedAdmission;
            var workerExit = tracked?.WorkerPid is int pid ? _waitForWorkerExit(pid, exitWait.Token) : null;
            _logger.Info("开始结束桌面分身：先停止任务，随后注销 Child Session。");
            using (_logger.Scope("停止 Active Run")) {
                await StopActiveRunAsync();
            }
            failure = "注销桌面分身失败。";
            if (!await _session.TerminateAsync(verifiedSessionId)) {
                return EnvironmentEndResult.Declined;
            }
            failure = "无法确认桌面分身已结束。";
            if (_session.HasChildSession) {
                return Unconfirmed(failure);
            }
            // Without a tracked PID, the logged-off Child Session is the proof that no Worker remains.
            failure = "无法确认 Worker 已退出。";
            if (workerExit is not null) {
                using (_logger.Scope("等待 Worker 退出")) {
                    await workerExit.WaitAsync(_waitLimit);
                }
            }
            failure = "丢弃 Worker Admission 失败。";
            await _coordinator.ChildSessionEndedAsync(workerExit is null ? null : tracked);
        } catch (Exception exception) {
            return Unconfirmed(failure, exception);
        } finally {
            exitWait.Cancel();
        }
        SetState(Ending, endUnconfirmed: false);
        _logger.Info("已确认 Child Session 结束、Worker 退出，Admission 已丢弃。");
        return EnvironmentEndResult.Ended;
    }

    // Stops only a Run that a connected, healthy Worker can still stop, then waits for a fresh snapshot without it.
    // A failure here only logs: logging off the Child Session ends whatever still runs in it.
    private async Task StopActiveRunAsync()
    {
        if (_coordinator.Snapshot is not { Fresh: true,
            WorkerSnapshot: { WorkerState: not WorkerState.Faulted, ActiveRun: { } run } }) {
            var current = _coordinator.Snapshot;
            _logger.Debug($"无法或无需正常停止任务{AppLogger.Field("observation", current.Observation)}"
                + $"{AppLogger.Field("fresh", current.SnapshotFresh)}"
                + $"{AppLogger.Field("workerState", current.WorkerSnapshot?.WorkerState)}"
                + AppLogger.Field("activeRun", current.WorkerSnapshot?.ActiveRun?.RunId));
            return;
        }
        try {
            using var stopTimeout = new CancellationTokenSource(_waitLimit);
            await _coordinator.StopRunAsync(run.RunId, stopTimeout.Token);
            while (!_coordinator.Snapshot.Fresh
                || _coordinator.Snapshot.WorkerSnapshot?.ActiveRun?.RunId == run.RunId) {
                if (_coordinator.Snapshot is { Observation: not WorkerObservation.Connected }
                    or { WorkerSnapshot.WorkerState: WorkerState.Faulted }) {
                    throw new IOException("Worker 已断开或进入 Faulted。");
                }
                await Task.Delay(200, stopTimeout.Token);
            }
            _logger.Info($"Active Run 已正常停止：runId={run.RunId:D}。");
        } catch (Exception exception) {
            _logger.Warn("正常停止未确认，继续注销 Child Session。", exception);
        }
    }

    private EnvironmentEndResult Unconfirmed(string message, Exception? cause = null)
    {
        _logger.Critical($"结束桌面分身未确认：{message}已保留 Worker Admission。", cause);
        SetState(Ending, endUnconfirmed: true);
        return EnvironmentEndResult.Unconfirmed(message, cause);
    }

    private void SetState(bool ending, bool endUnconfirmed)
    {
        if (Ending == ending && EndUnconfirmed == endUnconfirmed) {
            return;
        }
        Ending = ending;
        EndUnconfirmed = endUnconfirmed;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RunGatedAsync(Func<Task> operation, bool refuseWhileClosing)
    {
        ThrowIfRefused(refuseWhileClosing);
        await _gate.WaitAsync();
        try {
            await ExecuteExclusiveAsync(operation, refuseWhileClosing);
        } finally {
            _gate.Release();
        }
    }

    private Task ExecuteExclusiveAsync(Func<Task> operation, bool refuseWhileClosing)
    {
        Task Run()
        {
            ThrowIfRefused(refuseWhileClosing);
            return operation();
        }
        return _runExclusive is null ? Run() : _runExclusive(Run);
    }

    private void ThrowIfRefused(bool refuseWhileClosing)
    {
        if (refuseWhileClosing && Closing) {
            throw new OperationCanceledException("应用正在退出，未开始新的操作。");
        }
    }
}

internal enum EnvironmentEndOutcome
{
    Ended, Declined, Unconfirmed
}

// Error explains an unconfirmed end; it is null when the environment ended or the user declined.
internal sealed record EnvironmentEndResult(EnvironmentEndOutcome Outcome, Exception? Error = null)
{
    internal static EnvironmentEndResult Ended { get; } = new(EnvironmentEndOutcome.Ended);

    internal static EnvironmentEndResult Declined { get; } = new(EnvironmentEndOutcome.Declined);

    internal static EnvironmentEndResult Unconfirmed(Exception error) => new(EnvironmentEndOutcome.Unconfirmed, error);

    internal static EnvironmentEndResult Unconfirmed(string message, Exception? cause = null) =>
        Unconfirmed(new InvalidOperationException(message, cause));
}
