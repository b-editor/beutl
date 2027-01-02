using System.Diagnostics.CodeAnalysis;
using Beutl.Editor.Html;
using Beutl.Engine;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor;

/// <summary>
/// Result of a resource relocation operation.
/// </summary>
/// <param name="SuccessCount">Number of property updates (file sources) or font files (fonts) that were successfully relocated. Granularity differs from <paramref name="FailedResources"/>.Count.</param>
/// <param name="FailedResources">Identifiers of resources that could not be relocated. The string format depends on the failure path: local file paths for missing sources, "<c>uri (guid.property)</c>" for per-property URI rewrites that threw, full URI strings for file-copy failures, and font family names for font failures.</param>
public sealed record RelocationResult(int SuccessCount, IReadOnlyList<string> FailedResources);

/// <summary>
/// Service for copying resource files and rewriting their URIs.
/// </summary>
public class ResourceRelocationService
{
    private readonly ILogger _logger = Log.CreateLogger<ResourceRelocationService>();
    private readonly Func<string, IEnumerable<string>>? _fontFileFinder;

    public ResourceRelocationService()
    {
    }

    /// <summary>
    /// Constructor for testing. Allows customizing the font file search logic.
    /// </summary>
    /// <param name="fontFileFinder">Font file search function.</param>
    internal ResourceRelocationService(Func<string, IEnumerable<string>> fontFileFinder)
    {
        _fontFileFinder = fontFileFinder;
    }

    /// <summary>
    /// Copies file sources to the project's resources directory and updates their URIs.
    /// </summary>
    public virtual async Task<RelocationResult> RelocateFileSourcesAsync(
        IEnumerable<(Guid Object, string PropertyName, Uri OriginalUri)> sources,
        Project stagingProject,
        string projectDirectory,
        CancellationToken cancellationToken = default)
    {
        string resourcesDir = Path.Combine(projectDirectory, "resources");
        Directory.CreateDirectory(resourcesDir);

        var references = sources.ToArray();
        var sceneDirectories = CreateSceneDirectories(references, stagingProject, resourcesDir, cancellationToken);
        int count = 0;
        List<string> failedResources = [];
        var pageCopies = new Dictionary<string, string>(HtmlCompositionElements.PathComparer);
        // Pages go first, the outermost folder before those in it, so that other references to their files share the copy.
        foreach (var group in references.GroupBy(i => i.OriginalUri)
                     .OrderBy(group => WebPageFiles.IsPage(group.Key.LocalPath) ? Path.GetDirectoryName(group.Key.LocalPath)!.Length : int.MaxValue))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var originalUri = group.Key;
            string sourceFilePath = Path.GetFullPath(originalUri.LocalPath);
            if (!File.Exists(sourceFilePath))
            {
                _logger.LogWarning("Source file not found: {FilePath}", sourceFilePath);
                failedResources.Add(sourceFilePath);
                continue;
            }

            string destFilePath;
            try
            {
                ModelSource? model = group.Select(item => GetFileSource(stagingProject, item.Object, item.PropertyName))
                    .OfType<ModelSource>().FirstOrDefault();
                if (model != null)
                {
                    destFilePath = await CopyModelAsync(model, resourcesDir, cancellationToken);
                }
                else if (pageCopies.TryGetValue(sourceFilePath, out string? copied))
                {
                    destFilePath = copied;
                }
                else if (WebPageFiles.IsPage(sourceFilePath)
                    && group.Any(item => GetFileSource(stagingProject, item.Object, item.PropertyName) is HtmlSource))
                {
                    var sceneDirectory = sceneDirectories.FirstOrDefault(pair => sourceFilePath.StartsWith(pair.Key, StringComparison.Ordinal));
                    string folder = Path.GetDirectoryName(sourceFilePath)!;
                    string destination = sceneDirectory.Key != null
                        ? Path.Combine(sceneDirectory.Value, folder[Math.Min(folder.Length, sceneDirectory.Key.Length)..])
                        : GetUniqueFilePath(resourcesDir, Path.GetFileNameWithoutExtension(sourceFilePath));
                    destFilePath = await CopyPageAsync(sourceFilePath, destination, projectDirectory, pageCopies, cancellationToken);
                }
                else
                {
                    var sceneDirectory = sceneDirectories.FirstOrDefault(pair => sourceFilePath.StartsWith(pair.Key, StringComparison.Ordinal));
                    destFilePath = sceneDirectory.Key != null
                        ? Path.Combine(sceneDirectory.Value, sourceFilePath[sceneDirectory.Key.Length..])
                        : GetUniqueFilePath(resourcesDir, Path.GetFileName(sourceFilePath));
                    Directory.CreateDirectory(Path.GetDirectoryName(destFilePath)!);
                    await CopyFileAsync(sourceFilePath, destFilePath, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to copy file: {Uri}", originalUri);
                failedResources.Add(originalUri.ToString());
                continue;
            }

            foreach ((Guid id, string prop, _) in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    UpdateUri(stagingProject, id, prop, UriHelper.CreateFromPath(destFilePath));
                    if (GetFileSource(stagingProject, id, prop) is ModelSource relocatedModel
                        && ExternalResourceCollector.RequiresRelocation(relocatedModel, projectDirectory))
                    {
                        // Some formats retain absolute buffer/material references. The
                        // copied source is then incomplete even when its meshes can render.
                        failedResources.Add($"{originalUri} ({id}.{prop})");
                    }
                    count++;
                    _logger.LogDebug("Relocated file: {OriginalPath} -> {NewPath}", sourceFilePath, destFilePath);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to update URI for {Id}.{Property}: {Uri}", id, prop, originalUri);
                    failedResources.Add($"{originalUri} ({id}.{prop})");
                }
            }
        }

        return new RelocationResult(count, failedResources);
    }

