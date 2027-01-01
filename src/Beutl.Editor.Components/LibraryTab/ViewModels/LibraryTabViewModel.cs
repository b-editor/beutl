using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using Beutl.Animation.Easings;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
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

public sealed partial class LibraryTabViewModel : IDisposable, IToolContext
{
    private static readonly TimeSpan PreviewSettleTime = TimeSpan.FromMilliseconds(400);

    private readonly CompositeDisposable _disposables = [];
    private readonly LibraryPreviewCapture? _preview;
    private readonly LibraryService _libraryService;
    private readonly EditorConfig _configuration;
    private readonly IServiceProvider? _editor;
    private readonly LibraryPins _pins = new();
    private int _disposed;
    private int _refreshQueued;

    public LibraryTabViewModel(IServiceProvider editor)
        : this(editor.GetRequiredService<Beutl.Media.FontManager>(), editor.GetRequiredService<LibraryService>(), editor.GetRequiredService<GlobalConfiguration>().EditorConfig, editor)
    {
    }

    // The editor gives the thumbnails the frame its preview shows; without one they show the samples.
    public LibraryTabViewModel(Beutl.Media.FontManager fonts, LibraryService libraryService, EditorConfig configuration, IServiceProvider? editor = null)
    {
        _libraryService = libraryService;
        _configuration = configuration;
        _editor = editor;
        _preview = LibraryPreviewCapture.Create(editor);
        SceneRenderServices renderServices = editor?.GetService(typeof(SceneRenderServices)) as SceneRenderServices
            ?? new SceneRenderServices(fonts, ExtensionGuard.FindService<DecoderRegistry>(editor));
        Thumbnails = new LibraryThumbnailSet(renderServices, _preview == null ? null : _preview.CaptureAsync);
        _disposables.Add(Thumbnails);
        ObservePreview();

        Kinds =
        [
            new(LibraryKind.Elements, "Library", Strings.Library_Elements),
            new(LibraryKind.Effects, "Effects", GraphicsStrings.Effects),
            new(LibraryKind.Transitions, "Transitions", Strings.Library_Transitions),
            new(LibraryKind.Audio, "Audio", Strings.Audio),
            new(LibraryKind.Easings, "Easings", Strings.Easings),
            new(LibraryKind.Nodes, "Nodes", Strings.NodeGraph),
        ];

        // Subscribed before the items are read, so that nothing registered in between is missed.
        _libraryService.ItemsChanged += OnLibraryItemsChanged;
        _disposables.Add(Disposable.Create(() => _libraryService.ItemsChanged -= OnLibraryItemsChanged));
        GraphNodeRegistry.Changed += OnLibraryItemsChanged;
        _disposables.Add(Disposable.Create(() => GraphNodeRegistry.Changed -= OnLibraryItemsChanged));

        IList<GraphNodeRegistry.BaseRegistryItem> nodes = NodeMenuCatalog.GetItems(_libraryService);
        Nodes = new CoreList<LibraryItemViewModel>(nodes.Count);
        Nodes.AddRange(nodes.Select(x => LibraryItemViewModel.CreateFromGraphNodeRegistryItem(x)));

        ShowTiles = new ReactivePropertySlim<bool>(_pins.ShowTiles);
        UpdateKinds();

        _pins.Changed += OnPinsChanged;
        _disposables.Add(_pins);
        SearchText.Skip(1)
            .Select(text => text?.Trim() ?? string.Empty)
            .DistinctUntilChanged()
            .Subscribe(Search)
            .DisposeWith(_disposables);
        LibraryTabDisplayModes.CollectionChangedAsObservable()
            .Subscribe(_ => UpdateSearchResults())
            .DisposeWith(_disposables);
    }

    // The thumbnails take the preview's frame again once it has drawn a new one and stopped playing for a moment;
    // until then each keeps what it shows, and one off screen is drawn when it comes back. The frame the preview
    // draws when a page starts holding it is the one the thumbnails were first drawn on, so it is not taken again.
    private void ObservePreview()
    {
        if (_preview is not { } preview)
            return;

        IPreviewPlayer player = preview.Player;
        player.CleanPreviewImage
            .Skip(1)
            .Where(frame => frame != null)
            .Throttle(PreviewSettleTime)
            .ObserveOnUIDispatcher()
            .Where(frame => !player.IsPlaying.Value && preview.IsNew(frame!))
            .Subscribe(_ => Thumbnails.Refresh())
            .DisposeWith(_disposables);
    }

