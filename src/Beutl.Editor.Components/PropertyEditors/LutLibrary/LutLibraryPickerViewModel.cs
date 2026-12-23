using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.LutLibrary;

// Feeds the library item picker with the LUT files, where a pin is a favorite the library keeps. The file list loads in
// the background; thumbnails are asked for only by the tiles that show them.
internal sealed class LutLibraryPickerViewModel
    : SearchablePickerViewModel<string>, ILibraryItemPickerViewModel, ILutLibraryFolderPicker, IDisposable
{
    private static readonly TimeSpan s_searchDelay = TimeSpan.FromMilliseconds(100);
    private static readonly string[] s_noCategories = [];

    private readonly LutLibraryStore _store;
    private readonly ILutThumbnailSource _thumbnails;
    private readonly Func<Task<string?>>? _chooseFolder;
    private readonly Dictionary<string, LutLibraryThumbnailSource> _sources = new(LutLibraryStore.PathComparer);
    private readonly HashSet<string> _favorites = new(LutLibraryStore.PathComparer);
    private readonly CancellationTokenSource _thumbnailCancellation = new();
    private readonly Func<IReadOnlyList<LutLibraryFile>> _scan;
    private int _loadGeneration;
    private bool _disposed;

    public LutLibraryPickerViewModel(
        LutLibraryStore store,
        ILutThumbnailSource thumbnails,
        Func<Task<string?>>? chooseFolder = null)
        : this(store, thumbnails, chooseFolder, scan: null)
    {
    }

    // Tests pass a scan of their own to finish scans out of order.
    internal LutLibraryPickerViewModel(
        LutLibraryStore store,
        ILutThumbnailSource thumbnails,
        Func<Task<string?>>? chooseFolder,
        Func<IReadOnlyList<LutLibraryFile>>? scan)
        : base(pinnedItemsKey: null, s_searchDelay)
    {
        _store = store;
        _thumbnails = thumbnails;
        _chooseFolder = chooseFolder;
        _scan = scan ?? store.Scan;
        ShowTiles.Value = Preferences.Default.Get(SelectLibraryItemDialogViewModel.ShowTilesKey, true);
        ShowTiles.Skip(1)
            .Subscribe(value => Preferences.Default.Set(SelectLibraryItemDialogViewModel.ShowTilesKey, value));
    }

    public IReadOnlyList<string> Categories => s_noCategories;

    public ReactiveProperty<int> SelectedCategoryIndex { get; } = new();

    public ReactiveProperty<bool> ShowAll { get; } = new();

    public bool CanShowAll => false;

    public bool HasReferencesTab => false;

    public bool ShowsOnlyReferences => false;

    public ReactiveCollection<PinnableLibraryItem> ReferenceItems { get; } = [];

    public bool HasThumbnails => true;

    public ReactiveProperty<bool> ShowTiles { get; } = new();

    public ReactiveProperty<bool> IsBusy { get; } = new();

    protected override bool PinnedItemsFirst => true;

    public async Task LoadAsync()
    {
        if (_disposed)
            return;

        // A folder added while an earlier scan runs starts a newer one; only the newest scan's files may land,
        // whichever finishes last.
        int generation = ++_loadGeneration;
        IsBusy.Value = true;
        try
        {
            IReadOnlyList<LutLibraryFile> files = await Task.Run(_scan);
            if (_disposed || generation != _loadGeneration)
                return;

            _favorites.Clear();
            _favorites.UnionWith(files.Where(file => file.IsFavorite).Select(file => file.Path));
            SetEntries(files.Select(CreateEntry));

            // The files can arrive after the text was typed: a search confirms from what is shown.
            if (SelectedItem.Value == null && !string.IsNullOrWhiteSpace(SearchText.Value))
            {
                SelectedItem.Value = Items.FirstOrDefault();
            }
        }
        catch (Exception)
        {
            // The picker opens empty rather than failing when a folder cannot be read.
        }
        finally
        {
            if (!_disposed && generation == _loadGeneration)
                IsBusy.Value = false;
        }
    }

    public async Task AddFolderAsync()
    {
        if (_disposed || _chooseFolder is null)
            return;

        string? path;
        try
        {
            path = await _chooseFolder();
        }
        catch (Exception)
        {
            return;
        }

        if (path is null || !_store.AddFolder(path))
            return;

        // Rescan in place so the files under the new folder appear in the open picker.
        await LoadAsync();
    }

    // Closing the picker cancels thumbnail renders still waiting for a slot; started ones finish into the cache.
    public void CancelThumbnailWork()
    {
        if (!_thumbnailCancellation.IsCancellationRequested)
        {
            _thumbnailCancellation.Cancel();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelThumbnailWork();
    }

    protected override bool IsPinned(string pinName) => _favorites.Contains(pinName);

    protected override void SavePin(string pinName, bool pinned)
    {
        if (pinned)
            _favorites.Add(pinName);
        else
            _favorites.Remove(pinName);

        _store.SetFavorite(pinName, pinned);
    }

    // Every word has to be in the file's name or folder.
    protected override Func<string, int?>? Search(string searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText))
            return null;

        string[] words = searchText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return text => words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase)) ? 0 : null;
    }

    private SearchablePickerEntry<string> CreateEntry(LutLibraryFile file)
    {
        if (!_sources.TryGetValue(file.Path, out LutLibraryThumbnailSource? source))
        {
            source = new LutLibraryThumbnailSource(file.Path, _thumbnails, _thumbnailCancellation.Token);
            _sources[file.Path] = source;
        }

        string? folder = Path.GetDirectoryName(file.Path);
        return new SearchablePickerEntry<string>(
            new LutLibraryPickerItem(file.Path, file.IsError),
            Path.GetFileNameWithoutExtension(file.Path),
            file.Path,
            $"{file.Name} {folder}",
            file.IsError ? Strings.LutLibraryInvalidFile : folder ?? string.Empty)
        {
            Thumbnail = file.IsError ? null : source
        };
    }
}
