using System.Collections.ObjectModel;
using System.Text;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab;

internal sealed partial class AgentThreadTimeline : AgentBindable
{
    private readonly ObservableCollection<AgentTimelineItemViewModel> _timeline = [];
    private readonly Dictionary<(Guid? TurnId, string? ParentId, string? MessageId), AgentAssistantItem> _messages = new();
    private readonly List<AgentAssistantItem> _assistantItems = [];
    private readonly Dictionary<(Guid? TurnId, string ToolCallId), AgentToolItem> _tools = new();
    private readonly Dictionary<(Guid? TurnId, string ToolCallId), AgentSurfaceItem> _surfaces = new();
    private readonly Dictionary<(Guid? TurnId, string ToolCallId), List<AgentToolItem>> _waitingTools = new();
    private readonly Dictionary<Guid, AgentPlanItem> _plans = new();
    private readonly Dictionary<string, AgentPlanItem> _namedPlans = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, AgentTurnStatsItem> _turnHeaders = new();
    private readonly Dictionary<Guid, AgentAssistantItem> _replyCandidates = new();
    // The turns that no message began, so there is none to send again.
    private readonly HashSet<Guid> _unaskedTurns = [];
    private readonly Func<AgentToolItem, Task>? _stopWork;
    private string? _projectDirectory;
    private readonly AgentMovedFiles? _movedFiles;
    private Guid? _stopWorkTurn;
    private AgentUserItem? _sending;
    private int _applying;

    public AgentThreadTimeline(Func<AgentToolItem, Task>? stopWork = null, string? projectDirectory = null, AgentMovedFiles? movedFiles = null)
    {
        _stopWork = stopWork;
        _projectDirectory = projectDirectory;
        _movedFiles = movedFiles;
        Items = new(_timeline);
    }

    // The project's folder has another path, which the items that are here already follow too.
    public void MoveTo(string? projectDirectory)
    {
        if (_projectDirectory == projectDirectory)
            return;
        _projectDirectory = projectDirectory;
        foreach (var tool in _tools.Values)
            tool.ProjectDirectory = projectDirectory;
        foreach (var surface in _surfaces.Values)
            surface.ProjectDirectory = projectDirectory;
        foreach (var assistant in _assistantItems)
            assistant.MoveTo(projectDirectory);
    }

    // Files that the items show or name have moved.
    public void FollowMovedFiles()
    {
        if (_movedFiles is null)
            return;
        foreach (var user in _timeline.OfType<AgentUserItem>())
            user.Follow(_movedFiles);
        foreach (var tool in _tools.Values)
            tool.FollowMovedFiles();
        foreach (var assistant in _assistantItems)
            assistant.FollowMovedFiles();
    }

    private AgentUserMessage Followed(AgentUserMessage message) => _movedFiles?.Move(message) ?? message;

    public ReadOnlyObservableCollection<AgentTimelineItemViewModel> Items { get; }
    public event Action? TurnLayoutChanged;
    public AgentContextUsage? ContextUsage { get; private set => Set(ref field, value); }
    // The last turn, when a limit of the provider's plan stopped it.
    public Guid? LimitedTurnId { get; private set => Set(ref field, value); }

    public void ResetContextUsage(bool keepWindow = true)
    {
        ContextUsage = new AgentContextUsage(0, keepWindow ? ContextUsage?.ContextWindowTokens : null, 0, 0, 0);
    }

    public void AddInteraction(AgentInteractionItem item) => _timeline.Add(item);

    // Shows the message of a turn that is about to start. The provider echoes it once its session is open, which can take a
    // while, and the item then stands for what it echoes.
    public void ShowSending(AgentTurnRequest request)
    {
        _sending = new AgentUserItem(Followed(new AgentUserMessage(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, request.Text,
            request.Attachments, request.IncludeSceneContext, request.Mentions, request.Notes)));
        _timeline.Add(_sending);
    }

    // Takes the message back whose turn did not start.
    public void TakeBackSending()
    {
        if (_sending is not { } sending)
            return;
        _sending = null;
        _timeline.Remove(sending);
        sending.Dispose();
    }

    public void SetStoppableTurn(Guid? turnId)
    {
        if (_stopWorkTurn == turnId)
            return;
        Guid? previous = _stopWorkTurn;
        _stopWorkTurn = turnId;
        foreach (var tool in _tools.Values)
        {
            if (tool.TurnId == previous || tool.TurnId == turnId)
                UpdateStopAction(tool);
        }
    }

