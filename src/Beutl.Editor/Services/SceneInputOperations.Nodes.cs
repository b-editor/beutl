using System.Numerics;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Vector = Beutl.Graphics.Vector;

namespace Beutl.Editor.Services;

// In a node graph an input reaches a field through a wire from a "Scene inputs" node.
internal static partial class SceneInputOperations
{
    // Between a node that is added and the one it is connected to.
    private const double NodeGap = 60;

    // About what the header and each row of a node take.
    private const double NodeHeaderHeight = 32;
    private const double NodeRowHeight = 32;

    // The types besides numbers, enums, texts and switches that a value of a port can have for an input to hold it.
    private static readonly HashSet<Type> s_portValueTypes =
    [
        typeof(Color), typeof(GradingColor), typeof(Point), typeof(Size), typeof(Vector), typeof(Rect), typeof(PixelPoint),
        typeof(PixelSize), typeof(PixelRect), typeof(RelativePoint), typeof(RelativeRect), typeof(Thickness), typeof(CornerRadius),
        typeof(Vector2), typeof(Vector3), typeof(Vector4), typeof(MediaTime), typeof(Rational),
    ];

    // The port at the field that edits the value of field, or null when it has none or a wire cannot come to it now.
    public static IInputPort? FindFreePort(GraphNode node, IPropertyAdapter field)
        => FindPort(node, field) is { } port && port is not IListInputPort && port.Connection.Value.IsNull && node.CanConnectInput(port)
            ? port
            : null;

    private static IInputPort? FindPort(GraphNode node, IPropertyAdapter field)
    {
        IProperty? property = field.GetEngineProperty();
        // The field for an input of the scene that the node draws, whose port has no property until a wire comes.
        if (property?.GetOwnerObject() is IHierarchical { HierarchicalParent: SceneInputValue value })
        {
            return node.Items.OfType<SceneNode.IInputValuePort>()
                .FirstOrDefault(port => port.InputId == value.InputId.Value && port.PropertyName == property.Name);
        }

        return node.EnumerateMembers().OfType<IInputPort>().FirstOrDefault(port => ReferenceEquals(port.Property, field)
            || property is not null && ReferenceEquals(port.Property?.GetEngineProperty(), property));
    }

    // The properties of the inputs of scene that port can take as they are, in the order of the scene.
    public static IReadOnlyList<(SceneInput Input, IProperty Property)> FindConnectable(Scene scene, IInputPort port)
        => port.AssociatedType is not { } type
            ? []
            :
            [
                .. scene.Inputs.SelectMany(input => input.GetValueProperties().Select(property => (input, property)))
                    .Where(item => item.property.ValueType == type
                        || ItemValueHelper.IsNumber(type) && ItemValueHelper.IsNumber(item.property.ValueType)),
            ];

    // Connects port to the "Scene inputs" node of its graph, which is added when there is none.
    public static void Connect(IInputPort port, IProperty property)
    {
        GraphNode target = port.FindRequiredHierarchicalParent<GraphNode>();
        GraphModel graph = target.FindRequiredHierarchicalParent<GraphModel>();
        if (FindOrAddInputsNode(graph, target).FindPort(property) is { } output)
            graph.Connect(port, output);
    }

    // Connects port to a new input of its scene that holds what its field shows at time, and its keyframes.
    public static bool ConnectNew(IInputPort port, MediaTime time, SceneInputsNode? node = null)
    {
        if (!CanCreateFrom(port) || port.FindHierarchicalParent<Scene>() is not { } scene) return false;

        SceneInput input = CreateFrom(scene, port, time);
        GraphNode target = port.FindRequiredHierarchicalParent<GraphNode>();
        GraphModel graph = target.FindRequiredHierarchicalParent<GraphModel>();
        graph.Connect(port, (node ?? FindOrAddInputsNode(graph, target)).FindPort(input.GetValueProperties()[0])!);
        return true;
    }

    public static bool CanCreateFrom(IInputPort port)
    {
        if (port is IListInputPort || port.AssociatedType is not { } type || HoldsObject(type)
            || port.FindHierarchicalParent<Scene>() is null)
        {
            return false;
        }

        if (port is SceneNode.IInputValuePort placed) return FindPlacedInput(placed) is not null;

        return port.Property?.GetEngineProperty() is { } property
            ? property is IExpressionProperty { IsReference: false } && CanCreate([property])
            : port.Property is not null
              && (type.IsEnum || type == typeof(bool) || type == typeof(string) || ItemValueHelper.IsNumber(type)
                  || s_portValueTypes.Contains(type));
    }

