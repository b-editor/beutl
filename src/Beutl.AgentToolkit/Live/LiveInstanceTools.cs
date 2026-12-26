using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Live;

[McpServerToolType]
public sealed class LiveInstanceTools(LiveMcpBroker broker)
{
    [McpServerTool(Name = LiveMcpBroker.ListInstancesToolName, ReadOnly = true)]
    [Description(
        "Lists the main windows of the Beutl editors running in this profile with their instanceId, PID, the project and scene each one shows, and projects: every project the window has loaded, the shown one and those it keeps in the background. Each window is an instance with projects of its own, and the windows of one process share its PID. To work in one of them, pass its instanceId on every call (list_scenes, reads, edits, history, rendering and job polling); scene operations there also take sceneId. Calls without instanceId run headlessly on project files instead."
    )]
    public Task<ToolResult<ListAgentHostInstancesResponse>> ListInstances(CancellationToken cancellationToken) =>
        broker.ListInstancesAsync(cancellationToken);
}
