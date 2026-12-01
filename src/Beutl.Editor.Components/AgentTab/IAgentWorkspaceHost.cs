using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.AgentTab;

internal interface IAgentWorkspaceHost
{
    AgentRuntimeManager Runtime { get; }
    AgentThreadSessionHub ThreadSessions { get; }
    IProperty<bool> FollowLiveMcpEdits { get; }
    string DefaultProviderId { get; }
    AgentPermissionMode DefaultPermissionMode { get; }
    string? DefaultModel { get; }
    string? DefaultReasoningEffort { get; }
    bool SteerOnSend { get; }
    AgentComposerSendKey ComposerSendKey { get; }
    bool EnableNotifications { get; }
    bool EnableNotificationSound { get; }
    event EventHandler<PropertyChangedEventArgs>? RuntimeSettingsChanged;
    IReadOnlyList<AgentProviderDescriptor> GetProviders();
    IReadOnlyList<AgentComposerSuggestion> BundledSkills { get; }
    AgentTabViewModel? CreateWorkspace(IEditorContext editor);
    Task OpenAiAgentSettingsAsync(Window owner);
    Task<IReadOnlyList<AgentMentionCandidate>> GetMentionCandidatesAsync(
        IEditorContext editor, string projectPath, CancellationToken cancellationToken);

    Task<AgentTurnSummary> RunTurnAsync(
        IEditorContext editor, string projectPath, AgentProviderDescriptor provider, AgentTurnRequest request,
        bool includeSceneContext, IReadOnlyList<AgentAttachedFile> attachments, IReadOnlyList<AgentContextMention>? mentions,
        AgentTurnCallbacks callbacks,
        CancellationToken cancellationToken);

    Task<bool> SteerTurnAsync(
        IEditorContext editor, string projectPath, AgentTurnRequest request, bool includeSceneContext,
        IReadOnlyList<AgentAttachedFile> attachments, IReadOnlyList<AgentContextMention>? mentions, CancellationToken cancellationToken);

    Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath, Guid threadId, AgentProviderDescriptor provider, AgentTurnCallbacks callbacks, CancellationToken cancellationToken);

    Task<AgentAttachedFile> SavePastedImageAsync(Bitmap image, CancellationToken cancellationToken);
    Task<AgentAttachedFile> SavePastedTextAsync(string text, CancellationToken cancellationToken);
    Task<AgentAttachedFile> CaptureFrameAsync(IEditorContext editor, CancellationToken cancellationToken);
    // Only a file the composer saved and no message sent is deleted when the composer lets go of it (#4930).
    void MarkAttachmentsSent(IEnumerable<string> paths);
    void DeleteUnsentAttachment(string path);
    Task<bool> TryOpenMarkdownLinkAsync(
        IEditorContext editor, string projectPath, AgentMarkdownLink link, CancellationToken cancellationToken);

    // Finds an object of the scene that `editor` edits, for a Generative UI card that edits it live; null when the editor
    // is closed or busy, the ids name another scene, or nothing there has the id.
    AgentLiveObject? FindLiveObject(IEditorContext editor, Guid objectId, Guid? elementId, Guid? sceneId);
    bool CanRevertTurn(IEditorContext editor, Guid turnId);
    Task<AgentTurnRevertResult> RevertTurnAsync(IEditorContext editor, Guid turnId, CancellationToken cancellationToken);
}

internal sealed record AgentMentionCandidate(AgentContextMention Mention, string Detail);

// A live object and the element that owns it, in the scene of the editor whose history records edits to it.
internal sealed record AgentLiveObject(CoreObject Object, Element? Element);

internal enum AgentTurnRevertResult
{
    Reverted,
    HistoryChanged,
    Unavailable
}
