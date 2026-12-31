using System.Text.Json;
using Beutl.Agents;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.RuntimeComponents;
using Beutl.Services.ComputerExports;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.OtherComputers;

// Why another computer has not done what the user asked of its agents, in the words of the user.
internal sealed class OtherProjectException(string message, Exception innerException) : Exception(message, innerException);

// The agents of a project on another computer, for the Agent tab, which uses them like those of this one. They run over there, whoever
// has asked them: what happens in a thread is told by that computer, and goes to whoever goes along with the turn (RunTurnAsync).
internal sealed class OtherProjectAgentRuntime : IAgentRuntime, IDisposable
{
    // Of one answer. The other computer sends fewer when they are large.
    private const int TurnsAtOnce = 50;
    // Of a conversation that is read when it is opened. Only the computer that has it shows what is before.
    private const int MaxTurns = 200;
    // How long a turn may go on after it was stopped.
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = Log.CreateLogger<OtherProjectAgentRuntime>();
    private readonly OtherProjectSession _session;
    private readonly string _projectPath;
    private readonly CancellationTokenSource _leaving = new();
    // Guards everything below.
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Conversation> _conversations = [];
    private readonly Dictionary<Guid, AgentThreadMetadata> _threads = [];
    private readonly Dictionary<Guid, bool> _active = [];
    private RemoteAgentProviders? _providers;
    private Task _loadingProviders = Task.CompletedTask;

    // projectPath is what the project is called here.
    public OtherProjectAgentRuntime(OtherProjectSession session, string projectPath)
    {
        _session = session;
        _projectPath = projectPath;
        _session.Told += Hear;
    }

    // A thread that is shown.
    private sealed class Conversation
    {
        // What has been told while the thread is being read, in order. Null after that.
        public List<UnreadItem>? Unread { get; set; } = [];

        // A turn that somebody has started over there, until somebody here goes along with it, and what has happened in it.
        public Guid? Waiting { get; set; }

        public List<AgentTimelineEvent> Missed { get; } = [];

        public Turn? Turn { get; set; }

        public AgentBackgroundWorkChanged? Background { get; set; }

        public string? Predicted { get; set; }
    }

    // An event told while a thread is read, or the rewind that came in order with them.
    private readonly record struct UnreadItem(AgentTimelineEvent? Event, AgentThreadRewound? Rewound);

    public event Action<string, AgentTimelineEvent>? BackgroundEventReceived;

    public event Action<string, AgentThreadMetadata>? ThreadNamed;

    public event Action<string, Guid, Guid>? TurnStartedElsewhere;

    public event Action<string>? UsageLimitsChanged { add { } remove { } }

    // The other computer has taken a thread back to an earlier turn, so it has to be read again.
    public event Action<Guid>? Rewound;

    // The other computer installs it by itself.
    public RuntimeComponentStatus NodeStatus { get; } = RuntimeComponentStatus.Idle;

    private string ProjectId => _session.Project.Id;

    private Task<TResult> RequestAsync<TParams, TResult>(string capability, string method, TParams parameters, CancellationToken cancellationToken)
        => AskAsync(() => _session.RequestAsync<TParams, TResult>(capability, method, parameters, cancellationToken));

    private Task TellAsync<TParams>(string capability, string method, TParams parameters, CancellationToken cancellationToken)
        => AskAsync(async () =>
        {
            await _session.TellAsync(capability, method, parameters, cancellationToken).ConfigureAwait(false);
            return true;
        });

    private async Task<T> AskAsync<T>(Func<Task<T>> ask)
    {
        try
        {
            return await ask().ConfigureAwait(false);
        }
        catch (RemoteComputerException ex)
        {
            throw new OtherProjectException(ComputerExportText.Describe(ex, _session.ComputerName), ex);
        }
        catch (RemoteRpcException ex)
        {
            // The other computer says the rest itself.
            throw new OtherProjectException(ex.Code == RemoteErrorCodes.ThreadBusy ? AgentStrings.ThreadBusy : ex.Message, ex);
        }
    }

    // ---- the agents

    public IReadOnlyList<AgentProviderDescriptor> GetProviders()
    {
        lock (_gate) return [.. _providers?.Providers.Select(Describe) ?? []];
    }

    public string? DefaultProviderId { get { lock (_gate) return _providers?.DefaultProviderId; } }

    public AgentPermissionMode DefaultPermissionMode
    {
        get { lock (_gate) return _providers is { } providers ? RemoteThreadActions.ToAgent(providers.DefaultPermissionMode) : AgentPermissionMode.Auto; }
    }

