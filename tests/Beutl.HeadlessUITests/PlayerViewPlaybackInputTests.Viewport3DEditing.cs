using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Primitives;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Vector3 = System.Numerics.Vector3;

namespace Beutl.HeadlessUITests;

public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    public async Task MultiSelect_NumericHud_BatchTranslate_And_SingleUndo()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var cubeA = (Cube3D)scene.Objects.Single();
        cubeA.Position.Value = new Vector3(-100, 0, 0);
        var cubeB = new Cube3D { Position = { Value = new Vector3(100, 0, 0) } };
        scene.Objects.Add(cubeB);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };
        try
        {
            await PreparePreview(view, window);
            editor.Player.SelectPreviewTool(PreviewTool.Camera3D);

            editor.Player.Set3DSelection(scene, [cubeA, cubeB], primary: cubeB);

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DObjectCount.Value, Is.EqualTo(2));
                Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);
                Assert.That(scene.GizmoTargets.Value, Has.Length.EqualTo(2));
                Assert.That(editor.Player.GizmoHudX.Value, Is.EqualTo(0f).Within(1e-2f));
            });

            // Move shared pivot from (0, 0, 0) to (50, 25, -10).
            bool applied = editor.Player.ApplyGizmoHudValues(50f, 25f, -10f);
            await PreparePreview(view, window);
            Capture(window, "viewport3d-multiselect-hud");
            Assert.Multiple(() =>
            {
                Assert.That(applied, Is.True);
                Assert.That(cubeA.Position.Value, Is.EqualTo(new Vector3(-50, 25, -10)));
                Assert.That(cubeB.Position.Value, Is.EqualTo(new Vector3(150, 25, -10)));
                Assert.That(editor.Player.GizmoHudX.Value, Is.EqualTo(50f).Within(1e-2f));
                Assert.That(editor.Player.GizmoHudY.Value, Is.EqualTo(25f).Within(1e-2f));
                Assert.That(editor.Player.GizmoHudZ.Value, Is.EqualTo(-10f).Within(1e-2f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
            });

            // A single undo restores both objects together.
            editor.HistoryManager.Undo();
            Assert.Multiple(() =>
            {
                Assert.That(cubeA.Position.Value, Is.EqualTo(new Vector3(-100, 0, 0)));
                Assert.That(cubeB.Position.Value, Is.EqualTo(new Vector3(100, 0, 0)));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SelectionClickWithoutDrag_RecordsNoUndoHistory()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        editor.HistoryManager.Clear();
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };
        try
        {
            await PreparePreview(view, window);
            editor.Player.SelectPreviewTool(PreviewTool.Camera3D);
            Point point = PreviewCenter(view, window);

            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(scene.GizmoTarget.Value, Is.EqualTo(scene.Objects.Single().Id.Value));
                Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task FrameSelected_And_OrthographicOverride_PreservePerspectiveCamera()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var persp = (PerspectiveCamera)scene.Camera.Value!;
        persp.DepthOfField.Value = true;
        persp.FocusDistance.Value = 500f;
        persp.FieldOfView.Value = 45f;
        var cube = (Cube3D)scene.Objects.Single();
        cube.Position.Value = new Vector3(300, 150, 200);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };
        try
        {
            await PreparePreview(view, window);
            editor.Player.SelectPreviewTool(PreviewTool.Camera3D);
            editor.Player.Set3DSelection(scene, [cube], primary: cube);

            // Toggle into orthographic preview and switch to Top view preset.
            Assert.That(editor.Player.ToggleOrthographicPreview(), Is.True);
            Assert.That(scene.PreviewCameraOverride.Value, Is.InstanceOf<OrthographicCamera>());
            Assert.That(editor.Player.IsOrthographicPreview.Value, Is.True);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);

            Assert.That(editor.Player.SetOrthographicViewPreset(Viewport3DViewPreset.Top), Is.True);
            var ortho = (OrthographicCamera)scene.PreviewCameraOverride.Value!;
            await PreparePreview(view, window);
            Capture(window, "viewport3d-ortho-top");
            Assert.That(Vector3.Distance(ortho.Target.Value, cube.Position.Value), Is.LessThan(1f));
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);

            // Toggle back to perspective: original PerspectiveCamera & DoF settings are completely intact.
            Assert.That(editor.Player.ToggleOrthographicPreview(), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(scene.PreviewCameraOverride.Value, Is.Null);
                Assert.That(ReferenceEquals(scene.Camera.Value, persp), Is.True);
                Assert.That(persp.DepthOfField.Value, Is.True);
                Assert.That(persp.FocusDistance.Value, Is.EqualTo(500f));
                Assert.That(persp.FieldOfView.Value, Is.EqualTo(45f));
            });

            // Frame Selected on the perspective camera centers its Target on the cube.
            Assert.That(editor.Player.FrameSelected3D(), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(Vector3.Distance(persp.Target.Value, cube.Position.Value), Is.LessThan(1f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task GizmoSpaceToggle_And_GridSnapDrag_AlignToStep()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var cube = (Cube3D)scene.Objects.Single();
        cube.Position.Value = new Vector3(12f, 0f, 0f);
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());

        EditorConfig config = editor.GetRequiredService<GlobalConfiguration>().EditorConfig;
        bool savedSnap = config.IsViewport3DSnapEnabled.Value;
        float savedStep = config.Viewport3DTranslateSnapStep.Value;

        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };
        Point point = default;
        try
        {
            await PreparePreview(view, window);
            editor.Player.SelectPreviewTool(PreviewTool.Camera3D);
            editor.Player.Set3DSelection(scene, [cube], primary: cube);

            editor.Player.ToggleGizmoSpace();
            Assert.That(scene.GizmoSpace.Value, Is.EqualTo(GizmoSpace.Local));
            editor.Player.ToggleGizmoSpace();
            Assert.That(scene.GizmoSpace.Value, Is.EqualTo(GizmoSpace.World));

            // Clear selection so clicking the cube center begins a free screen-plane drag rather than hitting a vertical gizmo handle.
            editor.Player.Clear3DSelection();
            editor.Player.IsViewport3DSnapEnabled.Value = true;
            editor.Player.Viewport3DTranslateSnapStep.Value = 50f;
            point = PreviewCenter(view, window);

            window.MouseDown(point, MouseButton.Left);
            window.MouseMove(point + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(point + new Vector(40, 0), MouseButton.Left);

            // In World space with 50-unit grid snap, dragged X coordinate moves and lands on a multiple of 50.
            float x = cube.Position.Value.X;
            Assert.Multiple(() =>
            {
                Assert.That(x, Is.Not.EqualTo(12f).Within(1f), "Expected the cube to move during drag.");
                Assert.That(
                    MathF.Abs(x - MathF.Round(x / 50f) * 50f),
                    Is.LessThan(1e-2f),
                    $"Expected X={x} to align to 50-unit world grid."
                );
            });
        }
        finally
        {
            config.IsViewport3DSnapEnabled.Value = savedSnap;
            config.Viewport3DTranslateSnapStep.Value = savedStep;
            window.MouseUp(point, MouseButton.Left);
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task NumericHud_PreservesUneditedPrecision_OnBlurAndSingleAxisEdit()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var cube = (Cube3D)scene.Objects.Single();
        cube.Position.Value = new Vector3(12.3456f, 20f, 30.9876f);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };
        try
        {
            await PreparePreview(view, window);
            editor.Player.SelectPreviewTool(PreviewTool.Camera3D);
            editor.Player.Set3DSelection(scene, [cube], primary: cube);
            await PreparePreview(view, window);

            Vector3Editor<float> editorControl = view.FindControl<Vector3Editor<float>>("gizmoHudEditor")!;
            TextBox xBox = editorControl
                .GetVisualDescendants()
                .OfType<TextBox>()
                .First(static tb => tb.Name == "PART_InnerFirstTextBox");
            TextBox yBox = editorControl
                .GetVisualDescendants()
                .OfType<TextBox>()
                .First(static tb => tb.Name == "PART_InnerSecondTextBox");

            // Focus and blur X without editing: precision is preserved and no undo entry is created.
            xBox.Focus();
            yBox.Focus();
            Assert.Multiple(() =>
            {
                Assert.That(cube.Position.Value.X, Is.EqualTo(12.3456f).Within(1e-5f));
                Assert.That(cube.Position.Value.Z, Is.EqualTo(30.9876f).Within(1e-5f));
                Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            });

            // Edit only Y and press Enter: X and Z keep their full unrounded values.
            yBox.Text = "55";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Multiple(() =>
            {
                Assert.That(cube.Position.Value.X, Is.EqualTo(12.3456f).Within(1e-5f));
                Assert.That(cube.Position.Value.Y, Is.EqualTo(55f).Within(1e-5f));
                Assert.That(cube.Position.Value.Z, Is.EqualTo(30.9876f).Within(1e-5f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
            });

            // Undo refreshes the HUD so a subsequent edit on Z does not restore the undone Y value.
            editor.HistoryManager.Undo();
            TextBox zBox = editorControl
                .GetVisualDescendants()
                .OfType<TextBox>()
                .First(static tb => tb.Name == "PART_InnerThirdTextBox");
            zBox.Focus();
            zBox.Text = "77";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Multiple(() =>
            {
                Assert.That(cube.Position.Value.X, Is.EqualTo(12.3456f).Within(1e-5f));
                Assert.That(cube.Position.Value.Y, Is.EqualTo(20f).Within(1e-5f));
                Assert.That(cube.Position.Value.Z, Is.EqualTo(77f).Within(1e-5f));
            });
        }
        finally
        {
            window.Close();
        }
    }
}
