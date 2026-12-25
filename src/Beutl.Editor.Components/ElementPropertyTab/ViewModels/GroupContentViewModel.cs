using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// What is in the group that the panel shows: a row for each element, in the order of the timeline.
internal sealed class GroupContentViewModel : IDisposable
{
    // A group below which a whole video lies can hold hundreds of elements. Past these rows it shows the first few, so that
    // the sections below stay near.
    private const int MaxRows = 10;
    private const int FirstRows = 8;

    private readonly CompositeDisposable _disposables = [];
    private readonly IServiceProvider _services;
    private readonly Scene _scene;
    private readonly IElementGroupService _groups;
    private readonly ReactivePropertySlim<bool> _hasRoom = new();
    private bool _showsAll;
    private bool _isUpdateQueued;
    private bool _isDisposed;

    public GroupContentViewModel(Element element, Scene scene, IServiceProvider services)
    {
        Element = element;
        _scene = scene;
        _services = services;
        _groups = services.GetRequiredService<IElementGroupService>();
        IObservable<bool> canEdit = ElementEditability.Observe(element, scene);
        CanAdd = canEdit.CombineLatest(_hasRoom, (edit, room) => edit && room)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        // A lock changes what a group can do without changing the group.
        canEdit.Skip(1).Subscribe(_ => Invalidate()).AddTo(_disposables);
        _hasRoom.AddTo(_disposables);
        CountText.AddTo(_disposables);
        HiddenCount.AddTo(_disposables);
        CanUngroup.AddTo(_disposables);

        scene.GroupElementsChanged += OnGroupsChanged;
        scene.Edited += OnSceneEdited;
        Update();
    }

    public Element Element { get; }

    public CoreList<GroupMemberViewModel> Items { get; } = [];

    // How much is in the group, as its bar on the timeline says it.
    public ReactivePropertySlim<string?> CountText { get; } = new();

