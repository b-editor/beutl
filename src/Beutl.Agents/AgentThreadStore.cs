namespace Beutl.Agents;

public sealed partial class AgentThreadStore(string? beutlHome = null)
{
    // Of the thread index, transcripts and drafts: version 1 is their first released form, and a change raises it.
    internal const int FormatVersion = 1;

    private readonly string _root = Path.Combine(
        Path.GetFullPath(
            beutlHome
                ?? Environment.GetEnvironmentVariable("BEUTL_HOME")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beutl")
        ),
        "agent-threads"
    );

    internal string BeutlHome => Path.GetDirectoryName(_root)!;

    // A project's thread index changed: a thread was added, removed, renamed, read or had new activity. Raised after
    // the change is saved, with the project path the caller passed. Handlers run on the writer's thread and must not
    // throw.
    public event Action<string>? ThreadsChanged;

    public Task<IReadOnlyList<AgentThreadMetadata>> ListAsync(
        string projectPath,
        CancellationToken cancellationToken = default
    ) =>
        WithIndexLockAsync<IReadOnlyList<AgentThreadMetadata>>(
            projectPath,
            (_, threads) =>
                Task.FromResult<IReadOnlyList<AgentThreadMetadata>>(
                    threads
                        .OrderByDescending(thread => thread.IsPinned)
                        .ThenByDescending(thread => thread.UpdatedAt)
                        .ToArray()
                ),
            cancellationToken,
            changes: false
        );

    public Task<AgentThreadMetadata?> GetAsync(
        string projectPath,
        Guid id,
        CancellationToken cancellationToken = default
    ) =>
        WithIndexLockAsync(
            projectPath,
            (_, threads) => Task.FromResult(threads.Find(thread => thread.Id == id)),
            cancellationToken,
            changes: false
        );

    public Task<AgentThreadMetadata> CreateAsync(
        string projectPath,
        string providerId,
        string title,
        AgentPermissionMode mode,
        string? model = null,
        CancellationToken cancellationToken = default,
        string? reasoningEffort = null,
        bool hasPlaceholderTitle = false,
        bool hasAutomaticTitle = false
    ) =>
        WithIndexLockAsync(
            projectPath,
            async (directory, threads) =>
            {
                var now = DateTimeOffset.UtcNow;
                var thread = new AgentThreadMetadata(
                    Guid.NewGuid(),
                    providerId,
                    title,
                    now,
                    now,
                    mode,
                    model,
                    ReasoningEffort: reasoningEffort,
                    HasPlaceholderTitle: hasPlaceholderTitle,
                    HasAutomaticTitle: hasAutomaticTitle
                );
                threads.Add(thread);
                await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
                return thread;
            },
            cancellationToken
        );

    public Task<AgentThreadMetadata> RenameAsync(
        string projectPath,
        Guid id,
        string title,
        CancellationToken cancellationToken = default,
        bool isAutomatic = false
    ) =>
        UpdateAsync(
            projectPath,
            id,
            thread => thread with { Title = title, HasPlaceholderTitle = false, HasAutomaticTitle = isAutomatic },
            cancellationToken
        );

    // Takes over what the agent calls its session, unless the thread has a name that is not automatic.
    internal Task<AgentThreadMetadata> TakeSessionTitleAsync(string projectPath, Guid id, string title) =>
        UpdateAsync(
            projectPath,
            id,
            thread =>
                thread.HasAutomaticTitle || thread.HasPlaceholderTitle
                    ? thread with
                    {
                        Title = title,
                        HasPlaceholderTitle = false,
                        HasAutomaticTitle = true,
                    }
                    : thread,
            CancellationToken.None,
            touch: false
        );

