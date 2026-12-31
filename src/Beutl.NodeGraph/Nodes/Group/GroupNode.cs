using System.Collections;
using System.Collections.Specialized;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.NodeGraph.Composition;
using Beutl.Reactive;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes.Group;

public partial class GroupNode : GraphNode
{
    private List<SavedGroupPort>? _unmatchedItems;
    private readonly CompositeDisposable _disposables = [];
    private readonly Dictionary<INodeMember, IDisposable> _outputPortSubscriptions = [];
    private readonly Dictionary<INodeMember, IDisposable> _inputPortSubscriptions = [];

    public GroupNode()
    {
        ScanProperties<GroupNode>();
        HideProperty(Group);
        Group.Value = new GraphGroup() { Name = { Value = "Group" } };
        Group.Value.Edited += OnGroupEdited;

        Name.GetObservable().Subscribe(v => Group.Value.Name.Value = string.IsNullOrWhiteSpace(v) ? "Group" : v);
        Group.Value.Name.GetObservable().Subscribe(v => Name.Value = v == "Group" ? "" : v);
    }

    private void SynchronizePortSubscriptions(GraphNode? node,
        Dictionary<INodeMember, IDisposable> subscriptions, bool outputSide)
    {
        foreach ((INodeMember source, IDisposable subscription) in subscriptions.ToArray())
        {
            if (node == null || !node.Items.Contains(source))
            {
                subscription.Dispose();
                subscriptions.Remove(source);
            }
        }

        if (node == null) return;
        foreach (INodeMember source in node.Items)
        {
            if (!subscriptions.ContainsKey(source))
                subscriptions.Add(source, MirrorNameAndDisplay(source, outputSide));
        }
    }

    // History restores the inner and outer lists in separate operations. Subscribe to changes only,
    // and find the current mirror when a property changes instead of retaining a removed mirror.
    private CompositeDisposable MirrorNameAndDisplay(INodeMember source, bool outputSide)
    {
        var subscriptions = new CompositeDisposable();
        ((CoreObject)source).Name.GetObservable().Skip(1)
            .Subscribe(_ =>
            {
                if (FindMirror(source, outputSide) is { } mirror) mirror.Name.Value = source.Name.Value;
            }).DisposeWith(subscriptions);
        ((NodeMember)source).Display.GetObservable().Skip(1)
            .Subscribe(display =>
            {
                if (FindMirror(source, outputSide) is NodeMember mirror) mirror.Display.Value = display;
            }).DisposeWith(subscriptions);
        return subscriptions;
    }

    private INodeMember? FindMirror(INodeMember source, bool outputSide)
    {
        if (!MirrorsBoundary(out int outputCount)) return null;

        int index = (outputSide ? Group.Value.Output.Value?.Items : Group.Value.Input.Value?.Items)?.IndexOf(source) ?? -1;
        return index < 0 ? null : Items[(outputSide ? 0 : outputCount) + index];
    }

    // Whether Items mirrors the boundary nodes; history restores the two lists in separate operations.
    private bool MirrorsBoundary(out int outputCount)
    {
        outputCount = Group.Value.Output.Value?.Items.Count ?? 0;
        return Items.Count - FixedPortCount == outputCount + (Group.Value.Input.Value?.Items.Count ?? 0);
    }

    /// <summary>The node inside whose output reaches <paramref name="output"/>, one of this group's outputs, and that output.</summary>
    internal (GraphNode Node, INodeMember Output)? FindInnerSource(INodeMember output)
    {
        if (Group.Value.Output.Value is not { } boundary || !MirrorsBoundary(out _))
            return null;

        int index = Items.IndexOf(output);
        if (index < 0 || index >= boundary.Items.Count
            || boundary.Items[index] is not IInputPort { Connection.Value.Value: { } connection }
            || connection.Output.Value.Value is not INodeMember source
            || source.FindHierarchicalParent<GraphNode>() is not { } node)
            return null;

        return (node, source);
    }

    /// <summary>Finds the boundary output that receives the value of this group's external input.</summary>
    internal IOutputPort? FindInnerInput(IInputPort input)
    {
        if (Group.Value.Input.Value is not { } boundary || !MirrorsBoundary(out int outputCount))
            return null;

        int index = Items.IndexOf(input) - outputCount;
        return index >= 0 && index < boundary.Items.Count ? boundary.Items[index] as IOutputPort : null;
    }

    /// <summary>Finds the group's external output that mirrors the given boundary input.</summary>
    internal IOutputPort? FindOuterOutput(IInputPort input)
        => FindMirror(input, outputSide: true) as IOutputPort;

    /// <summary>Ports a subclass adds of its own, after the ones mirroring the group's boundary.</summary>
    private protected virtual int FixedPortCount => 0;

