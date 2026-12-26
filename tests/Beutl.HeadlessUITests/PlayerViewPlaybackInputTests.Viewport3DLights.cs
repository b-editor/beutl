using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    [TestCase("Point")]
    [TestCase("Directional")]
    public async Task ClickingALightMarker_SelectsTheLight_AndClearsTheSelectedObject(string kind)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var cube = (Cube3D)scene.Objects.Single();
        Light3D light =
            kind == "Point"
                ? new PointLight3D { Position = { Value = new Vector3(-180, 120, 0) } }
                : new DirectionalLight3D();
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DSelection(scene, [cube], primary: cube);
            await PreparePreview(view, window);

            Point point = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(scene.GizmoLight.Value, Is.EqualTo(light.Id.Value));
                Assert.That(scene.GizmoTarget.Value, Is.Null);
                Assert.That(editor.Player.Selected3DLight, Is.SameAs(light));
                Assert.That(editor.Player.Selected3DObjectCount.Value, Is.EqualTo(1));
                Assert.That(editor.Player.Selected3DObjectLabel.Value, Is.EqualTo(light.GetType().Name));
                Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task DraggingAPointLight_MovesPosition_UndoesAndSnaps()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new PointLight3D { Position = { Value = new Vector3(12, 0, 0) } };
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        EditorConfig config = editor.GetRequiredService<GlobalConfiguration>().EditorConfig;
        bool savedSnap = config.IsViewport3DSnapEnabled.Value;
        float savedStep = config.Viewport3DTranslateSnapStep.Value;
        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            Vector3 start = light.Position.Value;
            Point marker = ProjectLightMarker(editor, scene, light, view, window);

            window.MouseDown(marker, MouseButton.Left);
            window.MouseMove(marker + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(marker + new Vector(40, 0), MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(light.Position.Value, Is.Not.EqualTo(start));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
            });

            editor.HistoryManager.Undo();
            Assert.That(light.Position.Value, Is.EqualTo(start));

            editor.Player.Clear3DSelection();
            editor.Player.IsViewport3DSnapEnabled.Value = true;
            editor.Player.Viewport3DTranslateSnapStep.Value = 50f;
            await PreparePreview(view, window);
            marker = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(marker, MouseButton.Left);
            window.MouseMove(marker + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(marker + new Vector(40, 0), MouseButton.Left);

            float x = light.Position.Value.X;
            Assert.Multiple(() =>
            {
                Assert.That(x, Is.Not.EqualTo(start.X).Within(1f));
                Assert.That(MathF.Abs(x - (MathF.Round(x / 50f) * 50f)), Is.LessThan(1e-2f));
            });

            editor.HistoryManager.Undo();
            Assert.That(light.Position.Value, Is.EqualTo(start));
        }
        finally
        {
            config.IsViewport3DSnapEnabled.Value = savedSnap;
            config.Viewport3DTranslateSnapStep.Value = savedStep;
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("Point")]
    [TestCase("Directional")]
    public async Task DraggingALight_InSeveralMoves_EndsWhereOneMoveDoes(string kind)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Light3D light =
            kind == "Point"
                ? new PointLight3D { Position = { Value = new Vector3(-180, 120, 0) } }
                : new DirectionalLight3D();
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            Vector3 start = Value();
            Vector3 oneMove = await Drag(steps: 1);
            editor.HistoryManager.Undo();
            editor.Player.Clear3DSelection();
            Assert.That(Value(), Is.EqualTo(start));

            Vector3 severalMoves = await Drag(steps: 5);

            Assert.Multiple(() =>
            {
                Assert.That(Vector3.Distance(oneMove, start), Is.GreaterThan(1e-2f));
                Assert.That(Vector3.Distance(severalMoves, oneMove), Is.LessThan(1e-2f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }

        Vector3 Value() =>
            light is PointLight3D point ? point.Position.Value : ((DirectionalLight3D)light).Direction.Value;

        async Task<Vector3> Drag(int steps)
        {
            await PreparePreview(view, window);
            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            var offset = new Vector(50, 20);
            window.MouseDown(marker, MouseButton.Left);
            for (int i = 1; i <= steps; i++)
                window.MouseMove(marker + offset * i / steps, RawInputModifiers.LeftMouseButton);
            window.MouseUp(marker + offset, MouseButton.Left);
            return Value();
        }
    }

    [AvaloniaTest]
    [TestCase(GizmoMode.Translate)]
    [TestCase(GizmoMode.Rotate)]
    [TestCase(GizmoMode.Scale)]
    public async Task DirectionalLight_TurnsInEveryMode_AndKeepsDirectionLength(GizmoMode mode)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new DirectionalLight3D();
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(mode);
            editor.Player.Set3DLightSelection(scene, light);
            await PreparePreview(view, window);

            Vector3 startDirection = light.Direction.Value;
            float length = startDirection.Length();
            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(marker, MouseButton.Left);
            window.MouseMove(marker + new Vector(30, 20), RawInputModifiers.LeftMouseButton);
            window.MouseUp(marker + new Vector(30, 20), MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(scene.GizmoMode.Value, Is.EqualTo(GizmoMode.Rotate));
                Assert.That(Vector3.Distance(light.Direction.Value, startDirection), Is.GreaterThan(1e-3f));
                Assert.That(light.Direction.Value.Length(), Is.EqualTo(length).Within(1e-3f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(GizmoMode.Translate, true, false)]
    [TestCase(GizmoMode.Scale, true, false)]
    [TestCase(GizmoMode.Rotate, false, true)]
    public async Task SpotLight_EditsPositionOrDirectionDependingOnMode(GizmoMode mode, bool moves, bool turns)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new SpotLight3D
        {
            Position = { Value = new Vector3(-150, -150, 0) },
            Direction = { Value = new Vector3(0.5f, 1, 1) },
        };
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(mode);
            editor.Player.Set3DLightSelection(scene, light);
            await PreparePreview(view, window);

            Vector3 startPosition = light.Position.Value;
            Vector3 startDirection = light.Direction.Value;
            float length = startDirection.Length();
            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(marker, MouseButton.Left);
            window.MouseMove(marker + new Vector(30, 20), RawInputModifiers.LeftMouseButton);
            window.MouseUp(marker + new Vector(30, 20), MouseButton.Left);

            Assert.Multiple(() =>
            {
                if (moves)
                {
                    Assert.That(light.Position.Value, Is.Not.EqualTo(startPosition));
                    Assert.That(light.Direction.Value, Is.EqualTo(startDirection));
                }

                if (turns)
                {
                    Assert.That(light.Position.Value, Is.EqualTo(startPosition));
                    Assert.That(light.Direction.Value, Is.Not.EqualTo(startDirection));
                    Assert.That(light.Direction.Value.Length(), Is.EqualTo(length).Within(1e-3f));
                }

                Assert.That(
                    scene.GizmoMode.Value,
                    Is.EqualTo(mode == GizmoMode.Rotate ? GizmoMode.Rotate : GizmoMode.Translate)
                );
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AnimatedLightDrag_ChangesBothSurroundingKeyFrames()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new PointLight3D();
        var firstKey = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = new Vector3(0, 0, 0) },
        };
        var secondKey = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = new Vector3(200, 0, 0) },
        };
        var animation = new KeyFrameAnimation<Vector3> { KeyFrames = { firstKey, secondKey } };
        light.Position.SetKeyFrameAnimation(animation);
        scene.Lights.Add(light);
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.FromSeconds(1));
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            await PreparePreview(view, window);
            Vector3 before0 = firstKey.Value.Value;
            Vector3 before1 = secondKey.Value.Value;

            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(marker, MouseButton.Left);
            window.MouseMove(marker + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(marker + new Vector(40, 0), MouseButton.Left);

            Vector3 after0 = firstKey.Value.Value;
            Vector3 after1 = secondKey.Value.Value;
            Vector3 delta0 = after0 - before0;
            Vector3 delta1 = after1 - before1;
            Assert.Multiple(() =>
            {
                Assert.That(delta0.Length(), Is.GreaterThan(1e-3f));
                Assert.That(delta1.Length(), Is.GreaterThan(1e-3f));
                Assert.That(Vector3.Distance(delta0, delta1), Is.LessThan(1e-3f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
            });

            editor.HistoryManager.Undo();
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
    public async Task LosingThePointerDuringALightDrag_CommitsWhatWasDragged()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new PointLight3D { Position = { Value = new Vector3(-180, 120, 0) } };
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            Vector3 start = light.Position.Value;
            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(marker, MouseButton.Left);
            window.MouseMove(marker + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
            using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
            view.framePanel.RaiseEvent(new PointerCaptureLostEventArgs(view.framePanel, pointer));

            Assert.Multiple(() =>
            {
                Assert.That(light.Position.Value, Is.Not.EqualTo(start));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
                Assert.That(editor.Player.IsDragging3DGizmo, Is.False);
            });
            window.MouseUp(marker + new Vector(40, 0), MouseButton.Left);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task TurningALight_WhoseAnimatedDirectionPassesZero_AppliesTheTurnedDirection()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new DirectionalLight3D();
        light.Direction.SetKeyFrameAnimation(
            new KeyFrameAnimation<Vector3>
            {
                KeyFrames =
                {
                    new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = Vector3.UnitY } },
                    new KeyFrame<Vector3>
                    {
                        KeyTime = { Value = MediaTime.FromSeconds(2) },
                        Value = { Value = -Vector3.UnitY },
                    },
                },
            }
        );
        scene.Lights.Add(light);
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.FromSeconds(1));
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            Assert.That(Direction().Length(), Is.LessThan(1e-4f), "the control: the direction is zero at the playhead");
            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(marker, MouseButton.Left);
            window.MouseMove(marker + new Vector(20, 10), RawInputModifiers.LeftMouseButton);
            window.MouseMove(marker + new Vector(40, 20), RawInputModifiers.LeftMouseButton);
            window.MouseUp(marker + new Vector(40, 20), MouseButton.Left);

            Assert.That(Direction().Length(), Is.EqualTo(1f).Within(1e-3f));
        }
        finally
        {
            window.Close();
        }

        Vector3 Direction() => light.Direction.Evaluate(new CompositionContext(clock.CurrentTime.Value));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task FlowLight_CanBeDragged_UnlessItsElementLayerIsLocked(bool locked)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Element sceneElement = editor.Scene.Children.Single();
        PortalObject? portal = sceneElement.Objects.OfType<PortalObject>().FirstOrDefault();
        if (portal is null)
        {
            portal = new PortalObject();
            sceneElement.Objects.Insert(0, portal);
        }

        portal.Count.Value = 1;
        var light = new PointLight3D { Position = { Value = new Vector3(-180, 120, 0) } };
        ElementAddResult added = await TestShell.AddElementAsync(
            editor,
            () => light,
            MediaTime.Zero,
            MediaTime.FromSeconds(4),
            layer: 1
        );
        Assert.That(added.Elements, Has.Count.EqualTo(1));
        if (locked)
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsLocked = { Value = true } });
        }

        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor, sceneElement);
        try
        {
            await PreparePreview(view, window);
            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            Vector3 start = light.Position.Value;
            window.MouseDown(marker, MouseButton.Left);
            window.MouseMove(marker + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(marker + new Vector(40, 0), MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(scene.GizmoLight.Value, Is.EqualTo(light.Id.Value));
                Assert.That(editor.Player.Selected3DLight, Is.SameAs(light));
                if (locked)
                {
                    Assert.That(light.Position.Value, Is.EqualTo(start));
                    Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
                }
                else
                {
                    Assert.That(light.Position.Value, Is.Not.EqualTo(start));
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
                }
            });

            if (!locked)
            {
                editor.HistoryManager.Undo();
                Assert.That(light.Position.Value, Is.EqualTo(start));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task LightHud_EditsPositionAndDirection_RefusesZero_AndCommitsOnce()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var point = new PointLight3D { Position = { Value = new Vector3(10, 20, 30) } };
        var directional = new DirectionalLight3D();
        scene.Lights.Add(point);
        scene.Lights.Add(directional);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DLightSelection(scene, point);
            await PreparePreview(view, window);

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.GizmoHudX.Value, Is.EqualTo(10f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudY.Value, Is.EqualTo(20f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudZ.Value, Is.EqualTo(30f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudUnit.Value, Is.Empty);
            });

            Assert.That(editor.Player.ApplyGizmoHudValues(40, 50, 60), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(point.Position.Value, Is.EqualTo(new Vector3(40, 50, 60)));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
                Assert.That(editor.Player.GizmoHudX.Value, Is.EqualTo(40f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudY.Value, Is.EqualTo(50f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudZ.Value, Is.EqualTo(60f).Within(1e-3f));
            });

            editor.Player.Set3DLightSelection(scene, directional);
            await PreparePreview(view, window);
            Vector3Editor<float> hud = view.FindControl<Vector3Editor<float>>("gizmoHudEditor")!;
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.GizmoHudX.Value, Is.EqualTo(0.5f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudY.Value, Is.EqualTo(1f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudZ.Value, Is.EqualTo(1f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudUnit.Value, Is.Empty);
                Assert.That(hud.SmallChange, Is.EqualTo(0.01f).Within(1e-6f));
                Assert.That(hud.LargeChange, Is.EqualTo(0.1f).Within(1e-6f));
            });

            Vector3 oldDirection = directional.Direction.Value;
            int undoBefore = editor.HistoryManager.UndoCount;
            Assert.That(editor.Player.ApplyGizmoHudValues(0, 0, 0), Is.False);
            Assert.Multiple(() =>
            {
                Assert.That(directional.Direction.Value, Is.EqualTo(oldDirection));
                Assert.That(editor.Player.GizmoHudX.Value, Is.EqualTo(oldDirection.X).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudY.Value, Is.EqualTo(oldDirection.Y).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudZ.Value, Is.EqualTo(oldDirection.Z).Within(1e-3f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBefore));
            });

            Assert.That(editor.Player.PreviewGizmoHudValues(1, 2, 3), Is.True);
            Assert.That(editor.Player.PreviewGizmoHudValues(1.5f, 2.5f, 3.5f), Is.True);
            Assert.That(editor.Player.ConfirmGizmoHudValues(1.5f, 2.5f, 3.5f), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(directional.Direction.Value, Is.EqualTo(new Vector3(1.5f, 2.5f, 3.5f)));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBefore + 1));
                Assert.That(editor.Player.GizmoHudX.Value, Is.EqualTo(1.5f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudY.Value, Is.EqualTo(2.5f).Within(1e-3f));
                Assert.That(editor.Player.GizmoHudZ.Value, Is.EqualTo(3.5f).Within(1e-3f));
            });

            await PreparePreview(view, window);
            Capture(window, "viewport3d-light-hud");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ModifiedClicks_KeepLightAndObjectSelectionSingle()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var cube = (Cube3D)scene.Objects.Single();
        var light = new PointLight3D { Position = { Value = new Vector3(-180, 120, 0) } };
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            foreach (
                RawInputModifiers modifier in new[]
                {
                    RawInputModifiers.Shift,
                    RawInputModifiers.Control,
                    RawInputModifiers.Meta,
                }
            )
            {
                editor.Player.Set3DSelection(scene, [cube], primary: cube);
                await PreparePreview(view, window);
                Point marker = ProjectLightMarker(editor, scene, light, view, window);
                window.MouseDown(marker, MouseButton.Left, modifier);
                window.MouseUp(marker, MouseButton.Left, modifier);

                Assert.Multiple(() =>
                {
                    Assert.That(scene.GizmoLight.Value, Is.EqualTo(light.Id.Value), modifier.ToString());
                    Assert.That(scene.GizmoTarget.Value, Is.Null, modifier.ToString());
                    Assert.That(editor.Player.Selected3DLight, Is.SameAs(light), modifier.ToString());
                    Assert.That(editor.Player.Selected3DObjects, Is.Empty, modifier.ToString());
                });

                await PreparePreview(view, window);
                Point cubePoint = PreviewCenter(view, window);
                window.MouseDown(cubePoint, MouseButton.Left, modifier);
                window.MouseUp(cubePoint, MouseButton.Left, modifier);

                Assert.Multiple(() =>
                {
                    Assert.That(scene.GizmoTarget.Value, Is.EqualTo(cube.Id.Value), modifier.ToString());
                    Assert.That(scene.GizmoLight.Value, Is.Null, modifier.ToString());
                    Assert.That(editor.Player.Selected3DLight, Is.Null, modifier.ToString());
                    Assert.That(editor.Player.Selected3DObjects, Has.Count.EqualTo(1), modifier.ToString());
                });
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task EscapeClearsTheLight_AndLeavingCameraModeClearsLightEditorState()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new PointLight3D { Position = { Value = new Vector3(-180, 120, 0) } };
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DLightSelection(scene, light);
            await PreparePreview(view, window);
            Assert.That(scene.ShowLightMarkers.Value, Is.True);

            view.framePanel.Focus();
            HeadlessTestHelpers.Render();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(scene.GizmoLight.Value, Is.Null);
                Assert.That(scene.GizmoTarget.Value, Is.Null);
                Assert.That(scene.GizmoMode.Value, Is.EqualTo(GizmoMode.None));
                Assert.That(editor.Player.Selected3DLight, Is.Null);
                Assert.That(editor.Player.HasSelected3DObject.Value, Is.False);
            });

            editor.Player.Set3DLightSelection(scene, light);
            Assert.That(scene.GizmoMode.Value, Is.EqualTo(GizmoMode.Translate));
            editor.Player.SelectPreviewTool(PreviewTool.Move);

            Assert.Multiple(() =>
            {
                Assert.That(scene.ShowLightMarkers.Value, Is.False);
                Assert.That(scene.GizmoLight.Value, Is.Null);
                Assert.That(scene.GizmoTarget.Value, Is.Null);
                Assert.That(scene.GizmoMode.Value, Is.EqualTo(GizmoMode.None));
                Assert.That(editor.Player.Selected3DLight, Is.Null);
                Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task MarkerOverACube_SelectsTheLight()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new PointLight3D();
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            await PreparePreview(view, window);
            Point point = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(scene.GizmoLight.Value, Is.EqualTo(light.Id.Value));
                Assert.That(scene.GizmoTarget.Value, Is.Null);
                Assert.That(editor.Player.Selected3DLight, Is.SameAs(light));
                Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task GizmoHandleOverALightMarker_WinsOverTheMarker()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        using (
            var camera = (Camera3D.Resource)
                scene.Camera.Value!.ToResource(new CompositionContext(clock.CurrentTime.Value))
        )
        {
            float renderWidth = scene.RenderWidth.Value;
            float renderHeight = scene.RenderHeight.Value;
            float scale = GizmoHitTester.GetWorldScale(camera, Vector3.Zero, renderWidth / renderHeight);
            var light = new PointLight3D { Position = { Value = new Vector3(scale * 0.5f, 0, 0) } };
            scene.Lights.Add(light);
            editor.HistoryManager.Commit();
            editor.HistoryManager.Clear();

            var (view, window) = await OpenCameraPreviewAsync(editor);
            try
            {
                editor.Player.Set3DSelection(
                    scene,
                    [(Cube3D)scene.Objects.Single()],
                    primary: (Cube3D)scene.Objects.Single()
                );
                await PreparePreview(view, window);
                Point point = ProjectLightMarker(editor, scene, light, view, window);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);

                Assert.Multiple(() =>
                {
                    Assert.That(scene.GizmoTarget.Value, Is.EqualTo(((Cube3D)scene.Objects.Single()).Id.Value));
                    Assert.That(scene.GizmoLight.Value, Is.Null);
                    Assert.That(editor.Player.Selected3DLight, Is.Null);
                });
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaTest]
    public async Task FrameSelected_WithAPointLight_TargetsTheLight()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var light = new PointLight3D { Position = { Value = new Vector3(150, -80, 0) } };
        scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DLightSelection(scene, light);
            await PreparePreview(view, window);

            Assert.That(editor.Player.FrameSelected3D(), Is.True);
            Assert.That(Vector3.Distance(scene.Camera.Value!.Target.Value, light.Position.Value), Is.LessThan(1f));

            Assert.That(editor.Player.ToggleOrthographicPreview(), Is.True);
            Assert.That(editor.Player.SetOrthographicViewPreset(Viewport3DViewPreset.Top), Is.True);
            var ortho = (OrthographicCamera)scene.PreviewCameraOverride.Value!;
            Assert.That(Vector3.Distance(ortho.Target.Value, light.Position.Value), Is.LessThan(1f));
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<(PlayerView View, Window Window)> OpenCameraPreviewAsync(
        EditViewModel editor,
        Element? selectedElement = null
    )
    {
        editor.GetRequiredService<IEditorSelection>().Select(selectedElement ?? editor.Scene.Children.First());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };
        await PreparePreview(view, window);
        editor.Player.SelectPreviewTool(PreviewTool.Camera3D);
        await PreparePreview(view, window);
        return (view, window);
    }

    private static Point ProjectLightMarker(
        EditViewModel editor,
        Scene3D scene,
        Light3D light,
        PlayerView view,
        Window window
    )
    {
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        var context = new CompositionContext(clock.CurrentTime.Value);
        using var camera = (Camera3D.Resource)scene.Camera.Value!.ToResource(context);
        using var lightResource = (Light3D.Resource)light.ToResource(context);
        float aspect = scene.RenderWidth.Value / scene.RenderHeight.Value;
        List<LightMarker> markers = LightGizmo.CreateMarkers(camera, [lightResource], aspect);
        LightMarker marker = markers.Single(m => m.Light.GetOriginal()?.Id.Value == light.Id.Value);
        return ProjectScenePoint(scene, marker.Position, view, window);
    }

    private static Point ProjectScenePoint(Scene3D scene, Vector3 position, PlayerView view, Window window)
    {
        IEditorClock clock = view.DataContext is PlayerViewModel player
            ? player.EditViewModel.GetRequiredService<IEditorClock>()
            : throw new InvalidOperationException("The view has no player.");
        var context = new CompositionContext(clock.CurrentTime.Value);
        using var camera = (Camera3D.Resource)scene.Camera.Value!.ToResource(context);
        float renderWidth = scene.RenderWidth.Value;
        float renderHeight = scene.RenderHeight.Value;
        float aspect = renderWidth / renderHeight;
        Matrix4x4 viewProjection = camera.GetViewMatrix() * camera.GetProjectionMatrix(aspect);
        Vector4 clip = Vector4.Transform(new Vector4(position, 1f), viewProjection);
        float x = ((clip.X / clip.W) + 1f) * 0.5f * renderWidth;
        float y = (1f - (clip.Y / clip.W)) * 0.5f * renderHeight;
        Point imagePoint = new(x * view.image.Bounds.Width / renderWidth, y * view.image.Bounds.Height / renderHeight);
        return view.image.TranslatePoint(imagePoint, window)!.Value;
    }
}
