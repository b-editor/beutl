using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor;

/// <summary>
/// The folder of the user's project templates, which are project packages. A template is named after its file.
/// </summary>
internal sealed class ProjectTemplateFolder(string directoryPath)
{
    public string DirectoryPath { get; } = directoryPath;

    public static ProjectTemplateFolder Of(string home) => new(Path.Combine(home, "project-templates"));

    /// <summary>The file a template named <paramref name="name"/> is saved to.</summary>
    public string GetPackagePath(string name)
        => Path.Combine(DirectoryPath, $"{name}.{EditorConstants.ProjectPackageExtension}");

    /// <summary>A name for a template that no template has yet: <paramref name="baseName"/>, or with a number after it.</summary>
    public string UniqueName(string baseName)
    {
        string name = baseName;
        for (int i = 2; File.Exists(GetPackagePath(name)); i++)
            name = $"{baseName} {i}";

        return name;
    }

    /// <summary>The templates in the folder, in no order. A package that cannot be read is left out.</summary>
    public IEnumerable<ProjectTemplatePackage> Read()
        => !Directory.Exists(DirectoryPath) ? []
            : Directory.EnumerateFiles(DirectoryPath, $"*.{EditorConstants.ProjectPackageExtension}")
                .Select(ProjectTemplatePackage.TryRead).OfType<ProjectTemplatePackage>();
}

/// <summary>
/// What a project package tells of the project's first scene, read without unpacking it. FrameRate is as the scene has it, and
/// null when it has none.
/// </summary>
internal sealed record ProjectTemplatePackage(
    string PackagePath, int Width, int Height, string? FrameRate, int SampleRate, SpeakerLayout Channels, JsonObject? DockLayout)
{
    private static readonly ILogger s_logger = Log.CreateLogger<ProjectTemplatePackage>();

    public string Name => Path.GetFileNameWithoutExtension(PackagePath);

    public static ProjectTemplatePackage? TryRead(string packagePath)
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(packagePath);
            if (FindProject(zip) is not { } projectEntry
                || FindFirstScene(zip, ReadJson(projectEntry)) is not { } sceneEntry
                || ReadJson(sceneEntry) is not { } scene)
            {
                s_logger.LogWarning("The project template {Template} holds no project with a scene.", packagePath);
                return null;
            }

            (int width, int height) = ReadSize(scene);
            int sampleRate = scene.TryGetPropertyValueAsJsonValue("SampleRate", out int samples) && samples > 0
                ? samples
                : 44100;
            SpeakerLayout channels = scene.TryGetPropertyValueAsJsonValue("ChannelLayout", out int layout)
                                     && Enum.IsDefined((SpeakerLayout)layout)
                ? (SpeakerLayout)layout
                : SpeakerLayout.Stereo;
            return new ProjectTemplatePackage(
                packagePath, width, height, scene.TryGetPropertyValueAsJsonValue("FrameRate", out string? rate) ? rate : null, sampleRate, channels,
                ReadDockLayout(zip, sceneEntry));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to read the project template {Template}.", packagePath);
            return null;
        }
    }

    /// <summary>Opens the project's picture for as long as <paramref name="read"/> takes, in a stream that can seek.</summary>
    public T? ReadPicture<T>(Func<Stream, T?> read)
        where T : class
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(PackagePath);
            if (FindProject(zip) is not { } projectEntry
                || zip.GetEntry($"{EditorConstants.BeutlFolder}/{EditorConstants.ThumbnailFolder}/{projectEntry.Name}.png") is not { } entry)
            {
                return null;
            }

            // The decoder seeks, which a zip entry's stream cannot.
            using var buffer = new MemoryStream();
            using (Stream stream = entry.Open())
                stream.CopyTo(buffer);

            buffer.Position = 0;
            return read(buffer);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogDebug(ex, "Failed to read the picture of a project template.");
            return null;
        }
    }

    private static ZipArchiveEntry? FindProject(ZipArchive zip) => zip.Entries.FirstOrDefault(entry =>
        !entry.FullName.Contains('/')
        && entry.Name.EndsWith($".{EditorConstants.ProjectFileExtension}", StringComparison.OrdinalIgnoreCase));

    private static JsonObject? ReadJson(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        return JsonNode.Parse(stream) as JsonObject;
    }

    // The project's first item, which the project names relative to its file. A name the package cannot resolve,
    // as an absolute one, falls back to the scene nearest the top.
    private static ZipArchiveEntry? FindFirstScene(ZipArchive zip, JsonObject? project)
    {
        if (project?["items"] is JsonArray { Count: > 0 } items
            && items[0] is JsonValue first
            && first.TryGetValue(out string? reference)
            && !reference.Contains(':')
            && zip.GetEntry(reference.Replace('\\', '/').TrimStart('.', '/')) is { } entry)
        {
            return entry;
        }

        return zip.Entries
            .Where(e => e.Name.EndsWith($".{EditorConstants.SceneFileExtension}", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Count(c => c == '/'))
            .ThenBy(e => e.FullName, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static (int Width, int Height) ReadSize(JsonObject scene)
    {
        if (scene.TryGetPropertyValueAsJsonValue("Width", out int width)
            && scene.TryGetPropertyValueAsJsonValue("Height", out int height)
            && width > 0 && height > 0)
        {
            return (width, height);
        }

        // "1920, 1080"
        if (scene.TryGetPropertyValueAsJsonValue("FrameSize", out string? frameSize)
            && frameSize.Split(',') is [{ } w, { } h]
            && int.TryParse(w, out width) && int.TryParse(h, out height))
        {
            return (width, height);
        }

        return (1920, 1080);
    }

    private static JsonObject? ReadDockLayout(ZipArchive zip, ZipArchiveEntry sceneEntry)
    {
        string directory = sceneEntry.FullName.Contains('/')
            ? sceneEntry.FullName[..(sceneEntry.FullName.LastIndexOf('/') + 1)]
            : string.Empty;
        string path = $"{directory}{EditorConstants.BeutlFolder}/{EditorConstants.ViewStateFolder}/"
                      + $"{Path.GetFileNameWithoutExtension(sceneEntry.Name)}.config";
        // A package made elsewhere may still hold its tools' state, such as a folder on another machine.
        return zip.GetEntry(path) is { } entry && ReadJson(entry) is { } state
            ? ProjectPackageService.TemplateLayoutOf(state)
            : null;
    }
}
