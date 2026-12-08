namespace Gui.Models;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
    Critical = 4
}

// A run log keeps the Run and Plan Item it came from, so the activity panel can group it under its task.
public sealed record LogEntry(DateTimeOffset Timestamp, LogLevel Level, string Message,
    Guid? RunId = null, Guid? PlanItemId = null, string? TaskLabel = null)
{
    public string DisplayLevel => Level.ToString().ToUpperInvariant();

    public override string ToString() =>
        $"[{Timestamp:HH:mm:ss.fff}] [{DisplayLevel}] {Message}";
}

// StartUnknown and Unconfirmed are a Run heading's result when the lifecycle could not settle it.
public enum RunLogStatus { None, Running, Succeeded, Failed, Stopped, StartUnknown, Unconfirmed, Skipped }

internal static class RunLogStatusText
{
    internal static string Of(RunLogStatus status) => status switch {
        RunLogStatus.Running => "进行中",
        RunLogStatus.Succeeded => "已完成",
        RunLogStatus.Failed => "失败",
        RunLogStatus.Stopped => "已停止",
        RunLogStatus.StartUnknown => "启动结果未知",
        RunLogStatus.Unconfirmed => "运行结果未确认",
        _ => string.Empty
    };
}

public enum RunTriggerKind
{
    Manual = 0,
    Scheduled = 1,
    Autostart = 2,
    OnLaunch = 3,
    Continue = 4
}

public sealed record RunGroupMember(string Name, int Position, int Count);

public sealed record RunTrigger(RunTriggerKind Kind, RunGroupMember? Group = null)
{
    public override string ToString()
    {
        var label = Kind switch {
            RunTriggerKind.Manual => "手动",
            RunTriggerKind.Scheduled => "定时",
            RunTriggerKind.Autostart => "开机自启",
            RunTriggerKind.OnLaunch => "启动时自动执行",
            RunTriggerKind.Continue => "继续运行",
            _ => throw new ArgumentOutOfRangeException(nameof(Kind))
        };
        return Group is null ? label : $"配置组「{Group.Name}」第 {Group.Position}/{Group.Count} 项 · {label}";
    }
}

internal static class RunDate
{
    internal static string Format(DateTimeOffset timestamp, TimeProvider clock)
    {
        var local = TimeZoneInfo.ConvertTime(timestamp, clock.LocalTimeZone);
        return (clock.GetLocalNow().Date - local.Date).Days switch {
            0 => $"{local:HH:mm}", 1 => $"昨天 {local:HH:mm}", _ => $"{local:MM-dd HH:mm}"
        };
    }
}

// The heading above one Run in a configuration's 运行动态: how it was started, when, and how it ended. Trigger is
// null when an older claim did not record it.
public sealed record RunLogHeader(Guid RunId, RunTrigger? Trigger, DateTimeOffset StartedAt)
{
    public RunLogStatus Status { get; init; } = RunLogStatus.Running;

    public string? SkipReason { get; init; }

    public string TimeText { get; private init; } = RunDate.Format(StartedAt, TimeProvider.System);

    internal RunLogHeader ForClock(TimeProvider clock)
    {
        var time = RunDate.Format(StartedAt, clock);
        return time == TimeText ? this : this with { TimeText = time };
    }

    public string Title => Status == RunLogStatus.Skipped ? $"{Trigger} · {TimeText} · {StatusText}"
        : Trigger is null ? TimeText : $"{Trigger} · {TimeText}";

    public string StatusText => Status == RunLogStatus.Skipped ? $"已跳过：{SkipReason}" : RunLogStatusText.Of(Status);

    public override string ToString() => Title;
}

// The heading above one stretch of consecutive run logs from the same Plan Item within a Run.
public sealed record RunLogGroup(Guid? PlanItemId, string Label)
{
    public Guid? RunId { get; init; }
    public RunLogStatus Status { get; init; }

    public string StatusText => RunLogStatusText.Of(Status);

    public override string ToString() => Label;
}
