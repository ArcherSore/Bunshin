using System.Collections.ObjectModel;
using Gui.Models;
using Protocol;

namespace Gui.Views;

// Both the panel and the test view show the newest Run and its newest entries first.
internal sealed record RunActivityView(RunLogHeader Heading, IReadOnlyList<LogEntry> Entries);

// Consecutive entries from one Plan Item share a heading. Late entries go back under their own Run.
internal sealed class RunLogFeed(int capacity, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private sealed class Section(RunLogHeader heading)
    {
        internal Guid RunId { get; } = heading.RunId;
        internal DateTimeOffset StartedAt { get; } = heading.StartedAt;
        internal int Rows { get; set; } = 1;
        internal int Entries { get; set; }
    }

    // In the same order as Items.
    private readonly List<Section> _sections = [];
    // Runs the capacity took out; their late entries are not shown again.
    private readonly HashSet<Guid> _evicted = [];

    internal ObservableCollection<object> Items { get; } = [];

    internal int EntryCount { get; private set; }

    internal bool Evicted(Guid runId) => _evicted.Contains(runId);

    // A Run submitted again under the same Run ID keeps its place and takes the new heading.
    internal void Open(RunLogHeader header)
    {
        header = header.ForClock(_clock);
        _evicted.Remove(header.RunId);
        var index = _sections.FindIndex(section => section.RunId == header.RunId);
        if (index >= 0) {
            Items[StartOf(index)] = header;
            return;
        }
        _sections.Insert(0, new(header));
        Items.Insert(0, header);
        Trim();
    }

    // The heading is used only when the entry's Run has no section here yet. Returns the rows inserted, so a reader
    // scrolled away can keep their place.
    internal (int Index, int Count) Add(LogEntry entry, RunLogHeader heading)
    {
        var index = _sections.FindIndex(section => section.RunId == heading.RunId);
        var opened = index < 0;
        if (opened) {
            // After a clear, a late entry still takes its Run's place by start time.
            index = _sections.FindIndex(section => section.StartedAt < heading.StartedAt);
            if (index < 0) index = _sections.Count;
            _sections.Insert(index, new(heading));
            Items.Insert(StartOf(index), heading.ForClock(_clock));
        }
        var section = _sections[index];
        var start = StartOf(index);
        var first = start + 1;
        var at = first;
        int rows;
        if (entry.PlanItemId is { } itemId && first < start + section.Rows
            && Items[first] is RunLogGroup { PlanItemId: var top } group && top == itemId) {
            at = first + 1;
            Items.Insert(at, entry);
            // A heading made before the Run Plan label was known takes it from the first entry that has it.
            if (entry.TaskLabel is { } label && label != group.Label) {
                Items[first] = group with { Label = label };
            }
            rows = 1;
        } else if (entry.PlanItemId is { } newItem) {
            Items.Insert(first, entry);
            Items.Insert(first, new RunLogGroup(newItem, entry.TaskLabel ?? string.Empty) { RunId = entry.RunId });
            rows = 2;
        } else {
            Items.Insert(first, entry);
            rows = 1;
        }
        section.Rows += rows;
        section.Entries++;
        EntryCount++;
        Trim();
        // A late entry can take its old Run out with it.
        return !_sections.Contains(section) ? (0, 0) : opened ? (start, first - start + rows) : (at, rows);
    }

    // Whole Runs go, oldest first; a heading without entries counts as one. A single Run longer than the capacity
    // loses its oldest entries instead, so the Run still running keeps its heading.
    private void Trim()
    {
        while (_sections.Count > 1 && _sections.Sum(section => Math.Max(section.Entries, 1)) > capacity) {
            var last = _sections[^1];
            for (var row = 0; row < last.Rows; row++) {
                Items.RemoveAt(Items.Count - 1);
            }
            EntryCount -= last.Entries;
            _evicted.Add(last.RunId);
            _sections.RemoveAt(_sections.Count - 1);
        }
        while (EntryCount > capacity) {
            var only = _sections[0];
            Items.RemoveAt(Items.Count - 1);
            only.Rows--;
            only.Entries--;
            EntryCount--;
            if (Items[^1] is RunLogGroup) {
                Items.RemoveAt(Items.Count - 1);
                only.Rows--;
            }
        }
    }

    private int StartOf(int index)
    {
        var start = 0;
        for (var section = 0; section < index; section++) {
            start += _sections[section].Rows;
        }
        return start;
    }

    // Headings keep their last known status when the Run is no longer reported.
    internal void Observe(Func<Guid, RunLogStatus> runStatus, Func<Guid, Guid, RunLogStatus> itemStatus)
    {
        for (var index = 0; index < Items.Count; index++) {
            if (Items[index] is RunLogHeader header) {
                if (runStatus(header.RunId) is var status and not RunLogStatus.None && status != header.Status) {
                    Items[index] = header with { Status = status };
                }
            } else if (Items[index] is RunLogGroup { RunId: { } runId, PlanItemId: { } itemId } group
                && itemStatus(runId, itemId) is var state and not RunLogStatus.None && state != group.Status) {
                Items[index] = group with { Status = state };
            }
        }
    }

    internal void RefreshDates()
    {
        for (var i = 0; i < Items.Count; i++) {
            if (Items[i] is RunLogHeader header) {
                var updated = header.ForClock(_clock);
                if (updated != header) Items[i] = updated;
            }
        }
    }

    internal IReadOnlyList<RunActivityView> Read()
    {
        var views = new List<RunActivityView>();
        var row = 0;
        foreach (var section in _sections) {
            var rows = Items.Skip(row).Take(section.Rows).ToArray();
            views.Add(new((RunLogHeader)rows[0], rows.OfType<LogEntry>().ToArray()));
            row += section.Rows;
        }
        return views;
    }

    internal void Clear()
    {
        Items.Clear();
        _sections.Clear();
        EntryCount = 0;
    }
}

