using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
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
    AgentRuntimeManager runtime,
    AgentHostEndpoint endpoint,
    AiAgentConfig config,
    string beutlHome,
    Func<SettingsDialogViewModel>? createDialog = null,
    IAgentNotificationSoundPlayer? soundPlayer = null
) : IAgentWorkspaceHost
{
    private static readonly ILogger s_logger = Log.CreateLogger<BeutlAgentWorkspaceHost>();
    private readonly AgentAttachmentStore _attachmentStore = new(beutlHome);
    public AgentRuntimeManager Runtime => runtime;
    public AgentThreadSessionHub ThreadSessions { get; } = new(beutlHome, soundPlayer);
    public IProperty<bool> FollowLiveMcpEdits => config.FollowLiveMcpEdits;
    public string DefaultProviderId => config.DefaultRuntimeProviderId.Value?.Trim() ?? "";
    public string? DefaultModel =>
        string.IsNullOrWhiteSpace(config.DefaultModel.Value) ? null : config.DefaultModel.Value.Trim();
    public string? DefaultReasoningEffort =>
        string.IsNullOrWhiteSpace(config.DefaultReasoningEffort.Value)
            ? null
            : config.DefaultReasoningEffort.Value.Trim();
    public AgentPermissionMode DefaultPermissionMode =>
        AgentRuntimeConfiguration.ParsePermissionMode(config.DefaultPermissionMode.Value);
    public bool SteerOnSend => config.SteerOnSend.Value;
    public AgentComposerSendKey ComposerSendKey => config.ComposerSendKey.Value;
    public bool SuggestNextMessage => config.SuggestNextMessage.Value;
    public bool EnableNotifications => config.EnableNotifications.Value;
    public bool EnableNotificationSound => config.EnableNotificationSound.Value;
    public IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> RunningOutputs => endpoint.RunningOutputs;

    // The optional skills the settings turn on now (AgentToolkitOptionalGroups), which the tab offers and its MCP server serves.
    private IReadOnlySet<string> OptionalSkillGroups => AgentToolkitOptionalGroups.FromConfig(config);

    // The settings an Agent tab reads while it runs; a change to any other setting needs no tab to react.
    private static readonly HashSet<string> s_runtimeSettings =
    [
        nameof(AiAgentConfig.DefaultRuntimeProviderId),
        nameof(AiAgentConfig.DefaultPermissionMode),
        nameof(AiAgentConfig.DefaultModel),
        nameof(AiAgentConfig.DefaultReasoningEffort),
        nameof(AiAgentConfig.SteerOnSend),
        nameof(AiAgentConfig.ComposerSendKey),
        nameof(AiAgentConfig.SuggestNextMessage),
        nameof(AiAgentConfig.EnableNotifications),
        nameof(AiAgentConfig.EnableNotificationSound),
        nameof(AiAgentConfig.ClaudeCodeExecutablePath),
        nameof(AiAgentConfig.CodexExecutablePath),
        nameof(AiAgentConfig.CustomRuntimeProvidersJson),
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
            return AgentRuntimeConfiguration.GetProviders(
                config,
                AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value)
            );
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
        Project? project = scene.FindHierarchicalParent<Project>();
        Uri? uri = project?.Uri ?? scene.Uri;
        if (uri is not { IsFile: true })
            return null;

        string path = Path.GetFullPath(uri.LocalPath);
        if (project is not null)
        {
            runtime.SetProjectScenes(
                path,
                project
                    .Items.OfType<Scene>()
                    .Where(item => item.Uri is { IsFile: true })
                    .Select(item => item.Uri!.LocalPath)
            );
        }

        return new AgentTabViewModel(this, editor, path);
    }

    public async Task OpenAiAgentSettingsAsync(Window owner)
    {
        if (createDialog is null)
            return;

        await SettingsDialog.ShowAsync(owner, createDialog, static settings => settings.GoToAiAgentSettingsPage());
    }

    public async Task<AgentTurnSummary> RunTurnAsync(
        IEditorContext? editor,
        string projectPath,
        AgentProviderDescriptor provider,
        AgentTurnRequest request,
        AgentTurnCallbacks callbacks,
        CancellationToken cancellationToken
    )
    {
        // Null when no editor of the project is open, as for a phone's turn in a project loaded in the background.
        var edit = (EditViewModel?)editor;
        AgentTurnRequest prepared = request;
        IReadOnlyList<McpServerSpec> servers = [];
        // An agent that goes on by itself does so in its open session, and is told nothing.
        if (!request.IsContinuation)
        {
            // Before the scene is looked at, which can change during a download.
            await runtime.PrepareAsync(isAskedFor: true, cancellationToken);
            prepared = await PrepareRequestAsync(edit, projectPath, request, cancellationToken);
            servers = await GetMcpServersAsync(
                request.ThreadId,
                message =>
                    callbacks.Timeline(
                        new AgentErrorNotice(
                            request.ThreadId,
                            request.TurnId,
                            DateTimeOffset.UtcNow,
                            message,
                            AgentDiagnosticKind.McpUnavailable
                        )
                    ),
                cancellationToken
            );
        }
        var turn = await Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                if (edit is not null)
                    EnsureEditorAvailable(edit);
                return endpoint.TurnHistory.TryBegin(
                    request.ThreadId,
                    request.TurnId,
                    edit?.HistoryManager,
                    projectPath,
                    edit
                );
            },
            DispatcherPriority.Normal,
            cancellationToken
        ) ?? throw new InvalidOperationException(AgentStrings.ThreadBusy);

        runtime.PredictsNextMessages = SuggestNextMessage;
        try
        {
            return await runtime.RunTurnAsync(projectPath, provider, prepared, servers, callbacks, cancellationToken);
        }
        finally
        {
            var (edited, scenes) = await Dispatcher.UIThread.InvokeAsync(() =>
                (endpoint.TurnHistory.Finish(turn), turn.CaptureScenes())
            );
            int count = edited.Sum(edit => edit.Count);
            if (count > 0)
            {
                var entry = new AgentTurnHistoryRecorded(
                    request.ThreadId,
                    request.TurnId,
                    DateTimeOffset.UtcNow,
                    count,
                    turn.Changes.ToArray(),
                    await DescribeEditsAsync(request.TurnId, edited, scenes)
                );
                try
                {
                    await runtime.RecordTurnHistoryAsync(projectPath, entry);
                }
                catch (Exception ex)
                {
                    s_logger.LogWarning(ex, "Could not save the agent turn's history count.");
                    callbacks.Timeline(
                        new AgentErrorNotice(
                            request.ThreadId,
                            request.TurnId,
                            DateTimeOffset.UtcNow,
                            AgentStrings.HistorySaveFailed
                        )
                    );
                }
                callbacks.Timeline(entry);
            }
        }
    }

    public async Task<bool> SteerTurnAsync(
        IEditorContext? editor,
        string projectPath,
        AgentTurnRequest request,
        CancellationToken cancellationToken
    )
    {
        var prepared = await PrepareRequestAsync((EditViewModel?)editor, projectPath, request, cancellationToken);
        return await runtime.SteerTurnAsync(prepared, cancellationToken);
    }

    private async Task<AgentTurnRequest> PrepareRequestAsync(
        EditViewModel? edit,
        string projectPath,
        AgentTurnRequest request,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<AgentAttachedFile> attachments = request
            .Attachments?.Select(attachment => new AgentAttachedFile(
                attachment.Path,
                attachment.MediaType,
                attachment.Label,
                attachment.Detail
            ))
            .ToArray()
            ?? [];
        var context = await Dispatcher.UIThread.InvokeAsync(
            () =>
                CaptureContext(
                    edit,
                    request.ThreadId,
                    projectPath,
                    request.IncludeSceneContext ?? true,
                    attachments,
                    request.Mentions
                ),
            DispatcherPriority.Normal,
            cancellationToken
        );
        return request with
        {
            Context = context,
            BundledSkills = ResolveBundledSkills(request.Text, OptionalSkillGroups),
        };
    }

    public async Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath,
        Guid threadId,
        AgentProviderDescriptor provider,
        AgentTurnCallbacks callbacks,
        CancellationToken cancellationToken
    )
    {
        var servers = await GetMcpServersAsync(threadId, null, cancellationToken);
        runtime.PredictsNextMessages = SuggestNextMessage;
        return await runtime.CompactContextAsync(
            projectPath,
            threadId,
            provider,
            servers,
            callbacks,
            cancellationToken
        );
    }

    public Task<AgentAttachedFile> SavePastedImageAsync(AvaloniaBitmap image, CancellationToken cancellationToken) =>
        _attachmentStore.SavePastedImageAsync(image, cancellationToken);

    public Task<AgentAttachedFile> SavePastedTextAsync(string text, CancellationToken cancellationToken) =>
        _attachmentStore.SavePastedTextAsync(text, cancellationToken);

    public Task<AgentAttachedFile> SaveFrameImageAsync(byte[] image, CancellationToken cancellationToken) =>
        _attachmentStore.SaveAsync("frame-", ".jpg", "image/jpeg", stream => stream.Write(image), cancellationToken);

    public void MarkAttachmentsSent(IEnumerable<string> paths) => _attachmentStore.MarkSent(paths);

    public void DeleteUnsentAttachment(string path) => _attachmentStore.DeleteUnsent(path);

    public async Task<AgentAttachedFile> CaptureFrameAsync(IEditorContext editor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var edit = (EditViewModel)editor;
        EnsureEditorAvailable(edit);
        // The frame that is drawn is the one at the playhead once the preview has paused.
        await edit.Player.Pause();
        double seconds = (edit.Player.CurrentFrame.Value - edit.Scene.Start.Value).ToSeconds();
        using var frame = await editor.GetRequiredService<IFullScaleFrameRenderer>().DrawFrameAtFullScale();
        var file = await _attachmentStore.SaveAsync(
            "frame-",
            ".png",
            "image/png",
            stream =>
            {
                if (!frame.Save(stream, EncodedImageFormat.Png))
                    throw new IOException(AgentStrings.FrameCaptureFailed);
            },
            cancellationToken
        );
        return file with
        {
            Label = string.Format(AgentStrings.FrameAt, Math.Round(seconds, 3)),
            Detail = edit.Scene.Name.Value,
        };
    }

    public bool CanRevertTurn(IEditorContext editor, Guid turnId) =>
        editor is EditViewModel edit
        && IsAvailable(edit)
        && endpoint
            .TurnHistory.HistoriesToRevert(turnId)
            .Any(target => target.History is { } history && CanRevert(history, turnId));

    private bool CanRevert(HistoryManager history, Guid turnId) =>
        IsAvailable(endpoint.FindEditor(history)) && endpoint.TurnHistory.CanRevert(history, turnId);

    // Reverts the turn in every scene whose history still allows it; the scenes it cannot reach keep the turn's edits.
    public Task<AgentTurnRevert> RevertTurnAsync(
        IEditorContext editor,
        Guid turnId,
        CancellationToken cancellationToken
    ) =>
        RevertAsync(
            editor,
            endpoint.TurnHistory.HistoriesToRevert(turnId),
            history => CanRevert(history, turnId),
            history => endpoint.TurnHistory.Revert(history, turnId),
            cancellationToken
        );

    public Task<AgentTurnRevert> RevertTurnsAsync(
        IEditorContext editor,
        IReadOnlySet<Guid> turnIds,
        CancellationToken cancellationToken
    )
    {
        (HistoryManager? History, string Scene)[] scenes =
        [
            .. HistoriesOf(turnIds)
                .Where(scene =>
                    IsLost(scene.History) || AgentTurnHistoryTracker.FindApplied(scene.History, turnIds).Length > 0
                ),
        ];
        // The conversation goes back with all of the scenes or not at all, so none is undone while another cannot be.
        if (scenes.Any(scene => scene.History is not { } history || !IsAvailable(endpoint.FindEditor(history))))
            return Task.FromResult(new AgentTurnRevert(AgentTurnRevertResult.Unavailable, []));
        if (scenes.Any(scene => !AgentTurnHistoryTracker.CanRevert(scene.History!, turnIds)))
            return Task.FromResult(new AgentTurnRevert(AgentTurnRevertResult.HistoryChanged, []));
        return RevertAsync(
            editor,
            scenes,
            history => AgentTurnHistoryTracker.CanRevert(history, turnIds),
            history => AgentTurnHistoryTracker.Revert(history, turnIds),
            cancellationToken
        );
    }

    private async Task<AgentTurnRevert> RevertAsync(
        IEditorContext editor,
        IReadOnlyList<(HistoryManager? History, string Scene)> scenes,
        Func<HistoryManager, bool> canRevert,
        Func<HistoryManager, AgentTurnRevertResult> revert,
        CancellationToken cancellationToken
    )
    {
        if (editor is not EditViewModel edit || !IsAvailable(edit))
            return new(AgentTurnRevertResult.Unavailable, []);

        var results = new List<(string Scene, AgentTurnRevertResult Result)>();
        foreach (var (history, scene) in scenes)
        {
            var result = AgentTurnRevertResult.Unavailable;
            if (history is not null && endpoint.FindEditor(history) is { } owner && IsAvailable(owner))
            {
                result = await owner.ExecuteGuardedHistoryMutationAsync(
                    () => canRevert(history),
                    () => owner.IsEnabled.Value ? revert(history) : AgentTurnRevertResult.Unavailable,
                    cancellationToken
                );
            }
            results.Add((scene, result));
        }

        string[] unreverted =
        [
            .. results.Where(item => item.Result != AgentTurnRevertResult.Reverted).Select(item => item.Scene),
        ];
        if (results.Count == 0)
            return new(AgentTurnRevertResult.Unavailable, []);
        if (unreverted.Length == 0)
            return new(AgentTurnRevertResult.Reverted, []);
        if (unreverted.Length < results.Count)
            return new(AgentTurnRevertResult.PartlyReverted, unreverted);
        return new(
            results.Any(item => item.Result == AgentTurnRevertResult.HistoryChanged)
                ? AgentTurnRevertResult.HistoryChanged
                : AgentTurnRevertResult.Unavailable,
            unreverted
        );
    }

    public void ForgetTurn(Guid turnId) => endpoint.TurnHistory.Forget(turnId);

    public AgentTurnEdits? FindTurnEdits(IEditorContext editor, IReadOnlyList<AgentTurnHistoryRecorded> turns)
    {
        var turnIds = turns.Select(turn => turn.TurnId).OfType<Guid>().ToHashSet();
        var lost = turns
            .Where(turn =>
                turn.TurnId is { } id
                && endpoint.TurnHistory.HistoriesOf(id)?.All(scene => !IsLost(scene.History)) != true
            )
            .ToArray();
        string? obstacle = lost.Length > 0 ? AgentStrings.TurnEditsNotInHistory : null;
        var changes = lost.SelectMany(DescribeRecordedEdits).ToList();
        var editedTurns = lost.Select(turn => turn.TurnId).ToHashSet();
        int count = lost.Sum(turn => turn.TransactionCount);

        // The record of a turn covers all of its scenes, those included that are still open.
        turnIds.ExceptWith(editedTurns.OfType<Guid>());
        foreach (var (history, _) in HistoriesOf(turnIds))
        {
            if (
                IsLost(history)
                || endpoint.FindEditor(history) is not { } owner
                || AgentTurnHistoryTracker.FindApplied(history, turnIds) is not { Length: > 0 } applied
            )
                continue;
            if (!IsAvailable(owner))
                obstacle ??= AgentStrings.EditorUnavailable;
            else if (!AgentTurnHistoryTracker.CanRevert(history, turnIds))
                obstacle ??= AgentStrings.SceneEditedSinceTurn;
            changes.AddRange(
                DescribeEdits(applied, owner.Scene)
                    .Select(change =>
                        ReferenceEquals(owner, editor) || change.StartsWith("Scene '", StringComparison.Ordinal)
                            ? change
                            : $"Scene '{owner.Scene.Name.Value}': {change}"
                    )
            );
            editedTurns.UnionWith(applied.Select(edit => edit.Origin.TurnId));
            count += applied.Length;
        }
        return count > 0 ? new(editedTurns.Count, count, changes, obstacle) : null;
    }

    // The editor of the scene has closed: its edits are in the scene, without a history that could undo them. So are those of
    // a turn that ran before Beutl was restarted, of which the tracker does not know.
    private bool IsLost([NotNullWhen(false)] HistoryManager? history) =>
        history is null || endpoint.FindEditor(history) is null;

    // Each once, though its scene can have had another name in every turn.
    private IReadOnlyList<(HistoryManager? History, string Scene)> HistoriesOf(IEnumerable<Guid> turnIds) =>
        [.. turnIds.SelectMany(id => endpoint.TurnHistory.HistoriesOf(id) ?? []).DistinctBy(scene => scene.History)];

    // The newest changes, as many as an agent can make use of.
    private static IEnumerable<string> DescribeEdits(HistoryTransaction[] edits, Scene scene) =>
        edits
            .Reverse()
            .SelectMany(edit =>
                HistoryChangeSummarizer.SummarizeStrings(edit, scene) is { Count: > 0 } changes
                    ? changes.Reverse()
                    : [HistoryChangeSummarizer.TransactionDisplayName(edit) ?? "Edit"]
            )
            .Take(40)
            .Reverse();

    private static IEnumerable<string> DescribeRecordedEdits(AgentTurnHistoryRecorded turn)
    {
        string changes = string.Join(", ", (turn.Changes ?? []).Distinct());
        string scenes = string.Join(", ", (turn.Scenes ?? []).Select(scene => $"'{scene.Scene}'"));
        yield return $"{turn.TransactionCount} edits"
            + (scenes.Length > 0 ? $" of {scenes}" : "")
            + (changes.Length > 0 ? $": {changes}" : "");
    }

    private async Task<IReadOnlyList<McpServerSpec>> GetMcpServersAsync(
        Guid threadId,
        Action<string>? report,
        CancellationToken cancellationToken
    )
    {
        string? commandOverride = config.StdioCommand.Value?.Trim();
        var server = string.IsNullOrEmpty(commandOverride)
            ? AgentToolkitMcpServerLocator.ResolveDefault()
            : new(commandOverride, []);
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
            ? server.Arguments
            : AgentToolkitMcpServerCommand.ParseArguments(argumentsOverride);
        // Thread IDs only correlate undo history. The stdio broker handles profile authentication.
        var environment = new Dictionary<string, string>
        {
            ["BEUTL_HOME"] = beutlHome,
            [AgentHostPeerClient.AgentThreadEnvironmentVariable] = threadId.ToString("D"),
        };
        // The launch's telemetry session correlates feedback with the logs a maintainer reads.
        if (endpoint.FeedbackTraceId is { } feedbackTraceId && !string.IsNullOrWhiteSpace(feedbackTraceId))
        {
            environment[FeedbackClient.SessionIdEnvironmentVariable] = feedbackTraceId;
        }

        // The server reads no settings, so it is told the optional skills this tab offers, and serves their files (the
        // references a skill's instructions name) as skill:// resources.
        IReadOnlySet<string> optionalSkills = OptionalSkillGroups;
        if (optionalSkills.Count > 0)
        {
            environment[AgentToolkitOptionalGroups.EnvironmentVariable] = AgentToolkitOptionalGroups.Format(
                optionalSkills
            );
        }

        return [new StdioMcpServerSpec("beutl", server.Command, arguments, environment)];
    }

    private AgentContextSnapshot CaptureContext(
        EditViewModel? editor,
        Guid threadId,
        string projectPath,
        bool includeScene,
        IReadOnlyList<AgentAttachedFile> attachments,
        IReadOnlyList<AgentContextMention>? mentions
    )
    {
        // Without an editor the turn sees the project, and no scene.
        if (editor is null)
        {
            return new(
                endpoint.InstanceId,
                projectPath,
                Path.GetFileNameWithoutExtension(projectPath),
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                [],
                attachments,
                mentions
            );
        }
        EnsureEditorAvailable(editor);
        Scene scene = editor.Scene;
        Project? project = scene.FindHierarchicalParent<Project>();
        string projectName = (project ?? (CoreObject)scene).Name.Value;
        if (string.IsNullOrWhiteSpace(projectName))
            projectName = Path.GetFileNameWithoutExtension(projectPath);
        if (!includeScene)
            return new(
                endpoint.InstanceId,
                projectPath,
                projectName,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                [],
                attachments,
                mentions
            );

        var size = scene.FrameSize.Value;
        var clock = editor.GetRequiredService<IEditorClock>();
        var selection = editor.GetRequiredService<IEditorSelection>();
        (IReadOnlyList<AgentManualEditSummary>? editsSinceLastTurn, int? undoneSelfEditsCount) = CaptureOutsideEdits(
            editor,
            threadId
        );
        return new(
            endpoint.InstanceId,
            projectPath,
            projectName,
            scene.Id.Value.ToString("D"),
            scene.Name.Value,
            size.Width,
            size.Height,
            scene.FrameRate.Value.ToDouble(),
            scene.Duration.Value.ToSeconds(),
            clock.CurrentTime.Value.ToSeconds(),
            selection.SelectedElements.Select(element => element.Id.Value.ToString("D")).ToArray(),
            attachments,
            mentions,
            editsSinceLastTurn,
            undoneSelfEditsCount
        );
    }

    // What other actors changed since this thread's last edit, so a later turn knows the scene moved
    // under it. Read-only: never commits, undoes or flushes history.
    private (IReadOnlyList<AgentManualEditSummary>? Edits, int? UndoneSelfEditsCount) CaptureOutsideEdits(
        EditViewModel editor,
        Guid threadId
    )
    {
        HistoryOrigin self = HistoryOrigin.ForAgentTurn(threadId);
        HistoryOutsideEditsSnapshot snapshot = editor.HistoryManager.CaptureOutsideEditsSnapshot(self);

        List<AgentManualEditSummary>? edits = null;
        // The commit-order boundary marks where this thread's work starts; without one every earlier
        // edit is unrelated history, not work that happened after the thread's last edit.
        if (snapshot.LastCommittedSelfSequence is not null && snapshot.OutsideEdits.Length > 0)
        {
            // Bound to the last 10 transactions before building change summaries on the UI thread.
            HistoryTransactionSnapshot[] outside =
                snapshot.OutsideEdits.Length > 10 ? snapshot.OutsideEdits[^10..] : snapshot.OutsideEdits;
            Scene scene = editor.Scene;
            edits = new List<AgentManualEditSummary>(outside.Length);
            foreach (HistoryTransactionSnapshot item in outside)
                edits.Add(SummarizeEdit(item.Transaction, scene, item.IsPending));
        }

        // With the agent's edits undone there is no self anchor in the undo stack; report the redo
        // depth instead of listing the user's unrelated earlier history.
        int undone =
            snapshot.UndoneSelfEditsCount
            - snapshot.Redo.Count(edit => edit.Origin.IsSameActor(self) && endpoint.TurnHistory.IsForgotten(edit));
        return (edits, undone > 0 ? undone : null);
    }

    private static AgentManualEditSummary SummarizeEdit(
        HistoryTransaction transaction,
        Scene scene,
        bool pending = false
    ) =>
        new(
            transaction.Id.ToString(CultureInfo.InvariantCulture),
            HistoryChangeSummarizer.TransactionDisplayName(transaction, pending),
            HistoryChangeSummarizer.ToOriginSummary(transaction.Origin).Kind,
            HistoryChangeSummarizer.SummarizeStrings(transaction, scene),
            DescribeOriginDetail(transaction.Origin)
        );

    private static string? DescribeOriginDetail(HistoryOrigin origin) =>
        origin.Kind switch
        {
            HistoryOriginKind.ExternalMcp => origin.ClientName ?? origin.ClientId,
            HistoryOriginKind.AgentTurn => origin.ThreadId?.ToString("D"),
            HistoryOriginKind.FileSession => origin.SessionId,
            _ => null,
        };

    private static void EnsureEditorAvailable(EditViewModel editor)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!IsAvailable(editor))
            throw new InvalidOperationException(AgentStrings.EditorUnavailable);
    }

    private static bool IsAvailable(EditViewModel? editor) =>
        editor is { IsDisposingOrDisposed: false } && editor.IsEnabled.Value;
}
