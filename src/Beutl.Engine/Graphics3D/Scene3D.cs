using System.ComponentModel.DataAnnotations;
using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics3D;

/// <summary>
/// A Drawable that renders a 3D scene.
/// </summary>
[Display(Name = nameof(GraphicsStrings.Scene3D), ResourceType = typeof(GraphicsStrings))]
public partial class Scene3D : Drawable, IFlowInputOperator, INestedInputs
{
    public Scene3D()
    {
        ScanProperties<Scene3D>();
        HideProperty(GizmoMode);
        HideProperty(GizmoTarget);
        HideProperty(GizmoTargets);
        HideProperty(GizmoSpace);
        HideProperty(ShowLightMarkers);
        HideProperty(GizmoLight);
        HideProperty(PreviewCameraOverride);
        Camera.Value = new PerspectiveCamera();
    }

    /// <summary>
    /// Gets the camera for this scene.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_Camera), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Camera3D?> Camera { get; } = Property.CreateExpression<Camera3D?>();

    /// <summary>
    /// Gets the 3D objects in this scene.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_Objects), ResourceType = typeof(GraphicsStrings))]
    [SuppressResourceClassGeneration]
    public IListProperty<Object3D> Objects { get; } = Property.CreateList<Object3D>();

    IEnumerable<EngineObject> INestedInputs.NestedInputs => Objects;

    /// <summary>
    /// Gets the lights in this scene.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_Lights), ResourceType = typeof(GraphicsStrings))]
    [SuppressResourceClassGeneration]
    public IListProperty<Light3D> Lights { get; } = Property.CreateList<Light3D>();

    FlowInputKind IFlowInputOperator.RequiredInput => FlowInputKind.Object3D;

    FlowInputKind IFlowInputOperator.ConsumedInputs => FlowInputKind.Object3D | FlowInputKind.Light3D;

    bool IFlowInputOperator.HasNestedInput => Objects.Count > 0 || Skybox.Value is { IsEnabled.Value: true };

    string IFlowInputOperator.MissingInputMessage => MessageStrings.FlowInputMissingObject3D;

    /// <summary>
    /// Gets the ambient color of the scene.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_AmbientColor), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> AmbientColor { get; } = Property.CreateAnimatable(Colors.White);

    /// <summary>
    /// Gets the ambient light intensity.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_AmbientIntensity), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> AmbientIntensity { get; } = Property.CreateAnimatable(0.2f);

    /// <summary>
    /// Gets the strength of screen-space ambient occlusion.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_AmbientOcclusion),
        Description = nameof(GraphicsStrings.Scene3D_AmbientOcclusion_Description), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 2f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> AmbientOcclusion { get; } = Property.CreateAnimatable(0f);

