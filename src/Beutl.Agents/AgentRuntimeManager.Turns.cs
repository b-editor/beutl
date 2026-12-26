using Beutl.Language;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

public sealed partial class AgentRuntimeManager
{
    public Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath,
        Guid threadId,
        AgentProviderDescriptor provider,
        IReadOnlyList<McpServerSpec> mcpServers,
        AgentTurnCallbacks callbacks,
        CancellationToken cancellationToken = default
    ) =>
        RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: true,
            async (session, linked) =>
            {
                await FlushTimelineAsync().ConfigureAwait(false);
                var thread = await GetThreadForProviderAsync(projectPath, threadId, provider, linked.Token)
                    .ConfigureAwait(false);

                var turn = new ActiveTurn(Guid.NewGuid(), thread.PermissionMode, linked, callbacks, thread.Model);
                session.Active = turn;
                RaiseThreadActivityChanged(session.ProjectPath, threadId);
                var started = new AgentCompactionStarted(threadId, turn.Id, DateTimeOffset.UtcNow);
                await StoreAndPublishAsync(
                        () => StoreAsync(_store.AppendAsync(projectPath, started, linked.Token)),
                        started,
                        turn
                    )
                    .ConfigureAwait(false);
                try
                {
                    var result = new AgentCompactionResult(AgentCompactionStatus.Unsupported);
                    if (
                        (
                            thread.ForkFrom is not null
                            || (thread.ExternalSessionId is not null && !thread.RestorePreviousMessages)
                        )
                        && provider.Kind != AgentProviderKind.Acp
                    )
                    {
                        var probe = await ProbeProviderAsync(provider, linked.Token).ConfigureAwait(false);
                        if (probe.ExecutablePath is { } executable)
                        {
                            try
                            {
                                await OpenSessionAsync(session, thread, probe, executable, mcpServers, linked.Token)
                                    .ConfigureAwait(false);
                                result = await _bridge
                                    .CompactContextAsync(threadId, turn.Id, linked.Token)
                                    .ConfigureAwait(false);
                                await FlushTimelineAsync().ConfigureAwait(false);
                                if (
                                    result.Status == AgentCompactionStatus.Failed
                                    && AgentDiagnosticClassifier.IsMissingProviderSession(result.Error)
                                )
                                {
                                    result = new AgentCompactionResult(AgentCompactionStatus.Unsupported);
                                }
                            }
                            catch (Exception ex)
                                when (!linked.IsCancellationRequested
                                    && AgentDiagnosticClassifier.IsMissingProviderSession(ex.Message)
                                )
                            {
                                result = new AgentCompactionResult(AgentCompactionStatus.Unsupported);
                            }
                        }
                    }

                    linked.Token.ThrowIfCancellationRequested();
                    if (turn.PersistenceError is { } error)
                        throw new IOException("Could not save the agent timeline.", error);
                    if (result.Status is AgentCompactionStatus.Failed or AgentCompactionStatus.Cancelled)
                        throw new InvalidOperationException(result.Error ?? AgentStrings.CompactionFailed);

                    bool useHandoff = result.Status == AgentCompactionStatus.Unsupported;
                    var completed = new AgentCompactionCompleted(
                        threadId,
                        turn.Id,
                        DateTimeOffset.UtcNow,
                        useHandoff,
                        ContextUsage: turn.ContextUsage
                    );
                    if (useHandoff)
                    {
                        await CloseIdleSessionAsync(session, threadId, linked.Token).ConfigureAwait(false);
                        thread = await StoreAndPublishAsync(
                                () => _store.ResetContextAsync(projectPath, completed, true, linked.Token),
                                completed,
                                turn
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await StoreAndPublishAsync(
                                () => StoreAsync(_store.AppendAsync(projectPath, completed, linked.Token)),
                                completed,
                                turn
                            )
                            .ConfigureAwait(false);
                    }
                    return thread;
                }
                catch
                {
                    await FlushTimelineAsync().ConfigureAwait(false);
                    EnqueueEvent(
                        new AgentCompactionCompleted(threadId, turn.Id, DateTimeOffset.UtcNow, Succeeded: false)
                    );
                    await FlushTimelineAsync().ConfigureAwait(false);
                    throw;
                }
            },
            cancellationToken
        );

    public Task<AgentTurnSummary> RunTurnAsync(
        string projectPath,
        AgentProviderDescriptor provider,
        AgentTurnRequest request,
        IReadOnlyList<McpServerSpec> mcpServers,
        AgentTurnCallbacks callbacks,
        CancellationToken cancellationToken = default
    )
    {
        Guid threadId = request.ThreadId;
        // The agent has gone on already, so its turn waits for what holds the session, such as a change of the model.
        return RunWithSessionGateAsync(
            projectPath,
            threadId,
            failIfBusy: !request.IsContinuation,
            async (session, linked) =>
            {
                var thread = await GetThreadForProviderAsync(projectPath, threadId, provider, linked.Token)
                    .ConfigureAwait(false);
                var turn = new ActiveTurn(request.TurnId, thread.PermissionMode, linked, callbacks, thread.Model);
                session.Active = turn;
                RaiseThreadActivityChanged(session.ProjectPath, threadId);
                try
                {
                    if (request.IsContinuation)
                        return await ContinueTurnAsync(session, turn, request, linked).ConfigureAwait(false);

                    var probe = await ProbeProviderAsync(provider, linked.Token).ConfigureAwait(false);
                    if (probe.ExecutablePath is not { } executable)
                        throw new FileNotFoundException(probe.Error);

                    bool retried = false;
                    while (true)
                    {
                        turn.SuppressMissingSessionFailure =
                            !retried && (thread.ExternalSessionId is not null || thread.ForkFrom is not null);
                        turn.SuppressedMissingSessionError = null;

                        AgentTurnSummary result;
                        try
                        {
                            var sessionInfo = await OpenSessionAsync(
                                    session,
                                    thread,
                                    probe,
                                    executable,
                                    mcpServers,
                                    linked.Token
                                )
                                .ConfigureAwait(false);
                            var turnRequest = retried ? MergeAcceptedSteers(request, turn) : request;
                            if (
                                thread.ForkFrom is null
                                && (
                                    thread.RestorePreviousMessages
                                    || (sessionInfo.IsNewSession && sessionInfo.ExternalSessionId is null)
                                )
                            )
                            {
                                turnRequest = turnRequest with
                                {
                                    PreviousMessages = await ReadPreviousMessagesAsync(
                                            projectPath,
                                            threadId,
                                            linked.Token,
                                            excludeTurnId: turn.Id
                                        )
                                        .ConfigureAwait(false),
                                };
                            }
                            // A session that starts from the excerpt has been told of none.
                            string[] keptEdits =
                            [
                                .. (thread.KeptEdits ?? [])
                                    .Where(edits =>
                                        edits.ToldInTurnId is null || turnRequest.PreviousMessages is not null
                                    )
                                    .SelectMany(edits => edits.Changes),
                            ];
                            if (keptEdits.Length > 0)
                                turnRequest = turnRequest with { KeptEdits = keptEdits };
                            result = await _bridge.RunTurnAsync(turnRequest, linked.Token).ConfigureAwait(false);
                            await FlushTimelineAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex)
                            when (!linked.IsCancellationRequested && turn.CanRecoverMissingSession(ex.Message))
                        {
                            thread = await RecoverMissingSessionAsync(
                                    session,
                                    projectPath,
                                    threadId,
                                    turn,
                                    linked.Token
                                )
                                .ConfigureAwait(false);
                            retried = true;
                            continue;
                        }

                        if (result.Status == AgentTurnStatus.Failed)
                        {
                            if (
                                !linked.IsCancellationRequested
                                && turn.CanRecoverMissingSession(result.Error ?? turn.SuppressedMissingSessionError)
                            )
                            {
                                thread = await RecoverMissingSessionAsync(
                                        session,
                                        projectPath,
                                        threadId,
                                        turn,
                                        linked.Token
                                    )
                                    .ConfigureAwait(false);
                                retried = true;
                                continue;
                            }

                            if (
                                !turn.TerminalEventReceived && turn.SuppressedMissingSessionError is { } suppressedError
                            )
                            {
                                turn.SuppressMissingSessionFailure = false;
                                EnqueueEvent(
                                    new AgentTurnFailed(threadId, turn.Id, DateTimeOffset.UtcNow, suppressedError)
                                );
                                await FlushTimelineAsync().ConfigureAwait(false);
                            }
                        }

                        if (turn.PersistenceError is { } error)
                            throw new IOException("Could not save the agent timeline.", error);
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    await FlushTimelineAsync().ConfigureAwait(false);
                    if (!turn.TerminalEventReceived)
                    {
                        var now = DateTimeOffset.UtcNow;
                        EnqueueEvent(
                            linked.IsCancellationRequested
                                ? new AgentTurnCancelled(threadId, turn.Id, now)
                                : new AgentTurnFailed(threadId, turn.Id, now, ex.Message)
                        );
                        await FlushTimelineAsync().ConfigureAwait(false);
                    }
                    throw;
                }
            },
            cancellationToken
        );
    }

    // Only the open session has what the agent does by itself, and nothing is left of it once that session has closed.
    private async Task<AgentTurnSummary> ContinueTurnAsync(
        Session session,
        ActiveTurn turn,
        AgentTurnRequest request,
        CancellationTokenSource linked
    )
    {
        AgentTurnSummary result;
        try
        {
            result = await _bridge.RunTurnAsync(request, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!linked.IsCancellationRequested)
        {
            await FlushTimelineAsync().ConfigureAwait(false);
            if (turn.TurnStartedRecorded)
                throw;
            _logger.LogDebug(ex, "Agent thread {ThreadId} had nothing to go on with.", request.ThreadId);
            ForgetBackgroundWork(session, request.ThreadId);
            await FlushTimelineAsync().ConfigureAwait(false);
            return new AgentTurnSummary(turn.Id, AgentTurnStatus.Completed);
        }
        await FlushTimelineAsync().ConfigureAwait(false);
        if (turn.PersistenceError is { } error)
            throw new IOException("Could not save the agent timeline.", error);
        return result;
    }

    private async Task<AgentSessionInfo> OpenSessionAsync(
        Session session,
        AgentThreadMetadata thread,
        AgentProviderProbeResult probe,
        string executable,
        IReadOnlyList<McpServerSpec> mcpServers,
        CancellationToken cancellationToken
    )
    {
        session.ProviderId = probe.Provider.Id;
        string folder = GetWorkingDirectory(session.ProjectPath);
        // An open session gives way to another one for these, but not while it has commands in the background, which end with it.
        if (session.BackgroundWork is not { HasWork: true })
        {
            session.PredictsNextMessage = PredictsNextMessages;
            // Agents read them only as a session starts. Some ACP agents cannot take one up again, and then have no ID for it.
            string instructions = AgentProjectInstructions.GetVersion(folder);
            if (
                session.ProviderOpen
                && session.InstructionsVersion != instructions
                && thread.ExternalSessionId is not null
            )
                await CloseIdleSessionAsync(session, thread.Id, cancellationToken).ConfigureAwait(false);
            session.InstructionsVersion = instructions;
        }
        bool predicts = session.PredictsNextMessage && probe.Provider.Kind == AgentProviderKind.ClaudeCode;
        var info = await _bridge
            .OpenSessionAsync(
                new AgentSessionOpenRequest(
                    thread.Id,
                    probe.Provider.Kind,
                    executable,
                    folder,
                    thread.PermissionMode,
                    mcpServers,
                    probe.Provider.Arguments,
                    GetEnvironment(probe),
                    probe.Provider.PermissionModes,
                    thread.Model,
                    thread.ExternalSessionId,
                    thread.ReasoningEffort,
                    thread.ForkFrom,
                    predicts
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
        session.ProviderOpen = true;
        if (info.IsNewSession)
            ForgetBackgroundWork(session, thread.Id);
        Volatile.Write(ref session.LastUsed, Interlocked.Increment(ref _lastUsedSequence));
        await CloseLeastRecentlyUsedSessionsAsync(cancellationToken, session).ConfigureAwait(false);
        return info;
    }

    private async Task TrimIdleSessionsAsync(Guid threadId)
    {
        if (!TryBeginTrim(out var cancellationToken))
            return;
        try
        {
            await CloseLeastRecentlyUsedSessionsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not trim the idle agent sessions after thread {ThreadId} finished.", threadId);
        }
        finally
        {
            EndTrim();
        }
    }

    private async Task CloseLeastRecentlyUsedSessionsAsync(
        CancellationToken cancellationToken,
        Session? openingSession = null
    )
    {
        var idle = _sessions
            .ToArray()
            .Where(pair =>
                pair.Value is { ProviderOpen: true } session
                && (
                    (session.Active is null && session.BackgroundWork is not { HasWork: true })
                    || ReferenceEquals(session, openingSession)
                )
            )
            .OrderByDescending(pair => ReferenceEquals(pair.Value, openingSession))
            .ThenByDescending(pair => Volatile.Read(ref pair.Value.LastUsed))
            .Skip(MaxIdleProviderSessions)
            .ToArray();
        foreach (var (threadId, session) in idle)
            await TryCloseIdleSessionAsync(threadId, session, withWork: false, cancellationToken).ConfigureAwait(false);
    }

    // Closes the provider sessions of a project's threads that run no turn, with the commands in their background. Each has
    // a process that works in the project's folder, which Windows keeps from being renamed or deleted meanwhile. A later
    // turn resumes the session.
    public Task CloseSessionsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        return Task.WhenAll(
            _sessions
                .ToArray()
                .Where(pair => IsSamePath(pair.Value.ProjectPath, path))
                .Select(pair => TryCloseIdleSessionAsync(pair.Key, pair.Value, withWork: true, cancellationToken))
        );
    }

    // Closes one thread's session so, once its running turn has ended.
    public async Task CloseSessionAsync(
        string projectPath,
        Guid threadId,
        CancellationToken cancellationToken = default
    )
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        // The thread may already go on where its project moved to.
        if (!_sessions.TryGetValue(threadId, out var session) || !IsSamePath(session.ProjectPath, path))
            return;
        if (session.Active is { } turn)
            await turn.Completed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        await TryCloseIdleSessionAsync(threadId, session, withWork: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryCloseIdleSessionAsync(
        Guid threadId,
        Session session,
        bool withWork,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource closing;
        while (true)
        {
            lock (session.Sync)
            {
                if (
                    session is not { ProviderOpen: true, Active: null }
                    || (!withWork && session.BackgroundWork is { HasWork: true })
                )
                    return;
                if (session.Gate.Wait(0))
                {
                    closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    session.ClosingIdle = closing;
                    break;
                }
            }
            if (!withWork)
                return;
            // Without a turn, something short holds the gate, such as a change of the model.
            await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            session.Gate.Release();
        }
        try
        {
            await CloseIdleSessionAsync(session, threadId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not close the idle agent session of thread {ThreadId}.", threadId);
        }
        finally
        {
            lock (session.Sync)
            {
                session.ClosingIdle = null;
                session.Gate.Release();
                closing.TrySetResult();
            }
        }
    }

    private async Task<AgentThreadMetadata> RecoverMissingSessionAsync(
        Session session,
        string projectPath,
        Guid threadId,
        ActiveTurn turn,
        CancellationToken cancellationToken
    )
    {
        await FlushTimelineAsync().ConfigureAwait(false);
        await CloseIdleSessionAsync(session, threadId, cancellationToken).ConfigureAwait(false);
        var notice = new AgentErrorNotice(threadId, turn.Id, DateTimeOffset.UtcNow, AgentStrings.SessionResetNotice);
        var updated = await StoreAndPublishAsync(
                () => _store.ResetContextAsync(projectPath, notice, restorePreviousMessages: true, cancellationToken),
                notice,
                turn
            )
            .ConfigureAwait(false);
        turn.SkipNextUserMessage = turn.UserMessageRecorded;
        return updated;
    }

    // The conversation for a session that has none of it: the first message, and the last ones as far as the budget goes. It
    // is about 6,000 tokens of English, and up to 24,000 of a language such as Japanese.
    private async Task<IReadOnlyList<AgentConversationMessage>?> ReadPreviousMessagesAsync(
        string projectPath,
        Guid threadId,
        CancellationToken cancellationToken,
        Guid? excludeTurnId = null,
        int messageCharacterLimit = 2_000,
        int budget = 24_000
    )
    {
        var timeline = await _store.ReadTimelineAsync(projectPath, threadId, cancellationToken).ConfigureAwait(false);
        var messages = new List<AgentConversationMessage>();
        AgentUserMessage? firstUser = null;
        for (int i = timeline.Count - 1; i >= 0 && timeline[i] is not AgentContextCleared; i--)
        {
            if (excludeTurnId is { } excluded && timeline[i].TurnId == excluded)
                continue;
            if (timeline[i] is AgentUserMessage userMessage && !string.IsNullOrWhiteSpace(userMessage.Text))
                firstUser = userMessage;
            if (budget <= 0)
                continue;
            var (role, text) = timeline[i] switch
            {
                AgentUserMessage user => ("user", TextOf(user)),
                AgentAssistantMessageCompleted { ParentToolCallId: null } assistant => ("assistant", assistant.Text),
                _ => ("", ""),
            };
            if (string.IsNullOrWhiteSpace(text))
                continue;

            text = AgentThreadStore.Truncate(text, messageCharacterLimit);
            budget -= text.Length;
            if (budget >= 0)
                messages.Add(new AgentConversationMessage(role, text));
        }
        messages.Reverse();
        if (firstUser is not null)
        {
            var firstMessage = new AgentConversationMessage(
                "user",
                AgentThreadStore.Truncate(TextOf(firstUser), messageCharacterLimit)
            );
            if (!messages.Contains(firstMessage))
                messages.Insert(0, firstMessage);
        }
        return messages.Count == 0 ? null : messages;

        static string TextOf(AgentUserMessage user) =>
            user.Notes is { Count: > 0 } notes
                ? string.Join('\n', notes.Select(note => $"- {note.Describe()}").Prepend(user.Text))
                : user.Text;
    }

    public async Task CancelTurnAsync(Guid threadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_sessions.TryGetValue(threadId, out var session) || session.Active is not { } turn)
            return;
        try
        {
            await turn.Cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The turn completed before it could be cancelled.
        }
        await turn.Completed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SteerTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (
            !_sessions.TryGetValue(request.ThreadId, out var session)
            || session.Active is not { } turn
            || turn.Id != request.TurnId
            || turn.Token.IsCancellationRequested
        )
            return false;

        var ready = await Task.WhenAny(turn.Started.Task, turn.Completed.Task)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (ready != turn.Started.Task || session.Active != turn || turn.Token.IsCancellationRequested)
            return false;

        bool steered = await _bridge.SteerTurnAsync(request, cancellationToken).ConfigureAwait(false);
        if (steered)
        {
            turn.AcceptedSteers.Enqueue(request);
            await FlushTimelineAsync().ConfigureAwait(false);
        }
        return steered;
    }

    private static AgentTurnRequest MergeAcceptedSteers(AgentTurnRequest request, ActiveTurn turn)
    {
        AgentTurnRequest[] steers = [.. turn.AcceptedSteers];
        if (steers.Length == 0)
            return request;

        var texts = new List<string>(steers.Length + 1);
        if (!string.IsNullOrWhiteSpace(request.Text))
            texts.Add(request.Text);
        foreach (AgentTurnRequest steer in steers)
        {
            if (!string.IsNullOrWhiteSpace(steer.Text))
                texts.Add(steer.Text);
        }

        AgentContextSnapshot? context = request.Context;
        bool? includeSceneContext = request.IncludeSceneContext;
        List<AgentAttachedFile>? contextAttachedFiles = context?.AttachedFiles is { Count: > 0 }
            ? [.. context.AttachedFiles]
            : null;
        List<AgentContextMention>? contextMentions = context?.Mentions is { Count: > 0 } ? [.. context.Mentions] : null;
        // A steer with a scene snapshot is a fresher view of the scene's outside edits and replaces
        // them, including clearing an obsolete warning. A steer without one captured no scene state,
        // so it leaves the earlier values alone.
        IReadOnlyList<AgentManualEditSummary>? editsSinceLastTurn = context?.EditsSinceLastTurn;
        int? undoneSelfEditsCount = context?.UndoneSelfEditsCount;

        foreach (AgentTurnRequest steer in steers)
        {
            if (steer.Context is { } steerContext)
            {
                context = steerContext;
                AddMissing(ref contextAttachedFiles, steerContext.AttachedFiles);
                AddMissing(ref contextMentions, steerContext.Mentions);
                if (steerContext.SceneId is not null)
                {
                    editsSinceLastTurn = steerContext.EditsSinceLastTurn;
                    undoneSelfEditsCount = steerContext.UndoneSelfEditsCount;
                }
                else
                {
                    editsSinceLastTurn = steerContext.EditsSinceLastTurn ?? editsSinceLastTurn;
                    undoneSelfEditsCount = steerContext.UndoneSelfEditsCount ?? undoneSelfEditsCount;
                }
            }
            if (steer.IncludeSceneContext is true)
                includeSceneContext = true;
            else
                includeSceneContext ??= steer.IncludeSceneContext;
        }

        if (context is not null)
        {
            // The merged values are the newest view; writing them even when null keeps an obsolete
            // warning from surviving a fresher scene snapshot.
            context = context with
            {
                AttachedFiles = contextAttachedFiles ?? context.AttachedFiles,
                Mentions = contextMentions ?? context.Mentions,
                EditsSinceLastTurn = editsSinceLastTurn,
                UndoneSelfEditsCount = undoneSelfEditsCount,
            };
        }

        return request with
        {
            Text = string.Join("\n\n", texts),
            Context = context,
            Attachments = Concat(request.Attachments, steers, static steer => steer.Attachments),
            Mentions = Concat(request.Mentions, steers, static steer => steer.Mentions),
            Notes = Concat(request.Notes, steers, static steer => steer.Notes),
            BundledSkills = Concat(request.BundledSkills, steers, static steer => steer.BundledSkills),
            ProviderSkills = Concat(request.ProviderSkills, steers, static steer => steer.ProviderSkills),
            IncludeSceneContext = includeSceneContext,
        };

        static List<T>? Concat<T>(
            IReadOnlyList<T>? first,
            AgentTurnRequest[] steers,
            Func<AgentTurnRequest, IReadOnlyList<T>?> select
        )
        {
            List<T>? all = first is { Count: > 0 } ? [.. first] : null;
            foreach (AgentTurnRequest steer in steers)
            {
                if (select(steer) is { Count: > 0 } items)
                    (all ??= []).AddRange(items);
            }
            return all;
        }

        static void AddMissing<T>(ref List<T>? list, IReadOnlyList<T>? items)
        {
            if (items is not { Count: > 0 })
                return;
            list ??= [];
            foreach (T item in items)
            {
                if (!list.Contains(item))
                    list.Add(item);
            }
        }
    }

    public Task<AgentBackgroundStopResult> StopBackgroundTaskAsync(
        Guid threadId,
        Guid turnId,
        string toolCallId,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_sessions.TryGetValue(threadId, out var session))
            return Task.FromResult(AgentBackgroundStopResult.Unavailable);
        bool runs = session.Active is { } turn && turn.Id == turnId && !turn.Token.IsCancellationRequested;
        // It goes on after its turn, which has ended or is about to.
        bool goesOn =
            session.BackgroundWork is { } work
            && work.Running.Any(call => call.TurnId == turnId && call.ToolCallId == toolCallId);
        return runs || goesOn
            ? _bridge.StopBackgroundTaskAsync(threadId, turnId, toolCallId, cancellationToken)
            : Task.FromResult(AgentBackgroundStopResult.Unavailable);
    }

    private async Task<AgentPermissionDecision> DecidePermissionAsync(
        AgentPermissionRequest request,
        CancellationToken cancellationToken
    )
    {
        if (
            !_sessions.TryGetValue(request.ThreadId, out var session)
            || session.Active is not { } turn
            || turn.Id != request.TurnId
        )
            return AgentPermissionDecision.RejectOnce;

        if (turn.Mode == AgentPermissionMode.FullAccess)
            return AgentPermissionDecision.AllowOnce;

        var key = (request.McpServerName, request.ToolName, request.Description);
        if (session.RememberedDecisions.TryGetValue(key, out var remembered))
            return remembered;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turn.Token);
        // Registered before anything is awaited, so a phone that has seen the request can answer it.
        var pending = new PendingAnswer(request, answer =>
            turn.Callbacks.PermissionAnsweredElsewhere?.Invoke(request, (AgentPermissionDecision)answer)
        );
        turn.PendingAnswers[request.RequestId] = pending;
        try
        {
            await FlushTimelineAsync().ConfigureAwait(false);
            turn.PresentedPermissions.TryAdd(request.RequestId, 0);
            var decision = await WaitForUserAsync(session, request.ThreadId, turn, () =>
                    WaitForFirstAnswerAsync(pending, token => turn.Callbacks.Permission(request, token), linked.Token)
                )
                .ConfigureAwait(false);
            if (decision is AgentPermissionDecision.AllowAlways or AgentPermissionDecision.RejectAlways)
                session.RememberedDecisions[key] = decision;
            return decision;
        }
        finally
        {
            turn.PendingAnswers.TryRemove(new KeyValuePair<string, PendingAnswer>(request.RequestId, pending));
        }
    }

    private async Task<IReadOnlyDictionary<string, string[]>> AnswerQuestionAsync(
        AgentUserQuestionRequest request,
        CancellationToken cancellationToken
    )
    {
        if (
            !_sessions.TryGetValue(request.ThreadId, out var session)
            || session.Active is not { } turn
            || turn.Id != request.TurnId
        )
            return new Dictionary<string, string[]>();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turn.Token);
        var pending = new PendingAnswer(request, answer =>
            turn.Callbacks.QuestionAnsweredElsewhere?.Invoke(request, (IReadOnlyDictionary<string, string[]>)answer)
        );
        turn.PendingAnswers[request.RequestId] = pending;
        try
        {
            await FlushTimelineAsync().ConfigureAwait(false);
            return await WaitForUserAsync(session, request.ThreadId, turn, () =>
                    WaitForFirstAnswerAsync(pending, token => turn.Callbacks.Question(request, token), linked.Token)
                )
                .ConfigureAwait(false);
        }
        finally
        {
            turn.PendingAnswers.TryRemove(new KeyValuePair<string, PendingAnswer>(request.RequestId, pending));
        }
    }
}
