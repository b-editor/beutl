using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Beutl.HeadlessUITests;

[NonParallelizable]
[TestFixture]
public sealed class PreviewFrameToolTests
{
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
