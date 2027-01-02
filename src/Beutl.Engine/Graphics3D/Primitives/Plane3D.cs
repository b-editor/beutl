using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics3D.Meshes;
using Beutl.Language;

namespace Beutl.Graphics3D.Primitives;

/// <summary>
/// A 3D plane primitive.
/// </summary>
[Display(Name = nameof(GraphicsStrings.Plane3D), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Plane3D : Object3D
{
    public Plane3D()
    {
        ScanProperties<Plane3D>();
    }

    /// <summary>
    /// Gets the width of the plane (X-axis).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings), IsSeparatedByDefault = true)]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable(1000f);

    /// <summary>
    /// Gets the height of the plane (Z-axis).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable(1000f);

    /// <summary>
    /// Gets the number of segments along the width (X-axis).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Plane3D_WidthSegments), ResourceType = typeof(GraphicsStrings))]
    [Range(1, int.MaxValue), NumberStep(1, 1)]
    public IExpressionProperty<int> WidthSegments { get; } = Property.CreateAnimatable(1);

    /// <summary>
    /// Gets the number of segments along the height (Z-axis).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Plane3D_HeightSegments), ResourceType = typeof(GraphicsStrings))]
    [Range(1, int.MaxValue), NumberStep(1, 1)]
    public IExpressionProperty<int> HeightSegments { get; } = Property.CreateAnimatable(1);

    public partial class Resource
    {
        private readonly PlaneMesh _mesh = new();
        private PlaneMesh.Resource? _meshResource;

        partial void PostReconcile(Plane3D obj, CompositionContext context)
        {
            _mesh.Width.Value = Math.Max(Width, 0.001f);
            _mesh.Height.Value = Math.Max(Height, 0.001f);
            _mesh.WidthSegments.Value = Math.Max(WidthSegments, 1);
            _mesh.HeightSegments.Value = Math.Max(HeightSegments, 1);

            bool changed = false;
            ResourceReconciler.ReconcileResource(
                context: context,
                value: _mesh,
                field: ref _meshResource,
                changed: ref changed);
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
