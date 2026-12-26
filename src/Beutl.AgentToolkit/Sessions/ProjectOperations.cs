using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Editor;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentToolkit.Sessions;

public sealed record ProjectCreateOptions(
    string ProjectPath,
    int Width,
    int Height,
    Rational FrameRate,
    TimeSpan Duration,
    int SampleRate = 48000,
    string? Name = null
);

public sealed record SceneCreateOptions(
    int Width,
    int Height,
    TimeSpan Start,
    TimeSpan Duration,
    string? Name = null,
    Rational? FrameRate = null,
    int? SampleRate = null,
    SpeakerLayout? ChannelLayout = null
);

public sealed record ProjectUriState(
    Uri? ProjectUri,
    IReadOnlyList<(Scene Scene, Uri? Uri)> Scenes,
    IReadOnlyList<(Element Element, Uri? Uri)> Elements
);

public static class ProjectOperations
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(ProjectOperations));

    public static Project CreateProject(ProjectCreateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string projectPath = Path.GetFullPath(options.ProjectPath);
        string projectName = options.Name ?? Path.GetFileNameWithoutExtension(projectPath);
        string projectDirectory = Path.GetDirectoryName(projectPath)
            ?? throw new InvalidOperationException("Project path must have a directory.");
        string scenePath = ReserveUniqueScenePath(
            projectDirectory,
            projectName,
            new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison))
        );

        var scene = new Scene(options.Width, options.Height, projectName)
        {
            Uri = CreateFileUri(scenePath),
            Duration = { Value = MediaTime.FromTimeSpan(options.Duration) },
            FrameRate = { Value = options.FrameRate },
            SampleRate = { Value = options.SampleRate },
        };

        var project = new Project { Uri = CreateFileUri(projectPath), Items = { scene } };

        return project;
    }

    public static Scene AddScene(Project project, SceneCreateOptions options)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);

        if (project.Uri is null)
        {
            throw new InvalidOperationException("Project must have a Uri before scenes can be added.");
        }

        string projectDirectory = GetProjectDirectory(project.Uri);
        string sceneName = options.Name ?? $"Scene{project.Items.Count + 1}";
        ValidateSceneName(sceneName);

        var scene = new Scene(options.Width, options.Height, sceneName)
        {
            Uri = DeriveUniqueSceneUri(project, projectDirectory, sceneName, exclude: null),
            Start = { Value = MediaTime.FromTimeSpan(options.Start) },
            Duration = { Value = MediaTime.FromTimeSpan(options.Duration) },
        };
        if (options.FrameRate is { } frameRate)
            scene.FrameRate.Value = frameRate;
        if (options.SampleRate is { } sampleRate)
            scene.SampleRate.Value = sampleRate;
        if (options.ChannelLayout is { } channelLayout)
            scene.ChannelLayout.Value = channelLayout;

        project.Items.Add(scene);
        return scene;
    }

    internal static Scene FindScene(Project project, Guid id)
    {
        Scene[] matches = project.Items.OfType<Scene>().Where(scene => scene.Id.Value == id).Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ReconcileException(
                new ToolError(ErrorCode.StaleHandle, "The scene is not in the project.", id.ToString())
            ),
            _ => throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    "More than one scene in the project has this ID.",
                    id.ToString()
                )
            ),
        };
    }

    // Save mutates the open graph BEFORE the fallible project write (rehoming out-of-project
    // sidecars, nulling duplicates, assigning missing URIs); a failed save must be able to put the
    // original locations back so the project is left exactly as it was.
    public static ProjectUriState CaptureUriState(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var scenes = new List<(Scene Scene, Uri? Uri)>();
        var elements = new List<(Element Element, Uri? Uri)>();
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            scenes.Add((scene, scene.Uri));
            foreach (Element element in scene.Children)
            {
                elements.Add((element, element.Uri));
            }
        }

        return new ProjectUriState(project.Uri, scenes, elements);
    }

    public static void RestoreUriState(Project project, ProjectUriState state)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(state);

        project.Uri = state.ProjectUri;
        foreach ((Scene scene, Uri? uri) in state.Scenes)
        {
            scene.Uri = uri;
        }

        foreach ((Element element, Uri? uri) in state.Elements)
        {
            element.Uri = uri;
        }
    }

    public static void Save(Project project) => Save(project, detachedElements: null);

    // detachedElements are the elements that left the project's scenes since the last save: the files of those are
    // deleted before the scenes are written.
    internal static void Save(Project project, DetachedElementFiles? detachedElements)
    {
        ArgumentNullException.ThrowIfNull(project);

        if (project.Uri is null)
        {
            throw new InvalidOperationException("Project must have a Uri before it can be saved.");
        }

        string projectDirectory = GetProjectDirectory(project.Uri);

        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            RehomeSidecarsOutsideProject(project, projectDirectory, scene);
        }

        // Two scenes or two elements loaded from a hand-edited project can carry the same in-project
        // sidecar Uri; StoreToUri writes each referenced sidecar to its Uri, so the later object would
        // overwrite the earlier one and a reopen would lose it. Keep the first occurrence and null the
        // rest so the Ensure* helpers below regenerate them on distinct paths.
        NullDuplicateSidecarUris(project);

        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            EnsureSceneUri(project, scene);
            EnsureElementUris(scene);
        }

        if (detachedElements is not { HasPending: true })
        {
            CoreSerializer.StoreToUri(project, project.Uri);
            return;
        }

        // A save that deleted files and then failed would leave the last saved project without them, so the deletions and
        // the writes are one transaction, the caller's if it runs one: a failure puts the deleted files back with the
        // files the save replaced. The elements are settled only once it commits, and stay pending for the next save.
        using StorageWriteTransaction? owned = StorageWriteTransaction.Current is null
            ? StorageWriteTransaction.Begin()
            : null;
        StorageWriteTransaction transaction = StorageWriteTransaction.Current!;
        List<Element> settled = DeleteFilesOfDetachedElements(project, projectDirectory, detachedElements);
        CoreSerializer.StoreToUri(project, project.Uri);
        transaction.OnCommit(() => detachedElements.Settle(settled));
        owned?.Commit();
    }

    // The editor's auto-save deletes the file of an element that left its scene, and the scene then drops the exclusion that
    // the removal left (AutoSaveService). A file session saves the whole project, so the elements it saw leave are settled
    // here before the scenes are written, which prune the exclusions of element files that are gone as they save. Only the
    // files of those elements go: never one that no element of the project named, and none outside the folder of the scene
    // the element left, which a save of the project does not own. A file that is gone already, such as one an agent moved
    // itself, needs nothing. Returns the elements that need no later attempt.
    private static List<Element> DeleteFilesOfDetachedElements(
        Project project,
        string projectDirectory,
        DetachedElementFiles detachedElements
    )
    {
        var settled = new List<Element>();
        (Element Element, Scene Scene)[] pending = detachedElements.Pending();
        if (pending.Length == 0)
        {
            return settled;
        }

        // The files the project names. An element that came back, such as by undo, keeps its file, and so does another
        // element on the same file. The scene and project files are written next.
        var inUse = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison))
        {
            ResolveSidecarPath(project.Uri!),
        };
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            if (scene.Uri is { IsFile: true } sceneUri)
            {
                inUse.Add(ResolveSidecarPath(sceneUri));
            }

            foreach (Element element in scene.Children)
            {
                if (element.Uri is { IsFile: true } elementUri)
                {
                    inUse.Add(ResolveSidecarPath(elementUri));
                }
            }
        }

        string canonicalProjectDirectory = ResolveDirectoryPath(projectDirectory);
        foreach (
            IGrouping<Scene, Element> left in pending.GroupBy(static item => item.Scene, static item => item.Element)
        )
        {
            // The project does not save a scene that left it, so what its elements left behind is not this save's to
            // clean up. They stay pending in case the scene is added again.
            if (!project.Items.Contains(left.Key))
            {
                continue;
            }

            string? canonicalSceneDirectory = left.Key.Uri is { IsFile: true } sceneUri
                ? ResolveDirectoryPath(GetSceneDirectory(sceneUri))
                : null;
            foreach (Element element in left)
            {
                string? path = canonicalSceneDirectory is null
                    ? null
                    : FindFileToDelete(element, canonicalSceneDirectory, canonicalProjectDirectory, inUse);
                if (path is null)
                {
                    settled.Add(element);
                    continue;
                }

                try
                {
                    if (File.Exists(path))
                    {
                        StorageWriteTransaction.Delete(path);
                    }

                    settled.Add(element);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The save goes on. The scene keeps the exclusion of a file that is still there, and the next save
                    // tries again.
                    s_logger.LogWarning(
                        ex,
                        "The file of an element that left its scene could not be deleted: {Path}",
                        path
                    );
                }
            }
        }

        return settled;
    }

    // The file a save deletes for an element that left a scene, or null when the element has none that is the project's to
    // delete.
    private static string? FindFileToDelete(
        Element element,
        string canonicalSceneDirectory,
        string canonicalProjectDirectory,
        IReadOnlySet<string> inUse
    )
    {
        // Back in a scene, or in another one.
        if (element.HierarchicalParent is not null)
        {
            return null;
        }

        // A recovered element keeps the file its retained bytes are restored to, as in the editor.
        if (element.SuppressedStorageSource is not null || element.Uri is not { IsFile: true } uri)
        {
            return null;
        }

        string canonicalPath = ResolveSidecarPath(uri);
        return
            !inUse.Contains(canonicalPath)
            && FilePathComparison.IsSameOrDescendantCanonicalPath(canonicalSceneDirectory, canonicalPath)
            && FilePathComparison.IsSameOrDescendantCanonicalPath(canonicalProjectDirectory, canonicalPath)
            ? uri.LocalPath
            : null;
    }

    private static void NullDuplicateSidecarUris(Project project)
    {
        var used = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison));
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            if (scene.Uri is not null && !used.Add(ResolveSidecarPath(scene.Uri)))
            {
                scene.Uri = null;
            }

            foreach (Element element in scene.Children)
            {
                if (element.Uri is not null && !used.Add(ResolveSidecarPath(element.Uri)))
                {
                    element.Uri = null;
                }
            }
        }
    }

    private static string ResolveSidecarPath(Uri uri)
    {
        return FilePathComparison.ResolveCanonicalPath(Path.GetFullPath(uri.LocalPath));
    }

    private static string ResolveDirectoryPath(string directory)
    {
        return Path.TrimEndingDirectorySeparator(FilePathComparison.ResolveCanonicalPath(Path.GetFullPath(directory)));
    }

    private static void RehomeSidecarsOutsideProject(Project project, string projectDirectory, Scene scene)
    {
        string? previousSceneDirectory = scene.Uri is { IsFile: true } previousSceneUri
            ? Path.GetDirectoryName(previousSceneUri.LocalPath)
            : null;
        if (scene.Uri is not null && !IsInsideDirectory(projectDirectory, scene.Uri.LocalPath))
        {
            scene.Uri = null;
            EnsureSceneUri(project, scene);
        }

        if (scene.Uri is null)
        {
            return;
        }

        string sceneDirectory = GetSceneDirectory(scene.Uri);
        var usedPaths = scene
            .Children.Where(element =>
                element.Uri is not null && IsInsideDirectory(projectDirectory, element.Uri.LocalPath)
            )
            .Select(element => ResolveSidecarPath(element.Uri!))
            .ToHashSet(StringComparer.FromComparison(PathBoundary.Comparison));
        foreach (Element element in scene.Children)
        {
            if (element.Uri is not null && !IsInsideDirectory(projectDirectory, element.Uri.LocalPath))
            {
                element.Uri = CreateFileUri(
                    ReserveRehomedElementPath(
                        element.Uri,
                        previousSceneDirectory,
                        sceneDirectory,
                        usedPaths,
                        checkDisk: true
                    )
                );
            }
        }
    }

    // Keeps the sidecar's scene-relative layout while it stays inside the scene directory, then
    // suffixes the name until it is free among the scene's other sidecars and, with checkDisk, on disk.
    internal static string ReserveRehomedElementPath(
        Uri elementUri,
        string? previousSceneDirectory,
        string sceneDirectory,
        HashSet<string> usedPaths,
        bool checkDisk
    )
    {
        string relativePath = previousSceneDirectory is not null
            ? Path.GetRelativePath(previousSceneDirectory, elementUri.LocalPath)
            : Path.GetFileName(elementUri.LocalPath);
        string candidate = Path.GetFullPath(Path.Combine(sceneDirectory, relativePath));
        if (!IsInsideDirectory(sceneDirectory, candidate))
        {
            candidate = Path.Combine(sceneDirectory, Path.GetFileName(elementUri.LocalPath));
        }

        string uniqueCandidate = candidate;
        string name = Path.GetFileNameWithoutExtension(candidate);
        string extension = Path.GetExtension(candidate);
        for (
            int suffix = 2;
            (checkDisk && FileSystemEntryExists(uniqueCandidate))
                || !usedPaths.Add(ResolveSidecarPath(UriHelper.CreateFromPath(uniqueCandidate)));
            suffix++
        )
        {
            uniqueCandidate = Path.Combine(Path.GetDirectoryName(candidate)!, $"{name}-{suffix}{extension}");
        }

        return uniqueCandidate;
    }

    private static string GetProjectDirectory(Uri projectUri)
    {
        return Path.GetDirectoryName(projectUri.LocalPath)
            ?? throw new InvalidOperationException("Project Uri must have a directory.");
    }

    private static string GetSceneDirectory(Uri sceneUri)
    {
        return Path.GetDirectoryName(sceneUri.LocalPath)
            ?? throw new InvalidOperationException("Scene Uri must have a directory.");
    }

    private static bool IsInsideDirectory(string directory, string candidate)
    {
        // Resolve both sides through symlinks: a purely textual check would accept an in-project
        // sidecar Uri that names a symlink whose target is outside, letting StoreToUri write through
        // the link and preserve the boundary escape.
        return FilePathComparison.IsSameOrDescendant(Path.GetFullPath(directory), Path.GetFullPath(candidate));
    }

    // apply_edit must have no filesystem side effects (a dry-run/rejected edit must leave the disk
    // untouched, and apply must not require a writable path), so this only rehomes out-of-project
    // scene/element sidecar URIs to in-project *values* — keeping the eventual Save in the project
    // tree even for a hand-edited escaping scene Uri — and leaves directory creation to Save.
    internal static void NormalizeSidecarUrisWithinProject(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        if (scene.FindHierarchicalParent<Project>() is { Uri: { } projectUri } project)
        {
            string projectDirectory = GetProjectDirectory(projectUri);
            RehomeSidecarsOutsideProject(project, projectDirectory, scene);
            EnsureSceneUri(project, scene);
        }

        // A live/unsaved scene may still have no Uri (no parent project Uri to derive one from), so
        // there is nowhere to home sidecars yet; skip rather than throw. Save assigns element URIs
        // once the scene has one.
        if (scene.Uri is not null)
        {
            AssignMissingElementUris(scene, createDirectory: false);
        }
    }

    internal static void EnsureElementUris(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        AssignMissingElementUris(scene, createDirectory: true);
    }

    private static void AssignMissingElementUris(Scene scene, bool createDirectory)
    {
        if (scene.Uri is null)
        {
            throw new InvalidOperationException("Scene must have a Uri before its elements can be saved.");
        }

        string sceneDirectory = GetSceneDirectory(scene.Uri);
        if (createDirectory)
        {
            Directory.CreateDirectory(sceneDirectory);
        }

        foreach (Element element in scene.Children)
        {
            if (element.Uri is null)
            {
                element.Uri = CreateFileUri(GenerateUniquePath(sceneDirectory, EditorConstants.ElementFileExtension));
            }
        }
    }

    private static void EnsureSceneUri(Project project, Scene scene)
    {
        if (scene.Uri is not null)
        {
            return;
        }

        string projectDirectory = GetProjectDirectory(project.Uri!);
        string sceneName = string.IsNullOrWhiteSpace(scene.Name.Value)
            ? $"Scene{project.Items.IndexOf(scene) + 1}"
            : scene.Name.Value;
        ValidateSceneName(sceneName);
        scene.Uri = DeriveUniqueSceneUri(project, projectDirectory, sceneName, exclude: scene);
    }

    // Two scenes with the same name would otherwise resolve to the same <name>/<name>.scene sidecar
    // and overwrite each other on save; disambiguate the directory when it is already taken.
    private static Uri DeriveUniqueSceneUri(Project project, string projectDirectory, string sceneName, Scene? exclude)
    {
        var used = project
            .Items.OfType<Scene>()
            .Where(item => !ReferenceEquals(item, exclude) && item.Uri is not null)
            .Select(item => Path.GetDirectoryName(item.Uri!.LocalPath))
            .Where(dir => dir is not null)
            .Select(dir => Path.GetFullPath(dir!))
            .ToHashSet(StringComparer.FromComparison(PathBoundary.Comparison));

        return CreateFileUri(ReserveUniqueScenePath(projectDirectory, sceneName, used));
    }

    internal static string ReserveUniqueScenePath(
        string sidecarRootDirectory,
        string sceneName,
        ISet<string> usedDirectories
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sidecarRootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneName);
        ArgumentNullException.ThrowIfNull(usedDirectories);

        string candidateDir = Path.GetFullPath(Path.Combine(sidecarRootDirectory, sceneName));
        string? scenePath = null;
        for (
            int suffix = 2;
            !TryReserveSceneDirectory(candidateDir, sceneName, usedDirectories, out scenePath);
            suffix++
        )
        {
            candidateDir = Path.GetFullPath(Path.Combine(sidecarRootDirectory, $"{sceneName}-{suffix}"));
        }

        return scenePath!;
    }

    private static bool TryReserveSceneDirectory(
        string candidateDir,
        string sceneName,
        ISet<string> usedDirectories,
        out string? scenePath
    )
    {
        scenePath = Path.Combine(candidateDir, $"{sceneName}.{EditorConstants.SceneFileExtension}");
        if (
            usedDirectories.Contains(candidateDir)
            || FileSystemEntryExists(candidateDir)
            || FileSystemEntryExists(scenePath)
        )
        {
            scenePath = null;
            return false;
        }

        usedDirectories.Add(candidateDir);
        return true;
    }

    private static bool FileSystemEntryExists(string path)
    {
        return Path.Exists(path) || new FileInfo(path).LinkTarget is not null;
    }

    // The name becomes a directory/file segment under the project, so it must be a single path
    // component or the derived Uri could escape the project directory.
    internal static bool IsValidSceneName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && name is not ("." or "..")
        && !Path.IsPathRooted(name)
        && !name.Contains(Path.DirectorySeparatorChar)
        && !name.Contains(Path.AltDirectorySeparatorChar)
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static void ValidateSceneName(string name)
    {
        if (!IsValidSceneName(name))
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Invalid scene name '{name}'. Scene names must be a single path segment without separators or traversal.",
                    name
                )
            );
        }
    }

    private static string GenerateUniquePath(string directory, string extension)
    {
        string path;
        do
        {
            path = Path.Combine(directory, $"{Guid.NewGuid():N}.{extension}");
        } while (File.Exists(path));

        return path;
    }

    private static Uri CreateFileUri(string path)
    {
        return UriHelper.CreateFromPath(Path.GetFullPath(path));
    }
}
