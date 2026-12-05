using ProjectModel;

namespace Gui.Views;

internal enum ScheduleOutcome { Run, Skip, Invalid }

// A configuration or a configuration group: both own schedule policies and take part in same-minute decisions.
internal sealed record ScheduleTarget(Guid Id, string Name, IReadOnlyList<SchedulePolicy> SchedulePolicies,
    bool IsGroup, bool InGroup)
{
    // Sidebar order: each group's title, then its members, then the ungrouped configurations in sidebar order.
    internal static IReadOnlyList<ScheduleTarget> InSidebarOrder(IReadOnlyList<ConfigurationGroup> groups,
        IReadOnlyList<TaskConfiguration> configurations)
    {
        var targets = new List<ScheduleTarget>();
        foreach (var group in groups) {
            targets.Add(new(group.Id, group.Name, group.SchedulePolicies, true, false));
            targets.AddRange(group.MemberIds.Select(id => configurations.Single(c => c.Id == id))
                .Select(c => new ScheduleTarget(c.Id, c.Name, c.SchedulePolicies, false, true)));
        }
        var members = groups.SelectMany(group => group.MemberIds).ToHashSet();
        targets.AddRange(configurations.Where(c => !members.Contains(c.Id))
            .Select(c => new ScheduleTarget(c.Id, c.Name, c.SchedulePolicies, false, false)));
        return targets;
    }
}

internal sealed record ScheduleEntry(ScheduleTarget Target, IReadOnlyList<SchedulePolicy> Policies);

internal sealed record ScheduleOccurrence(
    DateTime Time, IReadOnlyList<ScheduleEntry> Entries, ScheduleTarget? Winner);

// Predicts what the scheduler will do from the saved policies, in the same order it decides: per local minute, the
// first target in sidebar order that can run wins and the rest are skipped. Busy runtime states are not predicted.
internal sealed class SchedulePreview
{
    internal static readonly DayOfWeek[] WeekOrder = [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday,
        DayOfWeek.Saturday, DayOfWeek.Sunday];
    private static readonly string[] DayNames = ["日", "一", "二", "三", "四", "五", "六"];

    // One line per time point: either this target is skipped for Winner, or it skips the Losers.
    private sealed record ScheduleConflict(IReadOnlyList<DayOfWeek> Days, TimeOnly Time, ScheduleTarget? Winner,
        IReadOnlyList<ScheduleTarget> Losers);

    private readonly IReadOnlyList<ScheduleTarget> _targets;
    private readonly Func<Guid, string?> _invalidReason;
    private readonly Dictionary<Guid, string?> _reasons = [];

    internal SchedulePreview(IReadOnlyList<ScheduleTarget> targets, Func<Guid, string?> invalidReason,
        DateTime now, int days = 8)
    {
        _targets = targets;
        _invalidReason = invalidReason;
        Now = now;
        Occurrences = Enumerate(days);
    }

    internal DateTime Now { get; }
    internal IReadOnlyList<ScheduleTarget> Targets => _targets;
    internal IReadOnlyList<ScheduleOccurrence> Occurrences { get; }
    internal ScheduleOccurrence? NextRun => Occurrences.FirstOrDefault(o => o.Winner is not null);

    internal ScheduleTarget? Target(Guid id) => _targets.FirstOrDefault(target => target.Id == id);

    internal string? InvalidReason(ScheduleTarget target)
    {
        if (!_reasons.TryGetValue(target.Id, out var reason)) {
            _reasons[target.Id] = reason = _invalidReason(target.Id);
        }
        return reason;
    }

    internal ScheduleTarget? WinnerAt(DayOfWeek day, TimeOnly time) => _targets.FirstOrDefault(target =>
        InvalidReason(target) is null && target.SchedulePolicies.Any(policy => policy.FiresAt(day, time)));

    // The target another one is skipped for at this minute. A target that cannot run is never called skipped: its
    // reason is that it cannot run.
    internal ScheduleTarget? SkippedFor(ScheduleTarget target, DayOfWeek day, TimeOnly time) =>
        InvalidReason(target) is null && WinnerAt(day, time) is { } winner && winner.Id != target.Id ? winner : null;

