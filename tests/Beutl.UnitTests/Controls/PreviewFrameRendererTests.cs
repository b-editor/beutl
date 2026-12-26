using System.Runtime.CompilerServices;
using System.Text;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Graphics.Backend;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;
using BitmapInterpolationMode = Avalonia.Media.Imaging.BitmapInterpolationMode;
using BtlBitmap = Beutl.Media.Bitmap;

namespace Beutl.UnitTests.Controls;

[TestFixture]
[NonParallelizable]
public sealed class PreviewFrameRendererTests
{
    private const int Count = 100;

    // The mean difference per 8-bit channel measured on an AMD Radeon: 0.29 at 768 x 433 and 0.38 at 961 x 541.
    private const double OddMeanLimit = 0.5;

    private static readonly UIToneMappingOperator[] s_operators =
    [
        UIToneMappingOperator.Reinhard, UIToneMappingOperator.ACES, UIToneMappingOperator.Hable,
        UIToneMappingOperator.FitToDisplay,
    ];

    [TestCase(16, 8, 0, 0, 48, 32)]
    [TestCase(0, 0, 13, 7, 192, 128)]
    [TestCase(12, 6, 9, 15, 192, 32)]
    [TestCase(8.5f, 3.5f, 11, 5, 192, 128)]
    public void Tone_mapping_keeps_the_mark_in_place(
        float left,
        float top,
        int x,
        int y,
        int width,
        int height
    )
    {
        using var frame = CreateFrame(128, 80, (i, j) =>
            i is >= 44 and < 60 && j is >= 22 and < 34 ? (4f, 4f, 4f, 1f) : (0f, 0f, 0f, 1f)
        );
        var source = SKRect.Create(left, top, 96, 64);
        var dest = SKRect.Create(x, y, width, height);
        int w = x + width + 5;
        int h = y + height + 5;
        using var surface = SKSurface.Create(
            new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul)
        );

        var reference = Measure(UIToneMappingOperator.None);
        foreach (var tone in s_operators)
        {
            var center = Measure(tone);
            Assert.That(center.X, Is.EqualTo(reference.X).Within(0.5), tone.ToString());
            Assert.That(center.Y, Is.EqualTo(reference.Y).Within(0.5), tone.ToString());
        }

