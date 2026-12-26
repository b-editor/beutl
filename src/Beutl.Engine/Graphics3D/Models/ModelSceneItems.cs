using System.Numerics;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Media;

namespace Beutl.Graphics3D.Models;

internal static class ModelSceneItems
{
    public static Camera3D CreateCamera(ModelSource source, int index, Matrix4x4 world)
    {
        ModelCamera camera = source.Cameras[index];
        float scale = ScaleOf(world);
        (Vector3 center, float radius) = GetModelSphere([.. source.GetMeshBounds()], world);
        Vector3 position = Vector3.Transform(camera.Position, world);
        Vector3 direction = NormalizeOrKeep(Vector3.TransformNormal(camera.Direction, world));
        Vector3 up = NormalizeOrKeep(Vector3.TransformNormal(camera.Up, world));
        float distance = Vector3.Dot(center - position, direction);
        // A target closer than a unit could round to the position, which leaves no direction to look in.
        if (!(distance >= 1f))
            distance = Camera3D.DefaultDistance;

        Camera3D result;
        if (camera.OrthographicWidth is { } width)
        {
            result = new OrthographicCamera { Width = { Value = width * scale } };
        }
        else
        {
            var perspective = new PerspectiveCamera();
            if (camera.FieldOfView is { } fieldOfView)
                perspective.FieldOfView.Value = fieldOfView;
            result = perspective;
        }

        if (!string.IsNullOrWhiteSpace(camera.Name))
            result.Name.Value = camera.Name;
        result.Position.Value = position;
        result.Up.Value = up;
        result.Target.Value = position + direction * distance;
        float near = MathF.Max(camera.Near * scale, 0.001f);
        float far = MathF.Max(camera.Far * scale, Vector3.Distance(position, center) + radius);
        if (camera.Far > camera.Near && far > near)
        {
            result.NearPlane.Value = near;
            result.FarPlane.Value = far;
        }

        return result;
    }

    public static IReadOnlyList<Light3D> CreateLights(ModelSource source, Matrix4x4 world)
    {
        if (source.Lights.Count == 0)
            return [];

        float scale = ScaleOf(world);
        (Vector3 Min, Vector3 Max)[] bounds = [.. source.GetMeshBounds()];
        (Vector3 center, float radius) = GetModelSphere(bounds, world);
        (Vector3, float)[] meshes = [.. bounds.Select(mesh => GetSphere(mesh.Min, mesh.Max, world))];
        var items = new List<(float Brightness, Light3D Light)>(source.Lights.Count);
        foreach (ModelLight modelLight in source.Lights)
        {
            Vector3 position = Vector3.Transform(modelLight.Position, world);
            float distance = GetReferenceDistance(position, meshes, center);
            if (distance == 0f)
                distance = 1f;
            float d = distance / scale;

            float constant = modelLight.Attenuation.X;
            float linear = modelLight.Attenuation.Y;
            float quadratic = modelLight.Attenuation.Z;
            float attenuation = constant + linear * d + quadratic * d * d;
            if (!float.IsFinite(attenuation) || attenuation <= 0f)
            {
                constant = 1f;
                linear = 0f;
                quadratic = 0f;
                attenuation = 1f;
            }

            float maxComponent = MathF.Max(modelLight.Color.X, MathF.Max(modelLight.Color.Y, modelLight.Color.Z));
            bool hasColor = float.IsFinite(maxComponent) && maxComponent > 0f;
            float brightness = hasColor
                ? modelLight.Type == LightType.Directional
                    ? maxComponent
                    : maxComponent / attenuation
                : 0f;
            if (!float.IsFinite(brightness))
                brightness = 0f;

            Vector3 direction = NormalizeOrKeep(Vector3.TransformNormal(modelLight.Direction, world));
            Light3D light = modelLight.Type switch
            {
                LightType.Directional => new DirectionalLight3D { Direction = { Value = direction } },
                LightType.Point => new PointLight3D { Position = { Value = position } },
                _ => new SpotLight3D
                {
                    Position = { Value = position },
                    Direction = { Value = direction },
                    InnerConeAngle = { Value = modelLight.InnerConeAngle },
                    OuterConeAngle = { Value = modelLight.OuterConeAngle },
                },
            };

            if (!string.IsNullOrWhiteSpace(modelLight.Name))
                light.Name.Value = modelLight.Name;
            light.Color.Value = hasColor ? ToColor(modelLight.Color / maxComponent) : Colors.Black;

            float constantAttenuation = constant / attenuation;
            float linearAttenuation = linear / (attenuation * scale);
            float quadraticAttenuation = quadratic / (attenuation * scale * scale);
            float range = modelLight.Range is { } fileRange
                ? fileRange * scale
                : MathF.Max(5000f, 2f * (Vector3.Distance(position, center) + radius));
            switch (light)
            {
                case PointLight3D point:
                    point.ConstantAttenuation.Value = constantAttenuation;
                    point.LinearAttenuation.Value = linearAttenuation;
                    point.QuadraticAttenuation.Value = quadraticAttenuation;
                    point.Range.Value = range;
                    break;
                case SpotLight3D spot:
                    spot.ConstantAttenuation.Value = constantAttenuation;
                    spot.LinearAttenuation.Value = linearAttenuation;
                    spot.QuadraticAttenuation.Value = quadraticAttenuation;
                    spot.Range.Value = range;
                    break;
            }

            items.Add((brightness, light));
        }

        float maxBrightness = 0f;
        foreach (var item in items)
            maxBrightness = MathF.Max(maxBrightness, item.Brightness);
        foreach (var (brightness, light) in items)
            light.Intensity.Value = maxBrightness > 0f ? brightness / maxBrightness : 0f;

        return items.OrderByDescending(item => item.Brightness).Select(item => item.Light).ToList();
    }

