using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;

namespace Beutl.Graphics3D.Gizmo;

/// <summary>
/// Vertex structure for gizmo rendering with position and color.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GizmoVertex
{
    public Vector3 Position;
    public Vector3 Color;

    public GizmoVertex(Vector3 position, Vector3 color)
    {
        Position = position;
        Color = color;
    }

    /// <summary>
    /// Gets the vertex input description for <see cref="GizmoVertex"/>.
    /// </summary>
    public static VertexInputDescription GetVertexInputDescription()
    {
        return new VertexInputDescription
        {
            Bindings =
            [
                new VertexBindingDescription
                {
                    Binding = 0,
                    Stride = (uint)Marshal.SizeOf<GizmoVertex>(),
                    InputRate = VertexInputRate.Vertex,
                },
            ],
            Attributes =
            [
                new VertexAttributeDescription
                {
                    Binding = 0,
                    Location = 0,
                    Format = VertexFormat.Float3,
                    Offset = 0,
                },
                new VertexAttributeDescription
                {
                    Binding = 0,
                    Location = 1,
                    Format = VertexFormat.Float3,
                    Offset = (uint)Marshal.OffsetOf<GizmoVertex>(nameof(Color)),
                },
            ],
        };
    }
}

/// <summary>
/// Static class for generating gizmo mesh geometry.
/// </summary>
internal static class GizmoMesh
{
    // Axis colors
    public static readonly Vector3 XAxisColor = new(1f, 0.2f, 0.2f); // Red
    public static readonly Vector3 YAxisColor = new(0.2f, 1f, 0.2f); // Green
    public static readonly Vector3 ZAxisColor = new(0.2f, 0.4f, 1f); // Blue

    // Plane colors: each plane takes the color of the axis normal to it
    public static readonly Vector3 XYPlaneColor = ZAxisColor;
    public static readonly Vector3 YZPlaneColor = XAxisColor;
    public static readonly Vector3 ZXPlaneColor = YAxisColor;
    public static readonly Vector3 CenterColor = new(0.9f, 0.9f, 0.9f); // White/Gray for center
    public static readonly Vector3 SelectionMarkerColor = new(1f, 0.78f, 0.2f); // Warm amber for multi-select markers

    // Gizmo dimensions (the lengths shared with GizmoHitTester are in GizmoDimensions)
    private const float ArrowShaftRadius = 0.02f;
    private const float ArrowHeadRadius = 0.06f;
    private const float ArrowHeadLength = 0.15f;
    private const int CircleSegments = 16;

    private const float RotateRingThickness = 0.02f;
    private const int RotateRingSegments = 48;

    private const float ScaleCubeSize = 0.08f;

    // Center cube for uniform scale
    private const float CenterCubeSize = 0.12f;

    public const float SpotLightMarkerLength = 0.28f;

