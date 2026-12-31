using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Services;
using Beutl.Services.ProjectSync;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

// The sidebar's list of projects: what the start screen lists, the recent projects and then the hosted repositories not
// cloned yet. A project keeps its place when it is opened again, so the rows stay put while the user switches between
// them, and only one that is new to the list comes in, at the top. It lists a project whether or not it is loaded,
// dimming one that is not, and selects the one the editor shows. Selecting a project asks ProjectService to show it, which
// activates its loaded session or reads its file again; selecting a hosted repository asks to open it, as the start
// screen does.
public sealed class ProjectListViewModel : IDisposable
{
    // Each entry keeps a small picture in memory for as long as it is listed.
    private const int ThumbnailDecodeWidth = 128;

    private readonly ILogger _logger = Log.CreateLogger<ProjectListViewModel>();
    private readonly ProjectService _projectService;
    private readonly ViewConfig _viewConfig;
    private readonly MenuBarViewModel _menuBar;
    private readonly ObservableCollection<RecentProjectItem> _items = [];
    private readonly RecentProjectsFeed _feed;
    private readonly MainViewModel? _owner;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly HashSet<string> _removing = new(StringComparer.Ordinal);
    // The loaded projects' files, as spelled and as resolved, so that marking the entries reads nothing from disk.
    private readonly HashSet<string> _loadedFiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedCanonicalFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<RecentProjectItem, IDisposable> _watchedItems = [];
    private bool _reconcileQueued;
    private bool _otherRowsQueued;
    private bool _syncingSelection;
    // The newest selection made in the list, and whether its request is still under way. While it is, the list keeps
    // showing what was clicked instead of what is active, so a second click does not flicker back.
    private long _latestRequest;
    private bool _latestRequestPending;
    // The project the newest selection in the list asks for, while it is under way; it becomes active from the list.
    private string? _requestedFile;
    // The session whose pane state is current, and whether the state is being put back for it.
    private ProjectSession? _paneSession;
    private bool _restoringPane;
    private bool _disposed;
    // Set while the list of a window writes the setting. Used on the UI thread.
    private static bool s_keepsLastUsed;

