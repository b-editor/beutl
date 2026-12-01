namespace Beutl.NodeGraph;

// What holds a graph as its model, so that code finding a graph's owner names no concrete type.
internal interface INodeGraphHost
{
    IExpressionProperty<GraphModel?> Model { get; }
}
