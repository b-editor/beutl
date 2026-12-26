using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.Extensibility;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Extensions;

// Holds only copied metadata and the extension ID. Each call leases the extension, so a removed
// package is never rooted by the server and unloads only after its running calls finish.
internal sealed class ExtensionTool(
    ExtensionId extensionId,
    string extensionType,
    string declaredName,
    Tool protocolTool,
    IExtensionProvider extensions,
    IExtensionToolRunner runner,
    ILogger logger
) : McpServerTool
{
    public string ExtensionType => extensionType;

    // The name the extension declared, which it is called by; the agent calls the listed name, which has the prefix.
    public string DeclaredName => declaredName;

    public override Tool ProtocolTool => protocolTool;

    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default
    )
    {
        if (!extensions.TryAcquire(extensionId, out IExtensionLease<McpToolExtension>? lease))
            return CreateUnavailableResult(protocolTool.Name);

        using (lease)
        {
            try
            {
                JsonElement arguments = CreateArguments(request.Params?.Arguments);
                McpToolResult? result = await runner
                    .InvokeAsync(lease.Extension, declaredName, arguments, cancellationToken)
                    .ConfigureAwait(false);
                return result is null ? Failed("The extension returned no result.") : ToProtocolResult(result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "MCP tool {ToolName} from {ExtensionType} failed.",
                    protocolTool.Name,
                    extensionType
                );
                return Failed(ex.Message);
            }
        }
    }

    private static JsonElement CreateArguments(IDictionary<string, JsonElement>? arguments) =>
        JsonSerializer.SerializeToElement(arguments ?? new Dictionary<string, JsonElement>());

    private static CallToolResult ToProtocolResult(McpToolResult result)
    {
        var content = new List<ContentBlock>(result.Content.Count);
        foreach (McpToolContent block in result.Content)
        {
            content.Add(
                block switch
                {
                    McpTextContent text => new TextContentBlock { Text = text.Text },
                    McpImageContent image => ImageContentBlock.FromBytes(image.Data, image.MimeType),
                    _ => throw new NotSupportedException($"Unsupported MCP tool content '{block.GetType().Name}'."),
                }
            );
        }

        return new CallToolResult
        {
            Content = content,
            StructuredContent = result.StructuredContent,
            IsError = result.IsError,
        };
    }

    public static CallToolResult CreateUnavailableResult(string toolName) =>
        Error(
            toolName,
            ErrorCode.ExtensionToolUnavailable,
            $"The extension that provided '{toolName}' is no longer loaded.",
            "Call tools/list for the tools that are currently available."
        );

    private CallToolResult Failed(string message) =>
        Error(
            protocolTool.Name,
            ErrorCode.ExtensionToolFailed,
            $"'{protocolTool.Name}' failed: {message}",
            "The tool may have applied part of its work. Read back the current state before retrying."
        );

    private static CallToolResult Error(string toolName, string code, string message, string hint) =>
        new()
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(
                        ToolResult<object?>.Failure(code, message, toolName, hint),
                        ToolResultExtensions.JsonOptions
                    ),
                },
            ],
            IsError = true,
        };
}
