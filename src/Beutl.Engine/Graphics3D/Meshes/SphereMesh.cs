using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// A procedural UV sphere mesh with its poles on the Y axis and the middle of its texture toward the default camera.
/// </summary>
[Display(Name = nameof(GraphicsStrings.SphereMesh), ResourceType = typeof(GraphicsStrings))]
public sealed partial class SphereMesh : Mesh
{
    public SphereMesh()
    {
        ScanProperties<SphereMesh>();
    }

    /// <summary>
    /// Gets the radius of the sphere.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Radius), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Radius { get; } = Property.CreateAnimatable(100f);

    /// <summary>
    /// Gets the number of horizontal segments (longitude).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.SphereMesh_Segments), ResourceType = typeof(GraphicsStrings))]
    [Range(3, 128), NumberStep(1, 1)]
    public IExpressionProperty<int> Segments { get; } = Property.CreateAnimatable(32);

    /// <summary>
    /// Gets the number of vertical rings (latitude).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.SphereMesh_Rings), ResourceType = typeof(GraphicsStrings))]
    [Range(2, 128), NumberStep(1, 1)]
    public IExpressionProperty<int> Rings { get; } = Property.CreateAnimatable(16);

    public partial class Resource
    {
        /// <inheritdoc />
        public override void ApplyTo(out Vertex3D[] vertices, out uint[] indices)
        {
            GenerateSphere(Radius, Segments, Rings, out vertices, out indices);
        }
    }

    /// <summary>
    /// Generates UV sphere mesh data with the specified parameters.
    /// </summary>
    /// <remarks>
    /// The sphere is centered on the origin with its poles on the Y axis. The texture wraps around it once: U = 0.5
    /// faces the default camera and grows to the right, the seam where U = 0 and U = 1 meet lies at the back, and V
    /// runs from the top pole down to the bottom one. Each pole has one vertex per segment, so the triangles that
    /// meet there keep their area.
    /// </remarks>
    public static void GenerateSphere(
        float radius,
        int segments,
        int rings,
        out Vertex3D[] vertices,
        out uint[] indices
    )
    {
        segments = Math.Max(segments, 3);
        rings = Math.Max(rings, 2);
        var rows = new ProfileRow[rings + 1];

        // From the top pole down to the bottom one. alpha is the angle from the top pole.
        for (int k = 0; k <= rings; k++)
        {
            double alpha = Math.PI * k / rings;
            float sin = k == 0 || k == rings ? 0 : (float)Math.Sin(alpha);
            float cos = 2 * k == rings ? 0 : (float)Math.Cos(alpha);
            rows[k] = new ProfileRow(radius * sin, radius * cos, sin, cos, (float)k / rings);
        }

        var vertexList = new List<Vertex3D>();
        var indexList = new List<uint>();
        RevolvedMeshBuilder.AddRevolvedSurface(vertexList, indexList, rows, segments);
        RevolvedMeshBuilder.Finish(vertexList, indexList, out vertices, out indices);
    }
}
