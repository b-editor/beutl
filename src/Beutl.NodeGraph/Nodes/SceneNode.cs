using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.NodeGraph.Composition;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes;

/// <summary>
/// Draws another scene at the absolute moment its time input names, as the video node draws a clip. Its output is an ordinary picture: it can be transformed or
/// filtered.
/// </summary>
public partial class SceneNode : GraphNode
{
    public SceneNode()
    {
        ScanProperties<SceneNode>();
        HideProperty(Object);
        Output = AddOutput<DrawableRenderNode?>("Output", NodePortDisplays.Output);
        Object.Value = new SceneDrawable();
        Object.Value.AlignmentX.Value = Media.AlignmentX.Left;
        Object.Value.AlignmentY.Value = Media.AlignmentY.Top;
        PinTimeToReferencedScene();
        AddInput(Object.Value, Object.Value.ReferencedScene);
        Time = AddInput<MediaTime>("Time", NodePortDisplays.Time);
        ErrorMonitor = AddTextMonitor("Error", NodePortDisplays.Error);
        _inputPorts = new SceneInputPorts(this, () => Items.IndexOf(Time) + 1, CreateInputPort);
    }

    public OutputPort<DrawableRenderNode?> Output { get; }

    /// <summary>The moment of the referenced scene to draw; animate it to play the scene.</summary>
    public InputPort<MediaTime> Time { get; }

    public NodeMonitor<string?> ErrorMonitor { get; }

    [NotAutoSerialized]
    [SuppressResourceClassGeneration]
    public IProperty<SceneDrawable> Object { get; } = new ValueOnlyProperty<SceneDrawable>(null!) { AffectsRender = false };

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        context.SetValue("Object", Object.Value);
        this.SerializeInputValues(context);
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        RestoreDynamicPorts<IInputValuePort>(context, nameof(IInputValuePort.InputId));
        context.Populate("Object", Object.Value);
        PinTimeToReferencedScene();
        this.DeserializeInputValues(context);
    }

    /// <summary>
    /// Makes <see cref="Time"/> the referenced scene's own time. A nested object otherwise takes
    /// the time range of the element hosting the graph, and the scene drawable subtracts that
    /// start; anchored at zero, the time it is given is the time it draws, whatever the element.
    /// </summary>
    private void PinTimeToReferencedScene()
    {
        Object.Value.IsTimeAnchor.Value = true;
        Object.Value.TimeRange.Value = new Media.TimeRange(MediaTime.Zero, MediaTime.FromSeconds(3650 * 86400));
    }

    public partial class Resource
    {
        private SceneDrawable.Resource? _sceneResource;

        /// <summary>The scene's resource as last updated, for tests.</summary>
        internal SceneDrawable.Resource? SceneResource => _sceneResource;

        public override void Update(GraphCompositionContext context)
        {
            var node = RequireOriginal();
            // The referenced scene is evaluated at the absolute time Time names, with this
            // render's settings, whether Time is typed or comes from another node.
            var sceneContext = new CompositionContext(Time)
            {
                DisableResourceShare = context.DisableResourceShare,
                Conditions = context.Conditions,
            };

            // A scene that contains this graph draws one copy of itself here, as the scene element does.
            _sceneResource ??= new SceneDrawable.Resource();
            _sceneResource.Substitute = (scene, sceneTime) => CreateSubstitution(node, scene, sceneTime, context);
            bool versionBumped = false;
            _sceneResource.Reconcile(node.Object.Value, sceneContext, ref versionBumped);

            DrawableRenderNode? output = Output;
            if (output == null || output.IsDisposed)
                output = new DrawableRenderNode(_sceneResource);
            else
                output.Update(_sceneResource);

            Size size = _sceneResource.Measure(Size.Infinity);
            using (var gc2d = new GraphicsContext2D(output, size))
            {
                _sceneResource.Render(gc2d);
            }

            Output = output;
        }

        private void ReleaseOutput()
        {
            Output?.Dispose();
            Output = null;
            _sceneResource?.Dispose();
            _sceneResource = null;
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
                ReleaseOutput();
        }
    }
}
