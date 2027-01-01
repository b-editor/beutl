using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Utilities;

namespace Beutl.Graphics3D.Camera;

/// <summary>
/// Base class for 3D cameras.
/// </summary>
public abstract partial class Camera3D : EngineObject
{
    public Camera3D()
    {
        ScanProperties<Camera3D>();
    }

    // At the default 60 degree field of view this distance shows the z = 0 plane at one unit per pixel for a
    // 1080 px tall render, so 2D content placed there keeps its 2D size.
    internal const float DefaultDistance = 935.3074f;

    [Display(Name = nameof(GraphicsStrings.Position), ResourceType = typeof(GraphicsStrings)), NumberStep(1, 0.1)]
    public IExpressionProperty<Vector3> Position { get; } = Property.CreateAnimatable(new Vector3(0, 0, -DefaultDistance));

    [Display(Name = nameof(GraphicsStrings.Target), ResourceType = typeof(GraphicsStrings)), NumberStep(1, 0.1)]
    public IExpressionProperty<Vector3> Target { get; } = Property.CreateAnimatable(Vector3.Zero);

    [Display(Name = nameof(GraphicsStrings.Camera3D_Up), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Vector3> Up { get; } = Property.CreateAnimatable(-Vector3.UnitY);

    /// <summary>
    /// Gets how far the camera is turned around the line it looks along, in degrees, from where <see cref="Up"/> is at the top.
    /// It leans to the right above 0.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Camera3D_Roll), ResourceType = typeof(GraphicsStrings)), NumberStep(1, 0.1)]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> Roll { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.Camera3D_NearPlane), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> NearPlane { get; } = Property.CreateAnimatable(1f);

    [Display(Name = nameof(GraphicsStrings.Camera3D_FarPlane), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> FarPlane { get; } = Property.CreateAnimatable(10000f);

    // What is up in the picture: the up vector after the camera leaned.
    internal Vector3 EvaluatePictureUp(CompositionContext context)
        => TurnUp(Position.Evaluate(context), Target.Evaluate(context), Up.Evaluate(context), Roll.Evaluate(context));

    private static Vector3 TurnUp(Vector3 position, Vector3 target, Vector3 up, float roll)
    {
        if (roll == 0) return up;

        Vector3 forward = Vector3.Normalize(target - position);
        Vector3 right = Vector3.Normalize(Vector3.Cross(forward, up));
        (float sin, float cos) = MathF.SinCos(MathUtilities.Deg2Rad(roll));
        return right * sin + Vector3.Cross(right, forward) * cos;
    }

    /// <summary>
    /// Gets the view matrix for this camera.
    /// </summary>
    public Matrix4x4 GetViewMatrix(Resource resource)
    {
        return resource.GetViewMatrix();
    }

    /// <summary>
    /// Gets the projection matrix for this camera.
    /// </summary>
    /// <param name="resource">The resource containing evaluated property values.</param>
    /// <param name="aspectRatio">The aspect ratio of the render target.</param>
    /// <returns>The projection matrix.</returns>
    public abstract Matrix4x4 GetProjectionMatrix(Resource resource, float aspectRatio);

    /// <summary>
    /// Gets the combined view-projection matrix.
    /// </summary>
    public Matrix4x4 GetViewProjectionMatrix(Resource resource, float aspectRatio)
    {
        return GetViewMatrix(resource) * GetProjectionMatrix(resource, aspectRatio);
    }

    public abstract partial class Resource
    {
        // What is up in the picture: the up vector after the camera leaned.
        internal Vector3 PictureUp => TurnUp(Position, Target, Up, Roll);

        /// <summary>
        /// Gets the view matrix for this camera.
        /// </summary>
        public Matrix4x4 GetViewMatrix()
        {
            Matrix4x4 view = Matrix4x4.CreateLookAt(Position, Target, Up);
            // The picture turns the other way around.
            return Roll == 0 ? view : view * Matrix4x4.CreateRotationZ(MathUtilities.Deg2Rad(Roll));
        }

        /// <summary>
        /// Gets the projection matrix for this camera.
        /// </summary>
        /// <param name="aspectRatio">The aspect ratio of the render target.</param>
        /// <returns>The projection matrix.</returns>
        public abstract Matrix4x4 GetProjectionMatrix(float aspectRatio);
    }
}
