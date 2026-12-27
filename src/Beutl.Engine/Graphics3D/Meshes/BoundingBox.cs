using System.Numerics;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// Represents an axis-aligned bounding box.
/// </summary>
public readonly struct BoundingBox
{
    public BoundingBox(Vector3 min, Vector3 max)
    {
        Min = min;
        Max = max;
    }

    public Vector3 Min { get; }
    public Vector3 Max { get; }

    public Vector3 Center => (Min + Max) * 0.5f;
    public Vector3 Size => Max - Min;

    // Bit 0 of the index picks the side along X, bit 1 along Y and bit 2 along Z.
    internal Vector3 GetCorner(int index) => new(
        (index & 1) == 0 ? Min.X : Max.X,
        (index & 2) == 0 ? Min.Y : Max.Y,
        (index & 4) == 0 ? Min.Z : Max.Z);

    // Widens the given bounds to hold this box after the transform.
    internal void Include(Matrix4x4 transform, ref Vector3 min, ref Vector3 max)
    {
        for (int i = 0; i < 8; i++)
        {
            Vector3 transformed = Vector3.Transform(GetCorner(i), transform);
            min = Vector3.Min(min, transformed);
            max = Vector3.Max(max, transformed);
        }
    }
}