    public async Task LoadProvidersAsync(CancellationToken cancellationToken)
    {
        RemoteAgentProviders providers = await RequestAsync<object?, RemoteAgentProviders>(
            RemoteThreadWriteMethods.Capability, RemoteThreadWriteMethods.Providers, null, cancellationToken).ConfigureAwait(false);
        lock (_gate) _providers = providers;
    }

    // Whoever checks an agent again wants to hear what the other computer finds now.
    public void RefreshSearchPath()
    {
        Task loading = LoadProvidersAsync(_leaving.Token);
        lock (_gate) _loadingProviders = loading;
    }

    private static AgentProviderDescriptor Describe(RemoteAgentProvider provider)
    {
        AgentProviderBrand brand = Enum.TryParse(provider.Brand, out AgentProviderBrand known) && Enum.IsDefined(known) ? known : AgentProviderBrand.Acp;
        AgentProviderKind kind = brand switch
        {
            AgentProviderBrand.ClaudeCode => AgentProviderKind.ClaudeCode,
            AgentProviderBrand.Codex => AgentProviderKind.Codex,
            _ => AgentProviderKind.Acp,
        };
        return new AgentProviderDescriptor(provider.Id, kind, provider.Name, provider.Id, Brand: brand);
    }

    private RemoteAgentProvider? FindProvider(string id)
    {
        lock (_gate) return _providers?.Providers.FirstOrDefault(provider => provider.Id == id);
    }

    public async Task<AgentProviderProbeResult> ProbeProviderAsync(AgentProviderDescriptor provider, CancellationToken cancellationToken = default)
    {
        Task loading;
        lock (_gate) loading = _loadingProviders;
        await loading.WaitAsync(cancellationToken).ConfigureAwait(false);
        RemoteAgentProvider? known = FindProvider(provider.Id);
        return new AgentProviderProbeResult(
            provider, known?.IsAvailable == true ? provider.Command : null, null, known?.IsAvailable == true ? null : AgentStrings.ProviderUnavailable, known?.Version);
    }

    public Task<IReadOnlyList<AgentModelDescriptor>> GetKnownModelsAsync(AgentProviderDescriptor provider, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<AgentModelDescriptor>>(
        [
            .. FindProvider(provider.Id)?.Models.Select(model => new AgentModelDescriptor(
                model.Id, model.Name, model.ShortName ?? model.Name, provider.Id, model.ReasoningEfforts, model.DefaultReasoningEffort,
                IsProviderDefault: model.IsDefault)) ?? [],
        ]);

    public async Task<IReadOnlyList<AgentModelDescriptor>?> ListModelsAsync(
        string projectPath, AgentProviderDescriptor provider, Guid? threadId = null, CancellationToken cancellationToken = default)
        => await GetKnownModelsAsync(provider, cancellationToken).ConfigureAwait(false);

    // ---- the threads

    public async Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        var threads = new List<RemoteThreadSummary>();
        string? after = null;
        do
        {
            RemoteThreadList page = await RequestAsync<RemoteThreadListParams, RemoteThreadList>(
                RemoteThreadMethods.Capability, RemoteThreadMethods.List, new RemoteThreadListParams(ProjectId, After: after), cancellationToken).ConfigureAwait(false);
            threads.AddRange(page.Threads);
            after = page.Next;
        }
        while (after is not null);

        lock (_gate)
        {
            _active.Clear();
            foreach (RemoteThreadSummary thread in threads)
            {
                if (thread.State != RemoteAgentState.Idle && Guid.TryParse(thread.Id, out Guid id)) _active[id] = thread.State == RemoteAgentState.NeedsApproval;
            }

            return [.. threads.Select(Keep).OfType<AgentThreadMetadata>()];
        }
    }

    // Under _gate. Null for one whose ID is none.
    private AgentThreadMetadata? Keep(RemoteThreadSummary summary)
    {
        if (!Guid.TryParse(summary.Id, out Guid id)) return null;

        return _threads[id] = new AgentThreadMetadata(
            id, summary.Provider, summary.Title, summary.UpdatedAt, summary.UpdatedAt,
            summary.PermissionMode is { } mode ? RemoteThreadActions.ToAgent(mode) : AgentPermissionMode.Auto, summary.Model, ReasoningEffort: summary.ReasoningEffort,
            IsPinned: summary.IsPinned, IsArchived: summary.IsArchived, LastReadAt: GetLastRead(id, summary), LastActivityAt: summary.LastActivityAt);
    }