    public bool ContainsTool(AgentToolItem tool)
        => _tools.TryGetValue((tool.TurnId, tool.ToolCallId), out var current) && ReferenceEquals(current, tool);

    public void Restore(IReadOnlyList<AgentTimelineEvent> entries)
        => RestorePrepared(entries, MergeAdjacentDeltas(entries));

    // Applies entries that were already merged. The merge only reads the recorded events, so a caller can run
    // MergeAdjacentDeltas off the UI thread and then build the timeline items here, on the thread that owns them.
    // The original entries give an interrupted turn its real last timestamp; the merged run keeps the first one so
    // that its item starts and replays from where it began.
    // work is what still goes on in the background, whose commands have no end in the entries yet.
    internal void RestorePrepared(IReadOnlyList<AgentTimelineEvent> entries, IReadOnlyList<AgentTimelineEvent> mergedEntries,
        AgentBackgroundWorkChanged? work = null)
    {
        Clear();
        SetInBackground(work?.Running);
        var permissions = new Dictionary<string, AgentPermissionRequest>(StringComparer.Ordinal);
        foreach (var entry in mergedEntries)
        {
            switch (entry)
            {
                case AgentPermissionRequested permission:
                    permissions[permission.Request.RequestId] = permission.Request;
                    ClearReplyCandidate(permission);
                    break;
                case AgentPermissionResolved resolution:
                    if (permissions.Remove(resolution.RequestId, out var request) && resolution.WasPresented != false)
                    {
                        var item = new AgentPermissionItem(request);
                        item.Respond(resolution.Decision);
                        _timeline.Add(item);
                    }
                    break;
                case AgentUserQuestionResolved { TurnId: { } turnId } question:
                    _timeline.Add(new AgentQuestionItem(turnId, question.Answered));
                    break;
                default:
                    ApplyEntry(entry);
                    break;
            }
        }
        if (_activityTurn is { } unfinished && entries.LastOrDefault(entry => entry.TurnId == unfinished) is { } last)
        {
            ClearReplyCandidate(last);
            FinishActivity(last);
            FinishTools(unfinished, AgentToolStatus.Cancelled);
            TurnLayoutChanged?.Invoke();
        }

        // A turn the app ended during before later turns ran has no terminal event either.
        foreach (AgentTimelineEvent end in entries
                     .Where(entry => entry.TurnId is { } id && _turnHeaders.TryGetValue(id, out var header) && header.IsRunning)
                     .GroupBy(entry => entry.TurnId).Select(turn => turn.Last()).ToArray())
            FinishActivity(end);
        Guid?[] interrupted = [.. _tools.Values.Where(tool => tool.IsInProgress && !IsInBackground(tool))
            .Select(tool => tool.TurnId).Distinct()];
        foreach (Guid? turnId in interrupted)
            FinishTools(turnId, AgentToolStatus.Cancelled);
        if (interrupted.Length > 0)
            TurnLayoutChanged?.Invoke();
    }

    // Joins each run of adjacent deltas that belong to one message, and leaves the rest as it is.
    internal static IReadOnlyList<AgentTimelineEvent> MergeAdjacentDeltas(IReadOnlyList<AgentTimelineEvent> entries)
    {
        List<AgentTimelineEvent>? merged = null;
        for (int i = 0; i < entries.Count; i++)
        {
            AgentTimelineEvent entry = entries[i];
            if (i + 1 >= entries.Count || !CanMerge(entry, entries[i + 1]))
            {
                merged?.Add(entry);
                continue;
            }

            if (merged is null)
            {
                merged = new List<AgentTimelineEvent>(entries.Count);
                for (int copy = 0; copy < i; copy++)
                    merged.Add(entries[copy]);
            }

            var text = new StringBuilder(DeltaText(entry));
            while (i + 1 < entries.Count && CanMerge(entry, entries[i + 1]))
                text.Append(DeltaText(entries[++i]));
            merged.Add(WithText(entry, text.ToString()));
        }
        return merged ?? entries;
    }

