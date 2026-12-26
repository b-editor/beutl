using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Beutl.Agents;
using Beutl.Animation;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.ProjectSystem;
using Beutl.Services;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private static readonly AgentThreadTimeline s_emptyTranscript = new();
    private readonly ObservableCollection<AgentTimelineItemViewModel> _timeline = [];
    private readonly Dictionary<AgentTurnStatsItem, AgentTurnWorkItem> _workSections = [];
    private readonly HashSet<(Guid ThreadId, Guid TurnId, int Segment)> _expandedWork = [];
    private readonly AgentLiveStatusItem _liveStatus = new();

    // Whether a row in sight said what the agent does once the transcript had applied its last entry.
    private bool _activityShownByRow;
    public ObservableCollection<AgentTimelineItemViewModel> DisplayTimeline { get; } = [];
    private AgentThreadTimeline Transcript => _controller?.Transcript ?? s_emptyTranscript;

    public AgentBackgroundWorkGroup BackgroundCommands => Transcript.BackgroundCommands;
    public AgentBackgroundWorkGroup Subagents => Transcript.Subagents;
    public bool HasSubagents => Transcript.HasSubagents;
    public bool HasBackgroundWork => Transcript.HasBackgroundWork;
    public string BackgroundWorkCount => Transcript.BackgroundWorkCount;
    public bool IsCompacting => Transcript.IsCompacting;

    // Whether the agent works: it compacts, or it runs and has not ended its turn yet, which the run follows a moment later.
    public bool ShowLiveStatus => IsCompacting || (IsRunning && _controller?.HasTurnEnded != true);
    public bool CanActOnMessages => CanManage && _controller?.CanConfigure == true;
    public AgentPermissionItem? ActivePermission => _controller?.ActivePermission;
    private int ActivePermissionIndex => _controller?.ActivePermissionIndex ?? 0;
    public IReadOnlyList<AgentPermissionItem> PendingPermissions =>
        _controller is { } controller ? controller.PendingPermissions : [];
    public bool HasActivePermission => ActivePermission is not null;
    public bool HasMultiplePermissions => PendingPermissions.Count > 1;
    public string PermissionQueuePosition =>
        string.Format(
            CultureInfo.CurrentCulture,
            AgentStrings.ApprovalQueuePosition,
            ActivePermissionIndex + 1,
            PendingPermissions.Count
        );
    public bool CanShowPreviousPermission => ActivePermissionIndex > 0;
    public bool CanShowNextPermission => ActivePermissionIndex + 1 < PendingPermissions.Count;
    public AgentQuestionItem? ActiveQuestion => _controller?.ActiveQuestion;
    public bool HasActiveQuestion => ActiveQuestion is not null;
    public bool ShowQuestionCard => !HasActivePermission && HasActiveQuestion;
    public bool ShowComposer => !HasActivePermission && !HasActiveQuestion;

    // What the bottom of the tab shows: a question of the agent's, or the composer.
    public object DeckSubject => (object?)ActivePermission ?? ActiveQuestion ?? (object)this;

    public IReadOnlyList<AgentQueuedMessage> QueuedMessages =>
        _controller is { } controller ? controller.QueuedMessages : [];
    public bool HasQueuedMessages => QueuedMessages.Count > 0;
    public bool CanManageQueue => CanManage && _controller?.CanManageQueue == true;
    public bool CanReorderQueuedMessages => CanManageQueue && QueuedMessages.Count > 1;
    public bool CanPromoteQueuedMessage => CanManageQueue && _controller?.IsStopping == false;
    public bool CanEditQueuedMessage =>
        CanManageQueue && ShowComposer && string.IsNullOrWhiteSpace(Prompt) && _attachments.Count == 0 && !HasNotes;
    public string PromoteQueuedMessageLabel => IsRunning ? AgentStrings.SteerNow : AgentStrings.SendQueuedMessage;

    public void PreviousPermission() => _controller?.NavigatePermission(-1);

    public void NextPermission() => _controller?.NavigatePermission(1);

    public Task PromoteQueuedMessageAsync(AgentQueuedMessage message) =>
        CanPromoteQueuedMessage && QueuedMessages.Contains(message)
            ? _controller!.SteerAsync(message)
            : Task.CompletedTask;

    public void MoveQueuedMessage(AgentQueuedMessage message, int direction)
    {
        if (CanManageQueue)
            _controller!.MoveQueuedMessage(message, direction);
    }

    public void RemoveQueuedMessage(AgentQueuedMessage message)
    {
        if (CanManageQueue)
            _controller!.RemoveQueuedMessage(message);
    }

    public Task EditQueuedMessageAsync(AgentQueuedMessage message)
    {
        if (!CanEditQueuedMessage || _controller is not { } controller)
            return Task.CompletedTask;
        return ManageAsync(async ct =>
        {
            if (!controller.RemoveQueuedMessage(message))
                return;
            await ApplyComposerDraftAsync(
                AgentReviewNoteItem.PromptOf(message.Text, message.Notes),
                message.Mentions,
                message.IncludeSceneContext,
                message.Attachments,
                message.Notes,
                ct
            );
        });
    }

    // What to ask before going on from a message without the turns after it, or null when they left nothing in a scene.
    internal AgentGoBackMenu? AskToEditFrom(AgentUserItem item) =>
        CanActOnMessages && FindEditsFrom(item) is { } edits
            ? new(
                edits,
                AgentStrings.EditFromHereRevertingScene,
                AgentStrings.EditFromHereKeepingScene,
                Icon.Edit,
                tellsCount: true,
                revertsScene => EditFromMessageAsync(item, revertsScene)
            )
            : null;

    internal AgentGoBackMenu? AskToRetry(AgentAssistantItem item) =>
        CanActOnMessages && FindEditsFrom(item) is { } edits
            ? new(
                edits,
                AgentStrings.RetryTurnRevertingScene,
                AgentStrings.RetryTurnKeepingScene,
                Icon.ArrowSync,
                tellsCount: edits.TurnCount > 1,
                revertsScene => RetryMessageAsync(item, revertsScene)
            )
            : null;

    // The scene edits of the turns that leave the conversation when it goes back to before a message, or to right after its turn.
    private AgentTurnEdits? FindEditsFrom(AgentMessageItem item, bool includeTurn = false)
    {
        var turns = TurnsFrom(item, includeTurn);
        return turns.Length > 0 ? _host.FindTurnEdits(_editor, turns) : null;
    }

    private AgentTurnHistoryRecorded[] TurnsFrom(AgentMessageItem item, bool includeTurn)
    {
        var staying = _timeline
            .TakeWhile(entry => entry.TurnId != item.TurnId)
            .Select(entry => entry.TurnId)
            .ToHashSet();
        if (includeTurn)
            staying.Add(item.TurnId);
        return
        [
            .. _timeline
                .OfType<AgentHistoryItem>()
                .Where(row => !staying.Contains(row.TurnId))
                .Select(row => row.Entry),
        ];
    }

    // Undoes the edits of the turns that leave the conversation. Otherwise the agent is told of the ones that stay.
    private async Task<(bool GoesOn, IReadOnlyList<string>? KeptEdits)> LeaveTurnsAsync(
        AgentMessageItem item,
        bool includeTurn,
        bool revertsScene,
        CancellationToken cancellationToken
    )
    {
        if (!revertsScene)
            return (true, FindEditsFrom(item, includeTurn)?.Changes);
        var revert = await _host.RevertTurnsAsync(
            _editor,
            TurnsFrom(item, includeTurn).Select(turn => turn.TurnId).OfType<Guid>().ToHashSet(),
            cancellationToken
        );
        if (revert.Result != AgentTurnRevertResult.Reverted)
            _editor.GetService<INotificationService>()?.ShowWarning(AgentStrings.Title, DescribeRevert(revert));
        return (revert.Result == AgentTurnRevertResult.Reverted, null);
    }

    public Task ForkFromMessageAsync(AgentMessageItem item) =>
        ChangeConversationAsync(item, includeTurn: true, revertsScene: false);

    public Task EditFromMessageAsync(AgentUserItem item, bool revertsScene = false) =>
        ChangeConversationAsync(item, includeTurn: false, revertsScene);

    private Task ChangeConversationAsync(AgentMessageItem item, bool includeTurn, bool revertsScene)
    {
        if (
            !CanActOnMessages
            || item is AgentAssistantItem { IsFinalTurnResponse: false }
            || item.TurnId is not Guid turnId
            || !_timeline.Contains(item)
            || _controller is not { } controller
            || _selectedThread is not { } source
        )
            return Task.CompletedTask;
        return ManageAsync(async ct =>
        {
            var (goesOn, keptEdits) = await LeaveTurnsAsync(item, includeTurn, revertsScene, ct);
            if (!goesOn)
                return;
            var fork = await controller.ForkThreadAsync(
                turnId,
                AgentThreadTitleGenerator.ForkTitle(source.Title),
                includeTurn,
                ct,
                keptEdits
            );
            if (fork is null)
                return;
            await LoadThreadAsync(fork, ct);
            if (!includeTurn && item is AgentUserItem user)
            {
                var files = (user.Entry.Attachments ?? []).Select(attachment => new AgentAttachedFile(
                    attachment.Path,
                    attachment.MediaType,
                    attachment.Label,
                    attachment.Detail
                ));
                await ApplyComposerDraftAsync(
                    AgentReviewNoteItem.PromptOf(user.Text, user.Entry.Notes),
                    user.Entry.Mentions,
                    user.Entry.IncludeSceneContext ?? true,
                    files,
                    user.Entry.Notes,
                    ct
                );
                await SaveDraftAsync();
            }
        });
    }

    public Task RetryMessageAsync(AgentAssistantItem item, bool revertsScene = false)
    {
        if (
            !CanActOnMessages
            || !item.IsFinalTurnResponse
            || item.TurnId is not Guid turnId
            || !_timeline.Contains(item)
            || _controller is not { } controller
            || _selectedThread is not { } source
            || SelectedProvider is not { } provider
        )
            return Task.CompletedTask;
        var turnUsers = _timeline.OfType<AgentUserItem>().Where(user => user.TurnId == turnId).ToArray();
        if (turnUsers.Length == 0)
            return Task.CompletedTask;
        return ManageAsync(async ct =>
        {
            var (goesOn, keptEdits) = await LeaveTurnsAsync(item, includeTurn: false, revertsScene, ct);
            if (!goesOn)
                return;
            var retry = BuildRetryMessage(provider.Descriptor, turnUsers);
            if (_timeline.OfType<AgentUserItem>().Last().TurnId == turnId)
            {
                await controller.RewindTurnAsync(turnId, ct, retry, keptEdits);
            }
            else if (
                await controller.ForkThreadAsync(
                    turnId,
                    AgentThreadTitleGenerator.ForkTitle(source.Title),
                    includeTurn: false,
                    ct,
                    keptEdits
                ) is
                { } fork
            )
            {
                await LoadThreadAsync(fork, ct);
                _ = _controller?.SubmitAsync(retry);
            }
        });
    }

    private AgentQueuedMessage BuildRetryMessage(AgentProviderDescriptor provider, AgentUserItem[] turnUsers)
    {
        if (turnUsers.Length == 1)
        {
            var entry = turnUsers[0].Entry;
            return new AgentQueuedMessage(
                _editor,
                provider,
                entry.Text,
                entry.IncludeSceneContext ?? true,
                entry.Attachments ?? [],
                GetInvokedProviderSkills(entry.Text),
                entry.Mentions,
                entry.Notes
            );
        }

        string text = string.Join(
            "\n\n",
            turnUsers.Select(user => user.Entry.Text).Where(value => !string.IsNullOrWhiteSpace(value))
        );
        if (string.IsNullOrEmpty(text))
            text = turnUsers[0].Entry.Text;

        bool includeSceneContext = turnUsers.Any(user => user.Entry.IncludeSceneContext ?? true);
        AgentUserAttachment[] attachments =
        [
            .. turnUsers
                .SelectMany(user => user.Entry.Attachments ?? [])
                .DistinctBy(attachment => attachment.Path, s_pathComparer),
        ];
        AgentContextMention[] mentions = [.. turnUsers.SelectMany(user => user.Entry.Mentions ?? []).Distinct()];
        AgentReviewNote[] notes = [.. turnUsers.SelectMany(user => user.Entry.Notes ?? [])];

        return new AgentQueuedMessage(
            _editor,
            provider,
            text,
            includeSceneContext,
            attachments,
            GetInvokedProviderSkills(text),
            mentions.Length > 0 ? mentions : null,
            notes.Length > 0 ? notes : null
        );
    }

    internal async Task OpenMarkdownLinkAsync(AgentMarkdownLink link)
    {
        if (_disposed)
            return;
        var ct = _lifetime.Token;
        try
        {
            if (!await _host.TryOpenMarkdownLinkAsync(_editor, _projectPath, link, ct) && !ct.IsCancellationRequested)
                _editor
                    .GetService<INotificationService>()
                    ?.ShowWarning(AgentStrings.Title, AgentStrings.LinkUnavailable);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal Task ExecuteSurfaceActionAsync(AgentUiAction action) => ExecuteSurfaceActionAsync(action, accepted: null);

    // Applies an option of an optionGallery card: runs its action and, once the action is accepted, marks the option as
    // chosen. Both promoted and inline cards keep the choice in the thread.
    // Returns once the option is marked or refused, not when a turn its prompt started ends.
    internal Task<bool> ApplySurfaceOptionAsync(
        AgentTimelineItemViewModel? item,
        AgentUiSurfaceChoices choices,
        AgentUiOption option,
        AgentUiAction action
    ) => RunMarkedSurfaceActionAsync(action, async () =>
        {
            if (_controller is { } controller)
            {
                if (item is AgentSurfaceItem card && _timeline.Contains(card))
                {
                    await controller.RecordSurfaceChoiceAsync(
                        card.TurnId,
                        card.ToolCallId,
                        card.Surface.SurfaceId,
                        option.Id,
                        _lifetime.Token
                    );
                    return;
                }
                if (item is AgentToolItem { RichSurface: { } surface } tool && controller.Transcript.ContainsTool(tool))
                {
                    await controller.RecordSurfaceChoiceAsync(
                        tool.TurnId,
                        tool.ToolCallId,
                        surface.SurfaceId,
                        option.Id,
                        _lifetime.Token
                    );
                    return;
                }
            }
            choices.Choose(option.Id);
        });

    // Submits or skips the form of a card: sends prompt as the user's next message, refused like any sendPrompt action
    // while the composer holds a draft, and once it is accepted keeps result, in the thread for a promoted card.
    internal Task<bool> CompleteSurfaceFormAsync(
        AgentSurfaceItem? item,
        AgentUiSurfaceChoices choices,
        AgentUiFormResult result,
        string label,
        string prompt
    ) => RunMarkedSurfaceActionAsync(new AgentUiPromptAction(label, prompt), async () =>
        {
            if (item is not null && _controller is { } controller && _timeline.Contains(item))
                await controller.RecordSurfaceFormAsync(item, result, _lifetime.Token);
            else
                choices.CompleteForm(result);
        });

    // Runs action and, once it is accepted, mark. Returns once mark ran or the action was refused, not when a turn its
    // prompt started ends.
    private async Task<bool> RunMarkedSurfaceActionAsync(AgentUiAction action, Func<Task> mark)
    {
        var marked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> run = ExecuteSurfaceActionAsync(action, async () =>
        {
            await mark();
            marked.TrySetResult();
        });
        if (await Task.WhenAny(marked.Task, run) == run)
            return await run;

        _ = ObserveAsync(run);
        return true;

        static async Task ObserveAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
            {
                s_logger.LogWarning(ex, "Could not run the action of an agent Generative UI card.");
            }
        }
    }

    // Returns false when the action was refused. accepted runs after the checks pass and before the action itself, so a
    // prompt that starts a turn does not hold back what accepted records.
    private async Task<bool> ExecuteSurfaceActionAsync(AgentUiAction action, Func<Task>? accepted)
    {
        if (_disposed)
            return false;
        switch (action)
        {
            case AgentUiNavigateAction navigate:
                if (
                    !AgentUiSurfaceValidator.IsSafeNavigationUri(navigate.Uri)
                    || !Uri.TryCreate(navigate.Uri, UriKind.Absolute, out Uri? uri)
                    || AgentMarkdownLink.Parse(uri) is not { } link
                )
                {
                    _editor
                        .GetService<INotificationService>()
                        ?.ShowWarning(AgentStrings.Title, AgentStrings.LinkUnavailable);
                    return false;
                }
                if (accepted is not null)
                    await accepted();
                await OpenMarkdownLinkAsync(link);
                return true;

            case AgentUiPromptAction prompt:
                if (!CanManage || string.IsNullOrWhiteSpace(prompt.Prompt))
                {
                    _editor
                        .GetService<INotificationService>()
                        ?.ShowWarning(AgentStrings.Title, AgentStrings.SurfaceActionUnavailable);
                    return false;
                }
                // Never overwrite something the user is composing; they decide what happens to it.
                if (!string.IsNullOrWhiteSpace(Prompt) || _attachments.Count > 0 || HasNotes || AwaitsNotes)
                {
                    _editor
                        .GetService<INotificationService>()
                        ?.ShowWarning(AgentStrings.Title, AgentStrings.SurfaceActionDraftInUse);
                    return false;
                }
                // The composer takes the prompt and the send reads it before anything awaits, so nothing typed while the
                // choice or form state is saved is overwritten or sent instead, and a card is only marked once its prompt
                // is on its way. A prompt that cannot be sent now stays in the composer and marks nothing.
                Prompt = prompt.Prompt;
                if (!CanSend)
                    return false;
                Task send = SendAsync();
                if (accepted is not null)
                    await accepted();
                await send;
                return true;

            default:
                return false;
        }
    }

    // Fires after each change to this tab's scene history, so a card can retry targets it could not find, for example after
    // the undo of a deletion it never saw. Null when the editor has no history.
    internal IObservable<System.Reactive.Unit>? SceneHistoryChanged =>
        _editor.GetService(typeof(HistoryManager)) is HistoryManager history
            ? System.Reactive.Linq.Observable.Select(history.StateChanged, _ => System.Reactive.Unit.Default)
            : null;

    // The element that holds a target's object now, so that a card can look for what the object misses within it.
    internal string? FindElementId(IAgentUiObjectTarget target) => FindLiveObject(target)?.Element?.Id.Value.ToString();

    // When to look again for a target that could not be used. One that names its element is found within it, so after each
    // history change; any other is searched for through the whole scene, so only as elements come or go.
    internal IObservable<System.Reactive.Unit>? RetryChangesFor(IAgentUiObjectTarget target)
    {
        if (target.ElementId is not null)
            return SceneHistoryChanged;
        if (_editor.GetService<Scene>() is not { } scene)
            return null;

        return System.Reactive.Linq.Observable.Select(
            System.Reactive.Linq.Observable.FromEventPattern<
                NotifyCollectionChangedEventHandler,
                NotifyCollectionChangedEventArgs
            >(
                handler => scene.Children.CollectionChanged += handler,
                handler => scene.Children.CollectionChanged -= handler
            ),
            static _ => System.Reactive.Unit.Default
        );
    }

    // Whether a target of a propertyEditor card names an object in this tab's scene now, without building its editors.
    internal bool CanResolveLiveTarget(AgentUiPropertyTarget target) => FindLiveObject(target) is not null;

    // The frame rate a form's duration fields read timecodes at: the scene's, or 30 without one.
    internal Rational SurfaceFrameRate => _editor.GetService<Scene>().GetFrameRate();

    // Binds one target of a propertyEditor card to the live object in this tab's scene, or null when it cannot be edited
    // here now. The caller disposes the result.
    internal AgentLivePropertyEditor? CreateLivePropertyEditor(AgentUiPropertyTarget target, out bool objectFound)
    {
        AgentLiveObject? found = FindLiveObject(target);
        objectFound = found is not null;
        return found is { } live ? AgentLivePropertyEditor.TryCreate(_editor, live, target.PropertyName) : null;
    }

    // Binds the target of an easing card to that keyframe of the live property in this tab's scene, or to pinned, the
    // keyframe the card already edits, or null when it cannot be edited here now. The caller disposes the result.
    internal AgentLiveKeyFrameEasing? CreateLiveKeyFrameEasing(AgentUiEasingTarget target, KeyFrame? pinned) =>
        FindLiveObject(target) is { } live ? AgentLiveKeyFrameEasing.TryCreate(_editor, live, target, pinned) : null;

    // Whether the keyframe an easing card targets can be edited in this tab's scene now.
    internal bool CanResolveEasingTarget(AgentUiEasingTarget target)
    {
        using AgentLiveKeyFrameEasing? live = CreateLiveKeyFrameEasing(target, pinned: null);
        return live is not null;
    }

    // Shows the keyframes of an easing card's property in a Graph Editor tab, as the property's Edit animation menu does.
    internal bool OpenGraphEditor(AgentLiveKeyFrameEasing live)
    {
        if (_disposed)
            return false;

        GraphEditorTabViewModel? reusable = GraphEditorTabViewModel.FindReusable(_editor, live.Element, live.Animation);
        GraphEditorTabViewModel tab = reusable ?? new GraphEditorTabViewModel(_editor);
        tab.Element.Value = live.Element;
        tab.Select(live.Animation);
        if (_editor.OpenToolTab(tab))
            return true;

        if (reusable is null)
            tab.Dispose();
        return false;
    }

    private AgentLiveObject? FindLiveObject(IAgentUiObjectTarget target)
    {
        if (
            _disposed
            || !Guid.TryParse(target.ObjectId, out Guid id)
            || !TryParseOptionalId(target.ElementId, out Guid? element)
            || !TryParseOptionalId(target.SceneId, out Guid? scene)
        )
        {
            return null;
        }

        return _host.FindLiveObject(_editor, id, element, scene);

        static bool TryParseOptionalId(string? value, out Guid? id)
        {
            id = null;
            if (value is null)
                return true;
            if (!Guid.TryParse(value, out Guid parsed))
                return false;
            id = parsed;
            return true;
        }
    }

    private void AttachController(AgentThreadController? controller)
    {
        var previous = _controller;
        if (_controller is not null)
        {
            _controller.PropertyChanged -= OnControllerChanged;
            _controller.Transcript.PropertyChanged -= OnTranscriptChanged;
            _controller.Transcript.TurnLayoutChanged -= SyncDisplayTimeline;
            ((INotifyCollectionChanged)_controller.Timeline).CollectionChanged -= OnTimelineChanged;
        }
        _controller = controller;
        UpdateThreadViewer();
        ClearTimeline();
        if (controller is not null && !_disposed)
            _sessions.ShowController(controller.ThreadId);
        if (previous is not null)
            _sessions.HideController(previous.ThreadId);
        if (_disposed)
            return;
        if (controller is not null)
        {
            foreach (var item in controller.Timeline)
            {
                _timeline.Add(
                    item is AgentQuestionItem { TurnId: { } turnId } question
                        ? new AgentQuestionItem(turnId, question.WasAnswered)
                        : BindTimelineItem(item)
                );
            }
            ((INotifyCollectionChanged)controller.Timeline).CollectionChanged += OnTimelineChanged;
            controller.Transcript.PropertyChanged += OnTranscriptChanged;
            controller.Transcript.TurnLayoutChanged += SyncDisplayTimeline;
            controller.PropertyChanged += OnControllerChanged;
        }
        SyncDisplayTimeline();
        Notify(nameof(BackgroundCommands), nameof(Subagents));
        OnTranscriptChanged(null, new PropertyChangedEventArgs(null));
        OnControllerChanged(null, new PropertyChangedEventArgs(null));
        UpdateExports();
    }

    private void OnTimelineChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            int index = e.NewStartingIndex;
            foreach (AgentTimelineItemViewModel item in e.NewItems!)
                _timeline.Insert(index++, BindTimelineItem(item));
        }
        else if (e.Action == NotifyCollectionChangedAction.Remove)
        {
            for (int i = 0; i < e.OldItems!.Count; i++)
            {
                (_timeline[e.OldStartingIndex] as AgentHistoryItem)?.Dispose();
                _timeline.RemoveAt(e.OldStartingIndex);
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Replace)
        {
            int index = e.NewStartingIndex;
            foreach (AgentTimelineItemViewModel item in e.NewItems!)
                _timeline[index++] = BindTimelineItem(item);
        }
        else if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            ClearTimeline();
        }
        SyncDisplayTimeline();
        Notify(nameof(ShowEmptyState));
        UpdateRevertButtons();
    }

    private AgentTimelineItemViewModel BindTimelineItem(AgentTimelineItemViewModel item) =>
        item switch
        {
            AgentHistoryRecordItem history => new AgentHistoryItem(history.Entry, _sceneName, TurnHistoryActions),
            AgentModelChangeItem change => BindModelChange(change.Entry),
            AgentProviderChangeItem change => new AgentTimelineDividerItem(
                change.TurnId,
                string.Format(
                    CultureInfo.CurrentCulture,
                    AgentStrings.ProviderChangeNotice,
                    ProviderDisplayName(change.Entry.PreviousProviderId),
                    ProviderDisplayName(change.Entry.ProviderId)
                ),
                Icon.ArrowSwap
            ),
            _ => item,
        };

    private void SyncDisplayTimeline()
    {
        var display = new List<AgentTimelineItemViewModel>();
        var latest = new Dictionary<Guid, List<AgentTimelineItemViewModel>>();
        var work = new Dictionary<AgentTurnWorkItem, List<AgentTimelineItemViewModel>>();
        foreach (var item in _timeline)
        {
            if (item is AgentTurnStatsItem header && header.TurnId is { } id && _controller is { } controller)
            {
                var key = (controller.ThreadId, id, header.Segment);
                if (!_workSections.TryGetValue(header, out var section))
                {
                    section = new AgentTurnWorkItem(header, header.IsRunning || _expandedWork.Contains(key), expanded =>
                    {
                        if (expanded && !header.IsRunning)
                            _expandedWork.Add(key);
                        else if (!expanded)
                            _expandedWork.Remove(key);
                    });
                    _workSections.Add(header, section);
                }
                else
                {
                    section.SyncRunningState(_expandedWork.Contains(key));
                }
                var entries = new List<AgentTimelineItemViewModel>();
                latest[id] = entries;
                work.Add(section, entries);
                display.Add(section);
            }
            else if (item is AgentUserItem && item.TurnId is { } userTurn)
            {
                latest.Remove(userTurn);
                display.Add(item);
            }
            // The reply and what the turn changed are for the user to look at, so they do not fold away with the work.
            else if (
                item
                    is not AgentAssistantItem { IsFinalTurnResponse: true }
                        and not AgentHistoryItem
                        and not AgentSurfaceItem
                        and not AgentTimelineDividerItem
                && item.TurnId is { } turnId
                && latest.TryGetValue(turnId, out var entries)
            )
            {
                entries.Add(item);
            }
            else
            {
                display.Add(item);
            }
        }

        foreach (var (section, entries) in work)
            section.Entries.SyncWith(entries);
        display.RemoveAll(item => item is AgentTurnWorkItem { Header.IsRunning: false, Entries.Count: 0 });
        // Whether the status shows and what it says follow whole entries: in the middle of one, it may say what the agent did a
        // step ago, or give way to a row that the same entry folds away again.
        if (!Transcript.IsApplying)
            _activityShownByRow = IsActivityShownByRow(display);
        if (ShowLiveStatus && !_activityShownByRow)
        {
            if (!IsLiveStatusShown)
            {
                _liveStatus.Clear();
                _liveStatus.Update(Transcript);
            }
            else if (!Transcript.IsApplying)
            {
                _liveStatus.Update(Transcript);
            }
            display.Add(_liveStatus);
        }
        DisplayTimeline.SyncWith(display);
    }

    private bool IsLiveStatusShown => DisplayTimeline.LastOrDefault() == _liveStatus;

    // Whether the row that says what the agent does is in sight, in a turn under way. The status then leaves the timeline.
    private bool IsActivityShownByRow(IEnumerable<AgentTimelineItemViewModel> items) =>
        Transcript.ActivityRow is { } row
        && items.Any(item =>
            item is AgentTurnWorkItem { Header.IsRunning: true } section && section.Entries.Contains(row)
        );

    // The status keeps what it said last as it goes.
    private void SyncLiveStatus()
    {
        // An entry that is still being applied has its say once it is.
        if (Transcript.IsApplying)
            return;
        _activityShownByRow = IsActivityShownByRow(DisplayTimeline);
        bool show = ShowLiveStatus && !_activityShownByRow;
        if (show != IsLiveStatusShown)
            SyncDisplayTimeline();
        else if (show)
            _liveStatus.Update(Transcript);
    }

    private void OnControllerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentThreadController.Diagnostic))
        {
            UpdateDiagnostic();
            return;
        }
        if (e.PropertyName == nameof(AgentThreadController.QueuedMessages))
        {
            NotifyQueue();
            UpdateUsage();
            return;
        }
        if (e.PropertyName == nameof(AgentThreadController.PredictedMessage))
        {
            NotifyPlaceholder();
            return;
        }
        UpdateDiagnostic();
        SyncLiveStatus();
        Notify(
            nameof(ShowLiveStatus),
            nameof(ActivePermission),
            nameof(PendingPermissions),
            nameof(HasActivePermission),
            nameof(HasMultiplePermissions),
            nameof(PermissionQueuePosition),
            nameof(CanShowPreviousPermission),
            nameof(CanShowNextPermission),
            nameof(ActiveQuestion),
            nameof(HasActiveQuestion),
            nameof(ShowQuestionCard),
            nameof(ShowComposer),
            nameof(DeckSubject)
        );
        NotifyAvailability();
    }

    private void OnTranscriptChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentThreadTimeline.ContextUsage))
            NotifyContextMeter();
        else if (
            e.PropertyName
            is nameof(AgentThreadTimeline.LiveStatus)
                or nameof(AgentThreadTimeline.LiveStatusIcon)
                or nameof(AgentThreadTimeline.ActivityRow)
        )
            SyncLiveStatus();
        else if (e.PropertyName == nameof(AgentThreadTimeline.LimitedTurnId))
            UpdateUsage();
        else if (e.PropertyName is { } name)
        {
            Notify(name);
            if (name == nameof(IsCompacting))
            {
                SyncLiveStatus();
                Notify(nameof(ShowLiveStatus));
            }
        }
        else
        {
            Notify(
                nameof(HasSubagents),
                nameof(HasBackgroundWork),
                nameof(BackgroundWorkCount),
                nameof(IsCompacting),
                nameof(ShowLiveStatus)
            );
            NotifyContextMeter();
        }
    }

    private void NotifyQueue() =>
        Notify(
            nameof(QueuedMessages),
            nameof(HasQueuedMessages),
            nameof(CanManageQueue),
            nameof(CanReorderQueuedMessages),
            nameof(CanPromoteQueuedMessage),
            nameof(CanEditQueuedMessage),
            nameof(PromoteQueuedMessageLabel)
        );

    private void OnTurnHistoryChanged(object? sender, EventArgs args) => Post(UpdateRevertButtons);

    private void UpdateRevertButtons()
    {
        foreach (var item in _timeline.OfType<AgentHistoryItem>())
            item.CanRevert = CanConfigure && item.TurnId is Guid id && _host.CanRevertTurn(_editor, id);
    }

    private Task RevertTurnAsync(AgentHistoryItem item) =>
        ManageAsync(async ct =>
        {
            if (IsRunning || item.TurnId is not Guid id)
                return;

            item.Result = DescribeRevert(await _host.RevertTurnAsync(_editor, id, ct));
        });

    private static string DescribeRevert(AgentTurnRevert revert) =>
        revert.Result switch
        {
            AgentTurnRevertResult.Reverted => AgentStrings.TurnReverted,
            AgentTurnRevertResult.PartlyReverted => string.Format(
                CultureInfo.CurrentCulture,
                AgentStrings.TurnPartlyReverted,
                string.Join(AgentStrings.SceneListSeparator, revert.UnrevertedScenes)
            ),
            AgentTurnRevertResult.HistoryChanged => AgentStrings.HistoryChanged,
            _ => AgentStrings.RevertUnavailable,
        };
}