    // Under _gate. It has been read when it was read on either computer.
    private DateTimeOffset? GetLastRead(Guid id, RemoteThreadSummary summary)
        => !summary.IsUnread ? summary.LastActivityAt
            : _threads.GetValueOrDefault(id)?.LastReadAt is { } at && at >= summary.LastActivityAt ? at : null;

    private AgentThreadMetadata Find(Guid threadId)
    {
        lock (_gate) return _threads[threadId];
    }

    public async Task<IReadOnlyList<AgentThreadSearchHit>> SearchThreadsAsync(
        string projectPath, string query, bool includeArchived, CancellationToken cancellationToken = default)
        =>
        [
            .. (await ListThreadsAsync(projectPath, cancellationToken).ConfigureAwait(false))
                .Where(thread => (includeArchived || !thread.IsArchived) && thread.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                .Select(thread => new AgentThreadSearchHit(thread, "")),
        ];

    public async Task<AgentThreadMetadata> CreateThreadAsync(
        string projectPath, AgentProviderDescriptor provider, string title, AgentPermissionMode mode = AgentPermissionMode.Auto, string? model = null,
        CancellationToken cancellationToken = default, string? reasoningEffort = null, bool hasPlaceholderTitle = false, bool hasAutomaticTitle = false)
    {
        RemoteThreadCreated created = await RequestAsync<RemoteThreadCreateParams, RemoteThreadCreated>(
            RemoteThreadWriteMethods.Capability, RemoteThreadWriteMethods.Create,
            new RemoteThreadCreateParams(ProjectId, provider.Id, model, reasoningEffort, RemoteThreadActions.ToRemote(mode)), cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var thread = new AgentThreadMetadata(
            Guid.Parse(created.ThreadId), provider.Id, title, now, now, mode, model, ReasoningEffort: reasoningEffort,
            HasPlaceholderTitle: hasPlaceholderTitle, HasAutomaticTitle: hasAutomaticTitle);
        lock (_gate) _threads[thread.Id] = thread;
        return thread;
    }

    // The first message names a new thread, which the other computer does by itself.
    public Task<AgentThreadMetadata> RenameThreadAsync(
        string projectPath, Guid threadId, string title, CancellationToken cancellationToken = default, bool isAutomatic = false)
        => isAutomatic
            ? Task.FromResult(Change(Find(threadId) with { Title = title, HasPlaceholderTitle = false, HasAutomaticTitle = true }))
            : EditAsync(threadId, edit => edit with { Title = title }, cancellationToken);

    public Task<AgentThreadMetadata> SetPinnedAsync(string projectPath, Guid threadId, bool pinned, CancellationToken cancellationToken = default)
        => EditAsync(threadId, edit => edit with { IsPinned = pinned }, cancellationToken);

    public Task<AgentThreadMetadata> SetArchivedAsync(string projectPath, Guid threadId, bool archived, CancellationToken cancellationToken = default)
        => EditAsync(threadId, edit => edit with { IsArchived = archived }, cancellationToken);

    public Task<AgentThreadMetadata> SetPermissionModeAsync(
        string projectPath, Guid threadId, AgentPermissionMode mode, CancellationToken cancellationToken = default)
        => EditAsync(threadId, edit => edit with { PermissionMode = RemoteThreadActions.ToRemote(mode) }, cancellationToken);

    // The other computer tells of the change as something that has happened in the thread.
    public async Task<(AgentThreadMetadata Thread, AgentThreadModelChanged? Change)> SetModelAsync(
        string projectPath, Guid threadId, string? model, string? effort, CancellationToken cancellationToken = default)
        => (await EditAsync(threadId, edit => edit with { Model = new RemoteThreadModel(Find(threadId).ProviderId, model, effort) }, cancellationToken).ConfigureAwait(false), null);

    public async Task<(AgentThreadMetadata Thread, AgentTimelineEvent? Change)> SetProviderAsync(
        string projectPath, Guid threadId, string providerId, string? model, string? effort, CancellationToken cancellationToken = default)
        => (await EditAsync(threadId, edit => edit with { Model = new RemoteThreadModel(providerId, model, effort) }, cancellationToken).ConfigureAwait(false), null);

    private async Task<AgentThreadMetadata> EditAsync(Guid threadId, Func<RemoteThreadEditParams, RemoteThreadEditParams> edit, CancellationToken cancellationToken)
    {
        RemoteThreadSummary edited = await RequestAsync<RemoteThreadEditParams, RemoteThreadSummary>(
            RemoteThreadWriteMethods.EditCapability, RemoteThreadWriteMethods.Edit, edit(new RemoteThreadEditParams(ProjectId, threadId.ToString("D"))), cancellationToken)
            .ConfigureAwait(false);
        lock (_gate) return Keep(edited) ?? throw new InvalidDataException("The other computer names no thread.");
    }

    private AgentThreadMetadata Change(AgentThreadMetadata thread)
    {
        lock (_gate) _threads[thread.Id] = thread;
        ThreadNamed?.Invoke(_projectPath, thread);
        return thread;
    }

    // What is read here stays unread for the user of the other computer.
    public Task<AgentThreadMetadata> MarkReadAsync(
        string projectPath, Guid threadId, CancellationToken cancellationToken = default, DateTimeOffset? observedThrough = null)
    {
        lock (_gate) return Task.FromResult(_threads[threadId] = Find(threadId) with { LastReadAt = observedThrough ?? DateTimeOffset.UtcNow });
    }

    public async Task<bool> DeleteThreadAsync(string projectPath, Guid threadId, CancellationToken cancellationToken = default)
    {
        await TellAsync(RemoteThreadWriteMethods.EditCapability, RemoteThreadWriteMethods.Delete, Name(threadId), cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _conversations.Remove(threadId);
            return _threads.Remove(threadId);
        }
    }

    private RemoteThreadParams Name(Guid threadId) => new(ProjectId, threadId.ToString("D"));

    public Task RecordUiSurfaceStateAsync(string projectPath, AgentUiSurfaceStateChanged entry, CancellationToken cancellationToken = default)
        => TellAsync(
            RemoteThreadWriteMethods.SurfaceCapability, RemoteThreadWriteMethods.RespondSurface,
            new RemoteSurfaceResponseParams(
                ProjectId, entry.ThreadId.ToString("D"), entry.ToolCallId, entry.SurfaceId, entry.SurfaceTurnId?.ToString("D"), entry.SelectedOptionId,
                entry.FormValues, entry.FormSkipped), cancellationToken);

    // ---- what happens in them

    // The other computer tells of a thread from here on.
    public async Task<IReadOnlyList<AgentTimelineEvent>> LoadTimelineAsync(string projectPath, Guid threadId, CancellationToken cancellationToken = default)
    {
        var conversation = new Conversation();
        lock (_gate) _conversations[threadId] = conversation;
        RemoteThreadSubscribed subscribed = await RequestAsync<RemoteThreadParams, RemoteThreadSubscribed>(
            RemoteThreadMethods.Capability, RemoteThreadMethods.Subscribe, Name(threadId), cancellationToken).ConfigureAwait(false);
        List<AgentTimelineEvent> history = await ReadHistoryAsync(threadId, cancellationToken).ConfigureAwait(false);
        Guid? last = Guid.TryParse(subscribed.TurnId, out Guid parsed) ? parsed : null, running = subscribed.IsRunning ? last : null;
        lock (_gate)
        {
            // It begins with all of the last turn. What was read of the turns that it tells of may be older.
            List<UnreadItem> unread = conversation.Unread!;
            conversation.Unread = null;
            history.RemoveAll(entry => entry is AgentBackgroundWorkChanged or AgentNextMessagePredicted);
            var told = new List<AgentTimelineEvent>();
            foreach (UnreadItem item in unread)
            {
                if (item.Event is { } entry)
                {
                    ApplyState(conversation, entry);
                    if (entry is AgentBackgroundWorkChanged or AgentNextMessagePredicted)
                        continue;
                    told.Add(entry);
                    if (IsBeginning(entry)) running = entry.TurnId;
                    if (IsEnd(entry) && entry.TurnId == running) running = null;
                }
                else if (item.Rewound is { } rewound)
                {
                    // Drop the turns it took back from the history and from what was told so far, in its place in the order.
                    List<Guid> turnOrder = [.. history.Concat(told).Select(entry => entry.TurnId).OfType<Guid>().Distinct()];
                    HashSet<Guid> dropped = DroppedTurns(turnOrder, rewound);
                    history.RemoveAll(entry => entry.TurnId is { } turn && dropped.Contains(turn));
                    told.RemoveAll(entry => entry.TurnId is { } turn && dropped.Contains(turn));
                    if (running is { } turnId && dropped.Contains(turnId)) running = null;
                    ApplyRewind(conversation);
                }
            }

            HashSet<Guid?> begun = [last, .. told.Where(IsBeginning).Select(entry => entry.TurnId)];
            if (told.Count > 0) history.RemoveAll(entry => entry.TurnId is { } turn && begun.Contains(turn));
            history.AddRange(told.Where(entry => entry.TurnId is null || entry.TurnId != running));
            if (running is { } runningTurn)
            {
                conversation.Waiting = runningTurn;
                conversation.Missed.AddRange(told.Where(entry => entry.TurnId == runningTurn));
                TurnStartedElsewhere?.Invoke(_projectPath, threadId, runningTurn);
            }
        }

        return history;
    }

    private async Task<List<AgentTimelineEvent>> ReadHistoryAsync(Guid threadId, CancellationToken cancellationToken)
    {
        var history = new List<AgentTimelineEvent>();
        var turns = new HashSet<Guid?>();
        for (RemoteThreadHistory? page = null; page is null or { HasMore: true } && turns.Count < MaxTurns;)
        {
            page = await RequestAsync<RemoteThreadHistoryParams, RemoteThreadHistory>(
                RemoteThreadMethods.Capability, RemoteThreadMethods.History,
                new RemoteThreadHistoryParams(ProjectId, threadId.ToString("D"), page?.Start, TurnsAtOnce, page?.Anchor), cancellationToken).ConfigureAwait(false);
            // The thread was rewritten meanwhile.
            if (page.Restart) history.Clear();
            AgentTimelineEvent[] events = [.. page.Events.Select(Read).OfType<AgentTimelineEvent>()];
            history.InsertRange(0, events);
            turns.UnionWith(events.Select(entry => entry.TurnId));
        }

        return history;
    }

    // Null for what a newer Beutl tells and this one does not know.
    private AgentTimelineEvent? Read(RemoteTimelineEntry entry)
    {
        try
        {
            return entry.Event.Deserialize<AgentTimelineEvent>(AgentTimelineJson.Options) is { } read ? RemovePaths(read) : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            _logger.LogInformation(ex, "Another computer tells something of a thread that this Beutl does not know.");
            return null;
        }
    }

    // The files that it names are over there, and what has the same path here is something else. What nobody chooses to open is told
    // without the path, so that nothing is opened to show it.
    private static AgentTimelineEvent RemovePaths(AgentTimelineEvent entry) => entry switch
    {
        AgentUserMessage message => message with
        {
            Attachments = message.Attachments is null ? null : [.. message.Attachments.Select(attachment => attachment with { IsImage = false })],
            Notes = message.Notes is null ? null : [.. message.Notes.Select(note => note with { ImagePath = null })],
        },
        AgentToolCallCompleted { Outputs: { } outputs } tool => tool with
        {
            Outputs = [.. outputs.Select(output => output with { Text = output.Text ?? output.Uri, Uri = null })],
        },
        _ => entry,
    };

    private static bool IsBeginning(AgentTimelineEvent entry) => entry is AgentTurnStarted or AgentUserMessage;

    private static bool IsEnd(AgentTimelineEvent entry) => entry is AgentTurnCompleted or AgentTurnFailed or AgentTurnCancelled;

    // On the thread of the connection, in the order in which it was told.
    private void Hear(string method, JsonElement? parameters)
    {
        switch (method)
        {
            case RemoteThreadMethods.Event:
                if (RemoteJson.FromElement<RemoteThreadEvents>(parameters) is not { } news || !Guid.TryParse(news.ThreadId, out Guid threadId)) return;

                lock (_gate)
                {
                    if (!_conversations.TryGetValue(threadId, out Conversation? conversation)) return;

                    if (news.Replace) conversation.Unread?.Clear();
                    foreach (AgentTimelineEvent entry in news.Events.Select(Read).OfType<AgentTimelineEvent>()) Take(threadId, conversation, entry);
                }
                break;
            case RemoteThreadMethods.Rewound:
                if (RemoteJson.FromElement<RemoteThreadRewound>(parameters) is { } remote
                    && Guid.TryParse(remote.ThreadId, out Guid rewoundThread)
                    && Guid.TryParse(remote.RewoundTurnId, out Guid rewoundTurn))
                {
                    Guid? throughTurn = null;
                    if (!string.IsNullOrWhiteSpace(remote.ThroughTurnId))
                    {
                        if (!Guid.TryParse(remote.ThroughTurnId, out Guid through)) return;
                        throughTurn = through;
                    }
                    var rewound = new AgentThreadRewound(rewoundThread, rewoundTurn, throughTurn);
                    lock (_gate)
                    {
                        if (_conversations.TryGetValue(rewoundThread, out Conversation? conversation))
                        {
                            if (conversation.Unread is { } unread)
                                unread.Add(new UnreadItem(null, rewound));
                            else
                                ApplyRewind(conversation);
                        }
                    }
                    Rewound?.Invoke(rewoundThread);
                }
                break;
        }
    }

    // Under _gate. The turns that a rewind took back, given the turns in the order in which they were told.
    private static HashSet<Guid> DroppedTurns(IReadOnlyList<Guid> turnOrder, AgentThreadRewound rewound)
    {
        var dropped = new HashSet<Guid> { rewound.RewoundTurnId };
        if (rewound.ThroughTurnId is not { } through)
        {
            dropped.UnionWith(turnOrder);
            return dropped;
        }

        int throughIndex = IndexOf(turnOrder, through);
        if (throughIndex >= 0)
        {
            for (int index = throughIndex + 1; index < turnOrder.Count; index++) dropped.Add(turnOrder[index]);
            return dropped;
        }

        int rewoundIndex = IndexOf(turnOrder, rewound.RewoundTurnId);
        if (rewoundIndex >= 0)
        {
            for (int index = rewoundIndex; index < turnOrder.Count; index++) dropped.Add(turnOrder[index]);
        }
        return dropped;

        static int IndexOf(IReadOnlyList<Guid> turns, Guid turn)
        {
            for (int index = 0; index < turns.Count; index++)
            {
                if (turns[index] == turn) return index;
            }
            return -1;
        }
    }

    // Under _gate. A rewind ends the suggestion and the work of the turns it took back.
    private static void ApplyRewind(Conversation conversation)
    {
        conversation.Predicted = null;
        conversation.Background = null;
    }

    // Under _gate. Applies what an event says about the conversation beyond its timeline, and returns what is shown.
    private static AgentTimelineEvent ApplyState(Conversation conversation, AgentTimelineEvent entry)
    {
        switch (entry)
        {
            case AgentBackgroundWorkChanged background:
                conversation.Background = background with { WaitsForTurn = false, MayGoOn = false };
                return conversation.Background;
            case AgentNextMessagePredicted predicted:
                conversation.Predicted = predicted.Text;
                break;
            case AgentTurnStarted:
            case AgentThreadProviderChanged:
            case AgentContextCleared:
                conversation.Predicted = null;
                break;
        }
        return entry;
    }

    // Under _gate.
    private void Take(Guid threadId, Conversation conversation, AgentTimelineEvent entry)
    {
        if (conversation.Unread is { } unread)
        {
            unread.Add(new UnreadItem(entry, null));
            return;
        }

        // Whoever has started a turn over there is also told when it goes on by itself.
        entry = ApplyState(conversation, entry);

        // The next turn can begin before whoever goes along with this one has heard of its end.
        if (conversation.Turn is { IsOver: false } turn)
        {
            // Whatever else happens at the same time shows as well, and asks nobody here.
            if (entry.TurnId == turn.Id) turn.Take(entry);
            else BackgroundEventReceived?.Invoke(_projectPath, entry);
            return;
        }

        if (IsBeginning(entry) && entry.TurnId is { } begun && begun != conversation.Waiting)
        {
            ShowMissed(conversation);
            conversation.Waiting = begun;
            TurnStartedElsewhere?.Invoke(_projectPath, threadId, begun);
        }

        if (entry.TurnId is not null && entry.TurnId == conversation.Waiting) conversation.Missed.Add(entry);
        else BackgroundEventReceived?.Invoke(_projectPath, entry);
    }

    // What has happened in a turn that nobody here goes along with after all. Under _gate.
    private void ShowMissed(Conversation conversation)
    {
        foreach (AgentTimelineEvent missed in conversation.Missed) BackgroundEventReceived?.Invoke(_projectPath, missed);
        conversation.Missed.Clear();
        conversation.Waiting = null;
    }

    public AgentBackgroundWorkChanged? GetBackgroundWork(Guid threadId)
    {
        lock (_gate) return _conversations.GetValueOrDefault(threadId)?.Background is { HasWork: true } work ? work : null;
    }

    public string? GetPredictedMessage(Guid threadId)
    {
        lock (_gate) return _conversations.GetValueOrDefault(threadId)?.Predicted;
    }

    public IReadOnlyList<AgentThreadActivity> GetActiveThreads()
    {
        lock (_gate) return [.. _active.Select(active => new AgentThreadActivity(_projectPath, active.Key, Guid.Empty, active.Value))];
    }

    // ---- turns

    // Sends the message, or goes along with a turn that somebody else has started, until the turn is over.
    public async Task<AgentTurnSummary> RunTurnAsync(AgentTurnRequest request, AgentTurnCallbacks callbacks, CancellationToken cancellationToken)
    {
        var turn = new Turn(this, request, callbacks);
        Conversation conversation;
        lock (_gate)
        {
            conversation = _conversations[request.ThreadId];
            if (request.IsContinuation && conversation.Waiting != request.TurnId) return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);

            conversation.Turn = turn;
            if (conversation.Waiting == request.TurnId)
            {
                foreach (AgentTimelineEvent entry in conversation.Missed) turn.Take(entry);
                conversation.Missed.Clear();
                conversation.Waiting = null;
            }
            else
            {
                ShowMissed(conversation);
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!request.IsContinuation) _ = SendAsync(turn, request.Text);
            using CancellationTokenRegistration stopping = cancellationToken.Register(() => _ = StopAsync(turn));
            return await turn.Completion.Task.WaitAsync(_leaving.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) conversation.Turn = null;
            turn.Dispose();
        }
    }

    // The turn can begin over there before the answer is here, so whoever stops it stops the turn and not the message.
    private async Task SendAsync(Turn turn, string text)
    {
        try
        {
            await RequestAsync<RemoteThreadSendParams, RemoteThreadSent>(
                RemoteThreadWriteMethods.Capability, RemoteThreadWriteMethods.Send,
                new RemoteThreadSendParams(ProjectId, turn.ThreadId.ToString("D"), text, TurnId: turn.Id.ToString("D")), turn.LetGo).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!turn.LetGo.IsCancellationRequested) turn.Completion.TrySetException(ex);
        }
    }

