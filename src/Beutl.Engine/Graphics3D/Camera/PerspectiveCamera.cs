using System;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Language;

namespace Beutl.Graphics3D.Camera;

/// <summary>
/// A perspective projection camera for 3D scenes.
/// </summary>
[Display(Name = nameof(GraphicsStrings.PerspectiveCamera), ResourceType = typeof(GraphicsStrings))]
public partial class PerspectiveCamera : Camera3D
{
    public PerspectiveCamera()
    {
        ScanProperties<PerspectiveCamera>();
    }

    /// <summary>
    /// Gets the vertical field of view in degrees.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PerspectiveCamera_FieldOfView), ResourceType = typeof(GraphicsStrings))]
    [Range(1f, 179f), NumberStep(1, 0.1)]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> FieldOfView { get; } = Property.CreateAnimatable(60f);

    /// <summary>Enables depth-of-field blur based on distance from the focus plane.</summary>
    [Display(Name = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    public IExpressionProperty<bool> DepthOfField { get; } = Property.CreateAnimatable(false);

    /// <summary>
    /// Selects whether focus follows <see cref="Camera3D.Target"/> or uses <see cref="FocusDistance"/>. A <see cref="Bokeh"/> that
    /// follows the camera takes it from here too, also while <see cref="DepthOfField"/> is off.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PerspectiveCamera_FocusMode), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    public IExpressionProperty<CameraFocusMode> FocusMode { get; } = Property.CreateExpression(CameraFocusMode.Target);

    /// <summary>Distance from the camera to the plane of sharpest focus, in 3D scene units.</summary>
    [Display(Name = nameof(GraphicsStrings.PerspectiveCamera_FocusDistance), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    [Range(0.001f, float.MaxValue), NumberStep(10, 1)]
    [UsedWhen(nameof(FocusMode), CameraFocusMode.Distance)]
    public IExpressionProperty<float> FocusDistance { get; } = Property.CreateAnimatable(DefaultDistance);

    /// <summary>Width of the in-focus band around the focus distance, in 3D scene units.</summary>
    [Display(Name = nameof(GraphicsStrings.PerspectiveCamera_FocusRange), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    [Range(0f, float.MaxValue), NumberStep(10, 1)]
    [UsedWhen(nameof(DepthOfField), true)]
    public IExpressionProperty<float> FocusRange { get; } = Property.CreateAnimatable(0f);

    /// <summary>Maximum circle-of-confusion blur radius at infinity, in composition pixels.</summary>
    [Display(Name = nameof(GraphicsStrings.PerspectiveCamera_BlurRadius), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    [Range(0f, float.MaxValue), NumberStep(1, 0.1)]
    [UsedWhen(nameof(DepthOfField), true)]
    public IExpressionProperty<float> BlurRadius { get; } = Property.CreateAnimatable(12f);

    [Display(Name = nameof(GraphicsStrings.Bokeh_Shape), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    [UsedWhen(nameof(DepthOfField), true)]
    public IExpressionProperty<BokehShape> BokehShape { get; } = Property.CreateExpression(Graphics.Effects.BokehShape.Circle);

    [Display(Name = nameof(GraphicsStrings.Bokeh_Sides), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    [Range(3, 12)]
    [UsedWhen(nameof(DepthOfField), true)]
    [UsedWhen(nameof(BokehShape), Graphics.Effects.BokehShape.Polygon)]
    public IExpressionProperty<int> BokehSides { get; } = Property.CreateAnimatable(6);

    [Display(Name = nameof(GraphicsStrings.Bokeh_Rotation), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    [Unit(PropertyUnit.Degrees)]
    [UsedWhen(nameof(DepthOfField), true)]
    [UsedWhen(nameof(BokehShape), Graphics.Effects.BokehShape.Polygon)]
    public IExpressionProperty<float> BokehRotation { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.Bokeh_Highlight), Description = nameof(GraphicsStrings.Bokeh_Highlight_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    [Range(0f, float.MaxValue)]
    [Unit(PropertyUnit.Percent)]
    [UsedWhen(nameof(DepthOfField), true)]
    public IExpressionProperty<float> BokehHighlight { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.Bokeh_Quality), Description = nameof(GraphicsStrings.Bokeh_Quality_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.PerspectiveCamera_DepthOfField))]
    [UsedWhen(nameof(DepthOfField), true)]
    public IExpressionProperty<BokehQuality> BokehQuality { get; } = Property.CreateExpression(Graphics.Effects.BokehQuality.Medium);

    /// <inheritdoc />
    public override Matrix4x4 GetProjectionMatrix(Camera3D.Resource resource, float aspectRatio)
    {
        var perspectiveResource = (Resource)resource;
        float fovRadians = perspectiveResource.FieldOfView * MathF.PI / 180f;
        return Matrix4x4.CreatePerspectiveFieldOfView(
            fovRadians,
            aspectRatio,
            resource.NearPlane,
            resource.FarPlane);
    }

    public new partial class Resource : Camera3D.Resource
    {
        /// <inheritdoc />
        public override Matrix4x4 GetProjectionMatrix(float aspectRatio)
        {
            float fovRadians = FieldOfView * MathF.PI / 180f;
            return Matrix4x4.CreatePerspectiveFieldOfView(
                fovRadians,
                aspectRatio,
                NearPlane,
                FarPlane);
        }

        internal float ResolveFocusDistance()
        {
            if (FocusMode == CameraFocusMode.Target)
            {
                float dist = Vector3.Distance(Position, Target);
                return float.IsFinite(dist) && dist > 0f ? dist : DefaultDistance;
            }

            return float.IsFinite(FocusDistance) && FocusDistance > 0f ? FocusDistance : DefaultDistance;
        }
    }
}
