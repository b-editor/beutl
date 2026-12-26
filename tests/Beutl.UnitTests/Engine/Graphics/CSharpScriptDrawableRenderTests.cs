using Beutl.Animation;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Logging;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
public sealed class CSharpScriptDrawableRenderTests
{
    private const int FrameWidth = 96;
    private const int FrameHeight = 80;
    private const double ElementStart = 2;

    [Test]
    public void FillRectUsesTheFrameSizeAndEvaluatesTheColorParameter()
    {
        var drawable = Create(
            """
            Canvas.FillStyle = GetColor("ink");
            Canvas.FillRect(Width / 4, Height / 4, Width / 2, Height / 2);
            """
        );
        var ink = new ColorScriptParameter { Name = { Value = "ink" }, Value = { Value = Colors.Red } };
        drawable.Parameters.Add(ink);

        WithRenderer(drawable, renderer =>
        {
            using Bitmap red = RenderFrame(renderer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(red, 24, 20), Is.EqualTo(Colors.Red));
                Assert.That(Pixel(red, 71, 59), Is.EqualTo(Colors.Red));
                Assert.That(Pixel(red, 23, 20).A, Is.Zero);
                Assert.That(Pixel(red, 72, 59).A, Is.Zero);
                Assert.That(Pixel(red, 24, 60).A, Is.Zero);
            }

            ink.Value.Value = Colors.Lime;
            using Bitmap green = RenderFrame(renderer);
            Assert.That(Pixel(green, 32, 24), Is.EqualTo(Colors.Lime));

            ink.Name.Value = "renamed";
            using Bitmap renamed = RenderFrame(renderer);
            Assert.That(Pixel(renamed, 32, 24).A, Is.Zero);
        });
    }

    [Test]
    public void StrokePaintsTheLineAndTheRequestedArc()
    {
        var drawable = Create(
            """
            Canvas.StrokeStyle = Colors.Blue;
            Canvas.LineWidth = 4;
            Canvas.BeginPath();
            Canvas.MoveTo(8, 12);
            Canvas.LineTo(32, 12);
            Canvas.Stroke();
            Canvas.BeginPath();
            Canvas.Arc(56, 28, 10, 0, PI, counterclockwise: true);
            Canvas.Stroke();
            """
        );

        WithRenderer(drawable, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(frame, 18, 12), Is.EqualTo(Colors.Blue));
                Assert.That(Pixel(frame, 18, 16).A, Is.Zero);
                Assert.That(Pixel(frame, 56, 18), Is.EqualTo(Colors.Blue));
                Assert.That(Pixel(frame, 56, 28).A, Is.Zero);
                Assert.That(Pixel(frame, 56, 38).A, Is.Zero);
            }
        });
    }

    [Test]
    public void SaveAndRestoreRestoreStyleAndTransformWhilePreservingThePath()
    {
        var drawable = Create(
            """
            Canvas.FillStyle = Colors.Red;
            Canvas.Save();
            Canvas.Translate(28, 10);
            Canvas.Rotate(PI / 2);
            Canvas.Scale(2, 1);
            Canvas.Transform(1, 0, 0, 1, 2, 0);
            Canvas.FillStyle = Colors.Blue;
            Canvas.GlobalAlpha = 0.5f;
            Canvas.FillRect(0, 0, 6, 8);
            Canvas.Restore();
            Canvas.FillRect(2, 3, 8, 8);
            Canvas.BeginPath();
            Canvas.Save();
            Canvas.Translate(42, 0);
            Canvas.MoveTo(0, 40);
            Canvas.LineTo(11, 40);
            Canvas.Restore();
            Canvas.LineWidth = 4;
            Canvas.StrokeStyle = Colors.Lime;
            Canvas.Stroke();
            """
        );

        WithRenderer(drawable, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer);
            using (Assert.EnterMultipleScope())
            {
                Color blue = Pixel(frame, 24, 20);
                Assert.That(blue.A, Is.InRange(127, 129));
                // Half alpha leaves one step of rounding when the pixel is unpremultiplied.
                Assert.That(blue.B, Is.InRange(253, 255));
                Assert.That(Pixel(frame, 6, 6), Is.EqualTo(Colors.Red));
                Assert.That(Pixel(frame, 47, 40), Is.EqualTo(Colors.Lime));
                Assert.That(Pixel(frame, 6, 40).A, Is.Zero);
            }
        });
    }

    [Test]
    public void ClearRectErasesOnlyTheScriptDrawing()
    {
        var backdrop = Create("Canvas.FillStyle = Colors.Red; Canvas.FillRect(0, 0, Width, Height);");
        var drawable = Create(
            """
            Canvas.FillStyle = Colors.Blue;
            Canvas.FillRect(8, 8, 40, 40);
            Canvas.Translate(10, 10);
            Canvas.GlobalAlpha = 0;
            Canvas.ClearRect(4, 4, 20, 20);
            """
        );

        WithRenderer(
            drawable,
            renderer =>
            {
                using Bitmap frame = RenderFrame(renderer);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Pixel(frame, 20, 20), Is.EqualTo(Colors.Red));
                    Assert.That(Pixel(frame, 10, 10), Is.EqualTo(Colors.Blue));
                    Assert.That(Pixel(frame, 2, 2), Is.EqualTo(Colors.Red));
                }
            },
            backdrop
        );
    }

    [Test]
    public void FillTextPaintsInsideTheMeasuredInkBounds()
    {
        var drawable = Create(
            """
            Canvas.SetFont("Roboto", 22);
            Canvas.TextAlign = CanvasTextAlign.Center;
            var metrics = Canvas.MeasureText("Beutl");
            if (Canvas.MeasureText("Beutl ").Width <= metrics.Width)
                throw new InvalidOperationException("Trailing space must increase the advance.");
            var ink = metrics.InkBounds;
            // Cover the rounded ink rectangle and allow one pixel for hinting and antialiasing.
            float left = MathF.Floor(ink.Left) - 1;
            float top = MathF.Floor(ink.Top) - 1;
            Canvas.FillRect(48 + left, 30 + top,
                MathF.Ceiling(ink.Right) + 1 - left, MathF.Ceiling(ink.Bottom) + 1 - top);
            Canvas.FillText("Beutl", 48, 70);
            """
        );

        WithRenderer(drawable, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer);
            int painted = 0;
            for (int y = 40; y < FrameHeight; y++)
            {
                for (int x = 0; x < FrameWidth; x++)
                {
                    if (Pixel(frame, x, y).A == 0)
                        continue;
                    Assert.That(Pixel(frame, x, y - 40).A, Is.EqualTo(255), $"Text pixel ({x}, {y})");
                    painted++;
                }
            }

            Assert.That(painted, Is.GreaterThan(50));
        });
    }

    [Test]
    public void AnAnimatedNumberChangesTheDrawingAtDifferentLocalTimes()
    {
        var drawable = Create("Canvas.FillRect(GetNumber(\"left\"), 10, 10, 10);");
        var left = new NumberScriptParameter { Name = { Value = "left" } };
        left.Value.SetKeyFrameAnimation(TestAnimations.Linear(4f, 44f, MediaTime.FromSeconds(1)));
        drawable.Parameters.Add(left);

        WithRenderer(drawable, renderer =>
        {
            using Bitmap early = RenderFrame(renderer, 0);
            using Bitmap late = RenderFrame(renderer, 1);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pixel(early, 8, 14), Is.EqualTo(Colors.Black));
                Assert.That(Pixel(early, 48, 14).A, Is.Zero);
                Assert.That(Pixel(late, 8, 14).A, Is.Zero);
                Assert.That(Pixel(late, 48, 14), Is.EqualTo(Colors.Black));
            }
        });
    }

    [Test]
    public void DrawImagePaintsAParameterAtNativeAndExplicitSizes()
    {
        string path = Path.Combine(Path.GetTempPath(), $"beutl-script-image-{Guid.NewGuid():N}.png");
        try
        {
            using var pixels = new Bitmap(4, 4, BitmapColorType.Bgra8888);
            pixels.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(0, 255, 0, 255));
            Assert.That(pixels.Save(path), Is.True);
            var image = new ImageSource();
            image.ReadFrom(new Uri(path));
            var drawable = Create(
                """
                Canvas.DrawImage(GetImage("map"), 4, 6);
                Canvas.DrawImage(GetImage("map"), 20, 10, 12, 16);
                """
            );
            drawable.Parameters.Add(new ImageScriptParameter { Name = { Value = "map" }, Value = { Value = image } });

            WithRenderer(drawable, renderer =>
            {
                using Bitmap frame = RenderFrame(renderer);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Pixel(frame, 6, 8), Is.EqualTo(Colors.Lime));
                    Assert.That(Pixel(frame, 8, 8).A, Is.Zero);
                    Assert.That(Pixel(frame, 27, 20), Is.EqualTo(Colors.Lime));
                    Assert.That(Pixel(frame, 33, 20).A, Is.Zero);
                }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("Canvas.UnknownMethod();", "UnknownMethod")]
    [TestCase("GetNumber(\"missing\");", "No number script parameter named 'missing'")]
    public void ScriptErrorsDiscardTheWholeFrameAndReportTheCause(string failingCode, string expectedError)
    {
        using var logs = new CapturingLoggerProvider(category => category == typeof(CSharpScriptDrawable).FullName);
        Log.LoggerFactory.AddProvider(logs);
        const string fill = "Canvas.FillRect(0, 0, Width, Height);";
        var drawable = Create(fill);

        WithRenderer(drawable, renderer =>
        {
            using Bitmap good = RenderFrame(renderer);
            Assert.That(Pixel(good, 8, 8), Is.EqualTo(Colors.Black));

            drawable.Script.Value = fill + "\n" + failingCode;
            using Bitmap failed = RenderFrame(renderer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failed.GetPixelSpan<Bgra8888>().ToArray().All(pixel => pixel.A == 0), Is.True);
                Assert.That(logs.Messages, Has.Some.Contains(expectedError));
                Assert.That(logs.Entries.Select(entry => entry.Level), Does.Contain(LogLevel.Error));
            }
        });
    }

    [Test]
    public void SeekingBackRendersTheSamePixelsWithSeededRandomAndLocalTime()
    {
        var drawable = Create(
            """
            if (Duration != 2 || Time < 0 || Time >= Duration)
                throw new InvalidOperationException("Expected element-local time.");
            Canvas.FillRect(Progress * 48, (float)Random(17, 0, 40), 6, 8);
            Canvas.FillRect(88, (float)FrameRandom(0, 40), 8, 8);
            """
        );

        WithRenderer(drawable, renderer =>
        {
            using Bitmap first = RenderFrame(renderer, 0.25);
            using Bitmap later = RenderFrame(renderer, 1.25);
            using Bitmap revisited = RenderFrame(renderer, 0.25);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.GetPixelSpan().SequenceEqual(later.GetPixelSpan()), Is.False);
                Assert.That(first.GetPixelSpan().SequenceEqual(revisited.GetPixelSpan()), Is.True);
            }
        });
    }

    // On the GPU, Skia gives glyphs 8-bit colors, which in the linear working space round dark grays: sRGB 8 drew as
    // 13 (#4288). Script text is recorded into a picture first and must keep the color as TextBlock does.
    [Test]
    public void DarkTextKeepsItsSrgbValue()
    {
        var drawable = Create(
            """
            Canvas.FillStyle = Color.FromRgb(8, 8, 8);
            Canvas.SetFont("", 56);
            Canvas.FillText("I", 36, 64);
            """
        );

        WithRenderer(drawable, renderer =>
        {
            using Bitmap frame = RenderFrame(renderer);
            // The pixels the glyph covers fully hold the fill's own color; antialiased edges are left out.
            var channels = new List<int>();
            for (int y = 0; y < FrameHeight; y++)
            {
                foreach (Bgra8888 pixel in frame.GetRow<Bgra8888>(y))
                {
                    if (pixel.A == 255)
                        channels.AddRange([pixel.R, pixel.G, pixel.B]);
                }
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(channels, Has.Count.GreaterThan(90));
                Assert.That(
                    channels,
                    Is.All.EqualTo(8).Within(1),
                    $"sRGB 8 drew as {(channels.Count == 0 ? "nothing" : $"{channels.Min()} to {channels.Max()}")}"
                );
            }
        });
    }

    private static CSharpScriptDrawable Create(string script) => new() { Script = { Value = script } };

    private static void WithRenderer(
        CSharpScriptDrawable drawable,
        Action<SceneRenderer> run,
        Drawable? backdrop = null
    )
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            // Under an application, as in the editor: objects inside the drawable, such as its parameters, take the
            // element's time range only once the tree is attached to a root.
            var project = new Project();
            var application = new BeutlApplication { Projects = { project } };
            var scene = new Scene(FrameWidth, FrameHeight, "Script drawing");
            project.Items.Add(scene);
            if (backdrop is not null)
                AddElement(backdrop, 0);
            AddElement(drawable, 1);
            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
            run(renderer);

            void AddElement(Drawable content, int zIndex)
            {
                var element = new Element
                {
                    Start = { Value = MediaTime.FromSeconds(ElementStart) },
                    Length = { Value = MediaTime.FromSeconds(2) },
                    ZIndex = { Value = zIndex },
                };
                element.AddObject(content);
                scene.Children.Add(element);
            }
        });
    }

    private static Bitmap RenderFrame(SceneRenderer renderer, double localTime = 0)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(ElementStart + localTime)));
        using Bitmap frame = renderer.Snapshot();
        return frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
    }

    private static Color Pixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetRow<Bgra8888>(y)[x];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }
}
