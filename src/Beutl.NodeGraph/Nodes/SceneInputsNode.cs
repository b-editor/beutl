using System.Diagnostics.CodeAnalysis;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.NodeGraph.Composition;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes;

/// <summary>
/// Gives the values of the inputs of the scene that the graph is in. Where another scene shows that one with values of its own, these come out.
/// </summary>
public sealed partial class SceneInputsNode : GraphNode, IDynamicPortNode
{
    private readonly SceneInputPorts _ports;

    public SceneInputsNode()
    {
        ScanProperties<SceneInputsNode>();
        _ports = new SceneInputPorts(this, static () => 0, CreatePort);
    }

    internal interface IValuePort : ISceneInputPort, IOutputPort
    {
        void LinkTo(Guid objectId, string propertyName);

        // The property of the input that the port gives, or null while the input is not there.
        IProperty? FindProperty();

        IItemValue Read(EvaluationContext context);

        void Load(IItemValue value, CompositionContext context);
    }

    /// <summary>Gives one property of the value of an input, which its expression refers to.</summary>
    public sealed class ValuePort<T> : OutputPort<T>, IValuePort
    {
        public ValuePort()
        {
            ScanProperties<ValuePort<T>>();
            HideProperty(Value);
        }

        public IExpressionProperty<T> Value { get; } = Beutl.Property.CreateExpression<T>();

        bool ISceneInputPort.IsConnected => Connections.Count > 0;

        bool ISceneInputPort.StandsFor(SceneInput input, IProperty property)
            => Value.Expression is ReferenceExpression<T> link
               && link.ObjectId == input.Holder.Value?.Id.Value
               && link.PropertyPath == property.Name
               && property.ValueType == typeof(T);

        void ISceneInputPort.Rename(string name, string label)
        {
            Name.Value = name;
            if (Display.Value?.Name != label) Display.Value = SceneInputPorts.CreateDisplay(label);
        }

        void IValuePort.LinkTo(Guid objectId, string propertyName)
            => Value.Expression = new ReferenceExpression<T>(objectId, propertyName);

        IProperty? IValuePort.FindProperty()
            => Value.Expression is ReferenceExpression<T> link
                ? this.FindHierarchicalParent<Scene>()?.Inputs
                    .FirstOrDefault(input => input.Holder.Value?.Id.Value == link.ObjectId)?.GetValueProperties()
                    .FirstOrDefault(property => property.Name == link.PropertyPath)
                : null;

        IItemValue IValuePort.Read(EvaluationContext context) => new ItemValue<T> { Value = Value.Evaluate(context) };

        void IValuePort.Load(IItemValue value, CompositionContext context)
        {
            if (Connections.Count > 0 && value is ItemValue<T> typed)
                typed.Value = Value.Evaluate(context);
        }
    }

    public NodePortLocation PossibleLocation => NodePortLocation.Right;

    // A new port is a new input, which is an edit of the scene: the editor makes it, and the port follows.
    bool IDynamicPortNode.AddNodePort(INodePort port, [NotNullWhen(true)] out Connection? connection)
    {
        connection = null;
        return false;
    }

    protected override void OnAttachedToHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnAttachedToHierarchy(args);
        if (this.FindHierarchicalParent<Scene>() is { } scene) _ports.Follow(scene);
    }

    protected override void OnDetachedFromHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnDetachedFromHierarchy(args);
        _ports.Leave();
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        RestoreDynamicPorts<IValuePort>(context);
    }

    internal IOutputPort? FindPort(IProperty property)
        => Items.OfType<IValuePort>().FirstOrDefault(port => ReferenceEquals(port.FindProperty(), property));

    private static ISceneInputPort CreatePort(SceneInput input, IProperty property)
    {
        var port = (IValuePort)Activator.CreateInstance(typeof(ValuePort<>).MakeGenericType(property.ValueType))!;
        port.LinkTo(input.Holder.Value!.Id.Value, property.Name);
        return port;
    }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            for (int i = 0; i < Members.Length; i++)
                (Members[i] as IValuePort)?.Load(ItemValues[i], context);
        }
    }
}
