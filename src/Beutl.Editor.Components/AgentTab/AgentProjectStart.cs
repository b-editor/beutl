using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab;

// What the start screen's composer sends: the first message of a project that is made for it.
internal sealed record AgentProjectStart(
    AgentProviderDescriptor Provider, AgentPermissionMode PermissionMode, AgentModelOption Model, string Text,
    IReadOnlyList<AgentUserAttachment> Attachments, string[] ProviderSkills, DateTimeOffset? SendAt)
{
    // The project's Agent tab opens with the thread when it is there before the project opens.
    public Task<AgentThreadMetadata> CreateThreadAsync(
        IAgentWorkspaceHost host, string projectPath, CancellationToken cancellationToken)
    {
        string? title = AgentThreadTitleGenerator.MakeTitle(Text);
        return host.Runtime.CreateThreadAsync(projectPath, Provider, title ?? AgentStrings.NewThread, PermissionMode,
            Model.Id, cancellationToken, Model.Effort, hasPlaceholderTitle: title is null, hasAutomaticTitle: title is not null);
    }

    // Starts the thread's first turn, or has the message wait there for SendAt. The turn reports its own failures in the
    // thread. editor is one of the project.
    public async Task SendAsync(IAgentWorkspaceHost host, string projectPath, AgentThreadMetadata thread, IEditorContext? editor,
        bool leavesFormatOpen, CancellationToken cancellationToken)
    {
        AgentProjectThreadSessions project = host.ThreadSessions.ForProject(projectPath);
        project.ThreadWithOpenFormat = leavesFormatOpen ? thread.Id : null;
        AgentThreadController controller = project.GetOrCreate(host, thread.Id);
        await controller.LoadAsync(thread, cancellationToken);
        _ = controller.SubmitAsync(new AgentQueuedMessage(
            editor, Provider, Text, includeSceneContext: true, Attachments, ProviderSkills, mentions: null)
        {
            SendAt = SendAt
        });
    }
}
