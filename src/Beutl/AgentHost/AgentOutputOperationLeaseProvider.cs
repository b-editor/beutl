using Beutl.AgentToolkit.Sessions;
using Beutl.Extensibility;
using Beutl.Services;

namespace Beutl.AgentHost;

// The reservation an agent's render or export takes: that of the project whose scene the request targets, so the work
// keeps that project busy and its files reserved even when the user switches to another project meanwhile. A request
// without a target works on the active project, as the editor's own outputs do. One instance serves one request.
internal sealed class AgentOutputOperationLeaseProvider(EditorService editorService, AgentSessionManager sessions)
    : IOutputOperationLeaseProvider
{
    public IDisposable? TryBeginOutputOperation()
    {
        EditorWorkspace workspace = sessions.CurrentSession is { } session
            ? session.ReadOnSession(() => editorService.WorkspaceFor(session.Root))
            : editorService.ActiveWorkspace.Value;
        return workspace.TryBeginOutputOperation();
    }
}
