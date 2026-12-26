using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Media.Imaging;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.ViewModels.Dialogs;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

/// <summary>
/// The user's project templates: project packages, as the project export writes them, in a folder of BEUTL_HOME.
/// A template is named after its file.
/// </summary>
internal sealed class ProjectTemplateLibrary(string directoryPath)
{
    // A picture as wide as the dialog shows it at twice the scale.
    private const int ThumbnailDecodeWidth = 360;
    private static readonly ILogger s_logger = Log.CreateLogger<ProjectTemplateLibrary>();

    public string DirectoryPath { get; } = directoryPath;

    public static ProjectTemplateLibrary CreateDefault() =>
        new(Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "project-templates"));

    /// <summary>Reads the templates in the folder, by name. A package that cannot be read is left out.</summary>
    public Task<IReadOnlyList<ProjectTemplateItem>> LoadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Load(cancellationToken), cancellationToken);

    /// <summary>The file a template named <paramref name="name"/> is saved to.</summary>
    public string GetPackagePath(string name) =>
        Path.Combine(DirectoryPath, $"{name}.{EditorConstants.ProjectPackageExtension}");

    /// <summary>A name for a template that no template has yet: <paramref name="baseName"/>, or with a number after it.</summary>
    public string UniqueName(string baseName)
    {
        string name = baseName;
        for (int i = 2; File.Exists(GetPackagePath(name)); i++)
            name = $"{baseName} {i}";

        return name;
    }

    /// <summary>Renames a template's file, and returns the renamed template, or null when the name cannot be used.</summary>
    public ProjectTemplateItem? Rename(ProjectTemplateItem template, string newName)
    {
        newName = newName.Trim();
        if (
            template.PackagePath is not { } packagePath
            || newName.Length == 0
            || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
        )
        {
            return null;
        }

        string target = GetPackagePath(newName);
        if (File.Exists(target) && !string.Equals(target, packagePath, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            File.Move(packagePath, target);
            return TryRead(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to rename the project template {Template}.", packagePath);
            return null;
        }
    }

    public bool Delete(ProjectTemplateItem template)
    {
        if (template.PackagePath is not { } packagePath)
            return false;

        try
        {
            File.Delete(packagePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to delete the project template {Template}.", packagePath);
            return false;
        }
    }

    private IReadOnlyList<ProjectTemplateItem> Load(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(DirectoryPath))
            return [];

        var templates = new List<ProjectTemplateItem>();
        foreach (string file in Directory.EnumerateFiles(DirectoryPath, $"*.{EditorConstants.ProjectPackageExtension}"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryRead(file) is { } template)
                templates.Add(template);
        }

        templates.Sort((x, y) => StringComparer.CurrentCultureIgnoreCase.Compare(x.Name, y.Name));
        return templates;
    }

    // The size, rates and layout of the project's first scene, and the project's picture, read from the package
    // without unpacking it.
    internal static ProjectTemplateItem? TryRead(string packagePath)
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(packagePath);
            ZipArchiveEntry? projectEntry = zip.Entries.FirstOrDefault(entry =>
                !entry.FullName.Contains('/')
                && entry.Name.EndsWith($".{EditorConstants.ProjectFileExtension}", StringComparison.OrdinalIgnoreCase)
            );
            if (
                projectEntry is null
                || FindFirstScene(zip, ReadJson(projectEntry)) is not { } sceneEntry
                || ReadJson(sceneEntry) is not { } scene
            )
            {
                s_logger.LogWarning("The project template {Template} holds no project with a scene.", packagePath);
                return null;
            }

            (int width, int height) = ReadSize(scene);
            string frameRate =
                scene.TryGetPropertyValueAsJsonValue("FrameRate", out string? rate)
                && FrameRateText.Parse(rate) is { } parsed
                    ? FrameRateText.Format(parsed)
                    : "30";
            int sampleRate =
                scene.TryGetPropertyValueAsJsonValue("SampleRate", out int samples) && samples > 0 ? samples : 44100;
            SpeakerLayout channels =
                scene.TryGetPropertyValueAsJsonValue("ChannelLayout", out int layout)
                && Enum.IsDefined((SpeakerLayout)layout)
                    ? (SpeakerLayout)layout
                    : SpeakerLayout.Stereo;

            return ProjectTemplateItem.FromPackage(
                packagePath,
                Path.GetFileNameWithoutExtension(packagePath),
                width,
                height,
                frameRate,
                sampleRate,
                channels,
                ReadThumbnail(zip, projectEntry),
                ReadDockLayout(zip, sceneEntry)
            );
        }
        catch (Exception ex)
            when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to read the project template {Template}.", packagePath);
            return null;
        }
    }

    private static JsonObject? ReadJson(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        return JsonNode.Parse(stream) as JsonObject;
    }

    // The project's first item, which the project names relative to its file. A name the package cannot resolve,
    // as an absolute one, falls back to the scene nearest the top.
    private static ZipArchiveEntry? FindFirstScene(ZipArchive zip, JsonObject? project)
    {
        if (
            project?["items"] is JsonArray { Count: > 0 } items
            && items[0] is JsonValue first
            && first.TryGetValue(out string? reference)
            && !reference.Contains(':')
            && zip.GetEntry(reference.Replace('\\', '/').TrimStart('.', '/')) is { } entry
        )
        {
            return entry;
        }

        return zip
            .Entries.Where(e =>
                e.Name.EndsWith($".{EditorConstants.SceneFileExtension}", StringComparison.OrdinalIgnoreCase)
            )
            .OrderBy(e => e.FullName.Count(c => c == '/'))
            .ThenBy(e => e.FullName, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static (int Width, int Height) ReadSize(JsonObject scene)
    {
        if (
            scene.TryGetPropertyValueAsJsonValue("Width", out int width)
            && scene.TryGetPropertyValueAsJsonValue("Height", out int height)
            && width > 0
            && height > 0
        )
        {
            return (width, height);
        }

        // "1920, 1080"
        if (
            scene.TryGetPropertyValueAsJsonValue("FrameSize", out string? frameSize)
            && frameSize.Split(',') is [{ } w, { } h]
            && int.TryParse(w, out width)
            && int.TryParse(h, out height)
        )
        {
            return (width, height);
        }

        return (1920, 1080);
    }

    private static Bitmap? ReadThumbnail(ZipArchive zip, ZipArchiveEntry projectEntry)
    {
        string path = $"{EditorConstants.BeutlFolder}/{EditorConstants.ThumbnailFolder}/{projectEntry.Name}.png";
        if (zip.GetEntry(path) is not { } entry)
            return null;

        try
        {
            // The decoder seeks, which a zip entry's stream cannot.
            using var buffer = new MemoryStream();
            using (Stream stream = entry.Open())
                stream.CopyTo(buffer);

            buffer.Position = 0;
            return Bitmap.DecodeToWidth(buffer, ThumbnailDecodeWidth, BitmapInterpolationMode.HighQuality);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogDebug(ex, "Failed to read the picture of a project template.");
            return null;
        }
    }

    private static JsonObject? ReadDockLayout(ZipArchive zip, ZipArchiveEntry sceneEntry)
    {
        string directory = sceneEntry.FullName.Contains('/')
            ? sceneEntry.FullName[..(sceneEntry.FullName.LastIndexOf('/') + 1)]
            : string.Empty;
        string path =
            $"{directory}{EditorConstants.BeutlFolder}/{EditorConstants.ViewStateFolder}/"
            + $"{Path.GetFileNameWithoutExtension(sceneEntry.Name)}.config";
        // A package made elsewhere may still hold its tools' state, such as a folder on another machine.
        return zip.GetEntry(path) is { } entry && ReadJson(entry) is { } state
            ? ProjectPackageService.TemplateLayoutOf(state)
            : null;
    }
}
