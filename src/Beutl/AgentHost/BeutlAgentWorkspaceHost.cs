using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.AgentToolkit.Feedback;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Graphics;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Pages;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;

namespace Beutl.AgentHost;

internal sealed partial class BeutlAgentWorkspaceHost(
    AgentRuntimeManager runtime, AgentHostEndpoint endpoint, AiAgentConfig config, string beutlHome,
    Func<SettingsDialogViewModel>? createDialog = null, IAgentNotificationSoundPlayer? soundPlayer = null) : IAgentWorkspaceHost
{
    private static readonly ILogger s_logger = Log.CreateLogger<BeutlAgentWorkspaceHost>();
    private readonly AgentAttachmentStore _attachmentStore = new(beutlHome);
    private SettingsDialog? _dialog;
    private SettingsDialogViewModel? _settingsViewModel;
    public AgentRuntimeManager Runtime => runtime;
    public AgentThreadSessionHub ThreadSessions { get; } = new(beutlHome, soundPlayer);
    public IProperty<bool> FollowLiveMcpEdits => config.FollowLiveMcpEdits;
    public string DefaultProviderId => config.DefaultRuntimeProviderId.Value?.Trim() ?? "";
    public string? DefaultModel => string.IsNullOrWhiteSpace(config.DefaultModel.Value) ? null : config.DefaultModel.Value.Trim();
    public string? DefaultReasoningEffort => string.IsNullOrWhiteSpace(config.DefaultReasoningEffort.Value)
        ? null : config.DefaultReasoningEffort.Value.Trim();
    public AgentPermissionMode DefaultPermissionMode => AgentRuntimeConfiguration.ParsePermissionMode(config.DefaultPermissionMode.Value);
    public bool SteerOnSend => config.SteerOnSend.Value;
    public AgentComposerSendKey ComposerSendKey => config.ComposerSendKey.Value;
    public bool EnableNotifications => config.EnableNotifications.Value;
    public bool EnableNotificationSound => config.EnableNotificationSound.Value;
    public IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> RunningOutputs => endpoint.RunningOutputs;

    // The settings an Agent tab reads while it runs; a change to any other setting needs no tab to react.
    private static readonly HashSet<string> s_runtimeSettings =
    [
        nameof(AiAgentConfig.DefaultRuntimeProviderId), nameof(AiAgentConfig.DefaultPermissionMode),
        nameof(AiAgentConfig.DefaultModel), nameof(AiAgentConfig.DefaultReasoningEffort), nameof(AiAgentConfig.SteerOnSend),
        nameof(AiAgentConfig.ComposerSendKey), nameof(AiAgentConfig.EnableNotifications),
        nameof(AiAgentConfig.EnableNotificationSound), nameof(AiAgentConfig.ClaudeCodeExecutablePath),
        nameof(AiAgentConfig.CodexExecutablePath), nameof(AiAgentConfig.CustomRuntimeProvidersJson)
    ];
    private EventHandler<PropertyChangedEventArgs>? _runtimeSettingsChanged;

    public event EventHandler<PropertyChangedEventArgs>? RuntimeSettingsChanged
    {
        add
        {
            if (_runtimeSettingsChanged is null)
                config.PropertyChanged += OnConfigPropertyChanged;
            _runtimeSettingsChanged += value;
        }
        remove
        {
            _runtimeSettingsChanged -= value;
            if (_runtimeSettingsChanged is null)
                config.PropertyChanged -= OnConfigPropertyChanged;
        }
    }

    // A change without a setting's name, which has every Agent tab probe its providers again.
    public void RefreshProviders() => _runtimeSettingsChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is { } name && s_runtimeSettings.Contains(name))
            _runtimeSettingsChanged?.Invoke(this, args);
    }

    public event EventHandler? TurnHistoryChanged
    {
        add => endpoint.TurnHistory.HistoryChanged += value;
        remove => endpoint.TurnHistory.HistoryChanged -= value;
    }

    public IReadOnlyList<AgentProviderDescriptor> GetProviders()
    {
        try
        {
            return AgentRuntimeConfiguration.GetProviders(config,
                AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value));
        }
        catch (JsonException ex)
        {
            s_logger.LogWarning(ex, "Could not read custom agent runtime providers.");
            return AgentRuntimeConfiguration.GetProviders(config, []);
        }
    }

    public AgentTabViewModel? CreateWorkspace(IEditorContext editor)
    {
        if (editor is not EditViewModel { Scene: { } scene })
            return null;
        Uri? uri = scene.FindHierarchicalParent<Project>()?.Uri ?? scene.Uri;
        return uri is { IsFile: true } ? new AgentTabViewModel(this, editor, Path.GetFullPath(uri.LocalPath)) : null;
    }

    public async Task OpenAiAgentSettingsAsync(Window owner)
    {
        if (_dialog != null)
        {
            _settingsViewModel!.GoToAiAgentSettingsPage();
            _dialog.Activate();
            return;
        }
        if (createDialog is null)
            return;

        using var vm = createDialog();
        var dialog = new SettingsDialog { DataContext = vm };
        HostServices.CopyFrom(dialog, owner);
        _settingsViewModel = vm;
        _dialog = dialog;
        try
        {
            vm.GoToAiAgentSettingsPage();
            await dialog.ShowDialog(owner);
        }
        finally
        {
            _dialog = null;
            _settingsViewModel = null;
        }
    }

    public async Task<AgentTurnSummary> RunTurnAsync(
        IEditorContext editor, string projectPath, AgentProviderDescriptor provider, AgentTurnRequest request,
        AgentTurnCallbacks callbacks, CancellationToken cancellationToken)
    {
        var edit = (EditViewModel)editor;
        var prepared = await PrepareRequestAsync(edit, projectPath, request, cancellationToken);
        IReadOnlyList<McpServerSpec> servers = await GetMcpServersAsync(request.ThreadId,
            message => callbacks.Timeline(new AgentErrorNotice(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, message,
                AgentDiagnosticKind.McpUnavailable)),
            cancellationToken);
        var turn = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            EnsureEditorAvailable(edit);
            return endpoint.TurnHistory.TryBegin(request.ThreadId, request.TurnId, edit.HistoryManager);
        }, DispatcherPriority.Normal, cancellationToken) ?? throw new InvalidOperationException(AgentStrings.ThreadBusy);

        try
        {
            return await runtime.RunTurnAsync(projectPath, provider, prepared, servers, callbacks, cancellationToken);
        }
        finally
        {
            var edited = await Dispatcher.UIThread.InvokeAsync(() => endpoint.TurnHistory.Finish(turn));
            int count = edited.Sum(edit => edit.Count);
            if (count > 0)
            {
                var entry = new AgentTurnHistoryRecorded(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, count,
                    turn.Changes.ToArray(), [.. edited.Select(edit => new AgentTurnSceneEdits(edit.Scene, edit.Count))]);
                try
                {
                    await runtime.RecordTurnHistoryAsync(projectPath, entry);
                }
                catch (Exception ex)
                {
                    s_logger.LogWarning(ex, "Could not save the agent turn's history count.");
                    callbacks.Timeline(new AgentErrorNotice(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow,
                        AgentStrings.HistorySaveFailed));
                }
                callbacks.Timeline(entry);
            }
        }
    }

    public async Task<bool> SteerTurnAsync(
        IEditorContext editor, string projectPath, AgentTurnRequest request, CancellationToken cancellationToken)
    {
        var prepared = await PrepareRequestAsync((EditViewModel)editor, projectPath, request, cancellationToken);
        return await runtime.SteerTurnAsync(prepared, cancellationToken);
    }

    private async Task<AgentTurnRequest> PrepareRequestAsync(
        EditViewModel edit, string projectPath, AgentTurnRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentAttachedFile> attachments =
            request.Attachments?.Select(attachment => new AgentAttachedFile(attachment.Path, attachment.MediaType)).ToArray() ?? [];
        var context = await Dispatcher.UIThread.InvokeAsync(
            () => CaptureContext(edit, request.ThreadId, projectPath, request.IncludeSceneContext ?? true, attachments,
                request.Mentions),
            DispatcherPriority.Normal, cancellationToken);
        return request with
        {
            Context = context,
            BundledSkills = ResolveBundledSkills(request.Text)
        };
    }

    public async Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath, Guid threadId, AgentProviderDescriptor provider, AgentTurnCallbacks callbacks, CancellationToken cancellationToken)
    {
        var servers = await GetMcpServersAsync(threadId, null, cancellationToken);
        return await runtime.CompactContextAsync(projectPath, threadId, provider, servers, callbacks, cancellationToken);
    }

    public Task<AgentAttachedFile> SavePastedImageAsync(AvaloniaBitmap image, CancellationToken cancellationToken)
        => _attachmentStore.SavePastedImageAsync(image, cancellationToken);

    public Task<AgentAttachedFile> SavePastedTextAsync(string text, CancellationToken cancellationToken)
        => _attachmentStore.SavePastedTextAsync(text, cancellationToken);

    public void MarkAttachmentsSent(IEnumerable<string> paths) => _attachmentStore.MarkSent(paths);

    public void DeleteUnsentAttachment(string path) => _attachmentStore.DeleteUnsent(path);

    public async Task<AgentAttachedFile> CaptureFrameAsync(IEditorContext editor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureEditorAvailable((EditViewModel)editor);
        using var frame = await editor.GetRequiredService<IFullScaleFrameRenderer>().DrawFrameAtFullScale();
        return await _attachmentStore.SaveAsync("frame-", ".png", "image/png", stream =>
        {
            if (!frame.Save(stream, EncodedImageFormat.Png))
                throw new IOException(AgentStrings.FrameCaptureFailed);
        }, cancellationToken);
    }

    public bool CanRevertTurn(IEditorContext editor, Guid turnId)
        => editor is EditViewModel edit && IsAvailable(edit)
            && endpoint.TurnHistory.HistoriesToRevert(turnId).Any(target => target.History is { } history && CanRevert(history, turnId));

    private bool CanRevert(HistoryManager history, Guid turnId)
        => IsAvailable(endpoint.FindEditor(history)) && endpoint.TurnHistory.CanRevert(history, turnId);

    // Reverts the turn in every scene whose history still allows it; the scenes it cannot reach keep the turn's edits.
    public async Task<AgentTurnRevert> RevertTurnAsync(IEditorContext editor, Guid turnId, CancellationToken cancellationToken)
    {
        if (editor is not EditViewModel edit || !IsAvailable(edit))
            return new(AgentTurnRevertResult.Unavailable, []);

        var results = new List<(string Scene, AgentTurnRevertResult Result)>();
        foreach (var (history, scene) in endpoint.TurnHistory.HistoriesToRevert(turnId))
        {
            var result = AgentTurnRevertResult.Unavailable;
            if (history is not null && endpoint.FindEditor(history) is { } owner && IsAvailable(owner))
            {
                result = await owner.ExecuteGuardedHistoryMutationAsync(
                    () => CanRevert(history, turnId),
                    () => owner.IsEnabled.Value ? endpoint.TurnHistory.Revert(history, turnId) : AgentTurnRevertResult.Unavailable,
                    cancellationToken);
            }
            results.Add((scene, result));
        }

        string[] unreverted = [.. results.Where(item => item.Result != AgentTurnRevertResult.Reverted).Select(item => item.Scene)];
        if (results.Count == 0)
            return new(AgentTurnRevertResult.Unavailable, []);
        if (unreverted.Length == 0)
            return new(AgentTurnRevertResult.Reverted, []);
        if (unreverted.Length < results.Count)
            return new(AgentTurnRevertResult.PartlyReverted, unreverted);
        return new(results.Any(item => item.Result == AgentTurnRevertResult.HistoryChanged)
            ? AgentTurnRevertResult.HistoryChanged : AgentTurnRevertResult.Unavailable, unreverted);
    }

    private async Task<IReadOnlyList<McpServerSpec>> GetMcpServersAsync(
        Guid threadId, Action<string>? report, CancellationToken cancellationToken)
    {
        string? commandOverride = config.StdioCommand.Value?.Trim();
        var server = string.IsNullOrEmpty(commandOverride) ? AgentToolkitMcpServerLocator.ResolveDefault() : new(commandOverride, []);
        if (server is null)
        {
            report?.Invoke(AgentStrings.McpLauncherMissing);
            return [];
        }

        if (report is not null && !endpoint.IsRunning)
        {
            // Startup is shared with the shell. A slow endpoint should not hold up the agent process.
            try
            {
                await endpoint.StartAsync().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                s_logger.LogWarning(ex, "The live MCP endpoint was not ready when the agent turn began.");
                report(AgentStrings.McpNotReady);
            }
        }

        string argumentsOverride = config.StdioArguments.Value;
        IReadOnlyList<string> arguments = string.IsNullOrWhiteSpace(argumentsOverride)
            ? server.Arguments : AgentToolkitMcpServerCommand.ParseArguments(argumentsOverride);
        // Thread IDs only correlate undo history. The stdio broker handles profile authentication.
        var environment = new Dictionary<string, string>
        {
            ["BEUTL_HOME"] = beutlHome,
            [AgentHostPeerClient.AgentThreadEnvironmentVariable] = threadId.ToString("D")
        };
        // The launch's telemetry session correlates feedback with the logs a maintainer reads.
        if (endpoint.FeedbackTraceId is { } feedbackTraceId && !string.IsNullOrWhiteSpace(feedbackTraceId))
        {
            environment[FeedbackClient.SessionIdEnvironmentVariable] = feedbackTraceId;
        }

        return [new StdioMcpServerSpec("beutl", server.Command, arguments, environment)];
    }

    private AgentContextSnapshot CaptureContext(EditViewModel editor, Guid threadId, string projectPath, bool includeScene,
        IReadOnlyList<AgentAttachedFile> attachments, IReadOnlyList<AgentContextMention>? mentions)
    {
        EnsureEditorAvailable(editor);
        Scene scene = editor.Scene;
        Project? project = scene.FindHierarchicalParent<Project>();
        string projectName = (project ?? (CoreObject)scene).Name.Value;
        if (string.IsNullOrWhiteSpace(projectName))
            projectName = Path.GetFileNameWithoutExtension(projectPath);
        if (!includeScene)
            return new(endpoint.InstanceId, projectPath, projectName, null, null, null, null, null, null, null, [], attachments, mentions);

        var size = scene.FrameSize.Value;
        var clock = editor.GetRequiredService<IEditorClock>();
        var selection = editor.GetRequiredService<IEditorSelection>();
        (IReadOnlyList<AgentManualEditSummary>? editsSinceLastTurn, int? undoneSelfEditsCount) =
            CaptureOutsideEdits(editor, threadId);
        return new(endpoint.InstanceId, projectPath, projectName, scene.Id.Value.ToString("D"), scene.Name.Value,
            size.Width, size.Height, scene.FrameRate.Value.ToDouble(), scene.Duration.Value.ToSeconds(),
            clock.CurrentTime.Value.ToSeconds(), selection.SelectedElements.Select(element => element.Id.Value.ToString("D")).ToArray(),
            attachments, mentions, editsSinceLastTurn, undoneSelfEditsCount);
    }

    // What other actors changed since this thread's last edit, so a later turn knows the scene moved
    // under it. Read-only: never commits, undoes or flushes history.
    private (IReadOnlyList<AgentManualEditSummary>? Edits, int? UndoneSelfEditsCount) CaptureOutsideEdits(
        EditViewModel editor, Guid threadId)
    {
        HistoryManager history = editor.HistoryManager;
        HistoryOrigin self = HistoryOrigin.ForAgentTurn(threadId);
        HistoryTransaction[] undo = history.GetUndoTransactionsSnapshot();
        HistoryTransaction[] redo = history.GetRedoTransactionsSnapshot();

        int lastSelfIndex = -1;
        for (int i = undo.Length - 1; i >= 0; i--)
        {
            if (undo[i].Origin.IsSameActor(self))
            {
                lastSelfIndex = i;
                break;
            }
        }

        // Use stack position when this thread's edit is still on the undo stack; fall back to its
        // commit-order sequence after a branched undo so earlier gestures are never reported as new.
        long? lastSelfSequence = lastSelfIndex >= 0
            ? undo[lastSelfIndex].CommitSequence
            : history.GetLastCommittedSequence(self);
        int undoneSelfCount = redo.Count(transaction => transaction.Origin.IsSameActor(self));

        Scene scene = editor.Scene;
        List<AgentManualEditSummary>? edits = null;
        if (lastSelfSequence is { } cutoff)
        {
            IEnumerable<HistoryTransaction> committedOutside = lastSelfIndex >= 0
                ? undo.Skip(lastSelfIndex + 1).Where(transaction => !transaction.Origin.IsSameActor(self))
                : undo.Where(transaction => transaction.CommitSequence > cutoff && !transaction.Origin.IsSameActor(self));
            IEnumerable<AgentManualEditSummary> outside = committedOutside
                .Select(transaction => SummarizeEdit(transaction, scene))
                .Concat(history.GetPendingTransactionsSnapshot()
                    .Where(transaction => !transaction.Origin.IsSameActor(self))
                    .Select(transaction => SummarizeEdit(transaction, scene, pending: true)));
            foreach (AgentManualEditSummary edit in outside.TakeLast(10))
            {
                edits ??= [];
                edits.Add(edit);
            }
        }

        // With the agent's edits undone there is no self anchor in the undo stack; report the redo
        // depth instead of listing the user's unrelated earlier history.
        return (edits, undoneSelfCount > 0 ? undoneSelfCount : null);
    }

    private static AgentManualEditSummary SummarizeEdit(HistoryTransaction transaction, Scene scene, bool pending = false)
        => new(
            transaction.Id.ToString(CultureInfo.InvariantCulture),
            transaction.DisplayName ?? transaction.Name ?? (pending ? "Pending edit" : null),
            HistoryChangeSummarizer.ToOriginSummary(transaction.Origin).Kind,
            HistoryChangeSummarizer.SummarizeStrings(transaction, scene),
            DescribeOriginDetail(transaction.Origin));

    private static string? DescribeOriginDetail(HistoryOrigin origin)
        => origin.Kind switch
        {
            HistoryOriginKind.ExternalMcp => origin.ClientName ?? origin.ClientId,
            HistoryOriginKind.AgentTurn => origin.ThreadId?.ToString("D"),
            HistoryOriginKind.FileSession => origin.SessionId,
            _ => null
        };

    private static void EnsureEditorAvailable(EditViewModel editor)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!IsAvailable(editor))
            throw new InvalidOperationException(AgentStrings.EditorUnavailable);
    }

    private static bool IsAvailable(EditViewModel? editor)
        => editor is { IsDisposingOrDisposed: false } && editor.IsEnabled.Value;
}
