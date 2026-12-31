using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.Editor;
using Beutl.Editor.Html;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentToolkit.Sessions;

public sealed class FileEditingSession : IEditingSession, IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(FileEditingSession));
    private readonly OperationSequenceGenerator _sequence = new();
    // Attach-driven engine invariants (TimeRange/ZIndex mirroring, animation parent
    // capture) require an IHierarchicalRoot, which headless sessions otherwise lack.
    private readonly BeutlApplication _hierarchyRoot = new();
    private readonly object _dispatchLock = new();
    private readonly HashSet<Scene> _dirtyScenes = new(ReferenceEqualityComparer.Instance);
    // The elements that left a scene since the last save, whose files the next one deletes as the editor's auto-save does.
    private readonly DetachedElementFiles _detachedElements;
    private readonly Dictionary<Scene, (CoreObjectOperationObserver Observer, EditedElements Edits)> _watched = new(ReferenceEqualityComparer.Instance);
    private DateTime _projectLastWriteUtc;
    private HtmlCompositionSync? _htmlCompositions;
    private bool _disposed;

    internal FileEditingSession(Media.FontManager fonts, string sessionId, Project project, Scene scene, DateTime projectLastWriteUtc)
    {
        // A fork of the host's fonts with the project's bundled fonts, so they never reach the host's, which other
        // sessions share.
        Fonts = fonts.Fork();
        Fonts.LoadProjectFonts(project);
        Documents = new DocumentAdapter(Fonts);
        SessionId = sessionId;
        Project = project;
        Scene = scene;
        _detachedElements = new DetachedElementFiles(project);
        _hierarchyRoot.Projects.Add(project);
        _projectLastWriteUtc = projectLastWriteUtc;
        History = new HistoryManager(_sequence);
        // Saving visits every scene, including ones edited without ever making them active.
        foreach (Scene item in project.Items.OfType<Scene>())
        {
            WatchScene(item);
            _watched[item].Edits.Clear();
        }
        project.Items.Attached += WatchScene;
        project.Items.Detached += UnwatchScene;
        StartHtmlCompositions(scene);
    }

    private void WatchScene(ProjectItem item)
    {
        if (item is not Scene scene || _watched.ContainsKey(scene)) return;

        // A newly attached scene may already contain elements that need their first write.
        var edits = new EditedElements(scene);
        var observer = new CoreObjectOperationObserver(null, scene, _sequence);
        observer.Operations.Subscribe(edits.Add);
        _watched.Add(scene, (observer, edits));
        if (ReferenceEquals(scene, Scene)) History.Subscribe(observer);
    }

    private void UnwatchScene(ProjectItem item)
    {
        if (item is not Scene scene || !_watched.Remove(scene, out var watch)) return;
        watch.Observer.Dispose();
        _dirtyScenes.Remove(scene);
    }

    public string SessionId { get; }

    public EditingSessionSource Source => EditingSessionSource.File;

    public Project Project { get; }

    public Scene Scene { get; private set; }

    public CoreObject Root => Scene;

    public HistoryManager History { get; private set; }

    public DocumentAdapter Documents { get; }

    public Media.FontManager Fonts { get; }

    public bool IsDirty { get; internal set; }

    internal bool HasUnsavedProjectChanges { get; private set; }

    public void SetActiveScene(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (ReferenceEquals(Scene, scene))
        {
            return;
        }

        if (!Project.Items.Contains(scene))
        {
            throw new InvalidOperationException("The scene does not belong to this session's project.");
        }

        // A session's undo/redo pipeline is bound to one scene, so switching scenes rebuilds it for
        // the new scene (each scene carries its own edit history).
        History.Dispose();
        Scene = scene;
        History = new HistoryManager(_sequence);
        History.Subscribe(_watched[scene].Observer);
        StartHtmlCompositions(scene);
    }

    // The HTML compositions that the scene holds elements of are kept with their files: what a tool does to their elements is
    // written to the file when the call that did it ends, and what was done to the file is read when an agent asks for it
    // (reload_from_disk), or when the session opens. A composition that an agent adds is read by the call that adds it, which
    // makes the elements of its clips (Reconciler.SplitsCompositions), so nothing waits for a timer or a watcher here.
    private void StartHtmlCompositions(Scene scene)
    {
        _htmlCompositions?.Dispose();
        _htmlCompositions = null;
        var sync = new HtmlCompositionSync(scene, new HtmlCompositionHost(this))
        {
            Watches = false,
            WriteDelay = Timeout.InfiniteTimeSpan,
            ReadDelay = Timeout.InfiniteTimeSpan,
        };
        try
        {
            sync.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogWarning(ex, "The HTML compositions of the scene could not be read.");
        }

        // What the files changed in the elements when the session opened is for the next save to write.
        IReadOnlyList<HtmlCompositionChanges> opened = sync.TakeChanges();
        if (opened.Any(changes => !changes.IsEmpty || changes.LostAdditions.Count > 0))
        {
            MarkDirty();
        }

        // Copies and skipped locked edits are for an agent to be told of when it asks, once.
        sync.Keep(opened.Where(changes => changes.Copies.Count > 0 || changes.Notes.Count > 0)
            .Select(changes => HtmlCompositionChanges.None(changes.Path) with { Copies = changes.Copies, Notes = changes.Notes }));

        _htmlCompositions = sync;
        // An undo of several steps is one call, and each step finds what followed from the one before.
        History.BeforeReplay.Subscribe(_ => sync.FlushBetweenSteps());
    }

    // Writes what has been done to the elements of the compositions to their files.
    private void FlushHtmlCompositions()
    {
        try
        {
            _htmlCompositions?.Flush();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogWarning(ex, "The HTML compositions of the scene could not be written.");
        }
    }

    private sealed class HtmlCompositionHost(FileEditingSession session) : IHtmlCompositionHost
    {
        public bool AutoAdjustDuration => true;

        public void Invoke(Action action) => session.Invoke(action);

        public void InvokeEdit(Action action) => session.Invoke(action);

        public void Edit(Action action, string name) => session.History.ExecuteInTransaction(action, name);

        public void Record(Action apply, Action revert) => session.History.Record(
            new CustomOperation(apply, revert)
            {
                RetainsNoValues = true,
                SequenceNumber = session.History.GetNextSequenceNumber()
            });

        public Uri? GetElementUri(Element element)
            => session.Scene.Uri is { IsFile: true } uri ? ElementFileNaming.GetUri(uri, element.Id.Value) : null;

        // A file session has no decoders of its own, so the length of the media of a clip is not known here. A clip that gives none lasts
        // the default when its element is made, and says so; an element that has a length keeps it, as the length that the plan gives
        // it is a guess (HtmlPlannedElement.LengthIsGuess) that does not take its place.
        public double? GetMediaLength(string path) => null;

        public void Report(HtmlCompositionReport report)
            => s_logger.LogWarning("HTML composition {Path}: {Kind} {Message}", report.Path, report.Kind, report.Message);
    }

    public void Save(bool skipConflictCheck) => Save(skipConflictCheck, saveAs: false);

    // An in-place change outside history belongs to this write only. A failed repair rolls its sources back.
    internal void SaveWithAdditionalElements(IEnumerable<Element> elements)
        => Save(skipConflictCheck: false, saveAs: false, elements.ToHashSet<Element>(ReferenceEqualityComparer.Instance));

    private void Save(bool skipConflictCheck, bool saveAs, IReadOnlySet<Element>? additionalElements = null)
    {
        if (Project.Uri is null)
        {
            throw new InvalidOperationException("Project must have a Uri before it can be saved.");
        }

        // ProjectOperations.Save walks and writes the Project/Scene collections; take the dispatch lock so
        // a concurrent Invoke cannot persist a half-applied edit or throw while the writer enumerates them.
        lock (_dispatchLock)
        {
            if (_disposed)
            {
                throw new SessionUnavailableException();
            }

            string projectPath = Project.Uri.LocalPath;
            if (!skipConflictCheck)
            {
                CheckProjectStamp(projectPath);
            }

            UriState original = CaptureUriState();
            try
            {
                // A rehomed, new or missing sidecar needs a write even without a recorded edit.
                if (!saveAs)
                {
                    var locations = new Dictionary<Element, Uri?>(ReferenceEqualityComparer.Instance);
                    foreach (var (element, uri) in original.Uris.Elements) locations[element] = uri;
                    foreach (Scene scene in Project.Items.OfType<Scene>())
                    {
                        EditedElements edits = _watched[scene].Edits;
                        scene.ShouldSaveElement = element => edits.Contains(element)
                            || additionalElements?.Contains(element) == true
                            || element.SuppressedStorageSource != null
                            || element.Uri != locations.GetValueOrDefault(element)
                            || element.Uri is not { IsFile: true } file || !File.Exists(file.LocalPath);
                    }
                }

                ProjectOperations.Save(Project, _detachedElements);
            }
            catch
            {
                // Save rehomes/nulls/assigns sidecar URIs before the fallible project write; a
                // failed save must leave the open graph exactly as it was.
                RestoreUriState(original);
                throw;
            }
            finally
            {
                foreach (Scene scene in Project.Items.OfType<Scene>()) scene.ShouldSaveElement = null;
            }

            void AcceptEdits()
            {
                foreach (Scene scene in Project.Items.OfType<Scene>()) _watched[scene].Edits.Clear();
            }

            if (StorageWriteTransaction.Current is { } pending) pending.OnCommit(AcceptEdits);
            else AcceptEdits();

            _projectLastWriteUtc = File.GetLastWriteTimeUtc(projectPath);
            IsDirty = false;
            HasUnsavedProjectChanges = false;
            _dirtyScenes.Clear();
        }
    }

    // Called under the dispatch lock by operations that persist through editor services.
    internal void CheckProjectStamp(string projectPath)
    {
        if (ReadProjectStamp(projectPath) != _projectLastWriteUtc)
            throw new ProjectConflictException(projectPath);
    }

    internal void AcceptRestoredProjectStamp(string projectPath, byte[] previousContents)
    {
        // The document transaction restores bytes with a replacement file. Only accept
        // its new timestamp if the project contents match the pre-transaction snapshot.
        try
        {
            DateTime stamp = ReadProjectStamp(projectPath);
            if (stamp != DateTime.MinValue && stamp != _projectLastWriteUtc
                && previousContents.AsSpan().SequenceEqual(File.ReadAllBytes(projectPath))
                && stamp == ReadProjectStamp(projectPath))
            {
                _projectLastWriteUtc = stamp;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not verify the restored project file.");
        }
    }

    internal void AcceptExternalStamp()
    {
        // A not-yet-written target has no prior stamp; leaving the previous file's stamp here would
        // make the next Save see a spurious conflict (MinValue on disk vs the old timestamp).
        _projectLastWriteUtc = Project.Uri is { } uri ? ReadProjectStamp(uri.LocalPath) : DateTime.MinValue;
    }

    private static DateTime ReadProjectStamp(string path)
        => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    private void SetProjectPathCore(string projectPath)
    {
        string fullPath = Path.GetFullPath(projectPath);
        Project.Uri = UriHelper.CreateFromPath(fullPath);
        string projectDirectory = Path.GetDirectoryName(fullPath)!;
        string projectName = Path.GetFileNameWithoutExtension(fullPath);
        // Save As must produce an independent copy. Rehome the scene/element sidecars under a
        // directory unique to the new project (its file name); regenerating from the scene name
        // alone would collide with — and overwrite — the source project's .scene/.belm files when
        // both projects live in the same folder.
        var usedDirs = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison));
        int index = 1;
        foreach (Scene scene in Project.Items.OfType<Scene>())
        {
            // A project loaded from disk can carry a scene name that was never validated (e.g.
            // "../../outside"); fall back to a safe segment so the rehomed sidecar stays under the
            // new project directory.
            string sceneName = ProjectOperations.IsValidSceneName(scene.Name.Value) ? scene.Name.Value : $"Scene{index}";

            string scenePath = ProjectOperations.ReserveUniqueScenePath(
                Path.Combine(projectDirectory, projectName),
                sceneName,
                usedDirs);
            string? previousSceneDirectory = scene.Uri is { IsFile: true } previousSceneUri
                ? Path.GetDirectoryName(previousSceneUri.LocalPath)
                : null;
            scene.Uri = UriHelper.CreateFromPath(scenePath);
            string sceneDirectory = Path.GetDirectoryName(scenePath)!;
            var assignedElementPaths = new HashSet<string>(
                StringComparer.FromComparison(PathBoundary.Comparison));
            foreach (Element element in scene.Children)
            {
                // Keep each sidecar's relative path across Save As: a recovered element's stable
                // fallback identity is derived from its scene-relative path, so a regenerated
                // path would change the element's Id when the copy is reopened.
                if (element.Uri is { IsFile: true } previousUri)
                {
                    element.Uri = UriHelper.CreateFromPath(ProjectOperations.ReserveRehomedElementPath(
                        previousUri, previousSceneDirectory, sceneDirectory, assignedElementPaths, checkDisk: false));
                }
                else
                {
                    element.Uri = null;
                }
            }

            index++;
        }

        AcceptExternalStamp();
    }

    // Save As rehomes the project/scene/element URIs and then writes; run capture → rehome → save —
    // and the restore on failure — as one critical section so a concurrent Invoke cannot mutate the
    // graph between the steps or observe a half-captured/half-restored URI set.
    internal void SaveAs(string projectPath, bool skipConflictCheck)
    {
        lock (_dispatchLock)
        {
            if (_disposed)
            {
                throw new SessionUnavailableException();
            }

            UriState original = CaptureUriState();
            string? sourceProjectPath = Project.Uri is { IsFile: true } sourceUri ? sourceUri.LocalPath : null;
            SetProjectPathCore(projectPath);
            try
            {
                Save(skipConflictCheck, saveAs: true);
            }
            catch
            {
                // A failed Save As would leave the session pointed at the new location with sidecar
                // URIs rewritten; restore the originals so a later plain save still targets the source.
                RestoreUriState(original);
                throw;
            }

            // The palettes live beside the project file rather than in it, so the copy takes them from there. The
            // project is saved either way.
            if (sourceProjectPath != null)
            {
                try
                {
                    ProjectColorPaletteFile.CopyForSaveAs(sourceProjectPath, Project.Uri!.LocalPath);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    s_logger.LogWarning(e, "The project's color palettes were not copied to {Path}.", Project.Uri!.LocalPath);
                }

                CopyFontsForSaveAs(sourceProjectPath, overwrite: skipConflictCheck);
                CopyTranscriptsForSaveAs(Path.GetDirectoryName(sourceProjectPath)!, overwrite: skipConflictCheck);
            }

            // The session follows the fonts folder of the copy from here on.
            Fonts.LoadProjectFonts(Project);
        }
    }

    // The fonts live beside the project file as well. Links are not followed: one in a project from someone else can
    // lead to any file, which the copy would then hold. The folder can also be that of another project, whose fonts stay
    // unless overwriting was confirmed.
    private void CopyFontsForSaveAs(string sourceProjectPath, bool overwrite)
    {
        try
        {
            var from = new ProjectAssetPaths(new Project { Uri = UriHelper.CreateFromPath(sourceProjectPath) });
            var to = new ProjectAssetPaths(Project);
            string source = Media.FontManager.GetProjectFontsDirectory(from.Root);
            string target = Media.FontManager.GetProjectFontsDirectory(to.Root);
            if (source == target || !from.IsWritable(source))
                return;

            foreach (string file in ProjectAssetPaths.EnumerateFiles(source, CancellationToken.None))
            {
                string copy = Path.Combine(target, Path.GetRelativePath(source, file));
                to.RequireWritable(copy);
                if (!overwrite && File.Exists(copy))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy, overwrite);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(e, "The project's fonts were not copied to {Path}.", Project.Uri!.LocalPath);
        }
    }

    private void CopyTranscriptsForSaveAs(string source, bool overwrite)
    {
        string target = Path.GetDirectoryName(Project.Uri!.LocalPath)!;
        try
        {
            if (FilePathComparison.IsSameOrDescendant(source, target) && FilePathComparison.IsSameOrDescendant(target, source))
                return;

            var paths = new ProjectAssetPaths(Project);
            foreach ((string key, string file) in ProjectTranscriptFiles.Find(source))
            {
                // A copy goes through a link that has the name already.
                if (ProjectTranscriptFiles.GetPath(paths.Root, key) is not { } copy || !paths.IsWritable(copy) || (!overwrite && File.Exists(copy)))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy, overwrite);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(e, "The project's transcripts were not copied to {Path}.", target);
        }
    }

    private UriState CaptureUriState()
    {
        var suppressions = Project.Items.OfType<Scene>()
            .SelectMany(static scene => scene.Children)
            .Where(static element => element.SuppressedStorageSource is not null)
            .Select(static element => (
                Element: element,
                Source: element.SuppressedStorageSource!,
                element.SuppressedStorageSource!.WasReinstated))
            .ToArray();
        return new UriState(
            ProjectOperations.CaptureUriState(Project),
            suppressions,
            _projectLastWriteUtc);
    }

    private void RestoreUriState(UriState state)
    {
        ProjectOperations.RestoreUriState(Project, state.Uris);
        foreach ((Element element, SuppressedStorageSource source, bool wasReinstated) in state.Suppressions)
        {
            if (ReferenceEquals(element.SuppressedStorageSource, source))
            {
                source.WasReinstated = wasReinstated;
            }
        }

        _projectLastWriteUtc = state.Stamp;
    }

    private sealed record UriState(
        ProjectUriState Uris,
        IReadOnlyList<(Element Element, SuppressedStorageSource Source, bool WasReinstated)> Suppressions,
        DateTime Stamp);

    public void MarkDirty()
    {
        IsDirty = true;
        _dirtyScenes.Add(Scene);
    }

    internal void MarkProjectDirty()
    {
        HasUnsavedProjectChanges = true;
        IsDirty = true;
    }

    internal bool HasUnsavedChanges(Scene scene)
        => _dirtyScenes.Contains(scene) || (ReferenceEquals(Scene, scene) && History.HasPendingOperations);

    public void Invoke(Action action)
    {
        // The reconciler treats each Invoke as its atomic read/merge/write critical section; the live
        // session gets that from the single UI thread, so file sessions need a per-session lock to
        // keep concurrent tool calls from interleaving and dropping the earlier edit.
        lock (_dispatchLock)
        {
            // A request can obtain this session from RequireSession() and then be swapped out (Dispose)
            // before it enters here; reject the dispatch cleanly instead of running against a disposed
            // HistoryManager and surfacing an internal error.
            if (_disposed)
            {
                throw new SessionUnavailableException();
            }

            // A file session is its own actor; keep the external client that asked for the edit so a
            // later read can tell its own work apart from the user's.
            HistoryOrigin? ambient = HistoryOriginScope.Current;
            HistoryOrigin origin = ambient switch
            {
                { Kind: HistoryOriginKind.ExternalMcp } external =>
                    HistoryOrigin.ForFileSession(SessionId, external.ClientId, external.ClientName),
                { Kind: HistoryOriginKind.FileSession } session when session.SessionId == SessionId => session,
                _ => HistoryOrigin.ForFileSession(SessionId)
            };

            using (HistoryOriginScope.Enter(origin))
            {
                action();
            }

            FlushHtmlCompositions();
        }
    }

    public void Dispose()
    {
        // Quiesce any in-flight Invoke so a concurrent session swap cannot dispose HistoryManager mid-edit.
        lock (_dispatchLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _htmlCompositions?.Dispose();
            Project.Items.Attached -= WatchScene;
            Project.Items.Detached -= UnwatchScene;
            History.Dispose();
            foreach (var (observer, _) in _watched.Values) observer.Dispose();
            _watched.Clear();
            _detachedElements.Dispose();
            _hierarchyRoot.Projects.Remove(Project);
        }
    }
}
