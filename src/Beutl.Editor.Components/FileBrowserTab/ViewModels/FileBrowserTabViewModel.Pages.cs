using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// The pages of the tab, and what each lists: sorted, and only what is searched for.
public sealed partial class FileBrowserTabViewModel
{
    private const int MaxMediaFiles = 5000;
    private const int MaxFoundFiles = 500;
    private static readonly TimeSpan s_searchDelay = TimeSpan.FromMilliseconds(200);

    private bool _groupsQueued;
    // The folder that was open before the project's media came.
    private string? _lastFolder;
    // Until the project's media have been looked for once: a project without any opens on this device, where the first come from.
    private bool _choosesPage = true;
    // Whether the tab went to the places by itself, and the user has not chosen a page since.
    private bool _choseDevice;
    // From the first letter until the search in the folder starts.
    private bool _folderSearchPending;

    public ReadOnlyReactivePropertySlim<FileBrowserPage> Page { get; private set; } = null!;

    // Whether the page is the one with the places, where there is nothing to sort.
    internal ReadOnlyReactivePropertySlim<bool> ShowsPlaceList { get; private set; } = null!;

    public ReactivePropertySlim<string?> SearchText { get; } = new(string.Empty);

    public ReactivePropertySlim<FileBrowserSort> ProjectSort { get; } = new(FileBrowserSort.Added);

    public ReactivePropertySlim<FileBrowserSort> FolderSort { get; } = new(FileBrowserSort.Name);

    // Whether the places come instead of the project's media while no folder is open.
    internal ReactivePropertySlim<bool> ShowsPlaces { get; } = new();

    // The kind that the wide layout shows, or null for all of them.
    internal ReactivePropertySlim<FileKind?> SelectedKind { get; } = new();

    // The wide layout has the kinds beside the files, the narrow one has them as headings between the files.
    internal ReactivePropertySlim<bool> IsWide { get; } = new();

    internal ReactivePropertySlim<IReadOnlyList<FileGroup>> Groups { get; } = new([]);

    // Whether what the page lists is still being looked for, so that nothing says yet that it is empty.
    internal ReactivePropertySlim<bool> IsListing { get; } = new();

    // How many files are listed when there may be more, or null.
    internal ReactivePropertySlim<int?> ListedLimit { get; } = new();

    private bool IsSearching => !string.IsNullOrWhiteSpace(SearchText.Value);

    private bool IsSearchingFolder => Page.Value == FileBrowserPage.Folder && IsSearching;

    internal ReactivePropertySlim<FileBrowserSort> CurrentSort => Page.Value == FileBrowserPage.Folder ? FolderSort : ProjectSort;

    private void InitializePages()
    {
        Page = IsHomeView.CombineLatest(
                ShowsPlaces, IsStorageView, IsProjectAssetsView,
                (isHome, showsPlaces, isStorage, isAssets) => isAssets ? FileBrowserPage.ProjectAssets
                    : isStorage ? FileBrowserPage.Storage
                    : !isHome ? FileBrowserPage.Folder
                    : showsPlaces ? FileBrowserPage.Places
                    : FileBrowserPage.Project)
            .DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        ShowsPlaceList = Page.Select(page => page == FileBrowserPage.Places).ToReadOnlyReactivePropertySlim().AddTo(_disposables);
    }

