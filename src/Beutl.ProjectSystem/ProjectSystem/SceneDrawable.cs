using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

[Display(Name = nameof(GraphicsStrings.SceneDrawable), ResourceType = typeof(GraphicsStrings))]
public sealed partial class SceneDrawable : Drawable, ITimeMappedSource
{
    public SceneDrawable()
    {
        ScanProperties<SceneDrawable>();
        MovePropertyBefore(FrameFit, Transform);
        // They belong in the fields of the scene's inputs, not in a list of their own.
        HideProperty(InputValues);
    }

    [Display(Name = nameof(GraphicsStrings.SceneDrawable_ReferencedScene), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Scene?> ReferencedScene { get; } = Property.CreateReference<Scene?>();

    [Display(Name = nameof(GraphicsStrings.SourceVideo_OffsetPosition), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<MediaTime> OffsetPosition { get; } = Property.CreateExpression<MediaTime>();

    [Display(Name = nameof(GraphicsStrings.FrameFit), Description = nameof(GraphicsStrings.FrameFit_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.Transform))]
    public IExpressionProperty<FrameFit> FrameFit { get; } = Property.CreateExpression(Media.FrameFit.None);

    // The values this placement gives to the inputs of the scene it draws. Saved only when there are any.
    [NotAutoSerialized]
    public IListProperty<SceneInputValue> InputValues { get; } = new ListProperty<SceneInputValue>();

    IExpressionProperty<float>? ITimeMappedSource.Speed => null;

    bool ITimeMappedSource.HasDynamicTimeline => SceneReference.IsDynamic(ReferencedScene);

    MediaTime? ITimeMappedSource.GetSourceDuration(DecoderRegistry decoders) => SceneReference.GetDuration(this, ReferencedScene);

    // Hidden, but a list like any other for what edits the drawable.
    internal override bool IsBaseField(IProperty property)
        => !ReferenceEquals(property, InputValues) && base.IsBaseField(property);

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        if (InputValues.Count > 0)
        {
            context.SetValue(nameof(InputValues), InputValues);
        }
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        if (context.GetValue<SceneInputValue[]>(nameof(InputValues)) is { } values)
        {
            InputValues.Replace(values);
        }
    }

    // Whether value holds properties the frame can substitute for input's, as CreateSubstitution uses them.
    internal static bool HasValueForSubstitution(SceneInputValue value, Scene scene)
        => value.GetValueProperties() is { Count: > 0 } && value.FindInput(scene)?.Holder.Value is not null;

    // The values that the scene has inputs for, each with the name of its input, in the order of the scene.
    internal IEnumerable<(SceneInputValue Value, string Name)> GetNamedInputValues()
        => InputValues.Count == 0 || SceneReference.Find(this, ReferencedScene) is not { } scene
            ? []
            : scene.Inputs.SelectMany(input => InputValues
                .Where(value => value.InputId.Value == input.Id.Value && HasValueForSubstitution(value, scene))
                .Take(1)
                .Select(value => (value, input.Name.Value)));

    // What the inputs of scene, which this placement draws, are read with while it shows time.
    internal EvaluationContext CreateInputContext(Scene scene, MediaTime time)
    {
        MediaTime sceneTime = scene.FromWindowTime(time - Start + OffsetPosition.Evaluate(new EvaluationContext(time)));
        return new EvaluationContext(sceneTime) { Substitution = CreateSubstitution(scene, time - sceneTime, null) };
    }

    // What stands in for the inputs of scene while this placement draws it. timeOffset leads from a time of scene to the one of the
    // scene that the placement is in, for which outer stands in.
    internal ObjectSubstitution? CreateSubstitution(Scene scene, MediaTime timeOffset, ObjectSubstitution? outer)
    {
        if (InputValues.Count == 0) return null;

        Dictionary<Guid, IReadOnlyList<IProperty>>? standIns = null;
        foreach (SceneInputValue value in InputValues)
        {
            // The scene's own value shows where it has no such input, and while the type of this holder is missing.
            if (value.GetValueProperties() is { Count: > 0 } properties && value.FindInput(scene)?.Holder.Value is { } holder)
                (standIns ??= []).TryAdd(holder.Id.Value, properties);
        }

        return standIns is null ? null : new ObjectSubstitution(standIns, timeOffset, outer);
    }

    // The scenes that scene references are drawing on the current flow. A filter effect's graph runs when the frame
    // renders, after the evaluation that built it has returned, so it takes the path along and resumes it there: a Scene
    // node in it then ends where a scene reference in the frame would.
    internal static SceneEvaluationGuard.Node? CaptureScenePath() => Resource.s_evaluatingScenes.Capture();

    internal static SceneEvaluationGuard.Scope ResumeScenePath(SceneEvaluationGuard.Node? path)
        => Resource.s_evaluatingScenes.Resume(path);

    // Top-level objects are anchors themselves. Below them only owned inputs
    // inheriting the element clock have their offsets advanced at a cut.
    private static bool SplitMovesOffset(SceneDrawable scene)
    {
        EngineObject child = scene;
        while (child.HierarchicalParent is EngineObject parent)
        {
            if (child.IsTimeAnchor.Value) return false;
            bool grouped = parent is INestedInputs container && container.NestedInputs.Contains(child);
            if (!grouped && !PaintInputs.Children(parent).Contains(child)) return false;
            child = parent;
        }
        return child.HierarchicalParent is Element;
    }

    private readonly record struct SceneBitmapParameters(Resource Resource, float OutputScale);

    private readonly struct CapturedCompositionFrame(CompositionFrame frame)
    {
        public readonly ImmutableArray<(EngineObject.Resource Resource, int Version)> Objects = [.. frame.Objects.Select(r => (r, r.Version))];
        public readonly PixelSize Size = frame.Size;

        public bool IsSame(CompositionFrame frame)
        {
            if (Size != frame.Size)
                return false;

            if (Objects.Length != frame.Objects.Length)
                return false;

            for (int i = 0; i < Objects.Length; i++)
            {
                var (resource, version) = Objects[i];

                var otherResource = frame.Objects[i];
                if (resource != otherResource || version != otherResource.Version)
                    return false;
            }

            return true;
        }
    }

    public partial class Resource
    {
        internal static readonly SceneEvaluationGuard s_evaluatingScenes = new();
        private SceneCompositor? _compositor;
        private MediaTime _start;

        public CompositionFrame? Frame { get; set; }

        private Size SceneSize => ReferencedScene?.FrameSize.Value.ToSize(1) ?? Size.Empty;

        protected override Size MeasureCore(Size availableSize) => FrameFit.CalculateSize(availableSize, SceneSize);

        protected override void OnDraw(GraphicsContext2D context)
        {
            var parameters = new SceneBitmapParameters(this, context.OutputScale);
            using (context.PushFrameFit(FrameFit, SceneSize))
            {
                context.DrawNode(
                    parameters,
                    static parameters => SceneBitmapRenderNode.Create(parameters),
                    static (node, parameters) => node.Update(parameters));
            }
        }

        partial void PostReconcile(SceneDrawable obj, CompositionContext context)
        {
            bool changed = false;
            if (_start != obj.Start)
            {
                _start = obj.Start;
                changed = true;
            }

            // A scene that shows itself, directly or through other scenes, draws one copy of itself: the reference that
            // would show a scene a third time on this path, inside that copy, draws nothing.
            Scene? scene = ReferencedScene;
            SceneEvaluationGuard.Scope scope = default;
            if (scene != null
                && !s_evaluatingScenes.TryEnter(scene, SceneCompositor.FindHolder(context, CompositionTarget.Graphics), out scope))
            {
                scene = null;
            }

            using (scope)
            {
                if (_compositor is { } previous && previous.Scene != scene && SceneReference.IsDynamic(obj.ReferencedScene))
                    previous.InvalidateOuterFrameCache();

                SceneCompositor.Refresh(ref _compositor, scene, obj, context);
                CapturedCompositionFrame? oldFrame = Frame != null ? new CapturedCompositionFrame(Frame.Value) : null;
                Frame = scene != null
                    ? EvaluateFrame(obj, scene, context.Time - obj.Start + OffsetPosition, context)
                    : null;

                // Particle drawables still keep their original offsets.
                // Hold their first picture only when the continued frame would be empty (#6276).
                if (scene != null && context.ContinuesBefore(obj) && !SplitMovesOffset(obj)
                    && !obj.OffsetPosition.HasExpression
                    && Frame?.Objects.Any(static item => item is Drawable.Resource) != true)
                {
                    Frame = EvaluateFrame(obj, scene, OffsetPosition, context);
                }

                context.ContainsScene3D |= Frame?.ContainsScene3D == true;

                if (oldFrame.HasValue && Frame.HasValue)
                {
                    changed |= !oldFrame.Value.IsSame(Frame.Value);
                }
                else if (oldFrame.HasValue != Frame.HasValue)
                {
                    changed = true;
                }

                if (changed)
                {
                    Version++;
                }
            }
        }

        // The embed plays the referenced scene's own window from the offset and element-local time, matching
        // the standalone renderer's FromWindowTime evaluation (#3603).
        private CompositionFrame? EvaluateFrame(SceneDrawable obj, Scene scene, MediaTime windowTime, CompositionContext context)
        {
            MediaTime sceneTime = scene.FromWindowTime(windowTime);
            return _compositor?.EvaluateGraphicsWithContext(
                sceneTime, context, obj.CreateSubstitution(scene, context.Time - sceneTime, context.Substitution));
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
            {
                _compositor?.Dispose();
                _compositor = null;
                Frame = null;
            }
        }
    }

    private class SceneBitmapRenderNode : ContainerRenderNode
    {
        private float _outputScale;
        private PixelSize _frameSize;

        public (Resource Resource, int Version)? Scene { get; private set; }

        /// <remarks>
        /// These children are built once, by the <see cref="GraphicsContext2D"/> that recorded the drawable,
        /// at whatever density that context carried. A later request rasterizing at a different one would
        /// otherwise replay a nested scene frozen at the first, while everything around it moved. Recording
        /// walks children before their parent, so this is the last moment they can still be rebuilt.
        /// </remarks>
        public override void PrepareForRequest(RenderNodePreparation preparation)
        {
            if (Scene is { } captured)
            {
                Update(new SceneBitmapParameters(captured.Resource, preparation.OutputScale));
            }
        }

        public static SceneBitmapRenderNode Create(SceneBitmapParameters parameters)
        {
            var node = new SceneBitmapRenderNode();
            try
            {
                node.Update(parameters);
                return node;
            }
            catch
            {
                node.Dispose();
                throw;
            }
        }

        public bool Update(SceneBitmapParameters parameters)
        {
            Resource resource = parameters.Resource;
            float outputScale = parameters.OutputScale;
            bool sceneChanged = !resource.Compare(Scene);
            bool scaleChanged = _outputScale != outputScale;
            if (!sceneChanged && !scaleChanged)
                return false;

            CompositionFrame? frame = resource.Frame;
            PixelSize frameSize = frame?.Size ?? default;
            bool rebuildAll = scaleChanged || frameSize != _frameSize;
            ReconcileChildren(frame, outputScale, rebuildAll);

            Scene = resource.Capture();
            _outputScale = outputScale;
            _frameSize = frameSize;
            MarkChanged();
            return true;
        }

        private void ReconcileChildren(
            CompositionFrame? frame,
            float outputScale,
            bool rebuildAll)
        {
            int childIndex = 0;
            if (frame is { } currentFrame)
            {
                Size canvasSize = currentFrame.Size.ToSize(1);
                foreach (EngineObject.Resource item in currentFrame.Objects)
                {
                    if (item is not Drawable.Resource drawableResource)
                        continue;

                    Drawable drawable = drawableResource.RequireOriginal();
                    DrawableRenderNode? node = childIndex < Children.Count
                        ? Children[childIndex] as DrawableRenderNode
                        : null;
                    bool canReuse = node?.Drawable is { } captured
                                    && ReferenceEquals(captured.Resource.GetOriginal(), drawable);
                    if (canReuse)
                    {
                        bool resourceChanged = !drawableResource.Compare(node!.Drawable);
                        if (resourceChanged || rebuildAll)
                        {
                            RebuildChild(
                                node,
                                drawable,
                                drawableResource,
                                canvasSize,
                                outputScale);
                        }
                    }
                    else
                    {
                        InstallNewChild(childIndex, drawable, drawableResource, canvasSize, outputScale);
                    }

                    childIndex++;
                }
            }

            if (childIndex < Children.Count)
            {
                RenderNode[] removed = [.. Children.Skip(childIndex)];
                RemoveRange(childIndex, Children.Count - childIndex);
                foreach (RenderNode child in removed)
                {
                    child.Dispose();
                }
            }
        }

        // Renders the drawable into a new node at childIndex. The node is disposed when rendering fails,
        // since the tree does not own it yet.
        private void InstallNewChild(
            int childIndex,
            Drawable drawable,
            Drawable.Resource drawableResource,
            Size canvasSize,
            float outputScale)
        {
            var node = new DrawableRenderNode(drawableResource);
            try
            {
                Render(node, drawable, drawableResource, canvasSize, outputScale);
            }
            catch
            {
                node.Dispose();
                throw;
            }

            if (childIndex < Children.Count)
            {
                SetChild(childIndex, node);
            }
            else
            {
                AddChild(node);
            }
        }

        // Renders the drawable again into the node that shows it. The node takes the new version only after
        // rendering succeeds, so a failed render is retried on the next update.
        private static void RebuildChild(
            DrawableRenderNode node,
            Drawable drawable,
            Drawable.Resource resource,
            Size canvasSize,
            float outputScale)
        {
            Render(node, drawable, resource, canvasSize, outputScale);
            node.Update(resource);
            node.MarkChanged();
        }

        private static void Render(
            DrawableRenderNode node,
            Drawable drawable,
            Drawable.Resource resource,
            Size canvasSize,
            float outputScale)
        {
            using var graphics = new GraphicsContext2D(node, canvasSize, outputScale);
            resource.Render(graphics);
        }

        public override void Process(RenderNodeContext context)
        {
            var frame = Scene?.Resource.Frame;
            if (frame == null)
                return;

            PixelSize size = frame.Value.Size;
            var domain = new Rect(0, 0, size.Width, size.Height);
            context.Publish(context.Layer(context.Inputs, domain, domainIsQueryFootprint: true));
        }

        protected override void OnDispose(bool disposing)
        {
            Scene = null;
            base.OnDispose(disposing);
        }
    }
}
