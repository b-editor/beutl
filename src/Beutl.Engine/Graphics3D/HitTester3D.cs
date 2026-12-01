using System.Numerics;
using Beutl.Graphics;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;

namespace Beutl.Graphics3D;

/// <summary>
/// Represents a ray for 3D hit testing.
/// </summary>
public readonly struct Ray3D
{
    public Ray3D(Vector3 origin, Vector3 direction)
    {
        Origin = origin;
        Direction = Vector3.Normalize(direction);
    }

    /// <summary>
    /// The origin point of the ray.
    /// </summary>
    public Vector3 Origin { get; }

    /// <summary>
    /// The normalized direction of the ray.
    /// </summary>
    public Vector3 Direction { get; }

    /// <summary>
    /// Gets a point along the ray at the specified distance.
    /// </summary>
    public Vector3 GetPoint(float distance) => Origin + Direction * distance;
}

/// <summary>
/// Provides 3D hit testing functionality using ray casting.
/// </summary>
public static class HitTester3D
{
    /// <summary>
    /// Performs a hit test at the specified screen point (recursively searches children).
    /// </summary>
    /// <param name="screenPoint">The point in screen coordinates.</param>
    /// <param name="width">The viewport width.</param>
    /// <param name="height">The viewport height.</param>
    /// <param name="camera">The camera resource.</param>
    /// <param name="objects">The list of 3D objects to test against.</param>
    /// <returns>The closest 3D object at that point, or null if none.</returns>
    public static Object3D.Resource? HitTest(
        Point screenPoint,
        int width,
        int height,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects)
        => HitTest(screenPoint, width, height, camera, objects, surfaceDensity: null);

    internal static Object3D.Resource? HitTest(
        Point screenPoint,
        int width,
        int height,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        float? surfaceDensity)
    {
        if (objects.Count == 0)
            return null;

        if (!TryCreateSegmentFromScreen(screenPoint, width, height, camera, out var ray, out float maxDistance))
            return null;

        ObjectHit closest = ObjectHit.None;

        foreach (var obj in objects)
        {
            ObjectHit hit = HitTestRecursive(ray, maxDistance, obj, Matrix4x4.Identity, surfaceDensity);
            if (hit.Object != null && IsCloser(hit, closest))
                closest = hit;
        }

        return closest.Object;
    }

    /// <summary>
    /// Recursively performs hit testing on an object and its children.
    /// </summary>
    private static ObjectHit HitTestRecursive(
        Ray3D ray,
        float maxDistance,
        Object3D.Resource obj,
        Matrix4x4 parentMatrix,
        float? surfaceDensity)
    {
        if (!obj.IsEnabled)
            return ObjectHit.None;

        ObjectHit closest = ObjectHit.None;

        var worldMatrix = obj.GetWorldMatrix() * parentMatrix;

        var children = obj.GetChildResources();
        foreach (var child in children)
        {
            ObjectHit hit = HitTestRecursive(ray, maxDistance, child, worldMatrix, surfaceDensity);
            if (hit.Object != null && IsCloser(hit, closest))
                closest = hit;
        }

        if (TryHitObject(ray, maxDistance, obj, worldMatrix, surfaceDensity, out ObjectHit own)
            && own.Distance < closest.Distance)
        {
            closest = own;
        }

        return closest;
    }

    /// <summary>
    /// Performs a hit test and returns the path from root to the hit object.
    /// </summary>
    /// <param name="screenPoint">The point in screen coordinates.</param>
    /// <param name="width">The viewport width.</param>
    /// <param name="height">The viewport height.</param>
    /// <param name="camera">The camera resource.</param>
    /// <param name="objects">The list of 3D objects to test against.</param>
    /// <returns>A list representing the path from root to the closest hit object, or empty if none.</returns>
    public static IReadOnlyList<Object3D.Resource> HitTestWithPath(
        Point screenPoint,
        int width,
        int height,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects)
        => HitTestWithPath(screenPoint, width, height, camera, objects, surfaceDensity: null);

    internal static IReadOnlyList<Object3D.Resource> HitTestWithPath(
        Point screenPoint,
        int width,
        int height,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        float? surfaceDensity)
    {
        if (HitTest(screenPoint, width, height, camera, objects, surfaceDensity) is not { } hit)
            return [];

        var path = new List<Object3D.Resource>();
        return TryFindPath(objects, hit, path) ? path : [];
    }

