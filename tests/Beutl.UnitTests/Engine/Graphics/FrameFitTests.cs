using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.ProjectSystem;

namespace Beutl.UnitTests.Engine.Graphics;

// A fit sizes a picture by the frame it is on, and the transform of the picture applies on top of that.
[TestFixture]
public class FrameFitTests
{
    private static readonly PixelSize s_frame = new(192, 108);
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"beutl_framefit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [TestCase(FrameFit.None, 384, 216, 1f)]
    [TestCase(FrameFit.Fit, 384, 216, 0.5f)]
    [TestCase(FrameFit.Fill, 384, 216, 0.5f)]
    [TestCase(FrameFit.Fit, 96, 27, 2f)]
    [TestCase(FrameFit.Fill, 96, 27, 4f)]
    [TestCase(FrameFit.Fit, 48, 54, 2f)]
    [TestCase(FrameFit.Fill, 48, 54, 4f)]
    [TestCase(FrameFit.Fit, 0, 0, 1f)]
    public void TheScale_ComesFromTheSideThatLimitsThePicture(FrameFit fit, float width, float height, float expected)
        => Assert.That(fit.CalculateScale(s_frame.ToSize(1), new Size(width, height)), Is.EqualTo(expected));

    [TestCase(FrameFit.Fit)]
    [TestCase(FrameFit.Fill)]
    public void ThePicture_KeepsItsSize_WhereNothingLimitsIt(FrameFit fit)
        => Assert.That(fit.CalculateScale(Size.Infinity, new Size(384, 216)), Is.EqualTo(1));

    [Test]
    public void APicture_HasItsOwnSize_UntilAFitIsSet([Values] Kind kind)
    {
        using Drawable.Resource resource = Create(kind, 384, 216).ToResource(Context());

        Assert.That(resource.Measure(s_frame.ToSize(1)), Is.EqualTo(new Size(384, 216)));
    }

    // 96x27 is twice as wide as the frame for its height, so the two fits differ.
    [Test]
    public void AFittedPicture_LooksLikeOneScaledByHand([Values] Kind kind, [Values(FrameFit.Fit, FrameFit.Fill)] FrameFit fit)
    {
        Drawable fitted = Create(kind, 96, 27);
        SetFit(fitted, fit);
        Drawable scaled = Create(kind, 96, 27);
        SetTransform(scaled, Scale(fit == FrameFit.Fit ? 200 : 400));

        AssertSameFrame(scaled, fitted);
    }

    [Test]
    public void TheTransform_AppliesOnTopOfTheFit([Values] Kind kind)
    {
        Drawable fitted = Create(kind, 384, 216);
        SetFit(fitted, FrameFit.Fit);
        SetTransform(fitted, new TranslateTransform(20, 10), Scale(50));
        Drawable scaled = Create(kind, 384, 216);
        SetTransform(scaled, new TranslateTransform(20, 10), Scale(25));

        AssertSameFrame(scaled, fitted);
    }

    // Otherwise the same blur would be softer on a photo than on a small picture that looks as large.
    [Test]
    public void AnEffect_WorksOnTheFittedPicture()
    {
        Drawable fitted = Create(Kind.Image, 384, 216);
        SetFit(fitted, FrameFit.Fit);
        Drawable native = Create(Kind.Image, 192, 108);
        foreach (Drawable drawable in (Drawable[])[fitted, native])
        {
            SetTransform(drawable, Scale(50));
            drawable.FilterEffect.Value = new Blur { Sigma = { Value = new Size(6, 6) } };
        }

        AssertSameFrame(native, fitted, tolerance: 0.02f);
    }

    [Test]
    public void ThePicture_FitsTheNewFrame_WhenTheFrameChanges([Values] Kind kind)
    {
        Drawable drawable = Create(kind, 384, 216);
        SetFit(drawable, FrameFit.Fit);
        using Drawable.Resource resource = drawable.ToResource(Context());

        Assert.Multiple(() =>
        {
            Assert.That(resource.Measure(new Size(192, 108)), Is.EqualTo(new Size(192, 108)));
            Assert.That(resource.Measure(new Size(192, 432)), Is.EqualTo(new Size(192, 108)));
            Assert.That(resource.Measure(new Size(768, 432)), Is.EqualTo(new Size(768, 432)));
        });
    }

    [Test]
    public void AChangeOfTheFit_IsDrawnAnew([Values] Kind kind)
    {
        Drawable drawable = Create(kind, 384, 216);
        CompositionContext context = Context();
        using Drawable.Resource resource = drawable.ToResource(context);
        int version = resource.Version;

        SetFit(drawable, FrameFit.Fill);
        bool changed = false;
        resource.Reconcile(drawable, context, ref changed);

        Assert.That(resource.Version, Is.GreaterThan(version));
    }

