using System.Collections.ObjectModel;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

// The sidebar's list of projects. It lists the recent projects whether or not each one is loaded, so unloading a
// project changes nothing in it, and it selects the one the editor shows. Selecting an entry asks ProjectService to
// show that project, which activates its loaded session or reads its file again.
public sealed class ProjectListViewModel : IDisposable
{
    // Each entry keeps a small picture in memory for as long as it is listed.
    private const int ThumbnailDecodeWidth = 128;

    private readonly ILogger _logger = Log.CreateLogger<ProjectListViewModel>();
    private readonly ProjectService _projectService;
    private readonly ViewConfig _viewConfig;
    private readonly MenuBarViewModel _menuBar;
    private readonly ObservableCollection<RecentProjectItem> _items = [];
    private readonly CompositeDisposable _subscriptions = [];
    private readonly HashSet<string> _removing = new(StringComparer.Ordinal);
    private bool _reconcileQueued;
    private bool _syncingSelection;
    // The newest selection made in the list, and whether its request is still under way. While it is, the list keeps
    // showing what was clicked instead of what is active, so a second click does not flicker back.
    private long _latestRequest;
    private bool _latestRequestPending;
    private bool _disposed;

    internal ProjectListViewModel(ProjectService projectService, ViewConfig viewConfig, MenuBarViewModel menuBar)
    {
        _projectService = projectService;
        _viewConfig = viewConfig;
        _menuBar = menuBar;
        Items = new ReadOnlyObservableCollection<RecentProjectItem>(_items);

        IsExpanded = viewConfig.IsProjectListExpanded.GetObservable()
            .ToReactiveProperty()
            .AddTo(_subscriptions);
        IsExpanded.Skip(1)
            .Subscribe(value => viewConfig.IsProjectListExpanded.Value = value)
            .AddTo(_subscriptions);

        // The start screen stands for "no project": it shows while none is loaded, and while none is active after
        // the active one was closed. A switch also leaves none active for a moment, between deactivating one session
        // and activating the next, and the start screen must not flash up then. Only a switch deactivates a session,
        // and it says so before the session stops being active; whatever the switch commits last ends the wait.
        var awaitingActivation = new ReactivePropertySlim<bool>().AddTo(_subscriptions);
        projectService.ClosingPreparing += OnClosingPreparing;
        projectService.TransitionCommitted += OnTransitionCommitted;
        _subscriptions.Add(Disposable.Create(() =>
        {
            projectService.ClosingPreparing -= OnClosingPreparing;
            projectService.TransitionCommitted -= OnTransitionCommitted;
        }));
        ShowsStartScreen = projectService.Sessions.ActiveSession
            .CombineLatest(awaitingActivation, (active, awaiting) => active is null && !awaiting)
            .ToReadOnlyReactivePropertySlim(projectService.Sessions.ActiveSession.Value is null)
            .AddTo(_subscriptions);

        Task OnClosingPreparing(ProjectService.ProjectCloseContext context, CancellationToken _)
        {
            if (context.Kind == ProjectService.ProjectCloseKind.Deactivate)
                awaitingActivation.Value = true;
            return Task.CompletedTask;
        }

        void OnTransitionCommitted(ProjectService.ProjectTransitionCommit commit)
            => awaitingActivation.Value = commit.Change == ProjectService.ProjectSessionChange.Deactivated;

        SelectedItem = new ReactivePropertySlim<RecentProjectItem?>().AddTo(_subscriptions);
        SelectedItem.Skip(1)
            .Subscribe(OnSelectedItemChanged)
            .AddTo(_subscriptions);
        projectService.Sessions.ActiveSession
            .Subscribe(_ =>
            {
                if (!_latestRequestPending)
                    SyncSelection();
            })
            .AddTo(_subscriptions);

        viewConfig.RecentProjects.CollectionChanged += OnRecentProjectsChanged;
        _subscriptions.Add(Disposable.Create(() => viewConfig.RecentProjects.CollectionChanged -= OnRecentProjectsChanged));
        Reconcile();
    }

    // The recent projects, listed in the order they first appeared; selecting one does not move it.
    public ReadOnlyObservableCollection<RecentProjectItem> Items { get; }

    // The entry of the project the editor shows, or the one just selected while it is being shown.
    public ReactivePropertySlim<RecentProjectItem?> SelectedItem { get; }