    private static SceneInput CreateFrom(Scene scene, IInputPort port, MediaTime time)
    {
        GraphNode node = port.FindRequiredHierarchicalParent<GraphNode>();
        Element? element = node.FindHierarchicalParent<Element>();
        string name = port.Display.Value?.GetName() ?? port.Name.Value;
        if (port is SceneNode.IInputValuePort placed && FindPlacedInput(placed) is { } input)
        {
            using var shown = new PlacedSceneInput((SceneNode)node, ((SceneNode)node).ShownScene!, input, () => time);
            return Create(scene, [shown.Value.GetValueProperties().First(item => item.Name == placed.PropertyName)], time, name, element);
        }

        if (port.Property!.GetEngineProperty() is { } property) return Create(scene, [property], time, name, element);

        var holder = (EngineObject)Activator.CreateInstance(typeof(PortValueHolder<>).MakeGenericType(port.AssociatedType!))!;
        IProperty value = holder.Properties.First(item => item.Name == nameof(PortValueHolder<>.Value));
        value.Value = ObjectRegeneration.CopyOwnedValue(port.Property.GetValue());
        if ((port.Property as IAnimatablePropertyAdapter)?.Animation is { } animation)
        {
            object copy = ObjectRegeneration.CopyOwnedValue(animation)!;
            ElementStructureService.MoveLocalKeyFrames(copy, key => key + node.Start);
            value.SetPropertyAnimation((IPropertyAnimation)copy);
        }

        return Add(scene, holder, [value.Name], CreateName(scene, element, name));
    }

    private static SceneInput? FindPlacedInput(SceneNode.IInputValuePort port)
        => port.FindHierarchicalParent<SceneNode>()?.ShownScene?.Inputs.FirstOrDefault(input => input.Id.Value == port.InputId);

    // The wires that the value of input goes through.
    public static IReadOnlyList<Connection> FindWires(Scene scene, SceneInput input)
    {
        IReadOnlyList<IProperty> properties = input.GetValueProperties();
        return
        [
            .. ChildObjects.Walk(scene.Children, static obj => obj is ProjectItem).OfType<SceneInputsNode.IValuePort>()
                .Where(port => port.IsConnected && port.FindProperty() is { } property && properties.Contains(property))
                .SelectMany(port => port.Connections.Select(connection => connection.Value).OfType<Connection>()),
        ];
    }

    // Takes a wire of an input away and leaves in the field what the input gives, and its keyframes.
    public static void Disconnect(Connection connection, MediaTime time)
    {
        if (connection.FindHierarchicalParent<GraphModel>() is not { } graph) return;

        var port = connection.Input.Value.Value as IInputPort;
        var output = connection.Output.Value.Value as SceneInputsNode.IValuePort;
        graph.Disconnect(connection);
        if (port is null or IListInputPort || output?.FindProperty() is not { } from) return;

        if (port is SceneNode.IInputValuePort placed)
        {
            if (port.FindHierarchicalParent<SceneNode>() is not { ShownScene: { } shownScene } node || FindPlacedInput(placed) is not { } input) return;

            using var shown = new PlacedSceneInput(node, shownScene, input, () => time);
            shown.Keep();
            Take(shown.Value.GetValueProperties().FirstOrDefault(item => item.Name == placed.PropertyName));
        }
        else if (port.Property?.GetEngineProperty() is { } property)
        {
            Take(property);
        }
        else if (port.Property is { } field)
        {
            field.SetValue(Convert());
            if (field is not IAnimatablePropertyAdapter animatable) return;

            // As above, for the keyframes of the port.
            animatable.Animation = null;
            if (from.ValueType == port.AssociatedType && from.GetPropertyAnimation() is IKeyFrameAnimation animation)
            {
                var copy = (IKeyFrameAnimation)ObjectRegeneration.CopyOwnedValue(animation)!;
                ElementStructureService.MoveLocalKeyFrames(copy, key => key - (port.FindHierarchicalParent<GraphNode>()?.Start ?? MediaTime.Zero));
                animatable.Animation = copy;
            }
        }

        void Take(IProperty? to)
        {
            if (to is null) return;

            // What the field had before the wire came would hide the value.
            if (to is IExpressionProperty { HasExpression: true } expression) expression.Expression = null;
            if (to.ValueType == from.ValueType)
            {
                TakeValue(from, to, time);
                return;
            }

            to.SetPropertyAnimation(null);
            to.Value = Convert();
        }

        object? Convert()
        {
            using IItemValue value = port.CreateItemValue();
            value.PropagateFrom(output.Read(new EvaluationContext(time)));
            return ObjectRegeneration.CopyOwnedValue(value.GetBoxed());
        }
    }

    private static SceneInputsNode FindOrAddInputsNode(GraphModel graph, GraphNode target)
    {
        if (graph.Nodes.OfType<SceneInputsNode>().FirstOrDefault() is { } existing) return existing;

        var node = new SceneInputsNode();
        graph.Nodes.Add(node);
        node.Position.Value = FindPlace(graph, node, target);
        return node;
    }

    // To the left of target, as far as it takes to lie on no other node.
    private static (double X, double Y) FindPlace(GraphModel graph, SceneInputsNode node, GraphNode target)
    {
        double y = target.Position.Value.Y;
        double x = target.Position.Value.X - node.EditorWidth - NodeGap;
        double height = GetHeight(node);
        while (graph.Nodes.FirstOrDefault(other => other != node && Overlaps(other)) is { } other)
            x = other.Position.Value.X - node.EditorWidth - NodeGap;
        return (x, y);

        bool Overlaps(GraphNode other)
            => other.Position.Value.X < x + node.EditorWidth + NodeGap / 2
               && other.Position.Value.X + (other.EditorSize.Value.Width ?? other.EditorWidth) > x
               && other.Position.Value.Y < y + height
               && other.Position.Value.Y + GetHeight(other) > y;

        static double GetHeight(GraphNode node) => NodeHeaderHeight + (node.IsExpanded.Value ? (node.Items.Count + 1) * NodeRowHeight : 0);
    }
}
