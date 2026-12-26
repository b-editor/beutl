namespace Beutl.Agents;

public sealed partial class AgentRuntimeManager
{
    // Names the scenes a project has, so that threads kept for one of them while it was edited alone join the project's.
    public void SetProjectScenes(string projectPath, IEnumerable<string> scenePaths) =>
        _store.SetProjectScenes(projectPath, scenePaths);

    public Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(
        string projectPath,
        CancellationToken cancellationToken = default
    ) => _store.ListAsync(projectPath, cancellationToken);

    public Task<IReadOnlyList<AgentThreadSearchHit>> SearchThreadsAsync(
        string projectPath,
        string query,
        bool includeArchived,
        CancellationToken cancellationToken = default
    ) => _store.SearchThreadsAsync(projectPath, query, includeArchived, cancellationToken);

    public Task<AgentThreadMetadata> SetPinnedAsync(
        string projectPath,
        Guid threadId,
        bool pinned,
        CancellationToken cancellationToken = default
    ) => _store.SetPinnedAsync(projectPath, threadId, pinned, cancellationToken);

    public Task<AgentThreadMetadata> SetArchivedAsync(
        string projectPath,
        Guid threadId,
        bool archived,
        CancellationToken cancellationToken = default
    ) => _store.SetArchivedAsync(projectPath, threadId, archived, cancellationToken);

    public Task<AgentThreadMetadata> MarkReadAsync(
        string projectPath,
        Guid threadId,
        CancellationToken cancellationToken = default,
        DateTimeOffset? observedThrough = null
    ) => _store.MarkReadAsync(projectPath, threadId, cancellationToken, observedThrough);

    public Task<AgentThreadMetadata> CreateThreadAsync(
        string projectPath,
        AgentProviderDescriptor provider,
        string title,
        AgentPermissionMode mode = AgentPermissionMode.Auto,
        string? model = null,
        CancellationToken cancellationToken = default,
        string? reasoningEffort = null,
        bool hasPlaceholderTitle = false,
        bool hasAutomaticTitle = false
    ) =>
        _store.CreateAsync(
            projectPath,
            provider.Id,
            title,
            mode,
            model,
            cancellationToken,
            reasoningEffort,
            hasPlaceholderTitle,
            hasAutomaticTitle
        );

    public Task<(AgentThreadMetadata Thread, AgentThreadModelChanged? Change)> SetModelAsync(
        string projectPath,
        Guid threadId,
        string? model,
        string? effort,
        CancellationToken cancellationToken = default
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: false,
            async (session, ct) =>
            {
                await FlushTimelineAsync().ConfigureAwait(false);
                var result = await InTimelineAsync(async () =>
                    {
                        var changed = await _store
                            .SetModelAsync(projectPath, threadId, model, effort, ct)
                            .ConfigureAwait(false);
                        if (changed.Change is { } change)
                            NotifyObservers(change);
                        return changed;
                    })
                    .ConfigureAwait(false);
                // The agent goes on by itself without the session being opened again, which would tell it.
                if (session.BackgroundWork is { HasWork: true })
                    await _bridge.SetModelAsync(threadId, model, effort, ct).ConfigureAwait(false);
                return result;
            },
            cancellationToken
        );

    public Task<AgentThreadMetadata> RenameThreadAsync(
        string projectPath,
        Guid threadId,
        string title,
        CancellationToken cancellationToken = default,
        bool isAutomatic = false
    ) => _store.RenameAsync(projectPath, threadId, title, cancellationToken, isAutomatic);

    public Task<(AgentThreadMetadata Thread, AgentTimelineEvent? Change)> SetProviderAsync(
        string projectPath,
        Guid threadId,
        string providerId,
        string? model,
        string? effort,
        CancellationToken cancellationToken = default
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: false,
            async (session, ct) =>
            {
                await FlushTimelineAsync().ConfigureAwait(false);
                var current = await _store.GetAsync(projectPath, threadId, ct).ConfigureAwait(false)
                    ?? throw new KeyNotFoundException($"Agent thread {threadId} does not exist.");
                if (current.ProviderId != providerId)
                {
                    await CloseIdleSessionAsync(session, threadId, ct).ConfigureAwait(false);
                    session.PredictedMessage = null;
                }
                return await InTimelineAsync(async () =>
                    {
                        var changed = await _store
                            .SetProviderAsync(projectPath, threadId, providerId, model, effort, ct)
                            .ConfigureAwait(false);
                        if (changed.Change is { } change)
                            NotifyObservers(change);
                        return changed;
                    })
                    .ConfigureAwait(false);
            },
            cancellationToken
        );

    public Task<(AgentThreadMetadata Thread, AgentContextCleared Marker)> ClearContextAsync(
        string projectPath,
        Guid threadId,
        CancellationToken cancellationToken = default
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: true,
            async (session, ct) =>
            {
                await CloseIdleSessionAsync(session, threadId, ct).ConfigureAwait(false);
                session.PredictedMessage = null;
                var marker = new AgentContextCleared(threadId, null, DateTimeOffset.UtcNow);
                var thread = await StoreAndPublishAsync(
                        () => _store.ResetContextAsync(projectPath, marker, false, ct),
                        marker,
                        null
                    )
                    .ConfigureAwait(false);
                return (thread, marker);
            },
            cancellationToken
        );