    // Also joins the deltas that arrive in one UI pass: see AgentThreadController.DrainPendingTimeline.
    internal static bool CanMerge(AgentTimelineEvent first, AgentTimelineEvent next) => (first, next) switch
    {
        (AgentReasoningDelta a, AgentReasoningDelta b) =>
            a.ThreadId == b.ThreadId && a.TurnId == b.TurnId && a.ParentToolCallId == b.ParentToolCallId,
        (AgentAssistantTextDelta a, AgentAssistantTextDelta b) =>
            a.ThreadId == b.ThreadId && a.TurnId == b.TurnId
            && a.MessageId == b.MessageId && a.ParentToolCallId == b.ParentToolCallId,
        _ => false
    };

    internal static string DeltaText(AgentTimelineEvent entry) => entry switch
    {
        AgentReasoningDelta reasoning => reasoning.Text,
        AgentAssistantTextDelta delta => delta.Text,
        _ => ""
    };

    internal static AgentTimelineEvent WithText(AgentTimelineEvent entry, string text) => entry switch
    {
        AgentReasoningDelta reasoning => reasoning with { Text = text },
        AgentAssistantTextDelta delta => delta with { Text = text },
        _ => entry
    };

    public void Clear()
    {
        _inBackground.Clear();
        ResetBackgroundWork(null);
        ClearActivity();
        foreach (var tool in _tools.Values)
            tool.Dispose();
        foreach (var user in _timeline.OfType<AgentUserItem>())
            user.Dispose();
        foreach (var assistant in _assistantItems)
            assistant.Dispose();
        _assistantItems.Clear();
        _tools.Clear();
        _surfaces.Clear();
        _waitingTools.Clear();
        _messages.Clear();
        _plans.Clear();
        _namedPlans.Clear();
        _turnHeaders.Clear();
        _replyCandidates.Clear();
        _unaskedTurns.Clear();
        _sending = null;
        ContextUsage = null;
        LimitedTurnId = null;
        _timeline.Clear();
    }

    // Whether an entry is being applied. It changes the rows and the activity in steps, which agree on what the agent does
    // only once all are taken, and ActivityRow is then told to have changed.
    internal bool IsApplying => _applying > 0;

    public void ApplyEntry(AgentTimelineEvent entry)
    {
        _applying++;
        try
        {
            Apply(entry);
        }
        finally
        {
            _applying--;
        }

        if (_applying == 0)
            Notify(nameof(ActivityRow));
    }

