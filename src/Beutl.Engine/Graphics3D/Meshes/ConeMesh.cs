using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// A procedural cone mesh standing on the Y axis with its apex up, closed or open at its base.
/// </summary>
[Display(Name = nameof(GraphicsStrings.ConeMesh), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ConeMesh : Mesh
{
    public ConeMesh()
    {
        ScanProperties<ConeMesh>();
    }

    /// <summary>
    /// Gets the radius of the cone's base.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Radius), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Radius { get; } = Property.CreateAnimatable(100f);

    /// <summary>
    /// Gets the height of the cone (Y-axis).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable(200f);

    /// <summary>
    /// Gets the number of segments around the cone.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Segments), ResourceType = typeof(GraphicsStrings))]
    [Range(3, 128), NumberStep(1, 1)]
    public IExpressionProperty<int> Segments { get; } = Property.CreateAnimatable(32);

    /// <summary>
    /// Gets whether the base is closed. An open base shows the inside of the cone.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Capped), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Capped { get; } = Property.CreateAnimatable(true);

    public partial class Resource
    {
        /// <inheritdoc />
        public override void ApplyTo(out Vertex3D[] vertices, out uint[] indices)
        {
            GenerateCone(Radius, Height, Segments, Capped, out vertices, out indices);
        }
    }

    /// <summary>
    /// Generates cone mesh data with the specified parameters.
    /// </summary>
    /// <remarks>
    /// The cone stands on the Y axis with its apex up, centered on the origin. Left open, it also gets an inside
    /// wall.
    /// </remarks>
    public static void GenerateCone(
        float radius,
        float height,
        int segments,
        bool capped,
        out Vertex3D[] vertices,
        out uint[] indices
    )
    {
        segments = Math.Max(segments, 3);
        float halfHeight = height * 0.5f;
        // The side's normal leans up from the horizontal by the angle the side leans in from the vertical.
        float slant = (float)Math.Sqrt(((double)radius * radius) + ((double)height * height));
        float normalRadial = height / slant;
        float normalY = radius / slant;
        var vertexList = new List<Vertex3D>();
        var indexList = new List<uint>();

        RevolvedMeshBuilder.AddRevolvedSurface(
            vertexList,
            indexList,
            [
                new ProfileRow(0, halfHeight, normalRadial, normalY, V: 0),
                new ProfileRow(radius, -halfHeight, normalRadial, normalY, V: 1),
            ],
            segments
        );

        if (capped)
        {
            RevolvedMeshBuilder.AddDisk(vertexList, indexList, radius, -halfHeight, facesUp: false, segments);
        }
        else
        {
            RevolvedMeshBuilder.AddInnerWalls(vertexList, indexList, firstVertex: 0, firstIndex: 0);
        }

        RevolvedMeshBuilder.Finish(vertexList, indexList, out vertices, out indices);
    }
}