    // Gives the thread a title that was made for it, unless the user has named it since it had the previous one.
    internal Task<AgentThreadMetadata> ReplaceTitleAsync(
        string projectPath,
        Guid id,
        string previous,
        string title,
        CancellationToken cancellationToken
    ) =>
        UpdateAsync(
            projectPath,
            id,
            thread =>
                thread.Title == previous || thread.HasAutomaticTitle
                    ? thread with
                    {
                        Title = title,
                        HasPlaceholderTitle = false,
                        HasAutomaticTitle = false,
                    }
                    : thread,
            cancellationToken,
            touch: false
        );

    public Task<AgentThreadMetadata> SetPermissionModeAsync(
        string projectPath,
        Guid id,
        AgentPermissionMode mode,
        CancellationToken cancellationToken = default
    ) => UpdateAsync(projectPath, id, thread => thread with { PermissionMode = mode }, cancellationToken);

    public Task<AgentThreadMetadata> SetPinnedAsync(
        string projectPath,
        Guid id,
        bool pinned,
        CancellationToken cancellationToken = default
    ) => UpdateAsync(projectPath, id, thread => thread with { IsPinned = pinned }, cancellationToken, touch: false);

    public Task<AgentThreadMetadata> SetArchivedAsync(
        string projectPath,
        Guid id,
        bool archived,
        CancellationToken cancellationToken = default
    ) => UpdateAsync(projectPath, id, thread => thread with { IsArchived = archived }, cancellationToken, touch: false);

    public Task<AgentThreadMetadata> MarkReadAsync(
        string projectPath,
        Guid id,
        CancellationToken cancellationToken = default,
        DateTimeOffset? observedThrough = null
    ) =>
        UpdateAsync(
            projectPath,
            id,
            thread =>
            {
                var observed = observedThrough
                    ?? LaterOf(DateTimeOffset.UtcNow, thread.LastActivityAt ?? DateTimeOffset.MinValue);
                return thread.LastReadAt >= observed ? thread : thread with { LastReadAt = observed };
            },
            cancellationToken,
            touch: false
        );

    internal async Task<(AgentThreadMetadata Thread, AgentThreadModelChanged? Change)> SetModelAsync(
        string projectPath,
        Guid id,
        string? model,
        string? effort,
        CancellationToken cancellationToken
    )
    {
        var (thread, change) = await SetProviderOrModelAsync(
                projectPath,
                id,
                providerId: null,
                model,
                effort,
                cancellationToken
            )
            .ConfigureAwait(false);
        return (thread, (AgentThreadModelChanged?)change);
    }

    public Task<(AgentThreadMetadata Thread, AgentTimelineEvent? Change)> SetProviderAsync(
        string projectPath,
        Guid id,
        string providerId,
        string? model,
        string? effort,
        CancellationToken cancellationToken = default
    ) => SetProviderOrModelAsync(projectPath, id, providerId, model, effort, cancellationToken);

    private Task<(AgentThreadMetadata Thread, AgentTimelineEvent? Change)> SetProviderOrModelAsync(
        string projectPath,
        Guid id,
        string? providerId,
        string? model,
        string? effort,
        CancellationToken cancellationToken
    ) =>
        WithIndexLockAsync<(AgentThreadMetadata, AgentTimelineEvent?)>(
            projectPath,
            async (directory, threads) =>
            {
                int index = FindThread(threads, id);
                var previous = threads[index];
                string effectiveProviderId = providerId ?? previous.ProviderId;
                bool providerChanged = previous.ProviderId != effectiveProviderId;
                if (!providerChanged && previous.Model == model && previous.ReasoningEffort == effort)
                    return (previous, null);

                var now = DateTimeOffset.UtcNow;
                var thread = previous with
                {
                    ProviderId = effectiveProviderId,
                    Model = model,
                    ReasoningEffort = effort,
                    UpdatedAt = now,
                };
                AgentTimelineEvent change;
                if (providerChanged)
                {
                    thread = thread with
                    {
                        ExternalSessionId = null,
                        ForkFrom = null,
                        RestorePreviousMessages = true,
                        HasAutomaticTitle = false,
                    };
                    change = new AgentThreadProviderChanged(id, null, now, previous.ProviderId, effectiveProviderId);
                }
                else
                {
                    change = new AgentThreadModelChanged(
                        id,
                        null,
                        now,
                        effectiveProviderId,
                        previous.Model,
                        model,
                        previous.ReasoningEffort,
                        effort
                    );
                }
                await SaveWithMarkerAsync(directory, threads, index, thread, change, cancellationToken)
                    .ConfigureAwait(false);
                return (thread, change);
            },
            cancellationToken
        );

