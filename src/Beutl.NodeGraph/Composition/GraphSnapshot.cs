using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Beutl.Collections;
using Beutl.Composition;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.NodeGraph.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.NodeGraph.Composition;

public sealed class GraphSnapshot : IDisposable
{
    private GraphNode.Resource[] _resources = [];
    private GraphCompositionContext[] _contexts = [];
    private ConnectionSnapshot[] _connections = [];
    // The statuses of _connections that evaluation found, and those last posted to the document thread.
    private EvaluatedConnectionStatus[] _statuses = [];
    private EvaluatedConnectionStatus[] _postedStatuses = [];
    private readonly Dictionary<(int, int), List<int>> _outputConnectionMap = new();
    private readonly Dictionary<(int, int), List<int>> _inputConnectionMap = new();
    private readonly HashSet<(int, int)> _connectedInputs = [];
    private readonly Dictionary<(int, int), OutputPicture> _outputPictures = new();
    private readonly NodePortValueOverrides _portOverrides = new();
    private readonly HashSet<IProperty> _suppressedProperties = new(ReferenceEqualityComparer.Instance);
    // Counts changes: one made while a build runs, from another thread, is then built the next time.
    private int _changes = 1;
    private int _builtChanges;
    private int _resourceCount;
    private int _initializedResourceCount;
    private int _lifecycleInProgress;

    // The app posts the Connection.Status writes to the UI thread, which owns the document (#2873).
    internal static Action<Action>? PostToDocumentThread { get; set; }

    public void MarkDirty() => Interlocked.Increment(ref _changes);

    public void Build(GraphModel model, CompositionContext context)
    {
        if (Interlocked.CompareExchange(ref _lifecycleInProgress, 1, 0) != 0)
            throw new InvalidOperationException("A graph snapshot lifecycle operation is already in progress.");
        try
        {
            BuildCore(model, context);
        }
        finally
        {
            Interlocked.Exchange(ref _lifecycleInProgress, 0);
        }
    }

    private void BuildCore(GraphModel model, CompositionContext context)
    {
        foreach (GraphNode node in model.Nodes)
            _ = node.NestedInputPorts;
        int changes = Volatile.Read(ref _changes);
        if (changes == _builtChanges) return;

        Uninitialize();

        // Rejected edges retain their connections, but must not leave an old expression value
        // overriding the property's local value or animation. Restore valid expressions on the
        // document thread, and suppress rejected port expressions locally so this snapshot does
        // not read stale document values before the posted update runs.
        _suppressedProperties.Clear();
        List<IConnectionExpressionController>? expressionUpdates = null;
        foreach (GraphNode node in model.Nodes)
        {
            foreach (IInputPort input in node.GetConnectedInputs())
            {
                bool enabled = node.CanConnectInput(input);
                if (!enabled && input.Property?.GetEngineProperty() is { } suppressedProperty)
                {
                    _suppressedProperties.Add(suppressedProperty);
                }

                if (input is IConnectionExpressionController expression && expression.NeedsExpressionUpdate(enabled))
                {
                    (expressionUpdates ??= []).Add(expression);
                }
            }
        }

        if (expressionUpdates != null)
        {
            PostExpressionUpdates(expressionUpdates);
        }

        int nodeCount = model.Nodes.Count;
        if (nodeCount == 0)
        {
            _builtChanges = changes;
            return;
        }

        var (inDegree, adjacency) = BuildAdjacencyAndInDegree(model.Nodes);

        var sorted = TopologicalSort(inDegree, adjacency);

        if (sorted.Count != nodeCount)
        {
            Log.CreateLogger<GraphSnapshot>().LogWarning("Node graph contains a cycle; {Count} blocked nodes were skipped.", nodeCount - sorted.Count);
        }

        try
        {
            var nodeToResourceIndex = BuildResourcesAndContexts(sorted, context);

            var connectionList = BuildConnectionSnapshots(model.AllConnections, nodeToResourceIndex);

            BuildInputConnectionMap(connectionList);

            InitializeResources();

            _builtChanges = changes;
        }
        catch (Exception ex)
        {
            Uninitialize(ExceptionDispatchInfo.Capture(ex));
            throw;
        }
    }

