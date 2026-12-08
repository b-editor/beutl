using System.Collections;
using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Api.Services;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Generative;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using FluentAvalonia.UI.Media;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.NodeGraphTab.ViewModels;

public sealed partial class GraphNodeViewModel : IDisposable, IJsonSerializable, IPropertyEditorContextVisitor, IServiceProvider, IPropertyEditorControlHost
{
    private readonly CompositeDisposable _disposables = [];
    private readonly string _defaultName;
    private readonly FilterEffect? _editingStage;
    private readonly Dictionary<INestedInputPort, InputPortViewModel> _nestedItems = new();
    private bool _synchronizingNestedItems;

    public GraphNodeViewModel(GraphNode node, NodeGraphViewModel nodeGraphViewModel)
    {
        GraphNode = node;
        _editingStage = ((IHierarchical)node).HierarchicalChildren.OfType<FilterEffect>()
            .FirstOrDefault(static effect => effect is IEditingStageProvider);
        EditorContext = nodeGraphViewModel.EditorContext;
        ShowDialogAsync = dialog => dialog.ShowForEditorAsync(EditorContext);
        NodeGraphViewModel = nodeGraphViewModel;
        if (node is GenerativeNode generative)
            generative.LoadActivePreview(ExtensionGuard.FindService<DecoderRegistry>(EditorContext));
        Type nodeType = node.GetType();
        if (GraphNodeRegistry.FindItem(nodeType) is { } regItem)
        {
            _defaultName = regItem.DisplayName;

            var color = new Color2(regItem.AccentColor.ToAvaColor());
            Color = new ImmutableLinearGradientBrush(
                [
                    new ImmutableGradientStop(0, color.WithAlphaf(0.9f)),
                    new ImmutableGradientStop(1, color.WithAlphaf(0.8f))
                ],
                startPoint: RelativePoint.TopLeft,
                endPoint: RelativePoint.BottomRight);
        }
        else
        {
            _defaultName = IsFallback ? FallbackHelper.GetTypeName(node) : nodeType.Name;
            Color = Brushes.Transparent;
        }

        CanEdit = IsReadOnly ? new ReactivePropertySlim<bool>(false) : nodeGraphViewModel.CanEdit;

        NodeName = node.Name.GetObservable()
            .Select(x => string.IsNullOrWhiteSpace(x) ? _defaultName : x)
            .ToReadOnlyReactiveProperty()
            .DisposeWith(_disposables)!;

        IsExpanded = node.IsExpanded.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        IsExpanded.Where(_ => CanEdit.Value).Subscribe(v => GraphNode.IsExpanded.Value = v)
            .DisposeWith(_disposables);

        Position = node.Position.GetObservable()
            .Select(x => new Point(x.X, x.Y))
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        ResetSize = new ReactiveCommand(node.EditorSize.GetObservable()
                .CombineLatest(CanEdit, (size, editable) => editable && size != default))
            .DisposeWith(_disposables);
        ResetSize.Subscribe(() =>
        {
            if (!CanEdit.Value || node.EditorSize.Value == default) return;
            void Reset() => node.EditorSize.Value = default;
            if (EditorContext.GetService<HistoryManager>() is { } history)
                history.ExecuteInTransaction(Reset, CommandNames.ResetNodeSize);
            else
                Reset();
        });

        // Removing what could not be loaded repairs a recovery-protected clip, so it stays allowed there.
        Delete = new ReactiveCommand(IsReadOnly
                ? Observable.ReturnThenNever(false)
                : ElementEditability.ObserveRepair(node.FindHierarchicalParent<Element>(), node))
            .DisposeWith(_disposables);
        Delete.Subscribe(() =>
        {
            if (IsReadOnly) return;
            GraphModel? tree = GraphNode.FindHierarchicalParent<GraphModel>();
            if (tree != null)
            {
                EditorContext.GetRequiredService<INodeGraphMutationService>()
                    .RemoveNode(tree, GraphNode);
            }
        });

        GraphNode.NestedInputPortsChanged += OnNestedInputPortsChanged;
        SynchronizeNestedItems();
        InitItems();
    }

    public GraphNode GraphNode { get; }

    public IEditorContext EditorContext { get; }

    public NodeGraphViewModel NodeGraphViewModel { get; }

    public double EditorWidth => GraphNode.EditorWidth;

    public ReadOnlyReactiveProperty<string> NodeName { get; }

    public IBrush Color { get; }

    public ReactiveProperty<bool> IsSelected { get; } = new();

    public bool IsFallback => GraphNode is IFallback;

    // A fallback that saves the JSON it was read from as it is would not keep an edit.
    public bool IsReadOnly => GraphNode is IFallback fallback && !fallback.SavesItsMembers();

    // False for a read-only node and while the clip holding the graph cannot be edited.
    public IReadOnlyReactiveProperty<bool> CanEdit { get; }

    public string ActualTypeName => FallbackHelper.GetTypeName(GraphNode);

