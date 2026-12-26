using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// A procedural torus mesh around the Z axis, so it faces the default camera as a ring.
/// </summary>
[Display(Name = nameof(GraphicsStrings.TorusMesh), ResourceType = typeof(GraphicsStrings))]
public sealed partial class TorusMesh : Mesh
{
    public TorusMesh()
    {
        ScanProperties<TorusMesh>();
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
        /// <inheritdoc />
        public override void ApplyTo(out Vertex3D[] vertices, out uint[] indices)
        {
            GenerateTorus(Radius, TubeRadius, Segments, TubeSegments, out vertices, out indices);
        }
    }

    /// <summary>
    /// Generates torus mesh data with the specified parameters.
    /// </summary>
    /// <remarks>
    /// The ring lies in the XY plane, centered on the origin, so the default camera looks through its hole. U runs
    /// clockwise around the ring from the bottom, as seen from the front, so a texture reads upright at the top.
    /// V runs around the tube from the back, over the outer rim to the front and through the hole.
    /// </remarks>
    public static void GenerateTorus(
        float radius,
        float tubeRadius,
        int segments,
        int tubeSegments,
        out Vertex3D[] vertices,
        out uint[] indices
    )
    {
        segments = Math.Max(segments, 3);
        tubeSegments = Math.Max(tubeSegments, 3);
        (float Sin, float Cos)[] ring = RevolvedMeshBuilder.SampleCircle(segments);
        (float Sin, float Cos)[] tube = RevolvedMeshBuilder.SampleCircle(tubeSegments);
        var vertexList = new List<Vertex3D>((segments + 1) * (tubeSegments + 1));
        var indexList = new List<uint>(segments * tubeSegments * 6);

        for (int j = 0; j <= tubeSegments; j++)
        {
            // The tube angle starts at the back, 3*pi/2 from the outer rim.
            float cosTube = tube[j].Sin;
            float sinTube = -tube[j].Cos;
            float v = (float)j / tubeSegments;
            for (int i = 0; i <= segments; i++)
            {
                (float sin, float cos) = ring[i];
                // From the center toward the tube's middle; the bottom of the ring at U = 0.
                var outward = new Vector3(-sin, -cos, 0);
                vertexList.Add(
                    new Vertex3D(
                        ((radius + (tubeRadius * cosTube)) * outward) + new Vector3(0, 0, tubeRadius * sinTube),
                        (cosTube * outward) + new Vector3(0, 0, sinTube),
                        new Vector2((float)i / segments, v),
                        new Vector4(-cos, sin, 0, 1)
                    )
                );
            }
        }

        RevolvedMeshBuilder.AddGrid(indexList, firstVertex: 0, rowCount: tubeSegments + 1, columns: segments);
        RevolvedMeshBuilder.Finish(vertexList, indexList, out vertices, out indices);
    }
}
