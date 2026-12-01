using redb.Tsak.Client;
using redb.Tsak.Contracts;

namespace redb.Tsak.Web.Services;

/// <summary>A row of the log view: a log line, or a marker the dashboard puts between lines (a gap, a restart).</summary>
/// <param name="Entry">The log line; null for a marker.</param>
/// <param name="Marker">The marker's text; null for a log line.</param>
public sealed record LogRow(LogEntry? Entry, string? Marker)
{
    /// <summary>A log line.</summary>
    public static LogRow Line(LogEntry entry) => new(entry, null);

    /// <summary>A marker between lines.</summary>
    public static LogRow Note(string text) => new(null, text);
}

/// <summary>Where a tail reads a node's log buffer from; <see cref="TsakApiClient"/> through <see cref="ClientLogSource"/>.</summary>
public interface ILogSource
{
    /// <summary>The newest <paramref name="limit"/> entries, newest first.</summary>
    Task<LogsResponse> RecentAsync(int limit, CancellationToken ct);

    /// <summary>Up to <paramref name="limit"/> entries after <paramref name="afterId"/>, oldest first.</summary>
    Task<LogsResponse> AfterAsync(long afterId, int limit, CancellationToken ct);

    /// <summary>Up to <paramref name="limit"/> entries before <paramref name="beforeId"/>, newest first.</summary>
    Task<LogsResponse> BeforeAsync(long beforeId, int limit, CancellationToken ct);
}

/// <summary>The node API of one node as a <see cref="ILogSource"/>.</summary>
public sealed class ClientLogSource(TsakApiClient client) : ILogSource
{
    /// <inheritdoc />
    public Task<LogsResponse> RecentAsync(int limit, CancellationToken ct) => client.GetLogsAsync(limit: limit, ct: ct);

    /// <inheritdoc />
    public Task<LogsResponse> AfterAsync(long afterId, int limit, CancellationToken ct) =>
        client.GetLogsAsync(afterId: afterId, limit: limit, ct: ct);

    /// <inheritdoc />
    public Task<LogsResponse> BeforeAsync(long beforeId, int limit, CancellationToken ct) =>
        client.GetLogsBeforeAsync(beforeId, limit: limit, ct: ct);
}

/// <summary>
/// The log lines of one node that this browser tab has seen, kept while the tab is open (see
/// <see cref="LogTailCache"/>), so that coming back to the node's log page shows them at once and fetches only what
/// is new. The node numbers its lines from 0 in each process and keeps the newest of them (2000 by default):
/// <list type="bullet">
/// <item>the first visit reads the newest <see cref="FirstPage"/> lines; "load older" pages back from the oldest one
/// shown, <see cref="OlderPage"/> at a time, as far as the node still has them;</item>
/// <item>a return reads everything after the last line seen, in one go; lines the node dropped from its buffer in the
/// meantime are shown as one "N lines skipped" marker;</item>
/// <item>a restart of the node (its start time in the topology changed, or its newest line is older than the last one
/// seen) starts the tail anew with a marker, since the new process numbers its lines from 0 again.</item>
/// </list>
/// </summary>
public sealed class LogTail
{
    /// <summary>Lines read on the first visit.</summary>
    public const int FirstPage = 200;

    /// <summary>Lines read per "load older".</summary>
    public const int OlderPage = 200;

    /// <summary>Lines read per request when catching up.</summary>
    public const int AfterPage = 500;

    /// <summary>Requests at most per catch-up: well past a node buffer of 2000 lines.</summary>
    public const int MaxCatchUpRounds = 20;

    /// <summary>Every how many empty polls the tail checks that the node did not restart.</summary>
    public const int RestartCheckEvery = 10;

    private readonly List<LogRow> _rows = new();
    private readonly object _gate = new();
    private int _emptyPolls;
    // One read of the node at a time: the poll, a refresh and "load older" may overlap, and each moves the ids.
    private readonly SemaphoreSlim _io = new(1, 1);

    /// <summary>Creates the tail of node <paramref name="nodeId"/>, keeping at most <paramref name="capacity"/> rows.</summary>
    public LogTail(string nodeId, int capacity = 5000)
    {
        NodeId = nodeId;
        Capacity = capacity;
    }

    /// <summary>The node whose lines these are.</summary>
    public string NodeId { get; }

    /// <summary>Rows kept at most; the oldest go first, and "load older" brings them back.</summary>
    public int Capacity { get; }

    /// <summary>Whether the first page was read.</summary>
    public bool Loaded { get; private set; }

