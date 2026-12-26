using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.GraphEditorTab.ViewModels;

public sealed record GraphEditorItemViewModel(string Name, IKeyFrameAnimation Object)
{
    internal EngineObject? AnimationOwner { get; init; }
}

public sealed partial class GraphEditorTabViewModel : IToolContext
{
    private readonly IEditorContext _editorContext;
    private readonly IEditorClock _clock;
    private readonly CompositeDisposable _disposables = [];
    private readonly CompositeDisposable _animationDisposables = [];
    private GraphEditorViewModel? _activeGraph;
    private bool _disposed;

    public GraphEditorTabViewModel(IEditorContext editorContext)
    {
        _editorContext = editorContext;
        _clock = editorContext.GetRequiredService<IEditorClock>();
        Element
            .Subscribe(element =>
            {
                if (element != null)
                    Input.Value = null;
            })
            .DisposeWith(_disposables);
        Input
            .Subscribe(input =>
            {
                if (input != null)
                    Element.Value = null;
            })
            .DisposeWith(_disposables);

        IObservable<Hierarchical?> shown = Element.CombineLatest(Input, (_, _) => Shown).DistinctUntilChanged();
        shown
            .CombineWithPrevious()
            .Subscribe(v =>
            {
                if (v.OldValue is { } old)
                    old.DetachedFromHierarchy -= OnElementDetached;
                if (v.NewValue is { } @new)
                    @new.DetachedFromHierarchy += OnElementDetached;
                if (v.OldValue is INotifyEdited oldEdited)
                    oldEdited.Edited -= OnElementEdited;
                if (v.NewValue is INotifyEdited newEdited)
                    newEdited.Edited += OnElementEdited;
            })
            .DisposeWith(_disposables);

        SelectedAnimation = SelectedItem
            .CombineLatest(shown)
            .Select(t =>
            {
                if (t.First == null || t.Second == null)
                    return null;

                return new GraphEditorViewModel(
                    _editorContext,
                    t.First.Object,
                    t.Second as Element,
                    t.First.AnimationOwner
                );
            })
            .Do(graph =>
            {
                var previous = _activeGraph;
                _activeGraph = graph;
                if (previous != null)
                {
                    // Stop pending clipboard edits immediately; bindings can release the old graph later.
                    previous.DeactivateClipboardContext();
                    Dispatcher.UIThread.Post(previous.Dispose);
                }
            })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Header = shown
            .Select(target =>
                target switch
                {
                    Element element => ToolTabHeaderHelper.ObserveElementLabel(element),
                    SceneInput input => input.Name.GetObservable(),
                    _ => Observable.ReturnThenNever(string.Empty),
                }
            )
            .Switch()
            .CombineLatest(SelectedItem, (label, item) => (label, property: item?.Name))
            .Select(t =>
                (t.label, t.property) switch
                {
                    // The row of an input has the input's name.
                    ({ Length: > 0 } e, { Length: > 0 } p) when p != e => ToolTabHeaderHelper.Compose(e, p),
                    ({ Length: > 0 } e, _) => ToolTabHeaderHelper.Compose(Strings.GraphEditor, e),
                    (_, { Length: > 0 } p) => ToolTabHeaderHelper.Compose(Strings.GraphEditor, p),
                    _ => Strings.GraphEditor,
                }
            )
            .ToReadOnlyReactivePropertySlim(Strings.GraphEditor)
            .DisposeWith(_disposables)!;

        SelectedTreeItem
            .Subscribe(item =>
            {
                if (!_synchronizingTree)
                    SelectTreeItem(item);
            })
            .DisposeWith(_disposables);
        shown.Subscribe(_ => Refresh()).DisposeWith(_disposables);
        Input
            .Select(input =>
                input is null
                    ? Observable.Empty<int>()
                    : input
                        .Name.GetObservable()
                        .Skip(1)
                        .Select(_ => 0)
                        .Merge(input.PropertyNames.CollectionChangedAsObservable().Select(_ => 0))
            )
            .Switch()
            .Subscribe(_ => Refresh())
            .DisposeWith(_disposables);
        shown
            .Select(target =>
                (target?.FindHierarchicalParent<Scene>() ?? _editorContext.GetService<Scene>())
                    ?.FrameRate.GetObservable()
                    .Skip(1)
                ?? Observable.Empty<Rational>()
            )
            .Switch()
            .Subscribe(_ => UpdateKeyFrameStates())
            .DisposeWith(_disposables);
        _clock.CurrentTime.Subscribe(_ => UpdateKeyFrameStates()).DisposeWith(_disposables);
    }

    public IReadOnlyReactiveProperty<string> Header { get; }

    public ToolTabExtension Extension => GraphEditorTabExtension.Instance;

    public ReadOnlyReactivePropertySlim<GraphEditorViewModel?> SelectedAnimation { get; }