    // owner is the window's view model, whose account lists the hosted repositories; null lists none.
    internal ProjectListViewModel(
        ProjectService projectService, ViewConfig viewConfig, MenuBarViewModel menuBar, MainViewModel? owner = null)
    {
        _projectService = projectService;
        _viewConfig = viewConfig;
        _menuBar = menuBar;
        Items = new ReadOnlyObservableCollection<RecentProjectItem>(_items);
        _feed = new RecentProjectsFeed(_items, ThumbnailDecodeWidth, keepsPlaces: true);
        _owner = owner;
        OpenHostedRepositoryAsync = (window, repositoryId) => owner is null
            ? Task.CompletedTask
            : owner.RepositoryClone.OpenAsync(window, new RepositoryOpenRequest(repositoryId, null));

        // The pane of another window is no change for this one. One that no window made, as settings sync brings it, is.
        IsExpanded = viewConfig.IsProjectListExpanded.GetObservable()
            .Where(static _ => !s_keepsLastUsed)
            .ToReactiveProperty()
            .AddTo(_subscriptions);
        // The setting follows the pane, so it is the state last used in any window. A change while a project is active is
        // that project's own, too.
        IsExpanded.Skip(1)
            .Subscribe(value =>
            {
                KeepLastUsed(viewConfig, value);
                if (!_restoringPane && _paneSession?.FilePath is { } file)
                    ProjectViewState.SaveProjectListExpanded(file, value);
            })
            .AddTo(_subscriptions);

        // Before the start screen hears of the project, so the pane comes in as the project had it rather than as
        // the project before it had it.
        projectService.Sessions.ActiveSession
            .Subscribe(RestorePane)
            .AddTo(_subscriptions);

        // The start screen stands for "no project": it shows while none is loaded, and while none is active after
        // the active one was closed. A switch also leaves none active for a moment, between deactivating one session
        // and activating the next, and the start screen must not flash up then. Only a switch deactivates a session,
        // and it says so before the session stops being active; whatever the switch commits last ends the wait.
        var awaitingActivation = new ReactivePropertySlim<bool>().AddTo(_subscriptions);
        projectService.ClosingPreparing += OnClosingPreparing;
        projectService.TransitionCommitted += OnTransitionCommitted;
        projectService.TransitionEnded += OnTransitionEnded;
        _subscriptions.Add(Disposable.Create(() =>
        {
            projectService.ClosingPreparing -= OnClosingPreparing;
            projectService.TransitionCommitted -= OnTransitionCommitted;
            projectService.TransitionEnded -= OnTransitionEnded;
        }));
        ShowsStartScreen = projectService.Sessions.ActiveSession
            .CombineLatest(
                awaitingActivation, owner?.OtherProject ?? Observable.Return<OtherProjectViewModel?>(null),
                (active, awaiting, other) => active is null && !awaiting && other is null)
            .ToReadOnlyReactivePropertySlim(projectService.Sessions.ActiveSession.Value is null)
            .AddTo(_subscriptions);

        // In a narrow window the pane steps aside and opens only as an overlay, which is not kept: it closes when the
        // window widens or narrows again and when the start screen comes.
        IsNarrow = new ReactivePropertySlim<bool>().AddTo(_subscriptions);
        IsOverlayOpen = new ReactivePropertySlim<bool>().AddTo(_subscriptions);
        IsNarrow.Subscribe(_ => IsOverlayOpen.Value = false).AddTo(_subscriptions);
        ShowsStartScreen.Where(startScreen => startScreen)
            .Subscribe(_ => IsOverlayOpen.Value = false)
            .AddTo(_subscriptions);

        WindowWidth = new ReactivePropertySlim<double>(double.PositiveInfinity).AddTo(_subscriptions);
        PaneWidth = viewConfig.ProjectListWidth.GetObservable()
            .CombineLatest(WindowWidth, (width, _) => CoercePaneWidth(width))
            .ToReadOnlyReactivePropertySlim(CoercePaneWidth(viewConfig.ProjectListWidth.Value))
            .AddTo(_subscriptions);

        // The start screen lists the projects itself, so the pane steps aside while it shows, whatever was chosen.
        ShowsPane = IsExpanded
            .CombineLatest(ShowsStartScreen, IsNarrow, IsOverlayOpen,
                (expanded, startScreen, narrow, overlay) => !startScreen && (narrow ? overlay : expanded))
            .ToReadOnlyReactivePropertySlim(IsExpanded.Value && !ShowsStartScreen.Value)
            .AddTo(_subscriptions);

        Task OnClosingPreparing(ProjectService.ProjectCloseContext context, CancellationToken _)
        {
            if (context.Kind == ProjectService.ProjectCloseKind.Deactivate)
                awaitingActivation.Value = true;
            // The active project leaving records the state it leaves the pane in, also when it was never toggled.
            if (ReferenceEquals(context.Session, _paneSession) && context.Session.FilePath is { } file)
                ProjectViewState.SaveProjectListExpanded(file, IsExpanded.Value);
            return Task.CompletedTask;
        }

        // A switch that fails after deactivating can end with nothing active and no commit to say so.
        void OnTransitionEnded()
        {
            if (Dispatcher.UIThread.CheckAccess())
                awaitingActivation.Value = false;
            else
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed)
                        awaitingActivation.Value = false;
                });
        }

        void OnTransitionCommitted(ProjectService.ProjectTransitionCommit commit)
        {
            awaitingActivation.Value = commit.Change == ProjectService.ProjectSessionChange.Deactivated;
        }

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
        owner?.OtherProject
            .Subscribe(_ =>
            {
                ShowOtherLoaded();
                if (!_latestRequestPending)
                    SyncSelection();
            })
            .AddTo(_subscriptions);
        ((INotifyCollectionChanged)Rows).CollectionChanged += OnRowsChanged;
        _subscriptions.Add(Disposable.Create(() => ((INotifyCollectionChanged)Rows).CollectionChanged -= OnRowsChanged));

        viewConfig.RecentProjects.CollectionChanged += OnRecentProjectsChanged;
        _subscriptions.Add(Disposable.Create(() => viewConfig.RecentProjects.CollectionChanged -= OnRecentProjectsChanged));
        // An entry shows whether its project is loaded, by path: loading, closing and unloading an idle project
        // change it.
        ((INotifyCollectionChanged)projectService.Sessions.Sessions).CollectionChanged += OnLoadedProjectsChanged;
        _items.CollectionChanged += OnItemsChanged;
        _subscriptions.Add(Disposable.Create(() =>
        {
            ((INotifyCollectionChanged)projectService.Sessions.Sessions).CollectionChanged -= OnLoadedProjectsChanged;
            _items.CollectionChanged -= OnItemsChanged;
        }));
        _feed.Bind(viewConfig, owner);
        SyncSelection();
        UpdateLoaded();
    }

    public ReadOnlyObservableCollection<RecentProjectItem> Items { get; }

    // The items with those of other computers below, and headings between them.
    internal ReadOnlyObservableCollection<object> Rows => _feed.Rows;

    // What the user does with projects on other computers.
    internal ProjectSyncCommands? Sync => _owner?.ProjectSync;

    // Raised when a hosted repository is selected that is no project here yet, which the view opens as the start screen does.
    internal event Action<RecentProjectItem>? RemoteItemSelected;

    internal RecentProjectsFeed Feed => _feed;

    // Opens a hosted repository that is not cloned yet, as the start screen does. Tests stand in for it.
    internal Func<Avalonia.Controls.Window, Guid, Task> OpenHostedRepositoryAsync { get; set; }

    // The entry of the project the editor shows, or the one just selected while it is being shown.
    public ReactivePropertySlim<RecentProjectItem?> SelectedItem { get; }

    // Whether the pane is open. Closed, it takes no room at all. The active project remembers it in its view state
    // and the setting keeps it as last used, across runs and for the windows that open after this one.
    public ReactiveProperty<bool> IsExpanded { get; }

    private static void KeepLastUsed(ViewConfig viewConfig, bool value)
    {
        s_keepsLastUsed = true;
        try
        {
            viewConfig.IsProjectListExpanded.Value = value;
        }
        finally
        {
            s_keepsLastUsed = false;
        }
    }

    public ReadOnlyReactivePropertySlim<bool> ShowsStartScreen { get; }

    // Whether the pane shows now: as IsExpanded keeps it, except beside the start screen, where it never does, and in
    // a narrow window, where it shows only as an overlay.
    public ReadOnlyReactivePropertySlim<bool> ShowsPane { get; }

    // The list's width before it is ever dragged; its divider adds a pixel.
    internal const double DefaultPaneWidth = 256;

    // The narrowest and the widest a drag makes the list. At the narrowest a project's name still reads beside its
    // picture.
    internal const double MinPaneWidth = 180;
    internal const double MaxPaneWidth = 512;

    // A drag that asks for less than this closes the pane instead of leaving a sliver of it.
    internal const double CollapseWidth = MinPaneWidth / 2;

    // What the pane leaves the editor beside it: narrower, its library, player and properties no longer sit side by
    // side comfortably.
    private const double EditorMinWidth = 768;

    // What an overlay leaves of the editor beside it, to click on to close it.
    private const double OverlayMargin = 48;

    // Narrower than this, a window hides the pane, whatever IsExpanded keeps: beside the pane at its default width
    // the editor would get less than EditorMinWidth. 1024 px is also the narrowest common laptop screen, which then
    // keeps the pane.
    internal const double AutoHideWidth = 1024;

    // Whether the window is narrower than AutoHideWidth; the window's view tells.
    public ReactivePropertySlim<bool> IsNarrow { get; }

    // How wide the window is; the window's view tells. Without a window, nothing limits the pane but its own range.
    public ReactivePropertySlim<double> WindowWidth { get; }

    // How wide the list shows, without its divider: as last dragged, within what the window leaves for it. The
    // setting keeps the dragged width meanwhile, so the list is as wide again once the window is.
    public ReadOnlyReactivePropertySlim<double> PaneWidth { get; }

    // The width nearest to the one asked for that the list can take in this window. Beside the editor it leaves the
    // editor EditorMinWidth; over the editor, as in a narrow window, it takes no room from it.
    internal double CoercePaneWidth(double width)
    {
        if (!double.IsFinite(width))
            return DefaultPaneWidth;

        double window = WindowWidth.Value;
        double room = window - (window < AutoHideWidth ? OverlayMargin : EditorMinWidth);
        return Math.Clamp(width, MinPaneWidth, Math.Clamp(room, MinPaneWidth, MaxPaneWidth));
    }

    // Keeps the width a drag ended at.
    internal void SetPaneWidth(double width) => _viewConfig.ProjectListWidth.Value = CoercePaneWidth(width);

    // Closes the pane as the title-bar toggle would: the overlay in a narrow window, otherwise the pane itself.
    internal void Close()
    {
        if (IsNarrow.Value)
            IsOverlayOpen.Value = false;
        else
            IsExpanded.Value = false;
    }

    // Whether the pane is open over the editor, in a narrow window. It leaves IsExpanded, and so what is remembered
    // for the project and as last used, as it is.
    public ReactivePropertySlim<bool> IsOverlayOpen { get; }

    // What the title-bar toggle does: in a narrow window it opens or closes the overlay, otherwise the pane.
    internal void Toggle()
    {
        if (IsNarrow.Value)
            IsOverlayOpen.Value = !IsOverlayOpen.Value;
        else
            IsExpanded.Value = !IsExpanded.Value;
    }

    internal Task CreateNewProjectAsync() => _menuBar.CreateNewProject.ExecuteAsync();

    internal Task OpenProjectAsync() => _menuBar.OpenProject.ExecuteAsync();

    // Whether the project of the entry is loaded now; a hosted repository not cloned yet never is, and a project of another
    // computer is while this window shows it.
    internal bool IsLoaded(RecentProjectItem item)
        => item.IsRemoteOnly ? IsShownOther(item) : _projectService.Sessions.Find(item.FullName) is not null;

    private bool IsShownOther(RecentProjectItem item)
        => item is { Computer: { } computer, Project: { } project } && _owner?.OtherProject.Value?.IsProject(computer, project.Id) == true;

    // Shows the project of the entry, as selecting it does.
    internal void Open(RecentProjectItem item)
    {
        if (ReferenceEquals(SelectedItem.Value, item))
            OnSelectedItemChanged(item);
        else
            SelectedItem.Value = item;
    }

    // Renames the project of the entry on disk (including its own folder when it has one).
    internal Task RenameAsync(RecentProjectItem item)
    {
        if (_owner is not { } owner || item.IsRemoteOnly)
            return Task.CompletedTask;

        return owner.ProjectDiskRename.RenameAsync(item.FullName);
    }

    // Deletes the project of the entry from disk, for the sidebar and the start screen, after asking. A loaded project
    // is closed first, once the deletion is confirmed, discarding its unsaved edits; a vetoed close deletes nothing.
    internal Task DeleteFromDiskAsync(RecentProjectItem item)
    {
        if (_owner is not { } owner || item.IsRemoteOnly)
            return Task.CompletedTask;

        return IsLoaded(item)
            ? owner.ProjectDiskDeletion.DeleteAsync(item.FullName, () => CloseForDeletionAsync(item))
            : owner.ProjectDiskDeletion.DeleteAsync(item.FullName);
    }

    // The session is looked up again after the confirmation: the project may have been closed meanwhile.
    private async Task<bool> CloseForDeletionAsync(RecentProjectItem item)
        => _projectService.Sessions.Find(item.FullName) is null
           || (await CloseAsync(item, ProjectService.ProjectCloseIntent.DiscardChanges)
               && _projectService.Sessions.Find(item.FullName) is null);

    // Unloads the project of the entry and keeps the entry. Returns false when the close is vetoed or fails, or the
    // project is not loaded.
    internal Task<bool> CloseAsync(RecentProjectItem item) => CloseAsync(item, ProjectService.ProjectCloseIntent.SaveChanges);

    private async Task<bool> CloseAsync(RecentProjectItem item, ProjectService.ProjectCloseIntent closeIntent)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!_disposed && IsShownOther(item))
        {
            await _owner!.OtherProjects.CloseAsync();
            return true;
        }

        if (_disposed || item.IsRemoteOnly || _projectService.Sessions.Find(item.FullName) is not { } session)
            return false;

        try
        {
            return await _projectService.TryCloseProjectAsync(session.Project, closeIntent);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close a project from the project list. File: {File}", item.FullName);
            _projectService.Notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
            return false;
        }
    }

    // Whether the menu of the entry offers Open in New Window: not for a hosted repository that is not cloned yet, and not
    // where no window can open.
    internal bool CanOpenInNewWindow(RecentProjectItem item) => !item.IsRemoteOnly && _owner is { CanOpenWindowBeside: true };

    // Shows the project of the entry in a new window beside this one, and returns that window. A project that this window has
    // is closed here first, saved as any close saves it; a close that is refused or fails keeps it here and opens nothing. One
    // that another window has is shown there instead, as when the entry is selected. While Beutl exits, nothing opens and the
    // project stays here. Null when no window opened.
    internal async Task<MainViewModel?> OpenInNewWindowAsync(RecentProjectItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        string file = item.FullName;
        if (_disposed || item.IsRemoteOnly || _owner is not { } owner)
            return null;

        if (_projectService.Sessions.FindElsewhere(file) is not null)
        {
            _projectService.Sessions.Ledger.RequestElsewhere(file, _projectService.Sessions);
            return null;
        }

        // Asked before the close, which would otherwise leave the project open nowhere.
        if (!owner.CanOpenWindowBeside)
            return null;

        // Looked up now, not when the menu opened: the project may have been loaded or unloaded since. Still loaded after the
        // close means the project was opened again meanwhile.
        if (_projectService.Sessions.Find(file) is not null
            && (!await CloseAsync(item) || _projectService.Sessions.Find(file) is not null))
        {
            return null;
        }

        if (owner.OpenWindowBeside() is not { } window)
        {
            _logger.LogInformation("No window opened for a project that was to move to one. File: {File}", file);
            return null;
        }

        try
        {
            await window.ProjectService.EnsureSessionAsync(file);
        }
        catch (Exception ex)
        {
            // The new window shows its start screen, and tells why in its notifications.
            _logger.LogError(ex, "Failed to open a project in a new window. File: {File}", file);
            window.ProjectService.Notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
        }

        return window;
    }

    // Removes the entry from the recent projects, and unloads its project when it is loaded. A close that is vetoed
    // or fails keeps both. Returns whether the entry was removed.
    internal async Task<bool> RemoveAsync(RecentProjectItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        string file = item.FullName;
        if (_disposed || item.IsRemoteOnly || !_removing.Add(file))
            return false;

        try
        {
            // The project of another window is not this one's to close, and a loaded project keeps its entry, which is
            // what brings it back in the window that has it. That window shows itself instead, as when the entry is
            // selected.
            if (_projectService.Sessions.FindElsewhere(file) is not null)
            {
                _projectService.Sessions.Ledger.RequestElsewhere(file, _projectService.Sessions);
                return false;
            }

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
        _feed.Dispose();
    }

    private void OnSelectedItemChanged(RecentProjectItem? item)
    {
        if (_syncingSelection || _disposed)
            return;

        if (item?.Computer is not null && _owner is { } owner)
        {
            _ = ShowAsync(null, async () =>
            {
                await owner.OpenElsewhereAsync(item);
                return IsShownOther(item);
            });
            return;
        }

        if (item is null || item.IsRemoteOnly)
        {
            // The list cannot show "nothing" on its own while a project is active, and a hosted repository becomes
            // a project only once it is cloned. The list drops its selection when the selected entry leaves it, as when
            // the project is renamed, and takes the selection back only once it has finished that change.
            Dispatcher.UIThread.Post(() =>
            {
                if (!_latestRequestPending)
                    SyncSelection();
            });
            if (item is not null)
                RemoteItemSelected?.Invoke(item);
            return;
        }

        _ = ShowAsync(item.FullName, async () => await _projectService.EnsureSessionAsync(item.FullName) is not null);
    }

    // Puts the pane as the project that became active had it. Opened from the list, the pane is open by definition
    // and stays so. Opened from anywhere else, it is as the project last left it, or as last used when the project
    // has no record yet. The start screen and a narrow window may still keep it out of sight.
    private void RestorePane(ProjectSession? active)
    {
        if (ReferenceEquals(active, _paneSession))
            return;

        _paneSession = active;
        if (_disposed || active?.FilePath is not { } file)
            return;

        bool fromList = _requestedFile is { } requested && active.IsAt(requested);
        if ((fromList ? true : ProjectViewState.FindProjectListExpanded(file)) is not { } expanded)
            return;

        _restoringPane = true;
        try
        {
            IsExpanded.Value = expanded;
        }
        finally
        {
            _restoringPane = false;
        }

        if (fromList)
            ProjectViewState.SaveProjectListExpanded(file, true);
    }

    // Shows the project at file, or one of another computer, when show does. The service serializes the request with every
    // other project change and lets the newest request win, so clicking several entries quickly activates only the last one.
    // The project of another window is shown over there, and a project whose file is gone is reported; either way the
    // selection goes back to the one this window shows.
    private async Task ShowAsync(string? file, Func<Task<bool>> show)
    {
        long request = ++_latestRequest;
        _latestRequestPending = true;
        _requestedFile = file;
        bool showedProject = false;
        try
        {
            showedProject = await show();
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
                // A request that showed nothing ended at once, while the list may still be applying the click. It
                // takes the selection back only after the list has finished, including when the open threw. Another
                // selection can start during that pause, so the request stays pending and is checked again after it.
                if (!showedProject)
                    await Dispatcher.Yield(DispatcherPriority.Normal);

                if (request == _latestRequest)
                {
                    _latestRequestPending = false;
                    _requestedFile = null;
                    // What is active now, which is not the selected project when opening it failed or was overtaken.
                    SyncSelection();
                }
            }
        }
    }

    private void OnLoadedProjectsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
            UpdateLoaded();
        else
            Dispatcher.UIThread.Post(UpdateLoaded);
    }

    // Only the entries that came or went are looked at; moving one changes nothing about it.
    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move)
            return;

        bool reset = e.Action == NotifyCollectionChangedAction.Reset;
        foreach (RecentProjectItem item in reset ? [.. _watchedItems.Keys] : e.OldItems?.Cast<RecentProjectItem>().ToArray() ?? [])
        {
            if (_watchedItems.Remove(item, out IDisposable? watched))
                watched.Dispose();
        }

        foreach (RecentProjectItem item in reset ? _items : e.NewItems?.Cast<RecentProjectItem>() ?? [])
        {
            ShowLoaded(item);
            _watchedItems[item] = item.CanonicalFile.Skip(1).Subscribe(_ =>
            {
                ShowLoaded(item);
                if (!_latestRequestPending)
                    SyncSelection();
            });
        }
    }

    private void ShowLoaded(RecentProjectItem item)
        => item.IsLoaded.Value = !item.IsRemoteOnly
                                 && (_loadedFiles.Contains(item.FullName)
                                     || item.CanonicalFile.Value is { } canonical && _loadedCanonicalFiles.Contains(canonical));

    // The entries of other computers can come and go, and the one that shows can be another entry then.
    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_owner?.OtherProject.Value is null || _otherRowsQueued)
            return;

        // The list takes the selection only once it has finished the change.
        _otherRowsQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _otherRowsQueued = false;
            ShowOtherLoaded();
            if (!_latestRequestPending)
                SyncSelection();
        });
    }

    private void ShowOtherLoaded()
    {
        foreach (RecentProjectItem item in Rows.OfType<RecentProjectItem>().Where(item => item.Computer is not null))
            item.IsLoaded.Value = IsShownOther(item);
    }

    private void UpdateLoaded()
    {
        if (_disposed)
            return;

        _loadedFiles.Clear();
        _loadedCanonicalFiles.Clear();
        foreach (ProjectSession session in _projectService.Sessions.Sessions)
        {
            _loadedFiles.Add(session.FilePath);
            _loadedCanonicalFiles.Add(session.CanonicalFile);
        }

        foreach (RecentProjectItem item in _items)
            ShowLoaded(item);
    }

    private void SyncSelection()
    {
        if (_disposed)
            return;

        // Another entry can reach the same project by another path, and may come before the project's own.
        ProjectSession? active = _projectService.Sessions.ActiveSession.Value;
        RecentProjectItem? item = active is null
            ? _owner?.OtherProject.Value is null ? null : Rows.OfType<RecentProjectItem>().FirstOrDefault(IsShownOther)
            : _items.FirstOrDefault(i => !i.IsRemoteOnly && i.FullName == active.FilePath)
              ?? _items.FirstOrDefault(i => !i.IsRemoteOnly && i.CanonicalFile.Value == active.CanonicalFile);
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

    // Saving a recent project removes and inserts it again, so the changes of one update are taken together. The removal
    // on its own would take the entry out, and it would come back at the top.
    private void OnRecentProjectsChanged(object? sender, EventArgs e)
    {
        if (_reconcileQueued)
            return;

        _reconcileQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _reconcileQueued = false;
            if (_disposed)
                return;

            _feed.Refresh();
            if (!_latestRequestPending)
                SyncSelection();
        });
    }
}