    // Whether the pane is open. Closed, it takes no room at all; the state is kept across runs.
    public ReactiveProperty<bool> IsExpanded { get; }

    public ReadOnlyReactivePropertySlim<bool> ShowsStartScreen { get; }

    internal Task CreateNewProjectAsync() => _menuBar.CreateNewProject.ExecuteAsync();

    internal Task OpenProjectAsync() => _menuBar.OpenProject.ExecuteAsync();

    // Removes the entry from the recent projects, and unloads its project when it is loaded. A close that is vetoed
    // or fails keeps both. Returns whether the entry was removed.
    internal async Task<bool> RemoveAsync(RecentProjectItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        string file = item.FullName;
        if (_disposed || !_removing.Add(file))
            return false;

        try
        {
            // Looked up now, not when the entry was drawn: the project may have been loaded or unloaded since.
            if (_projectService.Sessions.Find(file) is { } session)
            {
                await _projectService.TryCloseProjectAsync(session.Project, ProjectService.ProjectCloseIntent.SaveChanges);
                // Still loaded means the close was vetoed or failed, or the project was opened again meanwhile.
                if (_projectService.Sessions.Find(file) is not null)
                    return false;
            }

            _viewConfig.RecentProjects.Remove(file);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove a project from the project list. File: {File}", file);
            _projectService.Notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
            return false;
        }
        finally
        {
            _removing.Remove(file);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _subscriptions.Dispose();
        foreach (RecentProjectItem item in _items)
        {
            item.Dispose();
        }

        _items.Clear();
    }

    private void OnSelectedItemChanged(RecentProjectItem? item)
    {
        if (_syncingSelection || _disposed)
            return;

        if (item is null)
        {
            // The list cannot show "nothing" on its own while a project is active.
            SyncSelection();
            return;
        }

        _ = ShowAsync(item.FullName);
    }

    // Shows the project at file. The service serializes the request with every other project change and lets the
    // newest request win, so clicking several entries quickly activates only the last one.
    private async Task ShowAsync(string file)
    {
        long request = ++_latestRequest;
        _latestRequestPending = true;
        try
        {
            await _projectService.EnsureSessionAsync(file);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show a project selected in the project list. File: {File}", file);
            _projectService.Notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
        }
        finally
        {
            if (request == _latestRequest)
            {
                _latestRequestPending = false;
                // What is active now, which is not the selected project when opening it failed or was overtaken.
                SyncSelection();
            }
        }
    }

    private void SyncSelection()
    {
        if (_disposed)
            return;

        ProjectSession? active = _projectService.Sessions.ActiveSession.Value;
        RecentProjectItem? item = active is null ? null : _items.FirstOrDefault(i => active.IsAt(i.FullName));
        if (ReferenceEquals(SelectedItem.Value, item))
            return;

        _syncingSelection = true;
        try
        {
            SelectedItem.Value = item;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    // Saving a recent project removes and inserts it again, so the changes of one update are taken together.
    private void OnRecentProjectsChanged(object? sender, EventArgs e)
    {
        if (_reconcileQueued)
            return;

        _reconcileQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _reconcileQueued = false;
            Reconcile();
        });
    }

    private void Reconcile()
    {
        if (_disposed)
            return;

        string[] files = [.. _viewConfig.RecentProjects.Distinct(StringComparer.Ordinal).Take(Views.EditorHostFallback.MaxShownProjects)];
        var wanted = new HashSet<string>(files, StringComparer.Ordinal);
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            RecentProjectItem item = _items[i];
            if (!wanted.Contains(item.FullName))
            {
                _items.RemoveAt(i);
                item.Dispose();
            }
        }

        // An entry keeps its place, so it does not move under the pointer when its project becomes active. New
        // entries are the most recent ones and go on top.
        var listed = new HashSet<string>(_items.Select(item => item.FullName), StringComparer.Ordinal);
        int position = 0;
        foreach (string file in files)
        {
            if (listed.Contains(file))
                continue;

            var item = new RecentProjectItem(file, ThumbnailDecodeWidth);
            _items.Insert(position++, item);
            _ = item.LoadAsync();
        }

        if (!_latestRequestPending)
            SyncSelection();
    }
}
