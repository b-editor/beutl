namespace Beutl.NodeGraph;

public interface INodeMonitor : INodeMember
{
    NodeMonitorContentKind ContentKind { get; }

    IProperty<bool> IsEnabled { get; }

    event EventHandler? ContentChanged;
}
