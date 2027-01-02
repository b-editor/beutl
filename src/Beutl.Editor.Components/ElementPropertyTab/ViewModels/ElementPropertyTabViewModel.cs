using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Reactive;
using System.Text.Json.Nodes;

using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Services;

using Microsoft.Extensions.DependencyInjection;

using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

public sealed class ElementPropertyTabViewModel : IPinnableToolContext, IPropertyLinkSelectionHost
{
    private const string PinnedElementJsonKey = "pinnedElementId";
    private const string ShowsAllPropertiesJsonKey = "showsAllProperties";
    // A range selection changes the selection with each pointer move; the view of several elements waits for it to settle.
    private static readonly TimeSpan s_multipleSelectionDelay = TimeSpan.FromMilliseconds(100);
    private static readonly StringComparer s_pathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
    private const string MissingViewStateSentinel = "";
    // In-memory cache of element property view-state JSON so switching elements avoids synchronous disk I/O.
    private static readonly ConcurrentDictionary<string, string> s_viewStateCache = new(s_pathComparer);
    private static readonly ConcurrentDictionary<string, string> s_pendingWrites = new(s_pathComparer);
    private static readonly ConcurrentDictionary<string, object> s_pathWriteLocks = new(s_pathComparer);
    private static int s_writeScheduled;
    private readonly CompositeDisposable _disposables = [];
    private readonly ToolTabPin _pin;
    private readonly IEditorSelection? _selection;
    private readonly IPropertyLinkSelection? _linkSelection;
    private IEditorContext _editorContext;
    private IDisposable? _disposable1;
    private Element? _oldElement;
    // The element whose view state the shown items keep; none for the copy of several, whose rows differ from each one's.
    private Element? _stateOwner;
    private ScenePanelViewModel? _scenePanel;
    private bool _isDisposed;

    public ElementPropertyTabViewModel(IEditorContext editorContext)
    {
        _editorContext = editorContext;
        HasSeveralObjects = Items.CollectionChangedAsObservable()
            .Select(_ => Items.Count == 0
                ? Observable.Return(false)
                : Items.Select(item => item.IsInPanel).CombineLatest(shown => shown.Count(isShown => isShown) > 1))
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        SearchText = SearchInput.Select(input => input?.Trim() ?? "")
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);
        IsNothingFound = SearchText
            .CombineLatest(Items.CollectionChangedAsObservable().Select(_ => 0).StartWith(0), (text, _) => text)
            .Select(text => text.Length > 0 && Items.All(item => item.FindRows(text).Count == 0))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        // A pin keeps one element, so there is nothing to pin while the tab shows several.
        _pin = new ToolTabPin(Element.CombineLatest(MultipleElements, (element, multiple) => element != null && multiple == null));

