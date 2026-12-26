namespace Beutl.Graphics.Rendering;

/// <summary>
/// Describes the camera and projection semantics of a linear view-space depth channel attached to a render fragment.
/// </summary>
/// <param name="NearPlane">Camera near clip plane distance in 3D scene units.</param>
/// <param name="FarPlane">Camera far clip plane distance in 3D scene units.</param>
/// <param name="ReferenceDepth">
/// Linear distance along the camera view axis to the <c>z = 0</c> reference plane (where 1 3D unit = 1 2D pixel
/// under the default camera).
/// </param>
/// <param name="FocusDistance">Camera focus distance in 3D scene units.</param>
/// <param name="FieldOfView">Vertical field of view in degrees, or <c>0</c> for an orthographic camera.</param>
/// <param name="IsOrthographic">Whether the depth values come from an orthographic projection.</param>
public readonly record struct SceneDepthMetadata(
    float NearPlane,
    float FarPlane,
    float ReferenceDepth,
    float FocusDistance,
    float FieldOfView,
    bool IsOrthographic
);
