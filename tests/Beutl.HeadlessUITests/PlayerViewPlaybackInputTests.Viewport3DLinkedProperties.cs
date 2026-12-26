using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    public async Task Translate_drag_of_a_linked_cube_moves_the_followed_position()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        (Cube3D a, Cube3D b, string link) = AddLinkedCubes(
            scene,
            "Position",
            new Vector3(-150, 0, 0),
            new Vector3(150, 0, 0)
        );
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            Vector3 start = b.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point point = ProjectCubePoint(editor, scene, a, view, window, new Vector3(60, 60, 0));

            DragWithMoves(window, point, new Vector(60, 0));

            Assert.Multiple(() =>
            {
                Assert.That(b.Position.Value.X, Is.GreaterThan(start.X));
                Assert.That(b.Position.Value.Y, Is.EqualTo(start.Y));
                Assert.That(b.Position.Value.Z, Is.EqualTo(start.Z));
                Assert.That(a.Position.Value, Is.EqualTo(aStored), "The source keeps its stored value.");
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(a.Position.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(b.Position.Value));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(b.Position.Value, Is.EqualTo(start));
                Assert.That(a.Position.Value, Is.EqualTo(aStored));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Hud_on_a_linked_cube_sets_the_followed_position_once()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        (Cube3D a, Cube3D b, string link) = AddLinkedCubes(
            scene,
            "Position",
            new Vector3(-150, 0, 0),
            new Vector3(150, 0, 0)
        );
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Vector3 input = new(40, 50, 60);

            bool previewed = editor.Player.PreviewGizmoHudValues(input.X, input.Y, input.Z);
            bool confirmed = editor.Player.ConfirmGizmoHudValues(input.X, input.Y, input.Z);

            Assert.Multiple(() =>
            {
                Assert.That(previewed, Is.True);
                Assert.That(confirmed, Is.True);
                Assert.That(b.Position.Value, Is.EqualTo(input));
                Assert.That(a.Position.Value, Is.EqualTo(aStored), "The source keeps its stored value.");
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Hud_on_two_linked_cubes_sets_the_shared_followed_position_once()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        (Cube3D a, Cube3D c, Cube3D b, string link) = AddTwoLinkedCubes(
            scene,
            new Vector3(-150, 0, 0),
            new Vector3(300, 0, 0),
            new Vector3(150, 0, 0)
        );
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a, c], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            Vector3 cStored = c.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Vector3 input = new(40, 50, 60);

            bool previewed = editor.Player.PreviewGizmoHudValues(input.X, input.Y, input.Z);
            bool confirmed = editor.Player.ConfirmGizmoHudValues(input.X, input.Y, input.Z);

            Assert.Multiple(() =>
            {
                Assert.That(previewed, Is.True);
                Assert.That(confirmed, Is.True);
                Assert.That(b.Position.Value, Is.EqualTo(input));
                Assert.That(a.Position.Value, Is.EqualTo(aStored));
                Assert.That(c.Position.Value, Is.EqualTo(cStored));
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(c.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Confirming repeats the preview. The first item has nothing left to change then, but it still owns the shared
    // followed position, so a second item under a scaled group must not write its own, different value.
    [AvaloniaTest]
    public async Task Hud_confirm_keeps_the_value_the_first_item_gave_a_shared_followed_position()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        (Cube3D a, Cube3D c, Cube3D b, _) = AddTwoLinkedCubes(
            scene,
            new Vector3(-150, 0, 0),
            new Vector3(300, 0, 0),
            new Vector3(100, 0, 0)
        );
        var group = new Group3D { Scale = { Value = new Vector3(2, 2, 2) } };
        scene.Objects.Remove(c);
        group.Children.Add(c);
        scene.Objects.Add(group);
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a, c], primary: a);
            await PreparePreview(view, window);

            Vector3 start = b.Position.Value;
            Vector3 input = new(250, 0, 0);
            Assert.That(editor.Player.PreviewGizmoHudValues(input.X, input.Y, input.Z), Is.True);
            Vector3 previewed = b.Position.Value;
            editor.Player.ConfirmGizmoHudValues(input.X, input.Y, input.Z);

            Assert.Multiple(() =>
            {
                Assert.That(previewed, Is.Not.EqualTo(start));
                Assert.That(b.Position.Value, Is.EqualTo(previewed));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("Rotation")]
    [TestCase("Scale")]
    public async Task Rotate_or_scale_drag_of_a_linked_cube_moves_the_followed_property(string propertyName)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Vector3 aStored = propertyName == "Rotation" ? new Vector3(0, 0, 0) : new Vector3(2, 2, 2);
        Vector3 bValue = propertyName == "Rotation" ? new Vector3(10, 20, 30) : new Vector3(1, 1, 1);
        (Cube3D a, Cube3D b, string link) = AddLinkedCubes(scene, propertyName, aStored, bValue);
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(propertyName == "Rotation" ? GizmoMode.Rotate : GizmoMode.Scale);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            IExpressionProperty<Vector3> aProperty = Vector3Property(a, propertyName);
            IExpressionProperty<Vector3> bProperty = Vector3Property(b, propertyName);
            Vector3 bStart = bProperty.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point point = ProjectCubePoint(editor, scene, a, view, window);

            DragWithMoves(window, point, propertyName == "Rotation" ? new Vector(40, 25) : new Vector(0, 40));

            Assert.Multiple(() =>
            {
                Assert.That(bProperty.Value, Is.Not.EqualTo(bStart), $"Expected {propertyName} to change.");
                Assert.That(aProperty.Value, Is.EqualTo(aStored), "The source keeps its stored value.");
                Assert.That(aProperty.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(aProperty.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(bProperty.Value));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(bProperty.Value, Is.EqualTo(bStart));
                Assert.That(aProperty.Value, Is.EqualTo(aStored));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Translate_drag_of_a_cube_linked_to_an_animated_position_changes_the_key_frames()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var a = (Cube3D)scene.Objects.Single();
        var b = new Cube3D();
        scene.Objects.Add(b);
        var firstKey = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = new Vector3(-100, 0, 0) },
        };
        var secondKey = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = new Vector3(100, 0, 0) },
        };
        b.Position.SetKeyFrameAnimation(new KeyFrameAnimation<Vector3> { KeyFrames = { firstKey, secondKey } });
        a.Position.Value = new Vector3(-150, 0, 0);
        string link = PropertyPaths.GetPropertyCode(b, b.Position);
        a.Position.Expression = new StringExpression<Vector3>(link);
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.FromSeconds(1));
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            Vector3 before0 = firstKey.Value.Value;
            Vector3 before1 = secondKey.Value.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point point = ProjectCubePoint(editor, scene, a, view, window, new Vector3(60, 60, 0));

            DragWithMoves(window, point, new Vector(60, 0));

            Vector3 delta0 = firstKey.Value.Value - before0;
            Vector3 delta1 = secondKey.Value.Value - before1;
            var context = new EvaluationContext(clock.CurrentTime.Value);
            Assert.Multiple(() =>
            {
                Assert.That(delta0.Length(), Is.GreaterThan(1e-3f));
                Assert.That(delta1.Length(), Is.GreaterThan(1e-3f));
                Assert.That(Vector3.Distance(delta0, delta1), Is.LessThan(1e-3f));
                Assert.That(a.Position.Value, Is.EqualTo(aStored), "The source keeps its stored value.");
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(a.Position.Evaluate(context), Is.EqualTo(b.Position.Evaluate(context)));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(firstKey.Value.Value, Is.EqualTo(before0));
                Assert.That(secondKey.Value.Value, Is.EqualTo(before1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Translate_drag_of_a_cube_linked_to_a_removed_object_changes_nothing()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var a = (Cube3D)scene.Objects.Single();
        var b = new Cube3D { Position = { Value = new Vector3(120, 0, 0) } };
        scene.Objects.Add(b);
        a.Position.Value = new Vector3(-150, 0, 0);
        string link = PropertyPaths.GetPropertyCode(b, b.Position);
        a.Position.Expression = new StringExpression<Vector3>(link);
        scene.Objects.Remove(b);
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            Vector3 bStored = b.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point point = ProjectCubePoint(editor, scene, a, view, window, new Vector3(60, 60, 0));

            DragWithMoves(window, point, new Vector(60, 0));

            Assert.Multiple(() =>
            {
                Assert.That(scene.Objects, Has.Count.EqualTo(1));
                Assert.That(a.Position.Value, Is.EqualTo(aStored));
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(b.Position.Value, Is.EqualTo(bStored));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Translate_drag_of_a_cube_linked_to_a_locked_element_changes_nothing_and_shows_the_notice_once()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D sceneA = await Add3DScene(editor);
        Element elementA = editor.Scene.Children.Single();
        var a = (Cube3D)sceneA.Objects.Single();
        var sceneB = new Scene3D();
        sceneB.RenderWidth.Value = 640;
        sceneB.RenderHeight.Value = 480;
        var b = new Cube3D { Position = { Value = new Vector3(150, 0, 0) }, IsEnabled = { Value = false } };
        sceneB.Objects.Add(b);
        ElementAddResult added = await TestShell.AddElementAsync(
            editor,
            () => sceneB,
            MediaTime.Zero,
            MediaTime.FromSeconds(4),
            layer: 1
        );
        Element elementB = added.Elements.Single();
        a.Position.Value = new Vector3(-150, 0, 0);
        string link = PropertyPaths.GetPropertyCode(b, b.Position);
        a.Position.Expression = new StringExpression<Vector3>(link);
        elementB.IsLocked.Value = true;
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();
        HeadlessTestHelpers.Settle();

        var (view, window) = await OpenCameraPreviewAsync(editor, elementA);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(sceneA, [a], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            Vector3 bStored = b.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            using var notifications = new NotificationCapture(TestShell.Notifications);
            Point point = ProjectCubePoint(editor, sceneA, a, view, window, new Vector3(60, 60, 0));

            DragWithMoves(window, point, new Vector(60, 0));

            Assert.Multiple(() =>
            {
                Assert.That(b.Position.Value, Is.EqualTo(bStored));
                Assert.That(a.Position.Value, Is.EqualTo(aStored));
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo));
                Assert.That(
                    notifications.All.Select(notification =>
                        (notification.Type, notification.Title, notification.Message)
                    ),
                    Is.EqualTo(new[] { (NotificationType.Warning, Strings.Lock, Strings.LayerIsLocked) })
                );
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Translate_drag_of_two_cubes_sharing_a_followed_position_moves_it_once()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var a = (Cube3D)scene.Objects.Single();
        var b = new Cube3D();
        var c = new Cube3D();
        scene.Objects.Add(b);
        scene.Objects.Add(c);
        var firstKey = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = new Vector3(150, 0, 0) },
        };
        var secondKey = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = new Vector3(150, 0, 0) },
        };
        b.Position.SetKeyFrameAnimation(new KeyFrameAnimation<Vector3> { KeyFrames = { firstKey, secondKey } });
        a.Position.Value = new Vector3(-150, 0, 0);
        c.Position.Value = new Vector3(300, 0, 0);
        string link = PropertyPaths.GetPropertyCode(b, b.Position);
        a.Position.Expression = new StringExpression<Vector3>(link);
        c.Position.Expression = new StringExpression<Vector3>(link);
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.FromSeconds(1));
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);

            Point HandlePointFor(Cube3D primary)
            {
                Vector3 pivot = b.Position.Evaluate(new CompositionContext(clock.CurrentTime.Value));
                using var camera = (Camera3D.Resource)
                    scene.Camera.Value!.ToResource(new CompositionContext(clock.CurrentTime.Value));
                float aspect = scene.RenderWidth.Value / scene.RenderHeight.Value;
                float scale = GizmoHitTester.GetWorldScale(camera, pivot, aspect);
                return ProjectScenePoint(scene, pivot + Vector3.UnitX * (scale * 0.5f), view, window);
            }

            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);
            Point point = HandlePointFor(a);
            DragWithMoves(window, point, new Vector(60, 0));
            Assert.That(editor.Player.Selected3DObjects, Is.EqualTo(new[] { a }));
            Vector3 singleDelta = firstKey.Value.Value - new Vector3(150, 0, 0);
            Assert.That(
                singleDelta.Length(),
                Is.GreaterThan(1e-2f),
                "The single-object drag moved the followed position."
            );

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.That(firstKey.Value.Value, Is.EqualTo(new Vector3(150, 0, 0)));

            editor.Player.Set3DSelection(scene, [a, c], primary: a);
            await PreparePreview(view, window);
            point = HandlePointFor(a);
            int beforeUndo = editor.HistoryManager.UndoCount;
            DragWithMoves(window, point, new Vector(60, 0));
            Vector3 sharedDelta = firstKey.Value.Value - new Vector3(150, 0, 0);

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DObjects, Is.EqualTo(new[] { a, c }));
                Assert.That(
                    Vector3.Distance(sharedDelta, singleDelta),
                    Is.LessThan(1e-2f),
                    "The shared followed property moves once, not twice."
                );
                Assert.That(secondKey.Value.Value, Is.EqualTo(new Vector3(150, 0, 0) + sharedDelta));
                Assert.That(a.Position.Value, Is.EqualTo(new Vector3(-150, 0, 0)));
                Assert.That(c.Position.Value, Is.EqualTo(new Vector3(300, 0, 0)));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(firstKey.Value.Value, Is.EqualTo(new Vector3(150, 0, 0)));
                Assert.That(secondKey.Value.Value, Is.EqualTo(new Vector3(150, 0, 0)));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Translate_drag_of_a_light_linked_to_another_lights_position_moves_the_followed_light()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var source = new PointLight3D { Position = { Value = new Vector3(-150, 0, 0) } };
        var target = new PointLight3D { Position = { Value = new Vector3(150, 0, 0) } };
        scene.Lights.Add(source);
        scene.Lights.Add(target);
        string link = PropertyPaths.GetPropertyCode(target, target.Position);
        source.Position.Expression = new StringExpression<Vector3>(link);
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DLightSelection(scene, source);
            await PreparePreview(view, window);

            Vector3 sourceStored = source.Position.Value;
            Vector3 targetStart = target.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point marker = ProjectLightMarker(editor, scene, source, view, window);

            DragWithMoves(window, marker, new Vector(60, 20));

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DLight, Is.SameAs(source));
                Assert.That(target.Position.Value, Is.Not.EqualTo(targetStart));
                Assert.That(source.Position.Value, Is.EqualTo(sourceStored), "The source keeps its stored value.");
                Assert.That(source.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(target.Position.Value, Is.EqualTo(targetStart));
                Assert.That(source.Position.Value, Is.EqualTo(sourceStored));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Orbit_drag_of_a_camera_whose_target_links_to_an_input_moves_the_followed_property()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Camera3D camera = scene.Camera.Value!;
        SceneInput input = SceneInputOperations.Create(editor.Scene, [scene.Objects.Single().Position], MediaTime.Zero);
        SceneInputOperations.Link(input, [camera.Target]);
        var holder = (Cube3D)input.Holder.Value!;
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            await PreparePreview(view, window);

            Vector3 targetStored = camera.Target.Value;
            Vector3 holderStart = holder.Position.Value;
            string link = camera.Target.Expression?.ExpressionString ?? "";
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point point = PreviewCenter(view, window);

            DragWithMoves(window, point, new Vector(50, 25), MouseButton.Right);

            Assert.Multiple(() =>
            {
                Assert.That(holder.Position.Value, Is.Not.EqualTo(holderStart));
                Assert.That(camera.Target.Value, Is.EqualTo(targetStored), "The camera keeps its stored target.");
                Assert.That(camera.Target.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(link, Is.Not.Empty);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(holder.Position.Value, Is.EqualTo(holderStart));
                Assert.That(camera.Target.Value, Is.EqualTo(targetStored));
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static IExpressionProperty<Vector3> Vector3Property(Cube3D cube, string propertyName) =>
        propertyName switch
        {
            "Rotation" => cube.Rotation,
            "Scale" => cube.Scale,
            _ => cube.Position,
        };

    private static (Cube3D A, Cube3D B, string Link) AddLinkedCubes(
        Scene3D scene,
        string propertyName,
        Vector3 aStored,
        Vector3 bValue
    )
    {
        var a = (Cube3D)scene.Objects.Single();
        var b = new Cube3D();
        scene.Objects.Add(b);
        IExpressionProperty<Vector3> aProperty = Vector3Property(a, propertyName);
        IExpressionProperty<Vector3> bProperty = Vector3Property(b, propertyName);
        aProperty.Value = aStored;
        bProperty.Value = bValue;
        string link = PropertyPaths.GetPropertyCode(b, bProperty);
        aProperty.Expression = new StringExpression<Vector3>(link);
        return (a, b, link);
    }

    private static (Cube3D A, Cube3D C, Cube3D B, string Link) AddTwoLinkedCubes(
        Scene3D scene,
        Vector3 aStored,
        Vector3 cStored,
        Vector3 bValue
    )
    {
        var a = (Cube3D)scene.Objects.Single();
        var b = new Cube3D();
        var c = new Cube3D();
        scene.Objects.Add(b);
        scene.Objects.Add(c);
        a.Position.Value = aStored;
        c.Position.Value = cStored;
        b.Position.Value = bValue;
        string link = PropertyPaths.GetPropertyCode(b, b.Position);
        a.Position.Expression = new StringExpression<Vector3>(link);
        c.Position.Expression = new StringExpression<Vector3>(link);
        return (a, c, b, link);
    }

    private static Point ProjectCubePoint(
        EditViewModel editor,
        Scene3D scene,
        Object3D cube,
        PlayerView view,
        Window window,
        Vector3 offset = default
    )
    {
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        var context = new CompositionContext(clock.CurrentTime.Value);
        return ProjectScenePoint(scene, cube.Position.Evaluate(context) + offset, view, window);
    }

    private static void DragWithMoves(
        Window window,
        Point from,
        Vector offset,
        MouseButton button = MouseButton.Left,
        int moves = 5
    )
    {
        RawInputModifiers modifiers =
            button == MouseButton.Right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton;
        window.MouseDown(from, button);
        for (int i = 1; i <= moves; i++)
        {
            window.MouseMove(from + new Vector(offset.X * i / moves, offset.Y * i / moves), modifiers);
        }
        window.MouseUp(from + offset, button);
        HeadlessTestHelpers.Render();
    }
}