    // Nobody here goes along with it any more when the project is left, and it goes on over there.
    private async Task StopAsync(Turn turn)
    {
        if (_leaving.IsCancellationRequested) return;

        // One that does not stop by then is let go of. What goes on in it still shows.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_leaving.Token);
        limit.CancelAfter(s_stopTimeout);
        try
        {
            await Task.WhenAny(turn.Started.Task, turn.Completion.Task).WaitAsync(limit.Token).ConfigureAwait(false);
            // The other computer stops whatever runs in the thread, which can be the next one by now.
            if (turn.IsOver) return;

            await CancelTurnAsync(turn.ThreadId, limit.Token).ConfigureAwait(false);
            await turn.Completion.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OtherProjectException or OperationCanceledException)
        {
            _logger.LogInformation(ex, "A turn on another computer could not be stopped.");
            turn.Completion.TrySetCanceled(CancellationToken.None);
        }
    }

    public Task CancelTurnAsync(Guid threadId, CancellationToken cancellationToken = default)
        => TellAsync(RemoteThreadWriteMethods.Capability, RemoteThreadWriteMethods.CancelTurn, Name(threadId), cancellationToken);

    public async Task<AgentBackgroundStopResult> StopBackgroundTaskAsync(
        Guid threadId, Guid turnId, string toolCallId, CancellationToken cancellationToken = default)
    {
        try
        {
            RemoteBackgroundStopResult result = await RequestAsync<RemoteThreadBackgroundStopParams, RemoteBackgroundStopResult>(
                RemoteThreadWriteMethods.BackgroundCapability, RemoteThreadWriteMethods.StopBackgroundTask,
                new RemoteThreadBackgroundStopParams(ProjectId, threadId.ToString("D"), turnId.ToString("D"), toolCallId),
                cancellationToken).ConfigureAwait(false);
            return result switch
            {
                RemoteBackgroundStopResult.Requested => AgentBackgroundStopResult.Requested,
                RemoteBackgroundStopResult.Unsupported => AgentBackgroundStopResult.Unsupported,
                _ => AgentBackgroundStopResult.Unavailable,
            };
        }
        catch (OtherProjectException ex) when (ex.InnerException is RemoteComputerException { Error: RemoteComputerError.Unsupported })
        {
            return AgentBackgroundStopResult.Unsupported;
        }
    }

