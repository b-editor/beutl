using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;
using PackageDisplayNames = Beutl.Api.Services.PackageDisplayNames;
using PackageInstaller = Beutl.Api.Services.PackageInstaller;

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
    private readonly MediaFileSearcher _mediaSearcher;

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
        : this(editorContext, editorContext.GetService<FileBrowserStorageProviderRegistry>()) { }

    internal FileBrowserTabViewModel(
        IEditorContext editorContext,
        FileBrowserStorageProviderRegistry? storageProviders,
        DirectoryWatcherService? directoryWatcher = null
    )
    {
        _editorContext = editorContext;
        ConfirmAsync = dialog => dialog.ShowForEditorAsync(editorContext);
        _thumbnails = ExtensionGuard.RequireService<FileThumbnailService>(editorContext);
        _favoritesManager = new FavoritesManager(_thumbnails);
        _mediaSearcher = new MediaFileSearcher(_thumbnails);
        _directoryWatcher = directoryWatcher ?? new();
        InitializeStorage(storageProviders);
        InitializeProjectAssets();

        _favoritesManager.Changed += OnFavoritesChanged;

        _thumbnails.Decoders.DecodersChanged += OnDecodersChanged;
        PackageDisplayNames.Default.Changed += OnPackageDisplayNamesChanged;

        _directoryWatcher.Changed += OnWatchedDirectoryChanged;
        _directoryWatcher.EntriesChanged += RefreshChangedEntries;
        IsLoadingMediaFiles
            .Subscribe(loading =>
            {
                if (!loading)
                    RemoveDisposedSelections();
            })
            .AddTo(_disposables);

        _projectDirectory = EditorContextDirectories.GetProjectOrSceneDirectory(_editorContext);

        Header = RootPath
            .CombineLatest(ActiveStorageProvider, _packageNameRefreshes, (path, provider, _) =>
                provider?.DisplayName ?? CreateHeader(path)
            )
            .ToReadOnlyReactivePropertySlim(CreateHeader(RootPath.Value))
            .AddTo(_disposables)!;

        RootPath.Subscribe(OnRootPathChanged).AddTo(_disposables);

        // IsHomeView subscriptions replay immediately, so this performs the initial home-view build.
        IsHomeView.Subscribe(OnHomeViewChanged).AddTo(_disposables);

        ViewMode.Subscribe(OnViewModeChanged).AddTo(_disposables);
    }

    private void OnFavoritesChanged()
    {
        if (IsHomeView.Value)
        {
            _favoritesManager.RefreshFavoriteItems();
            RemoveDisposedSelections();
        }
    }

    private void OnWatchedDirectoryChanged()
    {
        // A debounced refresh can arrive after disposal.
        if (_disposed)
            return;

        ReconcileCurrentView();
    }

    private void OnRootPathChanged(string path)
    {
        if (!string.IsNullOrEmpty(path))
        {
            IsHomeView.Value = false;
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
            RefreshHomeView();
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
        await _directoryWatcher.WatchAsync(
            path,
            includeSubdirectories: IsHomeView.Value || ViewMode.Value == FileBrowserViewMode.Tree
        );

        if (
            _disposed
            || request != _watchRequest
            || string.IsNullOrEmpty(path)
            || path != (IsHomeView.Value ? _projectDirectory : RootPath.Value)
        )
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
            FileSystemEnumerator.RefreshCollection(
                _thumbnails,
                tree ? TreeRootItems : Items,
                root,
                includeChildren: tree
            );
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

    public ObservableCollection<FileSystemItemViewModel> ProjectDirectoryItems { get; } = [];

    public ObservableCollection<FileSystemItemViewModel> MediaFileItems => _mediaSearcher.MediaFileItems;

    public ReactivePropertySlim<bool> IsLoadingMediaFiles => _mediaSearcher.IsLoadingMediaFiles;

    public ReactivePropertySlim<bool> HasNoMediaFiles => _mediaSearcher.HasNoMediaFiles;

    public ReactivePropertySlim<bool> IsFavoritesIconView { get; } = new(false);

    public ReactivePropertySlim<bool> IsProjectDirIconView { get; } = new(false);

    public ReactivePropertySlim<bool> IsMediaFilesIconView { get; } = new(true);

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
        return PackageInstaller.FindDataPackageDisplayName(trimmed) ?? name;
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
                    Refresh();
                }
            },
            DispatcherPriority.Background
        );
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
            DispatcherPriority.Background
        );
    }

    private void RefreshChangedEntries(IReadOnlyCollection<string> paths)
    {
        if (_disposed)
            return;

        // A deleted directory can no longer be distinguished from a temporary file by its
        // attributes. Refresh home results if a previously displayed favorite/media path is affected.
        if (IsHomeView.Value && ShouldReconcileHomeView(paths))
        {
            ReconcileCurrentView();
            return;
        }

        RefreshDirectoryEntries(paths.Select(Path.GetDirectoryName).OfType<string>());
    }

    private void RefreshDirectoryEntries(IEnumerable<string> directories)
    {
        bool home = IsHomeView.Value;
        string? root = home ? _projectDirectory : RootPath.Value;
        var items =
            home ? ProjectDirectoryItems
            : ViewMode.Value == FileBrowserViewMode.Tree ? TreeRootItems
            : Items;
        if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
        {
            ReconcileCurrentView();
            return;
        }

        try
        {
            // A recursive deletion reports children too. Remove vanished parent entries before
            // inspecting their children so one missing directory cannot abort the batch.
            foreach (
                string directory in directories
                    .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(directory => directory.Length)
            )
            {
                if (
                    !string.IsNullOrEmpty(root)
                    && string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
                        directory,
                        StringComparison.Ordinal
                    )
                    && FileSystemEnumerator.HasEntriesChanged(items, root)
                )
                {
                    ReconcileCurrentView();
                    return;
                }

                // Check only the affected directory, including collapsed tree placeholders.
                // Unchanged autosaves keep the existing items, selection and thumbnail work.
                foreach (var item in items)
                    item.RefreshEntriesForDirectory(directory);
                if (home)
                    foreach (var item in FavoriteItems)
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
            FavoriteItems.Any(item =>
                string.Equals(item.FullPath, path, StringComparison.Ordinal)
                && !(item.IsDirectory ? Directory.Exists(path) : File.Exists(path))
            )
            || MediaFileItems.Any(item =>
                item.FullPath.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            )
        );
    }

    private void RemoveDisposedSelections()
    {
        for (int i = SelectedItems.Count - 1; i >= 0; i--)
        {
            if (SelectedItems[i].IsDisposed)
                SelectedItems.RemoveAt(i);
        }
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

        if (string.IsNullOrEmpty(path))
            return;

        string? root = Path.GetPathRoot(path);
        if (root == null)
            return;

        BreadcrumbItems.Add(new BreadcrumbPathItem(root, root));

        string relativePart = path[root.Length..];
        string[] segments = relativePart.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        string accumulated = root;
        foreach (string segment in segments)
        {
            accumulated = Path.Combine(accumulated, segment);
            BreadcrumbItems.Add(
                new BreadcrumbPathItem(PackageInstaller.FindDataPackageDisplayName(accumulated) ?? segment, accumulated)
            );
        }
    }

    // The store can rename the package of the browsed directory, or of one above it, under the same path.
    private void RefreshPackageNames()
    {
        for (int i = 1; i < BreadcrumbItems.Count; i++)
        {
            BreadcrumbPathItem item = BreadcrumbItems[i];
            string name = PackageInstaller.FindDataPackageDisplayName(item.FullPath) ?? Path.GetFileName(item.FullPath);
            if (name != item.Name)
                BreadcrumbItems[i] = new BreadcrumbPathItem(name, item.FullPath);
        }

        _packageNameRefreshes.Value++;
    }

    public void NavigateToHome()
    {
        ShowLocalFiles();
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
        }
    }

    private void RefreshHomeView(bool preserveExisting = false)
    {
        _projectDirectory = EditorContextDirectories.GetProjectOrSceneDirectory(_editorContext);

        _favoritesManager.RefreshFavoriteItems(preserveExisting);

        if (!string.IsNullOrEmpty(_projectDirectory) && Directory.Exists(_projectDirectory))
        {
            try
            {
                if (preserveExisting)
                    FileSystemEnumerator.RefreshCollection(_thumbnails, ProjectDirectoryItems, _projectDirectory);
                else
                    FileSystemEnumerator.PopulateCollection(_thumbnails, ProjectDirectoryItems, _projectDirectory);
            }
            catch (DirectoryNotFoundException)
            {
                FileSystemEnumerator.DisposeAndClear(ProjectDirectoryItems);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to enumerate project directory {Path}", _projectDirectory);
                _editorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.FileBrowser, ex.Message);
            }
        }
        else
        {
            FileSystemEnumerator.DisposeAndClear(ProjectDirectoryItems);
        }

        _mediaSearcher.SearchAsync(_projectDirectory, preserveExisting);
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
        json["IsFavoritesIconView"] = IsFavoritesIconView.Value;
        json["IsProjectDirIconView"] = IsProjectDirIconView.Value;
        json["IsMediaFilesIconView"] = IsMediaFilesIconView.Value;
    }

    public void ReadFromJson(JsonObject json)
    {
        if (
            json.TryGetPropertyValueAsJsonValue("RootPath", out string? rootPath)
            && !string.IsNullOrEmpty(rootPath)
            && Directory.Exists(rootPath)
        )
        {
            RootPath.Value = rootPath;
        }

        if (
            json.TryGetPropertyValueAsJsonValue("ViewMode", out int viewModeInt)
            && Enum.IsDefined(typeof(FileBrowserViewMode), viewModeInt)
        )
        {
            ViewMode.Value = (FileBrowserViewMode)viewModeInt;
        }

        if (json.TryGetPropertyValueAsJsonValue("IsHomeView", out bool isHome))
        {
            IsHomeView.Value = isHome;
        }

        if (json.TryGetPropertyValueAsJsonValue("IsFavoritesIconView", out bool favIcon))
        {
            IsFavoritesIconView.Value = favIcon;
        }

        if (json.TryGetPropertyValueAsJsonValue("IsProjectDirIconView", out bool projIcon))
        {
            IsProjectDirIconView.Value = projIcon;
        }

        if (json.TryGetPropertyValueAsJsonValue("IsMediaFilesIconView", out bool mediaIcon))
        {
            IsMediaFilesIconView.Value = mediaIcon;
        }
    }

    public object? GetService(Type serviceType)
    {
        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _transferCancellation.Cancel();
        CloseProjectAssets();
        CloseStorageBrowser();
        _thumbnails.Decoders.DecodersChanged -= OnDecodersChanged;
        PackageDisplayNames.Default.Changed -= OnPackageDisplayNamesChanged;
        _mediaSearcher.Dispose();
        _favoritesManager.Dispose();
        _directoryWatcher.Dispose();

        FileSystemEnumerator.DisposeAndClear(Items);
        FileSystemEnumerator.DisposeAndClear(TreeRootItems);
        FileSystemEnumerator.DisposeAndClear(ProjectDirectoryItems);

        _disposables.Dispose();
    }
}
