using System.Text.Json;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab;

// What a phone does to a project's agent threads (#5540), through the project's thread sessions as its Agent tabs do, so
// a turn a phone starts runs as one sent from a tab and shows live in the tabs that show its thread. Runs on the UI thread.
internal static class AgentThreadRemoteControl
{
    // A thread with a placeholder title, which the first message names as it does in a tab.
    public static async Task<AgentThreadMetadata> CreateThreadAsync(IAgentWorkspaceHost host, string projectPath,
        AgentProviderDescriptor provider, string? model, string? reasoningEffort, AgentPermissionMode? mode,
        CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        var thread = await host.Runtime.CreateThreadAsync(projectPath, provider, AgentStrings.NewThread,
            mode ?? host.DefaultPermissionMode, model, cancellationToken, reasoningEffort, hasPlaceholderTitle: true);
        host.ThreadSessions.ForProject(projectPath).PublishMetadata(thread);
        return thread;
    }

    // Sends text as a tab's composer does: it starts a turn, or waits in the thread's queue while one runs. The turn works
    // in the newest open Agent tab of the project, else in editor, else with no editor. Returns the started turn's ID,
    // null when the message was queued. turnId is the ID that the turn gets, when the sender has chosen one.
    public static async Task<Guid?> SendAsync(IAgentWorkspaceHost host, string projectPath, AgentThreadMetadata thread,
        AgentProviderDescriptor provider, string text, IEditorContext? editor, CancellationToken cancellationToken,
        IReadOnlyList<AgentUserAttachment>? attachments = null, Guid? turnId = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        AgentProjectThreadSessions project = host.ThreadSessions.ForProject(projectPath);
        AgentThreadController controller = project.GetOrCreate(host, thread.Id);
        try
        {
            await controller.LoadAsync(thread, cancellationToken);
            // The sender asks once more when it has not heard the answer. The turn can be over by then.
            if (turnId is { } chosen && controller.HasTurn(chosen))
                return controller.QueuedMessages.Any(message => message.TurnId == chosen) ? null : chosen;
            if (thread.HasPlaceholderTitle && AgentThreadTitleGenerator.MakeTitle(text) is { } title)
                project.PublishMetadata(await host.Runtime.RenameThreadAsync(projectPath, thread.Id, title, cancellationToken, isAutomatic: true));
            // A turn the runtime runs for someone other than the tabs, such as a compaction, cannot take a queued message.
            if (!controller.CanSubmit
                || (!controller.IsRunning && host.Runtime.GetActiveThreads().Any(active => active.ThreadId == thread.Id)))
                throw new InvalidOperationException(AgentStrings.ThreadBusy);

            bool queued = controller.IsRunning;
            var message = new AgentQueuedMessage(project.NewestEditor ?? editor, provider, text, includeSceneContext: true,
                attachments ?? [], [], null)
            {
                TurnId = turnId,
            };
            // Starts the run at once; the task ends with the run, which reports its own failures in the thread.
            _ = controller.SubmitAsync(message);
            if (attachments is { Count: > 0 })
                host.MarkAttachmentsSent(attachments.Select(attachment => attachment.Path));
            return queued ? null : controller.ActiveTurnId;
        }
        finally
        {
            project.ReleaseIfIdle(thread.Id);
        }
    }