    private (Dictionary<GraphNode, int> inDegree, Dictionary<GraphNode, List<GraphNode>> adjacency) BuildAdjacencyAndInDegree(
        ICoreList<GraphNode> nodes)
    {
        int nodeCount = nodes.Count;
        var inDegree = new Dictionary<GraphNode, int>(nodeCount);
        var adjacency = new Dictionary<GraphNode, List<GraphNode>>(nodeCount);

        foreach (GraphNode node in nodes)
        {
            inDegree[node] = 0;
            adjacency[node] = [];
        }

        foreach (GraphNode node in nodes)
        {
            foreach (INodeMember item in node.EnumerateMembers())
            {
                // Retained invalid inputs must not create dependencies that block valid nodes.
                if (item is IInputPort input && !node.CanConnectInput(input)) continue;
                if (item is IListInputPort listInputPort)
                {
                    foreach (var connection in listInputPort.Connections)
                    {
                        AddEdge(
                            connection.Value?.Output.Value.Value?.FindHierarchicalParent<GraphNode>(),
                            node);
                    }
                }
                else if (item is IInputPort inputNodePort
                         && inputNodePort.Connection.Value.Value?.Output.Value.Value is { } outputNodePort)
                {
                    AddEdge(outputNodePort.FindHierarchicalParent<GraphNode>(), node);
                }
            }
        }

        return (inDegree, adjacency);

        void AddEdge(GraphNode? upstream, GraphNode downstream)
        {
            if (upstream != null && inDegree.ContainsKey(upstream))
            {
                adjacency[upstream].Add(downstream);
                inDegree[downstream]++;
            }
        }
    }

    private static List<GraphNode> TopologicalSort(
        Dictionary<GraphNode, int> inDegree,
        Dictionary<GraphNode, List<GraphNode>> adjacency)
    {
        var queue = new Queue<GraphNode>();
        var sorted = new List<GraphNode>(inDegree.Count);

        foreach (var (node, degree) in inDegree)
        {
            if (degree == 0)
                queue.Enqueue(node);
        }

        while (queue.Count > 0)
        {
            GraphNode current = queue.Dequeue();
            sorted.Add(current);

            foreach (GraphNode downstream in adjacency[current])
            {
                if (--inDegree[downstream] == 0)
                    queue.Enqueue(downstream);
            }
        }

        return sorted;
    }

    private Dictionary<GraphNode, int> BuildResourcesAndContexts(List<GraphNode> sorted, CompositionContext context)
    {
        var nodeToResourceIndex = new Dictionary<GraphNode, int>(sorted.Count);
        _resources = new GraphNode.Resource[sorted.Count];
        _contexts = new GraphCompositionContext[sorted.Count];

        for (int i = 0; i < sorted.Count; i++)
        {
            GraphNode node = sorted[i];
            nodeToResourceIndex[node] = i;

            INodeMember[] members = node.EnumerateMembers().ToArray();
            var itemIndexMap = new Dictionary<INodeMember, int>(members.Length);
            var itemValues = new IItemValue[members.Length];
            int itemValueCount = 0;
            GraphNode.Resource resource;
            try
            {
                for (int j = 0; j < members.Length; j++)
                {
                    INodeMember item = members[j];
                    itemIndexMap[item] = j;
                    itemValues[j] = item.CreateItemValue();
                    itemValueCount++;
                }

                resource = node.ToResource(context);
            }
            catch
            {
                ExceptionDispatchInfo? cleanupFailure = null;
                DisposeItemValues(itemValues, itemValueCount, ref cleanupFailure);
                throw;
            }

            resource.SlotIndex = i;
            resource.ItemValues = itemValues;
            resource.Members = members;
            resource.ItemIndexMap = itemIndexMap;
            _resources[i] = resource;
            _resourceCount++;

            _contexts[i] = new GraphCompositionContext(context.Time) { Resource = resource, Snapshot = this };
            _contexts[i].Inherit(context);
        }

        return nodeToResourceIndex;
    }