    // A turn that somebody here goes along with. Under _gate, but for the answers of the user.
    private sealed class Turn(OtherProjectAgentRuntime owner, AgentTurnRequest request, AgentTurnCallbacks callbacks) : IDisposable
    {
        private readonly Dictionary<string, (CancellationTokenSource Settled, object Request)> _open = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _letGo = new();

        // Once nobody here goes along with it any more.
        public CancellationToken LetGo => _letGo.Token;

        public Guid Id => request.TurnId;

        public Guid ThreadId => request.ThreadId;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<AgentTurnSummary> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsOver => Completion.Task.IsCompleted;

        public void Take(AgentTimelineEvent entry)
        {
            Started.TrySetResult();
            callbacks.Timeline(entry);
            switch (entry)
            {
                case AgentPermissionRequested { Request: { } permission }:
                    _ = AskAsync(permission.RequestId, permission, token => callbacks.Permission(permission, token), decision => (
                        RemoteThreadWriteMethods.RespondPermission,
                        new RemotePermissionResponseParams(owner.ProjectId, ThreadId.ToString("D"), permission.RequestId, ToRemote(decision))));
                    break;
                case AgentPermissionResolved resolved:
                    Settle(resolved.RequestId, asked =>
                    {
                        if (asked is AgentPermissionRequest permission)
                            callbacks.PermissionAnsweredElsewhere?.Invoke(permission, resolved.Decision);
                    });
                    break;
                case AgentUserQuestionRequested { Request: { } question }:
                    _ = AskAsync(question.RequestId, question, token => callbacks.Question(question, token), answers => (
                        RemoteThreadWriteMethods.AnswerQuestion,
                        new RemoteQuestionAnswerParams(owner.ProjectId, ThreadId.ToString("D"), question.RequestId, answers)));
                    break;
                case AgentUserQuestionResolved resolved:
                    Settle(resolved.RequestId, resolved.Answered
                        ? asked =>
                        {
                            if (asked is AgentUserQuestionRequest question)
                                callbacks.QuestionAnsweredElsewhere?.Invoke(question, null);
                        }
                    : null);
                    break;
                case AgentTurnCompleted:
                    Completion.TrySetResult(new AgentTurnSummary(Id, AgentTurnStatus.Completed));
                    break;
                case AgentTurnFailed failed:
                    Completion.TrySetResult(new AgentTurnSummary(Id, AgentTurnStatus.Failed, failed.Error));
                    break;
                case AgentTurnCancelled:
                    Completion.TrySetResult(new AgentTurnSummary(Id, AgentTurnStatus.Cancelled));
                    break;
            }
        }