    // Changes what the user can change of a thread in a tab. Null leaves something as it is. Throws an InvalidOperationException for what
    // cannot change while a turn runs.
    public static async Task<AgentThreadMetadata> EditAsync(IAgentWorkspaceHost host, string projectPath, AgentThreadMetadata thread, string? title,
        bool? isPinned, bool? isArchived, (AgentProviderDescriptor Provider, string? Model, string? Effort)? model, AgentPermissionMode? mode,
        CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        AgentProjectThreadSessions project = host.ThreadSessions.ForProject(projectPath);
        if (model is not null || mode is not null)
        {
            AgentThreadController controller = project.GetOrCreate(host, thread.Id);
            try
            {
                await controller.LoadAsync(thread, cancellationToken);
                if (!controller.TryBeginConfiguration())
                    throw new InvalidOperationException(AgentStrings.ThreadBusy);
                try
                {
                    if (model is { } chosen)
                    {
                        if (chosen.Provider.Id != thread.ProviderId)
                            thread = await controller.SetProviderAsync(chosen.Provider, chosen.Model, cancellationToken);
                        if ((thread.Model, thread.ReasoningEffort) != (chosen.Model, chosen.Effort))
                            thread = await controller.SetModelAsync(chosen.Model, chosen.Effort, cancellationToken);
                    }
                    if (mode is { } permissions)
                        thread = await host.Runtime.SetPermissionModeAsync(projectPath, thread.Id, permissions, cancellationToken);
                }
                finally
                {
                    controller.EndConfiguration();
                }
            }
            finally
            {
                project.ReleaseIfIdle(thread.Id);
            }
        }

        if (title is not null)
            thread = await host.Runtime.RenameThreadAsync(projectPath, thread.Id, title, cancellationToken);
        if (isPinned is { } pinned)
            thread = await host.Runtime.SetPinnedAsync(projectPath, thread.Id, pinned, cancellationToken);
        if (isArchived is { } archived)
            thread = await host.Runtime.SetArchivedAsync(projectPath, thread.Id, archived, cancellationToken);
        project.PublishMetadata(thread);
        return thread;
    }

    // Throws an InvalidOperationException while a turn runs.
    public static async Task DeleteAsync(IAgentWorkspaceHost host, string projectPath, Guid threadId, CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        AgentProjectThreadSessions project = host.ThreadSessions.ForProject(projectPath);
        AgentThreadController controller = project.GetOrCreate(host, threadId);
        if (!controller.TryBeginConfiguration())
            throw new InvalidOperationException(AgentStrings.ThreadBusy);
        try
        {
            await host.Runtime.DeleteThreadAsync(projectPath, threadId, cancellationToken);
            await project.RemoveAsync(threadId);
        }
        finally
        {
            controller.EndConfiguration();
        }
    }

    // Stops the thread's running turn as the tab's Stop button does, or the runtime's turn when no tab session runs it.
    public static Task CancelTurnAsync(IAgentWorkspaceHost host, string projectPath, Guid threadId, CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        return host.ThreadSessions.ForProject(projectPath).Find(threadId) is { IsRunning: true } controller
            ? controller.StopAsync()
            : host.Runtime.CancelTurnAsync(threadId, cancellationToken);
    }

    // Records an option applied or a form finished on a Generative UI card from the phone, as the desktop's card keeps it,
    // so reopened threads and open tabs show the same choice and answers.
    public static async Task RespondSurfaceAsync(IAgentWorkspaceHost host, string projectPath, Guid threadId, Guid? surfaceTurnId,
        string toolCallId, string surfaceId, string? optionId, JsonElement? formValues, bool formSkipped,
        CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        var entry = new AgentUiSurfaceStateChanged(threadId, null, DateTimeOffset.UtcNow, surfaceTurnId, toolCallId, surfaceId,
            optionId)
        {
            FormValues = formSkipped ? null : formValues,
            FormSkipped = formSkipped
        };
        if (host.ThreadSessions.ForProject(projectPath).Find(threadId) is { } controller)
        {
            // Wait for an initial load or a rewind to restore the transcript, so the response is applied afterwards and
            // stored after truncation rather than being removed by it. The controller can be released and replaced
            // while waiting, so resolve it again after the wait and apply to the one that is open now.
            while (true)
            {
                await controller.WaitForTranscriptAsync(cancellationToken);
                AgentThreadController? current = host.ThreadSessions.ForProject(projectPath).Find(threadId);
                if (current is null)
                    break;
                if (!ReferenceEquals(current, controller))
                {
                    controller = current;
                    continue;
                }
                controller.ApplySurfaceState(entry);
                break;
            }
        }
        await host.Runtime.RecordUiSurfaceStateAsync(projectPath, entry, cancellationToken);
    }
}
