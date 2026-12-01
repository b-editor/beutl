using System.Numerics;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Entry for a transparent object to be rendered.
/// </summary>
public struct TransparentObjectEntry
{
    public Object3D.Resource Object;
    public Matrix4x4 WorldMatrix;
    public float DistanceToCamera;

    // Where the entry came in the scene's object order, an object's parts in their own order; it breaks depth
    // ties in that order.
    internal int Order;

    // Which of the object's parts the entry draws.
    internal int Part;
}