    private static Dictionary<string, string> CreateSceneDirectories(
        IEnumerable<(Guid Object, string PropertyName, Uri OriginalUri)> sources,
        Project project,
        string resourcesDirectory,
        CancellationToken cancellationToken)
    {
        // Scene include/exclude patterns are relative to the scene directory. Keep
        // each external tree separate so its **/*.belm glob cannot load other scenes' clips.
        // Only collected references are copied; unrelated files stay outside the package.
        var directories = new Dictionary<string, string>(StringComparer.Ordinal);
        var scenes = sources
            .Where(source => source.PropertyName == nameof(CoreObject.Uri) && FindObject(project, source.Object) is Scene)
            .Select(source => (Path: source.OriginalUri.LocalPath, Directory: Path.GetDirectoryName(Path.GetFullPath(source.OriginalUri.LocalPath))!))
            .OrderBy(scene => scene.Directory.Length);
        foreach (var scene in scenes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string prefix = Path.EndsInDirectorySeparator(scene.Directory)
                ? scene.Directory
                : scene.Directory + Path.DirectorySeparatorChar;
            if (directories.Keys.Any(parent => prefix.StartsWith(parent, StringComparison.Ordinal)))
                continue;

            string destination = GetUniqueFilePath(resourcesDirectory, Path.GetFileNameWithoutExtension(scene.Path));
            Directory.CreateDirectory(destination);
            directories.Add(prefix, destination);
        }
        return directories;
    }

