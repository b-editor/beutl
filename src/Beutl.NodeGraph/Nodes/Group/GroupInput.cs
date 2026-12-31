using System.Diagnostics.CodeAnalysis;
using Beutl.NodeGraph.Composition;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes.Group;

public partial class GroupInput : GraphNode, IDynamicPortNode
{
    public NodePortLocation PossibleLocation => NodePortLocation.Right;

    public class GroupInputPort<T> : OutputPort<T>, IGroupPort, IDynamicPort
    {
        public GroupInputPort()
        {
            Connections.Attached += connection => GroupPortLabel.Restore(this, FindInner(connection));
            Name.ValueChanged += (_, _) => GroupPortLabel.Update(this, Connections.Select(FindInner));
        }

        public override void NotifyConnected(Connection connection)
        {
            base.NotifyConnected(connection);
            GroupPortLabel.Take(this, FindInner(connection));
        }

        private static InputPort<T>? FindInner(Reference<Connection> connection) => connection.Value?.Input.Value.Value as InputPort<T>;
    }

    public virtual bool AddNodePort(INodePort port, [NotNullWhen(true)] out Connection? connection)
    {
        var graphModel = this.FindRequiredHierarchicalParent<GraphModel>();
        connection = null;
        if (port is IInputPort { AssociatedType: { } valueType } inputNodePort)
        {
            Type type = typeof(GroupInputPort<>).MakeGenericType(valueType);

            if (Activator.CreateInstance(type) is IOutputPort outputNodePort)
            {
                connection = graphModel.Connect(inputNodePort, outputNodePort);
                Items.Add(outputNodePort);
                return true;
            }
        }

        return false;
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        RestoreDynamicPorts<IOutputPort>(context);
    }

    public partial class Resource
    {
        public IItemValue[]? OuterInputValues { get; set; }

        public override void Update(GraphCompositionContext context)
        {
            if (OuterInputValues == null) return;

            for (int i = 0; i < ItemValues.Length && i < OuterInputValues.Length; i++)
            {
                ItemValues[i].PropagateFrom(OuterInputValues[i]);
            }
        }
    }
}
