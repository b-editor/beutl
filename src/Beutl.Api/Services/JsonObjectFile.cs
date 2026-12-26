using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.Api.Services;

// keymap.json and extensionsSettings.json each hold one JSON object, which a save changes in the file as it is by
// then (#5235).
internal static class JsonObjectFile
{
    // The object the file holds now, for a save to change. Null when there is no file, it cannot be opened or it is
    // not one JSON object, and the save then writes what its store holds.
    public static JsonObject? TryRead(string file)
    {
        try
        {
            if (!File.Exists(file))
                return null;

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (JsonNode.Parse(stream) is not JsonObject root)
                return null;

            // A JsonObject reads its properties on first use, which throws for a repeated key.
            _ = root.Count;
            return root;
        }
        catch (Exception ex)
            when (ex is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
