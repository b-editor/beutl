using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beutl.Agents;
using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// The agent runtime as the thread methods read it.
internal interface IRemoteThreadSource
{
    Task<IReadOnlyList<AgentTimelineEvent>> LoadTimelineAsync(
        string projectFile,
        Guid threadId,
        CancellationToken cancellationToken
    );

    Task<AgentThreadObservation> ObserveThreadAsync(
        string projectFile,
        Guid threadId,
        Action<AgentTimelineEvent> observer,
        Action<AgentThreadRewound>? onRewound,
        CancellationToken cancellationToken
    );
}

// The thread methods (#5527): a project's threads, their stored events a page of turns at a time, and live events of
// the threads a phone subscribed to, whoever started their turns.
internal sealed class RemoteThreadStreams
{
    // One event, with its large parts cut, fits in this; a page of them in MaxPageBytes, under the message cap.
    internal const int MaxEntryBytes = 16 * 1024;
    internal const int MaxPageBytes = 96 * 1024;

    // Text deltas are joined up to this length, so a joined one still fits in an entry even when every UTF-16 unit is
    // written as a six-byte \uXXXX escape (Japanese text is), with room left for the rest of the event.
    private const int MaxJoinedTextLength = (MaxEntryBytes - 1024) / 6;

    // A tool call's input and outputs on request.
    private const int MaxToolOutputBytes = 112 * 1024;

    private static readonly ILogger s_logger = Log.CreateLogger<RemoteThreadStreams>();
    private readonly IRemoteThreadSource _threads;
    private readonly RemoteProjectCatalog _catalog;
    private readonly IRemoteProjectSources _sources;
    private readonly TimeSpan _batchDelay;
    private readonly object _gate = new();
    private readonly Dictionary<RemoteSession, Dictionary<Guid, Subscription>> _subscriptions = [];

    // The number of the latest subscribe or unsubscribe of a thread, so a subscription still reading the thread is dropped
    // once a later request for that thread has been answered. Numbers come from one counter per session, kept while the
    // session lives, so none is given twice.
    private readonly Dictionary<(RemoteSession Session, Guid ThreadId), long> _generations = [];
    private readonly Dictionary<RemoteSession, long> _counters = [];

    public RemoteThreadStreams(
        IRemoteThreadSource threads,
        IRemoteProjectSources sources,
        RemoteProjectCatalog catalog,
        TimeSpan? batchDelay = null
    )
    {
        _threads = threads;
        _sources = sources;
        _catalog = catalog;
        _batchDelay = batchDelay ?? TimeSpan.FromMilliseconds(100);
    }

    public async Task<RemoteThreadList> ListAsync(
        RemoteSession session,
        RemoteThreadListParams parameters,
        CancellationToken cancellationToken
    )
    {
        string file = await _catalog.GetFileAsync(parameters.ProjectId, cancellationToken).ConfigureAwait(false);
        // A client that only negotiated threads treats the result as the complete list.
        bool paging = session.Supports(RemoteThreadMethods.PagingCapability);
        return await _catalog
            .ListThreadsAsync(
                file,
                cancellationToken,
                paging ? Math.Clamp(parameters.Limit ?? 500, 1, 500) : int.MaxValue,
                boundBytes: paging,
                after: paging ? parameters.After : null
            )
            .ConfigureAwait(false);
    }

    public async Task<RemoteThreadHistory> HistoryAsync(
        RemoteSession session,
        RemoteThreadHistoryParams parameters,
        CancellationToken cancellationToken
    )
    {
        var (file, thread) = await _catalog
            .FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<AgentTimelineEvent> events = await _threads
            .LoadTimelineAsync(file, thread.Id, cancellationToken)
            .ConfigureAwait(false);
        // Compaction can move the boundary even when its old index is still in range. Appending events
        // leaves it intact. Older clients send only the index.
        int before = Math.Clamp(parameters.Before ?? events.Count, 0, events.Count);
        bool paging = session.Supports(RemoteThreadMethods.PagingCapability);
        bool restart =
            paging && parameters.Anchor is { } anchor && (before == events.Count || Anchor(events[before]) != anchor);
        if (restart)
            before = events.Count;
        int maxTurns = Math.Clamp(parameters.MaxTurns ?? 10, 1, 50);
        var (entries, start) = Page(events, before, maxTurns);
        return new RemoteThreadHistory(
            entries,
            start,
            start > 0,
            paging && start > 0 ? Anchor(events[start]) : null,
            restart
        );
    }

