using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    public async Task Escape_or_Undo_gives_up_a_3D_viewport_drag(
        [Values("Camera", "Keys", "OrthographicPreview", "Translate", "TranslateKeyFrame", "Rotate", "Scale", "Light")]
            string drag,
        [Values("Escape", "Undo")] string end
    )
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var cube = (Cube3D)scene.Objects.Single();
        var light = new PointLight3D { Position = { Value = new Vector3(150, -150, -150) } };
        scene.Lights.Add(light);
        KeyFrame<Vector3>? key = null;
        if (drag == "TranslateKeyFrame")
        {
            key = new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.Zero } };
            cube.Position.SetKeyFrameAnimation(new KeyFrameAnimation<Vector3> { KeyFrames = { key } });
        }

        editor.HistoryManager.Commit("test setup");
        var (view, window) = await OpenCameraPreviewAsync(editor);
        bool fromRight = drag is "Camera" or "Keys" or "OrthographicPreview";
        MouseButton button = fromRight ? MouseButton.Right : MouseButton.Left;
        RawInputModifiers held = fromRight ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton;
        Point point = default;
        try
        {
            if (drag == "OrthographicPreview")
                Assert.That(editor.Player.ToggleOrthographicPreview(), Is.True);
            if (drag is "Translate" or "TranslateKeyFrame" or "Rotate" or "Scale")
            {
                editor.Player.SelectGizmoMode(
                    drag is "Rotate" or "Scale" ? Enum.Parse<GizmoMode>(drag) : GizmoMode.Translate
                );
                editor.Player.Set3DSelection(scene, [cube], primary: cube);
            }
            else if (drag == "Light")
            {
                editor.Player.SelectGizmoMode(GizmoMode.Translate);
                scene.ShowLightMarkers.Value = true;
                editor.Player.Set3DLightSelection(scene, light);
            }

            editor.HistoryManager.Commit("test selection");
            await PreparePreview(view, window);
            point = drag switch
            {
                "Camera" or "Keys" or "OrthographicPreview" => PreviewCenter(view, window),
                "Light" => ProjectLightMarker(editor, scene, light, view, window),
                _ => ProjectCubePoint(editor, scene, cube, view, window),
            };
            Vector3[] Values()
            {
                var camera = drag == "OrthographicPreview" ? scene.PreviewCameraOverride.Value! : scene.Camera.Value!;
                return
                [
                    camera.Position.Value,
                    camera.Target.Value,
                    key?.Value.Value ?? cube.Position.Value,
                    cube.Rotation.Value,
                    cube.Scale.Value,
                    light.Position.Value,
                ];
            }

            Vector3[] start = Values();
            int entries = editor.HistoryManager.UndoCount;

            window.MouseDown(point, button);
            if (drag == "Keys")
            {
                window.KeyPressQwerty(PhysicalKey.D, RawInputModifiers.None);
                await HeadlessTestHelpers.WaitUntilAsync(() => !Values().SequenceEqual(start));
            }
            else
            {
                window.MouseMove(point + new Vector(40, 25), held);
            }

            Assert.That(Values(), Is.Not.EqualTo(start), "The drag must have written.");
            if (end == "Escape")
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            else
                Assert.That(await editor.UndoAsync(), Is.True);
            HeadlessTestHelpers.Render();
            Vector3[] cancelled = Values();
            // The drag is over: the pointer moving on writes nothing, and the release records nothing.
            window.MouseMove(point + new Vector(80, 40), held);
            window.MouseUp(point + new Vector(80, 40), button);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(cancelled, Is.EqualTo(start), "When cancelled.");
                Assert.That(Values(), Is.EqualTo(start), "After the pointer moves on.");
                Assert.That(editor.HistoryManager.IsEditing, Is.False);
                Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(entries), "The earlier entries stay.");
            });
        }
        finally
        {
            window.KeyReleaseQwerty(PhysicalKey.D, RawInputModifiers.None);
            window.MouseUp(point, button);
            window.Close();
        }
    }
}