    public ReactivePropertySlim<GraphEditorItemViewModel?> SelectedItem { get; } = new();

    public ReactiveProperty<Element?> Element { get; } = new();

    // The input whose value the tab shows in place of an element. Setting one of the two clears the other.
    internal ReactivePropertySlim<SceneInput?> Input { get; } = new();

    private Hierarchical? Shown => (Hierarchical?)Element.Value ?? Input.Value;

    public CoreList<GraphEditorItemViewModel> Items { get; } = [];

    public IReactiveProperty<bool> IsSelected { get; } = new ReactiveProperty<bool>();

    public void Dispose()
    {
        _disposed = true;
        if (Shown is { } shown)
            shown.DetachedFromHierarchy -= OnElementDetached;
        if (Shown is INotifyEdited edited)
            edited.Edited -= OnElementEdited;
        _animationDisposables.Dispose();
        _pairDisposables.Dispose();
        _observedPairs.Clear();
        _disposables.Dispose();
        _activeGraph?.Dispose();
        foreach (var item in _treeCache.Values)
            item.Dispose();
        _treeCache.Clear();
        SelectedTreeItem.Dispose();
    }

    public object? GetService(Type serviceType)
    {
        return null;
    }

    public void Refresh()
    {
        if (!_disposed)
            RefreshTree();
    }

    private void OnElementDetached(object? sender, HierarchyAttachmentEventArgs e)
    {
        if (_disposed)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                _editorContext.CloseToolTab(this);
        });
    }

    private void OnAnimationDetached(object? sender, HierarchyAttachmentEventArgs e)
    {
        ScheduleRefresh();
    }

    /// <summary>
    /// Finds a matching or idle graph-editor tab for <paramref name="animation"/>.
    /// </summary>
    /// <remarks>
    /// Occupied tabs are not retargeted; callers create a new tab when needed.
    /// </remarks>
    public static GraphEditorTabViewModel? FindReusable(
        IEditorContext editorContext,
        Element? element,
        IKeyFrameAnimation? animation
    ) => FindReusable(editorContext, (Hierarchical?)element, animation);

    // For an element or an input.
    internal static GraphEditorTabViewModel? FindReusable(
        IEditorContext editorContext,
        Hierarchical? shown,
        IKeyFrameAnimation? animation
    )
    {
        return ToolTabReuse.Find<GraphEditorTabViewModel>(
            editorContext,
            t => t.Shown == shown && t.SelectedItem.Value?.Object == animation,
            t => t.Shown is null,
            retargetAnyOpen: false
        );
    }

    public void Select(IKeyFrameAnimation? animation)
    {
        if (animation == null)
        {
            SelectedTreeItem.Value = null;
            SelectedItem.Value = null;
        }
        else
        {
            Refresh();
            var item = _treeCache.Values.FirstOrDefault(i => i.PropertyItem == null && i.Animation == animation);
            if (item != null)
            {
                ExpandAncestors(item);
                SelectedTreeItem.Value = item;
                SelectTreeItem(item);
            }
        }
    }

    public void ReadFromJson(JsonObject json)
    {
        try
        {
            var scene = _editorContext.GetRequiredService<Scene>();
            if (
                json.TryGetPropertyValueAsJsonValue("elementId", out Guid elmId) && scene.FindById(elmId) is Element elm
            )
            {
                Element.Value = elm;
                RestoreSelection(json);
            }
            else if (
                json.TryGetPropertyValueAsJsonValue("inputId", out Guid inputId)
                && scene.Inputs.FirstOrDefault(input => input.Id.Value == inputId) is { } input
            )
            {
                Input.Value = input;
                RestoreSelection(json);
            }
        }
        catch { }
    }

    private void RestoreSelection(JsonObject json)
    {
        if (
            json.TryGetPropertyValueAsJsonValue("propertyPath", out string? path)
            && path != null
            && _treeCache.TryGetValue(path, out var item)
        )
        {
            ExpandAncestors(item);
            SelectedTreeItem.Value = item;
            SelectTreeItem(item);
        }
        else if (json.TryGetPropertyValueAsJsonValue("animationId", out Guid anmId))
        {
            Select(Items.FirstOrDefault(i => i.Object.Id.Value == anmId)?.Object);
        }
    }

    public void WriteToJson(JsonObject json)
    {
        if (Element.Value is { } element)
            json["elementId"] = element.Id.Value;
        else
            json.Remove("elementId");
        if (Input.Value is { } input)
            json["inputId"] = input.Id.Value;
        else
            json.Remove("inputId");
        if (SelectedAnimation.Value is { Animation: ICoreObject { Id.Value: var anmId } })
            json["animationId"] = anmId;
        else
            json.Remove("animationId");
        if (SelectedTreeItem.Value is { } item)
            json["propertyPath"] = item.Key;
        else
            json.Remove("propertyPath");
    }
}
