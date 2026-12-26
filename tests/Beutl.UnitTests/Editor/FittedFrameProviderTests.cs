using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Models;

namespace Beutl.UnitTests.Editor;

public class FittedFrameProviderTests
{
    private static readonly byte[] s_red = [0, 0, 255, 255];
    private static readonly byte[] s_green = [0, 255, 0, 255];
    private static readonly byte[] s_blue = [255, 0, 0, 255];

    // 607.5 pixels of width have no whole size, so a few rows go too. An encoder would add bars to 608.
    [TestCase(1920, 1080, 1080, 1920, 603, 1072, TestName = "A_crop_of_16_by_9_to_9_by_16_has_the_very_shape")]
    [TestCase(3840, 2160, 1080, 1920, 1215, 2160, TestName = "A_crop_of_4K_to_9_by_16_keeps_the_height")]
    [TestCase(640, 360, 2160, 3840, 198, 352, TestName = "A_crop_of_a_small_frame_has_the_very_shape")]
    [TestCase(1920, 1080, 1080, 1350, 864, 1080, TestName = "A_crop_of_16_by_9_to_4_by_5_keeps_the_height")]
    [TestCase(1920, 1080, 1080, 1080, 1080, 1080, TestName = "A_crop_of_16_by_9_to_a_square_keeps_the_height")]
    [TestCase(1080, 1920, 1920, 1080, 1072, 603, TestName = "A_crop_of_a_portrait_frame_to_landscape_has_the_very_shape")]
    [TestCase(1001, 563, 1080, 1080, 563, 563, TestName = "A_crop_of_an_odd_frame_keeps_the_height")]
    // The next smaller size of this shape would take a ninth of the frame off.
    [TestCase(1920, 1080, 1082, 1922, 608, 1080, TestName = "A_crop_to_an_unusual_shape_is_rounded")]
    [TestCase(1920, 1080, 1, 1000, 1, 1000, TestName = "A_narrow_crop_has_the_very_shape")]
    [TestCase(1920, 1080, 2, 8192, 1, 1080, TestName = "A_crop_is_never_empty")]
    public void The_crop_has_the_shape_of_the_output(
        int frameWidth, int frameHeight, int outputWidth, int outputHeight, int width, int height)
    {
        PixelSize size = FittedFrameProvider.GetSize(
            new PixelSize(frameWidth, frameHeight), new PixelSize(outputWidth, outputHeight), FrameFitMode.Crop);

        Assert.That(size, Is.EqualTo(new PixelSize(width, height)));
    }

    [TestCase(1080, 1920)]
    [TestCase(1080, 1350)]
    [TestCase(1080, 1080)]
    public void Letterbox_gives_the_frame_back_and_a_blurred_background_the_output(int width, int height)
    {
        var frame = new PixelSize(1001, 563);
        var output = new PixelSize(width, height);

        Assert.Multiple(() =>
        {
            Assert.That(FittedFrameProvider.GetSize(frame, output, FrameFitMode.Letterbox), Is.EqualTo(frame));
            Assert.That(FittedFrameProvider.GetSize(frame, output, FrameFitMode.BlurredBackground), Is.EqualTo(output));
        });
    }

    [TestCase(90, 30, TestName = "A_landscape_frame_is_cropped_to_its_middle")]
    [TestCase(30, 90, TestName = "A_portrait_frame_is_cropped_to_its_middle")]
    public void Crop_takes_the_middle(int width, int height)
    {
        using Bitmap frame = Paint(width, height, (x, y) =>
        {
            int third = width > height ? x / 30 : y / 30;
            return third == 0 ? s_red : third == 1 ? s_green : s_blue;
        });

        using Bitmap cropped = FittedFrameProvider.Fit(frame, new PixelSize(64, 64), FrameFitMode.Crop);

        Assert.That(new PixelSize(cropped.Width, cropped.Height), Is.EqualTo(new PixelSize(30, 30)));
        for (int y = 0; y < cropped.Height; y++)
        {
            for (int x = 0; x < cropped.Width; x++)
                Assert.That(Pixel(cropped, x, y), Is.EqualTo(s_green), $"({x}, {y})");
        }
    }

