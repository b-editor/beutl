using System.Text.Json;
using Avalonia.Threading;
using Beutl.AgentToolkit.Extensions;
using Beutl.Extensibility;
using Beutl.Services;

namespace Beutl.AgentHost;

// Runs the tools of extensions in the editor: on the UI thread, in the editor of the tab the call belongs to.
internal sealed class EditorExtensionToolRunner(EditorService editorService, IEditorContextServices services)
    : IExtensionToolRunner
{
    public async ValueTask<McpToolResult?> InvokeAsync(
        McpToolExtension extension,
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken
    )
    {
        AgentTurnHistoryTracker.Turn? turn = AgentTurnHistoryTracker.RequestTurn;
        Task<McpToolResult> invocation = await Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                // An Agent tab thread's call works in the thread's own editor; another client's in the selected tab.
                IEditorContext? editor = turn is null
                    ? editorService.SelectedTabItem.Value?.Context.Value
                    : AgentRequestEditor.Resolve(editorService, turn);
                var call = new McpToolCall(toolName, arguments, editor, services);
                return extension.InvokeAsync(call, cancellationToken).AsTask();
            },
            DispatcherPriority.Normal,
            cancellationToken
        );
        return await invocation.ConfigureAwait(false);
    }
}
