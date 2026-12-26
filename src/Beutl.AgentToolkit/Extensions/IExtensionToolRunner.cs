using System.Text.Json;
using Beutl.Extensibility;

namespace Beutl.AgentToolkit.Extensions;

// What differs between the hosts of extension tools: the editor runs a tool on its UI thread in the editor of a tab, and the
// headless server runs it where it is, without an editor.
internal interface IExtensionToolRunner
{
    // Runs the tool the extension declared as toolName, whose name the agent called with a prefix.
    ValueTask<McpToolResult?> InvokeAsync(
        McpToolExtension extension,
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken
    );
}
