using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics3D.Meshes;
using Beutl.Language;

namespace Beutl.Graphics3D.Primitives;

/// <summary>
/// A 3D capsule primitive, a cylinder with rounded ends, standing upright.
/// </summary>
[Display(Name = nameof(GraphicsStrings.Capsule3D), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Capsule3D : Object3D
{
    public Capsule3D()
    {
        ScanProperties<Capsule3D>();
    }

    /// <summary>
    /// Gets the radius of the capsule and of its rounded ends.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Radius), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Radius { get; } = Property.CreateAnimatable(50f);

    /// <summary>
    /// Gets the total height of the capsule (Y-axis), rounded ends included.
    /// </summary>
    /// <remarks>
    /// Below twice the radius the capsule is a sphere of that radius.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable(200f);

    /// <summary>
    /// Gets the number of segments around the capsule.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Segments), ResourceType = typeof(GraphicsStrings))]
    [Range(3, 128), NumberStep(1, 1)]
    public IExpressionProperty<int> Segments { get; } = Property.CreateAnimatable(32);

    /// <summary>
    /// Gets the number of rings in each rounded end.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Rings), ResourceType = typeof(GraphicsStrings))]
    [Range(1, 64), NumberStep(1, 1)]
    public IExpressionProperty<int> Rings { get; } = Property.CreateAnimatable(8);

    public partial class Resource
    {
        private readonly CapsuleMesh _mesh = new();
        private CapsuleMesh.Resource? _meshResource;

        partial void PostReconcile(Capsule3D obj, CompositionContext context)
        {
            _mesh.Radius.Value = Math.Max(Radius, 0.001f);
            _mesh.Height.Value = Math.Max(Height, 0.001f);
            _mesh.Segments.Value = Math.Max(Segments, 3);
            _mesh.Rings.Value = Math.Max(Rings, 1);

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
