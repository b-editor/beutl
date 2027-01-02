using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes;

public partial class LayerInputNode : GraphNode, IDynamicPortNode
{
    public NodePortLocation PossibleLocation => NodePortLocation.Right;

    public interface ILayerInputPort : IOutputPort, IDynamicPort
    {
        void SetupProperty(string propertyName);
    }

    // Earlier builds also wrote the adapter type under Target, which nothing has read since dbf5054eb. It is dropped
    // rather than kept as an unknown member.
    [DroppedMembers("Target")]
    public class LayerInputPort<T> : OutputPort<T>, ILayerInputPort
    {
        public LayerInputPort()
        {
            Connections.Attached += connection => GroupPortLabel.Restore(this, FindInner(connection));
            Name.ValueChanged += (_, _) =>
            {
                GroupPortLabel.Update(this, Connections.Select(FindInner));
                ReflectDisplay(Display.Value);
            };
            Display.ValueChanged += (_, _) => ReflectDisplay(Display.Value);
        }

        public override void NotifyConnected(Connection connection)
        {
            base.NotifyConnected(connection);
            GroupPortLabel.Take(this, FindInner(connection));
        }

        private static InputPort<T>? FindInner(Reference<Connection> connection) => connection.Value?.Input.Value.Value as InputPort<T>;

        // The property panel shows the value with the same name as the graph.
        private void ReflectDisplay(DisplayAttribute? display)
        {
            if ((display?.GetName() ?? Name.Value) is { Length: > 0 } name)
            {
                PropertyAdapter?.DisplayName = name;
            }

            if (display?.GetDescription() is { } description)
            {
                PropertyAdapter?.Description = description;
            }
        }

        public void SetupProperty(string propertyName)
        {
            SetPropertyAdapterCore(new NodePropertyAdapter<T>(propertyName));

            ReflectDisplay(Display.Value);
        }

        public override void Serialize(ICoreSerializationContext context)
        {
            base.Serialize(context);
            PropertyAdapter?.Serialize(context);
        }

        public override void Deserialize(ICoreSerializationContext context)
        {
            base.Deserialize(context);
            string? name = context.GetValue<string>("Property");

            if (name != null)
            {
                SetupProperty(name);

                PropertyAdapter?.Deserialize(context);
            }
        }
    }

    public bool AddNodePort(INodePort port, [NotNullWhen(true)] out Connection? connection)
    {
        var graphModel = this.FindRequiredHierarchicalParent<GraphModel>();
        connection = null;
        if (port is IInputPort { AssociatedType: { } valueType } inputNodePort)
        {
            Type type = typeof(LayerInputPort<>).MakeGenericType(valueType);

            if (Activator.CreateInstance(type) is ILayerInputPort outputNodePort)
            {
                outputNodePort.SetupProperty(inputNodePort.Name.Value);
                outputNodePort.Property?.SetValue(ObjectRegeneration.CopyOwnedValue(
                    inputNodePort is SceneNode.IInputValuePort placed ? placed.ReadShown() : inputNodePort.Property?.GetValue()));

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
        RestoreDynamicPorts<ILayerInputPort>(context);
    }
}