    internal static void RebaseProjectDirectory(Project project, string sourceDirectory, string destinationDirectory)
    {
        string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory)) + Path.DirectorySeparatorChar;
        var references = ExternalResourceCollector.Collect(project, destinationDirectory).FileSources.ToArray();
        foreach ((Guid id, string property, Uri uri) in references)
        {
            string path = Path.GetFullPath(uri.LocalPath);
            if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                // An internal model can depend on external buffers or materials.
                // Relocate its complete bundle before asking Assimp to reopen it.
                if (GetFileSource(project, id, property) is ModelSource model
                    && ExternalResourceCollector.RequiresRelocation(model, sourceDirectory))
                    continue;
                UpdateUri(project, id, property, UriHelper.CreateFromPath(Path.Combine(destinationDirectory, path[prefix.Length..])));
            }
        }
    }

    private static IFileSource? GetFileSource(Project project, Guid id, string propertyName)
    {
        if (FindObject(project, id) is not { } obj) return null;
        if (propertyName == nameof(INodeMember.Property) && obj is INodeMember { Property: { } adapter })
            return adapter.GetValue() as IFileSource;
        IFileSource? result = null;
        CoreSerializer.Visit(obj, visit =>
        {
            if (visit.Value is IFileSource source && ExternalResourceCollector.GetFileReference(visit) is { } reference
                && ReferenceEquals(reference.Object, obj) && reference.PropertyName == propertyName)
            {
                result = source;
                return true;
            }
            return false;
        });
        return result;
    }

    private static CoreObject? FindObject(Project project, Guid id)
    {
        CoreObject? result = null;
        CoreSerializer.Visit(project, visit =>
        {
            if (visit.Value is CoreObject obj && obj.Id.Value == id)
            {
                result = obj;
                return true;
            }
            return false;
        });
        return result;
    }

    private static async Task<string> CopyModelAsync(ModelSource model, string resourcesDirectory, CancellationToken token)
    {
        (string commonDirectory, string[] files) = GetModelFileLayout(model.Uri.LocalPath, [.. model.Dependencies]);
        string mainPath = files[0];
        string directory = GetUniqueFilePath(resourcesDirectory, Path.GetFileNameWithoutExtension(mainPath));
        Directory.CreateDirectory(directory);
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            string destination = Path.Combine(directory, Path.GetRelativePath(commonDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await CopyFileAsync(file, destination, token);
        }
        return Path.Combine(directory, Path.GetRelativePath(commonDirectory, mainPath));
    }

    private static async Task<string> CopyPageAsync(string page, string directory, string projectDirectory,
        Dictionary<string, string> copies, CancellationToken token)
    {
        string folder = Path.GetDirectoryName(page)!;
        var copied = new List<(string File, string Copy)>();
        foreach (string file in WebPageFiles.FindForCopy(page, projectDirectory))
        {
            token.ThrowIfCancellationRequested();
            string destination = Path.Combine(directory, Path.GetRelativePath(folder, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await CopyFileAsync(file, destination, token);
            copied.Add((file, destination));
        }

        foreach ((string file, string copy) in copied) copies.TryAdd(file, copy);
        return copied[0].Copy;
    }

    internal static (string Directory, string[] Files) GetModelFileLayout(string mainPath, string[] dependencies)
    {
        mainPath = Path.GetFullPath(mainPath);
        string[] files = [.. dependencies.Select(Path.GetFullPath).Prepend(mainPath).Distinct(StringComparer.Ordinal)];
        string commonDirectory = Path.GetDirectoryName(mainPath)!;
        foreach (string file in files)
        {
            while (!FilePathComparison.IsSameOrDescendantCanonicalPath(commonDirectory, file))
                commonDirectory = Path.GetDirectoryName(commonDirectory)
                    ?? throw new IOException("Model dependencies must be on the same filesystem root.");
        }

        return (commonDirectory, files);
    }

    private static void UpdateUri(Project stagingProject, Guid id, string propertyName, Uri newUri)
    {
        if (GetFileSource(stagingProject, id, propertyName) is { } fileSource)
        {
            // This is a relocation of the same source, not a user choosing another model.
            // Replacing the property would rebuild Model3D.Children and discard their edits.
            RelinkFileSource(fileSource, newUri);
            return;
        }
        var obj = FindObject(stagingProject, id);

        if (obj != null && propertyName == "Uri")
        {
            obj.Uri = newUri;
            return;
        }

        throw new InvalidOperationException("Failed to update URI: Object or property not found.");
    }

    /// <summary>Reopens a source in place, preserving the owning object's edits.</summary>
    public static void RelinkFileSource(IFileSource source, Uri newUri, IFileSource? validatedSource = null,
        bool synchronizeModelGeometry = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        Uri originalUri = source.Uri;
        if (source is ModelSource model && validatedSource is ModelSource loaded && loaded.Uri == newUri)
            model.RelinkFrom(loaded);
        else
            source.ReadFrom(newUri);
        if (synchronizeModelGeometry && source is ModelSource relocatedModel
            && relocatedModel.FindHierarchicalParent<Model3D>() is { } owner)
            owner.SynchronizeSourceGeometry();
        if (originalUri == newUri && source is MediaSource media)
            media.InvalidateResourceCache();
        if (source is EngineObject obj && obj.FindHierarchicalParent<Scene>() is { } scene)
        {
            // A replacement can have different content despite identical size/timestamps.
            // Keep the original fingerprint until the whole scene graph is pruned;
            // other media kinds can still refer to the old URI while remaining offline.
            scene.RemoveMediaFingerprint(newUri.AbsoluteUri);
            // What the scene remembers of the parts of the file goes with it.
            scene.SourceParts.Move(originalUri, newUri);
        }
    }

    /// <summary>
    /// Copies font files to the project's resources/fonts directory.
    /// </summary>
    public virtual async Task<RelocationResult> RelocateFontsAsync(
        FontManager fonts,
        IEnumerable<FontFamily> fontFamilies,
        string projectDirectory,
        CancellationToken cancellationToken = default)
    {
        string fontsDir = Path.Combine(projectDirectory, "resources", "fonts");
        Directory.CreateDirectory(fontsDir);

        HashSet<string> copiedFiles = [];
        int count = 0;
        List<string> failedResources = [];

        foreach (FontFamily fontFamily in fontFamilies)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                IEnumerable<string> fontFiles = _fontFileFinder != null
                    ? _fontFileFinder(fontFamily.Name)
                    : FindFontFiles(fonts, fontFamily.Name, fontsDir);
                bool foundAnyFile = false;
                foreach (string sourceFilePath in fontFiles)
                {
                    foundAnyFile = true;
                    if (!copiedFiles.Add(sourceFilePath))
                        continue;

                    // The project copy already includes bundled fonts. Preserve them when
                    // sharing an imported project again, without making another copy each time.
                    if (File.Exists(sourceFilePath) && FilePathComparison.IsSameOrDescendant(fontsDir, sourceFilePath))
                    {
                        count++;
                        continue;
                    }

                    string fileName = Path.GetFileName(sourceFilePath);
                    string destFilePath = GetUniqueFilePath(fontsDir, fileName);

                    await CopyFileAsync(sourceFilePath, destFilePath, cancellationToken);

                    count++;
                    _logger.LogDebug("Relocated font: {OriginalPath} -> {NewPath}", sourceFilePath, destFilePath);
                }

                if (!foundAnyFile)
                {
                    _logger.LogWarning("No font files found for family: {FontFamily}", fontFamily.Name);
                    failedResources.Add(fontFamily.Name);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to relocate font: {FontFamily}", fontFamily.Name);
                failedResources.Add(fontFamily.Name);
            }
        }

        return new RelocationResult(count, failedResources);
    }

    // The folders FontManager registered fonts from, so export finds a font where the editor does.
    internal static IReadOnlyList<string> FontSearchDirectories(FontManager fonts, string projectFontsDirectory)
        => [projectFontsDirectory, .. fonts.FontDirectories];

    /// <summary>
    /// Searches for font files matching the specified font family name.
    /// </summary>
    /// <remarks>
    /// This method reads font files, so most tests bypass it via
    /// <see cref="_fontFileFinder"/>.
    /// </remarks>
    [ExcludeFromCodeCoverage]
    private static IEnumerable<string> FindFontFiles(FontManager fonts, string fontFamilyName, string projectFontsDirectory)
    {
        // A font found in none of these folders is reported as not bundled.
        IReadOnlyList<string> fontDirs = FontSearchDirectories(fonts, projectFontsDirectory);
        List<string> foundFiles = [];

        foreach (string fontDir in fontDirs)
        {
            if (!Directory.Exists(fontDir))
                continue;

            // An unreadable subtree under a scanned root would otherwise throw and discard
            // the matches already collected from the other font directories.
            foreach (string file in FontManager.EnumerateFontCandidates(fontDir))
            {
                AddIfFontOfFamily(file, fontFamilyName, foundFiles);
            }
            // Re-sharing a bundle must keep its font version, not add identically
            // named host fonts that could win the next import's family registration.
            if (fontDir == projectFontsDirectory && foundFiles.Count > 0)
                return foundFiles;
        }

        return foundFiles;
    }

    [ExcludeFromCodeCoverage]
    private static void AddIfFontOfFamily(string file, string fontFamilyName, List<string> foundFiles)
    {
        try
        {
            // A collection bundles as a whole, whichever of its faces names the family.
            if (FontManager.ReadFamilyNames(file).Contains(fontFamilyName, StringComparer.OrdinalIgnoreCase))
            {
                foundFiles.Add(file);
            }
        }
        catch
        {
            // Skip if the font file fails to load
        }
    }

    internal static string GetUniqueFilePath(string directory, string fileName)
    {
        string destFilePath = Path.Combine(directory, fileName);
        if (!Path.Exists(destFilePath))
            return destFilePath;

        string fileNameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        int counter = 1;

        while (Path.Exists(destFilePath))
        {
            destFilePath = Path.Combine(directory, $"{fileNameWithoutExt}_{counter}{ext}");
            counter++;
        }

        return destFilePath;
    }

    internal static FileStream OpenCopySource(string sourcePath) => new(sourcePath, FileMode.Open, FileAccess.Read,
        FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal static async Task CopyFileAsync(string sourcePath, string destPath, CancellationToken cancellationToken)
    {
        await using FileStream sourceStream = OpenCopySource(sourcePath);
        await using FileStream destStream = new(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await sourceStream.CopyToAsync(destStream, cancellationToken);
    }
}
