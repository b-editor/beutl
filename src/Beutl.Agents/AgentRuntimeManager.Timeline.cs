using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

public sealed partial class AgentRuntimeManager
{
    private void EnqueueEvent(AgentTimelineEvent entry) => _timeline.Writer.TryWrite(new(entry, null, Stopwatch.GetTimestamp()));

    private Task FlushTimelineAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _timeline.Writer.TryWrite(new(null, completion)) ? completion.Task : _timelineReader;
    }

    private async Task ReadTimelineAsync()
    {
        await foreach (var item in _timeline.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (item.Action is { } action)
            {
                try
                {
                    await action().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "An agent timeline action failed.");
                }
                continue;
            }
            if (item.Entry is AgentComposerSuggestionsChanged suggestions)
            {
                try
                {
                    ComposerSuggestionsChanged?.Invoke(suggestions);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "An agent composer suggestions consumer failed.");
                }
                continue;
            }
            if (item.Entry is AgentAuthStatusChanged auth)
            {
                if (_sessions.TryGetValue(auth.ThreadId, out var source))
                    SetAuthState(source, auth.State);
                continue;
            }
            if (item.Entry is AgentUsageLimitsChanged limits)
            {
                if (_sessions.TryGetValue(limits.ThreadId, out var reporter) && reporter.ProviderId is { } providerId)
                    SetUsageLimits(providerId, limits.Limits);
                continue;
            }
            if (item.Entry is AgentSessionTitleChanged named)
            {
                await TakeSessionTitleAsync(named).ConfigureAwait(false);
                continue;
            }
            if (item.Entry is AgentNextMessagePredicted predicted)
            {
                // Once another turn has begun, it is too late.
                if (_sessions.TryGetValue(predicted.ThreadId, out var answered)
                    && (answered.Active is not { } next || next.Id == predicted.TurnId))
                {
                    answered.Prediction = predicted;
                    RaiseBackgroundEvent(answered.ProjectPath, predicted);
                    NotifyObservers(predicted);
                }
                continue;
            }
            if (item.Entry is AgentBackgroundWorkChanged work)
            {
                if (_sessions.TryGetValue(work.ThreadId, out var owner))
                {
                    owner.BackgroundWork = work;
                    RaiseBackgroundEvent(owner.ProjectPath, work);
                    NotifyObservers(work);
                    // The session was kept for its work, and may now be one idle session too many.
                    if (!work.HasWork && owner.Active is null)
                        _ = TrimIdleSessionsAsync(work.ThreadId);
                }
                continue;
            }
            if (item.Entry is { } entry && _sessions.TryGetValue(entry.ThreadId, out var session))
            {
                if (entry is AgentSessionStateChanged { State: AgentSessionState.Closed })
                    SetAuthState(session, AgentAuthState.Unknown);
                var turn = session.Active;
                if (entry is AgentTurnStarted)
                    session.Prediction = null;
                if (turn is not null && turn.Id == entry.TurnId)
                {
                    if (entry is AgentTurnStarted)
                    {
                        if (turn.TurnStartedRecorded)
                        {
                            item.Completion?.TrySetResult();
                            continue;
                        }
                        turn.TurnStartedRecorded = true;
                    }
                    else if (entry is AgentUserMessage)
                    {
                        if (turn.SkipNextUserMessage)
                        {
                            turn.SkipNextUserMessage = false;
                            item.Completion?.TrySetResult();
                            continue;
                        }
                        turn.UserMessageRecorded = true;
                    }
                    else if (entry is AgentTurnFailed failed && turn.CanRecoverMissingSession(failed.Error))
                    {
                        turn.SuppressedMissingSessionError = failed.Error;
                        item.Completion?.TrySetResult();
                        continue;
                    }

                    entry = ApplyTurnEvent(turn, entry, item.ReceivedTimestamp);
                }
                try
                {
                    await _store.AppendAsync(session.ProjectPath, entry).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (turn != null)
                        turn.PersistenceError ??= ex;
                    _logger.LogError(ex, "Could not persist agent timeline for {ThreadId}.", entry.ThreadId);
                }
                PublishTimeline(entry, turn);
                if (entry.TurnId is { } origin && turn?.Id != origin)
                    RaiseBackgroundEvent(session.ProjectPath, entry);
                if (entry is AgentTurnCompleted or AgentTurnFailed or AgentTurnCancelled && entry.TurnId is { } ended)
                    await CompactTurnAsync(session.ProjectPath, entry.ThreadId, ended).ConfigureAwait(false);
            }
            item.Completion?.TrySetResult();
        }
    }

    private void RaiseBackgroundEvent(string projectPath, AgentTimelineEvent entry)
    {
        try
        {
            BackgroundEventReceived?.Invoke(projectPath, entry);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An agent background event consumer failed.");
        }
    }

    private async Task CompactTurnAsync(string projectPath, Guid threadId, Guid turnId)
    {
        try
        {
            await _store.CompactTurnAsync(projectPath, threadId, turnId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The transcript is whole without it; the turn just keeps its deltas.
            _logger.LogWarning(ex, "Could not compact the transcript of agent thread {ThreadId}.", threadId);
        }
    }

    private static AgentTimelineEvent ApplyTurnEvent(ActiveTurn turn, AgentTimelineEvent entry, long receivedTimestamp)
    {
        switch (entry)
        {
            case AgentTurnStarted:
                turn.Started.TrySetResult();
                return entry;
            case AgentAssistantTextDelta
                or AgentAssistantMessageCompleted
                or AgentReasoningDelta
                or AgentPlanUpdated
                or AgentPlanRemoved
                or AgentToolCallStarted
                or AgentToolCallUpdated
                or AgentToolCallCompleted:
                turn.HasAssistantActivity = true;
                return entry;
            case AgentTurnUsageUpdated usage:
                turn.InputTokens = usage.InputTokens ?? turn.InputTokens;
                turn.OutputTokens = usage.OutputTokens ?? turn.OutputTokens;
                turn.CachedInputTokens = usage.CachedInputTokens ?? turn.CachedInputTokens;
                turn.Model = usage.Model ?? turn.Model;
                return entry;
            case AgentContextUsageUpdated context:
                turn.ContextUsage = context.Usage;
                return entry;
            case AgentPermissionResolved decision:
                return decision with { WasPresented = turn.PresentedPermissions.TryRemove(decision.RequestId, out _) };
            case AgentTurnCompleted completed:
                turn.TerminalEventReceived = true;
                return completed with
                {
                    DurationMs = completed.DurationMs
                        ?? (long)Stopwatch.GetElapsedTime(turn.StartTimestamp, receivedTimestamp).TotalMilliseconds,
                    InputTokens = completed.InputTokens ?? turn.InputTokens,
                    OutputTokens = completed.OutputTokens ?? turn.OutputTokens,
                    CachedInputTokens = completed.CachedInputTokens ?? turn.CachedInputTokens,
                    Model = completed.Model ?? turn.Model,
                    ContextUsage = completed.ContextUsage ?? turn.ContextUsage
                };
            case AgentTurnFailed or AgentTurnCancelled:
                turn.TerminalEventReceived = true;
                return entry;
            default:
                return entry;
        }
    }

    // Stores an event outside the stream of runtime events and publishes it in order with observers beginning to watch,
    // so an observer gets it once: in its stored events or live.
    private Task<T> StoreAndPublishAsync<T>(Func<Task<T>> store, AgentTimelineEvent entry, ActiveTurn? turn)
        => InTimelineAsync(async () =>
        {
            T result = await store().ConfigureAwait(false);
            PublishTimeline(entry, turn);
            return result;
        });

    private static async Task<bool> StoreAsync(Task store)
    {
        await store.ConfigureAwait(false);
        return true;
    }

    private void PublishTimeline(AgentTimelineEvent entry, ActiveTurn? turn)
    {
        NotifyObservers(entry);
        if (turn is null || (entry.TurnId is not null && turn.Id != entry.TurnId))
            return;
        try
        {
            turn.Callbacks.Timeline(entry);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An agent timeline consumer failed.");
        }
    }
}