    internal Task<AgentThreadMetadata> ResetContextAsync(
        string projectPath,
        AgentTimelineEvent marker,
        bool restorePreviousMessages,
        CancellationToken cancellationToken
    ) =>
        WithIndexLockAsync(
            projectPath,
            async (directory, threads) =>
            {
                int index = FindThread(threads, marker.ThreadId);
                var thread = threads[index] with
                {
                    ExternalSessionId = null,
                    ForkFrom = null,
                    RestorePreviousMessages = restorePreviousMessages,
                    KeptEdits = marker is AgentContextCleared ? null : threads[index].KeptEdits,
                    HasAutomaticTitle = false,
                    UpdatedAt = LaterOf(threads[index].UpdatedAt, marker.Timestamp),
                };
                await SaveWithMarkerAsync(directory, threads, index, thread, marker, cancellationToken)
                    .ConfigureAwait(false);
                return thread;
            },
            cancellationToken
        );

    private static async Task SaveWithMarkerAsync(
        string directory,
        List<AgentThreadMetadata> threads,
        int index,
        AgentThreadMetadata thread,
        AgentTimelineEvent marker,
        CancellationToken cancellationToken
    )
    {
        var previous = threads[index];
        threads[index] = thread;
        await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
        try
        {
            await AppendTimelineFileAsync(directory, marker, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            threads[index] = previous;
            await WriteIndexAsync(directory, threads, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    // keptEdits is what the turns that are left out edited, as far as the scene still holds it.
    public Task<AgentThreadMetadata> ForkThreadAsync(
        string projectPath,
        Guid id,
        Guid? turnId,
        string title,
        bool includeTurn = true,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? keptEdits = null
    ) =>
        WithIndexLockAsync(
            projectPath,
            async (directory, threads) =>
            {
                var source = threads[FindThread(threads, id)];
                var (entries, removed) = await CutTimelineAsync(directory, id, turnId, includeTurn, cancellationToken)
                    .ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;
                var fork = GoBack(source, entries, removed, keptEdits) with
                {
                    Id = Guid.NewGuid(),
                    Title = title,
                    HasPlaceholderTitle = false,
                    HasAutomaticTitle = false,
                    CreatedAt = now,
                    UpdatedAt = now,
                    IsPinned = false,
                    IsArchived = false,
                    LastReadAt = null,
                    LastActivityAt = null,
                };

                string path = TimelinePath(directory, fork.Id);
                try
                {
                    await WriteTimelineAsync(
                            path,
                            entries.Select(entry => ReassignThread(entry, fork.Id)),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    threads.Add(fork);
                    await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
                    return fork;
                }
                catch
                {
                    File.Delete(path);
                    throw;
                }
            },
            cancellationToken
        );

    public Task<(AgentThreadMetadata Thread, IReadOnlyList<AgentTimelineEvent> Timeline)> RewindTurnAsync(
        string projectPath,
        Guid id,
        Guid turnId,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? keptEdits = null
    ) =>
        WithIndexLockAsync<(AgentThreadMetadata, IReadOnlyList<AgentTimelineEvent>)>(
            projectPath,
            async (directory, threads) =>
            {
                int index = FindThread(threads, id);
                var (entries, removed) = await CutTimelineAsync(
                        directory,
                        id,
                        turnId,
                        includeTurn: false,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                var thread = GoBack(threads[index], entries, removed, keptEdits) with
                {
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                string path = TimelinePath(directory, id);
                string pending = path + ".rewinding";
                try
                {
                    await WriteTimelineAsync(pending, entries, cancellationToken).ConfigureAwait(false);
                    threads[index] = thread;
                    // A crash between these moves can leave the old transcript, but never
                    // a shortened transcript that still resumes the old provider session.
                    await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
                    File.Move(pending, path, overwrite: true);
                    return (thread, entries);
                }
                finally
                {
                    File.Delete(pending);
                }
            },
            cancellationToken
        );

    // The entries through a turn, or those before it, and the ones that follow.
    private static async Task<(AgentTimelineEvent[] Kept, AgentTimelineEvent[] Removed)> CutTimelineAsync(
        string directory,
        Guid id,
        Guid? turnId,
        bool includeTurn,
        CancellationToken cancellationToken
    )
    {
        // The copy goes on in a session of its own. Of the earlier ones, it needs only where their turns ended.
        var entries = (
            await ReadTimelineFileAsync(TimelinePath(directory, id), cancellationToken).ConfigureAwait(false)
        ).FindAll(entry => entry is not AgentSessionStateChanged { LastEntryId: null });
        if (turnId is null)
            return ([.. entries], []);
        int start = entries.FindIndex(entry => entry.TurnId == turnId && entry is AgentTurnStarted or AgentUserMessage);
        if (start < 0)
            throw new KeyNotFoundException($"Agent turn {turnId} does not exist in thread {id}.");

        var kept = entries.Take(start).Select(entry => entry.TurnId).ToHashSet();
        int end = start;
        if (includeTurn)
        {
            int next = entries.FindIndex(start, entry =>
                entry.TurnId is not null && entry.TurnId != turnId && !kept.Contains(entry.TurnId)
            );
            end = entries.FindLastIndex(next < 0 ? entries.Count - 1 : next - 1, entry => entry.TurnId == turnId) + 1;
            kept.Add(turnId);
        }
        kept.Remove(null);
        // What a command in the background came to after its turn stands among the entries of the turns that follow.
        var stays = entries
            .Index()
            .ToLookup(item => item.Index < end || kept.Contains(item.Item.TurnId), item => item.Item);
        return ([.. stays[true]], [.. stays[false]]);
    }

    // The thread as its conversation goes on after kept, without removed.
    private static AgentThreadMetadata GoBack(
        AgentThreadMetadata thread,
        AgentTimelineEvent[] kept,
        AgentTimelineEvent[] removed,
        IReadOnlyList<string>? keptEdits
    ) =>
        thread with
        {
            ExternalSessionId = null,
            ForkFrom = FindForkPoint(thread, kept, removed),
            RestorePreviousMessages = HasConversation(kept),
            HasAutomaticTitle = thread.HasAutomaticTitle && !HasConversation(kept),
            KeptEdits = KeepEdits(thread.KeptEdits ?? [], removed, keptEdits ?? []),
        };

    // Where a session of the thread's provider holds the conversation in kept, or null when none holds all of it.
    private static AgentSessionPoint? FindForkPoint(
        AgentThreadMetadata thread,
        AgentTimelineEvent[] kept,
        AgentTimelineEvent[] removed
    )
    {
        // Another provider's session, if the thread changed to its provider after the cut.
        if (
            removed.OfType<AgentThreadProviderChanged>().FirstOrDefault() is { } change
            && change.PreviousProviderId != thread.ProviderId
        )
            return null;
        foreach (var entry in Enumerable.Reverse(kept))
        {
            switch (entry)
            {
                case AgentSessionStateChanged { ExternalSessionId: { } sessionId, LastEntryId: { } entryId }:
                    return new AgentSessionPoint(sessionId, entryId);
                // The conversation went on after the last known point, or in no session.
                case AgentUserMessage
                or AgentAssistantMessageCompleted { ParentToolCallId: null }
                or AgentContextCleared
                or AgentThreadProviderChanged
                or AgentCompactionCompleted { UsedHandoff: true }:
                    return null;
            }
        }
        return null;
    }

    // The agent has to be told of edits again once the turn that told it of them is gone.
    private static AgentKeptEdits[]? KeepEdits(
        IReadOnlyList<AgentKeptEdits> earlier,
        AgentTimelineEvent[] removed,
        IReadOnlyList<string> changes
    )
    {
        const int changeLimit = 40;
        var removedTurns = removed.Select(entry => entry.TurnId).ToHashSet();
        var byIsTold = earlier.ToLookup(edits => edits.ToldInTurnId is { } turn && !removedTurns.Contains(turn));
        string[] untold = [.. byIsTold[false].SelectMany(edits => edits.Changes).Concat(changes).TakeLast(changeLimit)];
        AgentKeptEdits[] all =
            untold.Length > 0 ? [.. byIsTold[true], new AgentKeptEdits(untold)] : [.. byIsTold[true]];
        return all.Length > 0 ? all : null;
    }

    private static bool HasConversation(AgentTimelineEvent[] entries) =>
        entries
            .Reverse()
            .TakeWhile(entry => entry is not AgentContextCleared)
            .Any(entry => entry is AgentUserMessage or AgentAssistantMessageCompleted { ParentToolCallId: null });

    private static AgentTimelineEvent ReassignThread(AgentTimelineEvent entry, Guid id) =>
        entry switch
        {
            AgentPermissionRequested permission => permission with
            {
                ThreadId = id,
                Request = permission.Request with { ThreadId = id },
            },
            AgentUserQuestionRequested question => question with
            {
                ThreadId = id,
                Request = question.Request with { ThreadId = id },
            },
            _ => entry with { ThreadId = id },
        };

    private Task<AgentThreadMetadata> UpdateAsync(
        string projectPath,
        Guid id,
        Func<AgentThreadMetadata, AgentThreadMetadata> update,
        CancellationToken cancellationToken,
        bool touch = true
    ) =>
        WithIndexLockAsync(
            projectPath,
            async (directory, threads) =>
            {
                int index = FindThread(threads, id);
                var thread = update(threads[index]);
                if (!touch && thread == threads[index])
                    return thread;
                if (touch)
                    thread = thread with { UpdatedAt = DateTimeOffset.UtcNow };
                threads[index] = thread;
                await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
                return thread;
            },
            cancellationToken
        );

    public Task<bool> DeleteAsync(string projectPath, Guid id, CancellationToken cancellationToken = default) =>
        WithIndexLockAsync(
            projectPath,
            async (directory, threads) =>
            {
                if (threads.RemoveAll(thread => thread.Id == id) == 0)
                    return false;

                await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
                File.Delete(TimelinePath(directory, id));
                return true;
            },
            cancellationToken
        );

    public async Task AppendAsync(
        string projectPath,
        AgentTimelineEvent entry,
        CancellationToken cancellationToken = default
    )
    {
        if (!UpdatesIndex(entry))
        {
            // Streamed deltas make up most of a transcript, so while the thread's file exists they skip reading the index.
            string directory = await OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
            await using var projectLock = await LockAsync(directory, cancellationToken).ConfigureAwait(false);
            if (File.Exists(TimelinePath(directory, entry.ThreadId)))
            {
                await AppendTimelineFileAsync(directory, entry, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        await AppendWithIndexAsync(projectPath, entry, cancellationToken).ConfigureAwait(false);
    }

    // The events that AppendWithIndexAsync writes into the index; keep the two in step.
    private static bool UpdatesIndex(AgentTimelineEvent entry) =>
        entry
            is AgentSessionStateChanged { ExternalSessionId.Length: > 0 }
                or AgentTurnCompleted
                or AgentTurnFailed
                or AgentPermissionRequested
                or AgentUserQuestionRequested
                or AgentUserMessage
                or AgentTurnCancelled;

    private Task AppendWithIndexAsync(
        string projectPath,
        AgentTimelineEvent entry,
        CancellationToken cancellationToken
    ) =>
        WithIndexLockAsync(
            projectPath,
            async (directory, threads) =>
            {
                int index = FindThread(threads, entry.ThreadId);
                var thread = threads[index];

                // Persist the resume ID before acknowledging the first event for a provider session.
                string? sessionId = (entry as AgentSessionStateChanged)?.ExternalSessionId;
                if (!string.IsNullOrEmpty(sessionId) && sessionId != thread.ExternalSessionId)
                {
                    thread = thread with
                    {
                        ExternalSessionId = sessionId,
                        // One that branched off has the previous messages.
                        RestorePreviousMessages = thread.RestorePreviousMessages && thread.ForkFrom is null,
                        ForkFrom = null,
                        UpdatedAt = LaterOf(thread.UpdatedAt, entry.Timestamp),
                    };
                    threads[index] = thread;
                    await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
                }

                await AppendTimelineFileAsync(directory, entry, cancellationToken).ConfigureAwait(false);

                bool activity =
                    entry
                    is AgentTurnCompleted
                        or AgentTurnFailed
                        or AgentPermissionRequested
                        or AgentUserQuestionRequested;
                if (activity || entry is AgentUserMessage or AgentTurnCancelled)
                {
                    threads[index] = thread with
                    {
                        UpdatedAt = LaterOf(thread.UpdatedAt, entry.Timestamp),
                        RestorePreviousMessages = thread.RestorePreviousMessages && entry is not AgentTurnCompleted,
                        KeptEdits =
                            entry is AgentTurnCompleted
                                ? thread
                                    .KeptEdits?.Select(edits =>
                                        edits with
                                        {
                                            ToldInTurnId = edits.ToldInTurnId ?? entry.TurnId,
                                        }
                                    )
                                    .ToArray()
                                : thread.KeptEdits,
                        LastActivityAt = activity
                            ? LaterOf(thread.LastActivityAt ?? entry.Timestamp, entry.Timestamp)
                            : thread.LastActivityAt,
                    };
                    await WriteIndexAsync(directory, threads, CancellationToken.None).ConfigureAwait(false);
                }
            },
            cancellationToken
        );

    public async Task<IReadOnlyList<AgentTimelineEvent>> ReadTimelineAsync(
        string projectPath,
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        string directory = await OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
        await using var projectLock = await LockAsync(directory, cancellationToken).ConfigureAwait(false);
        return await ReadTimelineFileAsync(TimelinePath(directory, id), cancellationToken).ConfigureAwait(false);
    }

    // Every caller but the readers may change the index, so ThreadsChanged follows unless changes is false.
    private async Task<T> WithIndexLockAsync<T>(
        string projectPath,
        Func<string, List<AgentThreadMetadata>, Task<T>> action,
        CancellationToken cancellationToken,
        bool changes = true
    )
    {
        string directory = await OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
        T result;
        await using (await LockAsync(directory, cancellationToken).ConfigureAwait(false))
        {
            var threads = await ReadIndexAsync(directory, cancellationToken).ConfigureAwait(false);
            result = await action(directory, threads).ConfigureAwait(false);
        }
        if (changes)
            ThreadsChanged?.Invoke(projectPath);
        return result;
    }

    private Task WithIndexLockAsync(
        string projectPath,
        Func<string, List<AgentThreadMetadata>, Task> action,
        CancellationToken cancellationToken
    ) =>
        WithIndexLockAsync<bool>(
            projectPath,
            async (directory, threads) =>
            {
                await action(directory, threads).ConfigureAwait(false);
                return true;
            },
            cancellationToken
        );

    private static DateTimeOffset LaterOf(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    private static int FindThread(List<AgentThreadMetadata> threads, Guid id)
    {
        int index = threads.FindIndex(thread => thread.Id == id);
        return index >= 0 ? index : throw new KeyNotFoundException($"Agent thread {id} does not exist.");
    }
}