    // Collects the enabled objects from a root down to target, the same ones HitTestRecursive passed through.
    private static bool TryFindPath(
        IReadOnlyList<Object3D.Resource> objects,
        Object3D.Resource target,
        List<Object3D.Resource> path)
    {
        foreach (Object3D.Resource obj in objects)
        {
            if (!obj.IsEnabled)
                continue;

            path.Add(obj);
            if (ReferenceEquals(obj, target) || TryFindPath(obj.GetChildResources(), target, path))
                return true;

            path.RemoveAt(path.Count - 1);
        }

        return false;
    }

    /// <summary>
    /// Tries to create a ray from screen coordinates.
    /// </summary>
    /// <param name="screenPoint">The screen point.</param>
    /// <param name="width">The viewport width.</param>
    /// <param name="height">The viewport height.</param>
    /// <param name="camera">The camera resource.</param>
    /// <param name="ray">The resulting ray in world space.</param>
    /// <returns>True if the ray was successfully created.</returns>
    public static bool TryCreateRayFromScreen(
        Point screenPoint,
        int width,
        int height,
        Camera3D.Resource camera,
        out Ray3D ray)
    {
        return TryCreateSegmentFromScreen(screenPoint, width, height, camera, out ray, out _);
    }

    // The ray starts on the near plane; length is how far along it the far plane lies.
    private static bool TryCreateSegmentFromScreen(
        Point screenPoint,
        int width,
        int height,
        Camera3D.Resource camera,
        out Ray3D ray,
        out float length)
    {
        ray = default;
        length = 0;

        float ndcX = (2.0f * screenPoint.X / width) - 1.0f;
        float ndcY = 1.0f - (2.0f * screenPoint.Y / height);

        float aspectRatio = (float)width / height;
        var viewMatrix = camera.GetViewMatrix();
        var projMatrix = camera.GetProjectionMatrix(aspectRatio);

        if (!Matrix4x4.Invert(viewMatrix, out var invView))
            return false;
        if (!Matrix4x4.Invert(projMatrix, out var invProj))
            return false;

        var nearPoint = new Vector4(ndcX, ndcY, 0, 1);
        var farPoint = new Vector4(ndcX, ndcY, 1, 1);

        nearPoint = Vector4.Transform(nearPoint, invProj);
        farPoint = Vector4.Transform(farPoint, invProj);

        nearPoint /= nearPoint.W;
        farPoint /= farPoint.W;

        nearPoint = Vector4.Transform(nearPoint, invView);
        farPoint = Vector4.Transform(farPoint, invView);

        var rayOrigin = new Vector3(nearPoint.X, nearPoint.Y, nearPoint.Z);
        var rayEnd = new Vector3(farPoint.X, farPoint.Y, farPoint.Z);
        var rayDirection = rayEnd - rayOrigin;

        ray = new Ray3D(rayOrigin, rayDirection);
        length = rayDirection.Length();
        return true;
    }

    // What the ray met: the object, how far along the ray, and the material of the part it met.
    private readonly record struct ObjectHit(Object3D.Resource? Object, float Distance, Material3D.Resource? Material)
    {
        public static readonly ObjectHit None = new(null, float.MaxValue, null);
    }

    // At equal depth the surface drawn first and writing depth shows, since later ones pass only when strictly
    // nearer. Opaque-pass objects are drawn first, in scene order, and write depth, so they beat everything in
    // the transparent pass and the earlier of them wins. In the transparent pass objects are drawn in scene
    // order at equal depth: the later one shows on top unless the earlier one wrote depth. An object's parts can
    // be drawn in either pass, so the materials compared are those of the parts the ray met.
    private static bool IsCloser(in ObjectHit candidate, in ObjectHit current)
    {
        if (candidate.Distance != current.Distance || current.Object is null)
            return candidate.Distance < current.Distance;

        if (current.Material?.IsTransparent != true)
            return false;

        return candidate.Material?.IsTransparent != true || current.Material?.WritesDepth != true;
    }

