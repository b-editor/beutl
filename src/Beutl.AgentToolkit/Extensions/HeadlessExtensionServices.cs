using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Beutl.Extensibility;
using Beutl.RuntimeComponents;

namespace Beutl.AgentToolkit.Extensions;

// What an extension tool gets from a host that has no editor, and nothing more: the extensions of the host, which it can
// look up through leases, and the software that they have installed. There is no editor service to hand out. As
// IServiceProvider the same is what Extension.Load sees.
internal sealed class HeadlessExtensionServices(IExtensionProvider extensions, RuntimeComponentManager components)
    : IEditorContextServices,
        IServiceProvider
{
    public IExtensionProvider ExtensionProvider => extensions;

    public bool TryGetService<T>([NotNullWhen(true)] out T? service)
        where T : class
    {
        service = GetService(typeof(T)) as T;
        return service is not null;
    }

    public object? GetService(Type serviceType) =>
        serviceType == typeof(IExtensionProvider) ? extensions
        : serviceType == typeof(RuntimeComponentManager) ? components
        : null;
}

// Runs a tool where the call arrives, without an editor.
internal sealed class HeadlessExtensionToolRunner(IEditorContextServices services) : IExtensionToolRunner
{
    public async ValueTask<McpToolResult?> InvokeAsync(
        McpToolExtension extension,
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken
    )
    {
        var call = new McpToolCall(toolName, arguments, editorContext: null, services);
        // A handler may work before its first await, so it starts on a pool thread and not on the one that reads requests.
        return await Task.Run(() => extension.InvokeAsync(call, cancellationToken).AsTask(), cancellationToken)
            .ConfigureAwait(false);
    }
}
