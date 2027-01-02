using System.Collections.Specialized;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Beutl.NodeGraph.Composition;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes;

// The inputs of the scene that the node draws. As for a scene on the timeline, the node can give each a value of its own, and here a
// wire can give it as well.
public partial class SceneNode : IScenePlacement
{
    private readonly SceneInputPorts _inputPorts;
    private Project? _project;

    internal interface IInputValuePort : ISceneInputPort, IInputPort
    {
        Guid InputId { get; }

        string PropertyName { get; }

        void Assign(SceneInput input, IProperty property);

        // What takes the place of property while the scene is drawn, with the value that Feed gives it.
        IProperty? CreateStandIn(EngineObject holder);

        void Feed(IProperty standIn, IItemValue value);

        // What the node shows without a wire, at the start of its element.
        object? ReadShown();
    }

    /// <summary>Gives one property of the value of an input of the scene. Without a wire, <see cref="InputValues"/> or the scene gives it.</summary>
    public sealed class InputValuePort<T> : InputPort<T>, IInputValuePort
    {
        [NotAutoSerialized]
        [NotTracked]
        public Guid InputId { get; private set; }

        [NotAutoSerialized]
        [NotTracked]
        public string PropertyName { get; private set; } = "";

        bool ISceneInputPort.IsConnected => !Connection.Value.IsNull;

        bool ISceneInputPort.StandsFor(SceneInput input, IProperty property)
            => InputId == input.Id.Value && PropertyName == property.Name && property.ValueType == typeof(T);

        // The names of the other ports of the node are taken, and files find a port by its name.
        void ISceneInputPort.Rename(string name, string label)
        {
            Name.Value = "Input:" + name;
            if (Display.Value?.Name != label) Display.Value = SceneInputPorts.CreateDisplay(label);
        }

        void IInputValuePort.Assign(SceneInput input, IProperty property)
        {
            InputId = input.Id.Value;
            PropertyName = property.Name;
        }

        IProperty? IInputValuePort.CreateStandIn(EngineObject holder)
        {
            if (holder.Properties.FirstOrDefault(item => item.Name == PropertyName) is not IExpressionProperty<T> property) return null;

            property.Expression = new NodePortExpression<T>();
            return property;
        }

        // An expression, as a value would take an object that the wire gives away from where it is.
        void IInputValuePort.Feed(IProperty standIn, IItemValue value)
        {
            if (value is ItemValue<T> typed && standIn is IExpressionProperty<T> { Expression: NodePortExpression<T> expression })
                expression.Value = typed.Value;
        }

        object? IInputValuePort.ReadShown()
        {
            if (this.FindHierarchicalParent<SceneNode>() is not { ShownScene: { } scene } node
                || scene.Inputs.FirstOrDefault(input => input.Id.Value == InputId) is not { } input
                || input.GetValueProperties().FirstOrDefault(item => item.Name == PropertyName) is not IExpressionProperty<T> property)
            {
                return default(T);
            }

            if (input.Holder.Value is { } holder && node.CreateStandIns(scene)?.GetValueOrDefault(holder.Id.Value) is { } own
                && own.FirstOrDefault(item => item.Name == PropertyName) is IExpressionProperty<T> standIn)
            {
                return standIn.Evaluate(new EvaluationContext(node.Start));
            }

            return property.Evaluate(node.CreateInputContext(scene, node.Start));
        }

        public override void Serialize(ICoreSerializationContext context)
        {
            base.Serialize(context);
            context.SetValue(nameof(InputId), InputId);
            context.SetValue(nameof(PropertyName), PropertyName);
        }

        public override void Deserialize(ICoreSerializationContext context)
        {
            base.Deserialize(context);
            InputId = context.GetValue<Guid>(nameof(InputId));
            PropertyName = context.GetValue<string>(nameof(PropertyName)) ?? "";
        }
    }

    // The values this node gives to the inputs of the scene. Saved only when there are any.
    [NotAutoSerialized]
    [SuppressResourceClassGeneration]
    public IListProperty<SceneInputValue> InputValues { get; } = new ListProperty<SceneInputValue>();

    IExpressionProperty<Scene?> IScenePlacement.ReferencedScene => Object.Value.ReferencedScene;

    IProperty<TimeRange> IScenePlacement.TimeRange => TimeRange;

    IReadOnlyList<IProperty> IScenePlacement.TimeMapping => [];