    /// <summary>
    /// Whether <paramref name="ray"/> hits one of the object's own parts before the far plane, and which part
    /// shows there.
    /// </summary>
    /// <remarks>
    /// The distance is measured in world space, so objects under differently scaled parents compare
    /// correctly. The object also gets to reject a hit on an area of its meshes that shows nothing.
    /// </remarks>
    private static bool TryHitObject(
        Ray3D ray,
        float maxDistance,
        Object3D.Resource obj,
        Matrix4x4 worldMatrix,
        float? surfaceDensity,
        out ObjectHit hit)
    {
        hit = ObjectHit.None;
        if (!Matrix4x4.Invert(worldMatrix, out Matrix4x4 invWorld))
            return false;

        Ray3D localRay = TransformRay(ray, invWorld);
        bool mirrored = worldMatrix.GetDeterminant() < 0;
        // Parts are drawn in index order, so they settle ties as objects in scene order do.
        for (int part = 0; part < obj.PartCount; part++)
        {
            Mesh.Resource? mesh = obj.GetPartMesh(part);
            Material3D.Resource? material = obj.GetPartMaterial(part);
            if (mesh == null
                || material?.IsInvisible == true
                || !RayIntersectsBoundingBox(localRay, mesh.GetBoundingBox(), out _)
                || !RayIntersectsMesh(
                    localRay,
                    mesh,
                    cullBackFaces: material?.IsDoubleSided != true,
                    mirrored,
                    material?.Cutout,
                    out float localDistance,
                    surfaceDensity))
            {
                continue;
            }

            Vector3 localPoint = localRay.GetPoint(localDistance);
            float distance = Vector3.Distance(ray.Origin, Vector3.Transform(localPoint, worldMatrix));
            var partHit = new ObjectHit(obj, distance, material);
            if (distance <= maxDistance && obj.HitTestContent(localPoint) && IsCloser(partHit, hit))
                hit = partHit;
        }

        return hit.Object != null;
    }

    /// <summary>
    /// Transforms a ray by a matrix.
    /// </summary>
    /// <param name="ray">The ray to transform.</param>
    /// <param name="matrix">The transformation matrix.</param>
    /// <returns>The transformed ray.</returns>
    public static Ray3D TransformRay(Ray3D ray, Matrix4x4 matrix)
    {
        var origin = Vector3.Transform(ray.Origin, matrix);
        var endPoint = Vector3.Transform(ray.GetPoint(1.0f), matrix);
        return new Ray3D(origin, endPoint - origin);
    }

    /// <summary>
    /// Tests if a ray intersects with an axis-aligned bounding box.
    /// </summary>
    /// <param name="ray">The ray to test.</param>
    /// <param name="bbox">The bounding box.</param>
    /// <param name="distance">The distance to the intersection point.</param>
    /// <returns>True if the ray intersects the bounding box.</returns>
    public static bool RayIntersectsBoundingBox(Ray3D ray, BoundingBox bbox, out float distance)
    {
        distance = 0;

        float tMin = float.NegativeInfinity;
        float tMax = float.PositiveInfinity;

        if (!IntersectSlab(ray.Origin.X, ray.Direction.X, bbox.Min.X, bbox.Max.X, ref tMin, ref tMax)
            || !IntersectSlab(ray.Origin.Y, ray.Direction.Y, bbox.Min.Y, bbox.Max.Y, ref tMin, ref tMax)
            || !IntersectSlab(ray.Origin.Z, ray.Direction.Z, bbox.Min.Z, bbox.Max.Z, ref tMin, ref tMax))
        {
            return false;
        }

        distance = tMin >= 0 ? tMin : tMax;
        return distance >= 0;
    }

    // One axis of the slab test: narrows [tMin, tMax] to where the ray lies between the box's two planes on this
    // axis, and reports a miss once the interval is empty or a ray parallel to the planes starts outside them.
    private static bool IntersectSlab(float origin, float direction, float min, float max, ref float tMin, ref float tMax)
    {
        if (Math.Abs(direction) > float.Epsilon)
        {
            float t1 = (min - origin) / direction;
            float t2 = (max - origin) / direction;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = Math.Max(tMin, t1);
            tMax = Math.Min(tMax, t2);
            return !(tMin > tMax);
        }

        return !(origin < min || origin > max);
    }