        DisplayedElement = MultipleElements
            .Select(multiple => multiple?.Copy ?? (IObservable<Element?>)Element)
            .Switch()
            .DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        ScenePanel = DisplayedElement.Select(element => element is null ? GetScenePanel() : null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        EditNote = MultipleElements
            .Select(multiple => multiple is null
                ? Observable.Return<string?>(null)
                : multiple.LockedNote.CombineLatest(multiple.NothingInCommonNote, JoinNotes))
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        CanEdit = DisplayedElement.Select(element => element is null
                ? Observable.Return(false)
                : ElementEditability.Observe(element, editorContext.GetService<Scene>()))
            .Switch()
            .ToReadOnlyReactivePropertySlim();

        Header = _pin.IsPinned
            .CombineLatest(Element, (pinned, element) => pinned ? element : null)
            .Select(ToolTabHeaderHelper.ObserveElementLabel)
            .Switch()
            .Select(label => ToolTabHeaderHelper.Compose(Strings.Properties, label))
            .ToReadOnlyReactivePropertySlim(Strings.Properties)
            .DisposeWith(_disposables)!;

        Items.CollectionChangedAsObservable()
            .Select(_ => Items.Select(item => item.IsShown).CombineLatest())
            .Switch()
            .Subscribe(_ =>
            {
                var last = Items.LastOrDefault(item => item.IsShown.Value);
                foreach (var item in Items)
                    item.IsLastShown.Value = item == last;
            })
            .DisposeWith(_disposables);
        Items.CollectionChangedAsObservable()
            .Select(_ => Items.Select(item => item.IsInPanel).CombineLatest())
            .Switch()
            .Subscribe(_ =>
            {
                var first = Items.FirstOrDefault(item => item.IsInPanel.Value);
                foreach (var item in Items)
                    item.IsFirstInPanel.Value = item == first;
            })
            .DisposeWith(_disposables);

        SelectionTitle = MultipleElements
            .Select(multiple => multiple is null
                ? null
                : string.Format(CultureInfo.CurrentCulture, Strings.PropertyPanel_SelectedCount, multiple.Elements.Count))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        SelectionNames = MultipleElements
            .Select(multiple => multiple is null
                ? null
                : string.Join(", ", multiple.Elements.Select(element => ToolTabHeaderHelper.ElementLabel(element.Name.Value, element))))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        AllPropertiesTitle = Element.Select(ToolTabHeaderHelper.ObserveElementLabel)
            .Switch()
            .CombineLatest(SelectionTitle, (label, selection) => selection ?? label)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Element.Subscribe(OnElementChanged).DisposeWith(_disposables);
        DisplayedElement.Subscribe(OnDisplayedElementChanged).DisposeWith(_disposables);

        _selection = editorContext.GetService<IEditorSelection>();
        _linkSelection = editorContext.GetService<IPropertyLinkSelection>();
        if (_selection != null)
        {
            IObservable<Unit> selectionChanges = _selection.SelectedElements.CollectionChangedAsObservable()
                .Select(_ => Unit.Default)
                .Merge(_selection.SelectedObject.Skip(1).Select(_ => Unit.Default))
                .Merge(_pin.IsPinned.Skip(1).Select(_ => Unit.Default));
            // Leaving the view of several elements does not wait, so a click on one element shows it at once.
            selectionChanges
                .Where(_ => MultipleElements.Value != null && !ShowsMultipleElements)
                .Subscribe(_ => UpdateMultipleElements())
                .DisposeWith(_disposables);
            selectionChanges
                .Throttle(s_multipleSelectionDelay)
                .ObserveOnUIDispatcher()
                .Subscribe(_ => UpdateMultipleElements())
                .DisposeWith(_disposables);
            UpdateMultipleElements();
        }

        // An edit, an undo or a lock can change the objects of the elements, or what of them can be written.
        editorContext.GetService<HistoryManager>()?.StateChanged
            .ObserveOnUIDispatcher()
            .Subscribe(_ => MultipleElements.Value?.Refresh())
            .DisposeWith(_disposables);
    }

    /// <summary>
    /// Finds the tab to show <paramref name="element"/> in: the one already showing it, else an unpinned one.
    /// </summary>
    public static ElementPropertyTabViewModel? FindReusable(IEditorContext editorContext, Element element)
    {
        return ToolTabReuse.Find<ElementPropertyTabViewModel>(
            editorContext,
            t => t.Element.Value == element,
            t => t.Element.Value is null,
            retargetAnyOpen: true);
    }

    private void OnElementChanged(Element? element)
    {
        if (_oldElement != null)
        {
            _oldElement.DetachedFromHierarchy -= OnElementDetached;
        }
        _oldElement = element;

        if (element != null)
        {
            element.DetachedFromHierarchy += OnElementDetached;
        }
    }

    // Made once, as the rows of the scene's inputs each have an editor.
    private ScenePanelViewModel? GetScenePanel()
    {
        if (_scenePanel is null && !_isDisposed && _editorContext.GetService<Scene>() is { } scene)
            _scenePanel = new ScenePanelViewModel(_editorContext, scene, DisplayedElement.Select(element => element is null));
        return _scenePanel;
    }