    /// <summary>Whether the node answered that it keeps no log buffer.</summary>
    public bool Unavailable { get; private set; }

    /// <summary>The node's start time when the tail was read, if the topology knows it.</summary>
    public DateTimeOffset? StartedAt { get; private set; }

    /// <summary>The id of the newest line held, -1 before any.</summary>
    public long LastId { get; private set; } = -1;

    /// <summary>The id of the oldest line held, null before any.</summary>
    public long? OldestId { get; private set; }

    /// <summary>Whether the node may still have lines older than the oldest one held.</summary>
    public bool HasOlder { get; private set; }

    /// <summary>The size of the node's buffer, as it last said.</summary>
    public int? BufferCapacity { get; private set; }

    /// <summary>The rows, oldest first (a copy).</summary>
    public IReadOnlyList<LogRow> Rows
    {
        get { lock (_gate) return _rows.ToArray(); }
    }

    /// <summary>Lines held, markers not counted.</summary>
    public int LineCount
    {
        get { lock (_gate) return _rows.Count(r => r.Entry is not null); }
    }

    /// <summary>
    /// Brings the tail up to date: the first page on the first visit, otherwise every line after the last one seen.
    /// <paramref name="startedAt"/> is the node's start time from the topology (null when unknown); a change of it
    /// starts the tail anew. <paramref name="poll"/> marks a periodic refresh, which checks for a restart only every
    /// <see cref="RestartCheckEvery"/> empty answers; a return to the page checks at once.
    /// </summary>
    public async Task SyncAsync(ILogSource source, DateTimeOffset? startedAt, bool poll, CancellationToken ct)
    {
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try { await SyncCoreAsync(source, startedAt, poll, ct).ConfigureAwait(false); }
        finally { _io.Release(); }
    }

    private async Task SyncCoreAsync(ILogSource source, DateTimeOffset? startedAt, bool poll, CancellationToken ct)
    {
        if (Loaded && startedAt is { } now && StartedAt is { } then && now != then)
            Restart($"The node restarted at {now:yyyy-MM-dd HH:mm:ss zzz}; the lines before are in its log files.");

        if (!Loaded)
        {
            await LoadFirstPageAsync(source, ct).ConfigureAwait(false);
            StartedAt = startedAt;
            return;
        }

        var any = false;
        for (var round = 0; round < MaxCatchUpRounds; round++)
        {
            var response = await source.AfterAsync(LastId, AfterPage, ct).ConfigureAwait(false);
            if (!Accept(response, out var entries)) return;
            if (entries.Length == 0) break;
            any = true;
            AppendNewer(entries);
            if (entries.Length < AfterPage) break;
        }

        if (any) { _emptyPolls = 0; return; }
        if (poll && ++_emptyPolls % RestartCheckEvery != 0) return;

        // Nothing after the last line seen: either nothing new, or a new process that numbers from 0 again.
        var newest = await source.RecentAsync(1, ct).ConfigureAwait(false);
        if (Accept(newest, out var top) && top.Length > 0 && top[0].Id < LastId)
        {
            Restart("The node restarted; the lines before are in its log files.");
            await LoadFirstPageAsync(source, ct).ConfigureAwait(false);
            StartedAt = startedAt;
        }
    }

    /// <summary>Reads the <see cref="OlderPage"/> lines before the oldest one held and puts them on top.</summary>
    public async Task LoadOlderAsync(ILogSource source, CancellationToken ct)
    {
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try { await LoadOlderCoreAsync(source, ct).ConfigureAwait(false); }
        finally { _io.Release(); }
    }

    private async Task LoadOlderCoreAsync(ILogSource source, CancellationToken ct)
    {
        if (!HasOlder || OldestId is not { } oldest) return;
        var response = await source.BeforeAsync(oldest, OlderPage, ct).ConfigureAwait(false);
        if (!Accept(response, out var newestFirst)) return;
        lock (_gate)
        {
            var older = newestFirst.Reverse().Select(LogRow.Line).ToList();
            var at = _rows.FindIndex(r => r.Entry is not null);
            _rows.InsertRange(at < 0 ? _rows.Count : at, older);
            if (older.Count > 0) OldestId = older[0].Entry!.Id;
            HasOlder = newestFirst.Length == OlderPage && OldestId > 0;
        }
    }