    /// <summary>Mirrors the boundary nodes of a group that a constructor filled or a load populated.</summary>
    private protected void MirrorBoundaryPorts()
    {
        OnOutputChanged(Group.Value.Output.Value, null);
        OnInputChanged(Group.Value.Input.Value, null);
    }

    private void OnGroupEdited(object? sender, EventArgs e)
    {
        RaiseEdited();
    }

    [NotAutoSerialized]
    [SuppressResourceClassGeneration]
    public IProperty<GraphGroup> Group { get; } = new ValueOnlyProperty<GraphGroup>(null!) { AffectsRender = false };

    protected override void OnAttachedToHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnAttachedToHierarchy(args);
        Observable.FromEventPattern<PropertyValueChangedEventArgs<GroupOutput?>>(
                h => Group.Value.Output.ValueChanged += h, h => Group.Value.Output.ValueChanged -= h)
            .Subscribe(e => OnOutputChanged(e.EventArgs.NewValue, e.EventArgs.OldValue))
            .DisposeWith(_disposables);

        Observable.FromEventPattern<PropertyValueChangedEventArgs<GroupInput?>>(
                h => Group.Value.Input.ValueChanged += h, h => Group.Value.Input.ValueChanged -= h)
            .Subscribe(e => OnInputChanged(e.EventArgs.NewValue, e.EventArgs.OldValue))
            .DisposeWith(_disposables);
    }

    protected override void OnDetachedFromHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnDetachedFromHierarchy(args);

        _disposables.Clear();
    }

    private void OnOutputChanged(GroupOutput? newObj, GroupOutput? oldObj)
    {
        if (oldObj != null)
        {
            oldObj.Items.CollectionChanged -= OutputItemsCollectionChanged;
            if (!HistoryReplay.IsActive)
                Items.RemoveRange(0, oldObj.Items.Count);
        }

        if (newObj != null)
        {
            newObj.Items.CollectionChanged -= OutputItemsCollectionChanged;
            newObj.Items.CollectionChanged += OutputItemsCollectionChanged;

            if (!HistoryReplay.IsActive)
            {
                for (int i = 0; i < newObj.Items.Count; i++)
                    AddOutput(i, (IInputPort)newObj.Items[i]);
            }
        }

        SynchronizePortSubscriptions(newObj, _outputPortSubscriptions, outputSide: true);
    }

    private void AddOutput(int index, IInputPort item)
    {
        IOutputPort? outputNodePort = CreateOutput(item.Name.Value, item.AssociatedType!, item.Display.Value);
        Items.Insert(index, outputNodePort);
    }

    private void OutputItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        void Add(int index, IList items)
        {
            foreach (IInputPort item in items)
            {
                AddOutput(index++, item);
            }
        }

        void Remove(int index, IList items)
        {
            Items.RemoveRange(index, items.Count);
        }

        void Reset()
        {
            // Reset is raised after the source list has already changed.
            int outputNodePortCount = _outputPortSubscriptions.Count;
            Items.RemoveRange(0, outputNodePortCount);

            if (Group.Value.Output.Value is { } output)
            {
                for (int i = 0; i < output.Items.Count; i++)
                {
                    AddOutput(i, (IInputPort)output.Items[i]);
                }
            }
        }

        if (!HistoryReplay.IsActive)
            ApplyItemsCollectionChange(e, Add, Remove, Reset);
        SynchronizePortSubscriptions(Group.Value.Output.Value, _outputPortSubscriptions, outputSide: true);
    }

    private void OnInputChanged(GroupInput? newObj, GroupInput? oldObj)
    {
        if (oldObj != null)
        {
            oldObj.Items.CollectionChanged -= InputItemsCollectionChanged;

            if (!HistoryReplay.IsActive)
                Items.RemoveRange(Group.Value.Output.Value?.Items.Count ?? 0, oldObj.Items.Count);
        }

        if (newObj != null)
        {
            newObj.Items.CollectionChanged -= InputItemsCollectionChanged;
            newObj.Items.CollectionChanged += InputItemsCollectionChanged;

            if (!HistoryReplay.IsActive)
            {
                for (int i = 0; i < newObj.Items.Count; i++)
                    AddInput(i, (IGroupPort)newObj.Items[i]);
            }
        }

        SynchronizePortSubscriptions(newObj, _inputPortSubscriptions, outputSide: false);
    }

    private void AddInput(int index, IGroupPort item)
    {
        var inputNodePort = CreateInput(item.Name.Value, item.AssociatedType!, item.Display.Value);
        // itemの接続先からデフォルトの値を取ってくる
        var originalInputPort = ((IOutputPort)item).Connections.FirstOrDefault().Value?.Input.Value.Value;
        if (originalInputPort is IInputPort { Property: { } inputProperty })
        {
            object? value = inputProperty.GetValue();
            inputNodePort.Property?.SetValue(value);
        }

        var outputNodePortCount = Group.Value.Output.Value?.Items.Count ?? 0;
        Items.Insert(outputNodePortCount + index, inputNodePort);
    }

    private void InputItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        void Add(int index, IList items)
        {
            foreach (IGroupPort item in items)
            {
                AddInput(index++, item);
            }
        }

        void Remove(int index, IList items)
        {
            // What is mirrored right now: removing an output can be what removed this input.
            int outputNodePortCount = _outputPortSubscriptions.Count;
            Items.RemoveRange(outputNodePortCount + index, items.Count);
        }

        void Reset()
        {
            int outputNodePortCount = _outputPortSubscriptions.Count;
            int inputNodePortCount = _inputPortSubscriptions.Count;
            Items.RemoveRange(outputNodePortCount, inputNodePortCount);

            if (Group.Value.Input.Value is { } input)
            {
                for (int i = 0; i < input.Items.Count; i++)
                {
                    AddInput(i, (IGroupPort)input.Items[i]);
                }
            }
        }

        if (!HistoryReplay.IsActive)
            ApplyItemsCollectionChange(e, Add, Remove, Reset);
        SynchronizePortSubscriptions(Group.Value.Input.Value, _inputPortSubscriptions, outputSide: false);
    }

    // Move and Replace remove before adding: Items is one flat list indexed by a running port
    // count, so inserting first would shift the indices the removal still needs.
    private static void ApplyItemsCollectionChange(
        NotifyCollectionChangedEventArgs e,
        Action<int, IList> add,
        Action<int, IList> remove,
        Action reset)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                add(e.NewStartingIndex, e.NewItems!);
                break;

            case NotifyCollectionChangedAction.Move:
            case NotifyCollectionChangedAction.Replace:
                remove(e.OldStartingIndex, e.OldItems!);
                add(e.NewStartingIndex, e.NewItems!);
                break;

            case NotifyCollectionChangedAction.Remove:
                remove(e.OldStartingIndex, e.OldItems!);
                break;

            case NotifyCollectionChangedAction.Reset:
                reset();
                break;
        }
    }

    // The saved order is outputs, inputs, then fixed ports. Clamp each missing slot within
    // its own boundary when live ports have been deleted since loading.
    private IEnumerable<(int Index, UnavailablePort Port)> UnavailableMirrors()
    {
        int offset = 0;
        foreach (GraphNode? boundary in new GraphNode?[] { Group.Value.Output.Value, Group.Value.Input.Value })
        {
            if (boundary == null) continue;
            int count = boundary.Items.Count;
            if (boundary.UnavailablePorts != null)
            {
                foreach (var port in boundary.UnavailablePorts)
                {
                    yield return (offset + Math.Min(port.Index, count), port);
                    count++;
                }
            }
            offset += count;
        }
    }

    internal override IEnumerable<SavedGroupPort> SavedGroupPorts
        => UnavailableMirrors().Select(pair => pair.Port.Mirror).OfType<SavedGroupPort>().Concat(_unmatchedItems ?? []);

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        context.SetValue("node-tree", Group.Value);
        if (context is JsonSerializationContext json && json.GetNode(nameof(Items)) is JsonArray items)
        {
            foreach (var (index, port) in UnavailableMirrors())
            {
                // Earlier versions could discard a whole side of Items. An empty populate leaves
                // the default mirror intact on recovery and reserves its place until then.
                items.Insert(Math.Min(index, items.Count), port.Mirror?.Serialize(this) ?? new JsonObject());
            }

            if (_unmatchedItems != null)
            {
                foreach (var item in _unmatchedItems)
                    items.Add(item.Serialize(this));
            }
        }
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);

        // A partial populate can change the label or position without loading the inner graph.
        if (context.Contains("node-tree"))
        {
            context.Populate("node-tree", Group.Value);
            MirrorBoundaryPorts();
        }

        if (context.GetValue<JsonArray>("Items") is { } itemsArray)
        {
            _unmatchedItems = null;
            JsonObject[] saved = [.. itemsArray.OfType<JsonObject>()];
            object?[] layout = SavedLayout(saved, context.Contains("node-tree"));
            for (int i = 0; i < saved.Length; i++)
            {
                if (i < layout.Length && layout[i] is UnavailablePort port)
                    port.Mirror = new SavedGroupPort(saved[i]);
                else if (i < layout.Length && layout[i] is INodeMember member)
                    CoreSerializer.PopulateFromJsonObject(member, saved[i]);
                else
                    (_unmatchedItems ??= []).Add(new SavedGroupPort(saved[i]));
            }
        }
    }

    // What each entry of a saved list belongs to: a live port, or one of a missing type. A list has every port, or nothing
    // of a side of which an earlier version could not read a port, or only the live ports. An entry's $type names the kind
    // of port that wrote it, so only the layout the list was saved with fits. Any other list is read in order.
    private object?[] SavedLayout(JsonObject[] saved, bool loading)
    {
        List<object?> all = [.. Items];
        // A loop node drops its mirrors before a partial populate, so a missing port can lie past the live ones.
        foreach (var (index, port) in UnavailableMirrors())
            all.InsertRange(Math.Min(index, all.Count), [.. new object?[Math.Max(index - all.Count, 0)], port]);
        if (!loading) return [.. all];

        int outputs = PortCount(Group.Value.Output.Value), inputs = PortCount(Group.Value.Input.Value);
        var slots = all.Select((port, i) => (Port: port, Side: i < outputs ? 1 : i < outputs + inputs ? 2 : 0)).ToArray();
        return Enumerable.Range(0, 4).Select(dropped => slots.Where(slot => (slot.Side & dropped) == 0).ToArray())
            .Append([.. slots.Where(slot => slot.Port is INodeMember)])
            .FirstOrDefault(layout => layout.Length == saved.Length && layout.Zip(saved).All(pair => Fits(pair.First, pair.Second)))
            ?.Select(slot => slot.Port).ToArray() ?? [.. all];

        static int PortCount(GraphNode? node) => node == null ? 0 : node.Items.Count + (node.UnavailablePorts?.Count ?? 0);

        // The name before the type argument stays when the argument is missing.
        static bool Fits((object? Port, int Side) slot, JsonObject entry) => entry.TryGetDiscriminator(out string? type)
            && type.Split('<')[0] == TypeFormat.ToString(slot.Port is INodeMember live ? live.GetType()
                : slot.Side == 1 ? typeof(OutputPort<object>) : typeof(DefaultInputPort<object>)).Split('<')[0];
    }

    public partial class Resource
    {
        private GraphSnapshot? _innerSnapshot;

        /// <summary>The group's own graph as last evaluated, for reading the nodes inside it.</summary>
        internal GraphSnapshot? InnerSnapshot => _innerSnapshot;

        // The mirrored ports as built: the outputs, then the inputs, then a subclass's own ports and the nested ones. An
        // edit on another thread can give the model more before a frame is evaluated.
        private protected int MirroredOutputCount { get; private set; }

        private protected IItemValue[] MirroredInputValues { get; private set; } = [];

        public override void Initialize(GraphCompositionContext context)
        {
            var node = RequireOriginal();
            MirroredOutputCount = Members.TakeWhile(member => member is IOutputPort).Count();
            int inputEnd = Members.Count(member => member is not INestedInputPort) - node.FixedPortCount;
            MirroredInputValues = inputEnd > MirroredOutputCount ? ItemValues[MirroredOutputCount..inputEnd] : [];
            node.Group.Value.TopologyChanged += OnGroupTopologyChanged;
            _innerSnapshot = new GraphSnapshot();
            _innerSnapshot.Build(node.Group.Value, context);
        }

        private void OnGroupTopologyChanged(object? sender, EventArgs e)
        {
            _innerSnapshot?.MarkDirty();
        }

        public override void Uninitialize()
        {
            var node = RequireOriginal();
            node.Group.Value.TopologyChanged -= OnGroupTopologyChanged;
            _innerSnapshot?.Dispose();
            _innerSnapshot = null;
        }

        public override void Update(GraphCompositionContext context)
        {
            var node = RequireOriginal();
            if (_innerSnapshot == null) return;

            // Internal edits can change both the port maps and the topological slot order while
            // the outer snapshot remains alive. Build is a no-op when the snapshot is current.
            _innerSnapshot.Build(node.Group.Value, context);
            int groupInputSlotIndex = _innerSnapshot.FindSlotIndex(node.Group.Value.Input.Value);
            int groupOutputSlotIndex = _innerSnapshot.FindSlotIndex(node.Group.Value.Output.Value);

            if (_innerSnapshot.GetResource(groupInputSlotIndex) is GroupInput.Resource groupInputResource)
                groupInputResource.OuterInputValues = MirroredInputValues;

            _innerSnapshot.Evaluate(context);

            if (groupOutputSlotIndex >= 0)
            {
                for (int i = 0; i < MirroredOutputCount; i++)
                {
                    IItemValue? innerValue = _innerSnapshot.GetItemValue(groupOutputSlotIndex, i);
                    if (innerValue != null)
                    {
                        ItemValues[i].PropagateFrom(innerValue);
                    }
                }
            }
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
            {
                Uninitialize();
            }
        }
    }
}
