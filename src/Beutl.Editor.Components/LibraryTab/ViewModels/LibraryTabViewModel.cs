using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using Beutl.Animation.Easings;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;
using Beutl.NodeGraph;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.LibraryTab.ViewModels;

public sealed class LibraryTabViewModel : IDisposable, IToolContext
{
    private readonly CompositeDisposable _disposables = [];
    private readonly SemaphoreSlim _asyncLock = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly LibraryPreviewCapture? _preview;
    private readonly CancellationToken _lifetimeToken;
    private int _disposed;
    private int _searchVersion;
    private int _refreshQueued;
    private string? _query;

    private readonly LibraryService _libraryService;
    private readonly EditorConfig _configuration;
    private readonly IServiceProvider? _editor;

    public LibraryTabViewModel(IServiceProvider editor)
        : this(
            editor.GetRequiredService<Beutl.Media.FontManager>(),
            editor.GetRequiredService<LibraryService>(),
            editor.GetRequiredService<GlobalConfiguration>().EditorConfig,
            editor
        ) { }

    // The editor gives the gallery's thumbnails the frame its preview shows; without one they show the samples.
    public LibraryTabViewModel(
        Beutl.Media.FontManager fonts,
        LibraryService libraryService,
        EditorConfig configuration,
        IServiceProvider? editor = null
    )
    {
        _libraryService = libraryService;
        _configuration = configuration;
        _editor = editor;
        _lifetimeToken = _lifetimeCancellation.Token;
        _preview = LibraryPreviewCapture.Create(editor);
        SceneRenderServices renderServices =
            editor?.GetService(typeof(SceneRenderServices)) as SceneRenderServices
            ?? new SceneRenderServices(fonts, ExtensionGuard.FindService<DecoderRegistry>(editor));
        Thumbnails = new LibraryThumbnailSet(renderServices, _preview == null ? null : _preview.CaptureAsync);
        _disposables.Add(Thumbnails);
        ObservePreview();

        // Subscribed before the items are read, so that nothing registered in between is missed.
        _libraryService.ItemsChanged += OnLibraryItemsChanged;
        _disposables.Add(Disposable.Create(() => _libraryService.ItemsChanged -= OnLibraryItemsChanged));
        GraphNodeRegistry.Changed += OnLibraryItemsChanged;
        _disposables.Add(Disposable.Create(() => GraphNodeRegistry.Changed -= OnLibraryItemsChanged));

        IReadOnlyList<LibraryItem> libItems = _libraryService.Items;
        LibraryItems = new CoreList<LibraryItemViewModel>(libItems.Count);
        LibraryItems.AddRange(libItems.Select(x => LibraryItemViewModel.CreateFromLibraryItem(x)));

        IList<GraphNodeRegistry.BaseRegistryItem> nodes = NodeMenuCatalog.GetItems(_libraryService);
        Nodes = new CoreList<LibraryItemViewModel>(nodes.Count);
        Nodes.AddRange(nodes.Select(x => LibraryItemViewModel.CreateFromGraphNodeRegistryItem(x)));

        AllItems = new(CreateAllItems());
        UpdateGalleries(libItems);
        UpdateEasings();
    }

    // The thumbnails take the preview's frame again once it has drawn a new one and stopped playing for a moment;
    // until then each keeps what it shows, and one off screen is drawn when it comes back. The frame the preview
    // draws when a gallery starts holding it is the one the thumbnails were first drawn on, so it is not taken again.
    private void ObservePreview()
    {
        if (_preview is not { } preview)
            return;

        IPreviewPlayer player = preview.Player;
        player
            .CleanPreviewImage.Skip(1)
            .Where(frame => frame != null)
            .Throttle(PreviewSettleTime)
            .ObserveOnUIDispatcher()
            .Where(frame => !player.IsPlaying.Value && preview.IsNew(frame!))
            .Subscribe(_ => Thumbnails.Refresh())
            .DisposeWith(_disposables);
    }