    private void Apply(AgentTimelineEvent entry)
    {
        // Approval and question cards come from runtime callbacks. The persisted stream also includes automatically decided requests.
        switch (entry)
        {
            case AgentBackgroundWorkChanged work:
                ApplyBackgroundWork(work.Running);
                break;
            case AgentTurnStarted turnStarted:
                LimitedTurnId = null;
                ResetBackgroundWork(turnStarted.TurnId);
                StartActivity(turnStarted);
                if (turnStarted is { IsContinuation: true, TurnId: { } unasked })
                {
                    _unaskedTurns.Add(unasked);
                    _timeline.Add(new AgentTimelineDividerItem(unasked, AgentStrings.ContinuedAfterBackgroundWork, Icon.ArrowForward));
                    AddTurnHeader(unasked, turnStarted.Timestamp, segment: 0);
                }
                break;
            case AgentUserMessage user:
                ResetBackgroundWork(user.TurnId);
                StartActivity(user);
                int segment = 0;
                if (user.TurnId is { } steeredTurn && _turnHeaders.TryGetValue(steeredTurn, out var previous))
                {
                    FinishReasoning(user, null);
                    ClearReplyCandidate(user);
                    if (previous.IsRunning)
                        previous.Finish(user);
                    segment = previous.Segment + 1;
                }
                if (_sending is { } sending && sending.TurnId == user.TurnId && sending.Text == user.Text)
                    _sending = null;
                else
                    _timeline.Add(new AgentUserItem(Followed(user)));
                if (user.TurnId is { } turnId)
                {
                    _unaskedTurns.Remove(turnId);
                    AddTurnHeader(turnId, segment == 0 ? _activityStartedAt : user.Timestamp, segment);
                }
                break;
            case AgentAssistantTextDelta text:
                RecordResponse(text, text.ParentToolCallId);
                var streaming = GetAssistantItem(text, text.ParentToolCallId, text.MessageId, out var streamParent);
                streaming.Append(text.Text);
                RecordReplyCandidate(text, streaming, streamParent);
                streamParent?.UpdateScopedActivity(text.Text);
                break;
            case AgentAssistantMessageCompleted message:
                RecordResponse(message, message.ParentToolCallId);
                var reply = GetAssistantItem(message, message.ParentToolCallId, message.MessageId, out var messageParent);
                reply.Complete(message.Text);
                RecordReplyCandidate(message, reply, messageParent);
                messageParent?.UpdateScopedActivity(message.Text);
                break;
            case AgentReasoningDelta reasoning:
                var reasoningParent = GetScope(reasoning, reasoning.ParentToolCallId);
                if (reasoningParent is null)
                    ClearReplyCandidate(reasoning);
                var thought = RecordReasoning(reasoning, reasoningParent);
                if (reasoningParent is not null)
                {
                    reasoningParent.UpdateScopedActivity(thought.Heading ?? reasoning.Text);
                    TrackBackgroundWork(reasoningParent);
                }
                break;
            case AgentToolCallStarted started:
                var startingTool = GetTool(started, started.ToolCallId, started.ParentToolCallId, started);
                UpdateGrouping(startingTool);
                RecordToolActivity(started, startingTool, started.ParentToolCallId);
                break;
            case AgentToolCallUpdated updated:
                var updatingTool = GetTool(updated, updated.ToolCallId, updated.ParentToolCallId);
                updatingTool.Update(updated.Status, updated.Message);
                UpdateGrouping(updatingTool);
                RecordToolActivity(updated, updatingTool, updated.ParentToolCallId);
                break;
            case AgentToolCallCompleted completed:
                var completedTool = GetTool(completed, completed.ToolCallId, completed.ParentToolCallId);
                var promotedSurface = completedTool.Complete(completed);
                UpdateGrouping(completedTool);
                RecordToolActivity(completed, completedTool, completed.ParentToolCallId);
                if (promotedSurface is not null)
                    RecordPromotedSurface(completed, promotedSurface);
                break;
            case AgentTurnPhaseChanged phase:
                ChangePhase(phase, phase.Phase, phase.ToolName);
                break;
            case AgentPermissionRequested or AgentUserQuestionRequested:
                ClearReplyCandidate(entry);
                break;
            case AgentContextUsageUpdated usage:
                ContextUsage = usage.Usage;
                break;
            case AgentContextCompacted compacted:
                ChangePhase(compacted, AgentTurnPhase.Thinking);
                _timeline.Add(new AgentTimelineDividerItem(compacted.TurnId, AgentStrings.ContextCompacted, Icon.ArrowMinimize));
                break;
            case AgentThreadModelChanged changed:
                _timeline.Add(new AgentModelChangeItem(changed));
                break;
            case AgentThreadProviderChanged changed:
                ResetContextUsage(keepWindow: false);
                _timeline.Add(new AgentProviderChangeItem(changed));
                break;
            case AgentThreadMoved moved:
                ResetContextUsage(keepWindow: false);
                // The message that goes on with the conversation is shown already.
                _timeline.Insert(
                    _sending is { } next ? _timeline.IndexOf(next) : _timeline.Count,
                    new AgentTimelineDividerItem(moved.TurnId, string.Format(CultureInfo.CurrentCulture, AgentStrings.ContinuedOnComputer, moved.Computer), Icon.ArrowSwap));
                break;
            case AgentContextCleared cleared:
                ResetContextUsage();
                _timeline.Add(new AgentTimelineDividerItem(cleared.TurnId, AgentStrings.ContextCleared, Icon.ArrowReset));
                break;
            case AgentCompactionStarted started:
                StartActivity(started);
                ChangePhase(started, AgentTurnPhase.Compacting);
                break;
            case AgentCompactionCompleted compacted:
                FinishActivity(compacted);
                if (compacted.Succeeded)
                {
                    if (compacted.UsedHandoff)
                        ResetContextUsage();
                    else
                        ContextUsage = compacted.ContextUsage ?? new AgentContextUsage(ContextWindowTokens: ContextUsage?.ContextWindowTokens);
                    _timeline.Add(new AgentTimelineDividerItem(compacted.TurnId, AgentStrings.ContextCompacted, Icon.ArrowMinimize));
                }
                break;
            case AgentPlanRemoved removed:
                if (_namedPlans.Remove(removed.PlanId, out var removedPlan))
                    _timeline.Remove(removedPlan);
                break;
            case AgentPlanUpdated { PlanId: { } planId } named:
                if (_namedPlans.TryGetValue(planId, out var planCard))
                {
                    planCard.Entry = named;
                }
                else
                {
                    planCard = new AgentPlanItem(named);
                    _namedPlans.Add(planId, planCard);
                    _timeline.Add(planCard);
                }
                break;
            case AgentPlanUpdated plan:
                if (plan.TurnId is Guid id && _plans.TryGetValue(id, out var existing))
                {
                    if (plan.Steps.Count > 0)
                        existing.Entry = plan;
                    else if (_plans.Remove(id))
                        _timeline.Remove(existing);
                }
                else if (plan.Steps.Count > 0)
                {
                    var item = new AgentPlanItem(plan);
                    if (plan.TurnId is Guid planTurnId)
                        _plans.Add(planTurnId, item);
                    _timeline.Add(item);
                }
                break;
            case AgentUiSurfaceStateChanged state:
                if (_surfaces.TryGetValue((state.SurfaceTurnId, state.ToolCallId), out var card)
                    && card.Surface.SurfaceId == state.SurfaceId)
                {
                    if (state.SelectedOptionId is { } optionId)
                        card.Choices.Choose(optionId);
                    if (state.IsFormCompletion)
                        card.Choices.CompleteForm(new AgentUiFormResult(state.FormSkipped, state.FormSkipped ? null : state.FormValues));
                }
                else if (state.SelectedOptionId is { } inlineOptionId
                    && _tools.TryGetValue((state.SurfaceTurnId, state.ToolCallId), out var tool)
                    && tool.RichSurface?.SurfaceId == state.SurfaceId)
                {
                    tool.SurfaceChoices.Choose(inlineOptionId);
                }
                break;
            case AgentTurnHistoryRecorded { TransactionCount: > 0 } history:
                _timeline.Add(new AgentHistoryRecordItem(history));
                break;
            case AgentErrorNotice notice:
                AddNotice(notice.TurnId, notice.Message, FAInfoBarSeverity.Warning);
                break;
            case AgentTurnCompleted turnCompleted:
                FinishActivity(turnCompleted);
                if (turnCompleted.ContextUsage is { } contextUsage)
                    ContextUsage = contextUsage;
                if (turnCompleted.TurnId is { } completedId && _replyCandidates.Remove(completedId, out var assistant)
                    && !string.IsNullOrWhiteSpace(assistant.Text))
                {
                    assistant.MarkFinal(canRetry: !_unaskedTurns.Contains(completedId));
                    if (_turnHeaders.TryGetValue(completedId, out var section)
                        && _timeline.IndexOf(assistant) < _timeline.IndexOf(section))
                    {
                        _timeline.Remove(assistant);
                        _timeline.Add(assistant);
                    }
                }
                TurnLayoutChanged?.Invoke();
                break;
            case AgentTurnFailed failed:
                ClearReplyCandidate(failed);
                FinishActivity(failed);
                FinishTools(failed.TurnId, AgentToolStatus.Failed);
                AddNotice(failed.TurnId, failed.Error, FAInfoBarSeverity.Error);
                LimitedTurnId = failed.DiagnosticKind == AgentDiagnosticKind.RateLimited ? failed.TurnId : null;
                break;
            case AgentTurnCancelled cancelled:
                ClearReplyCandidate(cancelled);
                FinishActivity(cancelled);
                FinishTools(cancelled.TurnId, AgentToolStatus.Cancelled);
                AddNotice(cancelled.TurnId, AgentStrings.TurnStopped, FAInfoBarSeverity.Informational);
                break;
        }
    }

