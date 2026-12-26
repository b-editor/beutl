using Avalonia.Media.Imaging;
using Beutl.Agents;
using Beutl.Configuration;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private static readonly StringComparer s_pathComparer = AgentThreadSessionHub.PathComparer;

    internal event Action? FocusRequested;

    // A message goes from this tab straight into the timeline.
    internal event Action? MessageSent;
    internal bool HasPendingComposerFocus { get; set; }

    public bool IncludeSceneContext
    {
        get;
        set
        {
            if (Set(ref field, value))
                MarkDraftChanged();
        }
    } = true;

    public string? Prompt
    {
        get;
        set
        {
            if (!Set(ref field, value))
                return;
            // Not for a draft that comes back as the tab opens, for which no CLI should start.
            if (!_restoringDraft && !string.IsNullOrWhiteSpace(value))
            {
                _ = PrepareNodeAsync();
                _ = RequestUsageLimitsAsync();
            }
            if (!_recallingPrompt)
            {
                ResetPromptHistory();
                MarkDraftChanged();
            }
            NotifyPromptActions();
        }
    }

    public string PromptPlaceholder =>
        HasNotes ? AgentStrings.ReviewNotesPrompt
        : IsRunning ? AgentStrings.RunningPrompt
        : PredictedMessage ?? AgentStrings.Prompt;

    // What the agent expects the user to write next, for as long as nothing is written. Tab takes it over.
    public string? PredictedMessage =>
        _host.SuggestNextMessage && !IsRunning && !HasNotes && _attachments.Count == 0 && string.IsNullOrEmpty(Prompt)
            ? _controller?.PredictedMessage
            : null;

    public string? PredictedMessageHelp =>
        PredictedMessage is { } message ? string.Format(AgentStrings.PredictedMessageHelp, message) : null;
    public bool CanStop => _controller is { IsRunning: true, IsStopping: false };
    public AgentComposerSendKey ComposerSendKey => _host.ComposerSendKey;
    private bool HasPromptContent =>
        !string.IsNullOrWhiteSpace(Prompt) || HasNotes || _attachments.Any(item => item.IsPastedText);
    private bool HasContextCommand => ContextCommand(Prompt) is not null;
    private bool CanSubmitPrompt =>
        CanManage
        && ShowComposer
        && (_controller?.CanSubmit ?? true)
        && (HasContextCommand ? CanManageContext : SelectedProvider?.IsAvailable == true && HasPromptContent);
    private bool SendSteers => IsRunning && _host.SteerOnSend;
    public bool CanSend => CanSubmitPrompt && (!SendSteers || CanPromoteQueuedMessage);
    private bool CanSendAlternate => IsRunning && CanSubmitPrompt && (SendSteers || CanPromoteQueuedMessage);
    public bool ShowSendButton => !IsRunning || HasPromptContent;
    public string SendLabel =>
        SendSteers ? AgentStrings.SteerNow
        : IsRunning ? AgentStrings.QueueMessage
        : AgentStrings.Send;
    public string SendTooltip
    {
        get
        {
            if (!IsRunning)
                return SendLabel;

            string modifier = OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";
            string shortcut =
                ComposerSendKey == AgentComposerSendKey.CtrlEnter ? $"{modifier}+Shift+Enter" : $"{modifier}+Enter";
            return $"{SendLabel}\n{string.Format(SendSteers ? AgentStrings.QueuePromptShortcut : AgentStrings.SteerPromptShortcut, shortcut)}";
        }
    }

    internal void ApplyStarterPrompt(AgentStarterPrompt starter)
    {
        if (CanManage)
            Prompt = starter.Prompt;
    }

    internal async Task PopulateComposerAsync(
        IReadOnlyList<AgentContextMention>? mentions = null,
        bool captureFrame = false,
        string? filePath = null,
        string? message = null
    )
    {
        await InitializeAsync();
        // A thread change can still be restoring its draft. Apply this input to the draft once it is ready.
        while (_managementCompletion is { } pending)
            await pending.Task;

        await ManageAsync(async ct =>
        {
            if (mentions is { Count: > 0 })
            {
                string text = Prompt ?? string.Empty;
                string separator = text.Length == 0 || char.IsWhiteSpace(text[^1]) ? string.Empty : " ";
                var tokens = mentions.Select(mention => RegisterMention(mention, MentionToken(mention)));
                Prompt = text + separator + string.Join(' ', tokens) + " ";
            }
            if (message is not null)
                Prompt = string.IsNullOrWhiteSpace(Prompt) ? message : $"{Prompt.TrimEnd()}\n\n{message}";
            if (captureFrame)
            {
                await CaptureFrameIntoDraftAsync(ct);
                IncludeSceneContext = true;
            }
            if (filePath is not null)
                await AddAttachmentAsync(new AgentAttachedFile(filePath), ct);
        });

        if (!_disposed)
        {
            HasPendingComposerFocus = true;
            FocusRequested?.Invoke();
        }
    }

    public Task CaptureFrameAsync() => ManageAsync(CaptureFrameIntoDraftAsync);

    private async Task CaptureFrameIntoDraftAsync(CancellationToken ct)
    {
        var file = await _host.CaptureFrameAsync(_editor, ct);
        await AddAttachmentAsync(file, ct);
    }

    internal Task PickFilesAsync(Func<Task<IReadOnlyList<string>>> pick) =>
        ManageAsync(async ct => await AddFilesAsync(await pick(), ct));

    internal Task AddFilesAsync(IReadOnlyList<string> paths) => ManageAsync(ct => AddFilesAsync(paths, ct));

    private async Task AddFilesAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        foreach (string path in paths)
        {
            ct.ThrowIfCancellationRequested();
            await AddAttachmentAsync(new AgentAttachedFile(Path.GetFullPath(path)), ct);
        }
    }

    internal Task PasteImageAsync(Bitmap image) =>
        ManageAsync(async ct => await AddAttachmentAsync(await _host.SavePastedImageAsync(image, ct), ct));

    internal Task PasteTextAsync(string text) =>
        ManageAsync(async ct => await AddAttachmentAsync(await _host.SavePastedTextAsync(text, ct), ct));

    internal void ReportPasteError(Exception ex)
    {
        s_logger.LogWarning(ex, "Could not read the agent composer clipboard.");
        if (!_disposed)
            SetError(AgentStrings.PasteFailed);
    }

    private async Task AddAttachmentAsync(AgentAttachedFile file, CancellationToken ct)
    {
        if (_disposed || _attachments.Any(item => s_pathComparer.Equals(item.Path, file.Path)))
            return;
        var attachment = await Task.Run(() => AgentAttachment.CreateFile(file, RemoveAttachment), ct);
        if (ct.IsCancellationRequested)
        {
            attachment.Dispose();
            ct.ThrowIfCancellationRequested();
        }
        _attachments.Add(attachment);
        RemovePendingSyncedAttachment(attachment.Path);
        MarkAttachmentsChanged();
    }

    private void RemoveAttachment(AgentAttachment item)
    {
        if (_attachments.Remove(item))
        {
            item.Dispose();
            MarkAttachmentsChanged();
            DeleteUnsentAttachment(item.Path);
        }
    }

    // Deletes a file the composer saved and no message sent, unless a draft still lists it (#4930).
    private void DeleteUnsentAttachment(string path)
    {
        if (!_sessions.DraftsList(path))
            _host.DeleteUnsentAttachment(path);
    }

    private void ClearAttachments()
    {
        bool hadPending = _pendingSyncedAttachments.Count > 0;
        CancelDraftSync();
        var attachments = _attachments.ToArray();
        _attachments.Clear();
        foreach (var attachment in attachments)
            attachment.Dispose();
        if (attachments.Length > 0 || hadPending)
            MarkAttachmentsChanged();
    }

    public Task SendAsync() => SendOnceNotesArriveAsync(() => CanSend, () => SubmitAsync(SendSteers));

    public Task SendAlternateAsync() =>
        SendOnceNotesArriveAsync(() => CanSendAlternate, () => SubmitAsync(!SendSteers));

    // The note made last can still wait for its picture.
    private async Task SendOnceNotesArriveAsync(Func<bool> canSend, Func<Task> send)
    {
        if (!canSend())
            return;
        if (AwaitsNotes)
        {
            Guid? threadId = _selectedThread?.Id;
            await ReviewSession!.Added;
            // Another thread that was chosen meanwhile has a draft of its own, which nobody has sent.
            if (_selectedThread?.Id != threadId || !canSend())
                return;
        }
        await send();
    }

    private async Task SubmitAsync(bool steer, DateTimeOffset? sendAt = null)
    {
        if (ContextCommand(Prompt) is { } command)
        {
            Prompt = null;
            await (command == "/compact" ? CompactContextAsync() : ClearContextAsync());
            return;
        }
        if (SelectedProvider is not { } selected)
            return;

        AgentReviewNote[]? notes = HasNotes ? [.. _notes.Select(item => item.Note)] : null;
        string text =
            Prompt?.Trim() is { Length: > 0 } prompt ? prompt
            : notes is not null ? AgentReviewNoteItem.TextOf(notes.Length)
            : AgentStrings.PastedText;
        Guid? originalThreadId = _selectedThread?.Id;
        var originalController = _controller;
        var snapshots = _attachments.Select(attachment => attachment.Snapshot()).ToList();
        // The message owns these files from here, even if the composer lets go of them while it waits to be sent (#4930).
        _host.MarkAttachmentsSent([
            .. snapshots.Select(snapshot => snapshot.Path),
            .. _pendingSyncedAttachments.Select(pending => pending.Path),
            .. (notes ?? []).Select(note => note.ImagePath).OfType<string>(),
        ]);
        if (_pendingSyncedAttachments.Count > 0)
        {
            var pendingFiles = _pendingSyncedAttachments
                .Where(pending => !snapshots.Any(item => s_pathComparer.Equals(item.Path, pending.Path)))
                .ToArray();
            if (pendingFiles.Length > 0)
            {
                bool loadedPending = false;
                await ManageAsync(async ct =>
                {
                    var loaded = await Task.Run(
                        () =>
                        {
                            var built = new List<AgentUserAttachment>(pendingFiles.Length);
                            foreach (var pending in pendingFiles)
                            {
                                ct.ThrowIfCancellationRequested();
                                using var attachment = AgentAttachment.CreateFile(pending, static _ => { });
                                built.Add(attachment.Snapshot());
                            }
                            return built;
                        },
                        ct
                    );
                    snapshots.AddRange(loaded);
                    loadedPending = true;
                });
                if (
                    !loadedPending
                    || _disposed
                    || _selectedThread?.Id != originalThreadId
                    || !ReferenceEquals(_controller, originalController)
                )
                    return;
            }
        }
        var message = new AgentQueuedMessage(
            _editor,
            selected.Descriptor,
            text,
            IncludeSceneContext,
            snapshots,
            GetInvokedProviderSkills(text),
            GetAcceptedMentions(text),
            notes
        )
        {
            SendAt = sendAt,
        };
        string titleText = AgentReviewNoteItem.TitleTextOf(text, notes);
        SetError(null);
        if (_controller is null)
        {
            await ManageAsync(async ct =>
            {
                var model = EffectiveModel;
                string? title = AgentThreadTitleGenerator.MakeTitle(titleText);
                var thread = await _host.Runtime.CreateThreadAsync(
                    _projectPath,
                    selected.Descriptor,
                    title ?? AgentStrings.NewThread,
                    _permissionMode.Mode,
                    model.Id,
                    ct,
                    model.Effort,
                    hasPlaceholderTitle: title is null,
                    hasAutomaticTitle: title is not null
                );
                ReplaceThread(thread);
                await LoadThreadAsync(thread, ct, sendingDraft: true);
                IncludeSceneContext = message.IncludeSceneContext;
            });
        }
        else if (
            _selectedThread is { HasPlaceholderTitle: true } thread
            && AgentThreadTitleGenerator.MakeTitle(titleText) is { } title
        )
        {
            await RenameThreadAsync(thread, title, isAutomatic: true);
        }

        if (
            _disposed
            || _controller is not { CanSubmit: true } controller
            || SelectedProvider is not { IsAvailable: true } currentProvider
        )
            return;
        message.SetProvider(currentProvider.Descriptor);
        Prompt = null;
        RestoreAcceptedMentions(null);
        ResetPromptHistory();
        ClearAttachments();
        SetNotes(null);
        if (steer || (!IsRunning && !message.IsKeptForLater))
            MessageSent?.Invoke();
        if (steer)
            await controller.SteerAsync(message);
        else
            await controller.SubmitAsync(message);
    }

    public Task StopAsync() => _controller?.StopAsync() ?? Task.CompletedTask;

    private void NotifyPromptActions()
    {
        Notify(nameof(CanSend), nameof(ShowSendButton), nameof(CanEditQueuedMessage));
        NotifyPlaceholder();
        UpdateUsage();
    }

    private void NotifyPlaceholder() =>
        Notify(nameof(PredictedMessage), nameof(PredictedMessageHelp), nameof(PromptPlaceholder));

    private void NotifySendActions() =>
        Notify(nameof(CanSend), nameof(ShowSendButton), nameof(SendLabel), nameof(SendTooltip));
}