    // Color.FromLinear rounds down, which would make white 254.
    private static Color ToColor(Vector3 linear)
    {
        return Color.FromRgb(Encode(linear.X), Encode(linear.Y), Encode(linear.Z));

        static byte Encode(float value) => (byte)MathF.Round(Color.LinearToSrgb(Math.Clamp(value, 0f, 1f)) * 255f);
    }

    // How far what the light shines on is. The median of the meshes, so that a large floor or backdrop does not
    // count for more than any other mesh.
    private static float GetReferenceDistance(Vector3 light, (Vector3 Center, float Radius)[] meshes, Vector3 center)
    {
        if (meshes.Length == 0)
            return Vector3.Distance(light, center);

        float[] distances = [.. meshes.Select(mesh => MathF.Max(Vector3.Distance(light, mesh.Center), mesh.Radius))];
        Array.Sort(distances);
        return distances[(distances.Length - 1) / 2];
    }

    private static (Vector3 Center, float Radius) GetModelSphere(
        IReadOnlyList<(Vector3 Min, Vector3 Max)> meshes,
        Matrix4x4 world
    )
    {
        if (meshes.Count == 0)
            return (world.Translation, 0f);

        return GetSphere(
            meshes.Select(mesh => mesh.Min).Aggregate(Vector3.Min),
            meshes.Select(mesh => mesh.Max).Aggregate(Vector3.Max),
            world
        );
    }

    private static (Vector3 Center, float Radius) GetSphere(Vector3 min, Vector3 max, Matrix4x4 world)
    {
        Vector3 worldMin = new(float.PositiveInfinity);
        Vector3 worldMax = new(float.NegativeInfinity);
        for (int i = 0; i < 8; i++)
        {
            var corner = new Vector3(
                (i & 1) == 0 ? min.X : max.X,
                (i & 2) == 0 ? min.Y : max.Y,
                (i & 4) == 0 ? min.Z : max.Z
            );
            Vector3 transformed = Vector3.Transform(corner, world);
            worldMin = Vector3.Min(worldMin, transformed);
            worldMax = Vector3.Max(worldMax, transformed);
        }

        return ((worldMin + worldMax) * 0.5f, Vector3.Distance(worldMin, worldMax) * 0.5f);
    }

    private static float ScaleOf(Matrix4x4 world)
    {
        float determinant =
            world.M11 * (world.M22 * world.M33 - world.M23 * world.M32)
            - world.M12 * (world.M21 * world.M33 - world.M23 * world.M31)
            + world.M13 * (world.M21 * world.M32 - world.M22 * world.M31);
        float scale = MathF.Cbrt(MathF.Abs(determinant));
        return float.IsFinite(scale) && scale > 0f ? scale : 1f;
    }

    private static Vector3 NormalizeOrKeep(Vector3 value)
    {
        float length = value.Length();
        return length > 0f ? value / length : value;
    }
}