    /// <summary>
    /// Keeps the preview drawing the clean frame the galleries show effects on, until the returned handle is disposed.
    /// A gallery holds one while it is on screen.
    /// </summary>
    public IDisposable AcquirePreview()
    {
        return _preview?.Player.AcquireCleanPreview() ?? Disposable.Empty;
    }

    private static readonly TimeSpan PreviewSettleTime = TimeSpan.FromMilliseconds(400);

    // The thumbnails of the galleries, on the frame the preview shows.
    internal LibraryThumbnailSet Thumbnails { get; }

    public ReactiveCollection<Easing> Easings { get; } = [];

    public CoreList<LibraryItemViewModel> LibraryItems { get; }

    public CoreList<LibraryItemViewModel> Nodes { get; }

    public CoreList<LibraryItemViewModel> AllItems { get; }

    // The effect and transition galleries by category; each keeps the library's order of its tiles.
    internal CoreList<LibraryGallerySection> EffectSections { get; } = [];

    internal CoreList<LibraryGallerySection> TransitionSections { get; } = [];

    public ReactiveCollection<LibraryItemViewModel> SearchResult { get; } = [];

    public int SelectedTab { get; set; } = 2;

    public CoreDictionary<string, LibraryTabDisplayMode> LibraryTabDisplayModes =>
        _configuration.LibraryTabDisplayModes;

    private List<LibraryItemViewModel> CreateAllItems(int capacity = 0)
    {
        var allItems = new List<LibraryItemViewModel>(capacity);
        AddAllItems(allItems, LibraryItems);
        AddAllItems(allItems, Nodes);
        return allItems;
    }

    private static void AddAllItems(List<LibraryItemViewModel> allItems, IEnumerable<LibraryItemViewModel> items)
    {
        foreach (LibraryItemViewModel innerItem in items)
        {
            allItems.Add(innerItem);
            AddAllItems(allItems, innerItem.Children);
        }
    }

    // Raised on the thread that registered or unregistered the items.
    private void OnLibraryItemsChanged(object? sender, EventArgs e)
    {
        // Coalesced, since an extension registers its items one at a time.
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(RefreshLibraryItems, DispatcherPriority.Background);
    }

    private void RefreshLibraryItems()
    {
        Volatile.Write(ref _refreshQueued, 0);
        if (Volatile.Read(ref _disposed) != 0)
            return;

        IReadOnlyList<LibraryItem> registeredItems = _libraryService.Items;
        SyncItems(
            LibraryItems,
            registeredItems,
            null,
            item => item,
            LibraryItemViewModel.CreateFromLibraryItem,
            item => (item as GroupLibraryItem)?.Items
        );
        // The registry hands out copies of its groups, so match them by ID or display name.
        SyncItems<GraphNodeRegistry.BaseRegistryItem>(
            Nodes,
            [.. NodeMenuCatalog.GetItems(_libraryService)],
            null,
            item =>
                item is GraphNodeRegistry.GroupableRegistryItem group
                    ? LibraryCategoryKey.Create(group.Id, group.DisplayName)
                    : item,
            LibraryItemViewModel.CreateFromGraphNodeRegistryItem,
            item => (item as GraphNodeRegistry.GroupableRegistryItem)?.Items
        );
        var retainedItems = new HashSet<LibraryItem>();
        CollectRetainedItems(LibraryItems, retainedItems);
        CollectRetainedItems(Nodes, retainedItems);
        AllItems.Replace(CreateAllItems(AllItems.Count));
        UpdateGalleries(registeredItems);
        UpdateEasings();
        Thumbnails.RetainItems(retainedItems);
        if (_query is { } query)
            _ = SearchCore(query, CancellationToken.None, recordUsage: false);
    }

    private static void CollectRetainedItems(IEnumerable<LibraryItemViewModel> items, HashSet<LibraryItem> retained)
    {
        foreach (LibraryItemViewModel item in items)
        {
            if (item.Data is LibraryItem libraryItem)
                retained.Add(libraryItem);
            CollectRetainedItems(item.Children, retained);
        }
    }