    private List<ConnectionSnapshot> BuildConnectionSnapshots(
        IEnumerable<Connection> allConnections,
        Dictionary<GraphNode, int> nodeToResourceIndex)
    {
        var connectionList = new List<ConnectionSnapshot>();
        List<(Connection, EvaluatedConnectionStatus)>? rejected = null;

        foreach (Connection connection in allConnections)
        {
            if (connection.Output.Value.Value is not { } outputSock
                || connection.Input.Value.Value is not { } inputSock)
                continue;

            GraphNode? outputNode = outputSock.FindHierarchicalParent<GraphNode>();
            GraphNode? inputNode = inputSock.FindHierarchicalParent<GraphNode>();

            if (outputNode == null || inputNode == null
                                   || !nodeToResourceIndex.TryGetValue(outputNode, out int outputResourceIdx)
                                   || !nodeToResourceIndex.TryGetValue(inputNode, out int inputResourceIdx))
            {
                (rejected ??= []).Add((connection, new(ConnectionStatus.Error)));
                continue;
            }

            if (inputSock is IInputPort input && !inputNode.CanConnectInput(input))
            {
                (rejected ??= []).Add((connection, new(ConnectionStatus.Error)));
                continue;
            }

            var outputResource = _resources[outputResourceIdx];
            var inputResource = _resources[inputResourceIdx];

            if (!outputResource.ItemIndexMap.TryGetValue((INodeMember)outputSock, out int outputItemIdx)
                || !inputResource.ItemIndexMap.TryGetValue((INodeMember)inputSock, out int inputItemIdx))
                continue;

            int connIdx = connectionList.Count;
            connectionList.Add(new ConnectionSnapshot
            {
                OutputSlotIndex = outputResourceIdx,
                OutputItemIndex = outputItemIdx,
                InputSlotIndex = inputResourceIdx,
                InputItemIndex = inputItemIdx,
                OriginalConnection = connection
            });

            var key = (outputResourceIdx, outputItemIdx);
            if (!_outputConnectionMap.TryGetValue(key, out var connIndices))
            {
                connIndices = [];
                _outputConnectionMap[key] = connIndices;
            }

            connIndices.Add(connIdx);

            _connectedInputs.Add((inputResourceIdx, inputItemIdx));
        }

        _connections = connectionList.ToArray();
        _statuses = new EvaluatedConnectionStatus[_connections.Length];
        _postedStatuses = new EvaluatedConnectionStatus[_connections.Length];
        if (rejected != null)
            PostStatuses(rejected);
        return connectionList;
    }

    private void BuildInputConnectionMap(List<ConnectionSnapshot> connectionList)
    {
        var connectionToIndex = new Dictionary<Connection, int>();
        for (int i = 0; i < connectionList.Count; i++)
        {
            connectionToIndex[connectionList[i].OriginalConnection] = i;
        }

        for (int resourceIdx = 0; resourceIdx < _resources.Length; resourceIdx++)
        {
            GraphNode node = _resources[resourceIdx].RequireOriginal();
            for (int itemIdx = 0; itemIdx < _resources[resourceIdx].Members.Length; itemIdx++)
            {
                var item = _resources[resourceIdx].Members[itemIdx];
                if (item is IListInputPort listNodePort)
                {
                    var key = (resourceIdx, itemIdx);
                    var orderedIndices = new List<int>();

                    foreach (var connRef in listNodePort.Connections)
                    {
                        if (connRef.Value != null
                            && connectionToIndex.TryGetValue(connRef.Value, out int connIdx))
                        {
                            orderedIndices.Add(connIdx);
                        }
                    }

                    if (orderedIndices.Count > 0)
                    {
                        _inputConnectionMap[key] = orderedIndices;
                    }
                }
            }
        }
    }

    private void InitializeResources()
    {
        for (int i = 0; i < _resources.Length; i++)
        {
            _resources[i].BindNodePortValues();
            // Initialize may subscribe before throwing, so its matching cleanup is still needed.
            _initializedResourceCount = i + 1;
            _resources[i].Initialize(_contexts[i]);
        }
    }