    /// <summary>
    /// Keeps the preview drawing the clean frame that the library shows effects and transitions on, until the returned
    /// handle is disposed. A page that shows them holds one while it is on screen.
    /// </summary>
    public IDisposable AcquirePreview()
    {
        return _preview?.Player.AcquireCleanPreview() ?? Disposable.Empty;
    }

    // The moving pictures of the entries; those of effects and transitions are on the frame the preview shows.
    internal LibraryThumbnailSet Thumbnails { get; }

    // The tabs, in their order.
    internal IReadOnlyList<LibraryKindViewModel> Kinds { get; }

    // Kept while the view is away, as when the tab is moved in the dock.
    internal ReactivePropertySlim<LibraryKind> SelectedKind { get; } = new();

    // The tree of the Nodes tab.
    public CoreList<LibraryItemViewModel> Nodes { get; }

    internal ReactivePropertySlim<string?> SearchText { get; } = new(string.Empty);

    // While something is searched for, the results take the place of the tabs.
    internal ReactivePropertySlim<bool> IsSearching { get; } = new();

    // What the search finds in every tab that is shown, with the kind that has the best match first.
    internal CoreList<LibrarySection> SearchResults { get; } = [];

    // Tiles with pictures, or rows. The pickers of the property panel follow it, and it them.
    internal ReactivePropertySlim<bool> ShowTiles { get; }

    public CoreDictionary<string, LibraryTabDisplayMode> LibraryTabDisplayModes
        => _configuration.LibraryTabDisplayModes;

    internal bool IsShown(LibraryKindViewModel kind)
        => LibraryTabDisplayModes.TryGetValue(kind.Id, out LibraryTabDisplayMode mode)
            ? mode == LibraryTabDisplayMode.Show
            : kind.Kind != LibraryKind.Nodes;

    internal void ToggleShowTiles() => _pins.SetShowTiles(!ShowTiles.Value);

    internal void SetPinned(LibraryEntryViewModel entry, bool isPinned) => _pins.SetPinned(entry.PinName, isPinned);

    // Settings sync brings pins without a notice, so they are read again when the library comes into view.
    internal void RefreshPins() => _pins.Refresh();

    private void OnPinsChanged()
    {
        ShowTiles.Value = _pins.ShowTiles;
        foreach (LibraryKindViewModel kind in Kinds)
            SetCategories(kind, [.. kind.Sections.Where(section => !section.IsPinned)]);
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

        // The registry hands out copies of its groups, so match them by ID or display name.
        SyncItems<GraphNodeRegistry.BaseRegistryItem>(Nodes, [.. NodeMenuCatalog.GetItems(_libraryService)], null,
            item => item is GraphNodeRegistry.GroupableRegistryItem group
                ? LibraryCategoryKey.Create(group.Id, group.DisplayName)
                : item,
            LibraryItemViewModel.CreateFromGraphNodeRegistryItem,
            item => (item as GraphNodeRegistry.GroupableRegistryItem)?.Items);
        UpdateKinds();
        Thumbnails.RetainItems(Kinds.SelectMany(kind => kind.Entries).Select(entry => entry.Item.Data).OfType<LibraryItem>());
        UpdateSearchResults();
    }

