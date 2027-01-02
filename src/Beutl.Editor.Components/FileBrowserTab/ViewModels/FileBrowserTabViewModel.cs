using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;
using PackageDisplayNames = Beutl.Api.Services.PackageDisplayNames;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

public sealed partial class FileBrowserTabViewModel : IToolContext
{
    private readonly CompositeDisposable _disposables = [];
    private readonly ILogger _logger = Log.CreateLogger<FileBrowserTabViewModel>();
    private readonly IEditorContext _editorContext;
    internal IEditorContext EditorContext => _editorContext;
    private readonly DirectoryWatcherService _directoryWatcher;
    private readonly FileThumbnailService _thumbnails;
    private readonly FavoritesManager _favoritesManager;
    private readonly FileSearcher _mediaSearcher;
    // Finds what is searched for in the open folder and the folders in it.
    private readonly FileSearcher _folderSearcher;
    // Canceled when the tab closes, which stops a copy or move before its next entry.
    private readonly CancellationTokenSource _transferCancellation = new();
    // Counts the refreshes that may have found a new package name, so that the header is read again.
    private readonly ReactivePropertySlim<int> _packageNameRefreshes = new();
    private string? _projectDirectory;
    private int _decoderRefreshQueued;
    private int _packageNameRefreshQueued;
    private int _watchRequest;
    private volatile bool _disposed;

    internal string? ProjectDirectory => _projectDirectory;

    /// <summary>
    /// Shows a confirmation dialog and returns its result. A test replaces it to decide the dialog's
    /// outcome, and to act between the dialog opening and the user confirming it.
    /// </summary>
    internal Func<FAContentDialog, Task<FAContentDialogResult>> ConfirmAsync { get; set; }

    internal Func<ProcessStartInfo, Task<bool>> LaunchFileManagerAsync { get; set; } = FileManagerLauncher.LaunchAsync;

    public FileBrowserTabViewModel(IEditorContext editorContext)
        : this(editorContext, editorContext.GetService<FileBrowserStorageProviderRegistry>())
    {
    }

    internal FileBrowserTabViewModel(IEditorContext editorContext, FileBrowserStorageProviderRegistry? storageProviders,
        DirectoryWatcherService? directoryWatcher = null)
    {
        _editorContext = editorContext;
        ConfirmAsync = dialog => dialog.ShowForEditorAsync(editorContext);
        _thumbnails = ExtensionGuard.RequireService<FileThumbnailService>(editorContext);
        _favoritesManager = new FavoritesManager(_thumbnails);
        _mediaSearcher = new FileSearcher(_thumbnails, MaxMediaFiles);
        _folderSearcher = new FileSearcher(_thumbnails, MaxFoundFiles);
        _directoryWatcher = directoryWatcher ?? new();
        InitializeStorage(storageProviders);
        InitializeProjectAssets();
        InitializePages();
        InitializePlaces();
        InitializeUse();

        _favoritesManager.Changed += OnFavoritesChanged;

        _thumbnails.Decoders.DecodersChanged += OnDecodersChanged;
        PackageDisplayNames.Default.Changed += OnPackageDisplayNamesChanged;
        GroupNodeTemplates.Default.Saved += OnNodeTemplateSaved;

        _directoryWatcher.Changed += OnWatchedDirectoryChanged;
        _directoryWatcher.EntriesChanged += RefreshChangedEntries;
        IsLoadingMediaFiles.Subscribe(loading =>
        {
            if (!loading)
                RemoveDisposedSelections();
        }).AddTo(_disposables);

        _projectDirectory = EditorContextDirectories.GetProjectOrSceneDirectory(_editorContext);

        Header = RootPath.CombineLatest(ActiveStorageProvider, _packageNameRefreshes,
                (path, provider, _) => provider?.DisplayName ?? CreateHeader(path))
            .ToReadOnlyReactivePropertySlim(CreateHeader(RootPath.Value))
            .AddTo(_disposables)!;

        RootPath.Subscribe(OnRootPathChanged).AddTo(_disposables);

        // IsHomeView subscriptions replay immediately, so this performs the initial home-view build.
        IsHomeView.Subscribe(OnHomeViewChanged).AddTo(_disposables);

        ViewMode.Subscribe(OnViewModeChanged).AddTo(_disposables);
        FollowPages();
        InitializePreviews();
    }

