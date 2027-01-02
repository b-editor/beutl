using System.Numerics;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class Scene3DToolsTests
{
    private LibraryService _library = null!;

    [SetUp]
    public void SetUp() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void TearDown() => _library.Dispose();

    [Test]
    public void ReadScene3D_reports_the_roll_of_the_camera()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-roll");
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        element.AddObject(new Scene3D { Camera = { Value = new PerspectiveCamera { Roll = { Value = 15f } } } });
        using var session = new AgentToolkitTestSession(scene);
        var tools = new Scene3DTools(TestSessions.CreateManager(session));

        ToolResult<ReadScene3DResponse> result = tools.ReadScene3D();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Scenes.Single().Camera?.Roll, Is.EqualTo(15d));
    }

    [Test]
    public void ReadScene3D_inspects_portal_flow_objects_lights_camera_and_skybox()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-portal");
        scene.Duration.Value = MediaTime.FromSeconds(8);

        var scene3D = new Scene3D
        {
            Name = { Value = "Main 3D" },
            Skybox = { Value = new ProceduralSkybox() },
            Camera =
            {
                Value = new PerspectiveCamera
                {
                    Position = { Value = new Vector3(0, 0, -935.3074f) },
                    Target = { Value = Vector3.Zero },
                    Up = { Value = -Vector3.UnitY },
                    FieldOfView = { Value = 60f }
                }
            }
        };
        var sceneElement = new Element
        {
            Name = { Value = "Scene3D layer" },
            Length = { Value = MediaTime.FromSeconds(8) },
            ZIndex = { Value = 10 }
        };
        sceneElement.AddObject(scene3D);
        ((PortalObject)sceneElement.Objects[0]).Count.Value = 2;

        var cube = new Cube3D
        {
            Name = { Value = "Hero cube" },
            Width = { Value = 200f },
            Height = { Value = 200f },
            Depth = { Value = 200f },
            Position = { Value = new Vector3(0, -200, 100) },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = Color.Parse("#ff4a90e2") },
                    Metallic = { Value = 0.4f },
                    Roughness = { Value = 0.25f }
                }
            }
        };
        var cubeElement = new Element
        {
            Name = { Value = "Cube layer" },
            Length = { Value = MediaTime.FromSeconds(8) },
            ZIndex = { Value = 11 }
        };
        cubeElement.AddObject(cube);

        var light = new DirectionalLight3D
        {
            Name = { Value = "Sun" },
            Direction = { Value = new Vector3(0.5f, 1, 1) },
            Intensity = { Value = 1.8f },
            CastsShadow = { Value = true }
        };
        var lightElement = new Element
        {
            Name = { Value = "Light layer" },
            Length = { Value = MediaTime.FromSeconds(8) },
            ZIndex = { Value = 12 }
        };
        lightElement.AddObject(light);

        scene.Children.Add(sceneElement);
        scene.Children.Add(cubeElement);
        scene.Children.Add(lightElement);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        ToolResult<ReadScene3DResponse> result = tools.ReadScene3D();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Scene3DStructureSummary summary = result.Value!.Scenes.Single();
        Object3DNodeSummary cubeNode = summary.Objects.Single();
        Light3DSummary lightNode = summary.Lights.Single();

        Assert.Multiple(() =>
        {
            Assert.That(summary.Scene3DId, Is.EqualTo(scene3D.Id.Value.ToString()));
            Assert.That(summary.IsActiveAtTime, Is.True);
            Assert.That(summary.PortalCount, Is.EqualTo(2));
            Assert.That(summary.InputLayerSpan, Is.EqualTo("11..12"));
            Assert.That(summary.FlowObjectCount, Is.EqualTo(1));
            Assert.That(summary.NestedObjectCount, Is.EqualTo(0));
            Assert.That(summary.FlowLightCount, Is.EqualTo(1));
            Assert.That(summary.Camera?.Type, Is.EqualTo(nameof(PerspectiveCamera)));
            Assert.That(summary.Camera?.FieldOfView, Is.EqualTo(60d).Within(0.01));
            Assert.That(summary.Camera?.DistanceToTarget, Is.EqualTo(935.3074d).Within(0.01));
            Assert.That(summary.Skybox?.Type, Is.EqualTo(nameof(ProceduralSkybox)));
            Assert.That(summary.Skybox?.HasContent, Is.True);
            Assert.That(lightNode.SourceKind, Is.EqualTo("flow-portal"));
            Assert.That(lightNode.SourceElementZIndex, Is.EqualTo(12));
            Assert.That(lightNode.CastsShadow, Is.True);
            Assert.That(cubeNode.Id, Is.EqualTo(cube.Id.Value.ToString()));
            Assert.That(cubeNode.SourceKind, Is.EqualTo("flow-portal"));
            Assert.That(cubeNode.Material?.Type, Is.EqualTo(nameof(PBRMaterial)));
            Assert.That(cubeNode.Material?.Metallic, Is.EqualTo(0.4d).Within(0.001));
            Assert.That(cubeNode.Bounds?.FrustumVisibility, Is.EqualTo("visible"));
            // Front face of 200px cube at (0, -200, 100) sits on z=0: x 860..1060, y 240..440 (bottom face extends slightly below 440).
            Assert.That(cubeNode.Bounds?.ProjectedViewportBounds?.Left, Is.EqualTo(860d).Within(2d));
            Assert.That(cubeNode.Bounds?.ProjectedViewportBounds?.Right, Is.EqualTo(1060d).Within(2d));
            Assert.That(cubeNode.Bounds?.ProjectedViewportBounds?.Top, Is.EqualTo(240d).Within(2d));
            Assert.That(cubeNode.Bounds?.ProjectedViewportBounds?.Bottom, Is.GreaterThanOrEqualTo(439d));
            Assert.That(result.Value.OrphanedItems, Is.Null);
        });
    }

    [Test]
    public void ReadScene3D_evaluates_group_hierarchy_quaternion_orientation_and_camera_animation()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-hierarchy");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var camera = new PerspectiveCamera();
        var posAnim = new KeyFrameAnimation<Vector3> { UseGlobalClock = { Value = false } };
        posAnim.KeyFrames.Add(new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = new Vector3(0, 0, -1000) }, Easing = { Value = new LinearEasing() } });
        posAnim.KeyFrames.Add(new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = new Vector3(0, 0, -500) }, Easing = { Value = new LinearEasing() } });
        camera.Position.SetKeyFrameAnimation(posAnim);

        var childCube = new Cube3D
        {
            Name = { Value = "Child cube" },
            Position = { Value = new Vector3(100, 0, 0) }
        };
        var group = new Group3D
        {
            Name = { Value = "Rig group" },
            Position = { Value = new Vector3(0, 50, 0) },
            Rotation = { Value = new Vector3(0, 90, 0) },
            Children = { childCube }
        };

        var scene3D = new Scene3D
        {
            Camera = { Value = camera },
            Objects = { group },
            Lights = { new PointLight3D { Position = { Value = new Vector3(0, -300, -300) } } }
        };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        element.AddObject(scene3D);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        ReadScene3DResponse atZero = tools.ReadScene3D(scene3D.Id.Value.ToString(), timeSeconds: 0).Value!;
        ReadScene3DResponse atTwo = tools.ReadScene3D(scene3D.Id.Value.ToString(), timeSeconds: 2).Value!;

        Object3DNodeSummary groupNode = atZero.Scenes.Single().Objects.Single();
        Object3DNodeSummary childNode = groupNode.Children.Single();

        Assert.Multiple(() =>
        {
            Assert.That(atZero.Scenes.Single().Camera!.Position.Z, Is.EqualTo(-1000d).Within(0.01));
            Assert.That(atZero.Scenes.Single().Camera!.AnimatedProperties, Does.Contain(nameof(Camera3D.Position)));
            Assert.That(atTwo.Scenes.Single().Camera!.Position.Z, Is.EqualTo(-500d).Within(0.01));
            // Closer camera at t=2 makes the projected cube wider than at t=0.
            Assert.That(
                atTwo.Scenes.Single().Objects.Single().Bounds!.ProjectedViewportBounds!.Width,
                Is.GreaterThan(groupNode.Bounds!.ProjectedViewportBounds!.Width * 1.5d));
            Assert.That(groupNode.SourceKind, Is.EqualTo("nested"));
            Assert.That(childNode.SourceKind, Is.EqualTo("child"));
            // 90 deg yaw around Y rotates local (+100, 0, 0) to (0, 0, -100) + group (0, 50, 0) = (0, 50, -100).
            Assert.That(childNode.WorldPosition.X, Is.EqualTo(0d).Within(0.1));
            Assert.That(childNode.WorldPosition.Y, Is.EqualTo(50d).Within(0.1));
            Assert.That(childNode.WorldPosition.Z, Is.EqualTo(-100d).Within(0.1));
            // Unit quaternion for 90 deg yaw: (0, sin(45), 0, cos(45)).
            double qLen = Math.Sqrt(
                childNode.WorldOrientation.X * childNode.WorldOrientation.X
                + childNode.WorldOrientation.Y * childNode.WorldOrientation.Y
                + childNode.WorldOrientation.Z * childNode.WorldOrientation.Z
                + childNode.WorldOrientation.W * childNode.WorldOrientation.W);
            Assert.That(qLen, Is.EqualTo(1d).Within(1e-4));
            Assert.That(Math.Abs(childNode.WorldOrientation.Y), Is.EqualTo(Math.Sqrt(0.5)).Within(1e-3));
            Assert.That(Math.Abs(childNode.WorldOrientation.W), Is.EqualTo(Math.Sqrt(0.5)).Within(1e-3));
            Assert.That(groupNode.Bounds.WorldBounds3D, Is.Not.Null);
        });
    }

    [Test]
    public void ReadScene3D_reports_orphaned_3d_elements_and_near_plane_or_behind_camera_visibility()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-diagnostics");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var behindCube = new Cube3D
        {
            Name = { Value = "Behind camera" },
            Position = { Value = new Vector3(0, 0, -2000) }
        };
        var straddlingCube = new Cube3D
        {
            Name = { Value = "Straddling near plane" },
            Width = { Value = 400 },
            Height = { Value = 400 },
            Depth = { Value = 400 },
            Position = { Value = new Vector3(0, 0, -935.3074f) }
        };
        var scene3D = new Scene3D
        {
            Objects = { behindCube, straddlingCube }
        };
        var sceneElement = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 10 } };
        sceneElement.AddObject(scene3D);

        // Orphaned Object3D on ZIndex 15 (not pulled by Scene3D's PortalObject with Count=0).
        var orphan = new Sphere3D { Name = { Value = "Orphan sphere" } };
        var orphanElement = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 15 } };
        orphanElement.AddObject(orphan);

        scene.Children.Add(sceneElement);
        scene.Children.Add(orphanElement);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        ReadScene3DResponse response = tools.ReadScene3D().Value!;
        Scene3DStructureSummary summary = response.Scenes.Single();
        Object3DNodeSummary behindNode = summary.Objects.Single(o => o.Id == behindCube.Id.Value.ToString());
        Object3DNodeSummary straddlingNode = summary.Objects.Single(o => o.Id == straddlingCube.Id.Value.ToString());

        Assert.Multiple(() =>
        {
            Assert.That(behindNode.Bounds!.FrustumVisibility, Is.EqualTo("behind-camera"));
            Assert.That(behindNode.Bounds.ProjectedViewportBounds, Is.Null);
            Assert.That(straddlingNode.Bounds!.FrustumVisibility, Is.EqualTo("partially-clipped"));
            Assert.That(straddlingNode.Bounds.ProjectedViewportBounds, Is.Not.Null);
            Assert.That(double.IsFinite(straddlingNode.Bounds.ProjectedViewportBounds!.Left), Is.True);
            Assert.That(double.IsFinite(straddlingNode.Bounds.ProjectedViewportBounds.Right), Is.True);
            Assert.That(response.OrphanedItems, Has.Count.EqualTo(1));
            Assert.That(response.OrphanedItems![0].Id, Is.EqualTo(orphan.Id.Value.ToString()));
            Assert.That(summary.Diagnostics, Has.Some.Contains("no enabled lights"));
        });
    }

    [Test]
    public void ReadScene3D_lays_out_drawable_object_3d_card_at_2d_coordinates()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-card");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var rect = new RectShape
        {
            Width = { Value = 400 },
            Height = { Value = 200 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
            Transform = { Value = new TranslateTransform(100, -50) }
        };
        var card = new DrawableObject3D { Name = { Value = "2D Card" } };
        var scene3D = new Scene3D();

        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 0 } };
        element.AddObject(rect);
        element.AddObject(card);
        element.AddObject(scene3D);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        ReadScene3DResponse response = tools.ReadScene3D(element.Id.Value.ToString()).Value!;
        Object3DNodeSummary cardNode = response.Scenes.Single().Objects.Single();

        // Centered 400x200 rect offset by (+100, -50) sits at center (1060, 490) -> [860..1260] x [390..590] (+2px card margin).
        Assert.Multiple(() =>
        {
            Assert.That(cardNode.ChildDrawableCount, Is.EqualTo(1));
            Assert.That(cardNode.Bounds!.FrustumVisibility, Is.EqualTo("visible"));
            Assert.That(cardNode.Bounds.ProjectedViewportBounds!.Left, Is.EqualTo(860d).Within(5d));
            Assert.That(cardNode.Bounds.ProjectedViewportBounds.Right, Is.EqualTo(1260d).Within(5d));
            Assert.That(cardNode.Bounds.ProjectedViewportBounds.Top, Is.EqualTo(390d).Within(5d));
            Assert.That(cardNode.Bounds.ProjectedViewportBounds.Bottom, Is.EqualTo(590d).Within(5d));
        });
    }

    [Test]
    public void MeasureObjectBounds_measures_scene3d_and_object3d_on_cpu_while_preserving_2d_shape()
    {
        Scene scene2D = TestWorkspace.CreateScene("pure-2d");
        var rectElement = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        var rect = new RectShape { Width = { Value = 200 }, Height = { Value = 100 }, Fill = { Value = new SolidColorBrush(Colors.White) } };
        rectElement.AddObject(rect);
        scene2D.Children.Add(rectElement);

        using var session2D = new AgentToolkitTestSession(scene2D);
        AgentSessionManager sessions2D = TestSessions.CreateManager(session2D);
        var query2D = new QueryTools(sessions2D, new SchemaGenerator(_library), TestFonts.Manager);
        ObjectBoundsMeasurementResponse result2D = query2D.MeasureObjectBounds().Value!;
        Assert.That(result2D.Objects3D, Is.Null);

        Scene scene3DHost = TestWorkspace.CreateScene("scene3d-bounds");
        scene3DHost.Duration.Value = MediaTime.FromSeconds(4);

        var scene3D = new Scene3D
        {
            RenderWidth = { Value = 1280f },
            RenderHeight = { Value = 720f }
        };
        var sceneElement = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 10 } };
        sceneElement.AddObject(scene3D);
        ((PortalObject)sceneElement.Objects[0]).Count.Value = 1;

        var cube = new Cube3D { Name = { Value = "Measured cube" } };
        var cubeElement = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 11 } };
        cubeElement.AddObject(cube);

        scene3DHost.Children.Add(sceneElement);
        scene3DHost.Children.Add(cubeElement);

        using var session3D = new AgentToolkitTestSession(scene3DHost);
        AgentSessionManager sessions3D = TestSessions.CreateManager(session3D);
        var query3D = new QueryTools(sessions3D, new SchemaGenerator(_library), TestFonts.Manager);

        ObjectBoundsMeasurementResponse scene3DBounds = query3D.MeasureObjectBounds(scene3D.Id.Value.ToString()).Value!;
        ObjectBoundsMeasurementResponse cubeBounds = query3D.MeasureObjectBounds(cube.Id.Value.ToString()).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(scene3DBounds.Objects, Has.Count.EqualTo(1));
            // 1280x720 centered in 1920x1080 -> Left=320, Top=180, Right=1600, Bottom=900.
            Assert.That(scene3DBounds.Objects[0].TransformedBounds.Left, Is.EqualTo(320d).Within(1d));
            Assert.That(scene3DBounds.Objects[0].TransformedBounds.Top, Is.EqualTo(180d).Within(1d));
            Assert.That(scene3DBounds.Objects[0].TransformedBounds.Width, Is.EqualTo(1280d).Within(1d));
            Assert.That(scene3DBounds.Objects[0].TransformedBounds.Height, Is.EqualTo(720d).Within(1d));
            Assert.That(scene3DBounds.Objects3D, Has.Count.EqualTo(1));
            Assert.That(cubeBounds.Objects, Is.Empty);
            Assert.That(cubeBounds.Objects3D, Has.Count.EqualTo(1));
            Object3DBoundsMeasurement measuredCube = cubeBounds.Objects3D![0];
            Assert.That(measuredCube.ObjectId, Is.EqualTo(cube.Id.Value.ToString()));
            Assert.That(measuredCube.WorldBounds3D?.Size.X, Is.EqualTo(200d).Within(0.1));
            Assert.That(measuredCube.ProjectedViewportBounds, Is.Not.Null);
            Assert.That(measuredCube.ProjectedSceneBounds, Is.Not.Null);
            // ProjectedSceneBounds shifts the viewport projection by the centered 1280x720 offset (+320, +180).
            Assert.That(
                measuredCube.ProjectedSceneBounds!.Left - measuredCube.ProjectedViewportBounds!.Left,
                Is.EqualTo(320d).Within(1d));
            Assert.That(
                measuredCube.ProjectedSceneBounds.Top - measuredCube.ProjectedViewportBounds.Top,
                Is.EqualTo(180d).Within(1d));
            Assert.That(
                scene3DBounds.Objects[0].MeasurementKind,
                Is.AnyOf("render-node-query-bounds", "scene3d-render-target-bounds"));
        });

        // When Scene3D produces no render fragments (e.g., no GPU 3D context or no camera),
        // measure_object_bounds falls back to measurementKind 'scene3d-render-target-bounds'.
        var headlessScene3D = new Scene3D
        {
            RenderWidth = { Value = 1280f },
            RenderHeight = { Value = 720f },
            Camera = { Value = null }
        };
        var headlessElement = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 20 } };
        headlessElement.AddObject(headlessScene3D);
        scene3DHost.Children.Add(headlessElement);

        ObjectBoundsMeasurementResponse fallbackBounds = query3D.MeasureObjectBounds(headlessScene3D.Id.Value.ToString()).Value!;
        Assert.Multiple(() =>
        {
            Assert.That(fallbackBounds.Objects, Has.Count.EqualTo(1));
            Assert.That(fallbackBounds.Objects[0].MeasurementKind, Is.EqualTo("scene3d-render-target-bounds"));
            Assert.That(fallbackBounds.Objects[0].TransformedBounds.Left, Is.EqualTo(320d).Within(1d));
            Assert.That(fallbackBounds.Objects[0].TransformedBounds.Top, Is.EqualTo(180d).Within(1d));
        });
    }

    [Test]
    public void ReadScene3D_inspects_scene3d_wrapped_in_drawable_time_controller()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-time-controller");
        scene.Duration.Value = MediaTime.FromSeconds(6);

        var camera = new PerspectiveCamera();
        var posAnim = new KeyFrameAnimation<Vector3> { UseGlobalClock = { Value = false } };
        posAnim.KeyFrames.Add(new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = new Vector3(0, 0, -1000) }, Easing = { Value = new LinearEasing() } });
        posAnim.KeyFrames.Add(new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = new Vector3(0, 0, -400) }, Easing = { Value = new LinearEasing() } });
        camera.Position.SetKeyFrameAnimation(posAnim);

        var scene3D = new Scene3D
        {
            Camera = { Value = camera },
            Objects = { new Cube3D { Name = { Value = "Remapped cube" } } },
            Lights = { new DirectionalLight3D() }
        };
        var controller = new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(2) }
        };

        var element = new Element { Length = { Value = MediaTime.FromSeconds(6) }, ZIndex = { Value = 5 } };
        element.AddObject(scene3D);
        element.AddObject(controller);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        ReadScene3DResponse response = tools.ReadScene3D(timeSeconds: 0).Value!;
        Scene3DStructureSummary summary = response.Scenes.Single();

        Assert.Multiple(() =>
        {
            Assert.That(summary.IsActiveAtTime, Is.True);
            Assert.That(summary.Camera!.Position.Z, Is.EqualTo(-400d).Within(0.1));
        });
    }

    [Test]
    public void MeasureObjectBounds_and_ReadScene3D_apply_enclosing_drawable_group_transform_for_nested_scene3d()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-in-drawable-group");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var cube = new Cube3D { Name = { Value = "Grouped scene cube" } };
        var scene3D = new Scene3D
        {
            RenderWidth = { Value = 1280f },
            RenderHeight = { Value = 720f },
            Objects = { cube },
            Lights = { new DirectionalLight3D() }
        };
        var group = new DrawableGroup
        {
            Transform = { Value = new TranslateTransform(120, -40) },
            Children = { scene3D }
        };

        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 10 } };
        element.AddObject(group);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools3D = new Scene3DTools(sessions);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ReadScene3DResponse readResult = tools3D.ReadScene3D(scene3D.Id.Value.ToString(), timeSeconds: 0).Value!;
        Object3DBoundsMeasurement readBounds = readResult.Scenes.Single().Objects.Single().Bounds!;
        ToolResult<ObjectBoundsMeasurementResponse> measureResult = queryTools.MeasureObjectBounds(scene3D.Id.Value.ToString(), timeSeconds: 0);

        Assert.Multiple(() =>
        {
            Assert.That(readResult.Scenes.Single().IsActiveAtTime, Is.True);
            // Centered 1280x720 offset (+320, +180) plus enclosing DrawableGroup TranslateTransform (+120, -40) = (+440, +140).
            Assert.That(
                readBounds.ProjectedSceneBounds!.Left - readBounds.ProjectedViewportBounds!.Left,
                Is.EqualTo(440d).Within(1d));
            Assert.That(
                readBounds.ProjectedSceneBounds.Top - readBounds.ProjectedViewportBounds.Top,
                Is.EqualTo(140d).Within(1d));
            Assert.That(measureResult.IsSuccess, Is.True, measureResult.Error?.Message);
            Assert.That(measureResult.Value!.Objects3D, Has.Count.EqualTo(1));
            Assert.That(measureResult.Value.Objects3D![0].ObjectId, Is.EqualTo(cube.Id.Value.ToString()));
        });
    }

    [Test]
    public void MeasureObjectBounds_hides_children_of_disabled_group3d_and_marks_them_disabled()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-disabled-group");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var childCube = new Cube3D { Name = { Value = "Hidden child cube" }, IsEnabled = { Value = true } };
        var disabledGroup = new Group3D
        {
            Name = { Value = "Disabled parent" },
            IsEnabled = { Value = false },
            Children = { childCube }
        };
        var scene3D = new Scene3D
        {
            Objects = { disabledGroup },
            Lights = { new DirectionalLight3D() }
        };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        element.AddObject(scene3D);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ObjectBoundsMeasurementResponse unfiltered = queryTools.MeasureObjectBounds(childCube.Id.Value.ToString()).Value!;
        ObjectBoundsMeasurementResponse filtered = queryTools.MeasureObjectBounds(timeSeconds: 0).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(unfiltered.Objects3D, Has.Count.EqualTo(1));
            Assert.That(unfiltered.Objects3D![0].IsEnabled, Is.False);
            Assert.That(unfiltered.Objects3D[0].Note, Does.Contain("ancestor Group3D/Model3D is disabled"));
            Assert.That(filtered.Objects3D, Is.Null);
        });
    }

    [Test]
    public void ReadScene3D_computes_exact_group3d_local_bounds_and_per_mesh_frustum_visibility()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-group-bounds-visibility");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var rotatedChild = new Cube3D
        {
            Name = { Value = "Unit cube" },
            Width = { Value = 200 },
            Height = { Value = 200 },
            Depth = { Value = 200 }
        };
        var rotatedGroup = new Group3D
        {
            Name = { Value = "Rotated group" },
            Rotation = { Value = new Vector3(0, 0, 45) },
            Children = { rotatedChild }
        };

        // Two children outside the frustum on different axes: neither intersects the frustum.
        var offRightCube = new Cube3D
        {
            Name = { Value = "Off right" },
            Position = { Value = new Vector3(5000, 0, 0) }
        };
        var pastFarCube = new Cube3D
        {
            Name = { Value = "Past far" },
            Position = { Value = new Vector3(0, 0, 20000) }
        };
        var outsideGroup = new Group3D
        {
            Name = { Value = "Outside frustum group" },
            Children = { offRightCube, pastFarCube }
        };

        var scene3D = new Scene3D
        {
            Objects = { rotatedGroup, outsideGroup },
            Lights = { new DirectionalLight3D() }
        };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        element.AddObject(scene3D);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        Scene3DStructureSummary summary = tools.ReadScene3D().Value!.Scenes.Single();
        Object3DNodeSummary rotatedNode = summary.Objects.Single(o => o.Id == rotatedGroup.Id.Value.ToString());
        Object3DNodeSummary outsideNode = summary.Objects.Single(o => o.Id == outsideGroup.Id.Value.ToString());

        Assert.Multiple(() =>
        {
            Assert.That(rotatedNode.Bounds!.BoundsAccuracy, Is.EqualTo("mesh-vertices"));
            Assert.That(rotatedNode.Bounds.LocalBounds3D!.Size.X, Is.EqualTo(200d).Within(0.5));
            Assert.That(rotatedNode.Bounds.LocalBounds3D.Size.Y, Is.EqualTo(200d).Within(0.5));
            Assert.That(rotatedNode.Bounds.LocalBounds3D.Size.Z, Is.EqualTo(200d).Within(0.5));
            Assert.That(outsideNode.Bounds!.FrustumVisibility, Is.EqualTo("outside-frustum"));
        });
    }

    [Test]
    public void ReadScene3D_keeps_missing_light_diagnostic_when_includeMaterials_is_false()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-missing-light-no-materials");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var scene3D = new Scene3D
        {
            Objects = { new Cube3D { Material = { Value = new PBRMaterial() } } }
        };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        element.AddObject(scene3D);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        Scene3DStructureSummary summary = tools.ReadScene3D(includeMaterials: false).Value!.Scenes.Single();

        Assert.Multiple(() =>
        {
            Assert.That(summary.Objects.Single().Material, Is.Null);
            Assert.That(summary.Diagnostics, Has.Some.Contains("no enabled lights"));
        });
    }

    [Test]
    public void ReadScene3D_reports_double_sided_for_a_transparent_material()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-transparent-double-sided");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var scene3D = new Scene3D
        {
            Objects =
            {
                new Cube3D
                {
                    Material = { Value = new TransparentMaterial { DoubleSided = { Value = true } } },
                },
            },
        };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        element.AddObject(scene3D);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        Scene3DStructureSummary summary = tools.ReadScene3D().Value!.Scenes.Single();
        Material3DSummary material = summary.Objects.Single().Material!;

        Assert.Multiple(() =>
        {
            Assert.That(material.Type, Is.EqualTo(nameof(TransparentMaterial)));
            Assert.That(material.DoubleSided, Is.True);
        });
    }

    [Test]
    public void MeasureObjectBounds_aligns_effective_time_to_overlap_window_and_reports_it()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-overlap-time");
        scene.Duration.Value = MediaTime.FromSeconds(10);

        var scene3D = new Scene3D();
        var sceneElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(4) },
            Length = { Value = MediaTime.FromSeconds(6) },
            ZIndex = { Value = 10 }
        };
        sceneElement.AddObject(scene3D);
        ((PortalObject)sceneElement.Objects[0]).Count.Value = 1;

        var cube = new Cube3D { Name = { Value = "Early cube" } };
        var cubeElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(8) },
            ZIndex = { Value = 11 }
        };
        cubeElement.AddObject(cube);

        scene.Children.Add(sceneElement);
        scene.Children.Add(cubeElement);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ObjectBoundsMeasurementResponse sceneBounds = queryTools.MeasureObjectBounds(scene3D.Id.Value.ToString()).Value!;
        ObjectBoundsMeasurementResponse cubeBounds = queryTools.MeasureObjectBounds(cube.Id.Value.ToString()).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(sceneBounds.Time, Is.EqualTo("00:00:04"));
            Assert.That(sceneBounds.Objects3D, Has.Count.EqualTo(1));
            Assert.That(cubeBounds.Time, Is.EqualTo("00:00:04"));
            Assert.That(cubeBounds.Objects3D, Has.Count.EqualTo(1));
            Assert.That(cubeBounds.Objects3D![0].ObjectId, Is.EqualTo(cube.Id.Value.ToString()));
        });
    }

    [Test]
    public void Scene3D_and_bounds_tools_reject_overflowing_timeSeconds_as_validation_error()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-time-overflow");
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        element.AddObject(new Scene3D());
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools3D = new Scene3DTools(sessions);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<ReadScene3DResponse> readResult = tools3D.ReadScene3D(timeSeconds: 1e15);
        ToolResult<ObjectBoundsMeasurementResponse> measureResult = queryTools.MeasureObjectBounds(timeSeconds: 1e15);

        Assert.Multiple(() =>
        {
            Assert.That(readResult.IsSuccess, Is.False);
            Assert.That(readResult.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(measureResult.IsSuccess, Is.False);
            Assert.That(measureResult.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [Test]
    public void MeasureObjectBounds_validates_scene3d_element_ownership_and_measures_empty_nested_scene3d()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-nested-ownership");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var emptyScene3D = new Scene3D
        {
            RenderWidth = { Value = 1280f },
            RenderHeight = { Value = 720f }
        };
        var group = new DrawableGroup
        {
            Transform = { Value = new TranslateTransform(120, -40) },
            Children = { emptyScene3D }
        };
        var ownerElement = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        ownerElement.AddObject(group);

        var otherElement = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 6 } };
        otherElement.AddObject(new RectShape { Width = { Value = 100 }, Height = { Value = 100 } });

        scene.Children.Add(ownerElement);
        scene.Children.Add(otherElement);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<ObjectBoundsMeasurementResponse> mismatch = queryTools.MeasureObjectBounds(
            emptyScene3D.Id.Value.ToString(),
            elementId: otherElement.Id.Value.ToString());
        ToolResult<ObjectBoundsMeasurementResponse> matching = queryTools.MeasureObjectBounds(
            emptyScene3D.Id.Value.ToString(),
            elementId: ownerElement.Id.Value.ToString());

        Assert.Multiple(() =>
        {
            Assert.That(mismatch.IsSuccess, Is.False);
            Assert.That(mismatch.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(matching.IsSuccess, Is.True, matching.Error?.Message);
            Assert.That(matching.Value!.Objects, Has.Count.EqualTo(1));
            Assert.That(matching.Value.Objects[0].MeasurementKind, Is.EqualTo("scene3d-render-target-bounds"));
            // 1280x720 centered in 1920x1080 is (320, 180), shifted by (+120, -40) => (440, 140).
            Assert.That(matching.Value.Objects[0].TransformedBounds.Left, Is.EqualTo(440d).Within(1d));
            Assert.That(matching.Value.Objects[0].TransformedBounds.Top, Is.EqualTo(140d).Within(1d));
            Assert.That(matching.Value.Objects3D, Is.Empty);
        });
    }

    [Test]
    public void MeasureObjectBounds_ignores_scene3d_inside_disabled_drawable_group_at_explicit_time()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-disabled-drawable-group");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        var cube = new Cube3D { Name = { Value = "Cube under disabled 2D group" } };
        var scene3D = new Scene3D
        {
            Objects = { cube },
            Lights = { new DirectionalLight3D() }
        };
        var disabledGroup = new DrawableGroup
        {
            IsEnabled = { Value = false },
            Children = { scene3D }
        };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        element.AddObject(disabledGroup);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ObjectBoundsMeasurementResponse explicitResult = queryTools.MeasureObjectBounds(timeSeconds: 0).Value!;

        Assert.That(explicitResult.Objects3D, Is.Null);
    }

    [Test]
    public void MeasureObjectBounds_skips_empty_expression_portal_and_pre_scene_start_overlaps()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-expression-portal-overlap");
        scene.Start.Value = MediaTime.FromSeconds(5);
        scene.Duration.Value = MediaTime.FromSeconds(10);

        // 1) Pre-scene-start overlap (0..4s) before scene.Start (5s): must be ignored.
        var preStartScene = new Scene3D();
        var preStartElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 1 }
        };
        preStartElement.AddObject(preStartScene);
        ((PortalObject)preStartElement.Objects[0]).Count.Value = 10;

        // 2) Active at scene.Start (5..15s) with expression-backed portal evaluating to Count=0.
        var emptyPortalScene = new Scene3D();
        var emptyPortalElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(5) },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = 5 }
        };
        emptyPortalElement.AddObject(emptyPortalScene);
        var emptyPortal = (PortalObject)emptyPortalElement.Objects[0];
        emptyPortal.Count.Value = 6;
        emptyPortal.Count.Expression = Beutl.Engine.Expressions.Expression.Create<int>("0");

        // 3) Later consuming Scene3D starting at absolute 9s (scene-relative 4s).
        var consumingScene = new Scene3D();
        var consumingElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(9) },
            Length = { Value = MediaTime.FromSeconds(6) },
            ZIndex = { Value = 10 }
        };
        consumingElement.AddObject(consumingScene);
        ((PortalObject)consumingElement.Objects[0]).Count.Value = 1;

        var cube = new Cube3D { Name = { Value = "Delayed consumed cube" } };
        var cubeElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(15) },
            ZIndex = { Value = 11 }
        };
        cubeElement.AddObject(cube);

        scene.Children.Add(preStartElement);
        scene.Children.Add(emptyPortalElement);
        scene.Children.Add(consumingElement);
        scene.Children.Add(cubeElement);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ObjectBoundsMeasurementResponse result = queryTools.MeasureObjectBounds(cube.Id.Value.ToString()).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(result.Time, Is.EqualTo("00:00:04"));
            Assert.That(result.Objects3D, Has.Count.EqualTo(1));
            Assert.That(result.Objects3D![0].Scene3DId, Is.EqualTo(consumingScene.Id.Value.ToString()));
        });
    }

    [Test]
    public void ReadScene3D_classifies_diagonal_triangle_outside_viewport_corner_as_outside_frustum()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-diagonal-outside-triangle");
        scene.Duration.Value = MediaTime.FromSeconds(4);

        // At z=0 on a 1920x1080 Scene3D with default camera, NDC (1, 1) is Beutl world (960, -540).
        // ModelSource flips OBJ Y-up to Beutl Y-down, so OBJ Y (+1080, +270, +1080) maps to Beutl Y (-1080, -270, -1080)
        // => NDC (0.5, 2), (2, 0.5), (2, 2). The projected bounding rectangle overlaps [0..1920] x [0..1080],
        // forcing the classifier past the rectangle reject into TriangleIntersectsFrustum.
        string objPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "corner-outside.obj");
        File.WriteAllText(
            objPath,
            """
            v 480 1080 0
            v 1920 270 0
            v 1920 1080 0
            f 1 2 3
            """);

        var modelSource = new ModelSource();
        modelSource.ReadFrom(new Uri(objPath));
        var model = new Model3D
        {
            Name = { Value = "Corner triangle" },
            Source = { Value = modelSource },
            Scale = { Value = new Vector3(1) }
        };
        model.SourceChanged();

        var scene3D = new Scene3D
        {
            Objects = { model },
            Lights = { new DirectionalLight3D() }
        };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        element.AddObject(scene3D);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        Object3DNodeSummary modelNode = tools.ReadScene3D().Value!.Scenes.Single().Objects.Single();
        ObjectBoundsRect projected = modelNode.Bounds!.ProjectedViewportBounds!;

        Assert.Multiple(() =>
        {
            // Verify projected rectangle overlaps the 1920x1080 viewport so TriangleIntersectsFrustum was exercised.
            Assert.That(projected.Left, Is.LessThan(1920d));
            Assert.That(projected.Right, Is.GreaterThan(0d));
            Assert.That(projected.Top, Is.LessThan(1080d));
            Assert.That(projected.Bottom, Is.GreaterThan(0d));
            Assert.That(modelNode.Bounds.FrustumVisibility, Is.EqualTo("outside-frustum"));
        });
    }

    [Test]
    public void MeasureObjectBounds_reports_evaluated_transform_for_time_remapped_nested_scene3d()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-remapped-nested-transform");
        scene.Duration.Value = MediaTime.FromSeconds(6);

        var translate = new TranslateTransform();
        var xAnim = new KeyFrameAnimation<float> { UseGlobalClock = { Value = false } };
        xAnim.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0f }, Easing = { Value = new LinearEasing() } });
        xAnim.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 250f }, Easing = { Value = new LinearEasing() } });
        translate.X.SetKeyFrameAnimation(xAnim);

        var scene3D = new Scene3D
        {
            RenderWidth = { Value = 1280f },
            RenderHeight = { Value = 720f },
            Transform = { Value = translate }
        };
        var controller = new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(2) }
        };
        var group = new DrawableGroup
        {
            Children = { scene3D }
        };

        var element = new Element { Length = { Value = MediaTime.FromSeconds(6) }, ZIndex = { Value = 5 } };
        element.AddObject(group);
        element.AddObject(controller);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ObjectBoundsMeasurementResponse result = queryTools.MeasureObjectBounds(scene3D.Id.Value.ToString(), timeSeconds: 0).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(result.Objects, Has.Count.EqualTo(1));
            Assert.That(result.Objects[0].UserTranslate?.X, Is.EqualTo(250d).Within(1d));
            // 1280x720 centered at Left=320, plus remapped TranslateTransform.X=+250 => Left=570.
            Assert.That(result.Objects[0].TransformedBounds.Left, Is.EqualTo(570d).Within(1d));
        });
    }

    [Test]
    public void MeasureObjectBounds_probes_indirect_multi_hop_portal_chain()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-multi-hop-portal");
        scene.Duration.Value = MediaTime.FromSeconds(10);

        var scene3D = new Scene3D();
        var sceneElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(4) },
            Length = { Value = MediaTime.FromSeconds(6) },
            ZIndex = { Value = 10 }
        };
        sceneElement.AddObject(scene3D);
        ((PortalObject)sceneElement.Objects[0]).Count.Value = 1;

        var relayElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(6) },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 11 }
        };
        relayElement.AddObject(new PortalObject { Count = { Value = 1 } });

        var cube = new Cube3D { Name = { Value = "Chained cube" } };
        var cubeElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = 12 }
        };
        cubeElement.AddObject(cube);

        scene.Children.Add(sceneElement);
        scene.Children.Add(relayElement);
        scene.Children.Add(cubeElement);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        ObjectBoundsMeasurementResponse result = queryTools.MeasureObjectBounds(cube.Id.Value.ToString()).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(result.Time, Is.EqualTo("00:00:06"));
            Assert.That(result.Objects3D, Has.Count.EqualTo(1));
            Assert.That(result.Objects3D![0].ObjectId, Is.EqualTo(cube.Id.Value.ToString()));
        });
    }

    [Test]
    public void ReadScene3D_applies_push_transition_movement_to_projected_scene_bounds()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-push-transition");
        scene.Duration.Value = MediaTime.FromSeconds(8);

        var outgoingCube = new Cube3D { Name = { Value = "Outgoing cube" } };
        var outgoingScene = new Scene3D
        {
            Objects = { outgoingCube },
            Lights = { new DirectionalLight3D() }
        };
        var outgoingElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 5 },
            ExitTransition =
            {
                Value = new PushTransition
                {
                    Direction = { Value = ClipTransitionDirection.LeftToRight },
                    Duration = { Value = MediaTime.FromSeconds(1) }
                }
            }
        };
        outgoingElement.AddObject(outgoingScene);

        var incomingCube = new Cube3D { Name = { Value = "Incoming cube" } };
        var incomingScene = new Scene3D
        {
            Objects = { incomingCube },
            Lights = { new DirectionalLight3D() }
        };
        var incomingElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(4) },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 5 },
            EnterTransition =
            {
                Value = new PushTransition
                {
                    Direction = { Value = ClipTransitionDirection.LeftToRight },
                    Duration = { Value = MediaTime.FromSeconds(1) }
                }
            }
        };
        incomingElement.AddObject(incomingScene);

        scene.Children.Add(outgoingElement);
        scene.Children.Add(incomingElement);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        // Transition spans 3..5s, so t=4s is progress=0.5 in a 1920px-wide scene:
        // outgoing shifts +960px, incoming shifts -960px.
        ReadScene3DResponse response = tools.ReadScene3D(timeSeconds: 4).Value!;
        Scene3DStructureSummary outgoingSummary = response.Scenes.Single(s => s.Scene3DId == outgoingScene.Id.Value.ToString());
        Scene3DStructureSummary incomingSummary = response.Scenes.Single(s => s.Scene3DId == incomingScene.Id.Value.ToString());
        Object3DBoundsMeasurement outgoingBounds = outgoingSummary.Objects.Single().Bounds!;
        Object3DBoundsMeasurement incomingBounds = incomingSummary.Objects.Single().Bounds!;

        Assert.Multiple(() =>
        {
            Assert.That(outgoingSummary.IsActiveAtTime, Is.True);
            Assert.That(incomingSummary.IsActiveAtTime, Is.True);
            Assert.That(
                outgoingBounds.ProjectedSceneBounds!.Left - outgoingBounds.ProjectedViewportBounds!.Left,
                Is.EqualTo(960d).Within(1d));
            Assert.That(
                incomingBounds.ProjectedSceneBounds!.Left - incomingBounds.ProjectedViewportBounds!.Left,
                Is.EqualTo(-960d).Within(1d));
        });
    }

    [Test]
    public void Scene3D_and_bounds_tools_reject_absolute_time_overflow_with_nonzero_scene_start()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-abs-time-overflow");
        scene.Start.Value = MediaTime.FromSeconds(10);
        var element = new Element { Start = { Value = MediaTime.FromSeconds(10) }, Length = { Value = MediaTime.FromSeconds(4) } };
        element.AddObject(new Scene3D());
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools3D = new Scene3DTools(sessions);
        var queryTools = new QueryTools(sessions, new SchemaGenerator(_library), TestFonts.Manager);

        // Fits in MediaTime on its own, but overflows when added to scene.Start (10s).
        double nearMaxSeconds = (long.MaxValue / MediaTime.FlicksPerSecond) - 2d;
        ToolResult<ReadScene3DResponse> readResult = tools3D.ReadScene3D(timeSeconds: nearMaxSeconds);
        ToolResult<ObjectBoundsMeasurementResponse> measureResult = queryTools.MeasureObjectBounds(timeSeconds: nearMaxSeconds);

        Assert.Multiple(() =>
        {
            Assert.That(readResult.IsSuccess, Is.False);
            Assert.That(readResult.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(measureResult.IsSuccess, Is.False);
            Assert.That(measureResult.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [Test]
    public void ReadScene3D_reports_model_parts_inside_groups_as_model_generated()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-nested-model");
        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        float[] vertices = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        byte[] buffer = vertices.SelectMany(BitConverter.GetBytes).ToArray();
        string modelPath = Path.Combine(directory, "nested.gltf");
        File.WriteAllText(modelPath, """
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"name":"Parent","translation":[1,0,0],"children":[1]},{"name":"Child","mesh":0,"translation":[0,2,0]}],"meshes":[{"name":"Part","primitives":[{"attributes":{"POSITION":0},"mode":4}]}],"buffers":[{"uri":"data:application/octet-stream;base64,__BUFFER__","byteLength":36}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36,"target":34962}],"accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]}]}
            """.Replace("__BUFFER__", Convert.ToBase64String(buffer)));
        var modelSource = new ModelSource();
        modelSource.ReadFrom(new Uri(modelPath));
        var model = new Model3D
        {
            Name = { Value = "Nested model" },
            Source = { Value = modelSource },
            Scale = { Value = Vector3.One },
        };
        model.SourceChanged();
        var scene3D = new Scene3D
        {
            Objects = { model },
            Lights = { new DirectionalLight3D() },
        };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 5 } };
        element.AddObject(scene3D);
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager sessions = TestSessions.CreateManager(session);
        var tools = new Scene3DTools(sessions);

        Object3DNodeSummary modelNode = tools.ReadScene3D().Value!.Scenes.Single().Objects.Single();
        Object3DNodeSummary groupNode = modelNode.Children.Single();
        Object3DNodeSummary partNode = groupNode.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(groupNode.Type, Is.EqualTo(typeof(Group3D).FullName));
            // Nothing tells a group of the file from one the user added.
            Assert.That(groupNode.SourceKind, Is.EqualTo("child"));
            Assert.That(partNode.Type, Is.EqualTo(typeof(MeshObject3D).FullName));
            Assert.That(partNode.SourceKind, Is.EqualTo("model-generated"));
            Assert.That(partNode.ModelMeshIndex, Is.EqualTo(0));
            Assert.That(partNode.Position.Y, Is.EqualTo(-2));
            Assert.That(partNode.WorldPosition.Y, Is.EqualTo(-2));
        });
    }
}