    private void FollowPages()
    {
        Page.Skip(1).Subscribe(_ =>
        {
            _choosesPage = false;
            _choseDevice = false;
            // What is searched for in one place is seldom in the next.
            SearchText.Value = string.Empty;
            SelectedItems.Clear();
            UpdateGroups();
        }).AddTo(_disposables);
        SearchText.Skip(1).Subscribe(_ =>
        {
            _folderSearchPending = IsSearchingFolder;
            UpdateGroups();
        }).AddTo(_disposables);
        // A folder is read from the disk, so the search waits until nothing more is typed.
        SearchText.Skip(1).Throttle(s_searchDelay).ObserveOnUIDispatcher().Subscribe(_ => SearchFolder()).AddTo(_disposables);
        RootPath.Skip(1).Subscribe(_ => SearchText.Value = string.Empty).AddTo(_disposables);
        Observable.Merge(
                ProjectSort.Skip(1).Select(_ => 0),
                FolderSort.Skip(1).Select(_ => 0),
                SelectedKind.Skip(1).Select(_ => 0),
                IsWide.Skip(1).Select(_ => 0),
                ViewMode.Skip(1).Select(_ => 0))
            .Subscribe(_ => UpdateGroups())
            .AddTo(_disposables);
        // Both change item by item while a folder is read.
        foreach (INotifyCollectionChanged collection in (INotifyCollectionChanged[])[MediaFileItems, Items, _folderSearcher.Items])
            collection.CollectionChanged += (_, _) => QueueGroups();
        _mediaSearcher.IsSearching.Merge(_folderSearcher.IsSearching).Subscribe(_ => QueueGroups()).AddTo(_disposables);
        UpdateGroups();
    }

    // Goes back to the folder of this device that was open last, or to the places.
    internal void ShowDevice()
    {
        if (Page.Value == FileBrowserPage.Storage && !IsHomeView.Value)
            ShowLocalFiles();
        else if (_lastFolder is { } folder && Directory.Exists(folder))
        {
            ShowLocalFiles();
            RootPath.Value = folder;
        }
        else
            ShowPlaces();
    }

    // Shows the favorites, the shared media folders and the locations of this device.
    internal void ShowPlaces()
    {
        _lastFolder = null;
        ShowLocalFiles();
        ShowsPlaces.Value = true;
        IsHomeView.Value = true;
        _choseDevice = false;
    }

    // Whether there is anything for the page of the project, shown or not.
    internal bool HasMedia => MediaFileItems.Count > 0 || OtherUsedItems.Count > 0 || SceneItems.Count > 0;

    private void ChoosePage()
    {
        if (!_choosesPage || _disposed || _mediaSearcher.IsSearching.Value || !_isUseKnown) return;

        bool hasMedia = HasMedia;
        ShowsPlaces.Value = !hasMedia;
        _choosesPage = false;
        _choseDevice = !hasMedia;
    }

    internal void ShowProject(FileKind? kind)
    {
        SelectedKind.Value = kind;
        NavigateToHome();
    }