    /// <summary>
    /// Creates translation gizmo geometry (3 arrows along X, Y, Z axes plus plane indicators).
    /// </summary>
    public static void CreateTranslateGizmo(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();

        // X axis arrow (red)
        CreateArrow(Vector3.Zero, Vector3.UnitX, XAxisColor, vertexList, indexList);

        // Y axis arrow (green)
        CreateArrow(Vector3.Zero, Vector3.UnitY, YAxisColor, vertexList, indexList);

        // Z axis arrow (blue)
        CreateArrow(Vector3.Zero, Vector3.UnitZ, ZAxisColor, vertexList, indexList);

        // XY plane indicator (blue)
        CreatePlaneQuad(Vector3.UnitX, Vector3.UnitY, XYPlaneColor, vertexList, indexList);

        // YZ plane indicator (red)
        CreatePlaneQuad(Vector3.UnitY, Vector3.UnitZ, YZPlaneColor, vertexList, indexList);

        // ZX plane indicator (green)
        CreatePlaneQuad(Vector3.UnitZ, Vector3.UnitX, ZXPlaneColor, vertexList, indexList);

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    /// <summary>
    /// Creates rotation gizmo geometry (3 rings for X, Y, Z rotation).
    /// </summary>
    public static void CreateRotateGizmo(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();

        // X axis ring (red) - rotates around X, so ring is in YZ plane
        CreateRing(Vector3.UnitX, XAxisColor, vertexList, indexList);

        // Y axis ring (green) - rotates around Y, so ring is in XZ plane
        CreateRing(Vector3.UnitY, YAxisColor, vertexList, indexList);

        // Z axis ring (blue) - rotates around Z, so ring is in XY plane
        CreateRing(Vector3.UnitZ, ZAxisColor, vertexList, indexList);

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    /// <summary>
    /// Creates scale gizmo geometry (3 lines with cubes at the end plus center cube for uniform scale).
    /// </summary>
    public static void CreateScaleGizmo(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();

        // X axis (red)
        CreateScaleAxis(Vector3.UnitX, XAxisColor, vertexList, indexList);

        // Y axis (green)
        CreateScaleAxis(Vector3.UnitY, YAxisColor, vertexList, indexList);

        // Z axis (blue)
        CreateScaleAxis(Vector3.UnitZ, ZAxisColor, vertexList, indexList);

        // Center cube for uniform scale (white/gray)
        CreateCube(Vector3.Zero, CenterCubeSize, CenterColor, vertexList, indexList);

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    /// <summary>
    /// Creates a small diamond marker placed at each selected object's origin during multi-select.
    /// </summary>
    public static void CreateSelectionMarker(out GizmoVertex[] vertices, out uint[] indices)
    {
        const float r = 0.085f;
        vertices =
        [
            new(new Vector3(0, r, 0), SelectionMarkerColor),
            new(new Vector3(r, 0, 0), SelectionMarkerColor),
            new(new Vector3(0, 0, r), SelectionMarkerColor),
            new(new Vector3(-r, 0, 0), SelectionMarkerColor),
            new(new Vector3(0, 0, -r), SelectionMarkerColor),
            new(new Vector3(0, -r, 0), SelectionMarkerColor),
        ];

        // csharpier-ignore
        indices =
        [
            0, 1, 2,  0, 2, 3,  0, 3, 4,  0, 4, 1,
            5, 2, 1,  5, 3, 2,  5, 4, 3,  5, 1, 4,
            // Back faces so the marker renders regardless of cull winding
            0, 2, 1,  0, 3, 2,  0, 4, 3,  0, 1, 4,
            5, 1, 2,  5, 2, 3,  5, 3, 4,  5, 4, 1,
        ];
    }

    public static void CreatePointLightMarker(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();
        const float r = 0.12f;
        Vector3 px = new(r, 0, 0);
        Vector3 nx = new(-r, 0, 0);
        Vector3 py = new(0, r, 0);
        Vector3 ny = new(0, -r, 0);
        Vector3 pz = new(0, 0, r);
        Vector3 nz = new(0, 0, -r);
        AddDoubleSidedTriangle(vertexList, indexList, pz, px, py, 1.0f);
        AddDoubleSidedTriangle(vertexList, indexList, pz, py, nx, 0.5f);
        AddDoubleSidedTriangle(vertexList, indexList, pz, nx, ny, 1.0f);
        AddDoubleSidedTriangle(vertexList, indexList, pz, ny, px, 0.5f);
        AddDoubleSidedTriangle(vertexList, indexList, nz, py, px, 0.5f);
        AddDoubleSidedTriangle(vertexList, indexList, nz, nx, py, 1.0f);
        AddDoubleSidedTriangle(vertexList, indexList, nz, ny, nx, 0.5f);
        AddDoubleSidedTriangle(vertexList, indexList, nz, px, ny, 1.0f);
        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    public static void CreateSpotLightMarker(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();
        const float length = SpotLightMarkerLength;
        const float radius = 0.13f;
        const int segments = 24;
        Vector3 tip = Vector3.Zero;
        Vector3 ringCenter = new(0, 0, length);

        for (int i = 0; i < segments; i++)
        {
            float angle = i * MathF.PI * 2f / segments;
            float nextAngle = (i + 1) * MathF.PI * 2f / segments;
            Vector3 p0 = new(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius, length);
            Vector3 p1 = new(MathF.Cos(nextAngle) * radius, MathF.Sin(nextAngle) * radius, length);
            float sideBrightness = (i & 1) == 0 ? 1.0f : 0.5f;
            AddDoubleSidedTriangle(vertexList, indexList, tip, p0, p1, sideBrightness);
            AddDoubleSidedTriangle(vertexList, indexList, ringCenter, p1, p0, 0.75f);
        }

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    public static void CreateDirectionalLightMarker(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();
        const float length = 0.36f;
        const float shaftRadius = 0.03f;
        const float headRadius = 0.09f;
        const float headLength = 0.14f;
        const int segments = 24;
        float zStart = -length * 0.5f;
        float zTip = length * 0.5f;
        float zHeadBase = zTip - headLength;
        Vector3 tip = new(0, 0, zTip);
        Vector3 headCenter = new(0, 0, zHeadBase);
        Vector3 shaftStartCenter = new(0, 0, zStart);

        for (int i = 0; i < segments; i++)
        {
            float angle = i * MathF.PI * 2f / segments;
            float nextAngle = (i + 1) * MathF.PI * 2f / segments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);
            float nextCos = MathF.Cos(nextAngle);
            float nextSin = MathF.Sin(nextAngle);

            Vector3 s0 = new(cos * shaftRadius, sin * shaftRadius, zStart);
            Vector3 s1 = new(nextCos * shaftRadius, nextSin * shaftRadius, zStart);
            Vector3 s2 = new(nextCos * shaftRadius, nextSin * shaftRadius, zHeadBase);
            Vector3 s3 = new(cos * shaftRadius, sin * shaftRadius, zHeadBase);
            // Two dark sides keep a white light's arrow readable on a white background from any direction.
            float sideBrightness = 0.2f + 0.8f * cos * cos;
            AddDoubleSidedTriangle(vertexList, indexList, s0, s1, s2, sideBrightness);
            AddDoubleSidedTriangle(vertexList, indexList, s0, s2, s3, sideBrightness);
            AddDoubleSidedTriangle(vertexList, indexList, shaftStartCenter, s1, s0, 0.75f);

            Vector3 h0 = new(cos * headRadius, sin * headRadius, zHeadBase);
            Vector3 h1 = new(nextCos * headRadius, nextSin * headRadius, zHeadBase);
            AddDoubleSidedTriangle(vertexList, indexList, tip, h0, h1, sideBrightness);
            AddDoubleSidedTriangle(vertexList, indexList, headCenter, h1, h0, 0.4f);
        }

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    private static void AddDoubleSidedTriangle(
        List<GizmoVertex> vertices,
        List<uint> indices,
        Vector3 a,
        Vector3 b,
        Vector3 c,
        float brightness
    )
    {
        uint baseIndex = (uint)vertices.Count;
        var color = new Vector3(brightness);
        vertices.Add(new GizmoVertex(a, color));
        vertices.Add(new GizmoVertex(b, color));
        vertices.Add(new GizmoVertex(c, color));
        indices.Add(baseIndex);
        indices.Add(baseIndex + 1);
        indices.Add(baseIndex + 2);
        indices.Add(baseIndex);
        indices.Add(baseIndex + 2);
        indices.Add(baseIndex + 1);
    }

    private static void CreateArrow(
        Vector3 origin,
        Vector3 direction,
        Vector3 color,
        List<GizmoVertex> vertices,
        List<uint> indices
    )
    {
        uint baseIndex = (uint)vertices.Count;

        GetPerpendicularBasis(direction, out var right, out var up);

        float shaftLength = GizmoDimensions.ArrowLength - ArrowHeadLength;

        for (int i = 0; i < CircleSegments; i++)
        {
            float angle = i * MathF.PI * 2 / CircleSegments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);

            var offset = right * cos * ArrowShaftRadius + up * sin * ArrowShaftRadius;

            vertices.Add(new GizmoVertex(origin + offset, color));
            vertices.Add(new GizmoVertex(origin + direction * shaftLength + offset, color));
        }

        AddCylinderSideIndices(indices, baseIndex);

        uint coneBaseIndex = (uint)vertices.Count;
        var coneBase = origin + direction * shaftLength;
        var coneTip = origin + direction * GizmoDimensions.ArrowLength;

        for (int i = 0; i < CircleSegments; i++)
        {
            float angle = i * MathF.PI * 2 / CircleSegments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);

            var offset = right * cos * ArrowHeadRadius + up * sin * ArrowHeadRadius;
            vertices.Add(new GizmoVertex(coneBase + offset, color));
        }

        uint tipIndex = (uint)vertices.Count;
        vertices.Add(new GizmoVertex(coneTip, color));

        for (int i = 0; i < CircleSegments; i++)
        {
            uint i0 = coneBaseIndex + (uint)i;
            uint i1 = coneBaseIndex + (uint)((i + 1) % CircleSegments);

            indices.Add(i0);
            indices.Add(i1);
            indices.Add(tipIndex);
        }

        uint capCenterIndex = (uint)vertices.Count;
        vertices.Add(new GizmoVertex(coneBase, color));

        for (int i = 0; i < CircleSegments; i++)
        {
            uint i0 = coneBaseIndex + (uint)i;
            uint i1 = coneBaseIndex + (uint)((i + 1) % CircleSegments);

            indices.Add(i1);
            indices.Add(i0);
            indices.Add(capCenterIndex);
        }
    }

    private static void CreateRing(Vector3 axis, Vector3 color, List<GizmoVertex> vertices, List<uint> indices)
    {
        uint baseIndex = (uint)vertices.Count;

        // Calculate perpendicular vectors for the ring plane
        var up = Math.Abs(Vector3.Dot(axis, Vector3.UnitY)) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
        var tangent1 = Vector3.Normalize(Vector3.Cross(axis, up));
        var tangent2 = Vector3.Normalize(Vector3.Cross(axis, tangent1));

        // Create torus (ring) - only draw 270 degrees for visibility
        float arcAngle = MathF.PI * 1.5f; // 270 degrees

        for (int i = 0; i <= RotateRingSegments; i++)
        {
            float majorAngle = i * arcAngle / RotateRingSegments;
            float majorCos = MathF.Cos(majorAngle);
            float majorSin = MathF.Sin(majorAngle);

            var ringCenter =
                tangent1 * majorCos * GizmoDimensions.RotateRingRadius
                + tangent2 * majorSin * GizmoDimensions.RotateRingRadius;
            var ringDir = Vector3.Normalize(ringCenter);

            // Create small circle around the ring center (tube cross-section)
            for (int j = 0; j < CircleSegments; j++)
            {
                float minorAngle = j * MathF.PI * 2 / CircleSegments;
                float minorCos = MathF.Cos(minorAngle);
                float minorSin = MathF.Sin(minorAngle);

                var tubeOffset = ringDir * minorCos * RotateRingThickness + axis * minorSin * RotateRingThickness;
                vertices.Add(new GizmoVertex(ringCenter + tubeOffset, color));
            }
        }

        // Indices for the torus
        for (int i = 0; i < RotateRingSegments; i++)
        {
            for (int j = 0; j < CircleSegments; j++)
            {
                uint i0 = baseIndex + (uint)(i * CircleSegments + j);
                uint i1 = baseIndex + (uint)(i * CircleSegments + (j + 1) % CircleSegments);
                uint i2 = baseIndex + (uint)((i + 1) * CircleSegments + j);
                uint i3 = baseIndex + (uint)((i + 1) * CircleSegments + (j + 1) % CircleSegments);

                indices.Add(i0);
                indices.Add(i2);
                indices.Add(i1);
                indices.Add(i1);
                indices.Add(i2);
                indices.Add(i3);
            }
        }
    }

    private static void CreateScaleAxis(
        Vector3 direction,
        Vector3 color,
        List<GizmoVertex> vertices,
        List<uint> indices
    )
    {
        uint baseIndex = (uint)vertices.Count;

        // Calculate perpendicular vectors
        GetPerpendicularBasis(direction, out var right, out var up);

        // Create line (thin cylinder)
        for (int i = 0; i < CircleSegments; i++)
        {
            float angle = i * MathF.PI * 2 / CircleSegments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);

            var offset = right * cos * ArrowShaftRadius + up * sin * ArrowShaftRadius;

            vertices.Add(new GizmoVertex(offset, color));
            vertices.Add(new GizmoVertex(direction * GizmoDimensions.ScaleLineLength + offset, color));
        }

        // Line indices
        AddCylinderSideIndices(indices, baseIndex);

        // Create cube at the end
        CreateCube(direction * GizmoDimensions.ScaleLineLength, ScaleCubeSize, color, vertices, indices);
    }

    /// <summary>
    /// Gets two unit vectors perpendicular to <paramref name="direction"/> and to each other, crossing with X instead
    /// of Y when the direction is (nearly) along Y.
    /// </summary>
    private static void GetPerpendicularBasis(Vector3 direction, out Vector3 right, out Vector3 up)
    {
        up = Math.Abs(Vector3.Dot(direction, Vector3.UnitY)) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
        right = Vector3.Normalize(Vector3.Cross(direction, up));
        up = Vector3.Normalize(Vector3.Cross(right, direction));
    }

    /// <summary>
    /// Adds the side triangles of a cylinder whose <see cref="CircleSegments"/> bottom and top vertices alternate from
    /// <paramref name="baseIndex"/>.
    /// </summary>
    private static void AddCylinderSideIndices(List<uint> indices, uint baseIndex)
    {
        for (int i = 0; i < CircleSegments; i++)
        {
            uint i0 = baseIndex + (uint)(i * 2);
            uint i1 = baseIndex + (uint)(i * 2 + 1);
            uint i2 = baseIndex + (uint)(((i + 1) % CircleSegments) * 2);
            uint i3 = baseIndex + (uint)(((i + 1) % CircleSegments) * 2 + 1);

            indices.Add(i0);
            indices.Add(i2);
            indices.Add(i1);
            indices.Add(i1);
            indices.Add(i2);
            indices.Add(i3);
        }
    }

    private static void CreateCube(
        Vector3 center,
        float size,
        Vector3 color,
        List<GizmoVertex> vertices,
        List<uint> indices
    )
    {
        uint baseIndex = (uint)vertices.Count;
        float half = size * 0.5f;

        // 8 cube vertices
        Vector3[] cubeVerts =
        [
            center + new Vector3(-half, -half, half),
            center + new Vector3(half, -half, half),
            center + new Vector3(half, half, half),
            center + new Vector3(-half, half, half),
            center + new Vector3(half, -half, -half),
            center + new Vector3(-half, -half, -half),
            center + new Vector3(-half, half, -half),
            center + new Vector3(half, half, -half),
        ];

        foreach (var v in cubeVerts)
        {
            vertices.Add(new GizmoVertex(v, color));
        }

        // 12 triangles (36 indices)
        // csharpier-ignore
        uint[] cubeIndices =
        [
            0, 2, 1, 0, 3, 2,
            4, 6, 5, 4, 7, 6,
            3, 7, 2, 3, 6, 7,
            5, 1, 4, 5, 0, 1,
            1, 7, 4, 1, 2, 7,
            5, 3, 0, 5, 6, 3
        ];

        foreach (var idx in cubeIndices)
        {
            indices.Add(baseIndex + idx);
        }
    }

    /// <summary>
    /// Creates a plane indicator quad for translation gizmo.
    /// The quad is positioned at (PlaneOffset, PlaneOffset) in the plane defined by axis1 and axis2.
    /// </summary>
    private static void CreatePlaneQuad(
        Vector3 axis1,
        Vector3 axis2,
        Vector3 color,
        List<GizmoVertex> vertices,
        List<uint> indices
    )
    {
        uint baseIndex = (uint)vertices.Count;

        // Create a small quad in the plane defined by axis1 and axis2
        // Positioned at offset from center
        var corner = axis1 * GizmoDimensions.PlaneOffset + axis2 * GizmoDimensions.PlaneOffset;
        var v0 = corner;
        var v1 = corner + axis1 * GizmoDimensions.PlaneSize;
        var v2 = corner + axis1 * GizmoDimensions.PlaneSize + axis2 * GizmoDimensions.PlaneSize;
        var v3 = corner + axis2 * GizmoDimensions.PlaneSize;

        vertices.Add(new GizmoVertex(v0, color));
        vertices.Add(new GizmoVertex(v1, color));
        vertices.Add(new GizmoVertex(v2, color));
        vertices.Add(new GizmoVertex(v3, color));

        // Two triangles for the quad (both sides for double-sided rendering)
        // Front face
        indices.Add(baseIndex + 0);
        indices.Add(baseIndex + 1);
        indices.Add(baseIndex + 2);
        indices.Add(baseIndex + 0);
        indices.Add(baseIndex + 2);
        indices.Add(baseIndex + 3);

        // Back face
        indices.Add(baseIndex + 0);
        indices.Add(baseIndex + 2);
        indices.Add(baseIndex + 1);
        indices.Add(baseIndex + 0);
        indices.Add(baseIndex + 3);
        indices.Add(baseIndex + 2);
    }
}
