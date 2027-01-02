using Beutl.Composition;

namespace Beutl.NodeGraph.Composition;

public sealed class GraphCompositionContext : CompositionContext
{
    public GraphCompositionContext(MediaTime time) : base(time)
    {
    }

    internal GraphNode.Resource Resource { get; set; } = null!;

    internal GraphSnapshot Snapshot { get; set; } = null!;

    /// <summary>For a graph inside a group, the context the group itself is evaluated with.</summary>
    internal GraphCompositionContext? Outer { get; set; }

    /// <summary>The iteration of the shader loop being evaluated, including through groups inside it.</summary>
    internal Nodes.Shaders.ShaderLoopStep? LoopStep { get; set; }

    // What a graph takes from the context it is evaluated under, listed once so that no copy of it falls behind.
    internal void Inherit(CompositionContext context)
    {
        Time = context.Time;
        DisplayTime = context.DisplayTime;
        DisableResourceShare = context.DisableResourceShare;
        Conditions = context.Conditions;
        StandInTimeOffset = context.StandInTimeOffset;
        PropertyOverrides = context.PropertyOverrides;
    }

    public bool HasConnection(IInputPort port)
    {
        return Snapshot.HasInputConnection(Resource.SlotIndex, Resource.ItemIndexMap[port]);
    }

    public List<T?> CollectListInputValues<T>(ListInputPort<T> port)
    {
        var list = new List<T?>(port.Connections.Count);
        Snapshot.CollectListInputValues(Resource.SlotIndex, Resource.ItemIndexMap[port], list);
        return list;
    }
}