    /// <summary>Empties the view; new lines keep coming, and "load older" brings the cleared ones back.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _rows.Clear();
            OldestId = LastId + 1;
            HasOlder = LastId >= 0;
        }
    }

    private async Task LoadFirstPageAsync(ILogSource source, CancellationToken ct)
    {
        var response = await source.RecentAsync(FirstPage, ct).ConfigureAwait(false);
        if (!Accept(response, out var newestFirst)) return;
        lock (_gate)
        {
            _rows.AddRange(newestFirst.Reverse().Select(LogRow.Line));
            if (newestFirst.Length > 0)
            {
                LastId = newestFirst[0].Id;
                OldestId = newestFirst[^1].Id;
            }
            HasOlder = newestFirst.Length == FirstPage && OldestId > 0;
            Loaded = true;
        }
    }

    private void AppendNewer(LogEntry[] oldestFirst)
    {
        lock (_gate)
        {
            var skipped = LastId >= 0 ? oldestFirst[0].Id - LastId - 1 : 0;
            if (skipped > 0)
                _rows.Add(LogRow.Note(skipped == 1
                    ? "1 line skipped: the node dropped it from its buffer before this page read it."
                    : $"{skipped} lines skipped: the node dropped them from its buffer before this page read them."));
            _rows.AddRange(oldestFirst.Select(LogRow.Line));
            LastId = oldestFirst[^1].Id;
            OldestId ??= oldestFirst[0].Id;

            if (_rows.Count > Capacity)
            {
                _rows.RemoveRange(0, _rows.Count - Capacity);
                OldestId = _rows.FirstOrDefault(r => r.Entry is not null)?.Entry!.Id ?? LastId + 1;
                HasOlder = true;
            }
        }
    }

    private void Restart(string note)
    {
        lock (_gate)
        {
            _rows.Clear();
            _rows.Add(LogRow.Note(note));
            LastId = -1;
            OldestId = null;
            HasOlder = false;
            Loaded = false;
            _emptyPolls = 0;
        }
    }

    private bool Accept(LogsResponse? response, out LogEntry[] entries)
    {
        entries = response?.Entries ?? [];
        if (response is null) return false;
        Unavailable = !response.Available;
        if (response.BufferCapacity is { } cap) BufferCapacity = cap;
        return response.Available;
    }
}

/// <summary>
/// The log tails of the nodes this browser tab has looked at, for as long as the tab is open (one per Blazor
/// circuit). The <see cref="MaxNodes"/> most recently opened are kept; an older one is dropped and read anew.
/// </summary>
public sealed class LogTailCache
{
    /// <summary>Nodes kept at most.</summary>
    public const int MaxNodes = 5;

    private readonly LinkedList<LogTail> _recent = new();
    private readonly object _gate = new();

    /// <summary>The tail of <paramref name="nodeId"/>, made the most recent; a new one when it was not kept.</summary>
    public LogTail Get(string nodeId)
    {
        lock (_gate)
        {
            var node = _recent.First;
            while (node is not null && node.Value.NodeId != nodeId) node = node.Next;
            if (node is not null) _recent.Remove(node);
            else node = new LinkedListNode<LogTail>(new LogTail(nodeId));
            _recent.AddFirst(node);
            while (_recent.Count > MaxNodes) _recent.RemoveLast();
            return node.Value;
        }
    }

    /// <summary>The nodes kept, most recent first.</summary>
    public IReadOnlyList<string> Nodes
    {
        get { lock (_gate) return _recent.Select(t => t.NodeId).ToArray(); }
    }
}

/// <summary>The log page's filter, applied to the rows the page holds: a level and a text; markers always pass.</summary>
public static class LogFilter
{
    /// <summary>
    /// The rows of <paramref name="level"/> (any case; empty for all) whose message, source or exception contains
    /// <paramref name="text"/> (any case; empty for all), and every marker.
    /// </summary>
    public static List<LogRow> Apply(IReadOnlyList<LogRow> rows, string? level, string? text)
    {
        var byLevel = !string.IsNullOrEmpty(level);
        var byText = !string.IsNullOrEmpty(text);
        if (!byLevel && !byText) return rows as List<LogRow> ?? [.. rows];
        return rows.Where(r => r.Entry is not { } e
                || ((!byLevel || string.Equals(e.Level, level, StringComparison.OrdinalIgnoreCase))
                    && (!byText
                        || e.Message.Contains(text!, StringComparison.OrdinalIgnoreCase)
                        || (e.Source?.Contains(text!, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (e.Exception?.Contains(text!, StringComparison.OrdinalIgnoreCase) ?? false))))
            .ToList();
    }
}
