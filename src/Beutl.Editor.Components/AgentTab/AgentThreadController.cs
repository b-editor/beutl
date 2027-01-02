using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Logging;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab;

// The project owns this state. Dispatcher affinity serializes changes for all subscribers.
internal sealed partial class AgentThreadController : AgentBindable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentThreadController>();
    private readonly IAgentWorkspaceHost _host;
    private readonly AgentProjectThreadSessions _project;
    private readonly ObservableCollection<AgentQueuedMessage> _queue = [];
    // An event without a turn is about what goes on in the background.
    private readonly ConcurrentQueue<(ActiveTurn? Turn, AgentTimelineEvent Entry)> _pendingTimeline = new();
    private readonly AgentThreadTimeline _transcript;
    // Runs while a message waits for its time (AgentQueuedMessage.SendAt). It looks at the clock now and then, as a timer set
    // for that time would stand still while the computer sleeps.
    private readonly DispatcherTimer _schedule = new(DispatcherPriority.Background, Dispatcher.UIThread) { Interval = TimeSpan.FromSeconds(5) };
    private int _drainScheduled;
    private bool _loadingTimeline;
    private bool _restoringTranscript;
    private readonly List<AgentUiSurfaceStateChanged> _pendingSurfaceStates = [];
    private readonly List<AgentTimelineEvent> _pendingBackgroundEvents = [];
    // What waits for the transcript, while anything does.
    private TaskCompletionSource? _transcriptReady;
    private Task? _loading;
    private Task? _run;
    private ActiveTurn? _active;
    // What the last message ran with, which the agent goes on with by itself after a command in the background.
    private (AgentProviderDescriptor Provider, object? Scene)? _lastRun;
    // A rename has closed the editor of that scene since.
    private bool _lastRunKeepsScene;
    // The agent of the thread, and a turn of it that somebody else has started and nobody here goes along with yet.
    private string? _providerId;
    private Guid? _turnElsewhere;
    private bool _configuring;
    private bool _closed;
    private string _title = AgentStrings.Title;

    public AgentThreadController(IAgentWorkspaceHost host, AgentProjectThreadSessions project, Guid threadId)
    {
        _host = host;
        _project = project;
        _transcript = new AgentThreadTimeline(StopBackgroundTaskAsync, host.GetWorkingDirectory(project.ProjectPath), project.MovedFiles);
        ThreadId = threadId;
        QueuedMessages = new(_queue);
        PendingPermissions = new(_permissions);
        host.Runtime.BackgroundEventReceived += OnBackgroundEvent;
        host.Runtime.ThreadNamed += OnThreadNamed;
        host.Runtime.TurnStartedElsewhere += OnTurnStartedElsewhere;
        _schedule.Tick += (_, _) => SendScheduled();
    }

    public Guid ThreadId { get; }
    public AgentThreadTimeline Transcript => _transcript;
    public ReadOnlyObservableCollection<AgentTimelineItemViewModel> Timeline => _transcript.Items;
    public ReadOnlyObservableCollection<AgentQueuedMessage> QueuedMessages { get; }
    public IReadOnlyList<string> PromptHistory { get; private set; } = [];
    public Guid? ActiveTurnId => _active?.Id;
    public bool IsRunning => _active is not null;
    // Whether the thread has a turn already, or a message that waits to start it.
    public bool HasTurn(Guid turnId) => ActiveTurnId == turnId || _queue.Any(message => message.TurnId == turnId) || Timeline.Any(item => item.TurnId == turnId);
    public bool IsSteering => _active?.Steering is not null;
    public bool IsStopping => _active?.StopRequested == true;

    // The provider has ended the turn, which the run follows a moment later.
    public bool HasTurnEnded => _active?.Ended == true;
    public bool CanConfigure => !_closed && !_configuring && !IsRunning;
    public bool CanSubmit => !_closed && !_configuring && !_project.Lifetime.IsCancellationRequested;
    public bool CanManageQueue => CanSubmit && !IsSteering;
    public bool HasScheduledMessages => _queue.Any(message => message.SendAt is not null);
    public bool HasBackgroundWork => _host.Runtime.GetBackgroundWork(ThreadId) is not null;
    public string? PredictedMessage => _host.Runtime.GetPredictedMessage(ThreadId);
    public bool IsIdle => _active is null && _run is not { IsCompleted: false } && _queue.Count == 0 && !_configuring && !NeedsAttention
        && !HasBackgroundWork;
    public AgentDiagnostic? Diagnostic { get; private set => Set(ref field, value); }
    // The message that went back to the queue because Node.js, which every agent needs, could not be downloaded.
    public AgentQueuedMessage? MessageWithoutNode { get; private set; }
    public void UpdateTitle(string title) => _title = title;
    private bool IsTranscriptChanging => _loadingTimeline || _restoringTranscript;

    private void OnThreadNamed(string projectPath, AgentThreadMetadata thread)
    {
        if (thread.Id != ThreadId)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed)
                _project.PublishMetadata(thread);
        });
    }

    public Task LoadAsync(AgentThreadMetadata thread, CancellationToken cancellationToken)
    {
        if (_loading is null || _loading.IsCanceled || _loading.IsFaulted)
            _loading = LoadCoreAsync(thread);
        return _loading.WaitAsync(cancellationToken);
    }

    private async Task LoadCoreAsync(AgentThreadMetadata thread)
    {
        _loadingTimeline = true;
        try
        {
            UpdateTitle(thread.Title);
            _providerId = thread.ProviderId;
            var entries = await _host.Runtime.LoadTimelineAsync(_project.ProjectPath, ThreadId, _project.Lifetime);
            var draft = await _project.LoadDraftAsync(ThreadId, _project.Lifetime);
            _project.Lifetime.ThrowIfCancellationRequested();
            PromptHistory = draft.History;
            if (PromptHistory.Count == 0 && ExtractPromptHistory(entries) is { Count: > 0 } history)
            {
                // A fork has no saved prompt history yet; take it from the copied transcript.
                PromptHistory = history;
                _project.SeedHistory(ThreadId, history);
            }
            IReadOnlyList<AgentTimelineEvent> merged = await Task.Run(
                () => AgentThreadTimeline.MergeAdjacentDeltas(entries), _project.Lifetime);
            _project.Lifetime.ThrowIfCancellationRequested();
            // What goes on now is taken from the runtime, and would be undone by an earlier state that came meanwhile.
            _pendingBackgroundEvents.RemoveAll(static entry => entry is AgentBackgroundWorkChanged);
            _transcript.RestorePrepared(entries, merged, _host.Runtime.GetBackgroundWork(ThreadId));
            if (thread is { RestorePreviousMessages: true, ExternalSessionId: null, ForkFrom: null })
                _transcript.ResetContextUsage();
        }
        finally
        {
            _loadingTimeline = false;
            FlushPendingSurfaceStates();
            FlushPendingBackgroundEvents();
            CompleteTranscriptWaiters();
        }
        ContinueIfWaiting();
    }

    private static List<string> ExtractPromptHistory(IReadOnlyList<AgentTimelineEvent> entries)
    {
        var history = new List<string>();
        for (int i = entries.Count - 1; i >= 0 && history.Count < AgentDraftStore.HistoryLimit; i--)
        {
            if (entries[i] is AgentUserMessage user && AgentReviewNoteItem.PromptOf(user.Text, user.Notes) is { } prompt
                && (history.Count == 0 || history[^1] != prompt))
                history.Add(prompt);
        }
        history.Reverse();
        return history;
    }

    public bool TryBeginConfiguration()
    {
        if (!CanConfigure)
            return false;
        _configuring = true;
        PublishState();
        return true;
    }

    public void EndConfiguration()
    {
        _configuring = false;
        PublishState();
        ContinueIfWaiting();
    }

    public async Task<AgentThreadMetadata> SetModelAsync(string? model, string? effort, CancellationToken cancellationToken)
    {
        var (thread, change) = await _host.Runtime.SetModelAsync(_project.ProjectPath, ThreadId, model, effort, cancellationToken);
        if (change is not null)
            _transcript.ApplyEntry(change);
        return thread;
    }

    public async Task<AgentThreadMetadata> SetProviderAsync(
        AgentProviderDescriptor provider, string? model, CancellationToken cancellationToken)
    {
        var (thread, change) = await _host.Runtime.SetProviderAsync(_project.ProjectPath, ThreadId, provider.Id, model, null, cancellationToken);
        if (change is not null)
            _transcript.ApplyEntry(change);
        foreach (var message in _queue)
            message.SetProvider(provider);
        return thread;
    }

    // Keeps the option applied on a card in the thread, so that reopening the thread still shows it. A write failure only
    // loses the persisted copy; the card shows the choice either way.
    public Task RecordSurfaceChoiceAsync(Guid? surfaceTurnId, string toolCallId, string surfaceId, string optionId,
        CancellationToken cancellationToken)
        => RecordSurfaceStateAsync(new AgentUiSurfaceStateChanged(ThreadId, null, DateTimeOffset.UtcNow, surfaceTurnId,
            toolCallId, surfaceId, optionId), cancellationToken);

    // Keeps how the user finished a card's form, with its answers, so that reopening the thread shows them read-only.
    public Task RecordSurfaceFormAsync(AgentSurfaceItem item, AgentUiFormResult result, CancellationToken cancellationToken)
        => RecordSurfaceStateAsync(new AgentUiSurfaceStateChanged(ThreadId, null, DateTimeOffset.UtcNow, item.TurnId,
            item.ToolCallId, item.Surface.SurfaceId, null)
        {
            FormValues = result.Skipped ? null : result.Values,
            FormSkipped = result.Skipped
        }, cancellationToken);

    // Applies a card response recorded by a phone to the open thread, so its cards show the choice or answers now.
    // While the thread loads, the response waits so restoring the stored timeline does not drop it.
    public void ApplySurfaceState(AgentUiSurfaceStateChanged entry)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (IsTranscriptChanging)
        {
            _pendingSurfaceStates.Add(entry);
            return;
        }
        _transcript.ApplyEntry(entry);
    }

    // Completes once the transcript is loaded and any rewind restoration has finished, so a phone response can be
    // applied and stored after the truncation instead of being buffered only in memory.
    public Task WaitForTranscriptAsync(CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!IsTranscriptChanging)
            return Task.CompletedTask;
        _transcriptReady ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _transcriptReady.Task.WaitAsync(cancellationToken);
    }

    private void CompleteTranscriptWaiters()
    {
        TaskCompletionSource? ready = _transcriptReady;
        _transcriptReady = null;
        ready?.TrySetResult();
    }

    // A card response that arrived while the transcript was loaded or restored is applied on top of it.
    private void FlushPendingSurfaceStates()
    {
        if (_pendingSurfaceStates.Count == 0)
            return;
        AgentUiSurfaceStateChanged[] pending = [.. _pendingSurfaceStates];
        _pendingSurfaceStates.Clear();
        foreach (AgentUiSurfaceStateChanged pendingState in pending)
            _transcript.ApplyEntry(pendingState);
    }

    private async Task RecordSurfaceStateAsync(AgentUiSurfaceStateChanged entry, CancellationToken cancellationToken)
    {
        try
        {
            await _host.Runtime.RecordUiSurfaceStateAsync(_project.ProjectPath, entry, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not save the state of an agent Generative UI card.");
        }
        _transcript.ApplyEntry(entry);
    }

    public async Task<AgentThreadMetadata> ClearContextAsync(CancellationToken cancellationToken)
    {
        var (thread, marker) = await _host.Runtime.ClearContextAsync(_project.ProjectPath, ThreadId, cancellationToken);
        _transcript.ApplyEntry(marker);
        return thread;
    }

    public async Task<AgentThreadMetadata> CompactContextAsync(AgentProviderDescriptor provider, CancellationToken cancellationToken)
    {
        var callbacks = CreateCallbacks(
            entry => Dispatcher.UIThread.Post(() => _transcript.ApplyEntry(entry), DispatcherPriority.Normal));
        try
        {
            return await _host.CompactContextAsync(_project.ProjectPath, ThreadId, provider, callbacks, cancellationToken);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Normal);
        }
    }

    // keptEdits is what the turns that are left out edited, as far as the scene still holds it.
    public async Task<AgentThreadMetadata?> ForkThreadAsync(
        Guid? turnId, string title, bool includeTurn, CancellationToken cancellationToken, IReadOnlyList<string>? keptEdits = null)
    {
        if (!TryBeginConfiguration())
            return null;

        try
        {
            var thread = await _host.Runtime.ForkThreadAsync(
                _project.ProjectPath, ThreadId, turnId, title, includeTurn, cancellationToken, keptEdits);
            _project.PublishMetadata(thread);
            return thread;
        }
        finally
        {
            EndConfiguration();
        }
    }

    public async Task RewindTurnAsync(
        Guid turnId, CancellationToken cancellationToken, AgentQueuedMessage? retry = null, IReadOnlyList<string>? keptEdits = null)
    {
        if (!TryBeginConfiguration())
            return;

        _restoringTranscript = true;
        try
        {
            var (thread, entries) = await _host.Runtime.RewindTurnAsync(
                _project.ProjectPath, ThreadId, turnId, cancellationToken, keptEdits);
            // What the agent did by itself after the turn goes with it.
            foreach (Guid removed in Timeline.Select(item => item.TurnId).OfType<Guid>()
                .Except(entries.Select(entry => entry.TurnId).OfType<Guid>()))
                _host.ForgetTurn(removed);
            // It tells what became of the turn that has left.
            Diagnostic = null;
            // The rewind is already on disk. Use the project's lifetime from here, so closing the tab that asked for
            // the rewind cannot leave another tab's shared transcript showing the messages that were removed.
            IReadOnlyList<AgentTimelineEvent> merged = await Task.Run(
                () => AgentThreadTimeline.MergeAdjacentDeltas(entries), _project.Lifetime);
            _project.Lifetime.ThrowIfCancellationRequested();
            _transcript.RestorePrepared(entries, merged);
            if (thread.ForkFrom is null)
                _transcript.ResetContextUsage();
            _project.PublishMetadata(thread);
        }
        finally
        {
            _restoringTranscript = false;
            FlushPendingSurfaceStates();
            FlushPendingBackgroundEvents();
            EndConfiguration();
            CompleteTranscriptWaiters();
        }

        if (retry is not null && !cancellationToken.IsCancellationRequested)
            _ = SubmitAsync(retry);
    }

    public Task SubmitAsync(AgentQueuedMessage message)
    {
        if (!CanSubmit)
            return Task.CompletedTask;
        if (!IsRunning && !message.IsKeptForLater)
            return _run = RunQueueAsync(message);

        _queue.Add(message);
        UpdateQueue();
        return Task.CompletedTask;
    }

    // Sends the first message whose time has come. While a turn runs, the queue goes on with it afterwards.
    internal void SendScheduled()
    {
        if (CanSubmit && !IsRunning && _queue.FirstOrDefault(message => message is { SendAt: not null, IsKeptForLater: false }) is { } due)
            _run = RunQueueAsync(due);
    }

    // The messages stay in the queue, for the user to send.
    public void CancelSchedule()
    {
        foreach (var message in _queue)
            (message.SendAt, message.IsHeld) = (null, true);
        UpdateQueue();
    }

    // The messages that wait, which are not in the queue any more.
    public IReadOnlyList<AgentQueuedMessage> TakeQueue()
    {
        AgentQueuedMessage[] messages = [.. _queue];
        _queue.Clear();
        UpdateQueue();
        return messages;
    }

    public bool RemoveQueuedMessage(AgentQueuedMessage message)
    {
        if (!CanManageQueue || !_queue.Remove(message))
            return false;
        UpdateQueue();
        return true;
    }

    public void MoveQueuedMessage(AgentQueuedMessage message, int offset)
    {
        int index = _queue.IndexOf(message);
        int next = index + offset;
        if (!CanManageQueue || index < 0 || next < 0 || next >= _queue.Count)
            return;
        _queue.Move(index, next);
        UpdateQueue();
    }

    // This one takes the place of another one of the thread, whose messages go on waiting here: for the turn that runs, or else for the
    // user. When the turn that they waited for has ended meanwhile, the first one is sent as it would have been then.
    public void TakeOver(AgentThreadController before)
    {
        AgentQueuedMessage[] messages = [.. before._queue.Where(message => message.SentAs is not { } turnId || !HasTurn(turnId))];
        before._queue.Clear();
        before.UpdateQueue();
        foreach (var message in messages)
            _queue.Add(message);
        UpdateQueue();
        if (before.ActiveTurnId is { } last && CanSubmit && !IsRunning && _queue.FirstOrDefault(message => message is { IsKeptForLater: false, IsHeld: false }) is { } next
            && Timeline.OfType<AgentTurnStatsItem>().Any(item => item.TurnId == last && item.HasCompleted))
            _run = RunQueueAsync(next);
    }

    internal void ForgetEditors()
    {
        KeepScenes();
        foreach (var message in _queue)
            message.Editor = null;
        if (_active is { } turn)
            turn.Message.Editor = null;
    }

    // The project has another path now.
    internal void FollowProject() => _transcript.MoveTo(_host.GetWorkingDirectory(_project.ProjectPath));

    internal void KeepScenes()
    {
        foreach (var message in _queue)
            message.KeepScene();
        _active?.Message.KeepScene();
        _lastRunKeepsScene = _lastRun?.Scene is not null;
    }

    internal void MoveScenes(Func<string, string?> map)
    {
        foreach (var message in _queue)
            message.MoveScene(map);
        _active?.Message.MoveScene(map);
        if (_lastRun is { } last)
            _lastRun = (last.Provider, AgentQueuedMessage.MovedScene(last.Scene, map));
        _transcript.FollowMovedFiles();
    }

    internal void ResolveQueuedEditors()
    {
        foreach (var message in _queue)
            message.Editor = _project.ResolveEditor(message);
    }

    public async Task SteerAsync(AgentQueuedMessage message)
    {
        if (!CanManageQueue || IsStopping)
            return;
        message.SendAt = null;
        if (_active is not { } turn)
        {
            await SubmitAsync(message);
            return;
        }

        // The editor of its scene is back only once the project is open again.
        if (message.KeepsScene && _project.IsReopening)
            return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        turn.Steering = completion.Task;
        if (!_queue.Contains(message))
            _queue.Add(message);
        UpdateQueue();
        PublishState();
        Diagnostic = null;
        try
        {
            var request = message.CreateRequest(ThreadId, turn.Id);
            message.Editor = _project.EditorToSend(message);
            if (await _host.SteerTurnAsync(message.Editor, _project.ProjectPath, request, _project.Lifetime))
            {
                _queue.Remove(message);
                ReleaseHeldMessages();
                UpdateQueue();
            }
            else if (!turn.StopRequested && !_project.Lifetime.IsCancellationRequested)
            {
                // The provider either doesn't support steering or finished during the request.
                // Keep the promoted message until it actually starts.
                turn.Promoted = message;
                await turn.Cancellation.CancelAsync();
            }
        }
        catch (OperationCanceledException) when (_project.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not steer agent thread {ThreadId}.", ThreadId);
            Diagnostic = AgentDiagnosticClassifier.FromFailure(AgentStrings.SteerFailed, turn.Message.Provider);
        }
        finally
        {
            turn.Steering = null;
            completion.TrySetResult();
            PublishState();
        }
    }

    // Goes on with what the agent does by itself, such as answering the end of a command in the background. While a turn
    // runs there is nothing to do: the run looks for it when it ends.
    private void ContinueIfWaiting()
    {
        // A turn shows below the ones before it.
        if (CanSubmit && !IsRunning && !IsTranscriptChanging && WaitingContinuation() is { } continuation)
            _run = RunQueueAsync(continuation);
    }

    private AgentQueuedMessage? WaitingContinuation()
    {
        if (_closed || _project.IsLeaving || _project.HasSessionBeforeRename(ThreadId) || _project.Lifetime.IsCancellationRequested)
            return null;
        if (_turnElsewhere is { } turnId && _host.GetProviders().FirstOrDefault(provider => provider.Id == _providerId) is { } own)
        {
            _turnElsewhere = null;
            return AgentQueuedMessage.Continuation(_project.NewestEditor, own, turnId);
        }
        if (_lastRun is not { } last || _host.Runtime.GetBackgroundWork(ThreadId) is not { WaitsForTurn: true })
            return null;
        return _lastRunKeepsScene && last.Scene is { } scene
            ? AgentQueuedMessage.ContinuationIn(scene, last.Provider)
            : AgentQueuedMessage.Continuation(_project.EditorOf(last.Scene), last.Provider);
    }

    private void OnTurnStartedElsewhere(string projectPath, Guid threadId, Guid turnId)
    {
        if (threadId != ThreadId)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            _turnElsewhere = turnId;
            ContinueIfWaiting();
        });
    }

    public Task StopAsync() => StopAsync(reason: null);

    // reason, when given, is left in the thread under the stopped turn, so that the user finds out why it stopped.
    public Task StopAsync(string? reason)
    {
        if (_active is not { StopRequested: false } turn)
            return Task.CompletedTask;
        turn.StopRequested = true;
        turn.StopReason = reason;
        PublishState();
        return turn.Cancellation.CancelAsync();
    }

    // As above, and ends once the turn has: a message that the agent did not get is in the queue again by then.
    public async Task StopAndWaitAsync(string? reason)
    {
        Task? run = _run;
        await StopAsync(reason);
        if (run is not null)
            await run;
    }

    // The user has sent something, so the queue goes on after it.
    private void ReleaseHeldMessages()
    {
        foreach (var waiting in _queue)
            waiting.IsHeld = false;
    }

    private async Task StopBackgroundTaskAsync(AgentToolItem item)
    {
        // The turn that made the call, or null once it has ended and left the command in the background.
        ActiveTurn? turn = _active is { StopRequested: false } active && active.Id == item.TurnId ? active : null;
        if (item.TurnId is not { } turnId || !item.IsInProgress || (turn is null && !_transcript.IsInBackground(item)))
            return;
        var token = turn?.Cancellation.Token ?? _project.Lifetime;
        try
        {
            var result = await _host.Runtime.StopBackgroundTaskAsync(ThreadId, turnId, item.ToolCallId, token);
            if (result == AgentBackgroundStopResult.Unsupported && turn is not null && _active == turn && item.IsInProgress)
                await StopAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not stop background work in agent thread {ThreadId}.", ThreadId);
            if (_lastRun is { } last)
                Diagnostic = AgentDiagnosticClassifier.FromFailure(AgentStrings.StopBackgroundTaskFailed, last.Provider);
        }
    }

    private async Task RunQueueAsync(AgentQueuedMessage first)
    {
        for (AgentQueuedMessage? next = first; next is not null;)
        {
            var message = next;
            // Once: one that cannot be sent now goes back into the queue, and waits there for the user.
            message.SendAt = null;
            message.Editor = _project.ResolveEditor(message);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_project.Lifetime);
            using var liveStatusTick = DispatcherTimer.Run(() =>
            {
                _transcript.RefreshLiveStatus();
                return true;
            }, TimeSpan.FromSeconds(1));
            var turn = new ActiveTurn(cancellation, message);
            _active = turn;
            _project.TrackSession(_host.Runtime, ThreadId);
            Diagnostic = null;
            MessageWithoutNode = null;
            if (!message.IsContinuation)
            {
                _lastRun = (message.Provider, message.Scene);
                _lastRunKeepsScene = message.KeepsScene;
                _queue.Remove(message);
                ReleaseHeldMessages();
                UpdateQueue();
                _transcript.ShowSending(message.CreateRequest(ThreadId, turn.Id));
            }
            PublishState();

            AgentTurnSummary? outcome = null;
            Exception? failure = null;
            try
            {
                var callbacks = CreateCallbacks(entry => EnqueueTimeline(turn, entry));
                // The tabs of the project come back one by one while it opens again.
                while (_project.IsReopening)
                {
                    await _project.Reopened.WaitAsync(cancellation.Token);
                    if (_project.IsLeaving)
                        await StopAsync();
                    cancellation.Token.ThrowIfCancellationRequested();
                }
                message.Editor = _project.EditorToSend(message);
                // Its files can have moved while it waited.
                var request = message.CreateRequest(ThreadId, turn.Id);
                outcome = await _host.RunTurnAsync(message.Editor, _project.ProjectPath, message.Provider,
                    request, callbacks, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // The runtime posts timeline events before returning. Drain those posts before
            // allowing another turn to take over the controller.
            await Dispatcher.UIThread.InvokeAsync(DrainPendingTimeline, DispatcherPriority.Normal);
            if (turn.Steering is { } steering)
                await steering;
            // The runtime takes no turn under the new name until the session of the old one has closed.
            if (_project.HasSessionBeforeRename(ThreadId))
            {
                await _project.EndSessionBeforeRenameAsync(ThreadId);
                DrainPendingTimeline();
                if (turn.Steering is { } late)
                    await late;
            }
            FinishInteractions();

            next = CompleteTurn(turn, outcome, failure);
            // It had nothing left to go on with, so looking for more would find the same.
            if (next is null && (turn.HasStarted || !message.IsContinuation))
                next = WaitingContinuation();
        }
        _active = null;
        _run = null;
        PublishState();
        _project.ReleaseIfIdle(ThreadId);
    }

    private AgentQueuedMessage? CompleteTurn(ActiveTurn turn, AgentTurnSummary? outcome, Exception? failure)
    {
        var notices = Timeline.OfType<AgentNoticeItem>().Where(item => item.TurnId == turn.Id);
        if (failure is AgentNodeException)
        {
            // The tab says what is wrong, above the queue that the message goes back to.
            MessageWithoutNode = turn.Message;
        }
        else if (failure is not null && !notices.Any(item => item.Message == failure.Message))
        {
            s_logger.LogWarning(failure, "Agent thread {ThreadId} could not complete a turn.", ThreadId);
            Diagnostic = AgentDiagnosticClassifier.FromFailure(failure.Message, turn.Message.Provider);
        }
        else if (outcome is { Status: AgentTurnStatus.Failed } && !notices.Any(item => item.Severity == FAInfoBarSeverity.Error))
        {
            string error = outcome.Error ?? AgentStrings.TurnFailed;
            Diagnostic = AgentDiagnosticClassifier.FromFailure(error, turn.Message.Provider);
            _transcript.AddNotice(turn.Id, error, FAInfoBarSeverity.Error);
        }

        if (!turn.StopRequested && !_project.Lifetime.IsCancellationRequested && (turn.HasStarted || !turn.Message.IsContinuation))
        {
            if (failure is not null || outcome is { Status: AgentTurnStatus.Failed })
                NotifyTurnFinished(turn, DateTimeOffset.UtcNow, AgentThreadNotificationKind.Failed);
            else if (outcome is { Status: AgentTurnStatus.Completed })
                NotifyTurnFinished(turn, DateTimeOffset.UtcNow, AgentThreadNotificationKind.Completed);
        }

        if (turn.StopReason is { } reason)
            RecordStopReason(reason);

        if (!turn.PromptPublished && !turn.Message.IsContinuation)
        {
            _transcript.TakeBackSending();
            turn.Message.SentAs = turn.Id;
            turn.Message.Editor = _project.ResolveEditor(turn.Message);
            _queue.Insert(0, turn.Message);
            UpdateQueue();
        }

        if (!turn.StopRequested && !_project.Lifetime.IsCancellationRequested)
        {
            if (turn.Promoted is { } promoted)
                return promoted;
            if (outcome is { Status: AgentTurnStatus.Completed } && failure is null && (turn.PromptPublished || turn.Message.IsContinuation))
                return _queue.FirstOrDefault(message => message is { IsKeptForLater: false, IsHeld: false });
        }

        foreach (var message in _queue)
            message.IsHeld = true;
        return null;
    }

    // Written after the runtime has written the stopped turn, so the thread shows the reason under it when it loads again,
    // as it does when the turn's project closed with the tab that showed it. It belongs to no turn: a finished turn folds
    // its own entries away, and the reason has to stay in sight.
    private void RecordStopReason(string reason)
    {
        _transcript.AddNotice(null, reason, FAInfoBarSeverity.Warning);
        var notice = new AgentErrorNotice(ThreadId, null, DateTimeOffset.UtcNow, reason);
        _project.TrackMetadataWork(_host.Runtime.RecordNoticeAsync(_project.ProjectPath, notice, _project.Lifetime));
    }

    // On the runtime's timeline thread, in order with the callbacks of the thread's turns.
    private void OnBackgroundEvent(string projectPath, AgentTimelineEvent entry)
    {
        if (entry.ThreadId == ThreadId)
            EnqueueTimeline(null, entry);
    }

    private void EnqueueTimeline(ActiveTurn? turn, AgentTimelineEvent entry)
    {
        _pendingTimeline.Enqueue((turn, entry));
        if (Interlocked.Exchange(ref _drainScheduled, 1) == 0)
            Dispatcher.UIThread.Post(DrainPendingTimeline, DispatcherPriority.Normal);
    }

    private void DrainPendingTimeline()
    {
        Interlocked.Exchange(ref _drainScheduled, 0);
        if (_pendingTimeline.IsEmpty)
            return;

        // Coalesce adjacent text/reasoning deltas within one UI pass to avoid re-parsing Markdown per token.
        var batch = new List<(ActiveTurn? Turn, AgentTimelineEvent Entry)>();
        while (_pendingTimeline.TryDequeue(out var item))
            batch.Add(item);

        for (int i = 0; i < batch.Count; i++)
        {
            var (turn, entry) = batch[i];
            StringBuilder? merged = null;
            while (i + 1 < batch.Count && batch[i + 1].Turn == turn
                && AgentThreadTimeline.CanMerge(entry, batch[i + 1].Entry))
            {
                merged ??= new StringBuilder(AgentThreadTimeline.DeltaText(entry));
                merged.Append(AgentThreadTimeline.DeltaText(batch[++i].Entry));
            }
            Receive(turn, merged is null ? entry : AgentThreadTimeline.WithText(entry, merged.ToString()));
        }

        if (!_pendingTimeline.IsEmpty && Interlocked.Exchange(ref _drainScheduled, 1) == 0)
            Dispatcher.UIThread.Post(DrainPendingTimeline, DispatcherPriority.Normal);
    }

    private void ReceiveInBackground(AgentTimelineEvent entry)
    {
        if (_closed)
            return;
        if (entry is AgentNextMessagePredicted)
        {
            Notify(nameof(PredictedMessage));
            return;
        }
        // The transcript takes the stored events first, which may hold this one too.
        if (IsTranscriptChanging)
        {
            _pendingBackgroundEvents.Add(entry);
            return;
        }
        _transcript.ApplyEntry(entry);
        if (entry is AgentTurnStarted or AgentThreadProviderChanged or AgentContextCleared)
        {
            Notify(nameof(PredictedMessage));
            return;
        }
        if (entry is not AgentBackgroundWorkChanged)
            return;
        PublishState();
        ContinueIfWaiting();
        _project.ReleaseIfIdle(ThreadId);
    }

    private void FlushPendingBackgroundEvents()
    {
        AgentTimelineEvent[] pending = [.. _pendingBackgroundEvents];
        _pendingBackgroundEvents.Clear();
        foreach (AgentTimelineEvent entry in pending)
            ReceiveInBackground(entry);
    }

    private void Receive(ActiveTurn? turn, AgentTimelineEvent entry)
    {
        if (turn is null)
        {
            ReceiveInBackground(entry);
            return;
        }
        if (_active != turn || entry.ThreadId != ThreadId)
            return;
        if (entry is AgentUserMessage user)
        {
            turn.PromptPublished = true;
            if (AgentReviewNoteItem.PromptOf(user.Text, user.Notes) is { } prompt && PromptHistory.LastOrDefault() != prompt)
            {
                PromptHistory = [.. PromptHistory.TakeLast(AgentDraftStore.HistoryLimit - 1), prompt];
                _project.RecordPrompt(ThreadId, prompt);
            }
        }
        turn.HasStarted |= entry is AgentTurnStarted;
        turn.Ended |= entry is AgentTurnCompleted or AgentTurnFailed or AgentTurnCancelled;
        RememberRequestOrder(entry);
        _transcript.ApplyEntry(entry);
        switch (entry)
        {
            case AgentErrorNotice { DiagnosticKind: { } kind } notice:
                Diagnostic = AgentDiagnosticClassifier.FromFailure(notice.Message, turn.Message.Provider, kind);
                break;
            case AgentTurnFailed failed:
                Diagnostic = AgentDiagnosticClassifier.FromFailure(failed.Error, turn.Message.Provider, failed.DiagnosticKind);
                NotifyTurnFinished(turn, failed.Timestamp, AgentThreadNotificationKind.Failed);
                break;
            case AgentTurnCompleted completed:
                NotifyTurnFinished(turn, completed.Timestamp, AgentThreadNotificationKind.Completed);
                break;
        }
    }

    private void NotifyTurnFinished(ActiveTurn turn, DateTimeOffset timestamp, AgentThreadNotificationKind kind)
    {
        if (turn.TerminalNotified)
            return;
        turn.TerminalNotified = true;
        NotifyActivity(turn, timestamp, kind);
    }

    private void NotifyActivity(ActiveTurn turn, DateTimeOffset timestamp, AgentThreadNotificationKind kind)
        => _project.NotifyActivity(_host, turn.Message.Editor, ThreadId, _title, timestamp, kind);

    private void UpdateQueue()
    {
        _schedule.IsEnabled = !_closed && HasScheduledMessages;
        Notify(nameof(QueuedMessages));
        // A schedule begins or ends with the queue, which changes whether the project is at work; no tab's state changed.
        _project.NotifyRunningChanged();
    }

    private void PublishState()
    {
        _transcript.SetStoppableTurn(_active is { StopRequested: false } turn ? turn.Id : null);
        // Related capabilities are derived from the same run/configuration state.
        Notify(null);
        _project.PublishState(ThreadId);
    }

    // Gives the messages that were still waiting.
    public async Task<IReadOnlyList<AgentQueuedMessage>> ShutdownAsync()
    {
        _closed = true;
        _host.Runtime.BackgroundEventReceived -= OnBackgroundEvent;
        _host.Runtime.ThreadNamed -= OnThreadNamed;
        _host.Runtime.TurnStartedElsewhere -= OnTurnStartedElsewhere;
        if (_active is not null)
            await StopAsync();
        if (_run is not null)
            await _run;
        if (_loading is not null)
        {
            try
            {
                await _loading;
            }
            catch (Exception ex)
            {
                s_logger.LogDebug(ex, "Agent thread {ThreadId} closed before its transcript loaded.", ThreadId);
            }
        }
        IReadOnlyList<AgentQueuedMessage> messages = TakeQueue();
        _transcript.Clear();
        return messages;
    }

    private sealed class ActiveTurn(CancellationTokenSource cancellation, AgentQueuedMessage message)
    {
        public Guid Id { get; } = message.TurnId ?? Guid.NewGuid();
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public AgentQueuedMessage Message { get; } = message;
        public bool TerminalNotified { get; set; }
        public HashSet<(AgentThreadNotificationKind Kind, string Id)> NotifiedRequests { get; } = [];
        public bool PromptPublished { get; set; }
        public bool HasStarted { get; set; }
        public bool Ended { get; set; }
        public bool StopRequested { get; set; }
        public string? StopReason { get; set; }
        public Task? Steering { get; set; }
        public AgentQueuedMessage? Promoted { get; set; }
    }
}
