using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// A procedural cylinder mesh standing on the Y axis, closed or open at its ends.
/// </summary>
[Display(Name = nameof(GraphicsStrings.CylinderMesh), ResourceType = typeof(GraphicsStrings))]
public sealed partial class CylinderMesh : Mesh
{
    public CylinderMesh()
    {
        ScanProperties<CylinderMesh>();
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
        /// <inheritdoc />
        public override void ApplyTo(out Vertex3D[] vertices, out uint[] indices)
        {
            GenerateCylinder(Radius, Height, Segments, Capped, out vertices, out indices);
        }
    }

    /// <summary>
    /// Generates cylinder mesh data with the specified parameters.
    /// </summary>
    /// <remarks>
    /// The cylinder stands on the Y axis, centered on the origin. Left open, it also gets an inside wall.
    /// </remarks>
    public static void GenerateCylinder(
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
        var vertexList = new List<Vertex3D>();
        var indexList = new List<uint>();

        RevolvedMeshBuilder.AddRevolvedSurface(
            vertexList,
            indexList,
            [
                new ProfileRow(radius, halfHeight, NormalRadial: 1, NormalY: 0, V: 0),
                new ProfileRow(radius, -halfHeight, NormalRadial: 1, NormalY: 0, V: 1),
            ],
            segments
        );

        if (capped)
        {
            RevolvedMeshBuilder.AddDisk(vertexList, indexList, radius, halfHeight, facesUp: true, segments);
            RevolvedMeshBuilder.AddDisk(vertexList, indexList, radius, -halfHeight, facesUp: false, segments);
        }
        else
        {
            RevolvedMeshBuilder.AddInnerWalls(vertexList, indexList, firstVertex: 0, firstIndex: 0);
        }

        RevolvedMeshBuilder.Finish(vertexList, indexList, out vertices, out indices);
    }
}