    /// <summary>
    /// Tests if a ray intersects with a mesh.
    /// </summary>
    /// <param name="ray">The ray to test.</param>
    /// <param name="mesh">The mesh to test against.</param>
    /// <param name="distance">The distance to the closest intersection point.</param>
    /// <returns>True if the ray intersects the mesh.</returns>
    public static bool RayIntersectsMesh(Ray3D ray, Mesh.Resource mesh, out float distance)
        => RayIntersectsMesh(ray, mesh, cullBackFaces: false, mirrored: false, cutout: null, out distance);

    /// <summary>
    /// Tests if a ray intersects with a mesh, skipping triangles that face away from the ray when
    /// <paramref name="cullBackFaces"/> is set, as rendering does for one-sided materials.
    /// </summary>
    /// <param name="mirrored">
    /// Whether the mesh is drawn through a mirroring transform, which reverses its winding and so swaps which
    /// side rendering culls.
    /// </param>
    /// <param name="cutout">What cuts holes in the mesh, which the ray goes through to what is behind them.</param>
    internal static bool RayIntersectsMesh(
        Ray3D ray,
        Mesh.Resource mesh,
        bool cullBackFaces,
        bool mirrored,
        AlphaCutout? cutout,
        out float distance,
        float? surfaceDensity = null)
    {
        distance = float.MaxValue;
        bool hit = false;

        var vertices = mesh.GetVertices();
        var indices = mesh.GetIndices();

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            var v0 = vertices[(int)indices[i]].Position;
            var v1 = vertices[(int)indices[i + 1]].Position;
            var v2 = vertices[(int)indices[i + 2]].Position;

            // Rendering decides the front face by winding, not by normals: in Beutl's meshes the front
            // face's winding normal points into the mesh, so a ray reaches a front face along it. A mirroring
            // transform reverses the winding and so culls the other side.
            if (cullBackFaces
                && (Vector3.Dot(ray.Direction, Vector3.Cross(v1 - v0, v2 - v0)) <= 0) != mirrored)
            {
                continue;
            }

            if (RayIntersectsTriangle(ray, v0, v1, v2, out float t, out float u, out float v))
            {
                if (t > 0 && t < distance)
                {
                    if (cutout is { } holes)
                    {
                        Vector2 texCoord = vertices[(int)indices[i]].TexCoord * (1 - u - v)
                            + vertices[(int)indices[i + 1]].TexCoord * u
                            + vertices[(int)indices[i + 2]].TexCoord * v;
                        if (holes.IsCutOutAt(texCoord, surfaceDensity))
                            continue;
                    }

                    distance = t;
                    hit = true;
                }
            }
        }

        return hit;
    }

    /// <summary>
    /// Tests if a ray intersects with a triangle using the Möller–Trumbore algorithm.
    /// </summary>
    /// <param name="ray">The ray to test.</param>
    /// <param name="v0">First vertex of the triangle.</param>
    /// <param name="v1">Second vertex of the triangle.</param>
    /// <param name="v2">Third vertex of the triangle.</param>
    /// <param name="t">The distance along the ray to the intersection point.</param>
    /// <returns>True if the ray intersects the triangle.</returns>
    public static bool RayIntersectsTriangle(Ray3D ray, Vector3 v0, Vector3 v1, Vector3 v2, out float t)
        => RayIntersectsTriangle(ray, v0, v1, v2, out t, out _, out _);

    // u and v are the weights of v1 and v2 at the intersection.
    private static bool RayIntersectsTriangle(
        Ray3D ray, Vector3 v0, Vector3 v1, Vector3 v2, out float t, out float u, out float v)
    {
        const float epsilon = 1e-8f;
        t = 0;
        u = 0;
        v = 0;

        var edge1 = v1 - v0;
        var edge2 = v2 - v0;

        var h = Vector3.Cross(ray.Direction, edge2);
        float a = Vector3.Dot(edge1, h);

        if (a > -epsilon && a < epsilon)
            return false; // Ray is parallel to triangle

        float f = 1.0f / a;
        var s = ray.Origin - v0;
        u = f * Vector3.Dot(s, h);

        if (u < 0 || u > 1)
            return false;

        var q = Vector3.Cross(s, edge1);
        v = f * Vector3.Dot(ray.Direction, q);

        if (v < 0 || u + v > 1)
            return false;

        t = f * Vector3.Dot(edge2, q);
        return t > epsilon;
    }
}