    /// <summary>
    /// Gets the distance over which surfaces occlude their neighbors.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_AmbientOcclusionRadius),
        Description = nameof(GraphicsStrings.Scene3D_AmbientOcclusionRadius_Description), ResourceType = typeof(GraphicsStrings))]
    [Range(0.01f, float.MaxValue), NumberStep(10, 1)]
    public IExpressionProperty<float> AmbientOcclusionRadius { get; } = Property.CreateAnimatable(50f);

    /// <summary>
    /// Gets the width of the 3D render target.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_RenderWidth), ResourceType = typeof(GraphicsStrings))]
    [Range(1f, 8192f)]
    [CombinedEditor(nameof(RenderHeight), Name = nameof(GraphicsStrings.Scene3D_RenderSize), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> RenderWidth { get; } = Property.CreateAnimatable(1920f);

    /// <summary>
    /// Gets the height of the 3D render target.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_RenderHeight), ResourceType = typeof(GraphicsStrings))]
    [Range(1f, 8192f)]
    public IExpressionProperty<float> RenderHeight { get; } = Property.CreateAnimatable(1080f);

    /// <summary>Gets the anti-aliasing requested for this scene.</summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_AntiAliasing),
        Description = nameof(GraphicsStrings.Scene3D_AntiAliasing_Description), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<AntiAliasingMode> AntiAliasing { get; } = Property.CreateExpression(AntiAliasingMode.Msaa4x);

    /// <summary>Gets the shadow map resolution for this scene.</summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_ShadowResolution),
        Description = nameof(GraphicsStrings.Scene3D_ShadowResolution_Description), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ShadowResolution> ShadowResolution { get; } =
        Property.CreateExpression(Beutl.Graphics3D.ShadowResolution.Standard);

    /// <summary>
    /// Gets the background color of the 3D scene.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_BackgroundColor), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> BackgroundColor { get; } = Property.CreateAnimatable(Colors.Transparent);

    /// <summary>Gets the optional skybox composited over the background color.</summary>
    [Display(Name = nameof(GraphicsStrings.Scene3D_Skybox), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Skybox3D?> Skybox { get; } = Property.CreateExpression<Skybox3D?>();

    /// <summary>
    /// Gets the target object ID for gizmo visualization.
    /// </summary>
    /// <remarks>
    /// This is editor state that camera mode sets for the preview, not part of the scene: it is not saved,
    /// edits to it are not recorded in history, and only a preview draws the gizmo, never an export.
    /// </remarks>
    [NotAutoSerialized]
    [NotTracked]
    public IExpressionProperty<Guid?> GizmoTarget { get; } = Property.CreateExpression<Guid?>();

    /// <summary>
    /// Gets the gizmo visualization mode.
    /// </summary>
    /// <remarks>Editor state, like <see cref="GizmoTarget"/>.</remarks>
    [NotAutoSerialized]
    [NotTracked]
    public IExpressionProperty<GizmoMode> GizmoMode { get; } = Property.CreateExpression(Gizmo.GizmoMode.None);

    /// <summary>
    /// Gets all selected object IDs for multi-select gizmo visualization.
    /// </summary>
    /// <remarks>Editor state, like <see cref="GizmoTarget"/>.</remarks>
    [NotAutoSerialized]
    [NotTracked]
    public IExpressionProperty<Guid[]?> GizmoTargets { get; } = Property.CreateExpression<Guid[]?>();

    /// <summary>
    /// Gets the coordinate space used for gizmo visualization and manipulation.
    /// </summary>
    /// <remarks>Editor state, like <see cref="GizmoTarget"/>.</remarks>
    [NotAutoSerialized]
    [NotTracked]
    public IExpressionProperty<GizmoSpace> GizmoSpace { get; } = Property.CreateExpression(Gizmo.GizmoSpace.World);

    /// <summary>
    /// Gets whether light markers are shown for the preview.
    /// </summary>
    /// <remarks>Editor state, like <see cref="GizmoTarget"/>.</remarks>
    [NotAutoSerialized]
    [NotTracked]
    public IExpressionProperty<bool> ShowLightMarkers { get; } = Property.CreateExpression(false);

    /// <summary>
    /// Gets the selected light ID for gizmo visualization.
    /// </summary>
    /// <remarks>Editor state, like <see cref="GizmoTarget"/>.</remarks>
    [NotAutoSerialized]
    [NotTracked]
    public IExpressionProperty<Guid?> GizmoLight { get; } = Property.CreateExpression<Guid?>();

    /// <summary>
    /// Gets an optional preview-only camera override (for example, an orthographic viewport camera).
    /// </summary>
    /// <remarks>
    /// Editor state, like <see cref="GizmoTarget"/>: it is never saved, never recorded in history, and
    /// only applied when rendering a preview, never during delivery/export.
    /// </remarks>
    [NotAutoSerialized]
    [NotTracked]
    public IExpressionProperty<Camera3D?> PreviewCameraOverride { get; } = Property.CreateExpression<Camera3D?>();

    public partial class Resource
    {
        private readonly PooledList<int> _lightsVersion = [];
        private readonly PooledList<int> _objectsVersion = [];
        private Renderer3D? _renderer;
        private bool _rendererDisposed;

        internal Renderer3D? Renderer
        {
            get => Volatile.Read(ref _renderer);
            set => Volatile.Write(ref _renderer, value);
        }

        internal bool IsRendererDisposed => Volatile.Read(ref _rendererDisposed);

        internal Action? OnRendererDisposeQueued { get; set; }

        // The last preview frame failed while executing and drew the placeholder instead of the scene.
        internal bool ShowsPlaceholder { get; set; }

        /// <summary>
        /// Copies the last rendered depth attachment, in the same top-down pixel order as the color output.
        /// Values are device depth in [0, 1]; one is the far-plane clear value. Content that does not write
        /// depth is absent. On the render thread, pass an empty span to query the required dimensions.
        /// Returns false without reading the GPU if no usable frame exists or the destination is too small.
        /// </summary>
        public bool TryCopyDepth(Span<float> destination, out PixelSize size)
        {
            RenderThread.Dispatcher.VerifyAccess();
            size = default;
            return Renderer?.TryCopyDepth(destination, out size) == true;
        }

        public MediaTime Time { get; set; } = MediaTime.Zero;

        public bool DisableResourceShare { get; set; }

        public CompositionConditions Conditions { get; private set; } = CompositionConditions.Default;

        public List<Light3D.Resource> Lights { get; set; } = [];

        public List<Object3D.Resource> Objects { get; set; } = [];

        protected override Size MeasureCore(Size availableSize)
        {
            return new Size(RenderWidth, RenderHeight);
        }

        protected override void OnDraw(GraphicsContext2D context)
        {
            if (Camera == null)
                return;

            context.DrawNode<Scene3DRenderNode, Resource>(
                this,
                static res => new Scene3DRenderNode(res),
                static (node, res) => node.Update(res));
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
            {
                // Exchange _renderer on the render thread so any in-flight Scene3DRenderNode execution
                // finishes before teardown and cannot lazily recreate a replacement Renderer3D afterward.
                GpuResourceRelease.Run(RenderThread.Dispatcher, DisposeRendererCore, OnRendererDisposeQueued);
            }
            else
            {
                Volatile.Write(ref _rendererDisposed, true);
                Renderer3D? renderer = Interlocked.Exchange(ref _renderer, null);
                if (renderer is not null)
                {
                    GpuResourceRelease.DispatchFinalizer(RenderThread.Dispatcher, renderer.Dispose);
                }
            }

            if (disposing)
            {
                for (int i = _lightsVersion.Count; i < Lights.Count; i++)
                {
                    Lights[i].Dispose();
                }

                Lights.Clear();
                _lightsVersion.Dispose();

                for (int i = _objectsVersion.Count; i < Objects.Count; i++)
                {
                    Objects[i].Dispose();
                }

                Objects.Clear();
                _objectsVersion.Dispose();
            }
        }

        private void DisposeRendererCore()
        {
            Volatile.Write(ref _rendererDisposed, true);
            Interlocked.Exchange(ref _renderer, null)?.Dispose();
        }

        partial void PostReconcile(Scene3D obj, CompositionContext context)
        {
            context.ContainsScene3D = true;
            bool changed = false;
            if (Time != context.Time)
            {
                Time = context.Time;
                changed = true;
            }

            DisableResourceShare = context.DisableResourceShare;
            Conditions = context.Conditions;

            // Consume lights and objects from flow
            using var consumedLights = new PooledList<Light3D.Resource>();
            using var consumedObjects = new PooledList<Object3D.Resource>();
            if (context.Flow != null)
            {
                for (int i = context.Flow.Count - 1; i >= 0; i--)
                {
                    switch (context.Flow[i])
                    {
                        case Light3D.Resource light:
                            context.Flow.RemoveAt(i);
                            consumedLights.Insert(0, light);
                            break;
                        case Object3D.Resource obj3d:
                            context.Flow.RemoveAt(i);
                            consumedObjects.Insert(0, obj3d);
                            break;
                    }
                }
            }

            ResourceReconciler.ReconcileListFromFlow(
                context: context,
                property: obj.Lights,
                consumed: consumedLights,
                field: Lights,
                versions: _lightsVersion,
                changed: ref changed);
            ResourceReconciler.ReconcileListFromFlow(
                context: context,
                property: obj.Objects,
                consumed: consumedObjects,
                field: Objects,
                versions: _objectsVersion,
                changed: ref changed);

            if (changed)
                Version++;
        }
    }
}
