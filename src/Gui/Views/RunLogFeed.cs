using System.Collections.ObjectModel;
using Gui.Models;
using Protocol;

namespace Gui.Views;

// One Run of a configuration's 运行动态 as the test entry reads it: its heading (null for entries outside any Run)
// and its entries, newest first.
internal sealed record RunActivityView(RunLogHeader? Heading, IReadOnlyList<LogEntry> Entries);

// One configuration's 运行动态, newest first. Each Run is a section under its RunLogHeader; within it, consecutive
// entries from one Plan Item share a RunLogGroup heading at their newest end. Entries that name no Run form a section
// without a heading. A late entry goes back into its own Run's section.
internal sealed class RunLogFeed(int capacity)
{
    private sealed class Section(Guid? runId, bool headed)
    {
        internal Guid? RunId { get; } = runId;
        internal bool Headed { get; } = headed;
        internal int Rows { get; set; }
        internal int Entries { get; set; }
    }

    // In the same order as Items.
    private readonly List<Section> _sections = [];

    internal ObservableCollection<object> Items { get; } = [];

    internal int EntryCount { get; private set; }

    internal bool Contains(Guid runId) => _sections.Exists(section => section.RunId == runId);

    // A Run submitted again under the same Run ID keeps its place and takes the new heading.
    internal void Open(RunLogHeader header)
    {
        var index = _sections.FindIndex(section => section.RunId == header.RunId);
        if (index >= 0 && _sections[index].Headed) {
            Items[StartOf(index)] = header;
            return;
        }
        _sections.Insert(0, new(header.RunId, headed: true) { Rows = 1 });
        Items.Insert(0, header);
        Trim();
    }

    // The heading is used only when the entry's Run has no section here yet. Returns the rows inserted, so a reader
    // scrolled away can keep their place.
    internal (int Index, int Count) Add(LogEntry entry, RunLogHeader? heading = null)
    {
        var index = entry.RunId is { } runId ? _sections.FindIndex(section => section.RunId == runId)
            : _sections.Count != 0 && _sections[0].RunId is null ? 0 : -1;
        var opened = index < 0;
        if (opened) {
            index = 0;
            _sections.Insert(0, new(entry.RunId, heading is not null));
            if (heading is not null) {
                Items.Insert(0, heading);
                _sections[0].Rows = 1;
            }
        }
        var section = _sections[index];
        var start = StartOf(index);
        var first = start + (section.Headed ? 1 : 0);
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

    internal IReadOnlyList<RunActivityView> Read()
    {
        var views = new List<RunActivityView>();
        var row = 0;
        foreach (var section in _sections) {
            var rows = Items.Skip(row).Take(section.Rows).ToArray();
            views.Add(new(rows.OfType<RunLogHeader>().SingleOrDefault(), rows.OfType<LogEntry>().ToArray()));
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
internal sealed class RunActivity(int capacity)
{
    private sealed class Binding(Guid configurationId, RunLogHeader heading)
    {
        internal Guid ConfigurationId { get; } = configurationId;
        internal RunLogHeader Heading { get; set; } = heading;
        // Cleared while it had not ended, so its next entry opens its section again.
        internal bool Reopens { get; set; }
        internal bool Ended => Heading.Status is RunLogStatus.Succeeded or RunLogStatus.Failed or RunLogStatus.Stopped;
    }

    private readonly Dictionary<Guid, RunLogFeed> _feeds = [];
    private readonly Dictionary<Guid, Binding> _runs = [];

    internal RunLogFeed FeedFor(Guid configurationId)
    {
        if (!_feeds.TryGetValue(configurationId, out var feed)) {
            feed = new RunLogFeed(capacity);
            _feeds.Add(configurationId, feed);
        }
        return feed;
    }

    internal bool Knows(Guid runId) => _runs.ContainsKey(runId);

    internal Guid? ConfigurationOf(Guid runId) => _runs.GetValueOrDefault(runId)?.ConfigurationId;

    // A Run starts its section with a heading before any of its logs arrive.
    internal void Open(Guid configurationId, RunLogHeader heading)
    {
        _runs[heading.RunId] = new(configurationId, heading);
        FeedFor(configurationId).Open(heading);
    }

    // An entry of a Run goes to the Run's configuration and is dropped when no configuration owns the Run, or when the
    // Run's section is gone: taken out by the capacity, or cleared after the Run ended. Any other entry goes to the
    // configuration given. Returns where it went and the rows it inserted.
    internal (Guid ConfigurationId, int Index, int Count)? Add(LogEntry entry, Guid? configurationId = null)
    {
        if (entry.RunId is { } runId) {
            if (_runs.GetValueOrDefault(runId) is not { } binding) return null;
            var feed = FeedFor(binding.ConfigurationId);
            if (!feed.Contains(runId)) {
                if (!binding.Reopens || binding.Ended) return null;
                binding.Reopens = false;
            }
            var (index, count) = feed.Add(entry, binding.Heading);
            return (binding.ConfigurationId, index, count);
        }
        if (configurationId is not { } id) return null;
        var (at, rows) = FeedFor(id).Add(entry);
        return (id, at, rows);
    }

    // Clearing keeps the bindings, so a Run still going reopens its section with its next entry.
    internal void Clear(Guid configurationId)
    {
        _feeds.GetValueOrDefault(configurationId)?.Clear();
        foreach (var binding in _runs.Values.Where(binding => binding.ConfigurationId == configurationId && !binding.Ended)) {
            binding.Reopens = true;
        }
    }

    internal void Forget(Guid configurationId)
    {
        _feeds.Remove(configurationId);
        foreach (var runId in _runs.Where(run => run.Value.ConfigurationId == configurationId).Select(run => run.Key)
            .ToArray()) {
            _runs.Remove(runId);
        }
    }

    // runOf finds a Run's latest snapshot; concluded is the result the lifecycle settled a Run with when no ended
    // snapshot says otherwise (None while it has not).
    internal void Observe(Func<Guid, RunSnapshot?> runOf, Func<Guid, RunLogStatus> concluded)
    {
        foreach (var binding in _runs.Values) {
            var runId = binding.Heading.RunId;
            var run = runOf(runId);
            var status = run is { State: RunState.Succeeded or RunState.Failed or RunState.Cancelled } ? StatusOf(run.State)
                : concluded(runId) is var settled and not RunLogStatus.None ? settled
                : run is not null ? RunLogStatus.Running : RunLogStatus.None;
            if (status != RunLogStatus.None && status != binding.Heading.Status) {
                binding.Heading = binding.Heading with { Status = status };
            }
        }
        foreach (var feed in _feeds.Values) {
            feed.Observe(runId => _runs.GetValueOrDefault(runId)?.Heading.Status ?? RunLogStatus.None,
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

    private static RunLogStatus StatusOf(RunState state) => state switch {
        RunState.Succeeded => RunLogStatus.Succeeded,
        RunState.Failed => RunLogStatus.Failed,
        RunState.Cancelled => RunLogStatus.Stopped,
        _ => RunLogStatus.Running
    };

    internal IReadOnlyList<RunActivityView> Read(Guid configurationId) =>
        _feeds.GetValueOrDefault(configurationId)?.Read() ?? [];
}
