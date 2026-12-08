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
public enum RunLogStatus { None, Running, Succeeded, Failed, Stopped, StartUnknown, Unconfirmed }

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

// The heading above one Run in a configuration's 运行动态: how it was started, when, and how it ended. Trigger is
// null for a Run this window did not start, such as one still running when the GUI restarted.
public sealed record RunLogHeader(Guid RunId, string? Trigger, DateTimeOffset StartedAt)
{
    public RunLogStatus Status { get; init; } = RunLogStatus.Running;

    public string TimeText => StartedAt.ToString("MM-dd HH:mm");

    public string Title => Trigger is null ? TimeText : $"{Trigger} · {TimeText}";

    public string StatusText => RunLogStatusText.Of(Status);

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
