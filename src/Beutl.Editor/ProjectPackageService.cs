using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Audio;
using Beutl.IO;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor;

/// <summary>
/// Result of a project export operation.
/// </summary>
/// <param name="Success">Whether the ZIP was written. Cancellation does not set this to <c>false</c> — it propagates as <see cref="OperationCanceledException"/>.</param>
/// <param name="FailedResources">Resources that could not be relocated. Non-empty with <see cref="Success"/> means a partial export.</param>
public sealed record ExportResult(bool Success, IReadOnlyList<string> FailedResources);

public sealed class ProjectPackageService
{
    public static ProjectPackageService Current { get; } = new();

    private readonly ILogger _logger = Log.CreateLogger<ProjectPackageService>();
    private readonly ResourceRelocationService _relocationService;

    private ProjectPackageService()
    {
        _relocationService = new ResourceRelocationService();
    }

    internal ProjectPackageService(ResourceRelocationService relocationService)
    {
        _relocationService = relocationService;
    }

    /// <summary>
    /// Exports a project as a ZIP package.
    /// </summary>
    public async Task<ExportResult> ExportAsync(
        Project project,
        Media.FontManager fonts,
        DecoderRegistry decoders,
        string outputPath,
        IProgress<(string Message, double Progress)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(outputPath);

        if (project.Uri == null)
        {
            throw new InvalidOperationException("Project must be saved before exporting.");
        }

        string? tempDir = null;
        RelocationResult fileResult = new(0, []);
        RelocationResult fontResult = new(0, []);

        try
        {
            progress?.Report((Strings.ExportingProject, 0.0));
            // The copy can contain private files even when the final package is shared.
            tempDir = Directory.CreateTempSubdirectory("beutl_export_").FullName;

            string projectDir = Path.GetDirectoryName(project.Uri.LocalPath)!;
            string tempProjectDir = Path.Combine(tempDir, Path.GetFileName(projectDir));
            progress?.Report((Strings.ExportingProject, 0.1));
            string excludedOutputPath = FilePathComparison.ResolveCanonicalPath(outputPath);
            await CopyDirectoryAsync(projectDir, tempProjectDir, excludedOutputPath, cancellationToken);
            await CopyTemplateSidecarsAsync(project, projectDir, tempProjectDir, cancellationToken);

            // Read with the original base URI. Eager file sources (models in
            // particular) must resolve their external references before rebasing the copy.
            string tempProjectFile = Path.Combine(tempProjectDir, Path.GetFileName(project.Uri.LocalPath));
            Uri tempProjectUri = UriHelper.CreateFromPath(tempProjectFile);
            progress?.Report((Strings.ExportingProject, 0.2));
            Project tempProject;
            using (SharedMediaFolders.Use(project.SharedMediaFolders))
                tempProject = CoreSerializer.RestoreFromUri<Project>(project.Uri);
            ResourceRelocationService.RebaseProjectDirectory(tempProject, projectDir, tempProjectDir);

            progress?.Report((Strings.ExportingProject, 0.3));
            VirtualProjectRoot virtualRoot = new();
            virtualRoot.AttachProject(tempProject);

            progress?.Report((Strings.ExportingProject, 0.4));
            ExternalResourceCollector collector = ExternalResourceCollector.Collect(project, projectDir);

            fileResult = await _relocationService.RelocateFileSourcesAsync(
                collector.FileSources,
                tempProject,
                tempProjectDir,
                cancellationToken);
            _logger.LogInformation("Relocated {Count} external files", fileResult.SuccessCount);
            if (fileResult.FailedResources.Count > 0)
            {
                _logger.LogWarning(
                    "Failed to relocate {Count} external files: {Resources}",
                    fileResult.FailedResources.Count,
                    string.Join(", ", fileResult.FailedResources));
            }

            progress?.Report((Strings.ExportingProject, 0.6));
            fontResult = await _relocationService.RelocateFontsAsync(
                fonts,
                collector.FontFamilies,
                tempProjectDir,
                cancellationToken);
            _logger.LogInformation("Relocated {Count} font files", fontResult.SuccessCount);
            if (fontResult.FailedResources.Count > 0)
            {
                _logger.LogWarning(
                    "Failed to relocate {Count} font families: {Resources}",
                    fontResult.FailedResources.Count,
                    string.Join(", ", fontResult.FailedResources));
            }

            progress?.Report((Strings.ExportingProject, 0.8));
            // Rebase and relocation are complete. Persist hashes for the packaged
            // URIs, including internal assets, instead of the original machine's paths.
            var fingerprintService = new MissingMediaService(fonts, decoders);
            foreach (Scene scene in ExternalResourceCollector.EnumerateObjects(tempProject).OfType<Scene>())
            {
                await fingerprintService.UpdateFingerprintsAsync(scene, cancellationToken);
                // A file that is not in the package is one of this machine, which the package does not name.
                scene.SourceParts.KeepOnlyBelow(tempProjectDir);
            }
            foreach (CoreObject obj in ExternalResourceCollector.EnumerateObjects(tempProject))
            {
                if (obj.Uri is { IsFile: true } uri
                    && !FilePathComparison.IsSameOrDescendant(tempProjectDir, uri.LocalPath))
                    throw new IOException($"Cannot save an export sidecar outside staging: {uri}");
            }
            CoreSerializer.StoreToUri(tempProject, tempProjectUri);

            virtualRoot.DetachProject();

            progress?.Report((Strings.ExportingProject, 0.9));
            using (var output = new StagedOutputFile(outputPath))
            {
                await Task.Run(() => ZipFile.CreateFromDirectory(tempProjectDir, output.TemporaryPath), cancellationToken);
                output.Commit(cancellationToken);
            }

            progress?.Report((Strings.ExportingProject, 1.0));
            _logger.LogInformation("Project exported successfully to {OutputPath}", outputPath);

            List<string> failedResources = [.. fileResult.FailedResources, .. fontResult.FailedResources];
            return new ExportResult(true, failedResources);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Export operation was cancelled");
            throw;
        }
        catch (Exception ex)
        {
            return LogExportError(ex, fileResult, fontResult);
        }
        finally
        {
            CleanupTempDirectory(tempDir);
        }
    }

