namespace Beutl.Graphics.Rendering.Cache;

/// <summary>
/// Resets the caches a request's changes invalidate, clears the changes it consumed, and counts the requests a
/// node stayed stable across.
/// </summary>
/// <remarks>
/// A renderer keeps one instance and reuses it for every request, so the walk allocates only while the graph
/// outgrows what an earlier request needed. The state a request holds lives from <see cref="Begin"/> to
/// <see cref="CompleteSuccessfully"/> or <see cref="Release"/>, both of which drop its node references.
/// </remarks>
internal sealed class RenderNodeCacheLifecycle
{
    private readonly Dictionary<RenderNode, int> _indexes = new(ReferenceEqualityComparer.Instance);
    private readonly List<int> _pendingChildren = [];
    // Indexed in the order nodes are first reached, which is the order the caches are reset in.
    private NodeState[] _nodes = [];
    // Every node after the nodes it records through, so one pass in this order folds a mark up to its ancestors.
    private int[] _postOrder = [];
    private int[] _children = [];
    private int _nodeCount;
    private int _postOrderCount;
    private int _childCount;
    private bool _completed;

    /// <summary>Whether a request has begun and has not yet completed or been released.</summary>
    internal bool IsActive { get; private set; }

    /// <summary>Begins a lifecycle that is not reused, for a caller that drives one request on its own.</summary>
    internal static RenderNodeCacheLifecycle Create(RenderNode root)
    {
        var lifecycle = new RenderNodeCacheLifecycle();
        lifecycle.Begin(root);
        return lifecycle;
    }

    /// <summary>Takes the state of <paramref name="root"/>'s graph and resets the caches its changes invalidate.</summary>
    internal void Begin(RenderNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        Release();
        _completed = false;
        IsActive = true;
        try
        {
            Collect(root);

            // A reported change is all this has to go on, and HasChanges is one flag per node: whichever
            // root completes first clears it for the others. A node reached from two roots therefore has
            // its change seen by one of them, and the others keep serving what they already cached.
            for (int i = 0; i < _nodeCount; i++)
            {
                ref NodeState node = ref _nodes[_postOrder[i]];
                node.IsInvalidated = node.WasDirty || AnyChildInvalidated(in node);
            }

            for (int i = 0; i < _nodeCount; i++)
            {
                ref NodeState node = ref _nodes[i];
                if (node.IsInvalidated && !node.Node.IsDisposed)
                {
                    node.Node.Cache.Reset();
                }
            }
        }
        catch
        {
            // A cycle, a null child or a cache that fails to release its targets leaves nothing behind for the
            // next request.
            Release();
            throw;
        }
    }

    internal void CompleteSuccessfully(bool advanceWarmup)
    {
        if (_completed || !IsActive)
            throw new InvalidOperationException("A render-node cache lifecycle can complete only once.");

        try
        {
            bool changedDuringRequest = false;
            for (int i = 0; i < _nodeCount; i++)
            {
                ref NodeState node = ref _nodes[i];
                node.ChangedDuringRequest = node.Node.HasChanges
                    && (!node.WasDirty || node.Node.ChangeVersion != node.ObservedChangeVersion);
                changedDuringRequest |= node.ChangedDuringRequest;
            }

            if (changedDuringRequest)
            {
                // What the request captured above a change that arrived during it is reset again.
                for (int i = 0; i < _nodeCount; i++)
                {
                    ref NodeState node = ref _nodes[_postOrder[i]];
                    node.ChangedDuringRequest |= AnyChildChanged(in node);
                }

                for (int i = 0; i < _nodeCount; i++)
                {
                    ref NodeState node = ref _nodes[i];
                    if (!node.ChangedDuringRequest)
                        continue;

                    node.IsInvalidated = true;
                    if (!node.Node.IsDisposed)
                    {
                        node.Node.Cache.Reset();
                    }
                }
            }

            for (int i = 0; i < _nodeCount; i++)
            {
                ref NodeState node = ref _nodes[i];
                if (node.WasDirty)
                {
                    node.Node.ClearChanges(node.ObservedChangeVersion);
                }
            }

            if (advanceWarmup)
            {
                for (int i = 0; i < _nodeCount; i++)
                {
                    ref NodeState node = ref _nodes[i];
                    if (!node.IsInvalidated
                        && !node.Node.IsDisposed
                        && !node.Node.HasChanges
                        && node.Node.ChangeVersion == node.ObservedChangeVersion)
                    {
                        node.Node.Cache.RecordSuccessfulStableRequest();
                    }
                }
            }

            _completed = true;
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Drops the node references a request took, whether or not it completed.</summary>
    internal void Release()
    {
        Array.Clear(_nodes, 0, _nodeCount);
        _indexes.Clear();
        _pendingChildren.Clear();
        _nodeCount = 0;
        _postOrderCount = 0;
        _childCount = 0;
        IsActive = false;
    }

    private bool AnyChildInvalidated(in NodeState node)
    {
        for (int i = node.FirstChild; i < node.FirstChild + node.ChildCount; i++)
        {
            if (_nodes[_children[i]].IsInvalidated)
                return true;
        }

        return false;
    }

    private bool AnyChildChanged(in NodeState node)
    {
        for (int i = node.FirstChild; i < node.FirstChild + node.ChildCount; i++)
        {
            if (_nodes[_children[i]].ChangedDuringRequest)
                return true;
        }

        return false;
    }

    private int Collect(RenderNode node)
    {
        if (_indexes.TryGetValue(node, out int existing))
        {
            if (_nodes[existing].IsVisiting)
            {
                throw new InvalidOperationException(
                    "A render-node ChildNodes cycle was detected while preparing cache lifecycle state.");
            }

            return existing;
        }

        int index = _nodeCount;
        if (index == _nodes.Length)
        {
            int capacity = Math.Max(16, index * 2);
            Array.Resize(ref _nodes, capacity);
            Array.Resize(ref _postOrder, capacity);
        }

        _nodeCount++;
        _nodes[index] = new NodeState
        {
            Node = node,
            WasDirty = node.HasChanges,
            ObservedChangeVersion = node.ChangeVersion,
            IsVisiting = true,
        };
        _indexes.Add(node, index);
        int firstPending = _pendingChildren.Count;
        try
        {
            ReadOnlySpan<RenderNode> children = node.ChildNodes;
            for (int i = 0; i < children.Length; i++)
            {
                RenderNode child = children[i];
                ArgumentNullException.ThrowIfNull(child);
                _pendingChildren.Add(Collect(child));
            }
        }
        finally
        {
            _nodes[index].IsVisiting = false;
        }

        // The children of the nodes below were moved out already, so this node's are the last ones pending.
        int childCount = _pendingChildren.Count - firstPending;
        if (_childCount + childCount > _children.Length)
            Array.Resize(ref _children, Math.Max(Math.Max(16, _children.Length * 2), _childCount + childCount));

        _pendingChildren.CopyTo(firstPending, _children, _childCount, childCount);
        _pendingChildren.RemoveRange(firstPending, childCount);
        _nodes[index].FirstChild = _childCount;
        _nodes[index].ChildCount = childCount;
        _childCount += childCount;
        _postOrder[_postOrderCount++] = index;
        return index;
    }

    private struct NodeState
    {
        public RenderNode Node;
        public long ObservedChangeVersion;
        public int FirstChild;
        public int ChildCount;
        public bool WasDirty;
        public bool IsVisiting;
        public bool IsInvalidated;
        public bool ChangedDuringRequest;
    }
}