    private void AddTurnHeader(Guid turnId, DateTimeOffset startedAt, int segment)
    {
        var header = new AgentTurnStatsItem(turnId, startedAt, segment);
        _turnHeaders[turnId] = header;
        _timeline.Add(header);
    }

    private void RecordReplyCandidate(AgentTimelineEvent entry, AgentAssistantItem message, AgentToolItem? parent)
    {
        // Text copies the whole reply, so the item that already is the candidate is not read again.
        if (parent is null && entry.TurnId is { } turnId
            && !(_replyCandidates.TryGetValue(turnId, out var current) && ReferenceEquals(current, message))
            && !string.IsNullOrWhiteSpace(message.Text))
            _replyCandidates[turnId] = message;
    }

    private void ClearReplyCandidate(AgentTimelineEvent entry)
    {
        if (entry.TurnId is { } turnId)
            _replyCandidates.Remove(turnId);
    }

    private AgentAssistantItem GetAssistantItem(AgentTimelineEvent entry, string? parentId, string? messageId, out AgentToolItem? parent)
    {
        parent = GetScope(entry, parentId);
        var key = (entry.TurnId, parentId, messageId);
        if (!_messages.TryGetValue(key, out var item) || (messageId is null && item.ReceivedCompletion))
        {
            item = new AgentAssistantItem(entry.TurnId, entry.Timestamp, _projectDirectory) { MovedFiles = _movedFiles };
            _messages[key] = item;
            _assistantItems.Add(item);
            (parent?.Children ?? _timeline).Add(item);
            if (parent is not null)
                TrackBackgroundWork(parent);
        }
        return item;
    }