    private ExportResult LogExportError(Exception ex, RelocationResult fileResult, RelocationResult fontResult)
    {
        _logger.LogError(ex, "Failed to export project");
        List<string> failedResources = [.. fileResult.FailedResources, .. fontResult.FailedResources];
        return new ExportResult(false, failedResources);
    }

    [ExcludeFromCodeCoverage]
    private void CleanupTempDirectory(string? tempDir)
    {
        if (tempDir != null && Directory.Exists(tempDir))
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup temp directory: {TempDir}", tempDir);
            }
        }
    }

    /// <summary>
    /// Imports a project from a ZIP package.
    /// </summary>
    /// <returns>The imported project, or <c>null</c> if import failed.</returns>
    /// <exception cref="UnsupportedFileVersionException">
    /// The packaged project, or a file it references, needs a newer version of Beutl. Nothing is imported.
    /// </exception>
    public async Task<Project?> ImportAsync(
        string packagePath,
        string destinationDirectory,
        IProgress<(string Message, double Progress)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packagePath);
        ArgumentNullException.ThrowIfNull(destinationDirectory);

        if (!File.Exists(packagePath))
        {
            throw new FileNotFoundException("Package file not found.", packagePath);
        }

        string? stagingDirectory = null;
        string? publishedDirectory = null;
        try
        {
            progress?.Report((Strings.ImportingProject, 0.0));
            cancellationToken.ThrowIfCancellationRequested();
            destinationDirectory = Path.GetFullPath(destinationDirectory);
            Directory.CreateDirectory(destinationDirectory);
            stagingDirectory = Path.Combine(destinationDirectory, $".beutl-import-{Guid.NewGuid():N}");
            CreatePrivateDirectory(stagingDirectory);

            string projectDir = Path.Combine(stagingDirectory, "project");
            progress?.Report((Strings.ImportingProject, 0.3));
            await ExtractWithoutGitAsync(packagePath, projectDir, cancellationToken);

            progress?.Report((Strings.ImportingProject, 0.6));
            string? projectFile = FindProjectFile(projectDir);

            if (projectFile == null)
            {
                _logger.LogError("No project file found in package");
                return null;
            }

            progress?.Report((Strings.ImportingProject, 0.8));
            _ = CoreSerializer.RestoreFromUri<Project>(UriHelper.CreateFromPath(projectFile));
            publishedDirectory = PublishImportedDirectory(
                projectDir, destinationDirectory, Path.GetFileNameWithoutExtension(packagePath), cancellationToken);

            // Re-read at its final location so relative scene/resource URIs never point at staging.
            Uri projectUri = UriHelper.CreateFromPath(Path.Combine(publishedDirectory, Path.GetFileName(projectFile)));
            Project project = CoreSerializer.RestoreFromUri<Project>(projectUri);
            progress?.Report((Strings.ImportingProject, 1.0));
            _logger.LogInformation("Project imported successfully from {PackagePath} to {ProjectDir}",
                packagePath, publishedDirectory);
            publishedDirectory = null;
            return project;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Import operation was cancelled");
            throw;
        }
        catch (Exception ex) when (ExceptionHelpers.Find<UnsupportedFileVersionException>(ex) is { } unsupported)
        {
            // Reported to the caller, which can name the version the project needs. A file read in
            // parallel arrives wrapped.
            _logger.LogWarning(ex, "The packaged project needs a newer version of Beutl");
            ExceptionDispatchInfo.Capture(unsupported).Throw();
            throw; // Not reached: the line above throws.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to import project");
            return null;
        }
        finally
        {
            // Only remove directories owned by this import, never another import's destination.
            CleanupTempDirectory(publishedDirectory);
            CleanupTempDirectory(stagingDirectory);
        }
    }

    /// <summary>
    /// Makes a new project from the project in a package, as a template: a copy named <paramref name="name"/> in a
    /// folder of that name in <paramref name="location"/>, with its project file renamed to match.
    /// </summary>
    /// <returns>The new project's file.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a single folder name.</exception>
    /// <exception cref="IOException">The folder exists already, or the package holds no project.</exception>
    /// <exception cref="UnsupportedFileVersionException">The packaged project needs a newer version of Beutl.</exception>
    public async Task<string> CreateFromTemplateAsync(
        string packagePath,
        string location,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // A name that is a path would put the project, or its file, somewhere other than location.
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
            throw new ArgumentException("The name must be a single folder name.", nameof(name));

        location = Path.GetFullPath(location);
        string destination = Path.Combine(location, name);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException(MessageStrings.AlreadyExists);

        Directory.CreateDirectory(location);
        string stagingDirectory = Path.Combine(location, $".beutl-template-{Guid.NewGuid():N}");
        try
        {
            CreatePrivateDirectory(stagingDirectory);

            string projectDir = Path.Combine(stagingDirectory, "project");
            await ExtractWithoutGitAsync(packagePath, projectDir, cancellationToken);

            string projectFile = FindProjectFile(projectDir) ?? throw new IOException("The package holds no project file.");
            string renamed = Path.Combine(projectDir, $"{name}.{EditorConstants.ProjectFileExtension}");
            if (!string.Equals(projectFile, renamed, StringComparison.Ordinal))
            {
                File.Move(projectFile, renamed);
                string palettes = ProjectColorPaletteFile.GetPath(projectFile);
                string target = ProjectColorPaletteFile.GetPath(renamed);
                // Other files travel in the package too. Keep one that would otherwise become
                // the new project's palette, even when the template itself has no palette.
                if (File.Exists(target) && !FilePathComparison.AreSameCanonicalPath(palettes, target))
                    File.Move(target, ResourceRelocationService.GetUniqueFilePath(projectDir, Path.GetFileName(target)));
                if (File.Exists(palettes)) File.Move(palettes, target);
                // The files kept for the project under .beutl are named after its file, so they follow it.
                MoveSidecar(projectFile, renamed, EditorConstants.ThumbnailFolder, ".png");
                MoveSidecar(projectFile, renamed, EditorConstants.ViewStateFolder, ".config");
            }

            // Each project made from a template gets an Id of its own, which keys what Beutl keeps for it, such as agent threads.
            if (JsonHelper.JsonRestore(renamed) is JsonObject projectJson)
            {
                projectJson["Id"] = Guid.NewGuid();
                projectJson.JsonSave(renamed);
            }

            // Reading it checks the project, and that this version of Beutl can open it, before it is published.
            _ = CoreSerializer.RestoreFromUri<Project>(UriHelper.CreateFromPath(renamed));
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(projectDir, destination);
            _logger.LogInformation("Created a project from the template {PackagePath} in {Destination}", packagePath, destination);
            return Path.Combine(destination, Path.GetFileName(renamed));
        }
        finally
        {
            CleanupTempDirectory(stagingDirectory);
        }
    }

    // What a tool keeps in a dock layout to be restored as that tool. The rest of its object is the tool's own state,
    // such as a browser's address or the folder a file browser shows, which belongs to this machine.
    private static readonly string[] s_toolLayoutKeys = ["$type", "id", "extension"];

    /// <summary>
    /// The dock layout of a scene's view state, as a template or a package keeps it: the arrangement and the tools in
    /// it, without each tool's own state. Null when the view state holds no layout.
    /// </summary>
    internal static JsonObject? TemplateLayoutOf(JsonObject viewState)
    {
        var layout = new JsonObject();
        foreach (string key in EditorConstants.DockLayoutViewStateKeys)
        {
            if (viewState[key] is { } value)
                layout[key] = value.DeepClone();
        }

        RemoveToolState(layout["DockLayout"]);
        return layout.Count > 0 ? layout : null;
    }

    private static void RemoveToolState(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj when obj["$type"] is JsonValue type && type.TryGetValue(out string? name) && name == "tool":
                foreach (string key in obj.Select(property => property.Key).Except(s_toolLayoutKeys).ToArray())
                    obj.Remove(key);
                break;
            case JsonObject obj:
                foreach (JsonNode? child in obj.Select(property => property.Value).ToArray())
                    RemoveToolState(child);
                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                    RemoveToolState(item);
                break;
        }
    }

    private static void MoveSidecar(string projectFile, string renamed, string folder, string extension)
    {
        string source = EditorConstants.GetProjectSidecarPath(projectFile, folder, extension);
        if (File.Exists(source))
            File.Move(source, EditorConstants.GetProjectSidecarPath(renamed, folder, extension));
    }

    // A package keeps what makes the project a template, its picture and each scene's dock layout. The rest of the .beutl folders stays
    // out, as this machine's view of the project. None of it is needed to open the project, nor are the transcripts, so a file that cannot
    // be read leaves only itself out.
    private async Task CopyTemplateSidecarsAsync(
        Project project, string projectDir, string tempProjectDir, CancellationToken cancellationToken)
    {
        string thumbnail = EditorConstants.GetProjectSidecarPath(project.Uri!.LocalPath, EditorConstants.ThumbnailFolder, ".png");
        try
        {
            if (File.Exists(thumbnail))
            {
                string target = Path.Combine(tempProjectDir, Path.GetRelativePath(projectDir, thumbnail));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await ResourceRelocationService.CopyFileAsync(thumbnail, target, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to keep the project's picture in the package");
        }

        await CopyTranscriptsAsync(project, projectDir, tempProjectDir, cancellationToken);
        foreach (ProjectItem item in project.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Uri is not { IsFile: true } uri || !FilePathComparison.IsSameOrDescendant(projectDir, uri.LocalPath))
                continue;

            string viewState = Path.Combine(
                Path.GetDirectoryName(uri.LocalPath)!,
                EditorConstants.BeutlFolder,
                EditorConstants.ViewStateFolder,
                Path.GetFileNameWithoutExtension(uri.LocalPath) + ".config");
            try
            {
                if (!File.Exists(viewState)
                    || JsonNode.Parse(await File.ReadAllTextAsync(viewState, cancellationToken)) is not JsonObject state)
                {
                    continue;
                }

                if (TemplateLayoutOf(state) is not { } layout)
                    continue;

                string target = Path.Combine(tempProjectDir, Path.GetRelativePath(projectDir, viewState));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                layout.JsonSave(target);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to keep the dock layout of {Scene} in the package", uri.LocalPath);
            }
        }
    }

    // Only those of the sound that the scenes have now. What was said in a recording that was taken out of the project is not for others.
    private async Task CopyTranscriptsAsync(
        Project project, string projectDir, string tempProjectDir, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<(string Key, string File)> transcripts = ProjectTranscriptFiles.Find(projectDir);
            if (transcripts.Count == 0)
                return;
            string[] media =
            [
                .. project.Items.OfType<Scene>().SelectMany(static scene => scene.Children)
                    .SelectMany(static element => element.Objects.OfType<SourceSound>())
                    .Select(static sound => sound.Source.Value).OfType<SoundSource>()
                    .Where(static source => source is { HasUri: true, Uri.IsFile: true })
                    .Select(static source => source.Uri.LocalPath).Distinct(),
            ];
            HashSet<string> used = await Task.Run(() => FindMediaKeys(media, cancellationToken), cancellationToken);
            foreach ((string key, string file) in transcripts.Where(transcript => used.Contains(transcript.Key)))
            {
                string copy = ProjectTranscriptFiles.GetPath(tempProjectDir, key)!;
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                try
                {
                    await ResourceRelocationService.CopyFileAsync(file, copy, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Failed to keep a transcript in the package");
                    File.Delete(copy);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to keep the transcripts in the package");
        }
    }

    private HashSet<string> FindMediaKeys(IEnumerable<string> media, CancellationToken cancellationToken)
    {
        var keys = new MediaKeys();
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in media)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                found.Add(keys.Get(path, default));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "The transcript of a media file that cannot be read is left out of the package");
            }
        }

        return found;
    }

    private static string PublishImportedDirectory(
        string sourceDirectory, string parentDirectory, string directoryName, CancellationToken cancellationToken)
    {
        for (int counter = 0; ; counter++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(parentDirectory, counter == 0 ? directoryName : $"{directoryName}_{counter}");
            try
            {
                // The validated directory is nonempty. A competing publication cannot replace it.
                Directory.Move(sourceDirectory, path);
                return path;
            }
            catch (IOException) when (Directory.Exists(path) || File.Exists(path))
            {
                // Another process may have claimed the name after we started extracting.
            }
        }
    }

    // Keep untrusted contents private until extraction, sanitization and validation finish.
    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task ExtractWithoutGitAsync(string packagePath, string projectDir, CancellationToken cancellationToken)
    {
        await ZipFile.ExtractToDirectoryAsync(packagePath, projectDir, cancellationToken);
        await Task.Run(() => RemoveGitMetadata(projectDir, cancellationToken), cancellationToken);
    }

    private static string? FindProjectFile(string projectDir)
        => Directory.GetFiles(projectDir, $"*.{EditorConstants.ProjectFileExtension}", SearchOption.TopDirectoryOnly)
            .FirstOrDefault();

    private static void RemoveGitMetadata(string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Resolve through the filesystem too, including aliases accepted by its name comparison.
        string gitPath = Path.Combine(directory, ".git");
        if (Directory.Exists(gitPath))
            Directory.Delete(gitPath, recursive: true);
        else if (File.Exists(gitPath))
            File.Delete(gitPath);

        foreach (string path in Directory.GetFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(Path.GetFileName(path), ".git", StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                else
                    File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                RemoveGitMetadata(path, cancellationToken);
            }
        }
    }

    private static async Task CopyDirectoryAsync(
        string sourceDir, string destDir, string excludedOutputPath, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destDir);

        foreach (string file in Directory.GetFiles(sourceDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Linked worktrees and submodules use a .git file rather than a directory.
            if (string.Equals(Path.GetFileName(file), ".git", StringComparison.OrdinalIgnoreCase))
                continue;
            // CopyTranscriptsAsync takes those that are for others. What a crash has left of one has its name, too.
            if (Path.GetFileName(file).Contains(ProjectTranscriptFiles.Suffix, StringComparison.OrdinalIgnoreCase))
                continue;
            // Replacing a package inside the project must not embed its previous contents,
            // including assets the user has since removed. Resolve aliases of the output too.
            if (string.Equals(FilePathComparison.ResolveCanonicalPath(file), excludedOutputPath, StringComparison.Ordinal))
                continue;
            string destFile = Path.Combine(destDir, Path.GetFileName(file));
            await ResourceRelocationService.CopyFileAsync(file, destFile, cancellationToken);
        }

        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string dirName = Path.GetFileName(subDir);

            // Share the current project, not local view state or recoverable repository history.
            if (dirName == EditorConstants.BeutlFolder || string.Equals(dirName, ".git", StringComparison.OrdinalIgnoreCase))
                continue;

            string destSubDir = Path.Combine(destDir, dirName);
            await CopyDirectoryAsync(subDir, destSubDir, excludedOutputPath, cancellationToken);
        }
    }
}