        // The first answer counts, whoever gives it.
        private async Task AskAsync<TAnswer, TParams>(
            string requestId, object asked, Func<CancellationToken, Task<TAnswer>> ask, Func<TAnswer, (string Method, TParams Parameters)> answer)
        {
            var settled = new CancellationTokenSource();
            _open[requestId] = (settled, asked);
            try
            {
                TAnswer given = await Task.Run(() => ask(settled.Token)).ConfigureAwait(false);
                // It shows as answered already. When it was settled over there meanwhile, nothing goes back.
                lock (owner._gate)
                {
                    if (!_open.Remove(requestId)) return;
                }
                (string method, TParams parameters) = answer(given);
                await owner.TellAsync(RemoteThreadWriteMethods.Capability, method, parameters, owner._leaving.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (OtherProjectException ex)
            {
                owner._logger.LogInformation(ex, "An answer to an agent on another computer was not taken.");
            }
        }

        // Under _gate. Tells first, so the card shows what was answered before the cancelled token closes it.
        private void Settle(string requestId, Action<object>? told = null)
        {
            if (!_open.Remove(requestId, out (CancellationTokenSource Settled, object Request) open)) return;

            try
            {
                told?.Invoke(open.Request);
            }
            finally
            {
                // Whoever waits for the token goes on with other things right away.
                _ = open.Settled.CancelAsync();
            }
        }

        public void Dispose()
        {
            _letGo.Cancel();
            lock (owner._gate)
            {
                foreach (string requestId in _open.Keys.ToArray()) Settle(requestId);
            }
        }

        private static RemotePermissionDecision ToRemote(AgentPermissionDecision decision) => decision switch
        {
            AgentPermissionDecision.AllowOnce => RemotePermissionDecision.AllowOnce,
            AgentPermissionDecision.AllowAlways => RemotePermissionDecision.AllowAlways,
            AgentPermissionDecision.RejectAlways => RemotePermissionDecision.RejectAlways,
            _ => RemotePermissionDecision.RejectOnce,
        };
    }

    public void StopHearing() => _session.Told -= Hear;

    // Before the thread sessions of the project end, which would stop the turns.
    public void Dispose()
    {
        StopHearing();
        _leaving.Cancel();
    }
}