    public void Evaluate(CompositionContext context)
    {
        _portOverrides.Reset(context.PropertyOverrides, _suppressedProperties);
        CompositionConditions evalConditions = ReferenceEquals(context.Conditions.PropertyOverrides, _portOverrides)
            ? context.Conditions
            : context.Conditions with { PropertyOverrides = _portOverrides };
        bool syncDocumentPorts = !context.DisableResourceShare && (context as GraphCompositionContext)?.LoopStep is null;
        List<IDocumentPortValueSynchronizer>? pendingPorts = null;
        List<(IEnginePropertyBackedInputPort Port, IItemValue Value)>? fallbackPortValues = null;

        try
        {
            foreach (var ctx in _contexts)
            {
                ctx.Inherit(context);
                ctx.Conditions = evalConditions;
                ctx.Outer = context as GraphCompositionContext;
                ctx.LoopStep = ctx.Outer?.LoopStep;

                LoadAnimatedValues(ctx.Resource, ctx.Time);

                ctx.Resource.Update(ctx);

                PropagateOutputs(ctx.Resource, syncDocumentPorts, ref pendingPorts, ref fallbackPortValues);
            }
        }
        catch
        {
            CancelPendingDocumentUpdates(pendingPorts, fallbackPortValues);
            throw;
        }

        PostDocumentUpdates(pendingPorts, fallbackPortValues);
    }

    internal void PropagateOverridesTo(CompositionContext context)
    {
        if (context.PropertyOverrides is NodePortValueOverrides target && !ReferenceEquals(target, _portOverrides))
        {
            target.MergeFrom(_portOverrides);
        }
    }

    // Adds the render node each OutputNode of model received in the last evaluation.
    internal void CollectOutputRenderNodes(GraphModel model, List<RenderNode> result)
    {
        foreach (var node in model.Nodes)
        {
            if (node is OutputNode outputNode)
            {
                int slotIndex = FindSlotIndex(outputNode);
                if (slotIndex < 0) continue;

                var resource = GetResource(slotIndex);
                if (resource == null) continue;

                if (!resource.ItemIndexMap.TryGetValue(outputNode.InputPort, out int itemIndex))
                    continue;

                IItemValue? itemValue = GetItemValue(slotIndex, itemIndex);
                if (itemValue?.GetBoxed() is RenderNode renderNode)
                {
                    result.Add(renderNode);
                }
            }
        }
    }

    internal int FindSlotIndex(GraphNode? node)
    {
        if (node == null) return -1;
        for (int i = 0; i < _resources.Length; i++)
        {
            if (_resources[i].GetOriginal() == node) return i;
        }

        return -1;
    }

    internal GraphNode.Resource? GetResource(int slotIndex)
        => slotIndex >= 0 && slotIndex < _resources.Length ? _resources[slotIndex] : null;

    internal GraphCompositionContext? GetContext(int slotIndex)
        => slotIndex >= 0 && slotIndex < _contexts.Length ? _contexts[slotIndex] : null;

    internal IItemValue? GetItemValue(int slotIndex, int itemIndex)
    {
        if (slotIndex < 0 || slotIndex >= _resources.Length) return null;
        var resource = _resources[slotIndex];
        if (itemIndex < 0 || itemIndex >= resource.ItemValues.Length) return null;
        return resource.ItemValues[itemIndex];
    }

    internal bool HasInputConnection(int slotIndex, int itemIndex)
        => _connectedInputs.Contains((slotIndex, itemIndex));

    internal void CollectListInputValues<T>(int slotIndex, int itemIndex, IList<T?> result)
    {
        var key = (slotIndex, itemIndex);

        if (_inputConnectionMap.TryGetValue(key, out var connIndices))
        {
            foreach (int connIdx in connIndices)
            {
                ref var conn = ref _connections[connIdx];
                IItemValue outputValue = _resources[conn.OutputSlotIndex].ItemValues[conn.OutputItemIndex];
                if (outputValue is IReadOnlyItemValue<T> typed)
                {
                    result.Add(typed.GetValue());
                    _statuses[connIdx] = new(ConnectionStatus.Success);
                }
                else if (typeof(T).IsAssignableFrom(typeof(RenderNode))
                         && GetOutputPicture(conn.OutputSlotIndex, conn.OutputItemIndex) is { } picture)
                {
                    result.Add((T?)(object?)picture.Value.Value);
                    _statuses[connIdx] = picture.Status;
                }
                else if (outputValue.GetBoxed() is T unboxed)
                {
                    result.Add(unboxed);
                    _statuses[connIdx] = new(ConnectionStatus.Convert);
                }
                else
                {
                    _statuses[connIdx] = new(ConnectionStatus.Error);
                }
            }
        }
    }

