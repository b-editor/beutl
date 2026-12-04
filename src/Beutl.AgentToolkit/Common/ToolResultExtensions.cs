using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Common;

internal static class ToolResultExtensions
{
    // The text is read by the agent and shown in the thread, not embedded in HTML, so non-ASCII text is written as is.
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = ReadableJsonEncoder.Instance
    };

    // What the MCP SDK writes a tool's returned value with: its defaults, except for the encoder.
    internal static readonly JsonSerializerOptions ToolSerializerOptions = new(McpJsonUtilities.DefaultOptions)
    {
        Encoder = ReadableJsonEncoder.Instance
    };

    // The same for the tools of a host that stops before the process does. The SDK keeps what it makes of a tool, which
    // reaches the services of the host, for as long as the options of the tool live, so they must be the host's own.
    internal static JsonSerializerOptions CreateToolSerializerOptions()
    {
        // Equal options share the metadata of their types, which keeps the options it was first made for. Those are the ones
        // above, and not a host's.
        ToolSerializerOptions.MakeReadOnly();
        ToolSerializerOptions.GetTypeInfo(typeof(object));
        return new JsonSerializerOptions(ToolSerializerOptions);
    }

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
