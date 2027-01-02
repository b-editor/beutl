using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// A procedural plane mesh on the XZ plane facing up (-Y).
/// </summary>
[Display(Name = nameof(GraphicsStrings.PlaneMesh), ResourceType = typeof(GraphicsStrings))]
public sealed partial class PlaneMesh : Mesh
{
    public PlaneMesh()
    {
        ScanProperties<PlaneMesh>();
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
    [Display(Name = nameof(GraphicsStrings.PlaneMesh_WidthSegments), ResourceType = typeof(GraphicsStrings))]
    [Range(1, int.MaxValue), NumberStep(1, 1)]
    public IExpressionProperty<int> WidthSegments { get; } = Property.CreateAnimatable(1);

    /// <summary>
    /// Gets the number of segments along the height (Z-axis).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PlaneMesh_HeightSegments), ResourceType = typeof(GraphicsStrings))]
    [Range(1, int.MaxValue), NumberStep(1, 1)]
    public IExpressionProperty<int> HeightSegments { get; } = Property.CreateAnimatable(1);

    public partial class Resource
    {
        /// <inheritdoc />
        public override void ApplyTo(out Vertex3D[] vertices, out uint[] indices)
        {
            GeneratePlane(Width, Height, WidthSegments, HeightSegments, out vertices, out indices);
        }
    }

    /// <summary>
    /// Generates plane mesh data on the XZ plane with the specified dimensions and segments.
    /// </summary>
    public static void GeneratePlane(float width, float height, int widthSegments, int heightSegments, out Vertex3D[] vertices, out uint[] indices)
    {
        int xSegs = Math.Max(widthSegments, 1);
        int zSegs = Math.Max(heightSegments, 1);

        int vertCountX = xSegs + 1;
        int vertCountZ = zSegs + 1;

        float halfW = width * 0.5f;
        float halfH = height * 0.5f;

        var normal = new Vector3(0, 1, 0);
        var tangent = new Vector4(1, 0, 0, 1);

        vertices = new Vertex3D[vertCountX * vertCountZ];
        indices = new uint[xSegs * zSegs * 6];

        // Generate vertices
        int vi = 0;
        for (int iz = 0; iz < vertCountZ; iz++)
        {
            float tz = (float)iz / zSegs;
            float z = -halfH + tz * height;

            for (int ix = 0; ix < vertCountX; ix++)
            {
                float tx = (float)ix / xSegs;
                float x = -halfW + tx * width;

                vertices[vi++] = new Vertex3D(
                    new Vector3(x, 0, z),
                    normal,
                    new Vector2(tx, tz),
                    tangent);
            }
        }

        // Generate indices, wound so each triangle's winding normal points to -Y, against the surface normal, as
        // HitTester3D expects of a front face
        int ii = 0;
        for (int iz = 0; iz < zSegs; iz++)
        {
            for (int ix = 0; ix < xSegs; ix++)
            {
                uint topLeft = (uint)(iz * vertCountX + ix);
                uint topRight = topLeft + 1;
                uint bottomLeft = (uint)((iz + 1) * vertCountX + ix);
                uint bottomRight = bottomLeft + 1;

                // First triangle
                indices[ii++] = topLeft;
                indices[ii++] = topRight;
                indices[ii++] = bottomRight;

                // Second triangle
                indices[ii++] = topLeft;
                indices[ii++] = bottomRight;
                indices[ii++] = bottomLeft;
            }
        }

        CoordinateSystem3D.ConvertFromYUp(vertices);
    }
}