    private void LoadAnimatedValues(GraphNode.Resource resource, MediaTime time)
    {
        GraphNode node = resource.RequireOriginal();
        for (int i = 0; i < resource.Members.Length; i++)
        {
            INodeMember item = resource.Members[i];
            // 接続がある入力は上流から値が来るのでスキップ
            if (_connectedInputs.Contains((resource.SlotIndex, i))) continue;
            if (item.Property is null || item is IEnginePropertyBackedInputPort) continue;

            if (item.Property is IAnimatablePropertyAdapter { Animation: { } animation })
            {
                if (!animation.UseGlobalClock.Value)
                {
                    // The animation takes a scene time and counts from where it is attached, which a graph
                    // outside the hierarchy does not have, so the node's own start decides the local time.
                    resource.ItemValues[i].TryLoadFromAnimation(animation, animation.ToScene(time - node.Start));
                }
                else
                {
                    resource.ItemValues[i].TryLoadFromAnimation(animation, time);
                }
            }
            else
            {
                resource.ItemValues[i].TryCopyFrom(item.Property);
            }
        }
    }

    private void PropagateOutputs(
        GraphNode.Resource resource,
        bool syncDocumentPorts,
        ref List<IDocumentPortValueSynchronizer>? pendingPorts,
        ref List<(IEnginePropertyBackedInputPort Port, IItemValue Value)>? fallbackPortValues)
    {
        GraphNode node = resource.RequireOriginal();
        for (int itemIdx = 0; itemIdx < resource.Members.Length; itemIdx++)
        {
            if (!_outputConnectionMap.TryGetValue((resource.SlotIndex, itemIdx), out var connIndices))
                continue;

            IItemValue outputValue = resource.ItemValues[itemIdx];
            foreach (int ci in CollectionsMarshal.AsSpan(connIndices))
            {
                ref var conn = ref _connections[ci];
                IItemValue inputValue = _resources[conn.InputSlotIndex].ItemValues[conn.InputItemIndex];

                if (TakesPictures(conn.InputSlotIndex, inputValue)
                    && GetOutputPicture(resource.SlotIndex, itemIdx) is { } picture)
                {
                    inputValue.PropagateFrom(picture.Value);
                    _statuses[ci] = picture.Status;
                }
                else
                {
                    var propagateResult = inputValue.PropagateFrom(outputValue);
                    _statuses[ci] = new(propagateResult switch
                    {
                        PropagateResult.Success => ConnectionStatus.Success,
                        PropagateResult.Converted => ConnectionStatus.Convert,
                        _ => ConnectionStatus.Error
                    });
                }

                if (conn is { OriginalConnection.Input.Value.Value: IEnginePropertyBackedInputPort inputNodePort and IInputPort inputPort })
                {
                    if (inputPort.Property?.GetEngineProperty() is { } engineProperty)
                    {
                        _portOverrides.Set(engineProperty, inputValue);
                    }

                    if (syncDocumentPorts)
                    {
                        if (inputNodePort is IDocumentPortValueSynchronizer synchronizer)
                        {
                            if (synchronizer.QueueDocumentValue(inputValue))
                            {
                                (pendingPorts ??= []).Add(synchronizer);
                            }
                        }
                        else
                        {
                            IItemValue snapshotValue = inputPort.CreateItemValue();
                            snapshotValue.PropagateFrom(inputValue);
                            (fallbackPortValues ??= []).Add((inputNodePort, snapshotValue));
                        }
                    }
                }
            }
        }
    }