    // The items follow the element shown: the selected one, or the copy that stands for several.
    private void OnDisplayedElementChanged(Element? element)
    {
        if (_stateOwner != null)
        {
            SaveState(_stateOwner);
        }
        _stateOwner = MultipleElements.Value is { } multiple && ReferenceEquals(element, multiple.Copy.Value)
            ? null
            : element;

        _disposable1?.Dispose();
        _disposable1 = null;
        ElementHeadViewModel? previousHead = Head.Value;
        Head.Value = _stateOwner is null ? null : new ElementHeadViewModel(_stateOwner, this);
        previousHead?.Dispose();
        ClearItems();
        if (element != null)
        {
            EngineObjectPropertyViewModel[] newItems = [.. CreateItems(element.Objects)];
            if (_stateOwner != null)
                RestoreState(_stateOwner, newItems);

            ShowGroup(newItems);
            Items.AddRange(newItems);
            _disposable1 = new CompositeDisposable(
                element.Objects.CollectionChangedAsObservable().Subscribe(OnObjectsChanged),
                Observable.FromEventPattern(h => element.Edited += h, h => element.Edited -= h).Subscribe(_ => ShowGroup(Items)));
        }
        else
        {
            ShowGroup([]);
        }
    }

    // A group has the list of its content in place of the portals that bring it in. An edit can make the element a group,
    // or no longer one.
    private void ShowGroup(IReadOnlyCollection<EngineObjectPropertyViewModel> items)
    {
        GroupElement? group = DisplayedElement.Value is { } element ? GroupElement.Of(element) : null;
        foreach (EngineObjectPropertyViewModel item in items)
            item.IsAside.Value = ElementKind.IsAside(DisplayedElement.Value!, group, item.Model);

        // What several elements hold is not listed.
        Element? shown = group is null ? null : _stateOwner;
        GroupContentViewModel? current = GroupContent.Value;
        if (current?.Element == shown) return;

        GroupContent.Value = shown is not null && _editorContext.GetService<Scene>() is { } scene
            ? new GroupContentViewModel(shown, scene, this)
            : null;
        current?.Dispose();
    }

    // A removed element leaves the tab empty, which also releases the pin.
    private void OnElementDetached(object? sender, HierarchyAttachmentEventArgs e)
    {
        Element.Value = null;
    }

    // Puts something new from the library on the timeline, as an element holds one object that it is about: in the group that
    // the panel shows, or beside the shown element for as long as that lasts.
    internal async Task AddElementAsync(Type type, string? libraryItemId)
    {
        if (GroupContent.Value is { } group)
        {
            await group.AddAsync(type, libraryItemId);
        }
        else if (DisplayedElement.Value is { } element && _editorContext.GetService<Scene>() is { } scene)
        {
            await ElementAdding.AddAndSelectAsync(_editorContext, PlayheadPlacement.SkipLockedLayers(LibraryElementDescription.Create(
                _editorContext.GetRequiredService<LibraryService>(), libraryItemId, type, element.Start.Value, element.Length.Value,
                PlayheadPlacement.FindLayer(scene, element.Range))));
        }
    }

    // Shows the selected elements together while there are several, or the one element again.
    internal void UpdateMultipleElements()
    {
        if (_isDisposed) return;

        MultiElementEditSession? current = MultipleElements.Value;
        if (GetMultipleSelection() is not { } elements)
        {
            MultipleElements.Value = null;
            current?.Dispose();
        }
        else if (current != null && current.Elements.SequenceEqual(elements))
        {
            current.Refresh();
        }
        else
        {
            MultipleElements.Value = new MultiElementEditSession(elements, _editorContext);
            current?.Dispose();
        }
    }

    private bool ShowsMultipleElements => _selection is { SelectedElements.Count: > 1 } && !IsPinned.Value;

    // The selected elements when there are several to show: first the one the selection last moved to, whose values the
    // view shows, then the others in timeline order.
    private Element[]? GetMultipleSelection()
    {
        if (!ShowsMultipleElements) return null;

        ICoreList<Element> selected = _selection!.SelectedElements;
        Element[] ordered = [.. selected.OrderBy(element => element.Start.Value).ThenBy(element => element.ZIndex.Value)];
        Element first = _selection.SelectedObject.Value is Element selectedObject && selected.Contains(selectedObject)
            ? selectedObject
            : ordered[0];
        return [first, .. ordered.Where(element => element != first)];
    }

