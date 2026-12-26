using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentHost;

// What an agent's render or export takes of the project whose scene the request targets: the reservation that keeps that
// project busy and its files reserved, even when the user switches to another project meanwhile, and a place among the
// running outputs. A request without a target works on the active project, as the editor's own outputs do. One instance
// serves one request.
internal sealed class AgentOutputHost(EditorService editorService, AgentSessionManager sessions)
    : IOutputOperationLeaseProvider,
        IExportObserver
{
    private EditorWorkspace? _workspace;

    // Looked up once, so the reservation and the running output belong to the same project.
    private EditorWorkspace Workspace =>
        _workspace ??= sessions.CurrentSession is { } session
            ? session.ReadOnSession(() => editorService.WorkspaceFor(session.Root))
            : editorService.ActiveWorkspace.Value;

    public IDisposable? TryBeginOutputOperation() => Workspace.TryBeginOutputOperation();

    public IObservedExport Begin(Scene scene, string outputPath)
    {
        // Agents ask from their own threads: the shared budget clears every editor's cache without
        // needing the UI thread, before the export can take frames of its own.
        editorService.ClearAllEditorCaches();
        return new AgentExport(
            Workspace,
            scene,
            outputPath,
            editorService.AppServices.GetRequiredService<INotificationService>(),
            AgentTurnHistoryTracker.RequestTurn?.ThreadId
        );
    }
}