// The 运行动态 of every configuration, kept in memory until the GUI exits, and which configuration each Run of this
// process belongs to. A Run's binding outlives its persisted claim, so its late Worker logs and closing entries still
// find their configuration; only deleting the configuration drops it. Used on the GUI dispatcher only.
internal sealed class RunActivity(int capacity, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private sealed class Binding(Guid configurationId, RunLogHeader heading)
    {
        internal Guid ConfigurationId { get; } = configurationId;
        internal RunLogHeader Heading { get; set; } = heading;
    }

    private readonly Dictionary<Guid, RunLogFeed> _feeds = [];
    private readonly Dictionary<Guid, Binding> _runs = [];

    internal RunLogFeed FeedFor(Guid configurationId)
    {
        if (!_feeds.TryGetValue(configurationId, out var feed)) {
            feed = new RunLogFeed(capacity, _clock);
            _feeds.Add(configurationId, feed);
        }
        return feed;
    }

    internal bool Knows(Guid runId) => _runs.ContainsKey(runId);

    internal void RefreshDates()
    {
        foreach (var feed in _feeds.Values) feed.RefreshDates();
    }

    internal RunLogStatus StatusFor(Guid runId) =>
        _runs.GetValueOrDefault(runId)?.Heading.Status ?? RunLogStatus.None;

    internal Guid? ConfigurationOf(Guid runId) => _runs.GetValueOrDefault(runId)?.ConfigurationId;

    // A Run starts its section with a heading before any of its logs arrive.
    internal void Open(Guid configurationId, RunLogHeader heading)
    {
        _runs[heading.RunId] = new(configurationId, heading);
        FeedFor(configurationId).Open(heading);
    }

    // A clear keeps the binding; a deleted configuration or an evicted Run no longer receives entries.
    internal (Guid ConfigurationId, int Index, int Count)? Add(LogEntry entry)
    {
        if (entry.RunId is not { } runId || !_runs.TryGetValue(runId, out var binding)) return null;
        var feed = FeedFor(binding.ConfigurationId);
        if (feed.Evicted(runId)) return null;
        var (index, count) = feed.Add(entry, binding.Heading);
        return (binding.ConfigurationId, index, count);
    }

    // Clearing keeps the bindings, so a Run's next entry reopens its section.
    internal void Clear(Guid configurationId) => _feeds.GetValueOrDefault(configurationId)?.Clear();

    internal void Forget(Guid configurationId)
    {
        _feeds.Remove(configurationId);
        foreach (var runId in _runs.Where(run => run.Value.ConfigurationId == configurationId).Select(run => run.Key)
            .ToArray()) {
            _runs.Remove(runId);
        }
    }

    // A settled result stays with the binding even after the lifecycle stops tracking the Run.
    internal void Conclude(Guid runId, RunLogStatus status)
    {
        if (_runs.GetValueOrDefault(runId) is { } binding) binding.Heading = binding.Heading with { Status = status };
    }

    // runOf finds a Run's latest snapshot; only an ended one changes the heading.
    internal void Observe(Func<Guid, RunSnapshot?> runOf)
    {
        foreach (var binding in _runs.Values) {
            var status = runOf(binding.Heading.RunId) is { State: RunState.Succeeded or RunState.Failed or RunState.Cancelled } run
                ? StatusOf(run.State) : RunLogStatus.None;
            if (status != RunLogStatus.None && status != binding.Heading.Status) {
                binding.Heading = binding.Heading with { Status = status };
            }
        }
        foreach (var feed in _feeds.Values) {
            feed.Observe(StatusFor,
                (runId, itemId) => runOf(runId)?.Items.FirstOrDefault(item => item.PlanItemId == itemId) is { } item
                    ? RunProgress.Map(item) switch {
                        PlanItemProgress.Running => RunLogStatus.Running,
                        PlanItemProgress.Succeeded => RunLogStatus.Succeeded,
                        PlanItemProgress.Failed => RunLogStatus.Failed,
                        PlanItemProgress.Stopped => RunLogStatus.Stopped,
                        _ => RunLogStatus.None
                    } : RunLogStatus.None);
        }
    }

    internal static RunLogStatus StatusOf(RunState state) => state switch {
        RunState.Succeeded => RunLogStatus.Succeeded,
        RunState.Failed => RunLogStatus.Failed,
        RunState.Cancelled => RunLogStatus.Stopped,
        _ => RunLogStatus.Running
    };

    internal IReadOnlyList<RunActivityView> Read(Guid configurationId) =>
        _feeds.GetValueOrDefault(configurationId)?.Read() ?? [];
}
