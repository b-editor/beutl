using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Extensibility;

namespace Beutl.AgentToolkit.Tests.Helpers;

// An extension that offers the tools it is given and answers each call with the delegate.
internal sealed class TestToolExtension(
    IReadOnlyList<McpToolDefinition> tools,
    Func<McpToolCall, ValueTask<McpToolResult>> invoke,
    string? capabilities = null,
    string? name = null
) : McpToolExtension
{
    public override string Name => name ?? base.Name;

    public override string? Capabilities => capabilities;

    public override IReadOnlyList<McpToolDefinition> Tools => tools;

    public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken) =>
        invoke(call);
}

internal static class TestExtensionProviders
{
    private static int s_nextPackageId = -50000;

    // A provider holding the extensions, each as if its package were the given ID; a null ID is an extension that is not
    // from a package.
    public static ExtensionProvider Create(params (string? PackageId, McpToolExtension Extension)[] extensions)
    {
        var provider = new ExtensionProvider(new GlobalConfiguration().ExtensionConfig);
        foreach ((string? packageId, McpToolExtension extension) in extensions)
        {
            if (packageId is not null)
                ExtensionGuard.SetPackage(extension, new LocalPackage { Name = packageId });
            provider.AddExtensions(Interlocked.Decrement(ref s_nextPackageId), [extension]);
        }

        return provider;
    }
}