    // Time says which moment is there, whatever the time of the graph is.
    bool IScenePlacement.RunsWithTimeline => false;

    // What a wire gives to Time is not known here.
    SceneClock IScenePlacement.CreateClock(Scene scene, MediaTime time)
    {
        MediaTime moment = Time.Property is NodePropertyAdapter<MediaTime> { Animation: { } animation }
            ? animation.GetAnimatedValue(animation.UseGlobalClock.Value ? time : animation.ToScene(time - Start))
            : Time.Property?.GetValue() ?? MediaTime.Zero;
        return SceneClock.CreateShifted(time - scene.FromWindowTime(moment));
    }

    // The scene that the node draws, or null while there is none.
    internal Scene? ShownScene => _inputPorts.Scene;

    // Hidden, but a list like any other for what edits the node.
    internal override bool IsBaseField(IProperty property)
        => !ReferenceEquals(property, InputValues) && base.IsBaseField(property);

    protected override void OnAttachedToHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnAttachedToHierarchy(args);
        Object.Value.ReferencedScene.Edited += OnReferencedSceneEdited;
        _project = this.FindHierarchicalParent<Project>();
        if (_project is not null) _project.Items.CollectionChanged += OnProjectItemsChanged;
        FollowScene();
    }

    protected override void OnDetachedFromHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnDetachedFromHierarchy(args);
        Object.Value.ReferencedScene.Edited -= OnReferencedSceneEdited;
        if (_project is not null) _project.Items.CollectionChanged -= OnProjectItemsChanged;
        _project = null;
        _inputPorts.Leave();
    }

    private void FollowScene() => _inputPorts.Follow(SceneReference.Find(_project, Object.Value.ReferencedScene));

    private void OnProjectItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => FollowScene();

    private void OnReferencedSceneEdited(object? sender, EventArgs e)
    {
        Scene? scene = SceneReference.Find(_project, Object.Value.ReferencedScene);
        if (ReferenceEquals(scene, _inputPorts.Scene)) return;

        // The wires to the inputs of the scene before go with it. While a scene is only missing, they wait for it.
        if (!HistoryReplay.IsActive && (scene is not null || Object.Value.ReferencedScene.Expression is null)
            && this.FindHierarchicalParent<GraphModel>() is { } graph)
        {
            foreach (IInputValuePort port in Items.OfType<IInputValuePort>().ToArray())
            {
                if (scene?.Inputs.Any(input => input.Id.Value == port.InputId) != true)
                    graph.DisconnectPort(port);
            }
        }

        FollowScene();
    }

    private static ISceneInputPort CreateInputPort(SceneInput input, IProperty property)
    {
        var port = (IInputValuePort)Activator.CreateInstance(typeof(InputValuePort<>).MakeGenericType(property.ValueType))!;
        port.Assign(input, property);
        return port;
    }

    public partial class Resource
    {
        // The properties that hold what the wires give, by the port.
        private readonly Dictionary<IInputValuePort, IProperty?> _wired = [];

        // The values go by the time of the graph, not by the moment of the scene that Time names.
        private ObjectSubstitution? CreateSubstitution(SceneNode node, Scene scene, MediaTime sceneTime, GraphCompositionContext context)
        {
            IReadOnlyDictionary<Guid, IReadOnlyList<IProperty>>? own = node.CreateStandIns(scene);
            Dictionary<Guid, IReadOnlyList<IProperty>>? all = null;
            for (int i = 0; i < Members.Length; i++)
            {
                if (Members[i] is not IInputValuePort port || !context.HasConnection(port)
                    || scene.Inputs.FirstOrDefault(input => input.Id.Value == port.InputId)?.Holder.Value is not { } holder)
                {
                    continue;
                }

                if (!_wired.TryGetValue(port, out IProperty? standIn))
                    _wired[port] = standIn = port.CreateStandIn((EngineObject)Activator.CreateInstance(holder.GetType())!);
                if (standIn is null) continue;

                port.Feed(standIn, ItemValues[i]);
                all ??= own is null ? [] : new(own);
                IReadOnlyList<IProperty> others = all.GetValueOrDefault(holder.Id.Value) ?? [];
                all[holder.Id.Value] = [standIn, .. others.Where(property => property.Name != standIn.Name)];
            }

            return (all ?? own) is { } standIns ? new ObjectSubstitution(standIns, context.Time - sceneTime, context.Substitution) : null;
        }
    }
}
