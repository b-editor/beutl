using System.Numerics;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Meshes;
using Beutl.Utilities;

namespace Beutl.Graphics3D.Gizmo;

/// <summary>
/// Pure math helpers for 3D viewport manipulation: snapping, Local/World axis resolution,
/// YXZ Euler decomposition matching <see cref="Object3D.Resource.GetWorldMatrix"/>,
/// multi-object pivot transforms, and Frame Selected / orthographic camera fitting.
/// </summary>
public static class Viewport3DTransformMath
{
    public const float MinScaleComponent = 0.001f;
    public const float DefaultEmptyBoundsRadius = 100f;

    public static float SnapValue(float value, float step)
    {
        if (!float.IsFinite(step) || step <= 0f || !float.IsFinite(value))
            return value;

        return MathF.Round(value / step) * step;
    }

    public static Vector3 GetAxisDirection(GizmoAxis axis, GizmoSpace space, Quaternion gizmoOrientation)
    {
        Vector3 baseAxis = axis switch
        {
            GizmoAxis.X => Vector3.UnitX,
            GizmoAxis.Y => Vector3.UnitY,
            GizmoAxis.Z => Vector3.UnitZ,
            _ => Vector3.Zero,
        };

        if (baseAxis == Vector3.Zero)
            return Vector3.Zero;

        return space == GizmoSpace.Local
            ? Vector3.Normalize(Vector3.Transform(baseAxis, gizmoOrientation))
            : baseAxis;
    }

    public static (Vector3 Axis1, Vector3 Axis2) GetPlaneAxes(GizmoAxis axis, GizmoSpace space, Quaternion gizmoOrientation)
    {
        (Vector3 a1, Vector3 a2) = axis switch
        {
            GizmoAxis.XY => (Vector3.UnitX, Vector3.UnitY),
            GizmoAxis.YZ => (Vector3.UnitY, Vector3.UnitZ),
            GizmoAxis.ZX => (Vector3.UnitZ, Vector3.UnitX),
            _ => (Vector3.Zero, Vector3.Zero),
        };

        if (a1 == Vector3.Zero)
            return (Vector3.Zero, Vector3.Zero);

        if (space == GizmoSpace.Local)
        {
            return (
                Vector3.Normalize(Vector3.Transform(a1, gizmoOrientation)),
                Vector3.Normalize(Vector3.Transform(a2, gizmoOrientation)));
        }

        return (a1, a2);
    }

    /// <summary>
    /// Computes the world-space translation delta for a screen-plane movement, constrained to
    /// <paramref name="axis"/> in <paramref name="space"/>, and optionally snapped to <paramref name="snapStep"/>.
    /// In World space, snapping aligns the target pivot position to the world grid on the active axis(es).
    /// In Local space, snapping rounds the displacement along the active local axis(es) to multiples of the step.
    /// </summary>
    public static Vector3 ComputeTranslationDelta(
        Vector3 startPivot,
        Vector3 rawScreenMovement,
        GizmoAxis axis,
        GizmoSpace space,
        Quaternion gizmoOrientation,
        bool snapEnabled,
        float snapStep)
    {
        Vector3 delta;
        if (axis is GizmoAxis.X or GizmoAxis.Y or GizmoAxis.Z)
        {
            Vector3 dir = GetAxisDirection(axis, space, gizmoOrientation);
            float proj = Vector3.Dot(rawScreenMovement, dir);
            if (snapEnabled && snapStep > 0f)
            {
                if (space == GizmoSpace.World)
                {
                    float startCoord = Vector3.Dot(startPivot, dir);
                    float snappedCoord = SnapValue(startCoord + proj, snapStep);
                    proj = snappedCoord - startCoord;
                }
                else
                {
                    proj = SnapValue(proj, snapStep);
                }
            }

            delta = dir * proj;
        }
        else if (axis is GizmoAxis.XY or GizmoAxis.YZ or GizmoAxis.ZX)
        {
            (Vector3 axis1, Vector3 axis2) = GetPlaneAxes(axis, space, gizmoOrientation);
            float proj1 = Vector3.Dot(rawScreenMovement, axis1);
            float proj2 = Vector3.Dot(rawScreenMovement, axis2);
            if (snapEnabled && snapStep > 0f)
            {
                if (space == GizmoSpace.World)
                {
                    float start1 = Vector3.Dot(startPivot, axis1);
                    float start2 = Vector3.Dot(startPivot, axis2);
                    proj1 = SnapValue(start1 + proj1, snapStep) - start1;
                    proj2 = SnapValue(start2 + proj2, snapStep) - start2;
                }
                else
                {
                    proj1 = SnapValue(proj1, snapStep);
                    proj2 = SnapValue(proj2, snapStep);
                }
            }

            delta = axis1 * proj1 + axis2 * proj2;
        }
        else
        {
            delta = rawScreenMovement;
            if (snapEnabled && snapStep > 0f)
            {
                if (space == GizmoSpace.World)
                {
                    Vector3 target = startPivot + delta;
                    target = new Vector3(
                        SnapValue(target.X, snapStep),
                        SnapValue(target.Y, snapStep),
                        SnapValue(target.Z, snapStep));
                    delta = target - startPivot;
                }
                else
                {
                    Quaternion inv = Quaternion.Inverse(gizmoOrientation);
                    Vector3 local = Vector3.Transform(delta, inv);
                    local = new Vector3(
                        SnapValue(local.X, snapStep),
                        SnapValue(local.Y, snapStep),
                        SnapValue(local.Z, snapStep));
                    delta = Vector3.Transform(local, gizmoOrientation);
                }
            }
        }

        return delta;
    }