    private void OnFavoritesChanged()
    {
        // The wide layout has the favorites beside a folder too.
        _favoritesManager.RefreshFavoriteItems(preserveExisting: true);
        RemoveDisposedSelections();
    }

    // Its folder comes up with the first template, and is not in the folder that is watched.
    private void OnNodeTemplateSaved(object? sender, EventArgs e)
    {
        if (!_disposed && !string.IsNullOrEmpty(RootPath.Value) && NodeTemplateFolder.FindIn(RootPath.Value) is not null)
        {
            ReconcileCurrentView();
            SearchFolderAgain();
        }
    }

    private void OnWatchedDirectoryChanged()
    {
        // A debounced refresh can arrive after disposal.
        if (_disposed)
            return;

        ReconcileCurrentView();
        SearchFolderAgain();
    }

    private void OnRootPathChanged(string path)
    {
        if (!string.IsNullOrEmpty(path))
        {
            IsHomeView.Value = false;
            ShowsPlaces.Value = true;
        }
        UpdateBreadcrumbItems(path);
        RefreshItems();
        _ = WatchDirectoryAsync(path);
    }

    private void OnHomeViewChanged(bool isHome)
    {
        if (isHome)
        {
            RootPath.Value = string.Empty;
            RefreshHomeView(preserveExisting: true);
            _ = WatchDirectoryAsync(_projectDirectory);
        }
    }

    private void OnViewModeChanged(FileBrowserViewMode mode)
    {
        if (!IsHomeView.Value)
        {
            RefreshItems();
            _ = WatchDirectoryAsync(RootPath.Value);
        }
    }

    private async Task WatchDirectoryAsync(string? path)
    {
        int request = ++_watchRequest;
        // Flat views only display immediate children. Recursing from ~/ needlessly registers
        // every descendant with inotify, including caches and repositories that are not shown.
        await _directoryWatcher.WatchAsync(path,
            includeSubdirectories: IsHomeView.Value || ViewMode.Value == FileBrowserViewMode.Tree);

        if (_disposed || request != _watchRequest || string.IsNullOrEmpty(path)
            || path != (IsHomeView.Value ? _projectDirectory : RootPath.Value))
            return;

        // Catch up with startup changes while retaining items that still exist and their selection.
        ReconcileCurrentView();
    }

    private void ReconcileCurrentView()
    {
        if (IsHomeView.Value)
        {
            RefreshHomeView(preserveExisting: true);
            return;
        }

        string root = RootPath.Value;
        if (string.IsNullOrEmpty(root))
            return;

        RefreshPackageNames();
        try
        {
            bool tree = ViewMode.Value == FileBrowserViewMode.Tree;
            FileSystemEnumerator.RefreshCollection(_thumbnails, tree ? TreeRootItems : Items, root, includeChildren: tree);
        }
        catch (DirectoryNotFoundException)
        {
            RefreshItems();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to reconcile file browser entries");
        }
        RemoveDisposedSelections();
        // A file that was written again has another size and time, and with them another place in the order.
        QueueGroups();
    }

