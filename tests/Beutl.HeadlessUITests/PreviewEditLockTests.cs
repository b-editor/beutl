using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using BtlPoint = Beutl.Graphics.Point;
using Vector = Avalonia.Vector;
using Vector3 = System.Numerics.Vector3;

namespace Beutl.HeadlessUITests;

// A locked clip, a clip on a locked layer and a clip whose file recovery keeps take no edits from the preview (#4945):
// a press still selects, a drag changes nothing and adds no undo step, and the preview says why once.
[NonParallelizable]
[TestFixture]
public class PreviewEditLockTests
{
    public enum ReadOnlyKind
    {
        LockedClip,
        LockedLayer,
        RecoveryProtected,
    }

    [AvaloniaTest]
    public async Task A_transform_drag_leaves_a_read_only_clip_as_it_is(
        [Values] ReadOnlyKind kind,
        [Values] bool handle
    )
    {
        TestGpu.RequireAnyDevice();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("preview-lock-transform");
        var rect = new RectShape { Width = { Value = 200 }, Height = { Value = 100 } };
        await TestShell.AddElementAsync(editor, () => rect, MediaTime.Zero, MediaTime.FromSeconds(4));
        Element element = scene.Children.Single();
        MakeReadOnly(editor, element, kind);
        var selection = editor.GetRequiredService<IEditorSelection>();
        // A handle shows only on a selected clip; a press on the body is what selects it.
        selection.Select(handle ? element : null);
        var group = (TransformGroup)rect.Transform.Value!;
        int transforms = group.Children.Count;
        int undoCount = editor.HistoryManager.UndoCount;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        (PlayerView view, Window window) = await OpenPreview(editor, camera: false);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint from = handle
                ? BottomRight(overlay)
                : new AvaPoint(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);
            if (handle)
                Assert.That(overlay.HitTest(from), Is.EqualTo(TransformHandlesOverlay.HandleKind.BottomRight));

            Drag(view, window, from, from + new Vector(30, 20), MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(selection.SelectedObject.Value, Is.SameAs(element), "The press still selects the clip.");
                Assert.That(rect.Transform.Value, Is.SameAs(group));
                Assert.That(group.Children, Has.Count.EqualTo(transforms), "The drag adds no transform.");
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
                Assert.That(Shown(notifications), Is.EqualTo(new[] { Expected(kind) }));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_mesh_warp_drag_leaves_a_read_only_clip_as_it_is([Values] ReadOnlyKind kind)
    {
        TestGpu.RequireAnyDevice();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "preview-lock-mesh-warp",
            frameRate: 24
        );
        var effect = new MeshWarp { Rows = { Value = 2 }, Columns = { Value = 2 } };
        var shape = new RectShape { Width = { Value = 320 }, Height = { Value = 240 } };
        ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(effect);
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(4));
        MakeReadOnly(editor, scene.Children.Single(), kind);
        editor.GetRequiredService<IEditorSelection>().Select(effect);
        MeshWarpGrid before = effect.Mesh.Value;
        int undoCount = editor.HistoryManager.UndoCount;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        (PlayerView view, Window window) = await OpenPreview(editor, camera: false);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            BtlPoint center = overlay.UserMatrix.Transform(new BtlPoint(160, 120));
            AvaPoint from = overlay.Viewport!.ToPreview(new AvaPoint(center.X, center.Y));
            Assert.That(
                overlay.HitTestEditingHandle(from)?.Handle.Id,
                Is.EqualTo("4"),
                "The press lands on the middle point."
            );

            Drag(view, window, from, from + new Vector(40, -30), MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(effect.Mesh.Value, Is.EqualTo(before));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
                Assert.That(Shown(notifications), Is.EqualTo(new[] { Expected(kind) }));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // One notice covers the refused gizmo drag, orbit, movement key and wheel step.
    [AvaloniaTest]
    public async Task Camera_mode_leaves_a_read_only_3D_scene_as_it_is([Values] ReadOnlyKind kind)
    {
        (EditViewModel editor, Scene3D scene3D, Cube3D cube) = await Open3DScene(kind);
        var camera = scene3D.Camera.Value!;
        Vector3 cubePosition = cube.Position.Value;
        Vector3 cameraPosition = camera.Position.Value;
        Vector3 cameraTarget = camera.Target.Value;
        int undoCount = editor.HistoryManager.UndoCount;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        (PlayerView view, Window window) = await OpenPreview(editor, camera: true);
        try
        {
            var center = new AvaPoint(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);
            AvaPoint point = view.image.TranslatePoint(center, window)!.Value;

            Drag(view, window, center, center + new Vector(40, 0), MouseButton.Left);
            Guid? picked = scene3D.GizmoTarget.Value;
            Drag(view, window, center, center + new Vector(30, 10), MouseButton.Right);
            window.MouseDown(point, MouseButton.Right);
            window.KeyPressQwerty(PhysicalKey.W, RawInputModifiers.RightMouseButton);
            for (int i = 0; i < 8; i++)
            {
                await Task.Delay(25);
                HeadlessTestHelpers.Settle();
            }

            window.KeyReleaseQwerty(PhysicalKey.W, RawInputModifiers.RightMouseButton);
            window.MouseUp(point, MouseButton.Right);
            window.MouseWheel(point, new Vector(0, 1));

            Assert.Multiple(() =>
            {
                Assert.That(picked, Is.EqualTo(cube.Id.Value), "The press still picks the object.");
                Assert.That(cube.Position.Value, Is.EqualTo(cubePosition));
                Assert.That(camera.Position.Value, Is.EqualTo(cameraPosition));
                Assert.That(camera.Target.Value, Is.EqualTo(cameraTarget));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
                Assert.That(Shown(notifications), Is.EqualTo(new[] { Expected(kind) }));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Keys that do not move the camera keep their old handling during an orbit and say nothing.
    [AvaloniaTest]
    public async Task Only_a_movement_key_says_a_read_only_3D_scene_is_locked()
    {
        (EditViewModel editor, Scene3D scene3D, _) = await Open3DScene(ReadOnlyKind.LockedClip);
        var camera = scene3D.Camera.Value!;
        Vector3 cameraPosition = camera.Position.Value;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        (PlayerView view, Window window) = await OpenPreview(editor, camera: true);
        try
        {
            AvaPoint point = view
                .image.TranslatePoint(new AvaPoint(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2), window)!
                .Value;
            window.MouseDown(point, MouseButton.Right);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.RightMouseButton);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.RightMouseButton);
            (NotificationType, string, string)[] afterEnter = Shown(notifications);
            window.KeyPressQwerty(PhysicalKey.W, RawInputModifiers.RightMouseButton);
            window.KeyReleaseQwerty(PhysicalKey.W, RawInputModifiers.RightMouseButton);
            window.MouseUp(point, MouseButton.Right);

            Assert.Multiple(() =>
            {
                Assert.That(afterEnter, Is.Empty);
                Assert.That(Shown(notifications), Is.EqualTo(new[] { Expected(ReadOnlyKind.LockedClip) }));
                Assert.That(camera.Position.Value, Is.EqualTo(cameraPosition));
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<(EditViewModel Editor, Scene3D Scene3D, Cube3D Cube)> Open3DScene(ReadOnlyKind kind)
    {
        TestGpu.RequireAnyDevice();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("preview-lock-3d");
        var scene3D = new Scene3D { RenderWidth = { Value = 640 }, RenderHeight = { Value = 480 } };
        var cube = new Cube3D();
        scene3D.Objects.Add(cube);
        await TestShell.AddElementAsync(editor, () => scene3D, MediaTime.Zero, MediaTime.FromSeconds(4));
        Element element = scene.Children.Single();
        MakeReadOnly(editor, element, kind);
        editor.GetRequiredService<IEditorSelection>().Select(element);
        return (editor, scene3D, cube);
    }

    private static void MakeReadOnly(EditViewModel editor, Element element, ReadOnlyKind kind)
    {
        switch (kind)
        {
            case ReadOnlyKind.LockedClip:
                element.IsLocked.Value = true;
                break;
            case ReadOnlyKind.LockedLayer:
                editor.Scene.Layers.Add(
                    new TimelineLayer { ZIndex = { Value = element.ZIndex.Value }, IsLocked = { Value = true } }
                );
                break;
            default:
                element.SuppressedStorageSource = new SuppressedStorageSource(
                    [],
                    element.Uri ?? new Uri(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.belm"))
                );
                break;
        }

        editor.HistoryManager.Commit();
        Assert.That(ElementEditability.IsEditable(element), Is.False);
    }

    private static (NotificationType, string, string) Expected(ReadOnlyKind kind) =>
        kind == ReadOnlyKind.RecoveryProtected
            ? (
                NotificationType.Warning,
                MessageStrings.RecoveryProtectedElementsTitle,
                MessageStrings.RecoveryProtectedElementToolTip
            )
            : (NotificationType.Warning, Strings.Lock, Strings.LayerIsLocked);

    private static (NotificationType, string, string)[] Shown(NotificationCapture notifications) =>
        [.. notifications.All.Select(notification => (notification.Type, notification.Title, notification.Message))];

    private static async Task<(PlayerView View, Window Window)> OpenPreview(EditViewModel editor, bool camera)
    {
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 640,
        };
        window.Show();
        HeadlessTestHelpers.Render();
        editor.Player.IsMoveMode.Value = !camera;
        editor.Player.IsCameraMode.Value = camera;
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (editor.Player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult()))
        {
            editor.Player.QueuePreviewRender();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        HeadlessTestHelpers.Render(3);
        Assert.That(view.image.Bounds.Width, Is.GreaterThan(0));
        return (view, window);
    }

    // The corner the overlay draws third, in the preview image's coordinates.
    private static AvaPoint BottomRight(TransformHandlesOverlay overlay)
    {
        BtlPoint corner = overlay.UserMatrix.Transform(overlay.LocalBounds.BottomRight);
        return new AvaPoint(corner.X * overlay.FrameScale, corner.Y * overlay.FrameScale);
    }

    private static void Drag(PlayerView view, Window window, AvaPoint from, AvaPoint to, MouseButton button)
    {
        RawInputModifiers held =
            button == MouseButton.Right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton;
        AvaPoint start = view.image.TranslatePoint(from, window)!.Value;
        AvaPoint end = view.image.TranslatePoint(to, window)!.Value;
        window.MouseDown(start, button);
        window.MouseMove(start + (end - start) / 2, held);
        window.MouseMove(end, held);
        window.MouseUp(end, button);
        HeadlessTestHelpers.Render();
    }
}
