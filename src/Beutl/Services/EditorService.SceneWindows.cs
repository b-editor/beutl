using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Threading;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Window = Avalonia.Controls.Window;

namespace Beutl.Services;

// Where a scene in a window of its own is: on the screen, hidden while the main window shows another project, waiting while a
// version-control operation or a rename replaces its tab, or gone with its scene or its project.
internal enum SceneInItsOwnWindowState
{
    Shown,
    Hidden,
    Waiting,
    Gone,
}

// A scene that a window of its own shows beside the main window that has its project (#5306). It belongs to the scene's file in
// its project's file, and not to a tab or an editor, which a version-control operation or a rename replaces: the window then
// waits for the new ones. The project's file is part of it, as two projects of one window can have the same scene.
internal sealed class SceneInItsOwnWindow
{
    private readonly ReactivePropertySlim<EditorTabItem?> _tab;
    private readonly ReactivePropertySlim<SceneInItsOwnWindowState> _state = new(SceneInItsOwnWindowState.Shown);

    internal SceneInItsOwnWindow(string projectFile, string sceneFile, EditorTabItem tab, SavedSceneWindow? saved = null)
    {
        ProjectFile = projectFile;
        SceneFile = sceneFile;
        Saved = saved;
        _tab = new ReactivePropertySlim<EditorTabItem?>(tab);
    }

    public string ProjectFile { get; private set; }

    public string SceneFile { get; private set; }

    // Where the window was when its project closed, for one that opens again with the project. Null for one that the user
    // opens, which goes beside the main window.
    public SavedSceneWindow? Saved { get; }

    // The tab of the scene, open or put aside with its project. Null while the window waits for a new one, and once it is gone.
    public IReadOnlyReactiveProperty<EditorTabItem?> Tab => _tab;

    public IReadOnlyReactiveProperty<SceneInItsOwnWindowState> State => _state;

    // The window that shows it, which the view sets once it has made it.
    public Window? Window { get; set; }

    // Asks the window to close and to give the scene back, so that it lets go of the editor before the main window takes it.
    // EditorService gives the scene back itself when no window is listening.
    internal event Action? GiveBackRequested;

    // The tab while it is on the screen.
    internal EditorTabItem? ShownTab => _state.Value == SceneInItsOwnWindowState.Shown ? _tab.Value : null;

    internal bool CanBeGivenBackByItsWindow => GiveBackRequested is not null;

    internal void RequestGiveBack() => GiveBackRequested?.Invoke();

    internal void Set(EditorTabItem? tab, SceneInItsOwnWindowState state)
    {
        _tab.Value = tab;
        _state.Value = state;
    }

    // After a rename on disk, which can move the scene's file and the project's.
    internal void Move(Func<string, string?> map)
    {
        ProjectFile = map(ProjectFile) ?? ProjectFile;
        SceneFile = map(SceneFile) ?? SceneFile;
    }
}

public sealed partial class EditorService
{
    private readonly List<SceneInItsOwnWindow> _detachedScenes = [];
    // The tabs that windows of their own show, for what follows whether an editor is on the screen.
    private readonly ReactivePropertySlim<ImmutableArray<EditorTabItem>> _detachedOnScreen = new([]);
    private readonly Subject<Unit> _detachedScenesChanged = new();
    // The scenes the main window has shown, the last one last, so that it can show the one before again.
    private readonly List<EditorTabItem> _selectionHistory = [];
    private bool _settledRefreshPosted;

    // Opens the window of a scene that has just left the main window, and returns it, or null when none opened; the shell sets
    // it. Without it, as for services without windows, no scene leaves the main window.
    internal Func<SceneInItsOwnWindow, Window?>? OpenSceneWindow { get; set; }

    // Brings the window of a scene to the front, for when the user asks for the scene somewhere; the shell sets it.
    internal Action<SceneInItsOwnWindow>? ShowSceneWindow { get; set; }