    private void UpdateKinds()
    {
        IReadOnlyList<LibraryItem> items = _libraryService.Items;
        var others = new LibraryEffectCategory(null, Strings.Others, null);
        foreach (LibraryKindViewModel kind in Kinds)
        {
            // Entries that stay are kept with their pictures, and sections that stay keep their views.
            var existing = new Dictionary<(object, Type), LibraryEntryViewModel>();
            foreach (LibraryEntryViewModel entry in kind.Entries)
                existing.TryAdd((KeyOf(entry.Item.Data, entry.Type, kind.Kind), entry.Type), entry);

            LibraryEntryViewModel Reuse(LibraryItem item, Type type, Func<LibraryEntryViewModel> create)
                => existing.TryGetValue((KeyOf(item, type, kind.Kind), type), out LibraryEntryViewModel? entry)
                   && entry.DisplayName == item.DisplayName
                    ? entry
                    : create();

            IEnumerable<LibrarySection> sections = kind.Kind switch
            {
                LibraryKind.Elements => LibraryElementCategories.Collect(items)
                    .Select(category => Section(category.Category, category.Items, item =>
                        (KnownLibraryItemFormats.EngineObject, LibraryElementCategories.FindType(item)!))),
                LibraryKind.Effects => [.. EffectSections(KnownLibraryItemFormats.FilterEffect), .. TransformSections()],
                LibraryKind.Transitions => EffectSections(KnownLibraryItemFormats.ClipTransition),
                LibraryKind.Audio => EffectSections(KnownLibraryItemFormats.AudioEffect),
                LibraryKind.Easings => EasingSections(),
                _ => [],
            };
            // What has no category comes last, after the transforms too.
            SetCategories(kind, [.. sections.OrderBy(section => section.Key == others.Key)]);

            LibrarySection Section(
                LibraryEffectCategory category, IReadOnlyList<LibraryItem> categoryItems, Func<LibraryItem, (string Format, Type Type)> typeOf)
            {
                string? description = string.IsNullOrEmpty(category.Description) ? null : category.Description;
                return new LibrarySection(category.Key, category.Title, description,
                    [.. categoryItems.Select(item =>
                    {
                        (string format, Type type) = typeOf(item);
                        return Reuse(item, type, () => new LibraryEntryViewModel(
                            kind.Kind,
                            LibraryItemViewModel.CreateFromLibraryItem(item, $"{kind.Title} / {category.Title}"),
                            format, type, Thumbnails));
                    })]);
            }

            IEnumerable<LibrarySection> EffectSections(string format)
            {
                Dictionary<LibraryItem, LibraryEffectCategory?> categories = LibraryEffectCategories.Collect(items, format);
                return _libraryService.GetItemsFromFormat(format)
                    .GroupBy(item => (categories.GetValueOrDefault(item) ?? others).Key)
                    .Select(group => Section(
                        categories.GetValueOrDefault(group.First()) ?? others, [.. group], item => (format, TypeOf(item, format))));
            }

            IEnumerable<LibrarySection> TransformSections()
            {
                IReadOnlyList<LibraryItem> transforms = _libraryService.GetItemsFromFormat(KnownLibraryItemFormats.Transform);
                if (transforms.Count > 0)
                {
                    yield return Section(
                        new LibraryEffectCategory(KnownLibraryGroupIds.Transform, GraphicsStrings.Transform, null),
                        transforms, item => (KnownLibraryItemFormats.Transform, TypeOf(item, KnownLibraryItemFormats.Transform)));
                }
            }

            IEnumerable<LibrarySection> EasingSections()
            {
                LibraryEntryViewModel[] easings =
                [
                    .. EasingItems.CreateLibraryItems(_libraryService)
                        .OrderBy(pair => (uint)Array.IndexOf(EasingFamilies.Basic, pair.Type))
                        .Select(pair => Reuse(pair.Item, pair.Type, () => new LibraryEntryViewModel(
                            kind.Kind, LibraryItemViewModel.CreateFromLibraryItem(pair.Item, kind.Title),
                            KnownLibraryItemFormats.Easing, pair.Type, null, pair.Preview))),
                ];
                if (easings.Length > 0)
                    yield return new LibrarySection(default, null, null, easings);
            }
        }
    }

    // An easing that is not registered gets a new item on every update, so its type identifies it.
    private static object KeyOf(object? item, Type type, LibraryKind kind)
        => kind == LibraryKind.Easings && item is not SingleTypeLibraryItem { IsConfigured: true } ? type : item ?? type;

    private static Type TypeOf(LibraryItem item, string format)
        => item is MultipleTypeLibraryItem multiple ? multiple.Types[format] : ((SingleTypeLibraryItem)item).ImplementationType;

    // The pinned entries come first, and are in their categories too.
    private void SetCategories(LibraryKindViewModel kind, LibrarySection[] categories)
        => SetSections(kind.Sections, [.. PinnedSection(categories), .. categories]);