    // The handles on the preview are drawn there.
    [Test]
    public void TheBox_IsTheFittedPicture([Values] Kind kind)
    {
        Drawable drawable = Create(kind, 384, 216);
        SetFit(drawable, FrameFit.Fit);

        (Rect Bounds, Matrix Transform)? box = RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(s_frame.Width, s_frame.Height);
            renderer.UpdateFrame(Frame(drawable));
            return renderer.GetLocalBoundary(drawable, allowDirectContent: false);
        });

        Assert.That(box, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(box!.Value.Bounds, Is.EqualTo(new Rect(0, 0, 192, 108)));
            Assert.That(box.Value.Transform, Is.EqualTo(Matrix.Identity));
        });
    }

    [Test]
    public void APictureInAGroup_FitsTheFrame()
    {
        Drawable alone = Create(Kind.Image, 96, 27);
        SetFit(alone, FrameFit.Fill);
        Drawable child = Create(Kind.Image, 96, 27);
        SetFit(child, FrameFit.Fill);
        var group = new DrawableGroup();
        group.Children.Add(child);

        AssertSameFrame(alone, group);
    }

    public enum Kind
    {
        Image,
        Video,
        Scene,
    }

    private Drawable Create(Kind kind, int width, int height)
    {
        switch (kind)
        {
            case Kind.Image:
                using (var bitmap = new Bitmap(width, height))
                using (var stream = new MemoryStream())
                {
                    Paint(bitmap);
                    bitmap.Save(stream, EncodedImageFormat.Png);
                    var image = new ImageSource();
                    image.ReadFrom(UriHelper.CreateBase64DataUri("image/png", stream.ToArray()));
                    return new SourceImage { Source = { Value = image } };
                }

            case Kind.Video:
                var video = new VideoSource();
                video.ReadFrom(new Uri(TestMediaHelper.CreateTestVideoFile(width, height, new Rational(30, 1), 30)));
                return new SourceVideo
                {
                    Source = { Value = video },
                    TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)) },
                };

            default:
                var scene = new Scene(width, height, string.Empty) { Uri = new Uri(Path.Combine(_folder, "inner.scene")) };
                (Color Color, AlignmentX X, AlignmentY Y)[] parts =
                [
                    (Colors.Red, AlignmentX.Left, AlignmentY.Top),
                    (Colors.Lime, AlignmentX.Right, AlignmentY.Top),
                    (Colors.Blue, AlignmentX.Left, AlignmentY.Bottom),
                    (Colors.White, AlignmentX.Right, AlignmentY.Bottom),
                ];
                foreach ((Color color, AlignmentX x, AlignmentY y) in parts)
                {
                    SceneDrawableTestHelpers.AddElement(scene, _folder, new RectShape
                    {
                        Width = { Value = width / 2f },
                        Height = { Value = height / 2f },
                        Fill = { Value = new SolidColorBrush(color) },
                        AlignmentX = { Value = x },
                        AlignmentY = { Value = y },
                    }, zIndex: scene.Children.Count);
                }

                return SceneDrawableTestHelpers.CreateDrawable(scene);
        }
    }

    // A color for each quarter, so that a picture that is moved or turned over is told from the right one.
    private static void Paint(Bitmap bitmap)
    {
        Span<Bgra8888> pixels = bitmap.GetPixelSpan<Bgra8888>();
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                bool right = x >= bitmap.Width / 2;
                bool bottom = y >= bitmap.Height / 2;
                byte level = (byte)(right == bottom && right ? 255 : 0);
                pixels[(y * bitmap.Width) + x] = new Bgra8888(
                    !right && bottom ? (byte)255 : level, right && !bottom ? (byte)255 : level, !right && !bottom ? (byte)255 : level, 255);
            }
        }
    }

    private static void SetFit(Drawable drawable, FrameFit fit)
        => drawable.GetDisplayProperties().OfType<IProperty<FrameFit>>().Single().Value = fit;

    private static void SetTransform(Drawable drawable, params Transform[] transforms)
    {
        var group = new TransformGroup();
        foreach (Transform transform in transforms) group.Children.Add(transform);
        drawable.Transform.Value = group;
    }

    private static ScaleTransform Scale(float percent) => new() { Scale = { Value = percent } };

    private static CompositionContext Context()
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(new TestDecoderInfo { PaintFrame = Paint });
        return new CompositionContext(MediaTime.Zero) { Decoders = decoders };
    }

    private static CompositionFrame Frame(Drawable drawable)
        => new([drawable.ToResource(Context())], new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), s_frame, null);

    private static Bitmap Render(Drawable drawable)
        => RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(s_frame.Width, s_frame.Height);
            renderer.Render(Frame(drawable));
            return renderer.Snapshot();
        });

    private static void AssertSameFrame(Drawable expected, Drawable actual, float tolerance = 0.002f)
    {
        using Bitmap one = Render(expected);
        using Bitmap other = Render(actual);

        Assert.Multiple(() =>
        {
            Assert.That(ImageMetrics.CountCoveredPixels(one), Is.GreaterThan(500), "nothing is drawn, so the comparison says nothing");
            Assert.That(ImageMetrics.MaximumAbsoluteErrorPerChannel(one, other).Maximum, Is.LessThan(tolerance));
        });
    }
}