    public string? FallbackMessage => IsFallback ? FallbackHelper.GetFallbackMessage(GraphNode) : null;

    public ReactiveProperty<Point> Position { get; }

    public ReactiveProperty<bool> IsExpanded { get; }

    public ReactiveCommand Delete { get; }

    public ReactiveCommand ResetSize { get; }

    public bool IsGenerative => GraphNode is GenerativeNode;

    public bool IsGroup => GraphNode is GroupNode;

    public bool HasEditingStage => _editingStage is not null;

    internal void EditInFrame()
    {
        if (CanEdit.Value && _editingStage is { } effect)
            EditorContext.GetService<IEditorSelection>()?.Select(effect);
    }

    /// <summary>Saves this group as a template that any graph can add.</summary>
    public Beutl.NodeGraph.Nodes.Group.GroupNodeTemplate? SaveAsTemplate(string name)
    {
        if (GraphNode is not GroupNode group)
            return null;

        Beutl.NodeGraph.Nodes.Group.GroupNodeTemplate? saved = null;
        try
        {
            saved = NodeGraphViewModel.Templates.Save(group, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        NodeGraphViewModel.GenerativeError.Value = saved is null ? NodeGraphStrings.Template_SaveFailed : null;
        return saved;
    }

    /// <summary>Shows the compare dialog; replaced in tests.</summary>
    internal Func<FluentAvalonia.UI.Controls.FAContentDialog, Task<FluentAvalonia.UI.Controls.FAContentDialogResult>> ShowDialogAsync { get; set; }

    public CoreList<NodeMemberViewModel> Items { get; } = [];

    public CoreList<InputPortViewModel> NestedItems { get; } = [];

    public IEnumerable<NodeMemberViewModel> EnumerateMembers() => Items.Concat<NodeMemberViewModel>(NestedItems);

    private void OnNestedInputPortsChanged(object? sender, EventArgs e) => SynchronizeNestedItems();

    private void SynchronizeNestedItems()
    {
        if (_synchronizingNestedItems) return;
        _synchronizingNestedItems = true;
        try
        {
            var ports = GraphNode.NestedInputPorts;
            var current = ports.ToHashSet();
            var removed = new List<InputPortViewModel>();
            foreach (var (port, item) in _nestedItems)
            {
                if (!current.Contains(port)) removed.Add(item);
            }
            foreach (InputPortViewModel item in removed)
            {
                _nestedItems.Remove((INestedInputPort)item.Model!);
                item.Dispose();
            }
            NestedItems.RemoveAll(removed);
            var added = new List<InputPortViewModel>();
            foreach (INestedInputPort port in ports)
            {
                if (_nestedItems.ContainsKey(port)) continue;
                var item = new InputPortViewModel(port, null, this);
                _nestedItems.Add(port, item);
                added.Add(item);
            }
            NestedItems.AddRange(added);
        }
        finally
        {
            _synchronizingNestedItems = false;
        }
    }

    public Control WrapEditor(IPropertyEditorContext context, Control editor)
        => WrapEditor(context, editor, null, null);

    public IPropertyEditorControlHost CreateChildHost(IPropertyAdapter property)
        => new NodePropertyEditorHost(this,
            GraphNode.Items.FirstOrDefault(item => ReferenceEquals(item.Property, property)), property);

    internal Control WrapEditor(IPropertyEditorContext context, Control editor, INodeMember? root, IReadOnlyList<string>? path)
    {
        // Node presentation also applies to properties that cannot expose an input port.
        // Normal property-panel minimum widths would clip indented node editors.
        editor.MinWidth = 0;
        if (editor is Beutl.Controls.PropertyEditors.PropertyEditor propertyEditor)
            propertyEditor.EditorStyle = Beutl.Controls.PropertyEditors.PropertyEditorStyle.Compact;

        if (root == null || path == null || path.Count == 0
            || context is not IServiceProvider services
            || services.GetService(typeof(IPropertyAdapter)) is not IPropertyAdapter adapter
            || adapter.GetEngineProperty() is not { } property) return editor;
        InputPortViewModel? port = NestedItems.FirstOrDefault(p =>
            p.Model is INestedInputPort nested && nested.RootMember.Id == root.Id.Value
            && nested.PropertyPath.SequenceEqual(path)
            && ReferenceEquals(nested.Property?.GetEngineProperty(), property));
        if (port == null) return editor;
        editor.DataContext = context;
        return new NodePortView { ProvidedEditor = editor, DataContext = port };
    }

    public void Dispose()
    {
        GraphNode.NestedInputPortsChanged -= OnNestedInputPortsChanged;
        foreach (InputPortViewModel item in NestedItems) item.Dispose();
        NestedItems.Clear();
        _nestedItems.Clear();
        GraphNode.Items.CollectionChanged -= OnItemsCollectionChanged;
        foreach (NodeMemberViewModel item in Items)
        {
            item.Dispose();
        }

        Items.Clear();
        _disposables.Dispose();
    }

    private void InitItems()
    {
        foreach (INodeMember item in GraphNode.Items)
        {
            Items.Add(CreateNodeMemberViewModel(item));
        }

        GraphNode.Items.CollectionChanged += OnItemsCollectionChanged;
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        void Add(int index, IList items)
        {
            foreach (INodeMember item in items)
            {
                Items.Insert(index++, CreateNodeMemberViewModel(item));
            }
        }

        void Remove(int index, IList items)
        {
            for (int i = 0; i < items.Count; ++i)
            {
                Items[index + i].Dispose();
            }

            Items.RemoveRange(index, items.Count);
        }

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                Add(e.NewStartingIndex, e.NewItems!);
                break;

            case NotifyCollectionChangedAction.Move:
            case NotifyCollectionChangedAction.Replace:
                Remove(e.OldStartingIndex, e.OldItems!);
                Add(e.NewStartingIndex, e.NewItems!);
                break;

            case NotifyCollectionChangedAction.Remove:
                Remove(e.OldStartingIndex, e.OldItems!);
                break;

            case NotifyCollectionChangedAction.Reset:
                foreach (NodeMemberViewModel item in Items)
                {
                    item.Dispose();
                }

                Items.Clear();
                break;
        }
    }

    private NodeMemberViewModel CreateNodeMemberViewModel(INodeMember item)
    {
        IPropertyEditorFactory factory = EditorContext.GetRequiredService<IPropertyEditorFactory>();
        IPropertyEditorContext? context = item.Property is { } aproperty ? factory.CreateNodeEditor(aproperty) : null;

        context?.Accept(this);
        return CreateNodeMemberViewModelCore(item, context);
    }

    private NodeMemberViewModel CreateNodeMemberViewModelCore(INodeMember nodeMember,
        IPropertyEditorContext? propertyEditorContext)
    {
        return nodeMember switch
        {
            INodeMonitor monitor => new NodeMonitorViewModel(monitor, propertyEditorContext, this),
            IOutputPort outputPort => new OutputPortViewModel(outputPort, propertyEditorContext, this),
            IInputPort inputPort => new InputPortViewModel(inputPort, propertyEditorContext, this),
            INodePort nodePort => new NodePortViewModel(nodePort, propertyEditorContext, this),
            _ => new NodeMemberViewModel(nodeMember, propertyEditorContext, this),
        };
    }

    public void UpdatePosition(IEnumerable<GraphNodeViewModel> selection)
    {
        if (IsReadOnly) return;
        GraphNodeViewModel[] moved = [.. selection.Where(item => !item.IsReadOnly), this];
        EditorContext.GetRequiredService<INodeGraphMutationService>()
            .MoveNodes([.. moved.Select(item => (item.GraphNode, item.Position.Value.X, item.Position.Value.Y))]);

        // A refused move leaves the model as it was, so the nodes go back to where it has them.
        foreach (GraphNodeViewModel item in moved)
        {
            item.Position.Value = new Point(item.GraphNode.Position.Value.X, item.GraphNode.Position.Value.Y);
        }
    }

    public void UpdateName(string? name)
    {
        if (name == null || IsReadOnly) return;
        EditorContext.GetRequiredService<INodeGraphMutationService>().RenameNode(GraphNode, name);
    }

    public void WriteToJson(JsonObject json)
    {
        json[nameof(IsExpanded)] = IsExpanded.Value;

        var itemsJson = new JsonObject();
        foreach (NodeMemberViewModel item in Items)
        {
            if (item.Model != null
                && item.PropertyEditorContext != null)
            {
                var itemJson = new JsonObject();
                item.PropertyEditorContext.WriteToJson(itemJson);

                itemsJson[item.Model.Id.Value.ToString()] = itemJson;
            }
        }

        json[nameof(Items)] = itemsJson;
    }

    public void ReadFromJson(JsonObject json)
    {
        IsExpanded.Value = (bool)json[nameof(IsExpanded)]!;

        JsonObject itemsJson = json[nameof(Items)]!.AsObject();
        foreach (NodeMemberViewModel item in Items)
        {
            if (item.Model != null
                && item.PropertyEditorContext != null
                && itemsJson.TryGetPropertyValue(item.Model.Id.Value.ToString(), out JsonNode? itemJson))
            {
                item.PropertyEditorContext.ReadFromJson(itemJson!.AsObject());
            }
        }
    }

    public void Visit(IPropertyEditorContext context)
    {
    }

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IPropertyEditorControlHost)) return this;
        if (serviceType == typeof(GraphNode))
        {
            return GraphNode;
        }

        // Node property editors check the clip's lock and recovery protection, and its start for keyframe times.
        if (serviceType == typeof(Element)) return GraphNode.FindHierarchicalParent<Element>();

        return EditorContext.GetService(serviceType);
    }
}