    private async Task CloseIdleSessionAsync(Session session, Guid threadId, CancellationToken cancellationToken)
    {
        await _bridge.CloseSessionAsync(threadId, cancellationToken).ConfigureAwait(false);
        session.ProviderOpen = false;
        await FlushTimelineAsync().ConfigureAwait(false);
        ForgetBackgroundWork(session, threadId);
        session.RememberedDecisions.Clear();
    }

    // A session tells as it closes that its commands ended with it, but not one whose worker had crashed.
    private void ForgetBackgroundWork(Session session, Guid threadId)
    {
        if (session.BackgroundWork is { HasWork: true })
            EnqueueEvent(
                new AgentBackgroundWorkChanged(threadId, null, DateTimeOffset.UtcNow, [], WaitsForTurn: false)
            );
    }

    public Task<IReadOnlyList<AgentTimelineEvent>> LoadTimelineAsync(
        string projectPath,
        Guid threadId,
        CancellationToken cancellationToken = default
    ) => _store.ReadTimelineAsync(projectPath, threadId, cancellationToken);

    public Task<AgentThreadMetadata> ForkThreadAsync(
        string projectPath,
        Guid threadId,
        Guid? turnId,
        string title,
        bool includeTurn = true,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? keptEdits = null
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: true,
            async (_, ct) =>
            {
                await FlushTimelineAsync().ConfigureAwait(false);
                return await _store
                    .ForkThreadAsync(projectPath, threadId, turnId, title, includeTurn, ct, keptEdits)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );

    public Task<(AgentThreadMetadata Thread, IReadOnlyList<AgentTimelineEvent> Timeline)> RewindTurnAsync(
        string projectPath,
        Guid threadId,
        Guid turnId,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? keptEdits = null
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: true,
            async (session, ct) =>
            {
                await CloseIdleSessionAsync(session, threadId, ct).ConfigureAwait(false);
                session.PredictedMessage = null;
                return await InTimelineAsync(async () =>
                    {
                        var rewound = await _store
                            .RewindTurnAsync(projectPath, threadId, turnId, ct, keptEdits)
                            .ConfigureAwait(false);
                        Guid? throughTurnId = rewound.Timeline.LastOrDefault(entry => entry.TurnId is not null)?.TurnId;
                        NotifyRewound(new AgentThreadRewound(threadId, turnId, throughTurnId));
                        return rewound;
                    })
                    .ConfigureAwait(false);
            },
            cancellationToken
        );

    public Task RecordTurnHistoryAsync(
        string projectPath,
        AgentTurnHistoryRecorded entry,
        CancellationToken cancellationToken = default
    ) => RecordAsync(projectPath, entry, cancellationToken);

    public Task RecordUiSurfaceStateAsync(
        string projectPath,
        AgentUiSurfaceStateChanged entry,
        CancellationToken cancellationToken = default
    ) => RecordAsync(projectPath, entry, cancellationToken);

    // A notice Beutl leaves in a thread itself, outside what the agent's runtime writes, such as why a turn stopped.
    public Task RecordNoticeAsync(
        string projectPath,
        AgentErrorNotice notice,
        CancellationToken cancellationToken = default
    ) => RecordAsync(projectPath, notice, cancellationToken);

    private Task RecordAsync(string projectPath, AgentTimelineEvent entry, CancellationToken cancellationToken) =>
        StoreAndPublishAsync(() => StoreAsync(_store.AppendAsync(projectPath, entry, cancellationToken)), entry, null);

    public Task<bool> DeleteThreadAsync(
        string projectPath,
        Guid threadId,
        CancellationToken cancellationToken = default
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: false,
            async (session, ct) =>
            {
                await CloseIdleSessionAsync(session, threadId, ct).ConfigureAwait(false);
                bool deleted = await _store.DeleteAsync(projectPath, threadId, ct).ConfigureAwait(false);
                if (deleted)
                {
                    lock (_gate)
                        _sessions.TryRemove(new KeyValuePair<Guid, Session>(threadId, session));
                }
                return deleted;
            },
            cancellationToken,
            cancelActive: true
        );

    public Task<AgentThreadMetadata> SetPermissionModeAsync(
        string projectPath,
        Guid threadId,
        AgentPermissionMode mode,
        CancellationToken cancellationToken = default
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: false,
            async (session, ct) =>
            {
                var thread = await _store.SetPermissionModeAsync(projectPath, threadId, mode, ct).ConfigureAwait(false);
                session.RememberedDecisions.Clear();
                await _bridge.SetPermissionModeAsync(threadId, mode, ct).ConfigureAwait(false);
                return thread;
            },
            cancellationToken
        );
}