    public static Quaternion EulerDegreesToQuaternion(Vector3 eulerDegrees)
    {
        return Quaternion.CreateFromYawPitchRoll(
            MathUtilities.Deg2Rad(eulerDegrees.Y),
            MathUtilities.Deg2Rad(eulerDegrees.X),
            MathUtilities.Deg2Rad(eulerDegrees.Z));
    }

    // The world-space rotation that turns by the given one about the axes of the orientation.
    internal static Quaternion ToWorldRotation(Quaternion localRotation, Quaternion orientation)
        => Quaternion.Normalize(
            Quaternion.Concatenate(
                Quaternion.Concatenate(Quaternion.Inverse(orientation), localRotation),
                orientation));

    /// <summary>
    /// Decomposes a rotation quaternion into Euler degrees (X=Pitch, Y=Yaw, Z=Roll) matching
    /// <see cref="Matrix4x4.CreateFromYawPitchRoll(float, float, float)"/> (Rz * Rx * Ry in row-vector form),
    /// unwrapping each component near <paramref name="referenceDegrees"/> to avoid ±180° jumps.
    /// </summary>
    public static Vector3 QuaternionToEulerDegrees(Quaternion q, Vector3 referenceDegrees)
    {
        if (q.LengthSquared() < 1e-12f)
            return referenceDegrees;

        // In single precision, a pitch of 90 degrees comes out up to 0.02 degrees off.
        double length = Math.Sqrt((double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W);
        double x = q.X / length;
        double y = q.Y / length;
        double z = q.Z / length;
        double w = q.W / length;
        double xx = x * x, yy = y * y, zz = z * z;
        double xy = x * y, wz = w * z;
        double xz = x * z, wy = w * y;
        double yz = y * z, wx = w * x;
        double m11 = 1 - 2 * (yy + zz);
        double m12 = 2 * (xy + wz);
        double m13 = 2 * (xz - wy);
        double m22 = 1 - 2 * (xx + zz);
        double m31 = 2 * (xz + wy);
        double m32 = 2 * (yz - wx);
        double m33 = 1 - 2 * (xx + yy);

        double sinPitch = Math.Clamp(-m32, -1.0, 1.0);
        double pitchRad = Math.Asin(sinPitch);

        double yawRad;
        double rollRad;
        if (Math.Abs(m32) < 1 - 1e-10)
        {
            yawRad = Math.Atan2(m31, m33);
            rollRad = Math.Atan2(m12, m22);
        }
        else
        {
            // Gimbal lock: fold roll into yaw cleanly.
            rollRad = 0;
            yawRad = Math.Atan2(-m13, m11);
        }

        const double radiansToDegrees = 180.0 / Math.PI;
        return new Vector3(
            UnwrapAngleDegrees((float)(pitchRad * radiansToDegrees), referenceDegrees.X),
            UnwrapAngleDegrees((float)(yawRad * radiansToDegrees), referenceDegrees.Y),
            UnwrapAngleDegrees((float)(rollRad * radiansToDegrees), referenceDegrees.Z));
    }

    public static float UnwrapAngleDegrees(float angleDegrees, float referenceDegrees)
    {
        float diff = (angleDegrees - referenceDegrees) % 360f;
        if (diff > 180f)
            diff -= 360f;
        else if (diff < -180f)
            diff += 360f;
        return referenceDegrees + diff;
    }

    /// <summary>
    /// Computes an object's new local position and Euler rotation after applying a world-space rotation
    /// <paramref name="worldDeltaRotation"/> about <paramref name="worldPivot"/>.
    /// </summary>
    public static (Vector3 NewLocalPosition, Vector3 NewLocalRotationDegrees) ApplyWorldRotationAroundPivot(
        Vector3 startLocalPosition,
        Vector3 referenceLocalRotationDegrees,
        Vector3 startWorldPosition,
        Quaternion startWorldOrientation,
        Matrix4x4 invParentWorldMatrix,
        Quaternion invParentWorldRotation,
        Vector3 worldPivot,
        Quaternion worldDeltaRotation)
    {
        // Rotate world position around the shared pivot.
        Vector3 offsetFromPivot = startWorldPosition - worldPivot;
        Vector3 rotatedOffset = Vector3.Transform(offsetFromPivot, worldDeltaRotation);
        Vector3 worldPosDelta = rotatedOffset - offsetFromPivot;
        Vector3 localPosDelta = Vector3.TransformNormal(worldPosDelta, invParentWorldMatrix);
        Vector3 newLocalPosition = startLocalPosition + localPosDelta;

        // Compose world orientation (startWorld first, then worldDelta) and bring back to parent space.
        Quaternion newWorldOrientation = Quaternion.Normalize(Quaternion.Concatenate(startWorldOrientation, worldDeltaRotation));
        Quaternion newLocalOrientation = Quaternion.Normalize(Quaternion.Concatenate(newWorldOrientation, invParentWorldRotation));
        Vector3 newLocalRotation = QuaternionToEulerDegrees(newLocalOrientation, referenceLocalRotationDegrees);

        return (newLocalPosition, newLocalRotation);
    }

    /// <summary>
    /// Computes an object's new local position and local scale after applying a scale factor vector
    /// <paramref name="scaleMultiplier"/> about <paramref name="worldPivot"/>.
    /// </summary>
    public static (Vector3 NewLocalPosition, Vector3 NewLocalScale) ApplyScaleAroundPivot(
        Vector3 startLocalPosition,
        Vector3 startLocalScale,
        Vector3 startWorldPosition,
        Matrix4x4 invParentWorldMatrix,
        Vector3 worldPivot,
        Quaternion gizmoOrientation,
        Vector3 scaleMultiplier,
        bool scalePivotOffset)
    {
        Vector3 newScale = new(
            MathF.Max(MinScaleComponent, startLocalScale.X * scaleMultiplier.X),
            MathF.Max(MinScaleComponent, startLocalScale.Y * scaleMultiplier.Y),
            MathF.Max(MinScaleComponent, startLocalScale.Z * scaleMultiplier.Z));

        if (!scalePivotOffset)
            return (startLocalPosition, newScale);

        Vector3 offsetFromPivot = startWorldPosition - worldPivot;
        Quaternion invOrientation = Quaternion.Inverse(gizmoOrientation);
        Vector3 localOffset = Vector3.Transform(offsetFromPivot, invOrientation);
        Vector3 scaledLocalOffset = localOffset * scaleMultiplier;
        Vector3 newWorldOffset = Vector3.Transform(scaledLocalOffset, gizmoOrientation);
        Vector3 worldPosDelta = newWorldOffset - offsetFromPivot;
        Vector3 localPosDelta = Vector3.TransformNormal(worldPosDelta, invParentWorldMatrix);
        return (startLocalPosition + localPosDelta, newScale);
    }

    /// <summary>
    /// Computes a perspective camera's target and position to frame <paramref name="bounds"/> along
    /// <paramref name="viewForward"/>.
    /// </summary>
    public static (Vector3 Position, Vector3 Target) ComputeFramedPerspectiveCamera(
        BoundingBox bounds,
        Vector3 viewForward,
        float fieldOfViewDegrees,
        float aspectRatio,
        float nearPlane,
        float farPlane,
        float padding = 1.35f)
    {
        Vector3 forward = viewForward.LengthSquared() > 1e-8f
            ? Vector3.Normalize(viewForward)
            : Vector3.UnitZ;
        Vector3 center = (bounds.Min + bounds.Max) * 0.5f;
        float radius = Vector3.Distance(bounds.Min, bounds.Max) * 0.5f;
        if (!float.IsFinite(radius) || radius < 1e-3f)
            radius = DefaultEmptyBoundsRadius;

        float safeAspect = MathF.Max(aspectRatio, 0.05f);
        float verticalHalfFov = MathUtilities.Deg2Rad(Math.Clamp(fieldOfViewDegrees, 1f, 170f)) * 0.5f;
        float horizontalHalfFov = MathF.Atan(MathF.Tan(verticalHalfFov) * safeAspect);
        float limitingHalfFov = MathF.Min(verticalHalfFov, horizontalHalfFov);
        float sinHalf = MathF.Max(MathF.Sin(limitingHalfFov), 0.01f);

        float distance = (radius / sinHalf) * padding;
        float minDistance = MathF.Max(nearPlane * 2f, 1f);
        float maxDistance = farPlane > minDistance * 2f ? farPlane * 0.5f : distance;
        distance = Math.Clamp(distance, minDistance, MathF.Max(minDistance, maxDistance));

        return (center - forward * distance, center);
    }

    /// <summary>
    /// Computes an orthographic camera's position, target, and view width to frame <paramref name="bounds"/>.
    /// </summary>
    public static (Vector3 Position, Vector3 Target, float Width) ComputeFramedOrthographicCamera(
        BoundingBox bounds,
        Vector3 viewForward,
        Vector3 cameraUp,
        float aspectRatio,
        float nearPlane,
        float padding = 1.25f,
        float farPlane = 0f)
    {
        Vector3 forward = viewForward.LengthSquared() > 1e-8f
            ? Vector3.Normalize(viewForward)
            : Vector3.UnitZ;
        Vector3 up = cameraUp.LengthSquared() > 1e-8f
            ? Vector3.Normalize(cameraUp)
            : -Vector3.UnitY;
        Vector3 right = Vector3.Cross(forward, up);
        if (right.LengthSquared() < 1e-6f)
            right = Vector3.Cross(forward, Vector3.UnitZ);
        right = Vector3.Normalize(right);
        Vector3 orthoUp = Vector3.Normalize(Vector3.Cross(right, forward));

        Vector3 center = (bounds.Min + bounds.Max) * 0.5f;
        Vector3 halfExtents = (bounds.Max - bounds.Min) * 0.5f;
        float radius = halfExtents.Length();
        if (!float.IsFinite(radius) || radius < 1e-3f)
        {
            halfExtents = new Vector3(DefaultEmptyBoundsRadius);
            radius = DefaultEmptyBoundsRadius;
        }

        // Project AABB onto camera right and up axes for a tight orthographic fit.
        float projectedHalfWidth =
            MathF.Abs(right.X) * halfExtents.X +
            MathF.Abs(right.Y) * halfExtents.Y +
            MathF.Abs(right.Z) * halfExtents.Z;
        float projectedHalfHeight =
            MathF.Abs(orthoUp.X) * halfExtents.X +
            MathF.Abs(orthoUp.Y) * halfExtents.Y +
            MathF.Abs(orthoUp.Z) * halfExtents.Z;

        float safeAspect = MathF.Max(aspectRatio, 0.05f);
        float width = MathF.Max(projectedHalfWidth * 2f, projectedHalfHeight * 2f * safeAspect) * padding;
        width = MathF.Max(width, 1f);

        float minDistance = MathF.Max(nearPlane + radius * 1.1f, nearPlane * 2f);
        float desiredDistance = MathF.Max(MathF.Max(radius * 4f, Camera3D.DefaultDistance), minDistance);
        float distance = desiredDistance;
        if (farPlane > 0f && float.IsFinite(farPlane))
        {
            float maxDistance = farPlane - radius * 1.1f;
            distance = maxDistance >= minDistance
                ? Math.Clamp(desiredDistance, minDistance, maxDistance)
                : minDistance;
        }

        return (center - forward * distance, center, width);
    }

    /// <summary>
    /// Computes the orthographic view width that matches a perspective camera's framing at its target distance.
    /// </summary>
    public static float ComputeEquivalentOrthoWidth(
        Vector3 position,
        Vector3 target,
        float fieldOfViewDegrees,
        float aspectRatio,
        float fallbackWidth = 1920f)
    {
        float dist = Vector3.Distance(position, target);
        if (!float.IsFinite(dist) || dist < 1e-3f)
            return fallbackWidth;

        float safeAspect = MathF.Max(aspectRatio, 0.05f);
        float halfHeight = dist * MathF.Tan(MathUtilities.Deg2Rad(Math.Clamp(fieldOfViewDegrees, 1f, 170f)) * 0.5f);
        float width = 2f * halfHeight * safeAspect;
        return float.IsFinite(width) && width > 1e-3f ? width : fallbackWidth;
    }
}
