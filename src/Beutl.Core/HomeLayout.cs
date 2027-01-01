using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl;

// Where Beutl keeps its own files and folders in the Beutl home. Each is in a folder that says what losing it means:
//
//   config/      what the user chose
//   state/       what belongs to this computer and cannot be made again, such as agent threads and paired phones
//   components/  software that is downloaded again when it is missing
//   cache/       what is made again when it is missing
//
// These are directly in the home, and not listed here:
//
//   - what users put files in or open: materials, templates, luts, project-templates, nodeTemplates, sideloads, proxies
//   - what released extensions look for there: extensionsSettings.json, ffmpeg
//   - what builds of Beutl with and without this layout have to share while both are in use: the sign-in, whose refresh
//     token is valid once and so must not exist in two files, the installed packages with their lists and locks, the token
//     of the MCP server and the list of running editors
//   - log and tmp
//
// A home from an earlier version has all of it directly in the home, and is used like that until HomeLayoutMigration has moved it.
internal static class HomeLayout
{
    public const string Settings = "settings.json";
    public const string Preferences = "preferences.json";
    public const string Keymap = "keymap.json";
    public const string OutputPresets = "output-presets.json";
    public const string DockLayoutPresets = "dock-layout-presets.json";

    public const string AgentThreads = "agent-threads";
    // In the folder that the threads are in. Every window of Beutl holds it for reading for as long as it is open.
    public const string AgentAttachmentsLock = ".agent-attachments.lock";
    public const string RemoteControl = "remote-control";
    public const string Browser = "browser";
    public const string Sync = "sync";
    public const string RuntimeComponents = "runtime-components.json";
    public const string AgentToolkitInstall = "agent-toolkit-install.json";
    public const string AcceptedLicenses = "accepted-licenses.json";

    public const string Cef = "cef";
    public const string Node = "node";
    public const string OnnxRuntime = "onnxruntime";
    public const string MattingModels = "matting-models";
    public const string SpeechModels = "speech-models";

    public const string AgentModels = "agent-models";
    public const string JitProfiles = "jitProfiles";
    public const string PackageApiChecks = "packageApiChecks.json";
    public const string McpPackageApiChecks = "packageApiChecks.mcp.json";
    public const string PackageDisplayNames = "packageDisplayNames.json";
    public const string ExtensionUpdates = "extensionUpdates";
    public const string RemoteContents = "remote-contents";
    public const string ContentHashes = "content-hashes.json";
    // Of what is in no project, and what is known about the models.
    public const string Mattes = "mattes";
    public const string Motion = "motion";
    // Frames of scenes that were rendered to be played later. The settings can name another folder.
    public const string RenderedFrames = "frames";
    // The pictures that the last notifications show.
    public const string ExportNotifications = "export-notifications";

    private const string ConfigFolder = "config";
    private const string StateFolder = "state";
    private const string ComponentsFolder = "components";
    private const string CacheFolder = "cache";
    private const string MarkerName = "home-layout.json";

    private static readonly FrozenDictionary<string, string> s_folders = new Dictionary<string, string>
    {
        [Settings] = ConfigFolder,
        [Preferences] = ConfigFolder,
        [Keymap] = ConfigFolder,
        [OutputPresets] = ConfigFolder,
        [DockLayoutPresets] = ConfigFolder,
        [AgentThreads] = StateFolder,
        [RemoteControl] = StateFolder,
        [Browser] = StateFolder,
        [Sync] = StateFolder,
        [RuntimeComponents] = StateFolder,
        [AgentToolkitInstall] = StateFolder,
        [AcceptedLicenses] = StateFolder,
        [Cef] = ComponentsFolder,
        [Node] = ComponentsFolder,
        [OnnxRuntime] = ComponentsFolder,
        [MattingModels] = ComponentsFolder,
        [SpeechModels] = ComponentsFolder,
        [AgentModels] = CacheFolder,
        [JitProfiles] = CacheFolder,
        [PackageApiChecks] = CacheFolder,
        [McpPackageApiChecks] = CacheFolder,
        [PackageDisplayNames] = CacheFolder,
        [ExtensionUpdates] = CacheFolder,
        [RemoteContents] = CacheFolder,
        [ContentHashes] = CacheFolder,
        [Mattes] = CacheFolder,
        [Motion] = CacheFolder,
        [RenderedFrames] = CacheFolder,
        [ExportNotifications] = CacheFolder,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // The entries that are in their folders, by home. Read once: a process that saw a file move between two calls would
    // write to both places.
    private static readonly ConcurrentDictionary<string, IReadOnlySet<string>> s_placed = new(StringComparer.Ordinal);

    public static IReadOnlyCollection<string> Entries => s_folders.Keys;

    public static string GetPath(string entry) => GetPath(BeutlEnvironment.GetHomeDirectoryPath(), entry);

    // The folder it is in exists afterwards, so that a file can be written at once.
    public static string GetPath(string home, string entry)
    {
        string placed = GetPlacedPath(home, entry);
        if (!s_placed.GetOrAdd(Path.GetFullPath(home), ReadPlaced).Contains(entry))
            return Path.Combine(home, entry);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(placed)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A home that cannot be written to can still be read. What writes the file says what is wrong.
        }

        return placed;
    }

    // Where the entry is in a home that has the layout.
    internal static string GetPlacedPath(string home, string entry) => Path.Combine(home, s_folders[entry], entry);

    // Where a file is that a path from before the move names, such as a transcript's path of a picture that was sent. The path
    // itself when the file is there, or in neither place.
    public static string ResolveFormerPath(string path, string entry)
    {
        for (string? directory = Path.GetDirectoryName(path); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (Path.GetFileName(directory) != entry || Path.GetDirectoryName(directory) is not { } home)
                continue;

            string placed = Path.Combine(GetPlacedPath(home, entry), Path.GetRelativePath(directory, path));
            return !File.Exists(path) && File.Exists(placed) ? placed : path;
        }

        return path;
    }

    private static IReadOnlySet<string> ReadPlaced(string home)
        => ReadMarker(home) ?? (HasFormerEntries(home) ? FrozenSet<string>.Empty : s_folders.Keys.ToFrozenSet(StringComparer.Ordinal));

    private static bool HasFormerEntries(string home) => s_folders.Keys.Any(entry => Path.Exists(Path.Combine(home, entry)));

    // The entries that are in their folders, or null for a home without a record of them. The record keeps a home from being
    // taken for an old one when an earlier version runs on it later and puts its files directly in it.
    internal static IReadOnlySet<string>? ReadMarker(string home)
    {
        string json;
        try
        {
            json = File.ReadAllText(GetMarkerPath(home));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json)?["entries"] is JsonArray entries)
                return entries.Select(entry => entry?.GetValue<string>()).OfType<string>().ToFrozenSet(StringComparer.Ordinal);
        }
        // A JsonObject reads its properties on first use, which throws ArgumentException for a repeated key.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
        }

        // Only a home with the layout has the file, whatever became of what it says.
        return s_folders.Keys.ToFrozenSet(StringComparer.Ordinal);
    }

    internal static void WriteMarker(string home, IEnumerable<string> entries)
    {
        // First, as this process has to look for the entries where they are, whether or not that can be recorded.
        s_placed[Path.GetFullPath(home)] = entries.ToFrozenSet(StringComparer.Ordinal);
        string path = GetMarkerPath(home);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = new JsonObject
        {
            ["entries"] = new JsonArray([.. entries.Order(StringComparer.Ordinal).Select(entry => (JsonNode)entry)]),
        };
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, json.ToJsonString());
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static string GetMarkerPath(string home) => Path.Combine(home, StateFolder, MarkerName);
}