    private static string Anchor(AgentTimelineEvent entry) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entry, AgentTimelineJson.Options)));

    public async Task<RemoteThreadSubscribed> SubscribeAsync(
        RemoteSession session,
        RemoteThreadParams parameters,
        CancellationToken cancellationToken
    )
    {
        // Counted before anything is read, so an unsubscribe sent after this request wins however long the read takes.
        Guid requested = RemoteProjectCatalog.ParseThreadId(parameters.ThreadId);
        long generation = NextGeneration(session, requested);
        string file;
        Guid threadId;
        try
        {
            var found = await _catalog
                .FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken)
                .ConfigureAwait(false);
            (file, threadId) = (found.File, found.Thread.Id);
        }
        catch
        {
            ForgetGeneration(session, requested, generation);
            throw;
        }
        var subscription = new Subscription(session, threadId, _batchDelay);
        AgentThreadObservation observation;
        try
        {
            observation = await _threads
                .ObserveThreadAsync(file, threadId, subscription.OnEvent, subscription.OnRewound, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            subscription.Dispose();
            ForgetGeneration(session, threadId, generation);
            throw;
        }
        subscription.Observation = observation;

        IReadOnlyList<AgentTimelineEvent> stored = observation.Stored;
        var groups = TurnGroups(stored);
        (int Start, int End) latest = groups.Count > 0 ? groups[^1] : (0, 0);
        // The whole turn, in as many messages as the cap needs.
        var entries = stored.Skip(latest.Start).Take(latest.End - latest.Start).Select(Entry).ToList();
        string? turnId = stored
            .Skip(latest.Start)
            .Take(latest.End - latest.Start)
            .Select(entry => entry.TurnId)
            .OfType<Guid>()
            .Select(id => id.ToString("D"))
            .FirstOrDefault();
        bool running = _sources.GetActiveThreads().Any(thread => thread.ThreadId == threadId);

        // A cancelled request leaves the subscription it would replace as it was.
        if (cancellationToken.IsCancellationRequested)
        {
            subscription.Dispose();
            ForgetGeneration(session, threadId, generation);
            cancellationToken.ThrowIfCancellationRequested();
        }
        bool? kept = Keep(session, threadId, subscription, generation);
        if (kept != true)
        {
            subscription.Dispose();
            if (kept is null)
                throw new RemoteSessionClosedException("The session ended.");
            // Unsubscribed, or subscribed again, while the thread was read: the later request wins.
            return new RemoteThreadSubscribed(running, turnId);
        }
        // The stored part goes first, then whatever arrived while it was read, in order.
        subscription.Start(entries, turnId);
        return new RemoteThreadSubscribed(running, turnId);
    }

    public Task<object?> UnsubscribeAsync(RemoteSession session, RemoteThreadParams parameters)
    {
        Guid threadId = RemoteProjectCatalog.ParseThreadId(parameters.ThreadId);
        Subscription? subscription = null;
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(session, out var held))
                held.Remove(threadId, out subscription);
            // Only a thread this session subscribed to has a count; an unsubscribe alone adds nothing to keep.
            if (_generations.ContainsKey((session, threadId)))
                _generations[(session, threadId)] = NextNumber(session);
        }
        subscription?.Dispose();
        return Task.FromResult<object?>(null);
    }

    public async Task<RemoteToolOutput> ToolOutputAsync(
        RemoteToolOutputParams parameters,
        CancellationToken cancellationToken
    )
    {
        var (file, thread) = await _catalog
            .FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<AgentTimelineEvent> events = await _threads
            .LoadTimelineAsync(file, thread.Id, cancellationToken)
            .ConfigureAwait(false);
        var started = events
            .OfType<AgentToolCallStarted>()
            .LastOrDefault(entry => entry.ToolCallId == parameters.ToolCallId);
        var completed = events
            .OfType<AgentToolCallCompleted>()
            .LastOrDefault(entry => entry.ToolCallId == parameters.ToolCallId);
        if (started is null && completed is null)
            throw new RemoteRpcException(RemoteErrorCodes.ThreadNotFound, "The tool call is not in the thread.");

        var parts = (completed?.Outputs ?? [])
            .Select(output => new RemoteToolOutputPart(
                output.Type,
                output.Text,
                output.MimeType,
                output.Data,
                output.Uri
            ))
            .ToList();
        JsonElement? input = started?.Input;
        var whole = new RemoteToolOutput(parts, true, input);
        if (WireSize(whole) <= MaxToolOutputBytes)
            return whole;

        // Binary data goes first, then the input if it is the larger part; then the texts are cut until the message,
        // measured as it is written with its escapes, fits.
        parts = [.. parts.Select(part => part with { Data = null })];
        var withoutData = new RemoteToolOutput(parts, false, input);
        if (WireSize(withoutData) <= MaxToolOutputBytes)
            return withoutData;
        if (input is { } large && Size(large) > MaxToolOutputBytes / 2)
            input = null;
        int texts = Math.Max(1, parts.Count(part => part.Text is not null));
        for (int budget = MaxToolOutputBytes / texts; ; budget /= 2)
        {
            var cut = new RemoteToolOutput(
                [.. parts.Select(part => part with { Text = part.Text is { } text ? Cut(text, budget) : null })],
                false,
                input
            );
            if (WireSize(cut) <= MaxToolOutputBytes || budget < 64)
                return cut;
        }
    }

    private static int WireSize(RemoteToolOutput output) =>
        JsonSerializer.SerializeToUtf8Bytes(output, RemoteJson.Options).Length;

    // Stored events before `before`, newest turns first until maxTurns or the page is full, returned oldest first.
    // A turn too large for the page is cut at its start; the page then starts inside it.
    internal static (IReadOnlyList<RemoteTimelineEntry> Entries, int Start) Page(
        IReadOnlyList<AgentTimelineEvent> events,
        int before,
        int maxTurns
    )
    {
        var page = new List<RemoteTimelineEntry>();
        int size = 0;
        int start = before;
        int turns = 0;
        foreach (var (groupStart, groupEnd) in Enumerable.Reverse(TurnGroups(events)))
        {
            if (groupStart >= before)
                continue;
            if (turns == maxTurns)
                break;
            turns++;
            for (int index = Math.Min(groupEnd, before) - 1; index >= groupStart; index--)
            {
                RemoteTimelineEntry entry = Entry(events[index]);
                int entrySize = Size(entry);
                if (page.Count > 0 && size + entrySize > MaxPageBytes)
                    return (Reversed(page), start);
                page.Add(entry);
                size += entrySize;
                start = index;
            }
        }
        return (Reversed(page), start);

        static IReadOnlyList<RemoteTimelineEntry> Reversed(List<RemoteTimelineEntry> page)
        {
            page.Reverse();
            return page;
        }
    }

    // The ranges of a thread's turns: an event with a turn ID starts a new range when the ID changes. Events without one
    // stay with the turn before them, as does the end of a command that an earlier turn left in the background.
    internal static List<(int Start, int End)> TurnGroups(IReadOnlyList<AgentTimelineEvent> events)
    {
        var groups = new List<(int, int)>();
        var earlier = new HashSet<Guid>();
        int start = 0;
        Guid? current = null;
        for (int index = 0; index < events.Count; index++)
        {
            if (events[index].TurnId is { } turn && !earlier.Contains(turn))
            {
                if (current is { } previous && turn != previous)
                {
                    groups.Add((start, index));
                    earlier.Add(previous);
                    start = index;
                }
                current = turn;
            }
        }
        if (events.Count > start)
            groups.Add((start, events.Count));
        return groups;
    }

    // The event in its stored form, with large parts cut so it fits in MaxEntryBytes.
    internal static RemoteTimelineEntry Entry(AgentTimelineEvent entry)
    {
        JsonElement element = Serialize(entry);
        if (Size(element) <= MaxEntryBytes)
            return new RemoteTimelineEntry(element);

        // Texts are cut shorter until the event fits as it is written, escapes included.
        for (int budget = MaxEntryBytes / 2; budget >= 256; budget /= 2)
        {
            int share = budget;
            AgentTimelineEvent cut = entry switch
            {
                AgentToolCallStarted started => started with { Input = null },
                AgentToolCallCompleted completed => completed with
                {
                    Outputs = completed
                        .Outputs?.Select(output =>
                            output with
                            {
                                Data = null,
                                Text = output.Text is { } text
                                    ? Cut(text, share / Math.Max(1, completed.Outputs.Count))
                                    : null,
                            }
                        )
                        .ToArray(),
                },
                AgentAssistantMessageCompleted message => message with { Text = Cut(message.Text, share) },
                AgentUserMessage message => message with { Text = Cut(message.Text, share), Notes = null },
                AgentTurnHistoryRecorded history => history with
                {
                    Scenes = history.Scenes?.Select(scene => scene with { Changes = null, Elements = null }).ToArray(),
                },
                AgentAssistantTextDelta delta => delta with { Text = Cut(delta.Text, share) },
                AgentReasoningDelta delta => delta with { Text = Cut(delta.Text, share) },
                _ => entry,
            };
            element = Serialize(cut);
            if (Size(element) <= MaxEntryBytes)
                return new RemoteTimelineEntry(element, IsCut: true);
        }
        // A tool call still completes on the phone, its outputs left to threads/toolOutput.
        if (entry is AgentToolCallCompleted { Outputs: not null } whole)
        {
            element = Serialize(whole with { Outputs = null });
            if (Size(element) <= MaxEntryBytes)
                return new RemoteTimelineEntry(element, IsCut: true);
        }
        element = Serialize(
            new AgentErrorNotice(
                entry.ThreadId,
                entry.TurnId,
                entry.Timestamp,
                "This event is too large to show on the phone."
            )
        );
        return new RemoteTimelineEntry(element, IsCut: true);
    }

    private static JsonElement Serialize(AgentTimelineEvent entry) =>
        JsonSerializer.SerializeToElement(entry, AgentTimelineJson.Options);

    private static int Size(JsonElement element) => RemoteJson.Utf8Length(element);

    // The entry's share of a message: the event and the members around it.
    private static int Size(RemoteTimelineEntry entry) => Size(entry.Event) + 32;

    // The start of a text, at most `bytes` long in UTF-8, ending in an ellipsis.
    internal static string Cut(string text, int bytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= bytes)
            return text;
        int length = Math.Min(text.Length, Math.Max(0, bytes / 3));
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
            length--;
        return text[..length] + "…";
    }

    // The session's state is dropped when it ends, from its first subscribe on, whether or not that subscribe finishes.
    private long NextGeneration(RemoteSession session, Guid threadId)
    {
        bool first;
        long next;
        lock (_gate)
        {
            first = _subscriptions.TryAdd(session, []);
            next = NextNumber(session);
            _generations[(session, threadId)] = next;
        }
        if (first)
        {
            session.Closed += (_, _) => DisposeAll(session);
            // It may have ended before the handler was added.
            if (session.IsClosed)
                DisposeAll(session);
        }
        return next;
    }

    // Under _gate.
    private long NextNumber(RemoteSession session) => _counters[session] = _counters.GetValueOrDefault(session) + 1;

    // A failed subscribe's count goes, unless a later request or a kept subscription of the thread still needs it.
    private void ForgetGeneration(RemoteSession session, Guid threadId, long generation)
    {
        lock (_gate)
        {
            if (
                _generations.GetValueOrDefault((session, threadId)) == generation
                && !(_subscriptions.TryGetValue(session, out var held) && held.ContainsKey(threadId))
            )
            {
                _generations.Remove((session, threadId));
            }
        }
    }

    internal int HeldThreads
    {
        get
        {
            lock (_gate)
                return _generations.Count;
        }
    }

    // The sessions anything is kept for.
    internal int HeldSessions
    {
        get
        {
            lock (_gate)
                return _subscriptions
                    .Keys.Concat(_counters.Keys)
                    .Concat(_generations.Keys.Select(key => key.Session))
                    .Distinct()
                    .Count();
        }
    }

    // Keeps one subscription per thread and session; a new one replaces the one before. Null once the session ended, false
    // when a later subscribe or unsubscribe of the thread came first.
    private bool? Keep(RemoteSession session, Guid threadId, Subscription subscription, long generation)
    {
        Subscription? replaced;
        lock (_gate)
        {
            // Its state is gone once it ended.
            if (session.IsClosed || !_subscriptions.TryGetValue(session, out var held))
                return null;
            if (_generations.GetValueOrDefault((session, threadId)) != generation)
                return false;
            held.Remove(threadId, out replaced);
            held[threadId] = subscription;
        }
        replaced?.Dispose();
        return true;
    }

    private void DisposeAll(RemoteSession session)
    {
        Dictionary<Guid, Subscription>? held;
        lock (_gate)
        {
            _subscriptions.Remove(session, out held);
            _counters.Remove(session);
            foreach (var key in _generations.Keys.Where(key => key.Session == session).ToList())
                _generations.Remove(key);
        }
        foreach (Subscription subscription in held?.Values ?? Enumerable.Empty<Subscription>())
            subscription.Dispose();
    }

    // Live events of one thread for one session: text deltas wait a moment to be joined, anything else goes at once,
    // and every event keeps its order.
    private sealed class Subscription(RemoteSession session, Guid threadId, TimeSpan batchDelay) : IDisposable
    {
        private readonly object _gate = new();
        private List<PendingItem> _pending = [];
        private bool _started;
        private bool _scheduled;
        private bool _disposed;

        private readonly record struct PendingItem(AgentTimelineEvent? Event, AgentThreadRewound? Rewound);

        private AgentThreadObservation? _observation;

        // Disposed with the subscription, at once if that has happened already.
        public AgentThreadObservation? Observation
        {
            set
            {
                bool disposed;
                lock (_gate)
                {
                    _observation = value;
                    disposed = _disposed;
                }
                if (disposed)
                    value?.Dispose();
            }
        }

        public void OnEvent(AgentTimelineEvent entry)
        {
            bool now;
            lock (_gate)
            {
                if (_disposed)
                    return;
                if (_pending.Count > 0 && _pending[^1].Event is { } last && Join(last, entry) is { } joined)
                    _pending[^1] = new PendingItem(joined, null);
                else
                    _pending.Add(new PendingItem(entry, null));

                bool delta = entry is AgentAssistantTextDelta or AgentReasoningDelta;
                now = _started && !delta;
                if (_started && delta && !_scheduled)
                {
                    _scheduled = true;
                    _ = FlushLaterAsync();
                }
            }
            if (now)
                Flush();
        }

        public void OnRewound(AgentThreadRewound rewound)
        {
            bool now;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _pending.Add(new PendingItem(null, rewound));
                now = _started;
            }
            if (now)
                Flush();
        }

        // Sends the stored part, then what arrived while it was read. The first message replaces the phone's copy of
        // the turn; the rest of the turn follows in order.
        public void Start(IReadOnlyList<RemoteTimelineEntry> stored, string? turnId)
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                bool first = true;
                foreach (var chunk in Chunks(stored))
                {
                    Send(
                        new RemoteThreadEvents(
                            threadId.ToString("D"),
                            chunk,
                            Replace: first,
                            TurnId: first ? turnId : null
                        )
                    );
                    first = false;
                }
                if (first)
                    Send(new RemoteThreadEvents(threadId.ToString("D"), [], Replace: true, TurnId: turnId));
                _started = true;
            }
            Flush();
        }

        private static IEnumerable<List<RemoteTimelineEntry>> Chunks(IEnumerable<RemoteTimelineEntry> entries)
        {
            var chunk = new List<RemoteTimelineEntry>();
            int size = 0;
            foreach (RemoteTimelineEntry item in entries)
            {
                int itemSize = Size(item);
                if (chunk.Count > 0 && size + itemSize > MaxPageBytes)
                {
                    yield return chunk;
                    chunk = [];
                    size = 0;
                }
                chunk.Add(item);
                size += itemSize;
            }
            if (chunk.Count > 0)
                yield return chunk;
        }

        private async Task FlushLaterAsync()
        {
            try
            {
                await Task.Delay(batchDelay).ConfigureAwait(false);
                Flush();
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Could not send agent thread events to a phone.");
            }
        }

        private void Flush()
        {
            lock (_gate)
            {
                _scheduled = false;
                if (_disposed || !_started || _pending.Count == 0)
                    return;
                List<PendingItem> items = _pending;
                _pending = [];

                var batch = new List<AgentTimelineEvent>();
                foreach (PendingItem item in items)
                {
                    if (item.Event is { } entry)
                    {
                        batch.Add(entry);
                        continue;
                    }
                    if (item.Rewound is not { } rewound)
                        continue;
                    FlushBatch(batch);
                    if (session.Supports(RemoteThreadMethods.RewindCapability))
                    {
                        session.NotifyAs(
                            RemoteThreadMethods.Rewound,
                            new RemoteThreadRewound(
                                threadId.ToString("D"),
                                rewound.RewoundTurnId.ToString("D"),
                                rewound.ThroughTurnId?.ToString("D")
                            )
                        );
                    }
                }
                FlushBatch(batch);
            }
        }

        // As many messages as the cap needs, in order.
        private void FlushBatch(List<AgentTimelineEvent> batch)
        {
            if (batch.Count == 0)
                return;
            foreach (var chunk in Chunks(batch.Select(Entry)))
                Send(new RemoteThreadEvents(threadId.ToString("D"), chunk));
            batch.Clear();
        }

        private void Send(RemoteThreadEvents events) => session.NotifyAs(RemoteThreadMethods.Event, events);

        // Consecutive deltas of one message join while short.
        private static AgentTimelineEvent? Join(AgentTimelineEvent last, AgentTimelineEvent next) =>
            (last, next) switch
            {
                (AgentAssistantTextDelta a, AgentAssistantTextDelta b)
                    when a.TurnId == b.TurnId
                        && a.MessageId == b.MessageId
                        && a.ParentToolCallId == b.ParentToolCallId
                        && a.Text.Length + b.Text.Length <= MaxJoinedTextLength => a with
                {
                    Text = a.Text + b.Text,
                },
                (AgentReasoningDelta a, AgentReasoningDelta b)
                    when a.TurnId == b.TurnId
                        && a.ParentToolCallId == b.ParentToolCallId
                        && a.Text.Length + b.Text.Length <= MaxJoinedTextLength => a with
                {
                    Text = a.Text + b.Text,
                },
                _ => null,
            };

        public void Dispose()
        {
            AgentThreadObservation? observation;
            lock (_gate)
            {
                _disposed = true;
                _pending.Clear();
                observation = _observation;
            }
            observation?.Dispose();
        }
    }
}