    private IEnumerable<LibrarySection> PinnedSection(LibrarySection[] categories)
    {
        List<string> names = [.. _pins.Names];
        LibraryEntryViewModel[] entries = [.. categories.SelectMany(section => section.Items)];
        foreach (LibraryEntryViewModel entry in entries)
            entry.IsPinned.Value = names.Contains(entry.PinName);

        LibraryEntryViewModel[] pinned =
        [
            .. entries.Where(entry => entry.IsPinned.Value)
                .OrderBy(entry => names.IndexOf(entry.PinName)),
        ];
        if (pinned.Length > 0)
            yield return new LibrarySection(default, Strings.NewToolTab_Pinned, null, pinned) { IsPinned = true };
    }

    // Replaces only what differs, so that the views of the other sections stay as they are.
    private static void SetSections(CoreList<LibrarySection> sections, IReadOnlyList<LibrarySection> next)
    {
        LibrarySection[] kept = [.. next.Select(section => sections.FirstOrDefault(section.HasSameContent) ?? section)];
        for (int i = sections.Count - 1; i >= 0; i--)
        {
            if (!kept.Any(section => ReferenceEquals(section, sections[i])))
                sections.RemoveAt(i);
        }

        for (int i = 0; i < kept.Length; i++)
        {
            if (i < sections.Count && ReferenceEquals(sections[i], kept[i]))
                continue;

            int index = sections.IndexOf(kept[i]);
            if (index >= 0)
                sections.Move(index, i);
            else
                sections.Insert(i, kept[i]);
        }
    }

    private void Search(string text)
    {
        bool wasSearching = IsSearching.Value;
        UpdateSearchResults();
        IsSearching.Value = text.Length > 0;
        if (IsSearching.Value && !wasSearching)
            UsageTelemetry.Current?.Record("tool.command", "Library", "Search");
    }

    private void UpdateSearchResults()
    {
        string text = SearchText.Value?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            SearchResults.Clear();
            return;
        }

        Regex[] regexes = RegexHelper.CreateRegexes(text);
        var results = Kinds.Where(IsShown)
            .Select(kind => (Kind: kind, Matches: EntriesToSearch(kind)
                .Select(entry => (Entry: entry, Score: entry.Item.Match(regexes)))
                .Where(match => match.Score > 0)
                .OrderByDescending(match => match.Score)
                .ToArray()))
            .Where(result => result.Matches.Length > 0)
            .OrderByDescending(result => result.Matches[0].Score)
            .Select(result => new LibrarySection(
                new LibraryCategoryKey(result.Kind.Id, null), result.Kind.Title, null,
                [.. result.Matches.Select(match => match.Entry)]));
        SetSections(SearchResults, [.. results]);
    }

    // The nodes are a tree of their own, and become entries only for a search.
    private IEnumerable<LibraryEntryViewModel> EntriesToSearch(LibraryKindViewModel kind)
    {
        return kind.Kind == LibraryKind.Nodes ? Walk(Nodes) : kind.Entries;

        static IEnumerable<LibraryEntryViewModel> Walk(IEnumerable<LibraryItemViewModel> items)
        {
            foreach (LibraryItemViewModel item in items)
            {
                if (item.Data is GraphNodeRegistry.RegistryItem node)
                    yield return new LibraryEntryViewModel(LibraryKind.Nodes, item, KnownLibraryItemFormats.GraphNode, node.Type, null);

                foreach (LibraryEntryViewModel child in Walk(item.Children))
                    yield return child;
            }
        }
    }

    // Brings `viewModels` in line with `items`. The view models of the items that stay are kept, with their
    // children brought in line the same way, so that their nodes in the tree stay expanded.
    private static void SyncItems<T>(CoreList<LibraryItemViewModel> viewModels, IReadOnlyList<T> items,
        string? parentFullName, Func<T, object> getKey, Func<T, string?, LibraryItemViewModel> create,
        Func<T, IReadOnlyList<T>?> getChildren)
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _disposables.Dispose();
        Nodes.Clear();
        SearchResults.Clear();
        foreach (LibraryKindViewModel kind in Kinds)
            kind.Sections.Clear();
    }

    public void WriteToJson(JsonObject json)
    {
    }

    public void ReadFromJson(JsonObject json)
    {
    }

    public object? GetService(Type serviceType)
    {
        return serviceType == typeof(LibraryService) ? _libraryService : _editor?.GetService(serviceType);
    }

    public ToolTabExtension Extension => LibraryTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactiveProperty<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>(Strings.Library);
}
