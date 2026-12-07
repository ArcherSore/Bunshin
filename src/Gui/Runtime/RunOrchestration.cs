using System.Collections.Immutable;
using Gui.Views;
using Gui.Worker;
using Protocol;
using static Gui.Runtime.LifecycleEffect;

namespace Gui.Runtime;

internal enum CleanupStage { None, Pending, WaitingForGate, Finished }
internal enum GroupRunMode { Manual, Scheduled }
// One run of a whole configuration group. Members are frozen when it starts; Index is the current member and
// Member the Run most recently submitted for one.
internal sealed record GroupRunState(Guid RunId, Guid GroupId, string Name, GroupRunMode Mode,
    ImmutableArray<Guid> Members, int Index, RunKey? Member = null);
internal sealed record ScheduledSettlement(RunKey Key, string Name,
    CleanupStage Cleanup = CleanupStage.None, Exception? Failure = null)
{
    internal bool NeedsCleanup => Cleanup is CleanupStage.Pending or CleanupStage.WaitingForGate;
}

internal sealed record RunningConfiguration(Guid Id, string Name);

// Dispatcher-owned immutable view. An open presenter remains in flight until its receipt.
internal sealed record RunOrchestration(RunLifecycleState Lifecycle)
{
    internal RunIntent? Preparing { get; init; }
    internal RunKey? RunningKey { get; init; }
    internal RunningConfiguration? RunningConfiguration {
        get {
            if (Preparing is { } preparing) return new(preparing.Input.ConfigurationId, preparing.ConfigurationName);
            if (RunningKey is not { } key) return null;
            var run = Lifecycle.Runs[key];
            return run.Owner is { } owner ? new(owner.Input.ConfigurationId, owner.ConfigurationName) : run.TakeoverConfiguration;
        }
    }

    internal ScheduledSettlement? Scheduled { get; init; }
    internal PendingOperation WindowOperation { get; init; }
    internal PendingOperation ScheduledOperation { get; init; }
    // The validated target is read-only until preparation takes ownership or the change-over is abandoned.
    internal Guid? ChangeOverTargetId { get; init; }
    // From admission of a group run until it ends, the Runtime Environment counts as busy.
    internal GroupRunState? Group { get; init; }
    internal PendingOperation Operation => ScheduledOperation != PendingOperation.None ? ScheduledOperation
        : WindowOperation != PendingOperation.None ? WindowOperation
        : ManualErrorPending ? PendingOperation.StartingRun : PendingOperation.None;
    internal IEnumerable<Deliver> PendingConclusions => Lifecycle.Deliveries.Concat(Lifecycle.InFlight.Values)
        .Where(d => d.Item is Present or PresentCleanupFailure);
    internal bool ManualErrorPending => PendingConclusions.Any(Lifecycle.IsManualError);

    internal bool HasTrackedQuitRun => Lifecycle.Quits.ContainsValue(QuitStage.Bound) || PendingQuitReason != null;
    internal string? PendingQuitReason => Lifecycle.Deliveries.Any(d => d.Item is RequestQuit)
        || Lifecycle.Quits.ContainsValue(QuitStage.Requested)
        ? "命令行任务已结束，正在等待退出" : null;

    internal RunKey? PendingStart(WorkerCoordinatorSnapshot view) =>
        Lifecycle.Runs.Values.FirstOrDefault(r => r.Owner != null && !r.Settled
            && (view.WorkerSnapshot == null || view.WorkerSnapshot.WorkerInstanceId == r.Key.WorkerInstanceId)
            && !(view.Fresh && Matches(view.WorkerSnapshot?.ActiveRun, r)))?.Key;

    private static bool Matches(RunSnapshot? snapshot, TrackedRun run) =>
        snapshot?.RunId == run.Key.RunId && snapshot.PlanDigest == run.Digest;
}
