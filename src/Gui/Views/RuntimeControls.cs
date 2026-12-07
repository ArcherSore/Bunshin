using Gui.ChildSession;
using Gui.Runtime;
using Protocol;
using Gui.Worker;

namespace Gui.Views;

// Decides what the runtime control card offers; MainWindow applies the result and performs every side effect.
internal static class RuntimeControls
{
    internal static string LockMessage(LockReason? reason) => reason == LockReason.RunActive
        ? "任务运行中，配置已锁定" : "运行环境处理中，配置暂时锁定";

    internal static RuntimeControlState Derive(RuntimeControlInputs inputs)
    {
        var (session, observed, project, pending, preparationFailed, exiting, ending, endUnconfirmed, running, activeId,
            runningGroupId, changeOverTargetId) = inputs;
        var commandsAvailable = pending == PendingOperation.None && !exiting && !ending
            && session.State is not (ChildSessionState.Connecting or ChildSessionState.Disconnecting);
        var sessionConnected = session.State == ChildSessionState.Connected;
        var worker = observed.CurrentWorkerSnapshot;
        var active = worker?.ActiveRun;
        var environmentReady = sessionConnected && project.Loaded && observed.Fresh && worker?.WorkerState == WorkerState.Ready
            && worker.RuntimeProfileDigest == project.RuntimeProfileDigest;
        var runStartable = environmentReady && project is { SelectedTaskCount: > 0, ConfigurationValid: true }
            && observed.FreshReadyToStart;
        // Stopping needs only the Run itself, never the project or the Active Configuration.
        var stopAllowed = commandsAvailable && observed.Fresh && active is { } run && IsStoppable(run);

        var preparing = pending == PendingOperation.PreparingEnvironment
            || session.State is ChildSessionState.Connecting or ChildSessionState.Existing
            || observed.Observation == WorkerObservation.WorkerStarting || worker?.WorkerState == WorkerState.Starting;
        var starting = active is { State: RunState.Starting } startingRun && !IsStoppable(startingRun)
            || pending == PendingOperation.StartingRun;
        var stopping = active?.State == RunState.Stopping || pending == PendingOperation.StoppingRun;
        var runtimeFaulted = preparationFailed || session.State == ChildSessionState.Faulted
            || observed.Observation is WorkerObservation.IpcDisconnected or WorkerObservation.WorkerExited
                or WorkerObservation.WorkerRecoveryConflict
            || worker?.WorkerState == WorkerState.Faulted;
        var runFaulted = active is null && worker?.LastRun?.State == RunState.Failed;
        var startAllowed = commandsAvailable && runStartable;
        StartBlocker? startBlocker = startAllowed ? null
            : !commandsAvailable ? StartBlocker.CommandsUnavailable
            : !project.Loaded ? StartBlocker.ProjectNotLoaded
            : project.SelectedTaskCount == 0 ? StartBlocker.NoTasks
            : !project.ConfigurationValid ? StartBlocker.ConfigurationInvalid
            : StartBlocker.RuntimeNotReady;
        // Retry prepares again when the Runtime Environment failed or is not ready, and starts the Run again once it
        // is ready. A snapshot that is still resynchronising is only waited for.
        var retryTarget = runtimeFaulted || !environmentReady && !observed.Resynchronising
            ? RetryTarget.Prepare : RetryTarget.Start;
        var retryEnabled = retryTarget == RetryTarget.Prepare ? commandsAvailable && project.Loaded : startAllowed;
        // Execution termination is unconfirmed while a Worker may still run something the GUI cannot reach. Only
        // ending the Runtime Environment helps then; Retry would loop on the same Worker or start a second one.
        // A lost Worker is described as lost even when its last snapshot was Faulted.
        RecoveryReason? recovery = endUnconfirmed ? RecoveryReason.EndUnconfirmed
            : observed.Observation is WorkerObservation.IpcDisconnected or WorkerObservation.WorkerRecoveryConflict
                ? RecoveryReason.WorkerLost
            : worker?.WorkerState == WorkerState.Faulted
                ? active is null ? RecoveryReason.RuntimeFaulted : RecoveryReason.StopUnconfirmed
            : null;
        var progress = new RuntimeAction.InProgress(ending ? ProgressKind.EndingEnvironment
            : stopping ? ProgressKind.StoppingRun
            : starting ? ProgressKind.StartingRun : ProgressKind.PreparingEnvironment);
        // Progress the GUI drives outranks recovery. Progress a Worker reports does not, because a Faulted or lost
        // Worker may never finish it.
        var guiProgress = ending || preparing
            || pending is PendingOperation.StartingRun or PendingOperation.StoppingRun;
        RuntimeAction action = guiProgress ? progress
            : recovery is { } reason ? new RuntimeAction.Recover(commandsAvailable, reason)
            : starting || stopping ? progress
            : active?.State == RunState.Running || active is not null && IsStoppable(active)
                ? new RuntimeAction.Stop(stopAllowed)
            : runtimeFaulted || runFaulted ? new RuntimeAction.Retry(retryTarget, retryEnabled,
                retryTarget == RetryTarget.Start ? startBlocker : null)
            : environmentReady ? new RuntimeAction.Start(startAllowed, startBlocker)
            : new RuntimeAction.Prepare(commandsAvailable && project.Loaded);

        // Ending the old environment can protect both its Run and the validated target of the next one.
        LockReason? configurationLock = action switch {
            _ when !project.Loaded => null,
            _ when !exiting && changeOverTargetId is not null => LockReason.RunActive,
            _ when !exiting && (ending || session.State == ChildSessionState.Disconnecting
                || action is RuntimeAction.Recover or RuntimeAction.InProgress { Kind: ProgressKind.PreparingEnvironment }) =>
                running is null ? null : LockReason.RunActive,
            _ when commandsAvailable && (observed.NoLiveAdmission || observed.FreshIdle) => null,
            _ when active is not null || pending == PendingOperation.StartingRun => LockReason.RunActive,
            _ => LockReason.RuntimeBusy
        };
        var editable = project.Loaded && configurationLock is null;
        var desktop = new DesktopToggle(
            session.PreviewVisible ? DesktopAction.Hide : DesktopAction.Show,
            sessionConnected && commandsAvailable,
            DesktopStatusOf(session, action is RuntimeAction.InProgress { Kind: ProgressKind.PreparingEnvironment }));
        // The panel follows the Active Configuration: while another configuration's Run goes on, this one can only
        // wait for it. Action keeps describing that Run for the environment-level controls.
        RuntimeAction? planAction = running is { } other && other.Id != activeId && RunGoesOn(action)
            ? new RuntimeAction.Start(false, StartBlocker.RunningElsewhere) : null;
        return new RuntimeControlState(action, editable, configurationLock, desktop, commandsAvailable, running,
            planAction, exiting, runningGroupId, changeOverTargetId);
    }