    // A transcript can begin before the corresponding tool_use message. Keep it scoped immediately.
    private AgentToolItem? GetScope(AgentTimelineEvent entry, string? parentId)
        => string.IsNullOrEmpty(parentId) ? null : GetTool(entry, parentId, null);

    private AgentToolItem GetTool(AgentTimelineEvent entry, string toolCallId, string? parentId, AgentToolCallStarted? description = null)
    {
        var key = (entry.TurnId, toolCallId);
        bool exists = _tools.TryGetValue(key, out var tool);
        if (tool is null)
        {
            tool = new AgentToolItem(description ?? new AgentToolCallStarted(
                entry.ThreadId, entry.TurnId, entry.Timestamp, toolCallId, AgentStrings.Tool), _runningToolFormat)
            {
                ProjectDirectory = _projectDirectory,
                MovedFiles = _movedFiles
            };
            UpdateStopAction(tool);
            _tools.Add(key, tool);
        }
        else if (description is not null)
            tool.Describe(description);

        if (tool.Parent is null && !string.IsNullOrEmpty(parentId) && parentId != toolCallId)
        {
            var parentKey = (entry.TurnId, parentId);
            if (_tools.TryGetValue(parentKey, out var parent))
                AttachTool(tool, parent);
            else
            {
                if (!_waitingTools.TryGetValue(parentKey, out var waiting))
                    _waitingTools.Add(parentKey, waiting = []);
                if (!waiting.Contains(tool))
                    waiting.Add(tool);
            }
        }

        if (!exists && tool.Parent is null)
            _timeline.Add(tool);
        if (_waitingTools.Remove(key, out var children))
        {
            foreach (var child in children)
                AttachTool(child, tool);
        }

        TrackBackgroundWork(tool);
        return tool;
    }

    private void AttachTool(AgentToolItem child, AgentToolItem parent)
    {
        if (child.Parent is not null)
            return;
        for (var ancestor = parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ReferenceEquals(ancestor, child))
                return;
        }

        child.Parent = parent;
        UpdateGrouping(child);
        int index = _timeline.IndexOf(child);
        if (index >= 0)
        {
            _timeline.RemoveAt(index);
            if (index > 0)
                GroupWithNeighbors(_timeline[index - 1]);
            else if (index < _timeline.Count)
                GroupWithNeighbors(_timeline[index]);
        }
        parent.Children.Add(child);
        UpdateGrouping(parent);
        TrackBackgroundWork(parent);
    }

    public void AddNotice(Guid? turnId, string message, FAInfoBarSeverity severity)
    {
        if (_timeline.LastOrDefault() is AgentNoticeItem previous && previous.TurnId == turnId && previous.Message == message)
            return;
        _timeline.Add(new AgentNoticeItem(turnId, message, severity));
    }

    // Ends what the turn did not, but for the commands that go on in the background.
    private void FinishTools(Guid? turnId, AgentToolStatus status)
    {
        foreach (var tool in _tools.Values.Where(tool => tool.TurnId == turnId && !IsInBackground(tool)))
        {
            tool.FinishIfRunning(status);
            UpdateGrouping(tool);
        }
    }

    private void RecordPromotedSurface(AgentToolCallCompleted completed, AgentUiSurface surface)
    {
        var key = (completed.TurnId, completed.ToolCallId);
        if (_surfaces.TryGetValue(key, out var existing))
        {
            existing.UpdateSurface(surface);
            return;
        }

        var item = new AgentSurfaceItem(completed.TurnId, completed.ToolCallId, surface, _projectDirectory) { MovedFiles = _movedFiles };
        _surfaces[key] = item;
        _timeline.Add(item);
    }
}