    internal (ScheduleOccurrence Occurrence, ScheduleOutcome Outcome)? NextFor(ScheduleTarget target,
        SchedulePolicy? policy = null)
    {
        var occurrence = Occurrences.FirstOrDefault(o => o.Entries.Any(e => e.Target.Id == target.Id
            && (policy is null || e.Policies.Contains(policy))));
        if (occurrence is null) {
            return null;
        }
        // A target that cannot run needs fixing whatever else is due, so that outranks being skipped.
        return (occurrence, InvalidReason(target) is not null ? ScheduleOutcome.Invalid
            : occurrence.Winner?.Id == target.Id ? ScheduleOutcome.Run : ScheduleOutcome.Skip);
    }

    // Same-minute conflicts of one enabled policy: one line per winner and time it loses to, and one line per time
    // it wins listing everything it skips then, over all days of that time.
    private List<ScheduleConflict> Conflicts(ScheduleTarget target, SchedulePolicy policy)
    {
        if (!policy.Enabled) {
            return [];
        }
        var lost = new List<(ScheduleTarget Winner, TimeOnly Time, List<DayOfWeek> Days)>();
        var won = new List<(ScheduleTarget Loser, TimeOnly Time, List<DayOfWeek> Days)>();
        foreach (var time in policy.Times) {
            foreach (var day in WeekOrder.Where(policy.Days.Contains)) {
                if (SkippedFor(target, day, time) is { } winner) {
                    Add(lost, winner, time, day);
                    continue;
                }
                if (WinnerAt(day, time)?.Id != target.Id) {
                    continue;
                }
                foreach (var loser in _targets.Where(other => other.Id != target.Id
                    && other.SchedulePolicies.Any(p => p.FiresAt(day, time)))) {
                    Add(won, loser, time, day);
                }
            }
        }
        return [
            .. lost.Select(item => new ScheduleConflict(item.Days, item.Time, item.Winner, [])),
            .. won.GroupBy(item => item.Time)
                .Select(group => new ScheduleConflict(WeekOrder.Where(day => group.Any(item => item.Days.Contains(day)))
                    .ToArray(), group.Key, null, group.Select(item => item.Loser).ToArray()))
        ];

        static void Add(List<(ScheduleTarget, TimeOnly, List<DayOfWeek>)> list, ScheduleTarget other, TimeOnly time,
            DayOfWeek day)
        {
            var index = list.FindIndex(item => item.Item1.Id == other.Id && item.Item2 == time);
            if (index < 0) {
                list.Add((other, time, [day]));
            } else {
                list[index].Item3.Add(day);
            }
        }
    }

    internal IReadOnlyList<(bool Error, string Text)> Issues(ScheduleTarget target, SchedulePolicy policy)
    {
        var issues = new List<(bool, string)>();
        if (policy.Days.Count == 0) {
            issues.Add((false, "未选星期，不会运行。"));
        } else if (policy.Times.Count == 0) {
            issues.Add((false, "未设时间，不会运行。"));
        }
        if (policy.Enabled && InvalidReason(target) is { } reason) {
            issues.Add((true, $"{reason.TrimEnd('。')}，到点时无法运行。"));
        }
        foreach (var conflict in Conflicts(target, policy)) {
            var when = $"{DaysText(conflict.Days)} {TimeText(conflict.Time)}";
            issues.Add((false, conflict.Winner is { } winner
                ? $"{when} 与「{winner.Name}」同时到点，{(target.IsGroup ? "本组" : "本配置")}将跳过。"
                : $"{when} 同时到点的{Names(conflict.Losers)}将跳过。"));
        }
        return issues;
    }

    internal string? ConflictSummary(ScheduleTarget target, SchedulePolicy policy)
    {
        if (Conflicts(target, policy).FirstOrDefault() is not { } conflict) {
            return null;
        }
        var time = TimeText(conflict.Time);
        return conflict.Winner is not null ? $"{time} 将跳过" : $"{Names(conflict.Losers)}{time} 将跳过";
    }

    // The picker shows one short state; the reason is in the editor.
    internal (ScheduleOutcome? Outcome, string Text) ListState(Guid id)
    {
        if (Target(id) is not { } target || NextFor(target) is not { } next) {
            return (null, "未安排");
        }
        var (occurrence, outcome) = next;
        var when = WhenText(occurrence.Time, Now);
        return (outcome, outcome switch {
            ScheduleOutcome.Skip => $"{when} 将跳过",
            ScheduleOutcome.Invalid => $"{when} · 无法运行",
            _ => when
        });
    }

    private static string Names(IEnumerable<ScheduleTarget> targets) =>
        string.Concat(targets.Select(target => $"「{target.Name}」"));

