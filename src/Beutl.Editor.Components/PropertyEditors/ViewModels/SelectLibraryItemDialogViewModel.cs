using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Services;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Media.Decoding;
using Beutl.Services;
using DynamicData;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public class SelectLibraryItemDialogViewModel : SearchablePickerViewModel<LibraryItem>, ILibraryItemPickerViewModel
{
    private const string PinnedItemsKey = "LibraryService.PinnedItems";
    internal const string ShowTilesKey = "LibraryItemPicker.ShowTiles";
    private static readonly TimeSpan s_searchDelay = TimeSpan.FromMilliseconds(100);

    private readonly LibraryService _libraryService = null!;
    private readonly string _format;
    private readonly Type _baseType;
    private readonly Task<PinnableLibraryItem[]> _itemsTask;
    private readonly Dictionary<LibraryItem, LibraryEffectCategory?> _effectCategories = [];
    private readonly List<LibraryCategoryKey> _categoryKeys = [];
    private readonly ObservableCollection<string> _categories = [];
    private Task<PinnableLibraryItem[]>? _allItemsTask;
    private PinnableLibraryItem[] _allReferenceItems = [];
    private int _catalogVersion;
    private bool _updatingCategories;
    private string? _appliedReferenceSearchText;

    // `thumbnailContent` captures what the tiles show each type on: the object or edge the picked type is added to.
    // Without it, they show the samples.
    internal SelectLibraryItemDialogViewModel(
        Beutl.Media.FontManager fonts,
        LibraryService libraryService,
        string format,
        Type baseType,
        Func<CancellationToken, Task<LibraryThumbnailSubject?>>? thumbnailContent = null,
        DecoderRegistry? decoders = null
    )
        : this(fonts, libraryService, format, baseType, null, null, thumbnailContent, decoders) { }

    internal SelectLibraryItemDialogViewModel(
        Beutl.Media.FontManager fonts,
        LibraryService libraryService,
        string format,
        Type baseType,
        Task<PinnableLibraryItem[]>? itemsTask,
        Task<PinnableLibraryItem[]>? allItemsTask,
        Func<CancellationToken, Task<LibraryThumbnailSubject?>>? thumbnailContent = null,
        DecoderRegistry? decoders = null
    )
        : this(
            new SceneRenderServices(fonts, decoders),
            libraryService,
            format,
            baseType,
            itemsTask,
            allItemsTask,
            thumbnailContent
        ) { }

    // renderServices draws the tiles' thumbnails.
    internal SelectLibraryItemDialogViewModel(
        SceneRenderServices renderServices,
        LibraryService libraryService,
        string format,
        Type baseType,
        Task<PinnableLibraryItem[]>? itemsTask,
        Task<PinnableLibraryItem[]>? allItemsTask,
        Func<CancellationToken, Task<LibraryThumbnailSubject?>>? thumbnailContent
    )
        // A name whose type is not loaded here, such as one of an extension that is not installed, stays in the list
        // as it is: settings sync (#5190) shares the list, and dropping the name would unpin the item everywhere.
        : base(PinnedItemsKey, s_searchDelay, static name =>
            TypeFormat.ToType(name) is { } type ? TypeFormat.ToString(type) : name
        )
    {
        _libraryService = libraryService;
        _format = format;
        _baseType = baseType;
        _allItemsTask = allItemsTask;
        HasThumbnails = LibraryThumbnailRenderer.HasThumbnails(baseType);
        Thumbnails = HasThumbnails ? new LibraryThumbnailSet(renderServices, thumbnailContent) : null;
        ShowTiles.Value = Preferences.Default.Get(ShowTilesKey, true);
        ShowTiles.Skip(1).Subscribe(value => Preferences.Default.Set(ShowTilesKey, value));
        _effectCategories = LibraryEffectCategories.Collect(libraryService.Items, format);
        LibraryEffectCategory[] categories = _effectCategories
            .Values.OfType<LibraryEffectCategory>()
            .DistinctBy(category => category.Key)
            .ToArray();
        if (categories.Length > 0)
        {
            _categories = [Strings.AllEffectCategories, .. categories.Select(category => category.Title)];
            _categoryKeys.AddRange(categories.Select(category => category.Key));
            if (_effectCategories.ContainsValue(null))
            {
                _categoryKeys.Add(default);
                _categories.Add(Strings.Others);
            }

            SelectedCategoryIndex.Skip(1).Where(_ => !_updatingCategories).Subscribe(_ => RefreshCatalog());
        }

        IReadOnlyList<LibraryItem> registered = _libraryService.GetItemsFromFormat(_format);
        if (registered.Count == 0)
        {
            ShowAll.Value = true;
        }

        _itemsTask = itemsTask
            ?? Task.Run(() =>
            {
                try
                {
                    IsBusy.Value = true;
                    return _libraryService
                        .GetItemsFromFormat(_format)
                        .Select(i => new PinnableLibraryItem(i.DisplayName, false, i, i.Description))
                        .ToArray();
                }
                finally
                {
                    IsBusy.Value = false;
                }
            });
        ShowAll.Skip(1).Subscribe(_ => RefreshCatalog());
        RefreshCatalog();
    }

    // Lists only the given references, for picking the target of a presenter, so no types are looked up.
    internal SelectLibraryItemDialogViewModel(IReadOnlyList<TargetObjectInfo> targets)
        : base(null, s_searchDelay)
    {
        _format = string.Empty;
        _baseType = typeof(object);
        _itemsTask = Task.FromResult<PinnableLibraryItem[]>([]);
        ShowsOnlyReferences = true;

        InitializeReferences(targets);
    }

    // Whether the listed types have moving thumbnails, which the picker can show as tiles.
    public bool HasThumbnails { get; }

    // Whether the picker shows the items as tiles, remembered across pickers.
    public ReactiveProperty<bool> ShowTiles { get; } = new();

    public IReadOnlyList<string> Categories => _categories;

    public ReactiveProperty<int> SelectedCategoryIndex { get; } = new();

    public ReactiveProperty<bool> ShowAll { get; } = new();

    // Off for a picker whose items are all there are.
    public bool CanShowAll { get; init; } = true;

    public ReactiveProperty<bool> IsBusy { get; } = new();

    public ReactiveCollection<PinnableLibraryItem> ReferenceItems { get; } = [];

    public bool HasReferencesTab => !ShowsOnlyReferences && _allReferenceItems.Length > 0;

    // The references are shown alone, without the type list or the tab that switches to it.
    public bool ShowsOnlyReferences { get; }

    internal Task SearchTask { get; private set; } = Task.CompletedTask;

    protected override bool PinnedItemsFirst => true;

    protected override bool ManageSelection => false;

    protected override void OnSearchFlushed()
    {
        if (!string.Equals(SearchText.Value, _appliedReferenceSearchText, StringComparison.Ordinal))
            ProcessReferenceSearchText();
    }

    protected override Func<LibraryItem, int?>? Search(string searchText)
    {
        if (ShowsOnlyReferences || string.IsNullOrWhiteSpace(searchText))
            return null;

        Regex[] regexes = RegexHelper.CreateRegexes(searchText);
        return item =>
        {
            int score = LibraryItemViewModel.CreateFromLibraryItem(item).Match(regexes);
            return score > 0 ? score : null;
        };
    }

    public async Task SelectTypeAsync(Type? type)
    {
        if (type == null)
            return;

        if (!_libraryService.GetTypesFromFormat(_format).Contains(type))
            ShowAll.Value = true;

        await SearchTask;
        SelectedItem.Value = Items.FirstOrDefault(item => GetImplementationType((LibraryItem)item.UserData) == type);
    }

    public Task<PinnableLibraryItem[]> LoadAllItems()
    {
        return _allItemsTask ??= Task.Run(() =>
        {
            try
            {
                IsBusy.Value = true;
                LibraryItem[] formatItems = _libraryService.GetItemsFromFormat(_format).ToArray();
                var formatItemsByType = new Dictionary<Type, List<LibraryItem>>();
                foreach (LibraryItem item in formatItems)
                {
                    if (GetImplementationType(item) is { } registeredType)
                    {
                        if (!formatItemsByType.TryGetValue(registeredType, out List<LibraryItem>? items))
                        {
                            items = [];
                            formatItemsByType.Add(registeredType, items);
                        }

                        items.Add(item);
                    }
                }

                Type itemType = _baseType;
                Type[] availableTypes = AppDomain
                    .CurrentDomain.GetAssemblies()
                    .SelectMany(x => x.GetTypes())
                    .Where(x =>
                        x is { IsAbstract: false, IsPublic: true }
                        && x.IsAssignableTo(itemType)
                        && (x.IsValueType || x.GetConstructor(Type.EmptyTypes) != null)
                    )
                    .ToArray();

                var result = new List<PinnableLibraryItem>(availableTypes.Length + formatItems.Length);
                var seenTypes = new HashSet<Type>();
                foreach (Type type in availableTypes)
                {
                    seenTypes.Add(type);
                    if (formatItemsByType.TryGetValue(type, out List<LibraryItem>? registered))
                    {
                        foreach (LibraryItem registeredItem in registered)
                        {
                            result.Add(
                                new PinnableLibraryItem(
                                    registeredItem.DisplayName,
                                    false,
                                    registeredItem,
                                    registeredItem.Description
                                )
                            );
                        }
                    }
                    else
                    {
                        LibraryItem? item = _libraryService.FindItem(type);
                        // Keep the concrete type when the library entry binds it under a different format.
                        if (item == null || GetImplementationType(item) != type)
                        {
                            item = new SingleTypeLibraryItem(
                                _format,
                                type,
                                item?.DisplayName ?? TypeDisplayHelpers.GetLocalizedName(type),
                                item?.Description
                            );
                        }

                        result.Add(new PinnableLibraryItem(item.DisplayName, false, item, item.Description));
                    }
                }

                foreach ((Type type, List<LibraryItem> items) in formatItemsByType)
                {
                    if (!seenTypes.Add(type))
                        continue;

                    foreach (LibraryItem item in items)
                    {
                        result.Add(new PinnableLibraryItem(item.DisplayName, false, item, item.Description));
                    }
                }

                return result.ToArray();
            }
            finally
            {
                IsBusy.Value = false;
            }
        });
    }

    private Type? GetImplementationType(LibraryItem item)
    {
        return item switch
        {
            SingleTypeLibraryItem single => single.ImplementationType,
            MultipleTypeLibraryItem multi => multi.Types.GetValueOrDefault(_format),
            _ => null,
        };
    }

    private SearchablePickerEntry<LibraryItem> CreateEntry(PinnableLibraryItem item)
    {
        var libraryItem = (LibraryItem)item.UserData;
        Type? type = GetImplementationType(libraryItem);
        string? pinName = libraryItem switch
        {
            SingleTypeLibraryItem { Id: { } id } => id,
            _ => type == null ? null : TypeFormat.ToString(type),
        };
        return new SearchablePickerEntry<LibraryItem>(
            libraryItem,
            item.DisplayName,
            pinName,
            libraryItem,
            item.Description
        )
        {
            Thumbnail = type == null ? null : Thumbnails?.GetSource(libraryItem, type),
        };
    }

    // The tiles' thumbnails, while the picker is open.
    internal LibraryThumbnailSet? Thumbnails { get; }

    // Frees the thumbnails once the picker has closed.
    internal void ReleaseThumbnails()
    {
        Thumbnails?.Dispose();
    }

    public void InitializeReferences(IReadOnlyList<TargetObjectInfo> targets)
    {
        _allReferenceItems = targets.Select(t => new PinnableLibraryItem(t.DisplayName, false, t)).ToArray();
        ProcessReferenceSearchText();
    }

    private async void RefreshCatalog()
    {
        await (SearchTask = RefreshCatalogAsync());
    }

    private async Task RefreshCatalogAsync()
    {
        int version = Interlocked.Increment(ref _catalogVersion);
        SetEntries([]);
        var items = ShowAll.Value ? await LoadAllItems() : await _itemsTask;
        if (version != Volatile.Read(ref _catalogVersion))
            return;

        UpdateOtherCategory(items);

        IEnumerable<PinnableLibraryItem> matchingItems = items;
        int categoryIndex = SelectedCategoryIndex.Value;
        if (categoryIndex > 0 && categoryIndex < Categories.Count)
        {
            LibraryCategoryKey category = _categoryKeys[categoryIndex - 1];
            matchingItems = matchingItems.Where(item => GetEffectCategoryKey(item) == category);
        }

        // Apply the latest search text, including input received while the catalog was loading.
        SetEntries(matchingItems.Select(CreateEntry));
    }

    private LibraryCategoryKey GetEffectCategoryKey(PinnableLibraryItem item) =>
        _effectCategories.GetValueOrDefault((LibraryItem)item.UserData)?.Key ?? default;

    private void UpdateOtherCategory(PinnableLibraryItem[] items)
    {
        if (_categoryKeys.Count == 0)
            return;

        bool hasOthers = _categoryKeys[^1] == default;
        bool needsOthers = items.Any(item => GetEffectCategoryKey(item) == default);
        if (hasOthers == needsOthers)
            return;

        // The picker can change its selection during this update. The current search reads that selection below.
        _updatingCategories = true;
        try
        {
            if (needsOthers)
            {
                _categoryKeys.Add(default);
                _categories.Add(Strings.Others);
            }
            else
            {
                if (SelectedCategoryIndex.Value == _categories.Count - 1)
                    SelectedCategoryIndex.Value = 0;

                _categoryKeys.RemoveAt(_categoryKeys.Count - 1);
                _categories.RemoveAt(_categories.Count - 1);
            }
        }
        finally
        {
            _updatingCategories = false;
        }
    }

    private void ProcessReferenceSearchText()
    {
        ReferenceItems.ClearOnScheduler();
        _appliedReferenceSearchText = SearchText.Value;

        if (string.IsNullOrWhiteSpace(SearchText.Value))
        {
            ReferenceItems.AddRange(_allReferenceItems);
        }
        else
        {
            SearchWords words = SearchWords.Parse(SearchText.Value);
            var filtered = _allReferenceItems.Where(x => words.Match(x.DisplayName)).ToArray();

            ReferenceItems.AddRange(filtered);
        }
    }
}
