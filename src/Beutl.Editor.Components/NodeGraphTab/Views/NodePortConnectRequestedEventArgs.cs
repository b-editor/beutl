using Beutl.Editor.Components.NodeGraphTab.ViewModels;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public class NodePortConnectRequestedEventArgs(NodePortViewModel target) : EventArgs
{
    public NodePortViewModel Target { get; } = target;

    public bool IsConnected { get; set; }
}