        (double X, double Y) Measure(UIToneMappingOperator tone)
        {
            surface.Canvas.Clear(SKColors.Transparent);
            Draw(surface.Canvas, frame, source, dest, tone);
            byte[] pixels = ReadPixels(surface, w, h);
            int count = 0;
            double sumX = 0,
                sumY = 0;
            for (int j = 0; j < h; j++)
            {
                for (int i = 0; i < w; i++)
                {
                    var pixel = PixelAt(pixels, w, i, j);
                    if (pixel.Alpha != 0 && !dest.Contains(i + 0.5f, j + 0.5f))
                        Assert.Fail($"{tone} drew outside the destination at ({i}, {j})");
                    if (pixel.Red > 100)
                    {
                        sumX += i + 0.5;
                        sumY += j + 0.5;
                        count++;
                    }
                }
            }

            Assert.That(count, Is.Positive, tone.ToString());
            Assert.That(
                sumX / count,
                Is.EqualTo(x + (52 - left) * width / source.Width).Within(0.5),
                tone.ToString()
            );
            Assert.That(
                sumY / count,
                Is.EqualTo(y + (28 - top) * height / source.Height).Within(0.5),
                tone.ToString()
            );
            return (sumX / count, sumY / count);
        }
    }

    [Test]
    public void A_tone_mapped_preview_leaves_no_uniform_data_to_the_finalizer()
    {
        using SKImage image = CreateLinearWhite();
        using var counter = new FinalizedSkDataCounter();
        counter.Drain();

        SKColor drawn = DrawToneMapped(image, Count);
        long finalized = counter.Drain();
        FinalizedSkDataCounter.LeaveCopiesToTheFinalizer(Count);
        long left = counter.Drain();

        Assert.Multiple(() =>
        {
            // Reinhard takes linear 1.0 to 0.5, which is sRGB 188, so the tone mapper drew it.
            Assert.That(drawn.Red, Is.EqualTo(188).Within(2), $"drew {drawn}");
            Assert.That(left, Is.GreaterThanOrEqualTo(Count * 9 / 10), "The counter missed the copies SkiaSharp leaves.");
            Assert.That(finalized, Is.LessThan(Count / 10));
        });
    }

    // b-editor/beutl#6287: Skia builds the mipmaps of a frame in main memory on the CPU, so a GPU canvas has to draw
    // from an upload of it. Without one, the only texture of the frame is the mipmapped one.
    [Test]
    public void The_gpu_builds_the_mipmaps_of_a_new_frame_from_an_upload_of_it()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            // A size no other test draws.
            using BtlBitmap frame = CreatePatternFrame(1027, 515);
            using SKSurface surface = CreateGpuSurface(skia, 256, 128);
            skia.PurgeUnlockedResources(scratchResourcesOnly: false);

            Draw(surface.Canvas, frame, SKRect.Create(1027, 515), SKRect.Create(256, 128),
                UIToneMappingOperator.Reinhard);
            // While the draw is pending. After it, textures outside the budget are only kept when the budget has room.
            using var textures = new TextureSizes();
            skia.DumpMemoryStatistics(textures);
            skia.Flush(submit: true, synchronous: true);

            Assert.That(textures.Bytes, Does.Contain((ulong)(1027 * 515 * 8)), "No upload of the half-float frame.");
        });
    }

    // Every mip level these sizes sample halves even sides (640 x 360 halves evenly three times), so the mipmaps the
    // GPU builds are those Skia builds on the CPU, up to rounding.
    [TestCase(UIToneMappingOperator.Reinhard)]
    [TestCase(UIToneMappingOperator.ACES)]
    [TestCase(UIToneMappingOperator.Hable)]
    [TestCase(UIToneMappingOperator.FitToDisplay)]
    public void A_tone_mapped_frame_on_the_gpu_looks_as_drawn_from_main_memory(UIToneMappingOperator tone)
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using BtlBitmap frame = CreatePatternFrame(640, 360);
            SKRect source = SKRect.Create(640, 360);
            var report = new StringBuilder();
            int largest = 0;
            foreach (float scale in new[] { 0.2f, 0.4f, 0.67f, 1f, 1.5f })
            {
                int width = (int)MathF.Round(640 * scale);
                int height = (int)MathF.Round(360 * scale);
                foreach (float exposure in new[] { 0f, 1f })
                {
                    (int max, double mean) = Difference(
                        context.SkiaContext, frame, source, SKRect.Create(width, height), width, height, tone, exposure);
                    largest = Math.Max(largest, max);
                    report.AppendLine($"scale {scale}, exposure {exposure}: largest {max}, mean {mean:F4}");
                }
            }

            Assert.That(largest, Is.LessThanOrEqualTo(2), report.ToString());
        });
    }

    // The GPU halves an odd side with its linear filter and Skia on the CPU with a three-tap one, so a frame with an odd
    // side is not the same pixel for pixel. It has to stay close on average and in place. 768 x 433 is what the preview
    // renders for a 1280 x 720 scene fitted at 60%.
    [TestCase(768, 433)]
    [TestCase(961, 541)]
    public void A_frame_with_odd_sides_stays_close_and_in_place_on_the_gpu(int width, int height)
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            using BtlBitmap scene = CreateSceneFrame(width, height);
            var block = new SKRect(0.1f * width, 0.1f * height, 0.9f * width, 0.9f * height);
            using BtlBitmap blocked = CreateFrame(width, height, (x, y) =>
                block.Contains(x + 0.5f, y + 0.5f) ? (1f, 1f, 1f, 1f) : (0f, 0f, 0f, 1f));
            var report = new StringBuilder();
            double worstMean = 0;
            double furthest = 0;
            foreach (float scale in new[] { 0.2f, 0.4f, 0.5f, 0.67f })
            {
                int w = (int)MathF.Round(width * scale);
                int h = (int)MathF.Round(height * scale);
                SKRect source = SKRect.Create(width, height);
                SKRect dest = SKRect.Create(w, h);
                foreach (UIToneMappingOperator tone in s_operators)
                {
                    (_, double mean) = Difference(skia, scene, source, dest, w, h, tone, 0f);
                    worstMean = Math.Max(worstMean, mean);
                }

                var placed = new SKRect(block.Left * scale, block.Top * scale, block.Right * scale, block.Bottom * scale);
                double[] before = Edges(Render(skia, w, h, canvas =>
                    DrawFromMainMemory(canvas, blocked, source, dest, UIToneMappingOperator.Reinhard)), w, placed);
                double[] after = Edges(Render(skia, w, h, canvas =>
                    Draw(canvas, blocked, source, dest, UIToneMappingOperator.Reinhard)), w, placed);
                double moved = before.Zip(after, (a, b) => Math.Abs(a - b)).Max();
                furthest = Math.Max(furthest, moved);
                report.AppendLine($"scale {scale}: left, right, top, bottom at "
                    + $"{string.Join(", ", before.Select(v => $"{v:F2}"))} from main memory and "
                    + $"{string.Join(", ", after.Select(v => $"{v:F2}"))} on the GPU");
            }

            report.AppendLine($"worst mean difference {worstMean:F3}, furthest edge {furthest:F3} px");
            Assert.Multiple(() =>
            {
                Assert.That(worstMean, Is.LessThanOrEqualTo(OddMeanLimit), report.ToString());
                Assert.That(furthest, Is.LessThanOrEqualTo(0.5), report.ToString());
            });
        });
    }

    [Test]
    public void The_drawing_keeps_the_frame_of_the_call_when_its_pixels_change_before_the_flush()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            using BtlBitmap frame = CreateFrame(256, 256, (_, _) => (4f, 0f, 0f, 1f));
            using SKSurface surface = CreateGpuSurface(skia, 64, 64);
            surface.Canvas.Clear(SKColors.Black);
            Draw(surface.Canvas, frame, SKRect.Create(256, 256), SKRect.Create(64, 64), UIToneMappingOperator.Reinhard);

            Fill(frame, (_, _) => (0f, 0f, 4f, 1f));
            skia.Flush(submit: true, synchronous: true);

            SKColor drawn = PixelAt(ReadPixels(surface, 64, 64), 64, 32, 32);
            Assert.Multiple(() =>
            {
                // Reinhard takes 4 to 0.8, which is sRGB 231.
                Assert.That(drawn.Red, Is.EqualTo(231).Within(2), $"drew {drawn}");
                Assert.That(drawn.Blue, Is.LessThan(2), $"drew {drawn}");
            });
        });
    }

    [Test]
    public void A_part_of_the_frame_drawn_away_from_the_origin_looks_as_drawn_from_main_memory()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using BtlBitmap frame = CreatePatternFrame(640, 360);
            var source = new SKRect(160, 90, 480, 270);
            var dest = new SKRect(20, 12, 180, 102);
            var report = new StringBuilder();
            int largest = 0;
            // Without tone mapping, MediumQuality samples the mipmaps through Skia's image drawing.
            foreach ((UIToneMappingOperator tone, BitmapInterpolationMode interpolation) in s_operators
                .Select(tone => (tone, BitmapInterpolationMode.HighQuality))
                .Append((UIToneMappingOperator.None, BitmapInterpolationMode.MediumQuality)))
            {
                (int max, double mean) = Difference(
                    context.SkiaContext, frame, source, dest, 200, 120, tone, 0f, interpolation);
                largest = Math.Max(largest, max);
                report.AppendLine($"{tone}, {interpolation}: largest {max}, mean {mean:F4}");
            }

            Assert.That(largest, Is.LessThanOrEqualTo(2), report.ToString());
        });
    }

    [TestCase(1, 1)]
    [TestCase(1919, 1079)]
    public void A_frame_of_an_odd_size_is_drawn_on_the_gpu(int width, int height)
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using BtlBitmap frame = CreateFrame(width, height, (_, _) => (1f, 1f, 1f, 1f));
            byte[] pixels = Render(context.SkiaContext, 64, 36, canvas => Draw(
                canvas, frame, SKRect.Create(width, height), SKRect.Create(64, 36), UIToneMappingOperator.Reinhard));

            Assert.That(PixelAt(pixels, 64, 32, 18).Red, Is.EqualTo(188).Within(2));
        });
    }

    // No texture holds a frame this wide, so there is nothing to upload it to.
    [Test]
    public void A_frame_wider_than_the_gpus_textures_does_not_throw()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            int width = skia.MaxTextureSize + 8;
            using BtlBitmap frame = CreateFrame(width, 4, (_, _) => (1f, 1f, 1f, 1f));

            Assert.That(() => Render(skia, 100, 20, canvas => Draw(
                canvas, frame, SKRect.Create(width, 4), SKRect.Create(100, 20), UIToneMappingOperator.Reinhard)),
                Throws.Nothing);
        });
    }

    // A canvas without a GPU context, as the phone preview's and the HDR overlay's recording, keeps the frame.
    [Test]
    public void A_canvas_in_main_memory_draws_the_frame_as_before()
    {
        using BtlBitmap frame = CreatePatternFrame(321, 181);
        SKRect source = SKRect.Create(321, 181);
        SKRect dest = SKRect.Create(128, 72);
        using SKSurface surface = SKSurface.Create(
            new SKImageInfo(128, 72, SKColorType.Rgba8888, SKAlphaType.Premul));

        byte[] Raster(Action<SKCanvas> draw)
        {
            surface.Canvas.Clear(SKColors.Black);
            draw(surface.Canvas);
            return ReadPixels(surface, 128, 72);
        }

        byte[] nothing = Raster(_ => { });
        Assert.Multiple(() =>
        {
            foreach (UIToneMappingOperator tone in s_operators)
            {
                byte[] drawn = Raster(canvas => Draw(canvas, frame, source, dest, tone));
                byte[] recorded = Raster(canvas => DrawFromMainMemory(canvas, frame, source, dest, tone));
                Assert.That(drawn, Is.Not.EqualTo(nothing), $"{tone} drew nothing");
                Assert.That(drawn, Is.EqualTo(recorded), $"{tone}");
            }

            // Without tone mapping the frame goes to Skia's own image drawing, mipmaps built on the CPU included.
            byte[] untoned = Raster(canvas => PreviewFrameRenderer.Draw(canvas, frame, source, dest,
                BitmapInterpolationMode.MediumQuality, UIToneMappingOperator.None, 0f));
            byte[] byHand = Raster(canvas =>
            {
                using SKImage image = frame.CreateImageWithoutCopy()!;
                using var filter = SKColorFilter.CreateLinearToSrgbGamma();
                using SKPaint paint = BitmapView.CreatePreviewPaint(filter);
                canvas.DrawImage(image, source, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
            });
            Assert.That(untoned, Is.EqualTo(byHand), "without tone mapping");
        });
    }

    // The textures of a frame are outside the budget, so all textures in the cache count, not only budgeted bytes.
    [Test]
    public void Drawing_new_frames_keeps_the_gpu_cache_within_its_budget()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            skia.PurgeUnlockedResources(scratchResourcesOnly: false);
            using BtlBitmap frame = CreatePatternFrame(1280, 720);
            using SKSurface surface = CreateGpuSurface(skia, 320, 180);
            long limit = skia.GetResourceCacheLimit();
            // Enough frames that their textures would fill the budget one and a half times.
            long count = limit * 3 / 2 / (1280 * 720 * 8) + 1;
            long before = TextureBytes(skia);
            for (int i = 0; i < count; i++)
            {
                frame.GetPixelSpan<Half>()[i * 4] = (Half)0.5f;
                Draw(surface.Canvas, frame, SKRect.Create(1280, 720), SKRect.Create(320, 180),
                    UIToneMappingOperator.Reinhard);
                skia.Flush(submit: true, synchronous: true);
            }

            long grown = TextureBytes(skia) - before;
            skia.PurgeUnlockedResources(scratchResourcesOnly: false);
            Assert.That(grown, Is.LessThanOrEqualTo(limit), $"{count} frames");
        });
    }

    // The preview shares its context with the rest of the window, whose pictures Skia keeps as textures within a budget.
    [Test]
    public void New_frames_leave_the_textures_of_other_pictures_in_the_gpu_cache()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            long limit = skia.GetResourceCacheLimit();
            using BtlBitmap frame = CreatePatternFrame(1920, 1080);
            SKImage[] pictures = [.. Enumerable.Range(1, 8).Select(i => CreatePicture(333, 77, (byte)(i * 30)))];
            try
            {
                skia.PurgeUnlockedResources(scratchResourcesOnly: false);
                skia.GetResourceCacheUsage(out _, out long held);
                // Avalonia's default budget, under which the app draws its preview, beyond what is still held.
                skia.SetResourceCacheLimit(held + 1024 * 600 * 4 * 12);
                using SKSurface surface = CreateGpuSurface(skia, 320, 180);
                foreach (SKImage picture in pictures)
                    surface.Canvas.DrawImage(picture, 0, 0, SKSamplingOptions.Default, null);
                skia.Flush(submit: true, synchronous: true);
                Assert.That(CountTextures(skia, 333 * 77 * 4), Is.EqualTo(pictures.Length), "Nothing to lose.");

                for (int i = 0; i < 4; i++)
                {
                    Draw(surface.Canvas, frame, SKRect.Create(1920, 1080), SKRect.Create(320, 180),
                        UIToneMappingOperator.Reinhard);
                    skia.Flush(submit: true, synchronous: true);
                }

                Assert.That(CountTextures(skia, 333 * 77 * 4), Is.EqualTo(pictures.Length));
            }
            finally
            {
                skia.SetResourceCacheLimit(limit);
                foreach (SKImage picture in pictures)
                    picture.Dispose();
            }
        });
    }

    private static SKImage CreatePicture(int width, int height, byte red)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(new SKColor(red, 100, 200));
        return SKImage.FromBitmap(bitmap);
    }

    private static int CountTextures(GRContext skia, int bytes)
    {
        using var textures = new TextureSizes();
        skia.DumpMemoryStatistics(textures);
        return textures.Bytes.Count(size => size == (ulong)bytes);
    }

    private static long TextureBytes(GRContext skia)
    {
        using var textures = new TextureSizes();
        skia.DumpMemoryStatistics(textures);
        return textures.Bytes.Sum(size => (long)size);
    }

    private static SKImage CreateLinearWhite()
    {
        var info = new SKImageInfo(4, 4, SKColorType.RgbaF16, SKAlphaType.Premul, SKColorSpace.CreateSrgbLinear());
        using SKSurface surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.White);
        return surface.Snapshot();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SKColor DrawToneMapped(SKImage image, int count)
    {
        var info = new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKSurface surface = SKSurface.Create(info);
        SKRect rect = SKRect.Create(4, 4);
        for (int i = 0; i < count; i++)
        {
            PreviewFrameRenderer.Draw(surface.Canvas, image, rect, rect, BitmapInterpolationMode.LowQuality,
                UIToneMappingOperator.Reinhard, 0f);
        }

        using var bitmap = new SKBitmap(info);
        Assert.That(surface.ReadPixels(info, bitmap.GetPixels(), info.RowBytes, 0, 0), Is.True);
        return bitmap.GetPixel(2, 2);
    }

    // By default as the player draws: its cubic sampling gives way to linear sampling with mipmaps under a tone
    // mapper.
    private static void Draw(SKCanvas canvas, BtlBitmap frame, SKRect source, SKRect dest, UIToneMappingOperator tone,
        float exposure = 0f, BitmapInterpolationMode interpolation = BitmapInterpolationMode.HighQuality)
        => PreviewFrameRenderer.Draw(canvas, frame, source, dest, interpolation, tone, exposure);

    // A recording canvas has no GPU context, so it keeps the frame in main memory, and playing it back draws the frame
    // as the preview drew every frame before: with mipmaps that Skia builds on the CPU.
    private static void DrawFromMainMemory(SKCanvas canvas, BtlBitmap frame, SKRect source, SKRect dest,
        UIToneMappingOperator tone, float exposure = 0f,
        BitmapInterpolationMode interpolation = BitmapInterpolationMode.HighQuality)
    {
        using var recorder = new SKPictureRecorder();
        SKCanvas recording = recorder.BeginRecording(SKRect.Create(-4096, -4096, 16384, 16384));
        Draw(recording, frame, source, dest, tone, exposure, interpolation);
        using SKPicture picture = recorder.EndRecording();
        canvas.DrawPicture(picture);
    }

    // The largest and the mean difference of the channels between the frame drawn from main memory and on the GPU.
    private static (int Largest, double Mean) Difference(GRContext skia, BtlBitmap frame, SKRect source, SKRect dest,
        int width, int height, UIToneMappingOperator tone, float exposure,
        BitmapInterpolationMode interpolation = BitmapInterpolationMode.HighQuality)
    {
        byte[] before = Render(skia, width, height,
            canvas => DrawFromMainMemory(canvas, frame, source, dest, tone, exposure, interpolation));
        byte[] after = Render(skia, width, height,
            canvas => Draw(canvas, frame, source, dest, tone, exposure, interpolation));
        int largest = 0;
        long sum = 0;
        for (int i = 0; i < before.Length; i++)
        {
            int delta = Math.Abs(before[i] - after[i]);
            largest = Math.Max(largest, delta);
            sum += delta;
        }

        return (largest, (double)sum / before.Length);
    }

    private static byte[] Render(GRContext skia, int width, int height, Action<SKCanvas> draw)
    {
        using SKSurface surface = CreateGpuSurface(skia, width, height);
        surface.Canvas.Clear(SKColors.Black);
        draw(surface.Canvas);
        skia.Flush(submit: true, synchronous: true);
        return ReadPixels(surface, width, height);
    }

    // The preview's surface: 8 bits a channel and untagged.
    private static SKSurface CreateGpuSurface(GRContext skia, int width, int height)
        => SKSurface.Create(skia, budgeted: false,
               new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
           ?? throw new InvalidOperationException("No GPU surface.");

    private static byte[] ReadPixels(SKSurface surface, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        Assert.That(surface.ReadPixels(info, bitmap.GetPixels(), info.RowBytes, 0, 0), Is.True);
        return bitmap.GetPixelSpan().ToArray();
    }

    private static SKColor PixelAt(byte[] pixels, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return new SKColor(pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]);
    }

    // Where the left, right, top and bottom edges of a white block on black lie, in pixels, through its middle row and
    // column: from how much of each pixel across an edge the block covers. Reinhard is undone first, so that the
    // coverage is read in the linear light that the mipmaps filter.
    private static double[] Edges(byte[] pixels, int width, SKRect block)
    {
        static double Linear(byte value)
        {
            double s = value / 255.0;
            double t = s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            return t / (1 - t);
        }

        int cx = (int)block.MidX;
        int cy = (int)block.MidY;
        double inside = Linear(PixelAt(pixels, width, cx, cy).Red);

        double Edge(float at, bool rising, Func<int, byte> read)
        {
            int start = (int)at - 4;
            double covered = 0;
            for (int i = start; i < start + 9; i++)
                covered += Math.Min(Linear(read(i)) / inside, 1);
            return rising ? start + 9 - covered : start + covered;
        }

        byte Row(int x) => PixelAt(pixels, width, x, cy).Red;
        byte Column(int y) => PixelAt(pixels, width, cx, y).Red;
        return
        [
            Edge(block.Left, rising: true, Row),
            Edge(block.Right, rising: false, Row),
            Edge(block.Top, rising: true, Column),
            Edge(block.Bottom, rising: false, Column),
        ];
    }

    // Premultiplied linear light, as the renderer's frames.
    private static BtlBitmap CreateFrame(int width, int height,
        Func<int, int, (float R, float G, float B, float A)> color)
    {
        var frame = new BtlBitmap(width, height, BitmapColorType.RgbaF16, BitmapAlphaType.Premul,
            BitmapColorSpace.LinearSrgb);
        Fill(frame, color);
        return frame;
    }

    private static void Fill(BtlBitmap frame, Func<int, int, (float R, float G, float B, float A)> color)
    {
        Span<Half> pixels = frame.GetPixelSpan<Half>();
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                (float r, float g, float b, float a) = color(x, y);
                int i = (y * frame.Width + x) * 4;
                pixels[i] = (Half)(r * a);
                pixels[i + 1] = (Half)(g * a);
                pixels[i + 2] = (Half)(b * a);
                pixels[i + 3] = (Half)a;
            }
        }
    }

    // Values up to 8, half-transparent and transparent bands, and one and two pixel wide lines over gradients.
    private static BtlBitmap CreatePatternFrame(int width, int height)
        => CreateFrame(width, height, (x, y) =>
        {
            float u = (float)x / (width - 1);
            float v = (float)y / (height - 1);
            (float r, float g, float b) = (8 * u, 4 * v, 1 - u);
            if (x % 7 == 0 || y % 11 == 0)
                (r, g, b) = (6, 6, 6);
            else if (x % 13 < 2)
                (r, g, b) = (0, 0, 0);

            float a = v is > 0.55f and < 0.75f ? 0.4f : v is >= 0.75f and < 0.85f && u is > 0.2f and < 0.8f ? 0f : 1f;
            return (r, g, b, a);
        });

    // Like a video frame: a soft gradient, two round shapes with one far above 1, a rule and blocks like words.
    private static BtlBitmap CreateSceneFrame(int width, int height)
    {
        float size = Math.Min(width, height);
        return CreateFrame(width, height, (x, y) =>
        {
            float u = (float)x / width;
            float v = (float)y / height;
            (float r, float g, float b) = (0.05f + 0.35f * u, 0.08f + 0.25f * v, 0.2f + 0.3f * (1 - u) * (1 - v));

            float first = Math.Clamp(
                0.18f * size - float.Hypot(x - 0.3f * width, y - 0.4f * height) + 0.5f, 0f, 1f);
            (r, g, b) = (float.Lerp(r, 5f, first), float.Lerp(g, 3f, first), float.Lerp(b, 1f, first));
            float second = Math.Clamp(
                0.22f * size - float.Hypot(x - 0.72f * width, y - 0.55f * height) + 0.5f, 0f, 1f);
            (r, g, b) = (float.Lerp(r, 0.6f, second), float.Lerp(g, 0.6f, second), float.Lerp(b, 0.6f, second));

            int rule = (int)(0.82f * height);
            if (y == rule || y == rule + 1)
                (r, g, b) = (1, 1, 1);
            if (v is > 0.86f and < 0.93f && u is > 0.1f and < 0.9f && x / 9 % 3 != 0 && (x % 4 < 2 || y % 6 < 2))
                (r, g, b) = (0.9f, 0.9f, 0.9f);

            return (r, g, b, 1f);
        });
    }

    // The sizes of the textures in Skia's resource cache, which its memory dump calls surfaces.
    private sealed class TextureSizes() : SKTraceMemoryDump(detailedDump: true, dumpWrappedObjects: false)
    {
        private readonly Dictionary<string, ulong> _sizes = [];
        private readonly HashSet<string> _textures = [];

        public IEnumerable<ulong> Bytes => _textures.Select(name => _sizes[name]);

        protected override void OnDumpNumericValue(string dumpName, string valueName, string units, ulong value)
        {
            if (valueName == "size")
                _sizes[dumpName] = value;
        }

        protected override void OnDumpStringValue(string dumpName, string valueName, string value)
        {
            if (valueName == "type" && value == "Surface")
                _textures.Add(dumpName);
        }
    }
}
