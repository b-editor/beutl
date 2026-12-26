using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Sessions;

// The shared media folders this computer keeps are in the profile's settings, which the server leaves at their defaults
// otherwise. File sessions resolve beutl-media: references with them, as the editor does. The server only reads the file:
// the editor owns it.
internal static class ProfileSharedMediaFolders
{
    // The file GlobalConfiguration.DefaultFilePath names, for the profile the server runs in.
    private const string SettingsFileName = "settings.json";

    internal static void Read(EditorConfig editor, string profileDirectory)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        string file = Path.Combine(profileDirectory, SettingsFileName);
        var found = new List<(string Name, string Path)>();
        try
        {
            if (!File.Exists(file))
                return;
            using var stream = new FileStream(
                file,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            if (JsonNode.Parse(stream)?["Editor"]?["SharedMediaFolders"] is not JsonObject folders)
                return;
            // The same entries EditorConfig keeps when the editor reads the file.
            foreach ((string name, JsonNode? value) in folders)
            {
                if (
                    value is JsonValue location
                    && location.TryGetValue(out string? path)
                    && SharedMediaFolders.IsValidName(name)
                    && Path.IsPathFullyQualified(path)
                )
                {
                    found.Add((name, path));
                }
            }
        }
        // A JsonObject reads its properties on first use, which throws ArgumentException for a repeated key, as
        // GlobalConfiguration.TryParse expects.
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or JsonException
                        or InvalidOperationException
                        or ArgumentException
            )
        {
            return;
        }

        foreach ((string name, string path) in found)
            editor.SharedMediaFolders[name] = path;
    }
}