    // Goes to the folder that the open one is in, or to the places from the top.
    internal void NavigateUp()
    {
        if (Page.Value != FileBrowserPage.Folder) return;

        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(RootPath.Value)) is { Length: > 0 } parent)
            RootPath.Value = parent;
        else
            ShowPlaces();
    }

    private void SearchFolder()
    {
        if (_disposed) return;

        _folderSearchPending = false;
        if (!IsSearchingFolder)
        {
            _folderSearcher.Clear();
            return;
        }

        SearchWords words = SearchWords.Parse(SearchText.Value);
        // A folder is found by the name that it is shown with too.
        _folderSearcher.Search(
            RootPath.Value,
            entry => words.Match(entry.Name) || entry is DirectoryInfo && FolderNames.Find(entry.FullName) is { } shown && words.Match(shown),
            preserveExisting: true);
    }

    // The found files come from folders that are not watched, so what changes them says so.
    private void SearchFolderAgain()
    {
        if (IsSearchingFolder && !_folderSearchPending)
            SearchFolder();
    }

    private void QueueGroups()
    {
        if (_groupsQueued || _disposed) return;

        _groupsQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _groupsQueued = false;
            ChoosePage();
            UpdateGroups();
        });
    }

    internal void UpdateGroups()
    {
        if (_disposed) return;

        FileGroup[] groups = Page.Value switch
        {
            FileBrowserPage.Project => [.. CreateProjectGroups()],
            FileBrowserPage.Folder => [.. CreateFolderGroups()],
            _ => [],
        };
        bool searchesFolder = IsSearchingFolder;
        FileSearcher searcher = searchesFolder ? _folderSearcher : _mediaSearcher;
        bool usesSearcher = searchesFolder || Page.Value == FileBrowserPage.Project;
        IsListing.Value = usesSearcher && (searcher.IsSearching.Value || searchesFolder && _folderSearchPending);
        ListedLimit.Value = usesSearcher && searcher.IsLimited.Value ? searcher.MaxCount : null;
        if (groups.Length != Groups.Value.Count || !groups.Zip(Groups.Value).All(pair => pair.First.HasSameItems(pair.Second)))
            Groups.Value = groups;

        if (Page.Value is FileBrowserPage.Project or FileBrowserPage.Folder
            && (searchesFolder || ViewMode.Value != FileBrowserViewMode.Tree || Page.Value == FileBrowserPage.Project))
        {
            // Nothing is deleted or added that is out of sight.
            var shown = groups.SelectMany(group => group.Items).ToHashSet();
            for (int i = SelectedItems.Count - 1; i >= 0; i--)
            {
                if (!shown.Contains(SelectedItems[i]))
                    SelectedItems.RemoveAt(i);
            }
        }
    }

    private IEnumerable<FileGroup> CreateProjectGroups()
    {
        SearchWords words = SearchWords.Parse(SearchText.Value);
        IReadOnlyList<FileSystemItemViewModel> items = Sort(
            MediaFileItems.Concat(OtherUsedItems).Where(item => words.Match(item.FileName) && (!ShowsUnusedOnly.Value || !IsUsed(item)))
                // Which scenes are used in others is not looked for.
                .Concat(SceneItems.Where(item => words.Match(item.Name.Value) && !ShowsUnusedOnly.Value)),
            ProjectSort.Value);
        bool isRows = ViewMode.Value != FileBrowserViewMode.Icon;
        if (IsWide.Value)
        {
            FileKind? kind = SelectedKind.Value;
            if (kind != null)
                items = [.. items.Where(item => item.Kind == kind)];

            return items.Count > 0 ? [new FileGroup(null, isRows, items)] : [];
        }

        ILookup<FileKind?, FileSystemItemViewModel> byKind = items.ToLookup(item => item.Kind);
        return FileKinds.All
            .Where(kind => byKind.Contains(kind))
            .Select(kind => new FileGroup(FileKinds.GetDisplayName(kind), isRows, [.. byKind[kind]]));
    }

    private IEnumerable<FileGroup> CreateFolderGroups()
    {
        IEnumerable<FileSystemItemViewModel> listed = IsSearchingFolder ? _folderSearcher.Items : Items;
        FileSystemItemViewModel[] folders = [.. listed.Where(item => item.IsDirectory)];
        if (folders.Length > 0)
            yield return new FileGroup(null, true, folders, HasColumns: ViewMode.Value == FileBrowserViewMode.Icon);

        IReadOnlyList<FileSystemItemViewModel> files = Sort(listed.Where(item => !item.IsDirectory), FolderSort.Value);
        if (files.Count > 0)
            yield return new FileGroup(null, ViewMode.Value != FileBrowserViewMode.Icon, files);
    }

    private static IReadOnlyList<FileSystemItemViewModel> Sort(IEnumerable<FileSystemItemViewModel> items, FileBrowserSort sort)
    {
        // Numbers count as numbers, so that take 10 comes after take 2.
        var byName = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);
        IOrderedEnumerable<FileSystemItemViewModel> ordered = sort switch
        {
            FileBrowserSort.Added => items.OrderByDescending(item => item.Entry.AddedUtc),
            FileBrowserSort.Size => items.OrderByDescending(item => item.Entry.Size),
            _ => items.OrderBy(item => item.FileName, byName),
        };
        return [.. ordered.ThenBy(item => item.FileName, byName).ThenBy(item => item.FullPath, StringComparer.Ordinal)];
    }
}