    // Whether a project transition of the window is under way, which can take a tab away and bring it back; the shell sets it.
    internal Func<bool>? IsTransitionUnderWay { get; set; }

    internal IReadOnlyList<SceneInItsOwnWindow> DetachedScenes => _detachedScenes;

    // Raised on the UI thread when a scene has left the main window or come back, or when the tab of one has changed, and when
    // the tabs of the window have changed, which can make another scene able to leave.
    internal IObservable<Unit> DetachedScenesChanged => _detachedScenesChanged;

    private readonly Dictionary<EditorTabItem, IDisposable> _tabContextSubscriptions = [];

    private void InitializeSceneWindows()
    {
        _tabItems.CollectionChanged += OnTabItemsChangedForSceneWindows;
        _tabItems.CollectionChanged += OnTabContextsChanged;
        foreach (EditorTabItem tab in _tabItems)
            TrackTabContext(tab);
        SelectedTabItem.Subscribe(RememberSelection);
    }

    private void OnTabContextsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (IDisposable subscription in _tabContextSubscriptions.Values)
                subscription.Dispose();

            _tabContextSubscriptions.Clear();
            foreach (EditorTabItem tab in _tabItems)
                TrackTabContext(tab);
        }
        else
        {
            if (e.OldItems is not null)
            {
                foreach (EditorTabItem tab in e.OldItems)
                {
                    if (_tabContextSubscriptions.Remove(tab, out IDisposable? subscription))
                        subscription.Dispose();
                }
            }

            if (e.NewItems is not null)
            {
                foreach (EditorTabItem tab in e.NewItems)
                    TrackTabContext(tab);
            }
        }

        NotifyOpenEditorsChanged();
    }

    private void TrackTabContext(EditorTabItem tab)
    {
        if (_tabContextSubscriptions.ContainsKey(tab))
            return;

        _tabContextSubscriptions.Add(tab, tab.Context.Skip(1).Subscribe(_ => NotifyOpenEditorsChanged()));
    }

    // The scene in a window of its own whose tab this is, open or put aside.
    internal SceneInItsOwnWindow? FindDetached(EditorTabItem tab)
        => _detachedScenes.Find(scene => ReferenceEquals(scene.Tab.Value, tab));

    internal SceneInItsOwnWindow? FindDetached(IEditorContext editor)
        => _detachedScenes.Find(scene => ReferenceEquals(scene.Tab.Value?.Context.Value, editor));

    internal bool IsDetached(EditorTabItem tab) => FindDetached(tab) is not null;

    // The window that shows editor: its own while it is on the screen, and the main window otherwise.
    internal Window? WindowOf(IEditorContext editor)
        => FindDetached(editor) is { State.Value: SceneInItsOwnWindowState.Shown, Window: { } window } ? window : Window;

    // The scenes that the main window shows itself. It always keeps one of them.
    private IEnumerable<EditorTabItem> OwnSceneTabs
        => _tabItems.Where(tab => tab.Context.Value is EditViewModel && !IsDetached(tab));

    // Whether tab can go to a window of its own: a scene of the open project, which the main window has and is not the last
    // one it has.
    internal bool CanDetach(EditorTabItem? tab)
        => OpenSceneWindow is not null
           && tab is { Context.Value: EditViewModel { IsDisposingOrDisposed: false, Scene: { } scene } }
           && _tabItems.Contains(tab)
           && !IsDetached(tab)
           && ActiveWorkspace.Value.ProjectFile is not null
           && scene.FindHierarchicalParent<Project>() is { } project
           && project.Items.Contains(scene)
           && OwnSceneTabs.Any(other => !ReferenceEquals(other, tab));

    // Shows tab in a window of its own, and the main window the scene it showed before. Null when it cannot go.
    internal SceneInItsOwnWindow? Detach(EditorTabItem tab) => Detach(tab, saved: null);

    // The same for a window that opens again with its project, where saved says it was.
    private SceneInItsOwnWindow? Detach(EditorTabItem tab, SavedSceneWindow? saved)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!CanDetach(tab)
            || ActiveWorkspace.Value.ProjectFile is not { } projectFile
            || tab.FilePath.Value is not { } sceneFile)
        {
            return null;
        }

        var scene = new SceneInItsOwnWindow(projectFile, sceneFile, tab, saved);
        // On the screen before the main window lets it go, so that what follows whether the editor is shown never sees it
        // leave the screen. The presentation window closes on the first moment it is not.
        _detachedScenes.Add(scene);
        RefreshOnScreen();
        bool wasSelected = ReferenceEquals(SelectedTabItem.Value, tab);
        if (wasSelected)
            SelectedTabItem.Value = FindPreviousSelection();

        Window? window = null;
        try
        {
            window = OpenSceneWindow!(scene);
        }
        finally
        {
            if (window is null)
            {
                // The main window shows it again, as if nothing had happened.
                if (wasSelected)
                    SelectedTabItem.Value = tab;
                _detachedScenes.Remove(scene);
                scene.Set(null, SceneInItsOwnWindowState.Gone);
                RefreshOnScreen();
            }
        }

        _detachedScenesChanged.OnNext(Unit.Default);
        return window is null ? null : scene;
    }

    // Gives the scene back to the main window, which shows it when select is set and its tab is open. The window has let go of
    // the editor by then, and closes.
    internal void GiveBack(SceneInItsOwnWindow scene, bool select)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!_detachedScenes.Contains(scene))
            return;

        // Selected while it is still on the screen elsewhere, so that it never leaves the screen on the way.
        if (select && scene.ShownTab is { } tab && _tabItems.Contains(tab))
            SelectedTabItem.Value = tab;

        _detachedScenes.Remove(scene);
        scene.Set(null, SceneInItsOwnWindowState.Gone);
        RefreshOnScreen();
        _detachedScenesChanged.OnNext(Unit.Default);
    }

    // The user asks to see obj, in whichever window: a scene in a window of its own brings that window to the front, and
    // anything else shows in the main window.
    internal void ShowTabItem(CoreObject obj)
    {
        ActivateTabItem(obj);
        if (TryGetTabItem(obj, out EditorTabItem? tab))
            ShowDetached(tab);
    }

    // Brings the window of tab to the front, if it has one on the screen. False otherwise.
    internal bool ShowDetached(EditorTabItem tab)
    {
        if (FindDetached(tab) is not { State.Value: SceneInItsOwnWindowState.Shown } scene)
            return false;

        ShowSceneWindow?.Invoke(scene);
        return true;
    }

    // After a rename on disk, which moves the files of the scenes and their projects, and closes and opens the project again.
    internal void MoveDetachedScenes(Func<string, string?> map)
    {
        foreach (SceneInItsOwnWindow scene in _detachedScenes)
            scene.Move(map);
    }

    // Whether this window opens scenes in windows of their own, and so can say which of them have one. A window without a shell,
    // as in a test, or one that has closed, has nothing to say, and leaves what its projects have saved as it is.
    internal bool HasSceneWindows => OpenSceneWindow is not null;

    // The scenes of the project at projectFile that have windows of their own: on the screen, hidden with the project, or
    // waiting for their new tab.
    internal IEnumerable<SceneInItsOwnWindow> DetachedScenesOf(string projectFile)
        => _detachedScenes.Where(scene => FilePathComparison.AreSameCanonicalPath(scene.ProjectFile, projectFile));

    // Opens again the windows that scenes of project, the active one, had when it last closed (#5306). The main window shows
    // selected, the scene it opened on, which never leaves it. Without one, the main window keeps the first scene of the
    // project when every scene would leave it. A scene that the project no longer has, whose window is already there, as within
    // a version-control operation, or whose window cannot open, is left out, and only the log says so.
    internal void RestoreSceneWindows(Project project, ProjectItem? selected, IReadOnlyList<SavedSceneWindow> saved)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (saved.Count == 0
            || OpenSceneWindow is null
            || ActiveWorkspace.Value.ProjectFile is not { } projectFile
            || project.Uri is not { IsFile: true } projectUri
            || !ActiveWorkspace.Value.IsAt(projectUri.LocalPath))
        {
            return;
        }

        var restoring = new List<(EditorTabItem Tab, SavedSceneWindow Saved)>();
        foreach (SavedSceneWindow window in saved)
        {
            if (project.Items.FirstOrDefault(candidate => candidate.Uri is { IsFile: true } uri
                    && FilePathComparison.AreSameCanonicalPath(uri.LocalPath, window.SceneFile)) is not { } item
                || !TryGetTabItem(item, out EditorTabItem? tab)
                || restoring.Exists(other => ReferenceEquals(other.Tab, tab))
                || DetachedScenesOf(projectFile).Any(scene => FilePathComparison.AreSameCanonicalPath(scene.SceneFile, window.SceneFile)))
            {
                _logger.LogInformation("Did not open the window of a scene again, as it is not in its project or has one. File: {File}", window.SceneFile);
                continue;
            }

            restoring.Add((tab, window));
        }

        bool IsRestoring(EditorTabItem tab) => restoring.Exists(other => ReferenceEquals(other.Tab, tab));
        // The scenes that the main window has, in the order of the project.
        IEnumerable<EditorTabItem> own = project.Items
            .Select(item => TryGetTabItem(item, out EditorTabItem? tab) ? tab : null)
            .OfType<EditorTabItem>()
            .Where(tab => !IsDetached(tab));
        EditorTabItem? kept = selected is not null && TryGetTabItem(selected, out EditorTabItem? selectedTab) ? selectedTab : null;
        if (kept is null && own.All(IsRestoring))
            kept = own.FirstOrDefault();

        if (kept is not null)
        {
            restoring.RemoveAll(other => ReferenceEquals(other.Tab, kept));
            SelectedTabItem.Value = kept;
        }
        else if (SelectedTabItem.Value is { } shown && IsRestoring(shown))
        {
            // It would leave the main window, which then shows the first scene it keeps.
            SelectedTabItem.Value = own.FirstOrDefault(tab => !IsRestoring(tab));
        }

        foreach ((EditorTabItem tab, SavedSceneWindow window) in restoring)
        {
            try
            {
                if (Detach(tab, window) is null)
                    _logger.LogInformation("Did not open the window of a scene again. File: {File}", window.SceneFile);
            }
            catch (Exception ex)
            {
                // The scene stays in the main window, and the others still get their windows.
                _logger.LogWarning(ex, "Failed to open the window of a scene again. File: {File}", window.SceneFile);
            }
        }
    }

    private void RememberSelection(EditorTabItem? tab)
    {
        if (tab is null)
            return;

        _selectionHistory.Remove(tab);
        _selectionHistory.Add(tab);
    }

    // The scene the main window showed last before the one that leaves it, or another one it has.
    private EditorTabItem? FindPreviousSelection()
    {
        bool IsOwn(EditorTabItem tab) => _tabItems.Contains(tab) && !IsDetached(tab) && tab.Context.Value is not null;

        for (int i = _selectionHistory.Count - 1; i >= 0; i--)
        {
            if (IsOwn(_selectionHistory[i]))
                return _selectionHistory[i];
        }

        return OwnSceneTabs.FirstOrDefault() ?? _tabItems.FirstOrDefault(IsOwn);
    }

    private void OnTabItemsChangedForSceneWindows(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _selectionHistory.RemoveAll(tab => !_tabItems.Contains(tab));
        if (_detachedScenes.Count > 0)
            RefreshDetachedScenes(settled: false);
        else
            _detachedScenesChanged.OnNext(Unit.Default);
    }

    // Finds the tab of each scene in a window of its own again. While anything that can bring a tab back may be under way, a
    // scene without one waits: a transition, or the steps of one put aside on this turn of the dispatcher. Once it has settled,
    // a scene without a tab is gone, as when it was removed from its project, and the main window gets back a scene when it has
    // none of its own left.
    internal void RefreshDetachedScenes(bool settled)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RefreshDetachedScenes(settled));
            return;
        }

        bool inTransition = IsTransitionUnderWay?.Invoke() == true;
        foreach (SceneInItsOwnWindow scene in _detachedScenes.ToArray())
        {
            if (FindOpenTab(scene) is { } open)
            {
                scene.Set(open, SceneInItsOwnWindowState.Shown);
            }
            else if (FindTabPutAside(scene) is { } aside)
            {
                scene.Set(aside, SceneInItsOwnWindowState.Hidden);
            }
            else if (!settled || inTransition)
            {
                scene.Set(null, SceneInItsOwnWindowState.Waiting);
            }
            else
            {
                _detachedScenes.Remove(scene);
                scene.Set(null, SceneInItsOwnWindowState.Gone);
            }
        }

        if (settled && !inTransition)
            KeepOneSceneInMainWindow();

        RefreshOnScreen();
        _detachedScenesChanged.OnNext(Unit.Default);
        // Once the tabs have settled it looks again, or at the end of a transition: a scene can be gone by then, and the main
        // window can have lost the last scene of its own, as when it is removed from the project.
        if (!settled && !inTransition)
            PostSettledRefresh();
    }

    private void PostSettledRefresh()
    {
        if (_settledRefreshPosted)
            return;

        _settledRefreshPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _settledRefreshPosted = false;
            RefreshDetachedScenes(settled: true);
        }, DispatcherPriority.Background);
    }

    // The main window shows a scene of its own whenever it has one, and gets one back when the scenes it had are gone.
    private void KeepOneSceneInMainWindow()
    {
        if (!OwnSceneTabs.Any())
        {
            if (_detachedScenes.FindLast(scene => scene.ShownTab is not null) is { } last)
            {
                if (last.CanBeGivenBackByItsWindow)
                    last.RequestGiveBack();
                else
                    GiveBack(last, select: true);
            }

            return;
        }

        if (SelectedTabItem.Value is not { } selected || !_tabItems.Contains(selected) || IsDetached(selected))
            SelectedTabItem.Value = FindPreviousSelection();
    }

    // The open tab of the scene, which is the active project's.
    private EditorTabItem? FindOpenTab(SceneInItsOwnWindow scene)
    {
        if (!ActiveWorkspace.Value.IsAt(scene.ProjectFile))
            return null;

        return _tabItems.FirstOrDefault(tab => IsOfFile(tab, scene.SceneFile));
    }

    // The tab of the scene put aside with its project, while the main window shows another one.
    private EditorTabItem? FindTabPutAside(SceneInItsOwnWindow scene)
    {
        foreach (EditorWorkspace workspace in Workspaces)
        {
            if (workspace.InactiveTabs is { } tabs && workspace.IsAt(scene.ProjectFile)
                && tabs.Items.FirstOrDefault(tab => IsOfFile(tab, scene.SceneFile)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // The name first, which is cheap and tells most scenes apart before the comparison that reads the disk.
    private static bool IsOfFile(EditorTabItem tab, string file)
        => tab.Context.Value is not null
           && tab.FilePath.Value is { } path
           && string.Equals(Path.GetFileName(path), Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)
           && FilePathComparison.AreSameCanonicalPath(path, file);

    private void RefreshOnScreen()
    {
        ImmutableArray<EditorTabItem> shown = [.. _detachedScenes.Select(static scene => scene.ShownTab).OfType<EditorTabItem>()];
        if (!shown.SequenceEqual(_detachedOnScreen.Value))
            _detachedOnScreen.Value = shown;
    }
}