    // A graph's output takes any object, and only ever keeps a picture.
    private bool TakesPictures(int inputSlot, IItemValue input)
        => input is IReadOnlyItemValue<RenderNode> || _resources[inputSlot].RequireOriginal() is OutputNode;

    // The picture form of an output, shared by all that read it, or null when its value has none.
    private OutputPicture? GetOutputPicture(int slot, int item)
    {
        object? wire = _resources[slot].ItemValues[item].GetBoxed();
        if (wire is not (null or IPictureWire)) return null;

        if (wire is not IPictureWire pictureWire)
        {
            // An output that made a picture and now carries nothing takes it away again.
            if (!_outputPictures.TryGetValue((slot, item), out OutputPicture? previous)) return null;
            previous.Wire = null;
            previous.Value.Value = null;
            return previous;
        }

        if (!_outputPictures.TryGetValue((slot, item), out OutputPicture? picture))
            _outputPictures.Add((slot, item), picture = new OutputPicture());

        if (!ReferenceEquals(picture.Wire, wire))
        {
            if (!pictureWire.UpdatePicture(
                    ref picture.Form, _resources[slot].RequireOriginal(), _resources[slot].Members[item], _contexts[slot]))
                return null;

            picture.Wire = wire;
            picture.Value.Value = picture.Form?.RenderNode;
        }

        return picture;
    }

    private sealed class OutputPicture
    {
        public IWirePicture? Form;
        public object? Wire;
        public readonly ItemValue<RenderNode?> Value = new();

        public EvaluatedConnectionStatus Status => Form?.HasFailed == true
            ? new(ConnectionStatus.Error, HasFailedPicture: true)
            : new(ConnectionStatus.Convert);
    }

    private readonly record struct EvaluatedConnectionStatus(ConnectionStatus Status, bool HasFailedPicture = false);

    private void PostDocumentUpdates(
        List<IDocumentPortValueSynchronizer>? pendingPorts,
        List<(IEnginePropertyBackedInputPort Port, IItemValue Value)>? fallbackPortValues)
    {
        List<(Connection Connection, EvaluatedConnectionStatus Status)>? changed = null;
        for (int i = 0; i < _statuses.Length; i++)
        {
            EvaluatedConnectionStatus status = _statuses[i];
            // Zero is a connection that no evaluation has reached yet.
            if (status.Status == 0 || status == _postedStatuses[i]) continue;

            _postedStatuses[i] = status;
            (changed ??= []).Add((_connections[i].OriginalConnection, status));
        }

        bool hasPendingPorts = pendingPorts is { Count: > 0 };
        bool hasFallbackPortValues = fallbackPortValues is { Count: > 0 };
        if (changed == null && !hasPendingPorts && !hasFallbackPortValues)
            return;

        void Write()
        {
            if (changed != null)
            {
                foreach ((Connection connection, EvaluatedConnectionStatus status) in changed)
                {
                    // A connection removed meanwhile keeps the Disconnected that its removal set.
                    if (connection.HierarchicalParent != null)
                    {
                        connection.HasFailedPicture = status.HasFailedPicture;
                        connection.Status.Value = status.Status;
                    }
                }
            }

            if (hasPendingPorts)
            {
                foreach (IDocumentPortValueSynchronizer synchronizer in pendingPorts!)
                {
                    synchronizer.ApplyPendingDocumentValue();
                }
            }

            if (hasFallbackPortValues)
            {
                foreach ((IEnginePropertyBackedInputPort port, IItemValue value) in fallbackPortValues!)
                {
                    try
                    {
                        port.CopyFrom(value);
                    }
                    finally
                    {
                        value.Dispose();
                    }
                }
            }
        }

        if (PostToDocumentThread is { } post)
        {
            try
            {
                post(Write);
            }
            catch
            {
                CancelPendingDocumentUpdates(pendingPorts, fallbackPortValues);
                throw;
            }
        }
        else
        {
            Write();
        }
    }