    // The elements that have no row until all are asked for.
    public ReactivePropertySlim<int> HiddenCount { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> CanAdd { get; }

    public ReactivePropertySlim<bool> CanUngroup { get; } = new();

    public void ShowAll()
    {
        _showsAll = true;
        Update();
    }

    // Selects the element, and shows it on the timeline.
    public void Select(Element element)
    {
        _services.GetService<IEditorSelection>()?.Select(element);
        _services.GetService<IEditorContext>()?.FindToolTab<TimelineTabViewModel>()
            ?.ScrollTo.Execute((element.Range, element.ZIndex.Value));
    }

    // Shows or hides the element, without selecting it.
    public void ToggleEnabled(GroupMemberViewModel member) => ElementVisibility.Set(member.Element, !member.IsEnabled.Value, _services);

    // Lists what the library has for the group: what its object works on, and sounds for one that shows something.
    public SelectLibraryItemDialogViewModel CreatePicker(SceneRenderServices renderServices)
    {
        const string Format = KnownLibraryItemFormats.EngineObject;
        var library = _services.GetRequiredService<LibraryService>();
        GroupElement? group = GroupElement.Of(Element);
        PinnableLibraryItem[] items =
        [
            .. library.GetItemsFromFormat(Format)
                .Where(item => item switch
                {
                    SingleTypeLibraryItem single => Takes(single.ImplementationType),
                    MultipleTypeLibraryItem multiple => Takes(multiple.Types[Format]),
                    _ => false,
                })
                .Select(item => new PinnableLibraryItem(item.DisplayName, false, item, item.Description))
        ];
        return new SelectLibraryItemDialogViewModel(
            renderServices, library, Format, typeof(EngineObject), Task.FromResult(items), allItemsTask: null, thumbnailContent: null)
        {
            CanShowAll = false,
        };

        bool Takes(Type type)
        {
            FlowInputKind kind = FlowInputDiagnostics.GetOutputKind(type);
            if (kind == FlowInputKind.Sound) kind |= FlowInputKind.Drawable;
            return kind == FlowInputKind.None || group?.Takes(kind) == true;
        }
    }

    // Puts something new from the library into the group, for as long as the group lasts.
    public Task AddAsync(Type type, string? libraryItemId)
    {
        if (_isDisposed || !CanAdd.Value) return Task.CompletedTask;

        ElementDescription description = LibraryElementDescription.Create(
            _services.GetRequiredService<LibraryService>(), libraryItemId, type, Element.Start.Value, Element.Length.Value,
            Element.ZIndex.Value);
        return ElementAdding.AddAsync(
            _services.GetRequiredService<IEditorContext>(),
            description with { Group = Element.Id.Value, TakesInNextLayer = false });
    }

    // Leaves what was in the group selected.
    public void Ungroup()
    {
        IReadOnlyList<Element> released = _groups.Ungroup(_scene, [Element]);
        if (released.Count > 0) _services.GetService<IEditorSelection>()?.SelectOnly(released);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _scene.GroupElementsChanged -= OnGroupsChanged;
        _scene.Edited -= OnSceneEdited;
        foreach (GroupMemberViewModel item in Items) item.Dispose();
        Items.Clear();
        _disposables.Dispose();
    }

    private void OnGroupsChanged(object? sender, EventArgs e) => Invalidate();

    private void OnSceneEdited(object? sender, EventArgs e)
    {
        if (GroupLayout.IsAffectedBy(sender)) Invalidate();
    }

    // One update after all the changes of an edit.
    private void Invalidate()
    {
        if (_isUpdateQueued || _isDisposed) return;

        _isUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isUpdateQueued = false;
            if (!_isDisposed) Update();
        }, DispatcherPriority.Render);
    }

    private void Update()
    {
        if (GroupElement.Of(Element) is not { } group) return;

        GroupContents contents = GroupContents.Read(_scene, group);
        CountText.Value = ElementKind.FormatCount(contents.Count, contents.IsEmpty);
        CanUngroup.Value = _groups.CanUngroup(_scene, [Element]);
        _hasRoom.Value = GroupRoom.CanMake(_scene, group);
        int shown = _showsAll || contents.Items.Count <= MaxRows ? contents.Items.Count : FirstRows;
        HiddenCount.Value = contents.Items.Count - shown;
        UpdateItems(contents.Items.Take(shown));
    }

    private void UpdateItems(IEnumerable<GroupContentItem> contents)
    {
        Dictionary<Element, GroupMemberViewModel> gone = Items.ToDictionary(item => item.Element);
        var items = new List<GroupMemberViewModel>();
        foreach ((Element element, int depth, int? count) in contents)
        {
            if (!gone.Remove(element, out GroupMemberViewModel? item)) item = new GroupMemberViewModel(element, _scene);
            item.Depth.Value = depth;
            item.CountText.Value = count is { } inside ? ElementKind.FormatCount(inside, isEmpty: inside == 0) : null;
            items.Add(item);
        }

        Items.Update(items);
        foreach (GroupMemberViewModel item in gone.Values) item.Dispose();
    }
}

// An element in the group that the panel shows.
internal sealed class GroupMemberViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];

    public GroupMemberViewModel(Element element, Scene scene)
    {
        Element = element;
        Name = element.Name.GetObservable()
            .CombineLatest(ElementKind.ObserveMainObject(element).Select(ElementKind.GetName), ElementKind.GetLabel)
            .ToReadOnlyReactivePropertySlim("")
            .AddTo(_disposables);
        Color = element.AccentColor.GetObservable()
            .Select(color => color.ToAvaColor())
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IsEnabled = ElementVisibility.Observe(element)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        CanEdit = ElementEditability.Observe(element, scene)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        CountText.AddTo(_disposables);
        Depth.AddTo(_disposables);
    }

    public Element Element { get; }

    public ReadOnlyReactivePropertySlim<string> Name { get; }

    // The color of the element on the timeline.
    public ReadOnlyReactivePropertySlim<Avalonia.Media.Color> Color { get; }

    public ReadOnlyReactivePropertySlim<bool> IsEnabled { get; }

    public ReadOnlyReactivePropertySlim<bool> CanEdit { get; }

    // How much is in the element when it is a group itself.
    public ReactivePropertySlim<string?> CountText { get; } = new();

    // How many groups of the shown one it is in.
    public ReactivePropertySlim<int> Depth { get; } = new();

    public void Dispose() => _disposables.Dispose();
}
