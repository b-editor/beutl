using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

[TestFixture]
public sealed class BackgroundRemovalTests
{
    private static readonly PixelSize s_frame = new(192, 108);
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"beutl_background_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [TestCase(192, 108, FrameFit.None)]
    [TestCase(384, 216, FrameFit.Fit)]
    [TestCase(96, 27, FrameFit.Fill)]
    public void An_image_is_cut_out_where_it_is_drawn(int width, int height, FrameFit fit)
    {
        SourceImage image = CreateImage(width, height);
        image.FrameFit.Value = fit;
        var mattes = new Mattes { Matte = LeftHalf() };

        using Bitmap frame = Render(image, Sharp(), mattes);

        Assert.Multiple(() =>
        {
            Assert.That(AlphaAt(frame, 40, 54), Is.EqualTo(1).Within(0.01), "what the matte keeps");
            Assert.That(AlphaAt(frame, 150, 54), Is.Zero, "what it does not");
            Assert.That(mattes.Files, Is.EqualTo(new[] { new MediaFrame(ImagePath, null) }));
            Assert.That(mattes.Pictures, Is.Zero);
        });
    }

    [Test]
    public void A_video_is_cut_out_with_the_matte_of_the_frame_it_shows()
    {
        var mattes = new Mattes { Matte = LeftHalf() };
        string path = TestMediaHelper.CreateTestVideoFile(192, 108, new Rational(30, 1), 30);
        var source = new VideoSource();
        source.ReadFrom(new Uri(path));
        var video = new SourceVideo
        {
            Source = { Value = source },
            Speed = { Value = 200 },
            TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(0.5)) },
        };

        using Bitmap frame = Render(video, Sharp(), mattes, time: MediaTime.FromSeconds(0.2));

        Assert.Multiple(() =>
        {
            Assert.That(AlphaAt(frame, 40, 54), Is.EqualTo(1).Within(0.01));
            Assert.That(AlphaAt(frame, 150, 54), Is.Zero);
            Assert.That(mattes.Files.Single().Index, Is.EqualTo(12), "0.2 s at twice the speed and 30 frames a second");
        });
    }

    [Test]
    public void What_is_behind_another_effect_is_looked_at_as_it_is_drawn()
    {
        SourceImage image = CreateImage(192, 108);
        var mattes = new Mattes { Matte = LeftHalf() };
        var effects = new FilterEffectGroup();
        effects.Children.Add(new Blur { Sigma = { Value = new Size(1, 1) } });
        effects.Children.Add(Sharp());

        using Bitmap frame = Render(image, effects, mattes);

        Assert.Multiple(() =>
        {
            Assert.That(mattes.Files, Is.Empty);
            Assert.That(mattes.Pictures, Is.EqualTo(1));
            Assert.That(AlphaAt(frame, 40, 54), Is.EqualTo(1).Within(0.01));
            Assert.That(AlphaAt(frame, 150, 54), Is.Zero);
        });
    }

    [Test]
    public void An_effect_behind_it_does_not_change_whose_matte_it_is()
    {
        SourceImage image = CreateImage(192, 108);
        var mattes = new Mattes { Matte = LeftHalf() };
        var effects = new FilterEffectGroup();
        effects.Children.Add(Sharp());
        effects.Children.Add(new Blur { Sigma = { Value = new Size(1, 1) } });

        using Bitmap frame = Render(image, effects, mattes);

        Assert.Multiple(() =>
        {
            Assert.That(mattes.Files, Is.EqualTo(new[] { new MediaFrame(ImagePath, null) }));
            Assert.That(mattes.Pictures, Is.Zero);
        });
    }

    [Test]
    public void A_picture_without_a_matte_yet_stays_as_it_is([Values] bool hasProvider)
    {
        using Bitmap frame = Render(CreateImage(192, 108), Sharp(), hasProvider ? new Mattes() : null);

        Assert.That(AlphaAt(frame, 150, 54), Is.EqualTo(1).Within(0.01));
    }

    [Test]
    public void Invert_keeps_the_background()
    {
        BackgroundRemoval effect = Sharp();
        effect.Invert.Value = true;

        using Bitmap frame = Render(CreateImage(192, 108), effect, new Mattes { Matte = LeftHalf() });

        Assert.Multiple(() =>
        {
            Assert.That(AlphaAt(frame, 40, 54), Is.Zero);
            Assert.That(AlphaAt(frame, 150, 54), Is.EqualTo(1).Within(0.01));
        });
    }

    // The matte is half as wide as the picture, so its edge is a ramp of two pixels around the middle.
    [TestCase(10f, 1f)]
    [TestCase(-10f, 0f)]
    public void Expansion_moves_the_edge_of_the_subject(float expansion, float alphaBetween)
    {
        BackgroundRemoval effect = Sharp();
        effect.Expansion.Value = expansion;

        using Bitmap frame = Render(CreateImage(192, 108), effect, new Mattes { Matte = LeftHalf() });

        Assert.Multiple(() =>
        {
            Assert.That(AlphaAt(frame, expansion > 0 ? 101 : 91, 54), Is.EqualTo(alphaBetween).Within(0.01));
            Assert.That(AlphaAt(frame, 80, 54), Is.EqualTo(1).Within(0.01));
            Assert.That(AlphaAt(frame, 112, 54), Is.Zero);
        });
    }

    [TestCase(0f)]
    [TestCase(-10f)]
    public void A_subject_that_the_frame_cuts_off_does_not_fade_at_the_edge(float expansion)
    {
        BackgroundRemoval effect = Sharp();
        effect.Feather.Value = 10;
        effect.Expansion.Value = expansion;

        using Bitmap frame = Render(CreateImage(192, 108), effect, new Mattes { Matte = LeftHalf() });

        Assert.Multiple(() =>
        {
            Assert.That(AlphaAt(frame, 0, 0), Is.EqualTo(1).Within(0.01));
            Assert.That(AlphaAt(frame, 0, 107), Is.EqualTo(1).Within(0.01));
        });
    }

    [TestCase(RenderIntent.Preview, false)]
    [TestCase(RenderIntent.Delivery, true)]
    public void Only_a_render_that_writes_what_it_draws_waits(RenderIntent intent, bool waits)
    {
        var mattes = new Mattes { Matte = LeftHalf() };
        var behind = new FilterEffectGroup();
        behind.Children.Add(new Blur { Sigma = { Value = new Size(1, 1) } });
        behind.Children.Add(Sharp());

        using Bitmap direct = Render(CreateImage(192, 108), Sharp(), mattes, intent);
        using Bitmap drawn = Render(CreateImage(192, 108), behind, mattes, intent);

        Assert.That(mattes.Waits, Is.EqualTo(new[] { waits, waits }));
    }

    private string ImagePath => Path.Combine(_folder, "image.png");

    // Without the soft edge that the effect has at first.
    private static BackgroundRemoval Sharp() => new() { Feather = { Value = 0 } };

    private static BackgroundMatte LeftHalf()
    {
        var values = new byte[96 * 54];
        for (int i = 0; i < values.Length; i++) values[i] = i % 96 < 48 ? (byte)255 : (byte)0;
        return new BackgroundMatte(96, 54, values);
    }

    private SourceImage CreateImage(int width, int height)
    {
        using (var bitmap = new Bitmap(width, height))
        {
            bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(200, 120, 40, 255));
            bitmap.Save(ImagePath, EncodedImageFormat.Png);
        }

        var source = new ImageSource();
        source.ReadFrom(new Uri(ImagePath));
        return new SourceImage { Source = { Value = source } };
    }

    private static Bitmap Render(
        Drawable drawable, FilterEffect effect, IBackgroundMatteProvider? mattes, RenderIntent intent = RenderIntent.Preview,
        MediaTime time = default)
    {
        drawable.FilterEffect.Value = effect;
        var decoders = new DecoderRegistry(new()) { BackgroundMattes = mattes };
        decoders.Register(new TestDecoderInfo
        {
            PaintFrame = bitmap => bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(200, 120, 40, 255)),
        });
        return RenderThread.Dispatcher.Invoke(() =>
        {
            var context = new CompositionContext(time) { Decoders = decoders };
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(s_frame.Width, s_frame.Height, intent: intent);
            renderer.Render(new CompositionFrame(
                [drawable.ToResource(context)], new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), s_frame, null));
            return renderer.Snapshot();
        });
    }

    private static float AlphaAt(Bitmap frame, int x, int y)
    {
        Assert.That(frame.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
        return (float)frame.GetRow<Half>(y)[(x * 4) + 3];
    }

    private sealed class Mattes : IBackgroundMatteProvider
    {
        public event EventHandler? MatteAdded
        {
            add { }
            remove { }
        }

        public BackgroundMatte? Matte { get; init; }

        public List<MediaFrame> Files { get; } = [];

        public int Pictures { get; private set; }

        public List<bool> Waits { get; } = [];

        public BackgroundMatte? FindForFile(MediaFrame frame, in BackgroundMatteRequest request)
        {
            Files.Add(frame);
            Waits.Add(request.Waits);
            return Matte;
        }

        public BackgroundMatte? FindForPicture(Bitmap picture, in BackgroundMatteRequest request)
        {
            Pictures++;
            Waits.Add(request.Waits);
            return Matte;
        }
    }
}
