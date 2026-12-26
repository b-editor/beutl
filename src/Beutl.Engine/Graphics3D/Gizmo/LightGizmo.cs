using System.Numerics;
using Beutl.Graphics;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Media;

namespace Beutl.Graphics3D.Gizmo;

internal enum LightMarkerShape
{
    Point,
    Spot,
    Directional,
}

internal readonly record struct LightMarker(
    Light3D.Resource Light,
    LightMarkerShape Shape,
    Vector3 Position,
    Quaternion Orientation,
    float Scale,
    Vector3 Color
)
{
    /// <summary>The middle of the drawn shape. A spot light's cone starts at the light and opens away from it.</summary>
    public Vector3 Center =>
        Shape == LightMarkerShape.Spot
            ? Position
                + Vector3.Transform(Vector3.UnitZ, Orientation) * (GizmoMesh.SpotLightMarkerLength * 0.5f * Scale)
            : Position;
}

internal static class LightGizmo
{
    private const float HitRadius = 0.16f;

    public static List<LightMarker> CreateMarkers(
        Camera3D.Resource camera,
        IReadOnlyList<Light3D.Resource> lights,
        float aspectRatio
    )
    {
        var markers = new List<LightMarker>();

        Vector3 toTarget = camera.Target - camera.Position;
        float targetDistance = toTarget.Length();
        Vector3 forward = targetDistance > 1e-6f ? toTarget / targetDistance : Vector3.UnitZ;
        Vector3 up = camera.Up;
        Vector3 right = Vector3.Cross(forward, up);
        right = right.LengthSquared() > 1e-12f ? Vector3.Normalize(right) : Vector3.UnitX;
        Vector3 cameraUp = Vector3.Cross(right, forward);
        cameraUp = cameraUp.LengthSquared() > 1e-12f ? Vector3.Normalize(cameraUp) : -Vector3.UnitY;

        float depth = MathF.Max(targetDistance, camera.NearPlane * 2f);
        Vector3 viewCenter = camera.Position + forward * depth;
        float height =
            GizmoHitTester.GetWorldScale(camera, viewCenter, aspectRatio) / GizmoHitTester.ViewHeightFraction;
        float width = height * aspectRatio;
        Vector3 topLeft = viewCenter - right * (width * 0.5f) + cameraUp * (height * 0.5f);

        int directionalColumn = 0;
        int directionalRow = 0;

        foreach (Light3D.Resource light in lights)
        {
            if (!light.IsEnabled)
                continue;

            switch (light)
            {
                case PointLight3D.Resource point:
                    if (TryGetMarkerPosition(camera, forward, point.Position, out Vector3 pointPosition))
                    {
                        markers.Add(
                            new LightMarker(
                                light,
                                LightMarkerShape.Point,
                                pointPosition,
                                Quaternion.Identity,
                                GizmoHitTester.GetWorldScale(camera, pointPosition, aspectRatio),
                                GetMarkerColor(light.Color)
                            )
                        );
                    }

                    break;

                case SpotLight3D.Resource spot:
                    if (TryGetMarkerPosition(camera, forward, spot.Position, out Vector3 spotPosition))
                    {
                        markers.Add(
                            new LightMarker(
                                light,
                                LightMarkerShape.Spot,
                                spotPosition,
                                GetOrientation(spot.Direction),
                                GizmoHitTester.GetWorldScale(camera, spotPosition, aspectRatio),
                                GetMarkerColor(light.Color)
                            )
                        );
                    }

                    break;

                case DirectionalLight3D.Resource directional:
                    float offsetX = 0.2f * height + directionalColumn * 0.25f * height;
                    if (directionalColumn > 0 && offsetX > width - 0.2f * height)
                    {
                        directionalColumn = 0;
                        directionalRow++;
                        offsetX = 0.2f * height;
                    }

                    float offsetY = 0.2f * height + directionalRow * 0.25f * height;
                    Vector3 position = topLeft + right * offsetX - cameraUp * offsetY;
                    markers.Add(
                        new LightMarker(
                            light,
                            LightMarkerShape.Directional,
                            position,
                            GetOrientation(directional.Direction),
                            GizmoHitTester.GetWorldScale(camera, position, aspectRatio),
                            GetMarkerColor(light.Color)
                        )
                    );
                    directionalColumn++;
                    break;
            }
        }

        return markers;
    }

    public static LightMarker? HitTest(
        Point screenPoint,
        int width,
        int height,
        Camera3D.Resource camera,
        IReadOnlyList<LightMarker> markers
    )
    {
        if (
            markers.Count == 0
            || !HitTester3D.TryCreateRayFromScreen(screenPoint, width, height, camera, out Ray3D ray)
        )
        {
            return null;
        }

        LightMarker? best = null;
        float bestScore = float.MaxValue;
        foreach (LightMarker marker in markers)
        {
            float scale = marker.Scale;
            if (!float.IsFinite(scale) || scale <= 0f)
                continue;

            Vector3 center = marker.Center;
            float distanceAlongRay = Vector3.Dot(center - ray.Origin, ray.Direction);
            Vector3 closest = distanceAlongRay >= 0f ? ray.GetPoint(distanceAlongRay) : ray.Origin;
            float distance = Vector3.Distance(center, closest);
            if (distance > HitRadius * scale)
                continue;

            float score = distance / scale;
            if (score < bestScore)
            {
                bestScore = score;
                best = marker;
            }
        }

        return best;
    }

    public static Quaternion GetOrientation(Vector3 direction)
    {
        if (!IsFinite(direction) || direction.LengthSquared() < 1e-12f)
            return Quaternion.Identity;

        Vector3 target = Vector3.Normalize(direction);
        float dot = Vector3.Dot(Vector3.UnitZ, target);
        Vector3 axis = Vector3.Cross(Vector3.UnitZ, target);
        float axisLengthSquared = axis.LengthSquared();
        if (axisLengthSquared < 1e-12f)
        {
            return target.Z >= 0f
                ? Quaternion.Identity
                : Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI));
        }

        float axisLength = MathF.Sqrt(axisLengthSquared);
        axis /= axisLength;
        float angle = MathF.Atan2(axisLength, dot);
        return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis, angle));
    }

    public static GizmoMode GetEffectiveMode(LightMarkerShape shape, GizmoMode selected)
    {
        if (selected == GizmoMode.None)
            return GizmoMode.None;

        return shape switch
        {
            LightMarkerShape.Point => GizmoMode.Translate,
            LightMarkerShape.Directional => GizmoMode.Rotate,
            LightMarkerShape.Spot => selected == GizmoMode.Rotate ? GizmoMode.Rotate : GizmoMode.Translate,
            _ => selected,
        };
    }

    /// <summary>
    /// Whether the gizmo has its Z ring. A light's local Z axis is its direction, which turning around cannot change.
    /// </summary>
    public static bool HasRollRing(bool isLight, GizmoMode mode, GizmoSpace space) =>
        !isLight || mode != GizmoMode.Rotate || space != GizmoSpace.Local;

    private static bool TryGetMarkerPosition(
        Camera3D.Resource camera,
        Vector3 forward,
        Vector3 position,
        out Vector3 markerPosition
    )
    {
        markerPosition = position;
        if (!IsFinite(position))
            return false;

        float depth = Vector3.Dot(position - camera.Position, forward);
        return float.IsFinite(depth) && depth > camera.NearPlane;
    }

    private static Vector3 GetMarkerColor(Color color)
    {
        var rgb = new Vector3(color.R / 255f, color.G / 255f, color.B / 255f);
        float max = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
        if (max <= 1e-6f)
            return new Vector3(0.7f);

        return rgb / max;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
