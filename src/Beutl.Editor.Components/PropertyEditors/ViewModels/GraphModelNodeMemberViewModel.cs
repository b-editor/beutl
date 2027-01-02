using System.Collections;
using System.Collections.Specialized;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class GraphModelNodeMemberViewModel : IDisposable, IPropertyEditorContextVisitor, IServiceProvider
{
    private readonly CompositeDisposable _disposables = [];
    private readonly string _defaultName;
    private readonly Dictionary<INodeMember, IDisposable> _names = [];
    private GraphModel? _graphModel;
    private GraphModelEditorViewModel _parent;

    public GraphModelNodeMemberViewModel(LayerInputNode node, int originalIndex, GraphModel graphModel, GraphModelEditorViewModel parent)
    {
        GraphNode = node;
        OriginalIndex = originalIndex;
        _graphModel = graphModel;
        _parent = parent;

        Type nodeType = node.GetType();
        if (GraphNodeRegistry.FindItem(nodeType) is { } regItem)
        {
            _defaultName = regItem.DisplayName;
        }
        else
        {
            _defaultName = nodeType.Name;
        }

        NodeName = node.Name.GetObservable()
            .Select(x => string.IsNullOrWhiteSpace(x) ? _defaultName : x)
            .ToReadOnlyReactiveProperty()
            .DisposeWith(_disposables)!;

        IsExpanded = node.IsExpanded.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        IsExpanded
            .Subscribe(v => GraphNode.IsExpanded.Value = v)
            .DisposeWith(_disposables);

        InitializeProperties();
    }

    public ReadOnlyReactiveProperty<string> NodeName { get; }

    public LayerInputNode GraphNode { get; }

    public int OriginalIndex { get; set; }

    public ReactiveProperty<bool> IsExpanded { get; }

    public CoreList<IPropertyEditorContext?> Properties { get; } = [];

    public void Remove()
    {
        if (!_parent.IsElementEditable) return;
        if (_graphModel == null) return;
        // 削除するとDisposeされるので、事前にHistoryManagerを取得しておく
        var historyManager = _parent.GetRequiredService<HistoryManager>();

        Connection[] allConnections = GraphNode.EnumerateMembers()
            .SelectMany<INodeMember, Reference<Connection>>(i => i switch
            {
                IOutputPort outputNodePort => outputNodePort.Connections,
                IListPort listNodePort => listNodePort.Connections,
                IInputPort { Connection.Value: var connection } => [connection],
                _ => []
            })
            .Select(conn => _graphModel.AllConnections.FirstOrDefault(a => a.Id.Value == conn.Id))
            .Where(a => a != null)
            .ToArray()!;
        _graphModel.DisconnectOuterPorts(GraphNode);
        foreach (Connection connection in allConnections)
        {
            _graphModel.Disconnect(connection);
        }
        _graphModel.Nodes.Remove(GraphNode);
        historyManager.Commit(CommandNames.RemoveNode);
    }

    public void UpdateName(string? name)
    {
        if (!_parent.IsElementEditable) return;
        GraphNode.Name.Value = name!;
        _parent.GetRequiredService<HistoryManager>().Commit(CommandNames.RenameNode);
    }

    public void Dispose()
    {
        GraphNode.Items.CollectionChanged -= OnItemsCollectionChanged;
        DisposeAndClearProperties();
        _disposables.Dispose();

        _parent = null!;
        _graphModel = null!;
    }

    private void InitializeProperties()
    {
        foreach (INodeMember item in GraphNode.Items)
        {
            Properties.Add(CreatePropertyContext(item));
        }

        GraphNode.Items.CollectionChanged += OnItemsCollectionChanged;
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        void Add(int index, IList items)
        {
            foreach (INodeMember item in items)
            {
                Properties.Insert(index++, CreatePropertyContext(item));
            }
        }

        void Remove(int index, IList items)
        {
            for (int i = 0; i < items.Count; ++i)
            {
                Properties[index + i]?.Dispose();
                if (_names.Remove((INodeMember)items[i]!, out IDisposable? name)) name.Dispose();
            }

            Properties.RemoveRange(index, items.Count);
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
                DisposeAndClearProperties();
                break;
        }
    }

    private void DisposeAndClearProperties()
    {
        foreach (IPropertyEditorContext? item in Properties)
        {
            item?.Dispose();
        }

        Properties.Clear();
        foreach (IDisposable name in _names.Values) name.Dispose();
        _names.Clear();
    }

    // The node editor can rename an input while the panel shows it. A row takes its name when it is made.
    private void RenewRow(INodeMember item)
    {
        int index = GraphNode.Items.IndexOf(item);
        if (index < 0 || index >= Properties.Count || (Properties[index] as PropertyEditorViewModel)?.HeaderWithoutUnit == item.Property?.DisplayName) return;

        Properties[index]?.Dispose();
        Properties[index] = CreatePropertyContext(item);
    }

    private IPropertyEditorContext? CreatePropertyContext(INodeMember item)
    {
        IPropertyEditorContext? context = null;
        if (item is LayerInputNode.ILayerInputPort { Property: { } aproperty })
        {
            if (!_names.ContainsKey(item))
            {
                _names.Add(item, item.Name.GetObservable().Skip(1).Select(static _ => 0).Merge(item.Display.GetObservable().Skip(1).Select(static _ => 0))
                    .Subscribe(_ => RenewRow(item)));
            }

            context = this.GetRequiredService<IPropertyEditorFactory>().CreateEditor(aproperty);
            context?.Accept(this);
        }

        return context;
    }

    public object? GetService(Type serviceType)
    {
        // A node member's animation has no parent, so its editors find their clock through the node.
        if (serviceType == typeof(GraphNode)) return GraphNode;

        return _parent.GetService(serviceType);
    }

    public void Visit(IPropertyEditorContext context)
    {
    }
}
