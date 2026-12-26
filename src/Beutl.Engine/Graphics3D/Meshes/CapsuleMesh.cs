using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// A procedural capsule mesh, a cylinder with rounded ends, standing on the Y axis.
/// </summary>
[Display(Name = nameof(GraphicsStrings.CapsuleMesh), ResourceType = typeof(GraphicsStrings))]
public sealed partial class CapsuleMesh : Mesh
{
    public CapsuleMesh()
    {
        ScanProperties<CapsuleMesh>();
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
        /// <inheritdoc />
        public override void ApplyTo(out Vertex3D[] vertices, out uint[] indices)
        {
            GenerateCapsule(Radius, Height, Segments, Rings, out vertices, out indices);
        }
    }

    /// <summary>
    /// Generates capsule mesh data with the specified parameters.
    /// </summary>
    /// <remarks>
    /// The capsule stands on the Y axis, centered on the origin. V runs from the top pole to the bottom one in
    /// proportion to the distance along the surface.
    /// </remarks>
    public static void GenerateCapsule(
        float radius,
        float height,
        int segments,
        int rings,
        out Vertex3D[] vertices,
        out uint[] indices
    )
    {
        segments = Math.Max(segments, 3);
        rings = Math.Max(rings, 1);
        // Half the length of the straight part between the two rounded ends.
        float halfStraight = (Math.Max(height, 2 * radius) * 0.5f) - radius;
        double surfaceLength = (Math.PI * radius) + (2.0 * halfStraight);
        var rows = new List<ProfileRow>((2 * rings) + 2);

        // The top end, from its pole down to the equator. alpha is the angle from the pole.
        for (int k = 0; k <= rings; k++)
        {
            double alpha = Math.PI / 2 * k / rings;
            float sin = k == 0 ? 0 : (float)Math.Sin(alpha);
            float cos = k == rings ? 0 : (float)Math.Cos(alpha);
            rows.Add(
                new ProfileRow(
                    radius * sin,
                    halfStraight + (radius * cos),
                    sin,
                    cos,
                    (float)(radius * alpha / surfaceLength)
                )
            );
        }

        // The bottom end, from the equator down to its pole. Without a straight part its equator is the top
        // end's, which is already there.
        for (int k = halfStraight > 0 ? 0 : 1; k <= rings; k++)
        {
            double alpha = (Math.PI / 2) + (Math.PI / 2 * k / rings);
            float sin = k == rings ? 0 : (float)Math.Sin(alpha);
            float cos = k == 0 ? 0 : (float)Math.Cos(alpha);
            rows.Add(
                new ProfileRow(
                    radius * sin,
                    -halfStraight + (radius * cos),
                    sin,
                    cos,
                    (float)(((2.0 * halfStraight) + (radius * alpha)) / surfaceLength)
                )
            );
        }

        var vertexList = new List<Vertex3D>();
        var indexList = new List<uint>();
        RevolvedMeshBuilder.AddRevolvedSurface(vertexList, indexList, rows.ToArray(), segments);
        RevolvedMeshBuilder.Finish(vertexList, indexList, out vertices, out indices);
    }
}
