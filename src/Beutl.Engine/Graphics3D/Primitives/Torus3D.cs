using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics3D.Meshes;
using Beutl.Language;

namespace Beutl.Graphics3D.Primitives;

/// <summary>
/// A 3D torus primitive that faces the camera as a ring.
/// </summary>
[Display(Name = nameof(GraphicsStrings.Torus3D), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Torus3D : Object3D
{
    public Torus3D()
    {
        ScanProperties<Torus3D>();
    }

    /// <summary>
    /// Gets the radius of the ring, from the center to the middle of the tube.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Radius), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Radius { get; } = Property.CreateAnimatable(80f);

    /// <summary>
    /// Gets the radius of the tube.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TubeRadius), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> TubeRadius { get; } = Property.CreateAnimatable(20f);

    /// <summary>
    /// Gets the number of segments around the ring.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Segments), ResourceType = typeof(GraphicsStrings))]
    [Range(3, 128), NumberStep(1, 1)]
    public IExpressionProperty<int> Segments { get; } = Property.CreateAnimatable(48);

    /// <summary>
    /// Gets the number of segments around the tube.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TubeSegments), ResourceType = typeof(GraphicsStrings))]
    [Range(3, 128), NumberStep(1, 1)]
    public IExpressionProperty<int> TubeSegments { get; } = Property.CreateAnimatable(24);

    public partial class Resource
    {
        private readonly TorusMesh _mesh = new();
        private TorusMesh.Resource? _meshResource;

        partial void PostReconcile(Torus3D obj, CompositionContext context)
        {
            _mesh.Radius.Value = Math.Max(Radius, 0.001f);
            _mesh.TubeRadius.Value = Math.Max(TubeRadius, 0.001f);
            _mesh.Segments.Value = Math.Max(Segments, 3);
            _mesh.TubeSegments.Value = Math.Max(TubeSegments, 3);

            bool changed = false;
            ResourceReconciler.ReconcileResource(
                context: context,
                value: _mesh,
                field: ref _meshResource,
                changed: ref changed
            );
            if (changed)
                Version++;
        }

        partial void PostDispose(bool disposing)
        {
            _meshResource?.Dispose();
        }

        public override Mesh.Resource? GetMesh() => _meshResource;
    }
}
