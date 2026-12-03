using System.Text.Encodings.Web;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Common;

internal static class ToolResultExtensions
{
    // The text is read by the agent and shown in the thread, not embedded in HTML, so non-ASCII text is written as is.
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // What the MCP SDK writes a tool's returned value with: its defaults, except for the encoder.
    internal static readonly JsonSerializerOptions ToolSerializerOptions = new(McpJsonUtilities.DefaultOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // The ToolResult<T> JSON every tool returns as its text content. Extra blocks follow a success only.
    public static CallToolResult ToCallToolResult<T>(this ToolResult<T> result, IEnumerable<ContentBlock>? extra = null)
    {
        var content = new List<ContentBlock>
        {
            new TextContentBlock { Text = JsonSerializer.Serialize(result, JsonOptions) }
        };
        if (result.IsSuccess && extra is not null)
        {
            content.AddRange(extra);
        }

        return new CallToolResult
        {
            Content = content,
            IsError = false
        };
    }
}