    private void UpdateEasings()
    {
        // Reuse previews for types that are still offered, including when unrelated library items change.
        int index = 0;
        foreach (Type type in EasingItems.GetLibraryTypes(_libraryService))
        {
            int existingIndex = index;
            while (existingIndex < Easings.Count && Easings[existingIndex].GetType() != type)
                existingIndex++;

            if (existingIndex == Easings.Count)
            {
                var item = EasingItems.TryCreateItem(type, EasingItems.FindTypeBasedItem(type, _libraryService));
                if (item == null)
                    continue;

                Easings.Insert(index, item.Preview);
            }
            else if (existingIndex != index)
            {
                Easings.Move(existingIndex, index);
            }

            index++;
        }

        while (Easings.Count > index)
            Easings.RemoveAt(Easings.Count - 1);
    }

    private void UpdateGalleries(IReadOnlyList<LibraryItem> registeredItems)
    {
        UpdateGallery(registeredItems, KnownLibraryItemFormats.FilterEffect, EffectSections);
        UpdateGallery(registeredItems, KnownLibraryItemFormats.ClipTransition, TransitionSections);
    }

    private void UpdateGallery(
        IReadOnlyList<LibraryItem> registeredItems,
        string format,
        CoreList<LibraryGallerySection> sections
    )
    {
        List<LibraryGalleryItemViewModel> tiles = LibraryGalleryItemViewModel.Collect(
            LibraryItems,
            format,
            Thumbnails,
            sections.SelectMany(section => section.Items)
        );
        var categories = LibraryEffectCategories.Collect(registeredItems, format);
        var groups = tiles
            .Select(tile => (Tile: tile, Category: categories.GetValueOrDefault((LibraryItem)tile.Item.Data!)))
            .GroupBy(item => item.Category?.Key ?? default)
            .OrderBy(group => group.Key == default);
        var nextSections = new List<LibraryGallerySection>();
        foreach (var group in groups)
        {
            LibraryEffectCategory? category = group.First().Category;
            string title = category?.Title ?? Strings.Others;
            string? description = category?.Description;
            if (string.IsNullOrEmpty(description))
                description = null;

            IEnumerable<LibraryGalleryItemViewModel> sectionTiles = group.Select(item => item.Tile);
            LibraryGallerySection? previous = sections.FirstOrDefault(section => section.Key == group.Key);
            nextSections.Add(
                previous != null
                && previous.Title == title
                && previous.Description == description
                && previous.Items.SequenceEqual(sectionTiles)
                    ? previous
                    : new LibraryGallerySection(group.Key, title, description, [.. sectionTiles])
            );
        }

        sections.Replace(nextSections);
    }

    // Brings `viewModels` in line with `items`. The view models of the items that stay are kept, with their
    // children brought in line the same way, so that their nodes in the tree stay expanded.
    private static void SyncItems<T>(
        CoreList<LibraryItemViewModel> viewModels,
        IReadOnlyList<T> items,
        string? parentFullName,
        Func<T, object> getKey,
        Func<T, string?, LibraryItemViewModel> create,
        Func<T, IReadOnlyList<T>?> getChildren
    )
    {
        var existing = new Dictionary<object, LibraryItemViewModel>();
        foreach (LibraryItemViewModel viewModel in viewModels)
        {
            existing[viewModel.Data ?? (object?)viewModel.NodeGroupKey ?? viewModel.DisplayName] = viewModel;
        }

        var next = new LibraryItemViewModel[items.Count];
        for (int i = 0; i < next.Length; i++)
        {
            T item = items[i];
            if (existing.TryGetValue(getKey(item), out LibraryItemViewModel? viewModel))
            {
                if (getChildren(item) is { } children)
                    SyncItems(viewModel.Children, children, viewModel.FullDisplayName, getKey, create, getChildren);
            }
            else
            {
                viewModel = create(item, parentFullName);
            }

            next[i] = viewModel;
        }

        for (int i = viewModels.Count - 1; i >= 0; i--)
        {
            if (Array.IndexOf(next, viewModels[i]) < 0)
                viewModels.RemoveAt(i);
        }

        // Registering appends and unregistering removes, so the view models that stay are already in order.
        for (int i = 0; i < next.Length; i++)
        {
            if (i == viewModels.Count || !ReferenceEquals(viewModels[i], next[i]))
                viewModels.Insert(i, next[i]);
        }
    }

