using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PathEditorTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using BtlPoint = Beutl.Graphics.Point;
using Vector3 = System.Numerics.Vector3;

namespace Beutl.HeadlessUITests;

[NonParallelizable]
[TestFixture]
public sealed class PreviewFrameToolTests
{
    private static async Task WaitForFrameRateChangeAsync(PlayerViewModel player)
    {
        // The scene's rate subscription hands its pause to the UI dispatcher; settle it first so the wait does not
        // finish before that pause has started.
        HeadlessTestHelpers.Settle();
        await HeadlessTestHelpers.WaitUntilAsync(() => !player.IsPlaybackActive);
    }

    [AvaloniaTest]
    public async Task PathEditorFollowsTheDisplayedFrameAcrossACut()
    {
        TestGpu.RequireAnyDevice();
        using var fixture = await PathEditorInteractionTests.Fixture.Create();
        EditViewModel editor = fixture.Editor;
        Scene scene = editor.Scene;
        var clock = editor.GetRequiredService<IEditorClock>();
        Element path = scene.Children.Single();
        fixture.ShowPathInPreview();
        var view = new PlayerView { DataContext = editor.Player };
        fixture.Window.Content = view;
        HeadlessTestHelpers.Render(3);
        try
        {
            using var assertions = Assert.EnterMultipleScope();
            foreach (Rational rate in new[] { new Rational(24), new Rational(30000, 1001) })
            {
                scene.FrameRate.Value = rate;
                await WaitForFrameRateChangeAsync(editor.Player);
                MediaTime cut = MediaTime.FromFrames(3, rate);
                path.Start.Value = cut;
                path.Length.Value = cut;
                foreach (var (raw, displayed) in Samples(rate))
                {
                    clock.Seek(displayed);
                    bool expected = editor.Player.PathEditor.IsVisible.Value;
                    clock.Seek(raw);
                    if (raw.Flicks == cut.Flicks - MediaTime.FromFrames(1, rate).Flicks / 2
                        && rate == new Rational(24)
                        && Environment.GetEnvironmentVariable("BEUTL_PLAYER_INPUT_CAPTURE") is { Length: > 0 } directory)
                    {
                        HeadlessTestHelpers.Render(3);
                        using var bitmap = fixture.Window.CaptureRenderedFrame()!;
                        bitmap.Save(Path.Combine(directory, "path-preview.png"), PngBitmapEncoderOptions.Default);
                    }
                    Assert.That(editor.Player.PathEditor.IsVisible.Value, Is.EqualTo(expected), $"Path {rate} {raw.Flicks}");
                    Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw));
                }
            }
        }
        finally
        {
            view.DataContext = null;
            editor.Player.PathEditor.FigureContext.Value = null;
        }
    }

    [AvaloniaTest]
    public async Task PathEditorOpensTheFigureAtItsDisplayedPosition()
    {
        using var fixture = await PathEditorInteractionTests.Fixture.Create();
        EditViewModel editor = fixture.Editor;
        var clock = editor.GetRequiredService<IEditorClock>();
        var shape = editor.Scene.Children.Single().Objects.OfType<GeometryShape>().Single();
        var translation = new TranslateTransform();
        shape.Transform.Value = translation;
        Rational rate = editor.Player.GetFrameRate();
        MediaTime cut = MediaTime.FromFrames(3, rate);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = new MediaTime(cut.Flicks - 1) }, Value = { Value = -300 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = cut }, Value = { Value = 0 } });
        translation.X.SetKeyFrameAnimation(animation);

        clock.Seek(cut);
        var path = fixture.ShowPathInPreview();
        var geometry = path.Context.Value!;
        Mock.Get(geometry).Setup(g => g.FindPathFigureContext(fixture.Figure)).Returns(fixture.Model.FigureContext.Value);
        // Inside the triangle formed by the three segments in the fixture.
        var point = path.AvaMatrix.Value.Transform(new Avalonia.Point(180, 120));
        foreach (MediaTime time in new[] { cut, new MediaTime(cut.Flicks - 2) })
        {
            path.FigureContext.Value = null;
            clock.Seek(time);
            path.StartEdit(shape, geometry, point);
            Assert.That(path.PathFigure.Value, Is.SameAs(fixture.Figure), $"Figure at {time.Flicks}");
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(time));
        }
    }

    [AvaloniaTest]
    public async Task CameraAndProxyFollowTheDisplayedFrame()
    {
        using var fixture = await PathEditorInteractionTests.Fixture.Create();
        EditViewModel editor = fixture.Editor;
        Scene scene = editor.Scene;
        var clock = editor.GetRequiredService<IEditorClock>();
        Element outgoing = scene.Children.Single();
        outgoing.AddObject(new Scene3D());
        var incoming = new Element();
        incoming.AddObject(new Scene3D());
        scene.Children.Add(incoming);
        using var assertions = Assert.EnterMultipleScope();
        foreach (Rational rate in new[] { new Rational(24), new Rational(30000, 1001) })
        {
            scene.FrameRate.Value = rate;
            await WaitForFrameRateChangeAsync(editor.Player);
            MediaTime cut = MediaTime.FromFrames(3, rate);
            outgoing.Length.Value = incoming.Start.Value = incoming.Length.Value = cut;
            foreach (var (raw, displayed) in Samples(rate))
            {
                clock.Seek(displayed);
                var camera = editor.Player.ResolveActiveScene3D();
                bool first = editor.ProxyChangeAffectsPreview([outgoing.Range]);
                bool second = editor.ProxyChangeAffectsPreview([incoming.Range]);
                clock.Seek(raw);
                string label = $"{rate} {raw.Flicks}";
                Assert.That(editor.Player.ResolveActiveScene3D(), Is.SameAs(camera), $"Camera {label}");
                Assert.That(editor.ProxyChangeAffectsPreview([outgoing.Range]), Is.EqualTo(first), $"Outgoing proxy {label}");
                Assert.That(editor.ProxyChangeAffectsPreview([incoming.Range]), Is.EqualTo(second), $"Incoming proxy {label}");
                Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw));
            }
        }
    }

    [AvaloniaTest]
    public async Task EffectDropHitsAndSelectsTheDisplayedElement()
    {
        TestGpu.RequireAnyDevice();
        using var fixture = await PathEditorInteractionTests.Fixture.Create();
        EditViewModel editor = fixture.Editor;
        Scene scene = editor.Scene;
        var clock = editor.GetRequiredService<IEditorClock>();
        Element outgoing = scene.Children.Single();
        var hidden = new Element { IsEnabled = { Value = false }, Length = { Value = MediaTime.FromSeconds(1) } };
        hidden.AddObject(Rectangle());
        scene.Children.Insert(0, hidden);
        outgoing.AddObject(Rectangle());
        var incoming = new Element();
        incoming.AddObject(Rectangle());
        scene.Children.Add(incoming);
        var point = new Beutl.Graphics.Point(scene.FrameSize.Value.Width / 2f, scene.FrameSize.Value.Height / 2f);
        using var assertions = Assert.EnterMultipleScope();
        foreach (Rational rate in new[] { new Rational(24), new Rational(30000, 1001) })
        {
            scene.FrameRate.Value = rate;
            await WaitForFrameRateChangeAsync(editor.Player);
            MediaTime cut = MediaTime.FromFrames(3, rate);
            outgoing.Length.Value = incoming.Start.Value = incoming.Length.Value = cut;
            foreach (var (raw, displayed) in Samples(rate))
            {
                clock.Seek(displayed);
                var expected = await PlayerView.HitTestEffectDropAsync(editor, scene, point);
                clock.Seek(raw);
                var actual = await PlayerView.HitTestEffectDropAsync(editor, scene, point);
                Assert.That(expected.Element, Is.SameAs(displayed < cut ? outgoing : incoming));
                Assert.That(actual, Is.EqualTo(expected), $"Effect drop {rate} {raw.Flicks}");
                Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw));
            }
        }

        static RectShape Rectangle() => new()
        {
            Width = { Value = 100 },
            Height = { Value = 100 },
            Fill = { Value = new SolidColorBrush(Colors.Red) },
        };
    }

    [AvaloniaTest]
    public async Task CameraWheelUpdatesTheDisplayedScene()
    {
        TestGpu.RequireAnyDevice();
        using var fixture = await PathEditorInteractionTests.Fixture.Create();
        EditViewModel editor = fixture.Editor;
        Scene scene = editor.Scene;
        var clock = editor.GetRequiredService<IEditorClock>();
        var rate = new Rational(30000, 1001);
        scene.FrameRate.Value = rate;
        await WaitForFrameRateChangeAsync(editor.Player);
        MediaTime cut = MediaTime.FromFrames(3, rate);
        Element outgoing = scene.Children.Single();
        outgoing.Length.Value = cut;
        var first = new Scene3D();
        var second = new Scene3D();
        outgoing.AddObject(first);
        var incoming = new Element { Start = { Value = cut }, Length = { Value = cut } };
        incoming.AddObject(second);
        scene.Children.Add(incoming);
        editor.HistoryManager.Commit();
        var view = new PlayerView { DataContext = editor.Player };
        fixture.Window.Content = view;
        try
        {
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            HeadlessTestHelpers.Render(3);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return view.ViewportTransform is not null;
            });
            var center = view.image.TranslatePoint(new Avalonia.Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2), fixture.Window)!.Value;
            using var assertions = Assert.EnterMultipleScope();
            foreach (var (raw, displayed) in Samples(rate))
            {
                foreach (MediaTime time in new[] { displayed, raw })
                {
                    clock.Seek(time);
                    HeadlessTestHelpers.Render(3);
                    var a = first.Camera.Value!.Position.Value;
                    var b = second.Camera.Value!.Position.Value;
                    fixture.Window.MouseWheel(center, new Avalonia.Vector(0, 1));
                    Assert.That(first.Camera.Value.Position.Value != a, Is.EqualTo(displayed < cut), $"First camera {time.Flicks}");
                    Assert.That(second.Camera.Value.Position.Value != b, Is.EqualTo(displayed == cut), $"Second camera {time.Flicks}");
                    Assert.That(clock.CurrentTime.Value, Is.EqualTo(time));
                }
            }
        }
        finally
        {
            view.DataContext = null;
        }
    }


    [AvaloniaTest]
    public async Task AnimatedPathPointsHandlesAndPenFollowThePreview()
    {
        var figure = new PathFigure();
        var start = new LineSegment(60, 40);
        var curve = new QuadraticBezierSegment(new(160, 140), new(260, 40));
        figure.Segments.Add(start);
        figure.Segments.Add(curve);
        using var fixture = await PathEditorInteractionTests.Fixture.Create(pathFigure: figure);
        EditViewModel editor = fixture.Editor;
        var clock = editor.GetRequiredService<IEditorClock>();
        var transform = new TranslateTransform();
        editor.Scene.Children.Single().Objects.OfType<GeometryShape>().Single().Transform.Value = transform;
        fixture.Window.Height = 560;
        var overlay = fixture.UsePreviewOverlay();
        overlay.Tool = PathEditorTool.Pen;
        var canvas = overlay.FindControl<Canvas>("canvas")!;
        var outline = overlay.FindControl<PathGeometryControl>("view")!;
        var points = canvas.Children.OfType<Thumb>().ToArray();
        Assert.That(points, Has.Length.EqualTo(3));
        foreach (Rational rate in new[] { new Rational(24), new Rational(30000, 1001) })
        {
            editor.Scene.FrameRate.Value = rate;
            await WaitForFrameRateChangeAsync(editor.Player);
            start.GetEndPoint().SetKeyFrameAnimation(Motion(rate, new BtlPoint(60, 40), new BtlPoint(60, 120)));
            curve.ControlPoint.SetKeyFrameAnimation(Motion(rate, new BtlPoint(160, 140), new BtlPoint(160, 220)));
            transform.X.SetKeyFrameAnimation(Motion(rate, 0f, 30f));
            editor.HistoryManager.Commit();
            foreach (var (raw, displayed) in Samples(rate))
            {
                string label = $"{rate} at {raw.Flicks}";
                var expected = Sample(displayed);
                var actual = Sample(raw);
                Assert.That(expected.Count, Is.EqualTo(2), label);
                Assert.Multiple(() =>
                {
                    Assert.That(actual.Points, Is.EqualTo(expected.Points), label);
                    Assert.That(actual.Handles, Is.EqualTo(expected.Handles), label);
                    Assert.That(actual.Points, Is.EquivalentTo(actual.Handles), label);
                    Assert.That(actual.Count, Is.EqualTo(expected.Count), label);
                    Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), label);
                });
            }
        }

        (Point[] Points, Point[] Handles, int Count) Sample(MediaTime time)
        {
            clock.Seek(time);
            editor.Player.PathEditor.SelectedOperation.Value = curve;
            RenderThreadDrain.DrainEvaluations();
            overlay.Refresh();
            HeadlessTestHelpers.Render();
            var handles = new List<Point>();
            Assert.That(outline.GeometryResource!.Value.Read(geometry =>
            {
                var segments = geometry.Figures[0].Segments;
                var quadratic = (QuadraticBezierSegment.Resource)segments[1];
                foreach (var point in new[] { segments[0].GetEndPoint()!.Value, quadratic.ControlPoint, quadratic.EndPoint })
                    handles.Add(outline.Matrix.Transform(new Point(point.X, point.Y)) * outline.Scale);
            }), Is.True);
            Point[] positions = points.Select(PathEditorHelper.GetCanvasPosition).ToArray();
            // A pen click on this animated edge cannot split it. A miss appends a segment.
            Point middle = (handles[0] + handles[1] * 2 + handles[2]) / 4;
            if (time.Flicks == MediaTime.FromFrames(5, new Rational(24)).Flicks / 2 - 1)
                Capture(fixture.Window, "animated-path");
            fixture.WaitForCanvasHit(canvas, middle);
            fixture.Click(middle.X, middle.Y);
            return (positions, handles.ToArray(), figure.Segments.Count);
        }
    }

    [AvaloniaTest]
    public async Task AnimatedGizmoFollowsClockAndSeekBarAcrossPlayback()
    {
        TestGpu.RequireAnyDevice();
        using var fixture = await PathEditorInteractionTests.Fixture.Create();
        EditViewModel editor = fixture.Editor;
        var player = editor.Player;
        var clock = editor.GetRequiredService<IEditorClock>();
        var scene = new Scene3D { RenderWidth = { Value = 160 }, RenderHeight = { Value = 120 } };
        var cube = new Cube3D();
        var light = new PointLight3D();
        scene.Objects.Add(cube);
        scene.Lights.Add(light);
        editor.Scene.Children.Single().AddObject(scene);
        var view = new PlayerView { DataContext = player };
        fixture.Window.Width = 1000;
        fixture.Window.Height = 800;
        fixture.Window.Content = view;
        try
        {
            player.IsMoveMode.Value = false;
            player.IsCameraMode.Value = true;
            player.Set3DSelection(scene, [cube]);
            HeadlessTestHelpers.Render(3);
            var bar = view.Player.GetVisualDescendants().OfType<PlayerSeekBar>().Single();
            var hud = view.FindControl<Vector3Editor<float>>("gizmoHudEditor")!;
            Rational originalRate = player.GetFrameRate();
            using var assertions = Assert.EnterMultipleScope();
            foreach (bool played in new[] { false, true })
            {
                if (played)
                {
                    // Changing the scene rate also queues a pause. Let that drain before starting playback.
                    await player.Pause();
                    // Playback detaches the seek subscription before publishing the buffer start.
                    clock.Seek(MediaTime.FromSeconds(1));
                    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var subscription = editor.BufferStatus.StartTime.Where(t => t > MediaTime.Zero)
                        .Subscribe(_ => started.TrySetResult());
                    player.Play();
                    Assert.That(player.IsPlaying.Value, Is.True);
                    await started.Task.WaitAsync(TestLimits.Hang);
                    await player.Pause();
                }
                foreach (Rational rate in new[] { originalRate, new Rational(30000, 1001) })
                    foreach (bool isLight in new[] { false, true })
                    {
                        editor.Scene.FrameRate.Value = rate;
                        await WaitForFrameRateChangeAsync(editor.Player);
                        var position = isLight ? light.Position : cube.Position;
                        position.SetKeyFrameAnimation(Motion(rate, new Vector3(10, 20, 30), new Vector3(40, 50, 60)));
                        editor.HistoryManager.Commit();
                        if (isLight) player.Set3DLightSelection(scene, light);
                        else player.Set3DSelection(scene, [cube]);
                        HeadlessTestHelpers.Render();
                        foreach (bool slider in new[] { false, true })
                            foreach (var (raw, displayed) in Samples(rate))
                            {
                                string label = $"{rate} at {raw.Flicks}, played={played}, light={isLight}, slider={slider}";
                                clock.Seek(displayed);
                                Vector3 expected = position.Evaluate(new EvaluationContext(displayed));
                                Assert.That(Read(), Is.EqualTo(expected), label);
                                clock.Seek(displayed == MediaTime.FromFrames(2, rate) ? MediaTime.FromFrames(3, rate) : MediaTime.FromFrames(2, rate));
                                if (slider) bar.SetCurrentValue(RangeBase.ValueProperty, raw.ToSeconds());
                                else clock.Seek(raw);
                                Vector3 actual = Read();
                                if (played && slider && !isLight && rate == originalRate && displayed == MediaTime.FromFrames(2, rate))
                                    Capture(fixture.Window, "animated-gizmo");
                                hud.RaiseEvent(new PropertyEditorValueChangedEventArgs<(float, float, float)>(
                                    (120, actual.Y, actual.Z), (actual.X, actual.Y, actual.Z), PropertyEditor.ValueConfirmedEvent));
                                Vector3 edited = position.Evaluate(new EvaluationContext(displayed));
                                Assert.That(actual, Is.EqualTo(expected), label);
                                Assert.That(edited, Is.EqualTo(expected with { X = 120 }), label);
                                Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), label);
                                editor.HistoryManager.Undo();
                            }

                        Vector3 Read() => new(hud.FirstValue, hud.SecondValue, hud.ThirdValue);
                    }
            }
        }
        finally
        {
            await player.Pause();
            view.DataContext = null;
        }
    }

    private static KeyFrameAnimation<T> Motion<T>(Rational rate, T from, T to)
    {
        var animation = new KeyFrameAnimation<T>();
        animation.KeyFrames.Add(new KeyFrame<T> { KeyTime = { Value = MediaTime.FromFrames(2, rate) }, Value = { Value = from } });
        animation.KeyFrames.Add(new KeyFrame<T> { KeyTime = { Value = MediaTime.FromFrames(3, rate) }, Value = { Value = to } });
        return animation;
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("BEUTL_PLAYER_INPUT_CAPTURE") is not { Length: > 0 } directory) return;
        using var image = window.CaptureRenderedFrame();
        image!.Save(Path.Combine(directory, name + ".png"), PngBitmapEncoderOptions.Default);
    }


    private static IEnumerable<(MediaTime Raw, MediaTime Displayed)> Samples(Rational rate)
    {
        MediaTime previous = MediaTime.FromFrames(2, rate);
        MediaTime cut = MediaTime.FromFrames(3, rate);
        long half = (previous.Flicks + cut.Flicks) / 2;
        yield return (new MediaTime(half - 1), previous);
        yield return (new MediaTime(half), cut);
        yield return (new MediaTime(half + 1), cut);
        yield return (cut, cut);
    }
}