    private void OnObjectsChanged(NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                Items.InsertRange(e.NewStartingIndex, CreateItems(e.NewItems!.Cast<EngineObject>()));
                break;

            case NotifyCollectionChangedAction.Move:
                int newIndex = e.NewStartingIndex;
                if (newIndex > e.OldStartingIndex)
                {
                    newIndex += e.OldItems!.Count;
                }

                Items.MoveRange(e.OldStartingIndex, e.OldItems!.Count, newIndex);
                break;

            case NotifyCollectionChangedAction.Replace:
                RemoveItems(e.OldStartingIndex, e.OldItems!.Count);
                newIndex = e.NewStartingIndex;
                if (newIndex > e.OldStartingIndex)
                {
                    newIndex -= e.OldItems!.Count;
                }

                Items.InsertRange(newIndex, CreateItems(e.NewItems!.Cast<EngineObject>()));
                break;

            case NotifyCollectionChangedAction.Remove:
                RemoveItems(e.OldStartingIndex, e.OldItems!.Count);
                break;

            case NotifyCollectionChangedAction.Reset:
                ClearItems();
                break;
        }

        ShowGroup(Items);
    }

    private IEnumerable<EngineObjectPropertyViewModel> CreateItems(IEnumerable<EngineObject> objects)
    {
        return objects.Select(x => new EngineObjectPropertyViewModel(x, this));
    }

    private void RemoveItems(int index, int count)
    {
        foreach (EngineObjectPropertyViewModel item in Items.AsSpan().Slice(index, count))
        {
            item.Dispose();
        }
        Items.RemoveRange(index, count);
    }

    public IReadOnlyReactiveProperty<string> Header { get; }

    public ReactiveProperty<Element?> Element { get; } = new();

    // The selected elements while there are several and the tab is not pinned, which it edits together.
    public ReactivePropertySlim<MultiElementEditSession?> MultipleElements { get; } = new();

    // Says what an edit of the selected elements leaves out: the locked ones, or all of them when they share nothing. Null
    // while it leaves out nothing.
    public IReadOnlyReactiveProperty<string?> EditNote { get; }

    // What the items show: Element, or the copy that stands for the selected elements.
    public ReadOnlyReactivePropertySlim<Element?> DisplayedElement { get; }

    public ReadOnlyReactivePropertySlim<bool> CanEdit { get; }

    public CoreList<EngineObjectPropertyViewModel> Items { get; } = [];

    // Whether the panel has a part for each of several objects.
    public ReadOnlyReactivePropertySlim<bool> HasSeveralObjects { get; }

    // What is in the element while the panel shows one group.
    internal ReactivePropertySlim<GroupContentViewModel?> GroupContent { get; } = new();

    // The settings of the scene, while the tab shows no element.
    internal ReadOnlyReactivePropertySlim<ScenePanelViewModel?> ScenePanel { get; }

    // The first line of the panel while it shows one element.
    internal ReactivePropertySlim<ElementHeadViewModel?> Head { get; } = new();

    // The first line of the panel while it shows several elements: how many, and their names.
    public ReadOnlyReactivePropertySlim<string?> SelectionTitle { get; }

    public ReadOnlyReactivePropertySlim<string?> SelectionNames { get; }

    // What the list of all properties belongs to.
    public ReadOnlyReactivePropertySlim<string?> AllPropertiesTitle { get; }

    // Whether the tab lists every property of the element, instead of showing the panel.
    public ReactivePropertySlim<bool> ShowsAllProperties { get; } = new();

    // What the user types to search that list.
    public ReactivePropertySlim<string?> SearchInput { get; } = new("");

    // The part of a name that the rows of that list have to hold; empty for all of them.
    public ReadOnlyReactivePropertySlim<string> SearchText { get; }

    public ReadOnlyReactivePropertySlim<bool> IsNothingFound { get; }

    public ToolTabExtension Extension => ElementPropertyTabExtension.Instance;

    IPropertyLinkSelection? IPropertyLinkSelectionHost.LinkSelection => _linkSelection;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    public IReactiveProperty<bool> IsPinned => _pin.IsPinned;

    public IReadOnlyReactiveProperty<bool> HasTarget => _pin.HasTarget;

    // Asks the view to scroll an object (and, when known, one of its properties) into view and
    // flash it.
    public ReactiveCommand<(EngineObjectPropertyViewModel Item, IPropertyEditorContext? Property)> RevealRequested { get; } = new();

    // Expands and reveals the editor showing `target`, an object inside the shown element.
    // Returns false when the target is the element itself or not shown here.
    public bool Reveal(CoreObject target, string? propertyName)
    {
        foreach (EngineObjectPropertyViewModel item in Items)
        {
            if (!IsWithin(target, item.Model))
                continue;

            if (!ShowsAllProperties.Value)
            {
                IPropertyEditorContext? field = item.IsAside.Value ? null : item.Fields.Find(target, propertyName);
                if (field is not null || (ReferenceEquals(target, item.Model) && propertyName is null && !item.IsAside.Value))
                {
                    RevealRequested.Execute((item, field));
                    return true;
                }

                // Only the list has what the panel does not show.
                ShowsAllProperties.Value = true;
            }

            // A search that hides the row ends.
            if (item.FindPropertyEditor(target, propertyName, item.FindRows(SearchText.Value)) is null) SearchInput.Value = "";
            item.IsExpanded.Value = true;
            RevealRequested.Execute((item, item.FindPropertyEditor(target, propertyName)));
            return true;
        }

        return false;
    }

    // The editor that Reveal shows, or null when the shown element does not hold the target.
    internal IPropertyEditorContext? FindEditor(CoreObject target, string propertyName)
        => Items.FirstOrDefault(item => IsWithin(target, item.Model)) is not { } holder ? null
            : (ShowsAllProperties.Value ? null : holder.Fields.Find(target, propertyName)) ?? holder.FindPropertyEditor(target, propertyName);

    internal static bool IsWithin(CoreObject target, IHierarchical root)
    {
        return (target as IHierarchical)?.EnumerateAncestors<IHierarchical>().Any(h => ReferenceEquals(h, root)) == true;
    }

    public void Dispose()
    {
        if (_stateOwner != null)
        {
            SaveState(_stateOwner, flush: true);
            _stateOwner = null;
        }
        FlushAllPendingWrites();
        _isDisposed = true;
        Element.Value = null;
        _disposables.Dispose();
        _disposable1?.Dispose();
        _scenePanel?.Dispose();
        // While the tab shows several elements, Element going null leaves the copy displayed, so its items stay.
        ClearItems();
        Head.Value?.Dispose();
        Head.Value = null;
        GroupContent.Value?.Dispose();
        GroupContent.Value = null;
        MultipleElements.Value?.Dispose();
        MultipleElements.Value = null;

        CanEdit.Dispose();
        _pin.Dispose();
        MultipleElements.Dispose();
        RevealRequested.Dispose();
        Element.Dispose();
        _editorContext = null!;
    }

    private static string? JoinNotes(string? locked, string? nothingInCommon)
        => locked is null || nothingInCommon is null ? locked ?? nothingInCommon : $"{locked}\n{nothingInCommon}";

    private static string ViewStateFile(Element element)
    {
        string viewStateDir = EditorConstants.GetViewStateDirectoryPath(element.Uri!);
        string name = Path.GetFileNameWithoutExtension(element.Uri!.LocalPath);
        return Path.Combine(viewStateDir, $"{name}.property.config");
    }

    private void SaveState(Element element, bool flush = false)
    {
        string viewStateFile = ViewStateFile(element);
        var json = new JsonArray();
        foreach (EngineObjectPropertyViewModel item in Items)
        {
            json.Add(item.SaveState());
        }

        string serialized = json.ToJsonString();
        s_viewStateCache[viewStateFile] = serialized;
        s_pendingWrites[viewStateFile] = serialized;

        if (flush)
        {
            FlushPath(viewStateFile);
        }
        else if (Interlocked.CompareExchange(ref s_writeScheduled, 1, 0) == 0)
        {
            _ = Task.Run(FlushPendingWrites);
        }
    }

    private static void FlushAllPendingWrites()
    {
        foreach (string path in s_pendingWrites.Keys)
        {
            FlushPath(path);
        }
    }

    private static bool FlushPath(string viewStateFile)
    {
        object pathLock = s_pathWriteLocks.GetOrAdd(viewStateFile, static _ => new object());
        lock (pathLock)
        {
            if (!s_pendingWrites.TryGetValue(viewStateFile, out string? content))
                return false;

            if (!WriteViewStateFileAtomic(viewStateFile, content))
                return false;

            // Only clear the queue entry if no newer snapshot arrived while writing.
            s_pendingWrites.TryRemove(new KeyValuePair<string, string>(viewStateFile, content));
            return true;
        }
    }

    private static void FlushPendingWrites()
    {
        try
        {
            while (true)
            {
                bool attempted = false;
                bool progressed = false;
                foreach (string path in s_pendingWrites.Keys)
                {
                    attempted = true;
                    if (FlushPath(path))
                    {
                        progressed = true;
                    }
                }

                Interlocked.Exchange(ref s_writeScheduled, 0);
                if (s_pendingWrites.IsEmpty)
                    break;
                if (attempted && !progressed)
                    break;

                if (Interlocked.CompareExchange(ref s_writeScheduled, 1, 0) != 0)
                    break;
            }
        }
        catch
        {
            Interlocked.Exchange(ref s_writeScheduled, 0);
        }
    }

    private static bool WriteViewStateFileAtomic(string viewStateFile, string serialized)
    {
        string? tempFile = null;
        try
        {
            if (Path.GetDirectoryName(viewStateFile) is { Length: > 0 } dir)
                Directory.CreateDirectory(dir);
            tempFile = $"{viewStateFile}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempFile, serialized);
            File.Move(tempFile, viewStateFile, overwrite: true);
            tempFile = null;
            return true;
        }
        catch
        {
            if (tempFile is not null)
            {
                try { File.Delete(tempFile); }
                catch { }
            }
            return false;
        }
    }

    private static void RestoreState(Element element, IReadOnlyList<EngineObjectPropertyViewModel> items)
    {
        string viewStateFile = ViewStateFile(element);

        if (!s_viewStateCache.TryGetValue(viewStateFile, out string? cached))
        {
            cached = MissingViewStateSentinel;
            if (File.Exists(viewStateFile))
            {
                try
                {
                    cached = File.ReadAllText(viewStateFile);
                }
                catch
                {
                    cached = MissingViewStateSentinel;
                }
            }
            s_viewStateCache[viewStateFile] = cached;
        }

        if (cached.Length == 0) return;

        JsonNode? json;
        try
        {
            json = JsonNode.Parse(cached);
        }
        catch
        {
            return;
        }

        if (json is JsonArray array)
        {
            int count = Math.Min(array.Count, items.Count);
            for (int i = 0; i < count; i++)
            {
                if (array[i] is { } item)
                {
                    items[i].RestoreState(item);
                }
            }
        }
    }

    private void ClearItems()
    {
        foreach (EngineObjectPropertyViewModel item in Items.AsSpan())
        {
            item.Dispose();
        }
        Items.Clear();
    }

    public void ReadFromJson(JsonObject json)
    {
        // Who works in the list of all properties finds it again.
        if (json.TryGetPropertyValueAsJsonValue(ShowsAllPropertiesJsonKey, out bool showsAll))
            ShowsAllProperties.Value = showsAll;

        // A pinned tab comes back on its element, or unpinned when that element is gone.
        if (ToolTabPin.WasPinned(json)
            && json.TryGetPropertyValueAsJsonValue(PinnedElementJsonKey, out Guid id)
            && _editorContext.GetService<Scene>()?.FindById(id) is Element element)
        {
            Element.Value = element;
            _pin.IsPinned.Value = true;
        }
        else if (_stateOwner != null)
        {
            RestoreState(_stateOwner, Items);
        }
    }

    public void WriteToJson(JsonObject json)
    {
        if (_stateOwner != null)
        {
            SaveState(_stateOwner, flush: true);
        }

        json[ShowsAllPropertiesJsonKey] = ShowsAllProperties.Value;
        _pin.WriteToJson(json);
        if (IsPinned.Value && Element.Value is { } element)
            json[PinnedElementJsonKey] = element.Id.Value;
        else
            json.Remove(PinnedElementJsonKey);
    }

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(Element))
            return DisplayedElement.Value;
        if (serviceType == typeof(IPropertyEditorMirror))
            return MultipleElements.Value?.Mirror;
        if (serviceType == typeof(MultiElementEditSession))
            return MultipleElements.Value;
        if (serviceType == typeof(ElementTimeLineViewModel))
            return Head.Value?.TimeLine;
        if (serviceType == typeof(ElementPropertyTabViewModel))
            return this;

        return _editorContext.GetService(serviceType);
    }
}
