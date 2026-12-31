using System.Text.Json;
using System.Text.Json.Nodes;
using Tomlyn;
using Tomlyn.Model;

namespace Beutl.AgentToolkit.Installation;

// Reads the Beutl entry in an agent's configuration, without starting its server.
internal static class McpEntryReader
{
    // The profile that the entry is for, or null when it names none, is not there or cannot be read.
    // target is of the agent the entry was written for, whose settings an earlier record lacks.
    public static string? ReadBeutlHome(InstalledMcpTarget mcp, AgentToolkitTarget target, string userProfile)
    {
        string? path = mcp.IsConfigFile
            ? mcp.Location
            : AgentMcpCliCommands.GetConfigPath(target.AgentId, target.Scope, userProfile);
        if (!File.Exists(path))
            return null;

        string[] keys = [AgentToolkitInstallOptions.DefaultServerName, "env", BeutlEnvironment.HomeVariable];
        string property = mcp.ServersPropertyName ?? target.McpServersPropertyName;
        try
        {
            string text = File.ReadAllText(path);
            return (mcp.ConfigFormat ?? target.McpConfigFormat) == McpConfigFormat.CodexToml
                ? ReadToml(text, [property, .. keys])
                : ReadJson(text, [.. property.Split('.', StringSplitOptions.RemoveEmptyEntries), .. keys]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or TomlException)
        {
            return null;
        }
    }

    private static string? ReadJson(string text, string[] keys)
    {
        var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        JsonNode? node = JsonNode.Parse(text, documentOptions: options);
        foreach (string key in keys)
            node = (node as JsonObject)?[key];
        return node is JsonValue value && value.TryGetValue(out string? home) ? home : null;
    }

    private static string? ReadToml(string text, string[] keys)
    {
        object? node = TomlSerializer.Deserialize<TomlTable>(text);
        foreach (string key in keys)
            node = node is TomlTable table && table.TryGetValue(key, out object? child) ? child : null;
        return node as string;
    }
}
