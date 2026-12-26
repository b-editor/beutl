using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Editor.Services;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Bitmap = Beutl.Media.Bitmap;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    [TestCase("Camera")]
    [TestCase("Keys")]
    [TestCase("OrthographicPreview")]
    [TestCase("OrthographicWheel")]
    [TestCase("Translate")]
    [TestCase("Rotate")]
    [TestCase("Scale")]
    [TestCase("Light")]
    public async Task A_3D_viewport_drag_shows_the_new_picture_with_the_frame_cache_on(string drag)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        var light = new PointLight3D { Position = { Value = new Vector3(150, -150, -150) } };
        scene.Lights.Add(light);
        editor.HistoryManager.Commit("test setup");
        var (view, window) = await OpenCameraPreviewAsync(editor);
        Point point = default;
        bool overrideCamera = drag is "OrthographicPreview" or "OrthographicWheel";
        MouseButton button = drag is "Camera" or "Keys" or "OrthographicPreview" ? MouseButton.Right : MouseButton.Left;
        try
        {
            if (overrideCamera)
                Assert.That(editor.Player.ToggleOrthographicPreview(), Is.True);
            if (drag is "Translate" or "Rotate" or "Scale")
            {
                editor.Player.SelectGizmoMode(Enum.Parse<GizmoMode>(drag));
                editor.Player.Set3DSelection(scene, [cube], primary: cube);
            }
            else if (drag == "Light")
            {
                editor.Player.SelectGizmoMode(GizmoMode.Translate);
                scene.ShowLightMarkers.Value = true;
                editor.Player.Set3DLightSelection(scene, light);
            }

            editor.HistoryManager.Commit("test selection");
            point = drag switch
            {
                "Camera" or "Keys" or "OrthographicPreview" or "OrthographicWheel" => PreviewCenter(view, window),
                "Light" => ProjectLightMarker(editor, scene, light, view, window),
                _ => ProjectCubePoint(editor, scene, cube, view, window),
            };
            editor.FrameCacheManager.Value.IsEnabled = true;
            editor.FrameCacheManager.Value.Clear();
            editor.Player.QueuePreviewRender();
            byte[] before = await PreviewPixelsAsync(editor);
            int entries = editor.HistoryManager.UndoCount;
            RawInputModifiers held =
                button == MouseButton.Right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton;

            if (drag == "OrthographicWheel")
            {
                window.MouseWheel(point, new Vector(0, 1));
            }
            else if (drag == "Keys")
            {
                Vector3 position = scene.Camera.Value!.Position.Value;
                window.MouseDown(point, button);
                window.KeyPressQwerty(PhysicalKey.D, RawInputModifiers.None);
                await HeadlessTestHelpers.WaitUntilAsync(() => scene.Camera.Value!.Position.Value != position);
                window.KeyReleaseQwerty(PhysicalKey.D, RawInputModifiers.None);
            }
            else
            {
                window.MouseDown(point, button);
                for (int i = 1; i <= 3; i++)
                    window.MouseMove(point + new Vector(20 * i, 14 * i), held);
            }

            byte[] during = await PreviewPixelsAsync(editor);
            if (drag != "OrthographicWheel")
                window.MouseUp(point + new Vector(60, 42), button);
            byte[] released = await PreviewPixelsAsync(editor);
            bool recorded = editor.HistoryManager.UndoCount > entries;
            // An override camera's move is not recorded, so there is nothing to undo.
            byte[]? undone = null;
            if (recorded)
            {
                Assert.That(await editor.UndoAsync(), Is.True);
                undone = await PreviewPixelsAsync(editor);
                Assert.That(await editor.RedoAsync(), Is.True);
                await PreviewPixelsAsync(editor);
            }

            // What the frame looks like when nothing is cached.
            editor.FrameCacheManager.Value.Clear();
            editor.Player.QueuePreviewRender();
            byte[] uncached = await PreviewPixelsAsync(editor);

            Assert.Multiple(() =>
            {
                Assert.That(SamePicture(uncached, before), Is.False, "The drag must have changed the picture.");
                Assert.That(SamePicture(during, before), Is.False, "While the button is held.");
                Assert.That(SamePicture(released, uncached), Is.True, "After the release.");
                Assert.That(recorded, Is.EqualTo(!overrideCamera));
                if (recorded)
                    Assert.That(SamePicture(undone!, before), Is.True, "After the undo.");
            });
        }
        finally
        {
            if (drag != "OrthographicWheel")
                window.MouseUp(point, button);
            window.Close();
        }
    }

    // Undo during a 3D drag takes back what the drag wrote so far.
    [AvaloniaTest]
    [TestCase(MouseButton.Right)]
    [TestCase(MouseButton.Left)]
    public async Task Undo_during_a_3D_viewport_drag_brings_the_old_picture_back(MouseButton button)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        editor.HistoryManager.Commit("test setup");
        var (view, window) = await OpenCameraPreviewAsync(editor);
        Point point = default;
        try
        {
            if (button == MouseButton.Left)
            {
                editor.Player.SelectGizmoMode(GizmoMode.Translate);
                editor.Player.Set3DSelection(scene, [cube], primary: cube);
            }

            editor.HistoryManager.Commit("test selection");
            point =
                button == MouseButton.Right
                    ? PreviewCenter(view, window)
                    : ProjectCubePoint(editor, scene, cube, view, window);
            editor.FrameCacheManager.Value.IsEnabled = true;
            editor.FrameCacheManager.Value.Clear();
            editor.Player.QueuePreviewRender();
            byte[] before = await PreviewPixelsAsync(editor);
            RawInputModifiers held =
                button == MouseButton.Right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton;

            window.MouseDown(point, button);
            window.MouseMove(point + new Vector(60, 42), held);
            byte[] during = await PreviewPixelsAsync(editor);
            Assert.That(await editor.UndoAsync(), Is.True);
            byte[] undone = await PreviewPixelsAsync(editor);

            Assert.Multiple(() =>
            {
                Assert.That(SamePicture(during, before), Is.False, "The drag must have changed the picture.");
                Assert.That(SamePicture(undone, before), Is.True);
            });
        }
        finally
        {
            window.MouseUp(point, button);
            window.Close();
        }
    }

    // The preview camera, the gizmo and a typed preview are drawn into the frame but not recorded.
    [AvaloniaTest]
    [TestCase("OrthographicOn")]
    [TestCase("OrthographicOff")]
    [TestCase("ViewPreset")]
    [TestCase("SecondViewPreset")]
    [TestCase("FrameSelection")]
    [TestCase("Select")]
    [TestCase("Deselect")]
    [TestCase("SelectLight")]
    [TestCase("LeaveCameraTool")]
    [TestCase("HudPreview")]
    [TestCase("HudConfirm")]
    public async Task A_3D_viewport_action_shows_the_new_picture_with_the_frame_cache_on(string action)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        var light = new PointLight3D { Position = { Value = new Vector3(150, -150, -150) } };
        scene.Lights.Add(light);
        editor.HistoryManager.Commit("test setup");
        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            if (action is "OrthographicOff" or "FrameSelection")
                Assert.That(editor.Player.ToggleOrthographicPreview(), Is.True);
            else if (action == "SecondViewPreset")
                Assert.That(editor.Player.SetOrthographicViewPreset(Viewport3DViewPreset.Front), Is.True);
            if (action is "FrameSelection" or "Deselect" or "LeaveCameraTool" or "HudPreview" or "HudConfirm")
                editor.Player.Set3DSelection(scene, [cube], primary: cube);

            editor.HistoryManager.Commit("test selection");
            editor.FrameCacheManager.Value.IsEnabled = true;
            editor.FrameCacheManager.Value.Clear();
            editor.Player.QueuePreviewRender();
            byte[] before = await PreviewPixelsAsync(editor);

            switch (action)
            {
                case "OrthographicOn":
                case "OrthographicOff":
                    Assert.That(editor.Player.ToggleOrthographicPreview(), Is.True);
                    break;
                case "ViewPreset":
                case "SecondViewPreset":
                    Assert.That(editor.Player.SetOrthographicViewPreset(Viewport3DViewPreset.Top), Is.True);
                    break;
                case "FrameSelection":
                    Assert.That(editor.Player.FrameSelected3D(), Is.True);
                    break;
                case "Select":
                    editor.Player.Set3DSelection(scene, [cube], primary: cube);
                    break;
                case "Deselect":
                    editor.Player.Clear3DSelection();
                    break;
                case "SelectLight":
                    editor.Player.Set3DLightSelection(scene, light);
                    break;
                case "LeaveCameraTool":
                    editor.Player.SelectPreviewTool(PreviewTool.Move);
                    break;
                case "HudPreview":
                    Assert.That(editor.Player.PreviewGizmoHudValues(200, 100, 0), Is.True);
                    break;
                case "HudConfirm":
                    Assert.That(editor.Player.ConfirmGizmoHudValues(200, 100, 0), Is.True);
                    break;
            }

            byte[] after = await PreviewPixelsAsync(editor);
            editor.FrameCacheManager.Value.Clear();
            editor.Player.QueuePreviewRender();
            byte[] uncached = await PreviewPixelsAsync(editor);

            Assert.Multiple(() =>
            {
                Assert.That(SamePicture(uncached, before), Is.False, "The action must change the picture.");
                Assert.That(SamePicture(after, uncached), Is.True, "After the action.");
            });
        }
        finally
        {
            window.Close();
        }
    }

    // A cached frame is held in 8 bits and sRGB, so it does not match a fresh render byte for byte.
    private static bool SamePicture(byte[] left, byte[] right) =>
        left.Length == right.Length && !left.Where((value, i) => Math.Abs(value - right[i]) > 4).Any();

    private static async Task<byte[]> PreviewPixelsAsync(EditViewModel editor)
    {
        for (int i = 0; i < 3; i++)
        {
            HeadlessTestHelpers.Render();
            await RenderThread.Dispatcher.InvokeAsync(static () => { });
        }

        HeadlessTestHelpers.Render();
        using Ref<Bitmap> image = editor.Player.PreviewImage.Value!.Clone();
        using Bitmap pixels = image.Value.Convert(
            BitmapColorType.Bgra8888,
            BitmapAlphaType.Premul,
            BitmapColorSpace.Srgb
        );
        return pixels.GetPixelSpan<byte>().ToArray();
    }
}