    // The search box was emptied, so a library change no longer searches again.
    public void ClearSearch()
    {
        _query = null;
        // A search still running, such as one a library change started, must not fill the results again.
        Interlocked.Increment(ref _searchVersion);
        SearchResult.Clear();
    }

    public Task Search(string str, CancellationToken cancellationToken)
    {
        return SearchCore(str, cancellationToken, recordUsage: true);
    }

    // A search that only follows a library change is not a search by the user, so it records no usage.
    private async Task SearchCore(string str, CancellationToken cancellationToken, bool recordUsage)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        // Searched again when the library changes, so that the results show what is registered now.
        _query = str;

        UsageTelemetry? usage = UsageTelemetry.Current;
        long epoch = 0;
        bool collect = recordUsage && usage?.TryGetCollectionEpoch(out epoch) == true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        CancellationToken token = cancellation.Token;
        // Taken before waiting, so that a later search or a clear makes this one stale while it is still queued.
        int searchVersion = Interlocked.Increment(ref _searchVersion);
        try
        {
            await _asyncLock.WaitAsync(token);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            PublishSearchResult([], searchVersion, cancellationToken);
            LibraryItemViewModel[] items = AllItems.ToArray();
            LibraryItemViewModel[] results = await Task.Run(
                () =>
                {
                    var matches = new List<KeyValuePair<int, LibraryItemViewModel>>();
                    Regex[] regices = RegexHelper.CreateRegexes(str);
                    foreach (LibraryItemViewModel item in items)
                    {
                        token.ThrowIfCancellationRequested();
                        int score = item.Match(regices);
                        token.ThrowIfCancellationRequested();
                        if (score > 0)
                        {
                            matches.Add(new(score, item));
                        }
                    }

                    return matches.OrderByDescending(x => x.Key).Select(x => x.Value).ToArray();
                },
                token
            );
            token.ThrowIfCancellationRequested();
            PublishSearchResult(results, searchVersion, cancellationToken);
            if (collect)
                usage!.Record("tool.command", "Library", "Search", epoch: epoch);
        }
        catch (OperationCanceledException)
        {
            PublishSearchResult([], searchVersion, CancellationToken.None);
        }
        finally
        {
            _asyncLock.Release();
        }
    }

    private void PublishSearchResult(
        IReadOnlyList<LibraryItemViewModel> results,
        int searchVersion,
        CancellationToken cancellationToken
    )
    {
        void Publish()
        {
            if (IsStale())
                return;

            SearchResult.Clear();
            foreach (LibraryItemViewModel item in results)
            {
                if (IsStale())
                    return;

                SearchResult.Add(item);
            }
        }

        bool IsStale()
        {
            return Volatile.Read(ref _disposed) != 0
                || cancellationToken.IsCancellationRequested
                || searchVersion != Volatile.Read(ref _searchVersion);
        }

        if (Dispatcher.UIThread.CheckAccess())
            Publish();
        else
            Dispatcher.UIThread.Post(Publish);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
        _disposables.Dispose();
        Easings.Clear();
        LibraryItems.Clear();
        Nodes.Clear();
        AllItems.Clear();
        EffectSections.Clear();
        TransitionSections.Clear();
        SearchResult.Clear();
    }

    public void WriteToJson(JsonObject json) { }

    public void ReadFromJson(JsonObject json) { }

    public object? GetService(Type serviceType)
    {
        return serviceType == typeof(LibraryService) ? _libraryService : _editor?.GetService(serviceType);
    }

    public ToolTabExtension Extension => LibraryTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactiveProperty<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>(Strings.Library);
}