    // What the desktop toggle reports. It follows the Child Session, so a toggle that is briefly unavailable during
    // another operation still shows a running desktop as running. Preparation opens the viewer once RDP connects,
    // yet the desktop counts as connecting until the Runtime Environment is ready; unlocked input always shows.
    private static DesktopStatus DesktopStatusOf(ChildSessionSnapshot session, bool preparing)
    {
        if (session.InputUnlocked) {
            return DesktopStatus.Interactive;
        }
        return session.State switch {
            ChildSessionState.Existing or ChildSessionState.Connecting => DesktopStatus.Connecting,
            ChildSessionState.Connected when preparing => DesktopStatus.Connecting,
            ChildSessionState.Connected => session.PreviewVisible ? DesktopStatus.Viewing : DesktopStatus.Background,
            ChildSessionState.Disconnecting => DesktopStatus.Ending,
            ChildSessionState.Faulted => DesktopStatus.Disconnected,
            _ => DesktopStatus.NotRunning
        };
    }

    // A Run that starts, runs or stops, as opposed to preparation, ending or recovery around it.
    internal static bool RunGoesOn(RuntimeAction action) => action is RuntimeAction.Stop
        or RuntimeAction.InProgress { Kind: ProgressKind.StartingRun or ProgressKind.StoppingRun };

    // The Stop operation rechecks this when it runs, because the Run may move on while the operation waits.
    internal static bool IsStoppable(RunSnapshot run) => run.Items.Any(item =>
        item.State is PlanItemState.Starting or PlanItemState.Running
        && (run.State == RunState.Running || run.State == RunState.Starting && item.Kind == PlanItemKind.Pretask));
}

