using System.Numerics;
using Beutl.Graphics3D.Meshes;

namespace Beutl.Graphics3D;

/// <summary>
/// The camera's view frustum, built from a view-projection matrix.
/// </summary>
internal readonly struct ViewFrustum
{
    private readonly Vector4 _left;
    private readonly Vector4 _right;
    private readonly Vector4 _bottom;
    private readonly Vector4 _top;
    private readonly Vector4 _near;
    private readonly Vector4 _far;

    public ViewFrustum(in Matrix4x4 viewProjection)
    {
        var column1 = new Vector4(viewProjection.M11, viewProjection.M21, viewProjection.M31, viewProjection.M41);
        var column2 = new Vector4(viewProjection.M12, viewProjection.M22, viewProjection.M32, viewProjection.M42);
        var column3 = new Vector4(viewProjection.M13, viewProjection.M23, viewProjection.M33, viewProjection.M43);
        var column4 = new Vector4(viewProjection.M14, viewProjection.M24, viewProjection.M34, viewProjection.M44);

        _left = Normalize(column4 + column1);
        _right = Normalize(column4 - column1);
        _bottom = Normalize(column4 + column2);
        _top = Normalize(column4 - column2);
        _near = Normalize(column3);
        _far = Normalize(column4 - column3);
    }

    /// <summary>
    /// Whether any of <paramref name="localBox"/>, transformed by <paramref name="world"/>, may lie inside the
    /// frustum. False only when all eight corners are outside the same plane.
    /// </summary>
    public bool MayContain(BoundingBox localBox, Matrix4x4 world)
    {
        Span<Vector4> corners = stackalloc Vector4[8];
        for (int i = 0; i < 8; i++)
        {
            var local = new Vector3(
                (i & 1) == 0 ? localBox.Min.X : localBox.Max.X,
                (i & 2) == 0 ? localBox.Min.Y : localBox.Max.Y,
                (i & 4) == 0 ? localBox.Min.Z : localBox.Max.Z
            );
            Vector3 transformed = Vector3.Transform(local, world);
            if (!float.IsFinite(transformed.X) || !float.IsFinite(transformed.Y) || !float.IsFinite(transformed.Z))
                return true;

            corners[i] = new Vector4(transformed, 1f);
        }

        return !Outside(_left, corners)
            && !Outside(_right, corners)
            && !Outside(_bottom, corners)
            && !Outside(_top, corners)
            && !Outside(_near, corners)
            && !Outside(_far, corners);
    }

    private static bool Outside(Vector4 plane, ReadOnlySpan<Vector4> corners)
    {
        for (int i = 0; i < corners.Length; i++)
        {
            float distance = Vector4.Dot(corners[i], plane);
            if (distance >= 0f || !float.IsFinite(distance))
                return false;
        }

        return true;
    }

    private static Vector4 Normalize(Vector4 plane)
    {
        float length = new Vector3(plane.X, plane.Y, plane.Z).Length();
        return length > 0f && float.IsFinite(length) ? plane / length : Vector4.Zero;
    }
}