    private static void CancelPendingDocumentUpdates(
        List<IDocumentPortValueSynchronizer>? pendingPorts,
        List<(IEnginePropertyBackedInputPort Port, IItemValue Value)>? fallbackPortValues)
    {
        if (pendingPorts is not null)
        {
            foreach (IDocumentPortValueSynchronizer synchronizer in pendingPorts)
            {
                synchronizer.CancelPendingDocumentValue();
            }
        }

        if (fallbackPortValues is not null)
        {
            foreach ((_, IItemValue value) in fallbackPortValues)
            {
                value.Dispose();
            }
        }
    }

    private static void PostStatuses(List<(Connection Connection, EvaluatedConnectionStatus Status)> statuses)
    {
        void Write()
        {
            foreach ((Connection connection, EvaluatedConnectionStatus status) in statuses)
            {
                // A connection removed meanwhile keeps the Disconnected that its removal set.
                if (connection.HierarchicalParent != null)
                {
                    connection.HasFailedPicture = status.HasFailedPicture;
                    connection.Status.Value = status.Status;
                }
            }
        }

        if (PostToDocumentThread is { } post)
            post(Write);
        else
            Write();
    }

    private static void PostExpressionUpdates(List<IConnectionExpressionController> updates)
    {
        void Write()
        {
            foreach (IConnectionExpressionController controller in updates)
            {
                controller.SyncExpression();
            }
        }

        if (PostToDocumentThread is { } post)
            post(Write);
        else
            Write();
    }

    private sealed class NodePortValueOverrides : IPropertyValueOverride
    {
        private readonly Dictionary<IProperty, IItemValue> _values = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<IProperty> _suppressed = new(ReferenceEqualityComparer.Instance);
        private IPropertyValueOverride? _parent;

        public void Reset(IPropertyValueOverride? parent, HashSet<IProperty> suppressed)
        {
            _values.Clear();
            _suppressed.Clear();
            if (suppressed.Count > 0)
            {
                _suppressed.UnionWith(suppressed);
            }

            _parent = parent;
        }

        public void Set(IProperty property, IItemValue value) => _values[property] = value;

        public void MergeFrom(NodePortValueOverrides child)
        {
            foreach (var (property, itemValue) in child._values)
            {
                _values[property] = itemValue;
            }

            if (child._suppressed.Count > 0)
            {
                _suppressed.UnionWith(child._suppressed);
            }
        }

        public bool TryGetValue<T>(IProperty<T> property, out T value)
        {
            if (_values.TryGetValue(property, out IItemValue? itemValue))
            {
                if (itemValue is IReadOnlyItemValue<T> typed)
                {
                    value = typed.GetValue()!;
                    return true;
                }

                if (itemValue.GetBoxed() is T boxed)
                {
                    value = boxed;
                    return true;
                }
            }

            if (_parent is not null)
            {
                return _parent.TryGetValue(property, out value);
            }

            value = default!;
            return false;
        }

        public bool IsNodePortSuppressed(IProperty property)
            => (_suppressed.Count > 0 && _suppressed.Contains(property))
               || (_parent is not null && _parent.IsNodePortSuppressed(property));

        public IPropertyValueOverride? Snapshot()
        {
            IPropertyValueOverride? parentSnapshot = _parent?.Snapshot();
            if (_values.Count == 0 && _suppressed.Count == 0)
                return parentSnapshot;

            Dictionary<IProperty, object?>? values = null;
            if (_values.Count > 0)
            {
                values = new Dictionary<IProperty, object?>(_values.Count, ReferenceEqualityComparer.Instance);
                foreach (var (property, itemValue) in _values)
                {
                    values[property] = itemValue.GetBoxed();
                }
            }

            HashSet<IProperty>? suppressed = _suppressed.Count > 0
                ? new HashSet<IProperty>(_suppressed, ReferenceEqualityComparer.Instance)
                : null;

            return new ImmutablePropertyValueOverrides(values, suppressed, parentSnapshot);
        }

        public bool ContentEquals(IPropertyValueOverride? other) => ReferenceEquals(this, other);
    }

