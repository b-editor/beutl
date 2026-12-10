namespace Beutl.Graphics.Rendering;

/// <summary>
/// What a recording was made from: every node it records through, and the recording node when that counts too, each with
/// the change version it had when its recording was taken.
/// </summary>
/// <remarks>
/// A node reports a change through <see cref="RenderNode.MarkChanged"/> whenever it would record something else, and a
/// node made in another's place has an <see cref="RenderNode.Id"/> of its own, so two equal stamps of a node stand for
/// the same recording. Its pixels then differ only where the request places it differently, which the stamp does not
/// describe. The render cache rests on the same reports.
/// </remarks>
internal sealed class RenderInputStamp : IEquatable<RenderInputStamp>
{
    [ThreadStatic]
    private static Stack<RenderNode>? t_pending;

    [ThreadStatic]
    private static HashSet<RenderNode>? t_visited;

    // An id and a change version for each node, in the order a walk first reaches them.
    private readonly long[] _nodes;
    private readonly int _hash;

    private RenderInputStamp(long[] nodes)
    {
        _nodes = nodes;
        var hash = new HashCode();
        foreach (long value in nodes)
            hash.Add(value);
        _hash = hash.ToHashCode();
    }

    /// <summary>
    /// Stamps the nodes <paramref name="node"/> records through, as they stand, which has to be after they recorded.
    /// </summary>
    /// <remarks>
    /// Recording walks children before their parent, so a node stamps its inputs from its own <c>Process</c>. The node
    /// itself is left out: what it records over its inputs does not change them. A node that several parents reach is
    /// stamped once, since a change to the structure is reported by the node whose children changed.
    /// </remarks>
    public static RenderInputStamp CaptureInputs(RenderNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        Stack<RenderNode> pending = t_pending ??= new Stack<RenderNode>();
        HashSet<RenderNode> visited = t_visited ??= new HashSet<RenderNode>(ReferenceEqualityComparer.Instance);
        var nodes = new List<long>();
        try
        {
            visited.Add(node);
            PushChildren(pending, node);
            while (pending.TryPop(out RenderNode? current))
            {
                if (!visited.Add(current))
                    continue;

                nodes.Add(current.Id);
                nodes.Add(current.ChangeVersion);
                PushChildren(pending, current);
            }

            return new RenderInputStamp([.. nodes]);
        }
        finally
        {
            pending.Clear();
            visited.Clear();
        }
    }

    /// <summary>Adds <paramref name="node"/> itself to a stamp of its inputs, for what it records over them.</summary>
    public RenderInputStamp WithNode(RenderNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        long[] nodes = new long[_nodes.Length + 2];
        nodes[0] = node.Id;
        nodes[1] = node.ChangeVersion;
        _nodes.CopyTo(nodes, 2);
        return new RenderInputStamp(nodes);
    }

    private static void PushChildren(Stack<RenderNode> pending, RenderNode node)
    {
        ReadOnlySpan<RenderNode> children = node.ChildNodes;
        for (int index = children.Length - 1; index >= 0; index--)
            pending.Push(children[index]);
    }

    public bool Equals(RenderInputStamp? other)
        => other is not null
           && (ReferenceEquals(this, other)
               || (_hash == other._hash && _nodes.AsSpan().SequenceEqual(other._nodes)));

    public override bool Equals(object? obj) => obj is RenderInputStamp other && Equals(other);

    public override int GetHashCode() => _hash;
}