    public ToolTabExtension Extension => FileBrowserTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactiveProperty<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; }

    public ReactiveProperty<FileBrowserViewMode> ViewMode { get; } = new(FileBrowserViewMode.Icon);

    public ReactiveProperty<string> RootPath { get; } = new(string.Empty);

    public ObservableCollection<BreadcrumbPathItem> BreadcrumbItems { get; } = [];

    public ReactivePropertySlim<bool> IsHomeView { get; } = new(true);

    public ObservableCollection<FileSystemItemViewModel> Items { get; } = [];

    public ObservableCollection<FileSystemItemViewModel> TreeRootItems { get; } = [];

    public ObservableCollection<FileSystemItemViewModel> SelectedItems { get; } = [];

    public ReadOnlyObservableCollection<string> Favorites => _favoritesManager.Favorites;

    public ObservableCollection<FileSystemItemViewModel> FavoriteItems => _favoritesManager.FavoriteItems;

    public ObservableCollection<FileSystemItemViewModel> MediaFileItems => _mediaSearcher.Items;

    public ReactivePropertySlim<bool> IsLoadingMediaFiles => _mediaSearcher.IsSearching;

    // Empty RootPath denotes the home view.
    internal static string CreateHeader(string rootPath)
    {
        if (string.IsNullOrEmpty(rootPath))
            return Strings.FileBrowser;

        string trimmed = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        // Filesystem roots have no filename component.
        if (string.IsNullOrEmpty(name))
            return rootPath;

        // The tab names the directory the way its row and breadcrumb do.
        return FolderNames.Find(trimmed) ?? name;
    }

    // Each item classifies itself once, when it is built. Decoding extensions register on a
    // background task after the tab is already live, so anything materialized before that keeps a
    // non-media icon and no thumbnail until the list is rebuilt.
    private void OnDecodersChanged(object? sender, EventArgs e)
    {
        if (_disposed || Interlocked.Exchange(ref _decoderRefreshQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(
            () =>
            {
                Interlocked.Exchange(ref _decoderRefreshQueued, 0);

                // The tab can close between the post and the dispatcher running it; refreshing then
                // would repopulate disposed managers and start per-file work for a closed tab.
                if (!_disposed)
                {
                    // A file probed before its decoder registered cached a size-only placeholder and
                    // no thumbnail; rebuilding the items would just read those back.
                    _thumbnails.ClearCache();
                    // What did not count as media before may do so now.
                    _choosesPage |= _choseDevice && MediaFileItems.Count == 0;
                    Refresh();
                }
            },
            DispatcherPriority.Background);
    }

    // The store's name for a package arrives after the tab is drawn, and no file changes when it does.
    // An update check reports its packages one after another, on its own thread; one refresh covers them.
    private void OnPackageDisplayNamesChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _packageNameRefreshQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(
            () =>
            {
                Interlocked.Exchange(ref _packageNameRefreshQueued, 0);
                if (!_disposed)
                    ReconcileCurrentView();
            },
            DispatcherPriority.Background);
    }

    private void RefreshChangedEntries(IReadOnlyCollection<string> paths)
    {
        if (_disposed) return;

        // A deleted directory can no longer be distinguished from a temporary file by its
        // attributes. Refresh home results if a previously displayed favorite/media path is affected.
        if (IsHomeView.Value)
        {
            if (ShouldReconcileHomeView(paths) || !string.IsNullOrEmpty(_projectDirectory) && !Directory.Exists(_projectDirectory))
                ReconcileCurrentView();
            return;
        }

        RefreshDirectoryEntries(paths.Select(Path.GetDirectoryName).OfType<string>());
        SearchFolderAgain();
    }

    private void RefreshDirectoryEntries(IEnumerable<string> directories)
    {
        string root = RootPath.Value;
        var items = ViewMode.Value == FileBrowserViewMode.Tree ? TreeRootItems : Items;
        if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
        {
            ReconcileCurrentView();
            return;
        }

        try
        {
            // A recursive deletion reports children too. Remove vanished parent entries before
            // inspecting their children so one missing directory cannot abort the batch.
            foreach (string directory in directories.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
                         .Distinct(StringComparer.Ordinal).OrderBy(directory => directory.Length))
            {
                if (!string.IsNullOrEmpty(root)
                    && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), directory, StringComparison.Ordinal)
                    && FileSystemEnumerator.HasEntriesChanged(items, root))
                {
                    ReconcileCurrentView();
                    return;
                }

                // Check only the affected directory, including collapsed tree placeholders.
                // Unchanged autosaves keep the existing items, selection and thumbnail work.
                foreach (var item in items)
                    item.RefreshEntriesForDirectory(directory);
            }
        }
        catch (DirectoryNotFoundException) when (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
        {
            ReconcileCurrentView();
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to check file browser entries");
        }
        RemoveDisposedSelections();
    }

    private bool ShouldReconcileHomeView(IReadOnlyCollection<string> paths)
    {
        return paths.Any(path =>
            FavoriteItems.Any(item => string.Equals(item.FullPath, path, StringComparison.Ordinal)
                && !(item.IsDirectory ? Directory.Exists(path) : File.Exists(path)))
            || MediaFileItems.Any(item => item.FullPath.StartsWith(
                path + Path.DirectorySeparatorChar, StringComparison.Ordinal)));
    }

    private void RemoveDisposedSelections()
    {
        for (int i = SelectedItems.Count - 1; i >= 0; i--)
        {
            if (SelectedItems[i].IsDisposed)
                SelectedItems.RemoveAt(i);
        }

        StopListeningToUnlisted();
    }

    private void RefreshItems()
    {
        FileSystemEnumerator.DisposeAndClear(Items);
        FileSystemEnumerator.DisposeAndClear(TreeRootItems);
        SelectedItems.Clear();

        if (string.IsNullOrEmpty(RootPath.Value) || !Directory.Exists(RootPath.Value))
            return;

        try
        {
            if (ViewMode.Value == FileBrowserViewMode.Tree)
            {
                FileSystemEnumerator.PopulateCollection(_thumbnails, TreeRootItems, RootPath.Value);
            }
            else
            {
                FileSystemEnumerator.PopulateCollection(_thumbnails, Items, RootPath.Value);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogError(ex, "Access denied to directory {Path}", RootPath.Value);
            _editorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.FileBrowser, ex.Message);
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "IO error accessing directory {Path}", RootPath.Value);
            _editorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.FileBrowser, ex.Message);
        }
    }

    public void NavigateToBreadcrumb(int index)
    {
        if (index >= 0 && index < BreadcrumbItems.Count)
        {
            RootPath.Value = BreadcrumbItems[index].FullPath;
        }
    }

    private void UpdateBreadcrumbItems(string path)
    {
        BreadcrumbItems.Clear();

        for (string? folder = Path.TrimEndingDirectorySeparator(path); !string.IsNullOrEmpty(folder); folder = NodeTemplateFolder.GetParent(folder))
        {
            string name = folder == Path.GetPathRoot(folder) ? folder : FolderNames.Find(folder) ?? Path.GetFileName(folder);
            BreadcrumbItems.Insert(0, new BreadcrumbPathItem(name, folder));
        }
    }

    // The store can rename the package of the browsed directory, or of one above it, under the same path.
    private void RefreshPackageNames()
    {
        for (int i = 1; i < BreadcrumbItems.Count; i++)
        {
            BreadcrumbPathItem item = BreadcrumbItems[i];
            string name = FolderNames.Find(item.FullPath) ?? Path.GetFileName(item.FullPath);
            if (name != item.Name)
                BreadcrumbItems[i] = new BreadcrumbPathItem(name, item.FullPath);
        }

        _packageNameRefreshes.Value++;
    }

    // Shows the media of the project.
    public void NavigateToHome()
    {
        if (!string.IsNullOrEmpty(RootPath.Value))
            _lastFolder = RootPath.Value;
        _choosesPage = false;
        ShowLocalFiles();
        ShowsPlaces.Value = false;
        IsHomeView.Value = true;
    }

    public void OpenItem(FileSystemItemViewModel item)
    {
        if (item.IsDirectory)
        {
            IsHomeView.Value = false;
            RootPath.Value = item.FullPath;
        }
        else
        {
            OpenFile(item.FullPath);
        }
    }

    public void Refresh()
    {
        if (IsHomeView.Value)
        {
            RefreshHomeView();
        }
        else
        {
            RefreshPackageNames();
            RefreshItems();
            SearchFolderAgain();
        }
    }

    private void RefreshHomeView(bool preserveExisting = false)
    {
        _projectDirectory = EditorContextDirectories.GetProjectOrSceneDirectory(_editorContext);

        _favoritesManager.RefreshFavoriteItems(preserveExisting);

        RefreshSharedFolders();
        RefreshLocations();
        RefreshUse(rescan: true);
        _mediaSearcher.Search(
            _projectDirectory,
            entry => entry is FileInfo && FileKinds.Find(_thumbnails, entry.FullName) != null,
            preserveExisting);
        RemoveDisposedSelections();
    }

    public void ToggleFavorite(string path)
    {
        _favoritesManager.ToggleFavorite(path);
    }

    public void AddPathsToFavorites(IEnumerable<string> paths)
    {
        _favoritesManager.AddRange(paths);
    }

    public void WriteToJson(JsonObject json)
    {
        json["RootPath"] = RootPath.Value;
        json["ViewMode"] = (int)ViewMode.Value;
        json["IsHomeView"] = IsHomeView.Value;
        // Once the project has media, the tab opens on them, unless the user went to the places.
        json["ShowsPlaces"] = ShowsPlaces.Value && !_choseDevice;
        json["ProjectSort"] = (int)ProjectSort.Value;
        json["FolderSort"] = (int)FolderSort.Value;
    }

    public void ReadFromJson(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue("RootPath", out string? rootPath)
            && !string.IsNullOrEmpty(rootPath) && Directory.Exists(rootPath))
        {
            RootPath.Value = rootPath;
        }

        if (json.TryGetPropertyValueAsJsonValue("ViewMode", out int viewModeInt)
            && Enum.IsDefined(typeof(FileBrowserViewMode), viewModeInt))
        {
            ViewMode.Value = (FileBrowserViewMode)viewModeInt;
        }

        if (json.TryGetPropertyValueAsJsonValue("IsHomeView", out bool isHome))
        {
            IsHomeView.Value = isHome;
        }

        if (json.TryGetPropertyValueAsJsonValue("ShowsPlaces", out bool showsPlaces) && IsHomeView.Value)
        {
            ShowsPlaces.Value = showsPlaces;
        }

        if (json.TryGetPropertyValueAsJsonValue("ProjectSort", out int projectSort)
            && Enum.IsDefined((FileBrowserSort)projectSort))
        {
            ProjectSort.Value = (FileBrowserSort)projectSort;
        }

        if (json.TryGetPropertyValueAsJsonValue("FolderSort", out int folderSort)
            && Enum.IsDefined((FileBrowserSort)folderSort))
        {
            FolderSort.Value = (FileBrowserSort)folderSort;
        }
    }

    public object? GetService(Type serviceType)
    {
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _transferCancellation.Cancel();
        StopListening();
        StopScrubbing();
        CloseProjectAssets();
        CloseStorageBrowser();
        _thumbnails.Decoders.DecodersChanged -= OnDecodersChanged;
        PackageDisplayNames.Default.Changed -= OnPackageDisplayNamesChanged;
        GroupNodeTemplates.Default.Saved -= OnNodeTemplateSaved;
        StopFollowingPlaces();
        DisposeUse();
        _mediaSearcher.Dispose();
        _folderSearcher.Dispose();
        _favoritesManager.Dispose();
        _directoryWatcher.Dispose();

        FileSystemEnumerator.DisposeAndClear(Items);
        FileSystemEnumerator.DisposeAndClear(TreeRootItems);
        DisposePlaces();

        _disposables.Dispose();
    }
}