    private sealed class ImmutablePropertyValueOverrides(
        Dictionary<IProperty, object?>? values,
        HashSet<IProperty>? suppressed,
        IPropertyValueOverride? parent) : IPropertyValueOverride
    {
        private readonly Dictionary<IProperty, object?>? _values = values;
        private readonly HashSet<IProperty>? _suppressed = suppressed;
        private readonly IPropertyValueOverride? _parent = parent;

        public bool TryGetValue<T>(IProperty<T> property, out T value)
        {
            if (_values is not null && _values.TryGetValue(property, out object? raw))
            {
                if (raw is T typed)
                {
                    value = typed;
                    return true;
                }

                if (raw is null && default(T) is null)
                {
                    value = default!;
                    return true;
                }
            }

            if (_parent is not null)
            {
                return _parent.TryGetValue(property, out value);
            }

            value = default!;
            return false;
        }

        public bool IsNodePortSuppressed(IProperty property)
            => (_suppressed is not null && _suppressed.Contains(property))
               || (_parent is not null && _parent.IsNodePortSuppressed(property));

        public IPropertyValueOverride Snapshot() => this;

        public bool ContentEquals(IPropertyValueOverride? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is not ImmutablePropertyValueOverrides that) return false;

            int thisValueCount = _values?.Count ?? 0;
            int thatValueCount = that._values?.Count ?? 0;
            if (thisValueCount != thatValueCount) return false;

            int thisSuppressedCount = _suppressed?.Count ?? 0;
            int thatSuppressedCount = that._suppressed?.Count ?? 0;
            if (thisSuppressedCount != thatSuppressedCount) return false;

            if (!IPropertyValueOverride.AreEquivalent(_parent, that._parent)) return false;

            if (_values is not null)
            {
                foreach (var (property, val) in _values)
                {
                    if (!that._values!.TryGetValue(property, out object? otherVal)
                        || !EqualityComparer<object?>.Default.Equals(val, otherVal))
                    {
                        return false;
                    }
                }
            }

            if (_suppressed is not null && !_suppressed.SetEquals(that._suppressed!))
                return false;

            return true;
        }
    }

    private static void DisposeItemValues(IItemValue[] itemValues, int count, ref ExceptionDispatchInfo? failure)
    {
        for (int i = 0; i < count; i++)
        {
            try
            {
                itemValues[i].Dispose();
            }
            catch (Exception ex)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }
    }

    private void Uninitialize(ExceptionDispatchInfo? failure = null)
    {
        GraphNode.Resource[] resources = _resources;
        int resourceCount = _resourceCount;
        int initializedResourceCount = _initializedResourceCount;

        // Release the snapshot's ownership first so a failed or reentrant cleanup cannot repeat it.
        _resources = [];
        _contexts = [];
        _connections = [];
        _statuses = [];
        _postedStatuses = [];
        _resourceCount = 0;
        _initializedResourceCount = 0;
        _builtChanges = 0;

        _outputConnectionMap.Clear();
        _connectedInputs.Clear();
        _inputConnectionMap.Clear();
        _suppressedProperties.Clear();
        _portOverrides.Reset(null, _suppressedProperties);
        OutputPicture[] outputPictures = [.. _outputPictures.Values];
        _outputPictures.Clear();

        for (int i = 0; i < resourceCount; i++)
        {
            GraphNode.Resource resource = resources[i];
            if (i < initializedResourceCount)
            {
                try
                {
                    resource.Uninitialize();
                }
                catch (Exception ex)
                {
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                }
            }

            try
            {
                resource.Dispose();
            }
            catch (Exception ex)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }

            DisposeItemValues(resource.ItemValues, resource.ItemValues.Length, ref failure);
        }

        foreach (OutputPicture picture in outputPictures)
        {
            try
            {
                picture.Form?.Dispose();
            }
            catch (Exception ex)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        failure?.Throw();
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _lifecycleInProgress, 1, 0) != 0)
            throw new InvalidOperationException("A graph snapshot lifecycle operation is already in progress.");
        try
        {
            Uninitialize();
            _outputConnectionMap.Clear();
            _connectedInputs.Clear();
        }
        finally
        {
            Interlocked.Exchange(ref _lifecycleInProgress, 0);
        }
    }
}
