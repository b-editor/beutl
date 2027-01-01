using System.Collections.Immutable;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.OutputTab;
using Beutl.ProjectSystem;
using Beutl.Services;
using Reactive.Bindings;
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.Editor.Components.AgentTab;

internal interface IAgentWorkspaceHost
{
    IAgentRuntime Runtime { get; }
    AgentThreadSessionHub ThreadSessions { get; }

    // The other computer that has the project and its agents, or null for this one. What needs the files or the scene here is not offered then.
    string? ComputerName => null;

    // The agents can be asked for something now.
    bool IsReachable => true;

    // The folder that the agents of a project work in. Empty when it is on another computer: the paths in its threads name nothing here.
    string GetWorkingDirectory(string projectPath) => AgentRuntimeManager.GetWorkingDirectory(projectPath);

    IProperty<bool> FollowLiveMcpEdits { get; }
    string DefaultProviderId { get; }
    AgentPermissionMode DefaultPermissionMode { get; }
    string? DefaultModel { get; }
    string? DefaultReasoningEffort { get; }
    bool SteerOnSend { get; }
    AgentComposerSendKey ComposerSendKey { get; }
    bool SuggestNextMessage { get; }
    bool EnableNotifications { get; }
    bool EnableNotificationSound { get; }
    // The main window's notifications, for a turn without an editor or with one that has none of its own.
    INotificationService? WindowNotifications { get; }
    // Of every project, and published from the threads the exports run on.
    IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> RunningOutputs { get; }
    event EventHandler<PropertyChangedEventArgs>? RuntimeSettingsChanged;
    IReadOnlyList<AgentProviderDescriptor> GetProviders();
    IReadOnlyList<AgentComposerSuggestion> BundledSkills { get; }
    AgentTabViewModel? CreateWorkspace(IEditorContext editor);
    Task OpenAiAgentSettingsAsync(Window owner);
    Task<IReadOnlyList<AgentMentionCandidate>> GetMentionCandidatesAsync(
        IEditorContext editor, string projectPath, CancellationToken cancellationToken);

    // editor is null for a turn without an open editor of the project, such as one a phone sent to a project loaded in
    // the background.
    Task<AgentTurnSummary> RunTurnAsync(
        IEditorContext? editor, string projectPath, AgentProviderDescriptor provider, AgentTurnRequest request,
        AgentTurnCallbacks callbacks, CancellationToken cancellationToken);

    Task<bool> SteerTurnAsync(IEditorContext? editor, string projectPath, AgentTurnRequest request, CancellationToken cancellationToken);

    Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath, Guid threadId, AgentProviderDescriptor provider, AgentTurnCallbacks callbacks, CancellationToken cancellationToken);

    Task<AgentAttachedFile> SavePastedImageAsync(Bitmap image, CancellationToken cancellationToken);
    Task<AgentAttachedFile> SavePastedTextAsync(string text, CancellationToken cancellationToken);
    Task<AgentAttachedFile> CaptureFrameAsync(IEditorContext editor, CancellationToken cancellationToken);
    Task<AgentAttachedFile> SaveFrameImageAsync(byte[] image, CancellationToken cancellationToken);
    // What a mark on the frame at time is on.
    Task<AgentMarkedElements> FindMarkedElementsAsync(
        IEditorContext editor, MediaTime time, AgentNoteRegion region, CancellationToken cancellationToken);
    // The frame shown, with the mark drawn on it.
    Task<AgentAttachedFile> CaptureMarkedFrameAsync(IEditorContext editor, AgentNoteRegion region, CancellationToken cancellationToken);
    // Only a file the composer saved and no message sent is deleted when the composer lets go of it (#4930).
    void MarkAttachmentsSent(IEnumerable<string> paths);
    void DeleteUnsentAttachment(string path);
    Task<bool> TryOpenMarkdownLinkAsync(
        IEditorContext editor, string projectPath, AgentMarkdownLink link, CancellationToken cancellationToken);

    // Finds an object of the scene that `editor` edits, for a Generative UI card that edits it live; null when the editor
    // is closed or busy, the ids name another scene, or nothing there has the id.
    AgentLiveObject? FindLiveObject(IEditorContext editor, Guid objectId, Guid? elementId, Guid? sceneId);
    bool CanRevertTurn(IEditorContext editor, Guid turnId);
    // Raised when a history that holds a finished turn changes, in any scene, so a card can ask CanRevertTurn again.
    event EventHandler? TurnHistoryChanged;
    Task<AgentTurnRevert> RevertTurnAsync(IEditorContext editor, Guid turnId, CancellationToken cancellationToken);
    // For a conversation that goes back before turns, all of them together. Null when the scenes hold none of their edits.
    AgentTurnEdits? FindTurnEdits(IEditorContext editor, IReadOnlyList<AgentTurnHistoryRecorded> turns);
    // The size of what RenderTurnAsync draws, or null when what the turn's scenes were like is no longer kept.
    PixelSize? FindTurnFrameSize(Guid turnId);
    // The frame that shows best what the turn changed, before and after it. Null when none looks any different.
    Task<AgentTurnFrames?> RenderTurnAsync(IEditorContext editor, Guid turnId, CancellationToken cancellationToken);
    Task<AgentTurnRevert> RevertTurnsAsync(IEditorContext editor, IReadOnlySet<Guid> turnIds, CancellationToken cancellationToken);
    // The turn has left its thread, so the agent is not told what became of its edits.
    void ForgetTurn(Guid turnId);
}

// The elements under a mark: first those it goes around, then those it lies on, each the front-most first. Region is the mark,
// or for a click on an element the box of that element.
internal sealed record AgentMarkedElements(AgentNoteRegion Region, IReadOnlyList<AgentNoteElement> Elements);

// The same frame as encoded pictures, at a time of the scene's timeline.
internal sealed record AgentTurnFrames(byte[] Before, byte[] After, double Seconds);

internal sealed record AgentMentionCandidate(AgentContextMention Mention, string Detail);

// A live object and the element that owns it, in the scene of the editor whose history records edits to it.
internal sealed record AgentLiveObject(CoreObject Object, Element? Element);

internal enum AgentTurnRevertResult
{
    Reverted,
    PartlyReverted,
    HistoryChanged,
    Unavailable
}

// The scenes whose edits stayed, when a turn that edited several scenes could revert only some of them.
internal sealed record AgentTurnRevert(AgentTurnRevertResult Result, IReadOnlyList<string> UnrevertedScenes)
{
    // The HTML files that keep what the turn wrote, because somebody else has written them since.
    public IReadOnlyList<string> KeptFiles { get; init; } = [];
}

// What scenes hold of turns' edits. Changes describes it to the agent, the newest last. Obstacle says why it cannot be undone,
// or is null when it can.
internal sealed record AgentTurnEdits(int TurnCount, int TransactionCount, IReadOnlyList<string> Changes, string? Obstacle);