// The GUI operation in progress; MainWindow runs at most one at a time.
internal enum PendingOperation
{
    None, RestoringSession, ShowingDesktop, PreparingEnvironment, StartingRun, StoppingRun
}

internal sealed record ProjectReadiness(
    bool Loaded, int SelectedTaskCount, bool ConfigurationValid, string? RuntimeProfileDigest)
{
    internal static ProjectReadiness NotLoaded { get; } = new(false, 0, false, null);
}

internal sealed record RuntimeControlInputs(
    ChildSessionSnapshot Session, WorkerCoordinatorSnapshot Worker, ProjectReadiness Project,
    PendingOperation PendingOperation, bool EnvironmentPreparationFailed, bool Exiting, bool Ending,
    bool EndUnconfirmed, RunningConfiguration? Running = null, Guid? ActiveConfigurationId = null,
    Guid? RunningGroupId = null, Guid? ChangeOverTargetId = null);

internal enum RetryTarget
{
    Prepare, Start
}

internal enum ProgressKind
{
    PreparingEnvironment, StartingRun, StoppingRun, EndingEnvironment
}

// Why Start cannot run, listed in the order checked so the reason a user can act on comes first.
internal enum StartBlocker
{
    CommandsUnavailable, ProjectNotLoaded, NoTasks, ConfigurationInvalid, RuntimeNotReady, RunningElsewhere
}

// Why only ending the Runtime Environment can recover, in the words the recovery action explains it with.
internal enum RecoveryReason
{
    StopUnconfirmed, RuntimeFaulted, WorkerLost, EndUnconfirmed
}

internal enum LockReason
{
    RunActive, RuntimeBusy
}

internal enum DesktopAction
{
    Show, Hide
}

internal enum DesktopStatus
{
    NotRunning, Connecting, Background, Viewing, Interactive, Ending, Disconnected
}

// The single primary action the runtime control card offers; the private constructor closes the set.
internal abstract record RuntimeAction
{
    private RuntimeAction()
    {
    }

    internal sealed record Prepare(bool Enabled) : RuntimeAction;

    internal sealed record Retry(RetryTarget Target, bool Enabled, StartBlocker? Blocker = null) : RuntimeAction;

    internal sealed record Start(bool Enabled, StartBlocker? Blocker = null) : RuntimeAction;

    internal sealed record Stop(bool Enabled) : RuntimeAction;

    internal sealed record InProgress(ProgressKind Kind) : RuntimeAction;

    internal sealed record Recover(bool Enabled, RecoveryReason Reason) : RuntimeAction;
}

// Action is what a click does and Status what the toggle reports; they differ while preparation shows the viewer.
internal sealed record DesktopToggle(DesktopAction Action, bool Enabled, DesktopStatus Status);

// ConfigurationEditable and ConfigurationLock describe the Runtime Environment as a whole; ConfigurationLock is null
// while editing is allowed or no project is loaded. During change-over, the old Run and the next plan each lock
// their own configuration. PlanAction, when set, replaces Action for the Active Configuration's own
// Start and Stop. RunningGroupId is the group a whole-group run is going through, whose structure that run locks.
internal sealed record RuntimeControlState(
    RuntimeAction Action, bool ConfigurationEditable, LockReason? ConfigurationLock, DesktopToggle Desktop,
    bool CommandsAvailable, RunningConfiguration? Running = null, RuntimeAction? PlanAction = null,
    bool Exiting = false, Guid? RunningGroupId = null, Guid? ChangeOverTargetId = null)
{
    internal bool CanEdit(Guid configurationId) => ConfigurationEditable
        || CanChangeConfigurations && Running?.Id != configurationId && ChangeOverTargetId != configurationId;

    // Switching, creating, reordering and grouping configurations, which never change the running one's content.
    internal bool CanChangeConfigurations => ConfigurationEditable
        || !Exiting && ConfigurationLock == LockReason.RunActive && (Running is not null || ChangeOverTargetId is not null);

    // Moving configurations into, out of or within a group, their group-run participation, and deleting the group or
    // its members. A whole-group run locks these for its own group only; null stands for no group.
    internal bool CanChangeGroup(Guid? groupId) =>
        CanChangeConfigurations && (groupId is null || groupId != RunningGroupId);
}