    [Test]
    public void Crop_keeps_the_color_type_the_alpha_and_the_color_space()
    {
        ushort[] color = [40000, 20000, 1000, 30000];
        using var frame = new Bitmap(64, 36, BitmapColorType.Rgba16161616, BitmapAlphaType.Unpremul, BitmapColorSpace.LinearSrgb);
        for (int y = 0; y < frame.Height; y++)
        {
            Span<ushort> row = frame.GetRow<ushort>(y);
            for (int x = 0; x < frame.Width; x++)
                color.CopyTo(row[(x * 4)..]);
        }

        using Bitmap cropped = FittedFrameProvider.Fit(frame, new PixelSize(10, 10), FrameFitMode.Crop);

        Assert.Multiple(() =>
        {
            Assert.That(cropped.ColorType, Is.EqualTo(BitmapColorType.Rgba16161616));
            Assert.That(cropped.AlphaType, Is.EqualTo(BitmapAlphaType.Unpremul));
            Assert.That(cropped.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb));
            Assert.That(cropped.GetRow<ushort>(18).Slice(18 * 4, 4).ToArray(), Is.EqualTo(color));
        });
    }

    [Test]
    public void A_blurred_background_has_the_whole_frame_sharp_in_the_middle()
    {
        using Bitmap frame = Paint(160, 90, (x, y) => x < 20 ? s_red : x >= 140 ? s_blue : (x + y) % 2 == 0 ? s_green : s_red);

        using Bitmap fitted = FittedFrameProvider.Fit(frame, new PixelSize(160, 320), FrameFitMode.BlurredBackground);

        Assert.That(new PixelSize(fitted.Width, fitted.Height), Is.EqualTo(new PixelSize(160, 320)));
        for (int y = 0; y < frame.Height; y++)
        {
            Assert.That(
                fitted.GetRow(y + 115)[..(160 * 4)].ToArray(), Is.EqualTo(frame.GetRow(y)[..(160 * 4)].ToArray()), $"row {y}");
        }
    }

    [Test]
    public void A_blurred_background_is_a_darker_blurred_copy_that_fills_the_output()
    {
        byte[] white = [255, 255, 255, 255];
        byte[] black = [0, 0, 0, 255];
        using Bitmap frame = Paint(160, 90, (x, _) => x < 80 ? white : black);

        using Bitmap fitted = FittedFrameProvider.Fit(frame, new PixelSize(90, 160), FrameFitMode.BlurredBackground);

        // The frame itself covers only the rows around the middle; these are all of the background.
        int[] top = [.. Enumerable.Range(0, 90).Select(x => (int)Pixel(fitted, x, 0)[0])];
        Assert.Multiple(() =>
        {
            foreach (int y in (int[])[0, 159])
            {
                Assert.That(Pixel(fitted, 0, y)[0], Is.InRange(140, 190), $"left corner of row {y}: white, darkened");
                Assert.That(Pixel(fitted, 89, y)[0], Is.LessThan(20), $"right corner of row {y}");
                Assert.That(Pixel(fitted, 0, y)[3], Is.EqualTo(255));
                Assert.That(Pixel(fitted, 89, y)[3], Is.EqualTo(255));
            }

            Assert.That(top.Count(value => value is > 20 and < 140), Is.GreaterThan(5), "the edge is soft behind the frame");
        });
    }

    // It is halved a few times on its way down.
    [Test]
    public void A_frame_much_larger_than_the_output_is_scaled_down_over_its_background()
    {
        byte[] white = [255, 255, 255, 255];
        byte[] black = [0, 0, 0, 255];
        using Bitmap frame = Paint(1280, 720, (x, _) => x < 640 ? white : black);

        using Bitmap fitted = FittedFrameProvider.Fit(frame, new PixelSize(90, 160), FrameFitMode.BlurredBackground);

        Assert.Multiple(() =>
        {
            Assert.That(new PixelSize(fitted.Width, fitted.Height), Is.EqualTo(new PixelSize(90, 160)));
            Assert.That((Pixel(fitted, 5, 80)[0], Pixel(fitted, 84, 80)[0]), Is.EqualTo((255, 0)), "the frame");
            Assert.That(Enumerable.Range(0, 90).Count(x => Pixel(fitted, x, 80)[0] is > 0 and < 255), Is.LessThan(4), "its edge is sharp");
            Assert.That(Pixel(fitted, 0, 0)[0], Is.InRange(140, 190), "the background");
        });
    }

    [Test]
    public void A_frame_of_a_pixel_or_two_is_never_scaled_to_nothing()
    {
        using Bitmap frame = Paint(2, 512, (_, _) => s_green);

        using Bitmap fitted = FittedFrameProvider.Fit(frame, new PixelSize(90, 32), FrameFitMode.BlurredBackground);

        Assert.That(new PixelSize(fitted.Width, fitted.Height), Is.EqualTo(new PixelSize(90, 32)));
    }

    // As the frames of an export in HDR are.
    [Test]
    public void A_blurred_background_keeps_what_is_brighter_than_white()
    {
        Half[] color = [(Half)4, (Half)2, (Half)0.5f, (Half)1];
        using var frame = new Bitmap(160, 90, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        for (int y = 0; y < frame.Height; y++)
        {
            Span<Half> row = frame.GetRow<Half>(y);
            for (int x = 0; x < frame.Width; x++) color.CopyTo(row[(x * 4)..]);
        }

        using Bitmap fitted = FittedFrameProvider.Fit(frame, new PixelSize(160, 320), FrameFitMode.BlurredBackground);

        Assert.Multiple(() =>
        {
            Assert.That(fitted.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
            Assert.That(fitted.GetRow<Half>(160).Slice(80 * 4, 4).ToArray(), Is.EqualTo(color), "the frame");
            Assert.That((float)fitted.GetRow<Half>(20)[80 * 4], Is.InRange(2f, 3.5f), "the darker background");
        });
    }

    [Test]
    public async Task The_frames_of_the_source_are_fitted_until_it_ends()
    {
        var source = new Source(new PixelSize(64, 36));
        using var fitted = new FittedFrameProvider(source, new PixelSize(36, 64), FrameFitMode.Crop);

        using Bitmap? first = await fitted.ReadNextFrame();
        Bitmap? second = await fitted.ReadNextFrame();

        Assert.Multiple(() =>
        {
            Assert.That(fitted.FrameCount, Is.EqualTo(source.FrameCount));
            Assert.That(fitted.FrameRate, Is.EqualTo(source.FrameRate));
            Assert.That(first!.Width, Is.EqualTo(20));
            Assert.That(first.Height, Is.EqualTo(36));
            Assert.That(source.Frame!.IsDisposed, Is.True);
            Assert.That(second, Is.Null);
        });
    }

    [Test]
    public void Disposing_it_leaves_the_source_alone()
    {
        var source = new Source(new PixelSize(64, 36));

        new FittedFrameProvider(source, new PixelSize(36, 64), FrameFitMode.Crop).Dispose();

        Assert.That(source.IsDisposed, Is.False);
    }

    private static Bitmap Paint(int width, int height, Func<int, int, byte[]> color)
    {
        var bitmap = new Bitmap(width, height);
        for (int y = 0; y < height; y++)
        {
            Span<byte> row = bitmap.GetRow(y);
            for (int x = 0; x < width; x++)
                color(x, y).CopyTo(row[(x * 4)..]);
        }

        return bitmap;
    }

    private static byte[] Pixel(Bitmap bitmap, int x, int y) => bitmap.GetRow(y).Slice(x * 4, 4).ToArray();

    // One frame and then the end.
    private sealed class Source(PixelSize size) : IFrameProvider
    {
        public Bitmap? Frame { get; private set; }

        public bool IsDisposed { get; private set; }

        public long FrameCount => 1;

        public Rational FrameRate => new(24000, 1001);

        public ValueTask<Bitmap?> ReadNextFrame()
        {
            if (Frame is not null) return ValueTask.FromResult<Bitmap?>(null);

            Frame = new Bitmap(size.Width, size.Height);
            return ValueTask.FromResult<Bitmap?>(Frame);
        }

        public void Dispose() => IsDisposed = true;
    }
}
