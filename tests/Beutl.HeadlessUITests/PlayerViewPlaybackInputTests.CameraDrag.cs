using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

using Microsoft.Extensions.DependencyInjection;

using Vector3 = System.Numerics.Vector3;

namespace Beutl.HeadlessUITests;

public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    public async Task Camera_drag_limits_overshoot()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var camera = scene.Camera.Value!;
        Vector3 home = camera.Target.Value;
        var start = new KeyFrame<Vector3> { Value = { Value = home } };
        var end = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = home },
            Easing = { Value = new SplineEasing(0.3f, 85, 0.6f, 1) },
        };
        var animation = new KeyFrameAnimation<Vector3> { KeyFrames = { start, end } };
        camera.Target.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("setup");
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        try
        {
            await PreparePreview(view, window);
            editor.Player.SelectPreviewTool(PreviewTool.Camera3D);
            Point point = PreviewCenter(view, window);
            Point to = point + new Vector(30, 6);
            window.MouseDown(point, MouseButton.Right);
            window.MouseMove(to, RawInputModifiers.RightMouseButton);
            window.MouseUp(to, MouseButton.Right);
            float distance = Vector3.Distance(home, start.Value.Value);
            Assert.That(distance, Is.Positive);
            float middle = Vector3.Distance(home, animation.Interpolate(MediaTime.FromSeconds(1)));
            TestContext.Out.WriteLine($"Middle: {middle}");
            Assert.That(middle, Is.LessThan(distance));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task Wheel_steps_of_one_entry_limit_overshoot_as_one_step_does()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var camera = scene.Camera.Value!;
        Vector3 home = camera.Target.Value;
        // One unit behind the target, so the part before the middle keyframe rises by one unit.
        Vector3 behind = home - Vector3.Normalize(home - camera.Position.Value);
        var original = new SplineEasing(0.3f, 85, 0.6f, 1);
        var middle = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = home },
            Easing = { Value = original },
        };
        camera.Target.SetKeyFrameAnimation(new KeyFrameAnimation<Vector3>
        {
            KeyFrames =
            {
                new KeyFrame<Vector3> { Value = { Value = behind } },
                middle,
                new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.FromSeconds(4) }, Value = { Value = home } },
            },
        });
        editor.HistoryManager.Commit("setup");
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(3));
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        TimeSpan pause = CameraWheelEdit.Pause;
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            Point point = PreviewCenter(view, window);
            CameraWheelEdit.Pause = TimeSpan.FromHours(1);

            window.MouseWheel(point, new Vector(0, 4));
            var atOnce = (SplineEasing)middle.Easing.Value;
            Vector3 moved = middle.Value.Value;
            editor.HistoryManager.Undo();
            Assert.That(middle.Easing.Value, Is.SameAs(original));

            for (int i = 0; i < 4; i++) window.MouseWheel(point, new Vector(0, 1));
            var inSteps = (SplineEasing)middle.Easing.Value;
            float rise = Vector3.Distance(behind, middle.Value.Value);
            TestContext.Out.WriteLine($"Y1: {atOnce.Y1} at once, {inSteps.Y1} in steps, rise {rise}");
            Assert.Multiple(() =>
            {
                Assert.That(Vector3.Distance(middle.Value.Value, moved), Is.LessThan(0.001f));
                Assert.That(inSteps.Y1, Is.EqualTo(atOnce.Y1).Within(0.0001f));
                // The curve reaches no further past the keyframes than the 84 units it did.
                Assert.That((inSteps.Y1 - 1) * rise, Is.LessThan(84.1f));
            });
            editor.HistoryManager.Undo();
            Assert.That(middle.Easing.Value, Is.SameAs(original));
            Assert.That(middle.Value.Value, Is.EqualTo(home));
        }
        finally
        {
            CameraWheelEdit.Pause = pause;
            window.Close();
        }
    }

    // A dolly moves the camera's position and target together. While the link of one of them leads nowhere, it moves the
    // other as before and leaves that one as it was.
    [AvaloniaTest]
    public async Task Wheel_dolly_leaves_the_end_of_a_camera_whose_link_leads_nowhere()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var camera = scene.Camera.Value!;
        // A link that leads nowhere gives the origin, so the camera looks at a point away from it: with either end there, the
        // two are still apart and the dolly has a direction.
        camera.Target.Value = new Vector3(0, 0, 500);
        editor.HistoryManager.Commit("setup");
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        TimeSpan pause = CameraWheelEdit.Pause;
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            Point point = PreviewCenter(view, window);
            // Only the undo below ends the entry of a step.
            CameraWheelEdit.Pause = TimeSpan.FromHours(1);

            foreach ((IExpressionProperty<Vector3> linked, IExpressionProperty<Vector3> other) in
                     new[] { (camera.Position, camera.Target), (camera.Target, camera.Position) })
            {
                Vector3 linkedStart = linked.Value, otherStart = other.Value;
                window.MouseWheel(point, new Vector(0, 1));
                Vector3 dolly = other.Value - otherStart;
                Assert.That(dolly.Length(), Is.Positive);
                editor.HistoryManager.Undo();

                linked.Expression = Expression.CreateReference<Vector3>(Guid.NewGuid(), "Position");
                string link = linked.Expression.ExpressionString;
                editor.HistoryManager.Commit("link");
                window.MouseWheel(point, new Vector(0, 1));
                Assert.Multiple(() =>
                {
                    Assert.That(other.Value - otherStart, Is.EqualTo(dolly));
                    Assert.That(linked.Value, Is.EqualTo(linkedStart));
                    Assert.That(linked.Expression?.ExpressionString, Is.EqualTo(link));
                });

                editor.HistoryManager.Undo();
                Assert.That(other.Value, Is.EqualTo(otherStart));
                editor.HistoryManager.Undo();
                Assert.That(linked.Expression, Is.Null);
            }
        }
        finally
        {
            CameraWheelEdit.Pause = pause;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Camera_drag_presents_a_frame_when_more_input_arrives_during_rendering()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var camera = scene.Camera.Value!;
        var cube = (Cube3D)scene.Objects.Single();
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        var renderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUpFrame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRender = new ManualResetEventSlim();
        int blockNextRender = 0;
        int framesPresented = 0;
        Point point = default;

        // The scene reconciles its camera before its objects, so this delays the render after it has read the first pose.
        cube.Width.Expression = new PreviewRenderProbe(cube.Width.Value, () =>
        {
            if (Interlocked.Exchange(ref blockNextRender, 0) == 1)
            {
                renderStarted.TrySetResult();
                releaseRender.Wait();
            }
        });

        byte[] PreviewPixels() => editor.Player.PreviewImage.Value!.Value.GetPixelSpan().ToArray();

        void OnPreviewInvalidated(object? sender, EventArgs e)
        {
            if (Interlocked.Increment(ref framesPresented) == 2)
                followUpFrame.TrySetResult(PreviewPixels());
        }

        try
        {
            await PreparePreview(view, window);
            editor.Player.SelectPreviewTool(PreviewTool.Camera3D);
            point = PreviewCenter(view, window);
            window.MouseDown(point, MouseButton.Right);
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            editor.Player.PreviewInvalidated += OnPreviewInvalidated;

            Vector3 originalTarget = camera.Target.Value;
            Volatile.Write(ref blockNextRender, 1);
            window.MouseMove(point + new Vector(16, 0), RawInputModifiers.RightMouseButton);
            await renderStarted.Task.WaitAsync(TestLimits.Hang);
            Vector3 firstTarget = camera.Target.Value;
            Assert.That(firstTarget, Is.Not.EqualTo(originalTarget));

            // This job runs after the in-flight render and ahead of any render for the following moves.
            var firstFrame = RenderThread.Dispatcher.InvokeAsync(() => (Volatile.Read(ref framesPresented), PreviewPixels()));
            window.MouseMove(point + new Vector(30, 6), RawInputModifiers.RightMouseButton);
            window.MouseMove(point + new Vector(46, 12), RawInputModifiers.RightMouseButton);
            Assert.That(camera.Target.Value, Is.Not.EqualTo(firstTarget));

            releaseRender.Set();
            var (firstCount, firstPixels) = await firstFrame.WaitAsync(TestLimits.Hang);
            Assert.That(firstCount, Is.EqualTo(1),
                "An edit arriving mid-render must not discard the frame being drawn.");
            byte[] followUpPixels = await followUpFrame.Task.WaitAsync(TestLimits.Hang);
            byte[] expectedPixels = await RenderThread.Dispatcher.InvokeAsync(() =>
            {
                SceneRenderer renderer = editor.Renderer.Value;
                renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.Zero));
                using var frame = renderer.Snapshot();
                return frame.GetPixelSpan().ToArray();
            }).WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(expectedPixels.AsSpan().SequenceEqual(firstPixels), Is.False,
                    "The fixture must show different images for the first and final camera poses.");
                Assert.That(followUpPixels.AsSpan().SequenceEqual(expectedPixels), Is.True,
                    "The follow-up preview must match the final camera pose while the button is held.");
            });
            HeadlessTestHelpers.Render();
            Capture(window, "3d-camera-drag");
        }
        finally
        {
            editor.Player.PreviewInvalidated -= OnPreviewInvalidated;
            releaseRender.Set();
            window.MouseUp(point, MouseButton.Right);
            await RenderThread.Dispatcher.InvokeAsync(static () => { }).WaitAsync(TestLimits.Hang);
            window.Close();
        }
    }

    // Render pixels the cube moves along world X and Y per frame pixel dragged right; one is 1080 / 480 world units.
    [AvaloniaTest]
    [TestCase(50f, 0f, 2f, 0f)]
    [TestCase(100f, 90f, 0f, -1f)]
    public async Task A_3D_drag_keeps_the_object_under_the_pointer_in_a_scaled_or_turned_scene(
        float scale, float rotation, float expectedX, float expectedY)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform(100, 100, scale));
        transform.Children.Add(new RotationTransform(rotation));
        scene.Transform.Value = transform;
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        Point point = default;
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            point = PreviewCenter(view, window);
            Vector3 start = cube.Position.Value;

            window.MouseDown(point, MouseButton.Left);
            window.MouseMove(point + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(point + new Vector(40, 0), MouseButton.Left);

            double oneToOneMove = 40 * 640 / view.image.Bounds.Width * (1080.0 / 480.0);
            Vector3 moved = cube.Position.Value - start;
            Assert.Multiple(() =>
            {
                Assert.That(moved.X, Is.EqualTo(expectedX * oneToOneMove).Within(0.5));
                Assert.That(moved.Y, Is.EqualTo(expectedY * oneToOneMove).Within(0.5));
            });
        }
        finally
        {
            window.MouseUp(point, MouseButton.Left);
            window.Close();
        }
    }

    private sealed class PreviewRenderProbe(float value, Action onRender) : IExpression<float>
    {
        public string ExpressionString => "Preview render probe";

        public float Evaluate(ExpressionContext context)
        {
            if (RenderThread.Dispatcher.CheckAccess()) onRender();
            return value;
        }

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }
    }
}
