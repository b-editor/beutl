using System.Collections.Immutable;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.OutputTab;
using Beutl.Engine;
using Reactive.Bindings;
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.Services.OtherComputers;

// The Agent tab of a project on another computer. The agents and the files that they work on are over there, so whatever needs them on
// this one is not there (ComputerName). home is where this computer keeps the messages that are not sent yet.
internal sealed class OtherProjectAgentHost(
    OtherProjectAgentRuntime runtime, string computerName, AiAgentConfig config, string home, IAgentNotificationSoundPlayer? soundPlayer,
    INotificationService? notifications) : IAgentWorkspaceHost, IAsyncDisposable
{
    private static readonly IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> s_noOutputs = new ReactivePropertySlim<ImmutableArray<IRunningOutput>>([]);

    public IAgentRuntime Runtime => runtime;

    public AgentThreadSessionHub ThreadSessions { get; } = new(home, soundPlayer);

    public string? ComputerName => computerName;

    public bool IsReachable { get; set; } = true;

    public string GetWorkingDirectory(string projectPath) => "";

    public IProperty<bool> FollowLiveMcpEdits => config.FollowLiveMcpEdits;

    public string DefaultProviderId => runtime.DefaultProviderId ?? "";

    public AgentPermissionMode DefaultPermissionMode => runtime.DefaultPermissionMode;

    public string? DefaultModel => null;

    public string? DefaultReasoningEffort => null;

    public bool SteerOnSend => false;

    public AgentComposerSendKey ComposerSendKey => config.ComposerSendKey.Value;

    public bool SuggestNextMessage => config.SuggestNextMessage.Value;

    public bool EnableNotifications => config.EnableNotifications.Value;

    public bool EnableNotificationSound => config.EnableNotificationSound.Value;

    public INotificationService? WindowNotifications => notifications;

    public IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> RunningOutputs => s_noOutputs;

    public event EventHandler<PropertyChangedEventArgs>? RuntimeSettingsChanged { add { } remove { } }

    public event EventHandler? TurnHistoryChanged { add { } remove { } }

    public IReadOnlyList<AgentProviderDescriptor> GetProviders() => runtime.GetProviders();

    public IReadOnlyList<AgentComposerSuggestion> BundledSkills => [];

    public AgentTabViewModel? CreateWorkspace(IEditorContext editor) => null;

    public Task OpenAiAgentSettingsAsync(Window owner) => Task.CompletedTask;

    public Task<IReadOnlyList<AgentMentionCandidate>> GetMentionCandidatesAsync(IEditorContext editor, string projectPath, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<AgentMentionCandidate>>([]);

    public Task<AgentTurnSummary> RunTurnAsync(
        IEditorContext? editor, string projectPath, AgentProviderDescriptor provider, AgentTurnRequest request, AgentTurnCallbacks callbacks,
        CancellationToken cancellationToken)
        => runtime.RunTurnAsync(request, callbacks, cancellationToken);

    // The message waits for the turn, or takes its place.
    public Task<bool> SteerTurnAsync(IEditorContext? editor, string projectPath, AgentTurnRequest request, CancellationToken cancellationToken)
        => Task.FromResult(false);

    public Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath, Guid threadId, AgentProviderDescriptor provider, AgentTurnCallbacks callbacks, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<AgentAttachedFile> SavePastedImageAsync(Bitmap image, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AgentAttachedFile> SavePastedTextAsync(string text, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AgentAttachedFile> CaptureFrameAsync(IEditorContext editor, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AgentAttachedFile> SaveFrameImageAsync(byte[] image, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AgentMarkedElements> FindMarkedElementsAsync(
        IEditorContext editor, MediaTime time, AgentNoteRegion region, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AgentAttachedFile> CaptureMarkedFrameAsync(IEditorContext editor, AgentNoteRegion region, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public void MarkAttachmentsSent(IEnumerable<string> paths)
    {
    }

    public void DeleteUnsentAttachment(string path)
    {
    }

    public Task<bool> TryOpenMarkdownLinkAsync(IEditorContext editor, string projectPath, AgentMarkdownLink link, CancellationToken cancellationToken)
        => Task.FromResult(false);

    public AgentLiveObject? FindLiveObject(IEditorContext editor, Guid objectId, Guid? elementId, Guid? sceneId) => null;

    public bool CanRevertTurn(IEditorContext editor, Guid turnId) => false;

    public Task<AgentTurnRevert> RevertTurnAsync(IEditorContext editor, Guid turnId, CancellationToken cancellationToken)
        => Task.FromResult(new AgentTurnRevert(AgentTurnRevertResult.Unavailable, []));

    public AgentTurnEdits? FindTurnEdits(IEditorContext editor, IReadOnlyList<AgentTurnHistoryRecorded> turns) => null;

    public PixelSize? FindTurnFrameSize(Guid turnId) => null;

    public Task<AgentTurnFrames?> RenderTurnAsync(IEditorContext editor, Guid turnId, CancellationToken cancellationToken) => Task.FromResult<AgentTurnFrames?>(null);

    public Task<AgentTurnRevert> RevertTurnsAsync(IEditorContext editor, IReadOnlySet<Guid> turnIds, CancellationToken cancellationToken)
        => Task.FromResult(new AgentTurnRevert(AgentTurnRevertResult.Unavailable, []));

    public void ForgetTurn(Guid turnId)
    {
    }

    // Another one takes its place, and is the one that hears from now on what happens over there.
    public void StopHearing() => runtime.StopHearing();

    public async Task TakeOverAsync(OtherProjectAgentHost before, string projectPath, CancellationToken cancellationToken)
    {
        AgentProjectThreadSessions sessions = before.ThreadSessions.ForProject(projectPath);
        if (!sessions.HasQueuedMessages) return;

        IReadOnlyList<AgentThreadMetadata> threads = await runtime.ListThreadsAsync(projectPath, cancellationToken);
        await ThreadSessions.ForProject(projectPath).TakeOverAsync(this, sessions, threads, cancellationToken);
    }

    // The turns go on over there.
    public async ValueTask DisposeAsync()
    {
        runtime.Dispose();
        await ThreadSessions.DisposeAsync();
    }
}