    internal static string TimeText(TimeOnly time) => time.ToString("HH\\:mm");

    internal static string DayName(DayOfWeek day) => "周" + DayNames[(int)day];

    internal static string DaysText(IEnumerable<DayOfWeek> days)
    {
        var ordered = WeekOrder.Where(days.Contains).ToArray();
        if (ordered.Length == 0) {
            return "未选星期";
        }
        if (ordered.Length == 7) {
            return "每天";
        }
        if (ordered.SequenceEqual(WeekOrder[..5])) {
            return "工作日";
        }
        if (ordered.SequenceEqual(WeekOrder[5..])) {
            return "周末";
        }
        var indexes = ordered.Select(d => Array.IndexOf(WeekOrder, d)).ToArray();
        if (ordered.Length >= 3 && indexes.Zip(indexes.Skip(1)).All(pair => pair.Second == pair.First + 1)) {
            return $"{DayName(ordered[0])}至{DayName(ordered[^1])}";
        }
        return "周" + string.Join("、", ordered.Select(d => DayNames[(int)d]));
    }

    internal static string Summary(SchedulePolicy policy) => $"{DaysText(policy.Days)} " +
        (policy.Times.Count == 0 ? "未设时间" : string.Join("、", policy.Times.Select(TimeText)));

    // Like MXU's collapsed schedule: up to three times are listed, more become a count; the tooltip has them all.
    internal static string ShortSummary(SchedulePolicy policy) => policy.Times.Count <= 3 ? Summary(policy)
        : $"{DaysText(policy.Days)} · {policy.Times.Count} 个时间";

    internal static string WhenText(DateTime time, DateTime now) => (time.Date - now.Date).Days switch {
        0 => "今天",
        1 => "明天",
        _ => DayName(time.DayOfWeek)
    } + " " + time.ToString("HH\\:mm");

    internal static string InText(DateTime time, DateTime now)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling((time - now).TotalMinutes));
        return minutes switch {
            < 60 => $"{minutes} 分钟后",
            < 1440 => $"{minutes / 60} 小时 {minutes % 60} 分后",
            _ => $"{minutes / 1440} 天 {minutes % 1440 / 60} 小时后"
        };
    }

    // Accepts 8, 8:05, 805, 0805 and the full-width colon.
    internal static TimeOnly? ParseTime(string text)
    {
        var value = text.Trim().Replace('：', ':');
        int hour, minute;
        if (value.Contains(':')) {
            var parts = value.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[0], out hour) || !int.TryParse(parts[1], out minute)) {
                return null;
            }
        } else if (value.Length is >= 1 and <= 4 && int.TryParse(value, out var number)) {
            (hour, minute) = value.Length <= 2 ? (number, 0) : (number / 100, number % 100);
        } else {
            return null;
        }
        return hour is >= 0 and < 24 && minute is >= 0 and < 60 ? new TimeOnly(hour, minute) : null;
    }

    private IReadOnlyList<ScheduleOccurrence> Enumerate(int days)
    {
        var occurrences = new List<ScheduleOccurrence>();
        for (var offset = 0; offset < days; offset++) {
            var date = Now.Date.AddDays(offset);
            var groups = new SortedDictionary<DateTime, List<ScheduleEntry>>();
            foreach (var target in _targets) {
                foreach (var policy in target.SchedulePolicies) {
                    if (!policy.Enabled || !policy.Days.Contains(date.DayOfWeek)) {
                        continue;
                    }
                    foreach (var time in policy.Times) {
                        var at = date.Add(time.ToTimeSpan());
                        // The scheduler only matches the current minute, so a minute already under way is past.
                        if (at <= Now) {
                            continue;
                        }
                        if (!groups.TryGetValue(at, out var entries)) {
                            groups[at] = entries = [];
                        }
                        var index = entries.FindIndex(e => e.Target == target);
                        if (index < 0) {
                            entries.Add(new(target, [policy]));
                        } else if (!entries[index].Policies.Contains(policy)) {
                            entries[index] = entries[index] with { Policies = [.. entries[index].Policies, policy] };
                        }
                    }
                }
            }
            foreach (var (at, entries) in groups) {
                occurrences.Add(new(at, entries, entries.Select(e => e.Target)
                    .FirstOrDefault(t => InvalidReason(t) is null)));
            }
        }
        return occurrences;
    }
}
