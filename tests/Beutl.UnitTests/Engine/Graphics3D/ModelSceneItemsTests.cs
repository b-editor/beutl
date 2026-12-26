using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Components.Scene3DTab.ViewModels;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public sealed class ModelSceneItemsTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-scene-items-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Gltf_perspective_camera_on_a_nested_rotated_node_is_placed_and_scaled_by_the_model()
    {
        string path = WriteGltf(
            "perspective.gltf",
            [
                Node("Rig", children: [1], translation: [1, 2, 3], rotation: QuaternionY(90)),
                Node("CamNode", camera: 0, translation: [0, 0, 4]),
                Node("MeshNode", mesh: 0),
            ],
            [0, 2],
            cameras: [PerspectiveCamera(39.6, 16.0 / 9.0, 0.5, 50.0)],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.Cameras, Has.Count.EqualTo(1));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.CreateScale(2f));

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        var perspective = (PerspectiveCamera)camera;
        Assert.That(perspective.FieldOfView.Value, Is.EqualTo(39.6f).Within(0.01f));
        AssertVector(camera.Position.Value, new Vector3(10, -4, -6));
        AssertVector(Direction(camera), new Vector3(-1, 0, 0));
        AssertVector(camera.Up.Value, new Vector3(0, -1, 0));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(1f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(100f).Within(1e-3f));
        AssertVector(camera.Target.Value, new Vector3(1, -4, -6));
        Assert.That(camera.Name.Value, Is.EqualTo("CamNode"));
    }

    [TestCase(0f)]
    [TestCase(-1e-5f)]
    public void Camera_at_the_center_of_the_model_still_has_a_direction(float offset)
    {
        string path = WriteGltf(
            "center.gltf",
            [Node("CamNode", camera: 0, translation: [10, 0, 0]), Node("MeshNode", mesh: 0)],
            [0, 1],
            cameras: [PerspectiveCamera(60, 1, 0.1, 100)],
            positions: [9, -1, -1 + offset, 11, 1, -1 + offset, 9, 1, 1 + offset]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.CreateScale(100f));

        AssertVector(camera.Position.Value, new Vector3(1000, 0, 0));
        AssertVector(Direction(camera), new Vector3(0, 0, 1));
        Assert.That(Vector3.Distance(camera.Target.Value, camera.Position.Value), Is.GreaterThan(1f));
    }

    [Test]
    public void Gltf_camera_without_aspect_or_far_plane_uses_one_aspect_and_the_tool_far_plane()
    {
        string path = WriteGltf(
            "no-aspect.gltf",
            [Node("CamNode", camera: 0, translation: [1, 2, 3]), Node("MeshNode", mesh: 0)],
            [0, 1],
            cameras: [PerspectiveCamera(39.6, znear: 0.5)],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        Assert.That(((PerspectiveCamera)camera).FieldOfView.Value, Is.EqualTo(39.6f).Within(0.01f));
        AssertVector(camera.Position.Value, new Vector3(1, -2, -3));
        AssertVector(Direction(camera), new Vector3(0, 0, 1));
        AssertVector(camera.Up.Value, new Vector3(0, -1, 0));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(100f).Within(1e-3f));
        AssertVector(camera.Target.Value, new Vector3(1, -2, 0));
    }

    [Test]
    public void Camera_of_a_tiny_model_keeps_its_planes_apart()
    {
        string path = WriteGltf(
            "tiny.gltf",
            [Node("CamNode", camera: 0)],
            [0],
            cameras: [PerspectiveCamera(60, 1, 0.1, 0.5)]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.CreateScale(0.001f));

        Assert.That(camera.FarPlane.Value, Is.GreaterThan(camera.NearPlane.Value));
    }

    [Test]
    public void Gltf_orthographic_camera_doubles_xmag_and_scales_the_width()
    {
        string path = WriteGltf(
            "orthographic.gltf",
            [Node("OrthoNode", camera: 0), Node("MeshNode", mesh: 0)],
            [0, 1],
            cameras: [OrthographicCamera(4, 2, 0.1, 100)],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.CreateScale(2f));

        Assert.That(camera, Is.TypeOf<OrthographicCamera>());
        Assert.That(((OrthographicCamera)camera).Width.Value, Is.EqualTo(16f).Within(1e-4f));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(0.2f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(200f).Within(1e-3f));
    }

    [Test]
    public void Camera_and_light_below_mirrored_and_tiny_scale_nodes_keep_their_place_and_sizes()
    {
        string path = WriteGltf(
            "mirror-small.gltf",
            [
                Node("MirrorParent", children: [1], translation: [10, 20, 30], scale: [-1, 1, 1]),
                Node("MirrorNode", camera: 0, light: 0, translation: [1, 0, 0], rotation: QuaternionY(90)),
                Node("SmallParent", children: [3], scale: [0.01, 0.01, 0.01]),
                Node("SmallNode", camera: 1, light: 1, translation: [100, 0, 0]),
            ],
            [0, 2],
            cameras: [PerspectiveCamera(60, 1, 0.5, 50), PerspectiveCamera(60, 1, 0.5, 50)],
            lights: [SpotLight([1, 1, 1], 10, 0.2, 0.4, range: 12), SpotLight([1, 1, 1], 10, 0.2, 0.4, range: 12)]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.Cameras, Has.Count.EqualTo(2));
        Assert.That(source.Lights, Has.Count.EqualTo(2));

        Camera3D mirroredCamera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);
        AssertVector(mirroredCamera.Position.Value, new Vector3(9, -20, -30));
        AssertVector(Direction(mirroredCamera), new Vector3(1, 0, 0));
        AssertVector(mirroredCamera.Up.Value, new Vector3(0, -1, 0));
        Assert.That(mirroredCamera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(mirroredCamera.FarPlane.Value, Is.EqualTo(50f).Within(1e-3f));

        Camera3D smallCamera = ModelSceneItems.CreateCamera(source, 1, Matrix4x4.Identity);
        AssertVector(smallCamera.Position.Value, new Vector3(1, 0, 0));
        AssertVector(Direction(smallCamera), new Vector3(0, 0, 1));
        AssertVector(smallCamera.Up.Value, new Vector3(0, -1, 0));
        Assert.That(smallCamera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(smallCamera.FarPlane.Value, Is.EqualTo(50f).Within(1e-3f));

        IReadOnlyList<Light3D> placedLights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        Assert.That(placedLights, Has.Count.EqualTo(2));
        var mirroredSpot = placedLights
            .OfType<SpotLight3D>()
            .Single(light => Vector3.Distance(light.Position.Value, new Vector3(9, -20, -30)) < 1e-3f);
        AssertVector(mirroredSpot.Position.Value, new Vector3(9, -20, -30));
        AssertVector(mirroredSpot.Direction.Value, new Vector3(1, 0, 0));
        Assert.That(mirroredSpot.Range.Value, Is.EqualTo(12f).Within(1e-3f));

        var smallSpot = placedLights
            .OfType<SpotLight3D>()
            .Single(light => Vector3.Distance(light.Position.Value, new Vector3(1, 0, 0)) < 1e-3f);
        AssertVector(smallSpot.Position.Value, new Vector3(1, 0, 0));
        AssertVector(smallSpot.Direction.Value, new Vector3(0, 0, 1));
        Assert.That(smallSpot.Range.Value, Is.EqualTo(12f).Within(1e-3f));
    }

    [Test]
    public void Fbx_camera_below_a_mirrored_node_is_mirrored_with_the_node()
    {
        string path = WriteFbxMirroredCamera("mirrored-camera.fbx");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        AssertVector(camera.Position.Value, new Vector3(9, -20, -30));
        AssertVector(Direction(camera), new Vector3(-1, 0, 0));
        AssertVector(camera.Up.Value, new Vector3(0, -1, 0));
    }

    [Test]
    public void Fbx_camera_doubles_the_half_field_of_view_and_follows_its_node()
    {
        string path = WriteFbxCamera("camera.fbx", translation: "1,2,3", rotation: "0,90,0");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        Assert.That(((PerspectiveCamera)camera).FieldOfView.Value, Is.EqualTo(23.14f).Within(0.01f));
        AssertVector(camera.Position.Value, new Vector3(1, -2, -3));
        AssertVector(Direction(camera), new Vector3(0, 0, 1));
        AssertVector(camera.Up.Value, new Vector3(0, -1, 0));
        AssertVector(camera.Target.Value, new Vector3(1, -2, 0));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(50f).Within(1e-3f));
    }

    [Test]
    public void Z_up_collada_camera_is_placed_in_beutl_space_and_keeps_the_default_field_of_view()
    {
        string path = WriteZUpColladaCamera("zup.dae");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        Assert.That(((PerspectiveCamera)camera).FieldOfView.Value, Is.EqualTo(60f).Within(1e-4f));
        AssertVector(camera.Position.Value, new Vector3(11, -33, 22));
        AssertVector(Direction(camera), new Vector3(0, 1, 0));
        AssertVector(camera.Up.Value, new Vector3(0, 0, 1));
        AssertVector(camera.Target.Value, new Vector3(11, 0, 22));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(50f).Within(1e-3f));
    }

    [Test]
    public void Animated_model_inside_a_group_places_the_camera_at_both_times()
    {
        string path = WriteGltf(
            "animated.gltf",
            [Node("CamNode", camera: 0, translation: [0, 0, 10]), Node("MeshNode", mesh: 0, translation: [0, 0, -2])],
            [0, 1],
            cameras: [PerspectiveCamera(60, 1, 0.1, 100)],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var group = new Group3D
        {
            Position = { Value = new Vector3(10, 20, 30) },
            Scale = { Value = new Vector3(2, 2, 2) },
        };
        var model = new Model3D
        {
            Rotation = { Value = new Vector3(0, 0, 90) },
            Scale = { Value = new Vector3(100, 100, 100) },
        };
        model.Position.SetKeyFrameAnimation(
            TestAnimations.Linear(Vector3.Zero, new Vector3(1, 0, 0), MediaTime.FromSeconds(2))
        );
        using var groupRow = new Scene3DItemViewModel(group, Scene3DItemKind.Object, false);
        using var modelRow = new Scene3DItemViewModel(model, Scene3DItemKind.Object, false) { Parent = groupRow };

        AssertCameraAtTime(MediaTime.Zero, new Vector3(10, 20, -1970), new Vector3(10, 20, 430));
        AssertCameraAtTime(MediaTime.FromSeconds(2), new Vector3(12, 20, -1970), new Vector3(12, 20, 430));

        void AssertCameraAtTime(MediaTime time, Vector3 expectedPosition, Vector3 expectedTarget)
        {
            Matrix4x4 world = Scene3DTabViewModel.EvaluateModelWorldMatrix(modelRow, new CompositionContext(time));
            Camera3D camera = ModelSceneItems.CreateCamera(source, 0, world);
            Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
            Assert.That(((PerspectiveCamera)camera).FieldOfView.Value, Is.EqualTo(60f).Within(1e-4f));
            AssertVector(camera.Position.Value, expectedPosition, 1e-2f);
            AssertVector(Direction(camera), new Vector3(0, 0, 1), 1e-4f);
            AssertVector(camera.Up.Value, new Vector3(1, 0, 0), 1e-4f);
            AssertVector(camera.Target.Value, expectedTarget, 1e-2f);
            Assert.That(camera.NearPlane.Value, Is.EqualTo(20f).Within(1e-2f));
            Assert.That(camera.FarPlane.Value, Is.EqualTo(20000f).Within(0.1f));
        }
    }

    [Test]
    public void Picture_test_projects_model_vertices_like_the_gltf_camera_numbers()
    {
        Vector3[] gltfVertices = [new(0.5f, -0.7f, -1.0f), new(2.2f, 0.3f, -2.0f), new(-1.5f, 1.4f, -3.0f)];
        Vector3 gltfCameraPosition = new(1, 2, 5);
        Vector3 gltfLook = new(0, 0, -1);
        Vector3 gltfUp = new(0, 1, 0);
        const float verticalFov = 39.6f;
        const float aspect = 16f / 9f;
        const float near = 0.5f;
        const float far = 100f;
        string path = WriteGltf(
            "picture.gltf",
            [Node("CamNode", camera: 0, translation: [1, 2, 5]), Node("MeshNode", mesh: 0)],
            [0, 1],
            cameras: [PerspectiveCamera(verticalFov, aspect, near, far)],
            positions:
            [
                gltfVertices[0].X,
                gltfVertices[0].Y,
                gltfVertices[0].Z,
                gltfVertices[1].X,
                gltfVertices[1].Y,
                gltfVertices[1].Z,
                gltfVertices[2].X,
                gltfVertices[2].Y,
                gltfVertices[2].Z,
            ]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);
        using var resource = (Camera3D.Resource)camera.ToResource(CompositionContext.Default);
        Matrix4x4 actualViewProjection = camera.GetViewMatrix(resource) * camera.GetProjectionMatrix(resource, aspect);
        Matrix4x4 expectedView = Matrix4x4.CreateLookAt(gltfCameraPosition, gltfCameraPosition + gltfLook, gltfUp);
        Matrix4x4 expectedProjection = Matrix4x4.CreatePerspectiveFieldOfView(
            verticalFov * MathF.PI / 180f,
            aspect,
            near,
            far
        );
        Matrix4x4 expectedViewProjection = expectedView * expectedProjection;

        MeshData mesh = source.GetMeshData(0);
        Assert.That(mesh.Vertices, Has.Length.EqualTo(gltfVertices.Length));
        for (int i = 0; i < gltfVertices.Length; i++)
        {
            Vector3 beutlVertex = mesh.Vertices[i].Position;
            Vector3 expectedBeutlVertex = new(gltfVertices[i].X, -gltfVertices[i].Y, -gltfVertices[i].Z);
            AssertVector(beutlVertex, expectedBeutlVertex, 1e-5f);
            Vector2 actualScreen = Project(actualViewProjection, beutlVertex);
            Vector2 expectedScreen = Project(expectedViewProjection, gltfVertices[i]);
            Assert.That(
                Vector2.Distance(actualScreen, expectedScreen),
                Is.LessThan(1e-3f),
                $"vertex {i}: actual {actualScreen} != expected {expectedScreen}"
            );
        }

        static Vector2 Project(Matrix4x4 viewProjection, Vector3 point)
        {
            Vector4 clip = Vector4.Transform(new Vector4(point, 1f), viewProjection);
            return new Vector2((clip.X / clip.W) * 0.5f + 0.5f, 0.5f - (clip.Y / clip.W) * 0.5f);
        }
    }

    [Test]
    public void Directional_and_point_lights_keep_their_ratio_and_gltf_attenuation_falls_as_distance_squared()
    {
        string path = WriteGltf(
            "light-ratio.gltf",
            [Node("DirNode", light: 0), Node("PointNode", light: 1, translation: [2, 0, 0])],
            [0, 1],
            lights: [Light("directional", [1, 1, 1], 683), Light("point", [1, 1, 1], 54.35)]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.Lights, Has.Count.EqualTo(2));

        IReadOnlyList<Light3D> lights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        var directional = lights.OfType<DirectionalLight3D>().Single();
        var point = lights.OfType<PointLight3D>().Single();
        Assert.That(lights[0], Is.SameAs(directional));
        Assert.That(directional.Intensity.Value, Is.EqualTo(1f).Within(1e-5f));
        Assert.That(point.Intensity.Value, Is.EqualTo(0.01989385f).Within(1e-6f));
        Assert.That(point.Intensity.Value / directional.Intensity.Value, Is.EqualTo(0.01989385f).Within(1e-6f));

        float D = 2f;
        float atD =
            1f
            / (
                point.ConstantAttenuation.Value
                + point.LinearAttenuation.Value * D
                + point.QuadraticAttenuation.Value * D * D
            );
        float atTwoD =
            1f
            / (
                point.ConstantAttenuation.Value
                + point.LinearAttenuation.Value * (2f * D)
                + point.QuadraticAttenuation.Value * (2f * D) * (2f * D)
            );
        Assert.That(atD, Is.EqualTo(1f).Within(1e-5f));
        Assert.That(atTwoD, Is.EqualTo(0.25f).Within(1e-5f));
    }

    [Test]
    public void Light_color_is_normalized_and_converted_from_linear_to_srgb()
    {
        string path = WriteGltf(
            "light-color.gltf",
            [Node("PointNode", light: 0)],
            [0],
            lights: [Light("point", [1, 0.5, 0.25], 1)]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        IReadOnlyList<Light3D> lights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        Light3D light = lights.Single();
        Assert.Multiple(() =>
        {
            Assert.That(light.Color.Value.A, Is.EqualTo(255));
            Assert.That(light.Color.Value.R, Is.EqualTo(255));
            Assert.That(light.Color.Value.G, Is.EqualTo(188));
            Assert.That(light.Color.Value.B, Is.EqualTo(137));
            Assert.That(light.Intensity.Value, Is.EqualTo(1f).Within(1e-5f));
        });
    }

    [Test]
    public void Spot_angles_are_half_angles_in_degrees_with_the_outer_angle_clamped()
    {
        string gltfPath = WriteGltf(
            "spot-gltf.gltf",
            [Node("SpotNode", light: 0)],
            [0],
            lights: [SpotLight([1, 1, 1], 1, 0.2, 0.4)]
        );
        var gltfSource = new ModelSource();
        gltfSource.ReadFrom(new Uri(gltfPath));
        ModelLight gltfLight = gltfSource.Lights.Single();
        Assert.Multiple(() =>
        {
            Assert.That(gltfLight.InnerConeAngle, Is.EqualTo(11.459156f).Within(1e-3f));
            Assert.That(gltfLight.OuterConeAngle, Is.EqualTo(22.918312f).Within(1e-3f));
        });
        var gltfSpot = (SpotLight3D)ModelSceneItems.CreateLights(gltfSource, Matrix4x4.Identity).Single();
        Assert.Multiple(() =>
        {
            Assert.That(gltfSpot.InnerConeAngle.Value, Is.EqualTo(11.459156f).Within(1e-3f));
            Assert.That(gltfSpot.OuterConeAngle.Value, Is.EqualTo(22.918312f).Within(1e-3f));
        });

        string fbxPath = WriteFbxSpot("spot.fbx", 20, 60, translation: "1,2,3");
        var fbxSource = new ModelSource();
        fbxSource.ReadFrom(new Uri(fbxPath));
        var fbxSpot = (SpotLight3D)ModelSceneItems.CreateLights(fbxSource, Matrix4x4.Identity).Single();
        Assert.Multiple(() =>
        {
            Assert.That(fbxSpot.InnerConeAngle.Value, Is.EqualTo(10f).Within(1e-3f));
            Assert.That(fbxSpot.OuterConeAngle.Value, Is.EqualTo(30f).Within(1e-3f));
            AssertVector(fbxSpot.Position.Value, new Vector3(1, -2, -3));
            AssertVector(fbxSpot.Direction.Value, new Vector3(0, 1, 0));
        });

        string clampedPath = WriteFbxSpot("spot-clamped.fbx", 20, 200, translation: "0,0,0");
        var clampedSource = new ModelSource();
        clampedSource.ReadFrom(new Uri(clampedPath));
        var clampedSpot = (SpotLight3D)ModelSceneItems.CreateLights(clampedSource, Matrix4x4.Identity).Single();
        Assert.Multiple(() =>
        {
            Assert.That(clampedSpot.InnerConeAngle.Value, Is.EqualTo(10f).Within(1e-3f));
            Assert.That(clampedSpot.OuterConeAngle.Value, Is.EqualTo(90f).Within(1e-3f));
        });
    }

    [Test]
    public void Light_range_is_scaled_and_point_lights_without_a_range_use_the_scene_fallback()
    {
        string rangedPath = WriteGltf(
            "ranged.gltf",
            [Node("PointNode", light: 0, translation: [0, 2, 0])],
            [0],
            lights: [Light("point", [1, 1, 1], 1, range: 12.5)]
        );
        var rangedSource = new ModelSource();
        rangedSource.ReadFrom(new Uri(rangedPath));
        Assert.That(rangedSource.Lights.Single().Range, Is.EqualTo(12.5f).Within(1e-4f));
        var rangedLight = (PointLight3D)ModelSceneItems.CreateLights(rangedSource, Matrix4x4.CreateScale(2f)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(rangedLight.Range.Value, Is.EqualTo(25f).Within(1e-3f));
            Assert.That(rangedLight.QuadraticAttenuation.Value, Is.EqualTo(0.0625f).Within(1e-4f));
            AssertVector(rangedLight.Position.Value, new Vector3(0, -4, 0));
        });

        string noRangePath = WriteGltf(
            "no-range.gltf",
            [Node("PointNode", light: 0, translation: [0, 2, 0])],
            [0],
            lights: [Light("point", [1, 1, 1], 1)]
        );
        var noRangeSource = new ModelSource();
        noRangeSource.ReadFrom(new Uri(noRangePath));
        Assert.That(noRangeSource.Lights.Single().Range, Is.Null);
        var noRangeLight = (PointLight3D)ModelSceneItems.CreateLights(noRangeSource, Matrix4x4.Identity).Single();
        Assert.That(noRangeLight.Range.Value, Is.EqualTo(5000f).Within(1e-3f));

        string bigPath = WriteGltf(
            "big-no-range.gltf",
            [Node("PointNode", light: 0), Node("MeshNode", mesh: 0)],
            [0, 1],
            lights: [Light("point", [1, 1, 1], 1)],
            positions: [-1, -1, -1, 1, 1, -1, 1, -1, 1]
        );
        var bigSource = new ModelSource();
        bigSource.ReadFrom(new Uri(bigPath));
        var bigLight = (PointLight3D)ModelSceneItems.CreateLights(bigSource, Matrix4x4.CreateScale(3000f)).Single();
        Assert.That(bigLight.Range.Value, Is.EqualTo(10392.305f).Within(0.1f));
    }

    [Test]
    public void All_zero_lights_have_zero_intensity_and_do_not_become_nan()
    {
        string path = WriteGltf(
            "zero-lights.gltf",
            [Node("First", light: 0), Node("Second", light: 1)],
            [0, 1],
            lights: [Light("point", [0, 0, 0], 1), Light("directional", [0, 0, 0], 1)]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        IReadOnlyList<Light3D> lights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        Assert.That(lights, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            foreach (Light3D light in lights)
            {
                Assert.That(light.Intensity.Value, Is.EqualTo(0f));
                Assert.That(float.IsFinite(light.Intensity.Value), Is.True);
                Assert.That(light.Color.Value.R, Is.EqualTo(0));
                Assert.That(light.Color.Value.G, Is.EqualTo(0));
                Assert.That(light.Color.Value.B, Is.EqualTo(0));
            }
        });
    }

    [Test]
    public void A_light_inside_the_model_uses_the_model_radius_for_its_attenuation()
    {
        string path = WriteGltf(
            "inside.gltf",
            [Node("PointNode", light: 0, translation: [0, 1, 0]), Node("MeshNode", mesh: 0)],
            [0, 1],
            lights: [Light("point", [1, 1, 1], 1)],
            positions: [-1, 0, -1, 1, 0, -1, -1, 2, 1]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var light = (PointLight3D)ModelSceneItems.CreateLights(source, Matrix4x4.Identity).Single();
        float d = MathF.Sqrt(3f);
        Assert.Multiple(() =>
        {
            AssertVector(light.Position.Value, new Vector3(0, -1, 0));
            Assert.That(light.QuadraticAttenuation.Value, Is.EqualTo(1f / (d * d)).Within(1e-5f));
            Assert.That(light.ConstantAttenuation.Value, Is.EqualTo(0f).Within(1e-6f));
            Assert.That(light.Intensity.Value, Is.EqualTo(1f));
            Assert.That(light.Range.Value, Is.EqualTo(5000f).Within(1e-3f));
        });
    }

    [Test]
    public void A_large_floor_does_not_make_a_lamp_too_bright_for_the_other_meshes()
    {
        string path = WriteGltf(
            "floor.gltf",
            [
                Node("Lamp", light: 0, translation: [0, 2, 0]),
                Node("Floor", mesh: 0, scale: [1000, 1000, 1000]),
                Node("Part", mesh: 0),
                Node("Other part", mesh: 0),
            ],
            [0, 1, 2, 3],
            lights: [Light("point", [1, 1, 1], 1)],
            positions: [-1, 0, 0, 1, 0, 0, -1, 0, 0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        var light = (PointLight3D)ModelSceneItems.CreateLights(source, Matrix4x4.CreateScale(100f)).Single();

        // Intensity 1 at the parts, 2 units below.
        Assert.That(light.Intensity.Value, Is.EqualTo(1f));
        Assert.That(light.QuadraticAttenuation.Value * 200f * 200f, Is.EqualTo(1f).Within(1e-4f));
    }

    [Test]
    public void One_gltf_light_used_by_three_nodes_becomes_three_lights_and_unnamed_nodes_have_no_name()
    {
        string path = WriteGltf(
            "shared-light.gltf",
            [
                Node("Lamp", light: 0, translation: [1, 0, 0]),
                Node(light: 0, translation: [2, 0, 0]),
                Node("nodes[99]", light: 0, translation: [3, 0, 0]),
            ],
            [0, 1, 2],
            lights: [Light("point", [1, 1, 1], 1)]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.Lights, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(source.Lights[0].Name, Is.EqualTo("Lamp"));
            Assert.That(source.Lights[1].Name, Is.Null);
            Assert.That(source.Lights[2].Name, Is.Null);
            AssertVector(source.Lights[0].Position, new Vector3(1, 0, 0));
            AssertVector(source.Lights[1].Position, new Vector3(2, 0, 0));
            AssertVector(source.Lights[2].Position, new Vector3(3, 0, 0));
        });
        IReadOnlyList<Light3D> lights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        Assert.That(lights, Has.Count.EqualTo(3));
        Assert.That(
            lights.Cast<PointLight3D>().Select(light => light.Position.Value),
            Is.EqualTo(new Vector3[] { new(1, 0, 0), new(2, 0, 0), new(3, 0, 0) })
        );
    }

    [Test]
    public void Gltf_lights_used_in_another_order_than_in_the_file_stay_with_their_nodes()
    {
        string path = WriteGltf(
            "light-order.gltf",
            [
                Node("Uses 3", light: 3, children: [1]),
                Node("Uses 1", light: 1),
                Node("Uses 2", light: 2),
                Node("Uses 3 too", light: 3),
            ],
            [2, 0, 3],
            lights:
            [
                Light("directional", [1, 1, 1], 100),
                Light("point", [1, 1, 1], 101),
                SpotLight([1, 1, 1], 102, 0.2, 0.4),
                Light("directional", [1, 1, 1], 103),
            ]
        );
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));

        Assert.That(
            source.Lights.Select(light => (light.Name, light.Type, light.Color.X)),
            Is.EqualTo(
                new[]
                {
                    ("Uses 2", LightType.Spot, 102f),
                    ("Uses 3", LightType.Directional, 103f),
                    ("Uses 1", LightType.Point, 101f),
                    ("Uses 3 too", LightType.Directional, 103f),
                }
            )
        );
    }

    [Test]
    public void More_than_eight_lights_are_ordered_brightest_first_stably()
    {
        var lights = new List<JsonObject>();
        var nodes = new List<JsonObject>();
        double[] intensities = [1, 2, 3, 4, 5, 6, 7, 8, 10, 10];
        for (int i = 0; i < intensities.Length; i++)
        {
            string name =
                i == 8 ? "BrightA"
                : i == 9 ? "BrightB"
                : $"L{i}";
            lights.Add(Light("point", [1, 1, 1], intensities[i]));
            nodes.Add(Node(name, light: i));
        }

        string path = WriteGltf(
            "many-lights.gltf",
            [.. nodes],
            [.. Enumerable.Range(0, nodes.Count)],
            lights: [.. lights]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        IReadOnlyList<Light3D> placed = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        Assert.That(placed, Has.Count.EqualTo(10));
        string[] names = [.. placed.Select(light => light.Name.Value)];
        Assert.That(names, Is.EqualTo(new[] { "BrightA", "BrightB", "L7", "L6", "L5", "L4", "L3", "L2", "L1", "L0" }));
        Assert.That(
            placed.Select(light => light.Intensity.Value),
            Is.EqualTo(new[] { 1f, 1f, 0.8f, 0.7f, 0.6f, 0.5f, 0.4f, 0.3f, 0.2f, 0.1f })
        );
    }

    [Test]
    public void RelinkFrom_and_CaptureState_carry_cameras_and_lights()
    {
        string firstPath = WriteGltf(
            "first.gltf",
            [Node("FirstCam", camera: 0), Node("FirstLight", light: 0)],
            [0, 1],
            cameras: [PerspectiveCamera(60, 1, 0.1, 100)],
            lights: [Light("point", [1, 1, 1], 1)]
        );
        string secondPath = WriteGltf(
            "second.gltf",
            [Node("SecondCamA", camera: 0, light: 0), Node("SecondCamB", camera: 1), Node("SecondLightB", light: 1)],
            [0, 1, 2],
            cameras: [PerspectiveCamera(45, 1, 0.2, 200), OrthographicCamera(3, 2, 0.1, 50)],
            lights: [SpotLight([1, 0.5f, 0.25f], 2, 0.1f, 0.3f, range: 8), Light("point", [0.5f, 0.5f, 0.5f], 3)]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(firstPath));
        Assert.That(source.Cameras, Has.Count.EqualTo(1));
        Assert.That(source.Lights, Has.Count.EqualTo(1));

        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(secondPath));
        source.RelinkFrom(loaded);
        Assert.That(source.Cameras, Has.Count.EqualTo(2));
        Assert.That(source.Lights, Has.Count.EqualTo(2));
        Assert.That(source.Cameras[0].Name, Is.EqualTo("SecondCamA"));
        Assert.That(source.Cameras[1].OrthographicWidth, Is.EqualTo(6f).Within(1e-4f));
        Assert.That(source.Lights[0].Name, Is.EqualTo("SecondCamA"));
        Assert.That(source.Lights[1].Name, Is.EqualTo("SecondLightB"));

        ModelSource snapshot = source.CaptureState();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Cameras, Has.Count.EqualTo(2));
            Assert.That(snapshot.Lights, Has.Count.EqualTo(2));
            Assert.That(snapshot.Cameras[0], Is.EqualTo(source.Cameras[0]));
            Assert.That(snapshot.Cameras[1], Is.EqualTo(source.Cameras[1]));
            Assert.That(snapshot.Lights[0], Is.EqualTo(source.Lights[0]));
            Assert.That(snapshot.Lights[1], Is.EqualTo(source.Lights[1]));
        });
    }

    [Test]
    public void Reading_a_file_without_cameras_or_lights_clears_the_previous_lists()
    {
        string withPath = WriteGltf(
            "with.gltf",
            [Node("Cam", camera: 0), Node("Light", light: 0)],
            [0, 1],
            cameras: [PerspectiveCamera(60)],
            lights: [Light("directional", [1, 1, 1], 1)]
        );
        string withoutPath = WriteGltf(
            "without.gltf",
            [Node("MeshNode", mesh: 0)],
            [0],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(withPath));
        Assert.That(source.Cameras, Has.Count.EqualTo(1));
        Assert.That(source.Lights, Has.Count.EqualTo(1));
        source.ReadFrom(new Uri(withoutPath));
        Assert.That(source.Cameras, Is.Empty);
        Assert.That(source.Lights, Is.Empty);
    }

    private static Vector3 Direction(Camera3D camera) => Vector3.Normalize(camera.Target.Value - camera.Position.Value);

    private static void AssertVector(
        Vector3 actual,
        Vector3 expected,
        float tolerance = 1e-3f,
        string? message = null
    ) => Assert.That(Vector3.Distance(actual, expected), Is.LessThan(tolerance), message ?? $"{actual} != {expected}");

    private static JsonObject Node(
        string? name = null,
        int? mesh = null,
        int[]? children = null,
        double[]? translation = null,
        double[]? rotation = null,
        double[]? scale = null,
        int? camera = null,
        int? light = null
    )
    {
        var node = new JsonObject();
        if (name != null)
            node["name"] = name;
        if (mesh != null)
            node["mesh"] = mesh.Value;
        if (children != null)
            node["children"] = new JsonArray([.. children.Select(i => (JsonNode)i)]);
        if (translation != null)
            node["translation"] = new JsonArray([.. translation.Select(v => (JsonNode)v)]);
        if (rotation != null)
            node["rotation"] = new JsonArray([.. rotation.Select(v => (JsonNode)v)]);
        if (scale != null)
            node["scale"] = new JsonArray([.. scale.Select(v => (JsonNode)v)]);
        if (camera != null)
            node["camera"] = camera.Value;
        if (light != null)
        {
            node["extensions"] = new JsonObject
            {
                ["KHR_lights_punctual"] = new JsonObject { ["light"] = light.Value },
            };
        }

        return node;
    }

    private static double[] QuaternionY(double degrees)
    {
        double half = degrees * Math.PI / 360;
        return [0, Math.Sin(half), 0, Math.Cos(half)];
    }

    private static JsonObject PerspectiveCamera(
        double yfovDegrees,
        double? aspectRatio = null,
        double znear = 0.1,
        double? zfar = null
    )
    {
        var perspective = new JsonObject { ["yfov"] = yfovDegrees * Math.PI / 180, ["znear"] = znear };
        if (aspectRatio != null)
            perspective["aspectRatio"] = aspectRatio.Value;
        if (zfar != null)
            perspective["zfar"] = zfar.Value;
        return new JsonObject { ["type"] = "perspective", ["perspective"] = perspective };
    }

    private static JsonObject OrthographicCamera(double xmag, double ymag, double znear, double zfar) =>
        new()
        {
            ["type"] = "orthographic",
            ["orthographic"] = new JsonObject
            {
                ["xmag"] = xmag,
                ["ymag"] = ymag,
                ["znear"] = znear,
                ["zfar"] = zfar,
            },
        };

    private static JsonObject Light(
        string type,
        double[] color,
        double intensity,
        double? range = null,
        double? innerRad = null,
        double? outerRad = null
    )
    {
        var light = new JsonObject
        {
            ["type"] = type,
            ["color"] = new JsonArray([.. color.Select(c => (JsonNode)c)]),
            ["intensity"] = intensity,
        };
        if (range != null)
            light["range"] = range.Value;
        if (innerRad != null || outerRad != null)
        {
            var spot = new JsonObject();
            if (innerRad != null)
                spot["innerConeAngle"] = innerRad.Value;
            if (outerRad != null)
                spot["outerConeAngle"] = outerRad.Value;
            light["spot"] = spot;
        }

        return light;
    }

    private static JsonObject SpotLight(
        double[] color,
        double intensity,
        double innerRad,
        double outerRad,
        double? range = null
    ) => Light("spot", color, intensity, range, innerRad, outerRad);

    private string WriteGltf(
        string fileName,
        JsonObject[] nodes,
        int[] roots,
        JsonObject[]? cameras = null,
        JsonObject[]? lights = null,
        float[]? positions = null
    )
    {
        if (positions == null)
        {
            var withMesh = new List<JsonObject>(nodes) { Node("DummyMeshNode", mesh: 0) };
            nodes = [.. withMesh];
            roots = [.. roots, nodes.Length - 1];
            positions = [0, 0, 0, 0, 0, 0, 0, 0, 0];
        }

        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(
                new JsonObject { ["nodes"] = new JsonArray([.. roots.Select(i => (JsonNode)i)]) }
            ),
            ["nodes"] = new JsonArray([.. nodes.Select(n => (JsonNode)n)]),
        };
        if (cameras != null)
            root["cameras"] = new JsonArray([.. cameras.Select(c => (JsonNode)c)]);
        if (lights != null)
        {
            root["extensionsUsed"] = new JsonArray("KHR_lights_punctual");
            root["extensions"] = new JsonObject
            {
                ["KHR_lights_punctual"] = new JsonObject
                {
                    ["lights"] = new JsonArray([.. lights.Select(l => (JsonNode)l)]),
                },
            };
        }

        if (positions != null)
        {
            byte[] buffer = positions.SelectMany(BitConverter.GetBytes).ToArray();
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            for (int i = 0; i < positions.Length; i += 3)
            {
                var p = new Vector3(positions[i], positions[i + 1], positions[i + 2]);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }

            root["meshes"] = new JsonArray(
                new JsonObject
                {
                    ["primitives"] = new JsonArray(
                        new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["POSITION"] = 0 },
                            ["mode"] = 4,
                        }
                    ),
                }
            );
            root["buffers"] = new JsonArray(
                new JsonObject
                {
                    ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(buffer),
                    ["byteLength"] = buffer.Length,
                }
            );
            root["bufferViews"] = new JsonArray(
                new JsonObject
                {
                    ["buffer"] = 0,
                    ["byteOffset"] = 0,
                    ["byteLength"] = buffer.Length,
                    ["target"] = 34962,
                }
            );
            root["accessors"] = new JsonArray(
                new JsonObject
                {
                    ["bufferView"] = 0,
                    ["componentType"] = 5126,
                    ["count"] = positions.Length / 3,
                    ["type"] = "VEC3",
                    ["min"] = new JsonArray(min.X, min.Y, min.Z),
                    ["max"] = new JsonArray(max.X, max.Y, max.Z),
                }
            );
        }

        string path = Path.Combine(_root, fileName);
        File.WriteAllText(path, root.ToJsonString());
        return path;
    }

    private string WriteFbxCamera(string fileName, string translation, string rotation) =>
        WriteFbx(
            fileName,
            $$"""
            	Model: 2000, "Model::CamNode", "Camera" {
            		Version: 232
            		Properties70:  {
            			P: "Lcl Translation", "Lcl Translation", "", "A",{{translation}}
            			P: "Lcl Rotation", "Lcl Rotation", "", "A",{{rotation}}
            		}
            	}
            """ + FbxCameraAttribute,
            "C: \"OO\",2000,0",
            "C: \"OO\",3000,2000"
        );

    private string WriteFbxMirroredCamera(string fileName) =>
        WriteFbx(
            fileName,
            """
            	Model: 2002, "Model::MirrorParent", "Null" {
            		Version: 232
            		Properties70:  {
            			P: "Lcl Translation", "Lcl Translation", "", "A",10,20,30
            			P: "Lcl Scaling", "Lcl Scaling", "", "A",-1,1,1
            		}
            	}
            	Model: 2000, "Model::CamNode", "Camera" {
            		Version: 232
            		Properties70:  {
            			P: "Lcl Translation", "Lcl Translation", "", "A",1,0,0
            		}
            	}
            """ + FbxCameraAttribute,
            "C: \"OO\",2002,0",
            "C: \"OO\",2000,2002",
            "C: \"OO\",3000,2000"
        );

    private string WriteFbxSpot(string fileName, double innerAngle, double outerAngle, string translation) =>
        WriteFbx(
            fileName,
            $$"""
            	Model: 2000, "Model::LightNode", "Light" {
            		Version: 232
            		Properties70:  {
            			P: "Lcl Translation", "Lcl Translation", "", "A",{{translation}}
            		}
            	}
            	NodeAttribute: 3000, "NodeAttribute::MyLight", "Light" {
            		TypeFlags: "Light"
            		Properties70:  {
            			P: "LightType", "enum", "", "", 2
            			P: "Color", "ColorRGB", "Color", "", 1, 1, 1
            			P: "Intensity", "double", "Number", "", 100
            			P: "InnerAngle", "double", "Number", "", {{innerAngle}}
            			P: "OuterAngle", "double", "Number", "", {{outerAngle}}
            		}
            	}
            """,
            "C: \"OO\",2000,0",
            "C: \"OO\",3000,2000"
        );

    private const string FbxCameraAttribute = """

        	NodeAttribute: 3000, "NodeAttribute::MyCam", "Camera" {
        		TypeFlags: "Camera"
        		Properties70:  {
        			P: "FieldOfView", "Number", "Number", "",40
        			P: "AspectWidth", "double", "Number", "",16
        			P: "AspectHeight", "double", "Number", "",9
        			P: "NearPlane", "double", "Number", "",0.5
        			P: "FarPlane", "double", "Number", "",50
        		}
        	}
        """;

    private string WriteFbx(string fileName, string objects, params string[] connections)
    {
        string path = Path.Combine(_root, fileName);
        File.WriteAllText(
            path,
            $$"""
            ; FBX 7.4.0 project file
            FBXHeaderExtension:  {
            	FBXHeaderVersion: 1003
            	FBXVersion: 7400
            }
            GlobalSettings:  {
            	Version: 1000
            	Properties70:  {
            		P: "UpAxis", "int", "Integer", "",1
            		P: "UpAxisSign", "int", "Integer", "",1
            	}
            }
            Objects:  {
            	Geometry: 1000, "Geometry::DummyMesh", "Mesh" {
            		Vertices: *9 {
            			a: 0,0,0,1,0,0,0,1,0
            		}
            		PolygonVertexIndex: *3 {
            			a: 0,1,-3
            		}
            		GeometryVersion: 124
            	}
            	Model: 2001, "Model::Dummy", "Mesh" {
            		Version: 232
            	}
            {{objects}}
            }
            Connections:  {
            	C: "OO",2001,0
            	C: "OO",1000,2001
            	{{string.Join("\n\t", connections)}}
            }
            """
        );
        return path;
    }

    private string WriteZUpColladaCamera(string fileName)
    {
        string path = Path.Combine(_root, fileName);
        File.WriteAllText(
            path,
            """
            <?xml version="1.0" encoding="utf-8"?>
            <COLLADA xmlns="http://www.collada.org/2005/11/COLLADASchema" version="1.4.1">
              <asset><up_axis>Z_UP</up_axis></asset>
              <library_cameras>
                <camera id="cam1" name="CamNode">
                  <optics>
                    <technique_common>
                      <perspective>
                        <yfov>40</yfov>
                        <znear>0.5</znear>
                        <zfar>50</zfar>
                      </perspective>
                    </technique_common>
                  </optics>
                </camera>
              </library_cameras>
              <library_geometries>
                <geometry id="tri-mesh" name="Tri">
                  <mesh>
                    <source id="tri-positions">
                      <float_array id="tri-positions-array" count="9">0 0 0 1 0 0 0 1 0</float_array>
                      <technique_common>
                        <accessor source="#tri-positions-array" count="3" stride="3">
                          <param name="X" type="float"/><param name="Y" type="float"/><param name="Z" type="float"/>
                        </accessor>
                      </technique_common>
                    </source>
                    <vertices id="tri-vertices">
                      <input semantic="POSITION" source="#tri-positions"/>
                    </vertices>
                    <triangles count="1">
                      <input semantic="VERTEX" source="#tri-vertices" offset="0"/>
                      <p>0 1 2</p>
                    </triangles>
                  </mesh>
                </geometry>
              </library_geometries>
              <library_visual_scenes>
                <visual_scene id="Scene" name="Scene">
                  <node id="Dummy" name="Dummy">
                    <instance_geometry url="#tri-mesh"/>
                  </node>
                  <node id="Parent" name="Parent">
                    <translate>10 20 30</translate>
                    <node id="Child" name="Child">
                      <translate>1 2 3</translate>
                      <instance_camera url="#cam1"/>
                    </node>
                  </node>
                </visual_scene>
              </library_visual_scenes>
              <scene><instance_visual_scene url="#Scene"/></scene>
            </COLLADA>
            """
        );
        return path;
    }
}
