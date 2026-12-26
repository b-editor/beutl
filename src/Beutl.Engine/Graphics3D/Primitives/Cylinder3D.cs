using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics3D.Meshes;
using Beutl.Language;

namespace Beutl.Graphics3D.Primitives;

/// <summary>
/// A 3D cylinder primitive standing upright, which can also be left open as a tube.
/// </summary>
[Display(Name = nameof(GraphicsStrings.Cylinder3D), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Cylinder3D : Object3D
{
    public Cylinder3D()
    {
        ScanProperties<Cylinder3D>();
    }

    /// <summary>
    /// Gets the radius of the cylinder.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Radius), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Radius { get; } = Property.CreateAnimatable(100f);

    /// <summary>
    /// Gets the height of the cylinder (Y-axis).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable(200f);

    /// <summary>
    /// Gets the number of segments around the cylinder.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Segments), ResourceType = typeof(GraphicsStrings))]
    [Range(3, 128), NumberStep(1, 1)]
    public IExpressionProperty<int> Segments { get; } = Property.CreateAnimatable(32);

    /// <summary>
    /// Gets whether the ends are closed. Open ends show the inside of the tube.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Capped), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Capped { get; } = Property.CreateAnimatable(true);

    public partial class Resource
    {
        private readonly CylinderMesh _mesh = new();
        private CylinderMesh.Resource? _meshResource;

        partial void PostReconcile(Cylinder3D obj, CompositionContext context)
        {
            _mesh.Radius.Value = Math.Max(Radius, 0.001f);
            _mesh.Height.Value = Math.Max(Height, 0.001f);
            _mesh.Segments.Value = Math.Max(Segments, 3);
            _mesh.Capped.Value = Capped;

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
