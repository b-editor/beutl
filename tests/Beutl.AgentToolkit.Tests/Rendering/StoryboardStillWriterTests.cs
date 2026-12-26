using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Graphics;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Rendering;

public sealed class StoryboardStillWriterTests
{
    private static readonly (SKColor Color, float Red, float Green, float Blue)[] s_palette =
    [
        (SKColors.Red, 1, 0, 0),
        (SKColors.Lime, 0, 1, 0),
        (SKColors.Blue, 0, 0, 1),
        (SKColors.Yellow, 1, 1, 0),
        (SKColors.Cyan, 0, 1, 1),
        (SKColors.Magenta, 1, 0, 1),
        (SKColors.White, 1, 1, 1),
        (SKColors.Black, 0, 0, 0),
    ];

    [Test]
    public async Task Still_is_a_png_with_the_pixels_Bitmap_Save_writes()
    {
        string directory = TestWorkspace.CreateDirectory();
        string expectedPath = Path.Combine(directory, "bitmap-save.png");
        string actualPath = Path.Combine(directory, "writer.png");
        using (Bitmap frame = CreateLinearFrame(200, 120))
        {
            Assert.That(frame.Save(expectedPath, EncodedImageFormat.Png), Is.True);
        }

        await WriteAsync(CreateLinearFrame(200, 120), actualPath);

        byte[] file = File.ReadAllBytes(actualPath);
        using SKBitmap expected = SKBitmap.Decode(expectedPath);
        using SKBitmap actual = SKBitmap.Decode(actualPath);
        Assert.Multiple(() =>
        {
            Assert.That(
                file.AsSpan(0, 8).ToArray(),
                Is.EqualTo(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })
            );
            Assert.That(actual, Is.Not.Null);
            Assert.That(actual.Width, Is.EqualTo(200));
            Assert.That(actual.Height, Is.EqualTo(120));
            Assert.That(actual.ColorType, Is.EqualTo(expected.ColorType));
            Assert.That(actual.AlphaType, Is.EqualTo(expected.AlphaType));
            Assert.That(SKColorSpace.Equal(actual.ColorSpace, expected.ColorSpace), Is.True);
            Assert.That(actual.GetPixelSpan().ToArray(), Is.EqualTo(expected.GetPixelSpan().ToArray()));
            Assert.That(Directory.GetDirectories(directory), Is.Empty);
        });
    }

    [Test]
    public async Task Still_is_encoded_at_the_fastest_zlib_level_where_Bitmap_Save_uses_the_default()
    {
        string directory = TestWorkspace.CreateDirectory();
        string bitmapSavePath = Path.Combine(directory, "bitmap-save.png");
        string writerPath = Path.Combine(directory, "writer.png");
        using (Bitmap frame = CreateLinearFrame(200, 120))
        {
            Assert.That(frame.Save(bitmapSavePath, EncodedImageFormat.Png), Is.True);
        }

        await WriteAsync(CreateLinearFrame(200, 120), writerPath);

        Assert.Multiple(() =>
        {
            // The control: the same reading of the file tells the default level from the fast one.
            Assert.That(PngInspector.ZlibLevelFlag(bitmapSavePath), Is.EqualTo(PngInspector.DefaultZlibLevelFlag));
            Assert.That(PngInspector.ZlibLevelFlag(writerPath), Is.EqualTo(PngInspector.FastestZlibLevelFlag));
        });
    }

    [Test]
    public async Task Still_replaces_an_existing_file_through_a_staged_copy_and_leaves_no_staging_folder()
    {
        string directory = TestWorkspace.CreateDirectory();
        string path = Path.Combine(directory, "still.png");
        File.WriteAllText(path, "previous");

        await WriteAsync(CreateLinearFrame(32, 32), path);

        using SKBitmap decoded = SKBitmap.Decode(path);
        Assert.That(decoded, Is.Not.Null);
        Assert.That(Directory.GetDirectories(directory), Is.Empty);
    }

    [Test]
    public async Task Writer_creates_the_directory_of_a_still()
    {
        string path = Path.Combine(TestWorkspace.CreateDirectory(), "new", "folder", "still.png");

        await WriteAsync(CreateLinearFrame(32, 32), path);

        Assert.That(File.Exists(path), Is.True);
    }

    [Test]
    public async Task Cells_come_back_in_the_order_the_stills_were_added_and_keep_their_labels()
    {
        string directory = TestWorkspace.CreateDirectory();
        await using var writer = new StoryboardStillWriter(s_palette.Length, CancellationToken.None);
        for (int i = 0; i < s_palette.Length; i++)
        {
            (_, float red, float green, float blue) = s_palette[i];
            RenderedFrameAnalysis frame = CreateSolidFrame(64, 36, red, green, blue);
            await writer.AddAsync(frame, Path.Combine(directory, $"still-{i}.png"), $"label {i}");
        }

        IReadOnlyList<ContactSheetCell> cells = await writer.CompleteAsync();

        Assert.That(
            cells.Select(cell => cell.Label),
            Is.EqualTo(Enumerable.Range(0, s_palette.Length).Select(i => $"label {i}"))
        );
        for (int i = 0; i < cells.Count; i++)
        {
            SKBitmap bitmap = cells[i].Open();
            Assert.That(
                bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2),
                Is.EqualTo(s_palette[i].Color),
                $"cell {i}"
            );
        }
    }

    [Test]
    public async Task Sheet_of_twenty_1080p_frames_is_drawn_from_memory_with_cells_scaled_to_960_wide()
    {
        const int frameCount = 20;
        string directory = TestWorkspace.CreateDirectory();
        string sheetPath = Path.Combine(directory, "sheet.png");
        string[] stillPaths =
        [
            .. Enumerable.Range(0, frameCount).Select(i => Path.Combine(directory, $"still-{i:D2}.png")),
        ];
        Half[] template = CreateTemplatePixels(1920, 1080);

        await using var writer = new StoryboardStillWriter(frameCount, CancellationToken.None);
        for (int i = 0; i < frameCount; i++)
        {
            await writer.AddAsync(
                new RenderedFrameAnalysis(MediaTime.Zero, CreateFrame(1920, 1080, template), []),
                stillPaths[i],
                $"00:00:{i:D2}.000  shot-{i}"
            );
        }

        IReadOnlyList<ContactSheetCell> cells = await writer.CompleteAsync();

        // The stills keep their size.
        using (SKCodec firstStill = SKCodec.Create(stillPaths[0]))
        using (SKCodec lastStill = SKCodec.Create(stillPaths[^1]))
        {
            Assert.That(firstStill.Info.Size, Is.EqualTo(new SKSizeI(1920, 1080)));
            Assert.That(lastStill.Info.Size, Is.EqualTo(new SKSizeI(1920, 1080)));
        }

        // The sheet is drawn after the files are gone: nothing is decoded from them.
        foreach (string path in stillPaths)
        {
            File.Delete(path);
        }

        new StoryboardRenderer().RenderContactSheet(cells, StoryboardRenderer.MaxColumns, sheetPath);

        using SKBitmap sheet = SKBitmap.Decode(sheetPath);
        int firstCaptionTop = StoryboardRenderer.Padding + 540;
        Assert.Multiple(() =>
        {
            Assert.That(cells, Has.Count.EqualTo(frameCount));
            Assert.That(cells.Select(cell => cell.Open().Info.Size), Has.All.EqualTo(new SKSizeI(960, 540)));
            // 3 columns of 960 and 7 rows of 540 plus a 32 px caption, with 16 px of padding and gaps: near 3000 x 4100.
            Assert.That(sheet.Width, Is.EqualTo(2944));
            Assert.That(sheet.Height, Is.EqualTo(4132));
            Assert.That(
                ContainsDarkPixel(sheet, firstCaptionTop, firstCaptionTop + StoryboardRenderer.LabelHeight),
                Is.True
            );
        });
    }

    [Test]
    public async Task Sheet_needs_the_still_files_only_when_it_is_drawn_from_them()
    {
        string directory = TestWorkspace.CreateDirectory();
        string stillPath = Path.Combine(directory, "still.png");
        await using var writer = new StoryboardStillWriter(1, CancellationToken.None);
        await writer.AddAsync(CreateSolidFrame(64, 36, 1, 0, 0), stillPath, "only");
        IReadOnlyList<ContactSheetCell> cells = await writer.CompleteAsync();
        File.Delete(stillPath);
        var renderer = new StoryboardRenderer();

        // Held cells draw with the file gone; the control is the file-based sheet, which cannot.
        Assert.That(renderer.RenderContactSheetPng(cells, StoryboardRenderer.MaxColumns), Is.Not.Empty);
        Assert.Throws<IOException>(() =>
            renderer.RenderContactSheetPng([new RenderStoryboardShot("only", 0, stillPath, VisibilityAnalysis: null)])
        );
    }

    [Test]
    public async Task Held_cells_stay_valid_for_every_sheet_drawn_from_them()
    {
        string directory = TestWorkspace.CreateDirectory();
        await using var writer = new StoryboardStillWriter(2, CancellationToken.None);
        await writer.AddAsync(CreateSolidFrame(64, 36, 1, 0, 0), Path.Combine(directory, "a.png"), "a");
        await writer.AddAsync(CreateSolidFrame(64, 36, 0, 0, 1), Path.Combine(directory, "b.png"), "b");
        IReadOnlyList<ContactSheetCell> cells = await writer.CompleteAsync();
        var renderer = new StoryboardRenderer();

        byte[] fileSheet = renderer.RenderContactSheetPng(
            cells,
            StoryboardRenderer.MaxColumns,
            pngOptions: ImagePreviewEncoder.FastPngOptions
        );
        byte[] preview = renderer.RenderContactSheetPng(
            cells,
            StoryboardRenderer.MaxColumns,
            ImagePreviewEncoder.DefaultMaxLongEdge
        );
        byte[] again = renderer.RenderContactSheetPng(
            cells,
            StoryboardRenderer.MaxColumns,
            pngOptions: ImagePreviewEncoder.FastPngOptions
        );

        Assert.Multiple(() =>
        {
            Assert.That(cells.Select(cell => cell.OwnsOpened), Has.All.False);
            Assert.That(cells.Select(cell => cell.Open().Handle), Has.All.Not.EqualTo(IntPtr.Zero));
            Assert.That(again, Is.EqualTo(fileSheet));
            Assert.That(preview, Is.Not.Empty);
        });
    }

    [Test]
    public async Task A_failed_still_throws_and_every_frame_is_disposed()
    {
        string directory = TestWorkspace.CreateDirectory();

        // A file where a folder is needed: the second still cannot be written.
        string blocker = Path.Combine(directory, "blocker");
        File.WriteAllText(blocker, "not a folder");
        var frames = new List<Bitmap>();

        await using var writer = new StoryboardStillWriter(6, CancellationToken.None);
        await Assert.CatchAsync<IOException>(async () =>
        {
            for (int i = 0; i < 6; i++)
            {
                Bitmap bitmap = CreateLinearFrame(64, 36);
                frames.Add(bitmap);
                string path = i == 1 ? Path.Combine(blocker, "still.png") : Path.Combine(directory, $"still-{i}.png");
                await writer.AddAsync(new RenderedFrameAnalysis(MediaTime.Zero, bitmap, []), path, $"label {i}");
            }

            await writer.CompleteAsync();
        });

        await writer.DisposeAsync();
        Assert.Multiple(() =>
        {
            Assert.That(frames, Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(frames.SkipLast(1).Select(bitmap => bitmap.IsDisposed), Has.All.True);
            Assert.That(Directory.GetDirectories(directory), Is.Empty);
        });
    }

    [Test]
    public async Task A_cancelled_add_leaves_the_frame_with_the_caller()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Bitmap bitmap = CreateLinearFrame(32, 32);
        var frame = new RenderedFrameAnalysis(MediaTime.Zero, bitmap, []);
        await using var writer = new StoryboardStillWriter(1, cancellation.Token);

        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await writer.AddAsync(frame, Path.Combine(TestWorkspace.CreateDirectory(), "still.png"), "cancelled")
        );

        Assert.That(bitmap.IsDisposed, Is.False);
        frame.Dispose();
    }

    [Test]
    public async Task Cancelling_after_stills_were_added_stops_the_sheet_and_frees_the_frames()
    {
        using var cancellation = new CancellationTokenSource();
        string directory = TestWorkspace.CreateDirectory();
        Bitmap bitmap = CreateLinearFrame(32, 32);
        await using var writer = new StoryboardStillWriter(1, cancellation.Token);
        await writer.AddAsync(
            new RenderedFrameAnalysis(MediaTime.Zero, bitmap, []),
            Path.Combine(directory, "still.png"),
            "only"
        );

        await cancellation.CancelAsync();

        await Assert.CatchAsync<OperationCanceledException>(async () => await writer.CompleteAsync());
        Assert.That(bitmap.IsDisposed, Is.True);
    }

    [TestCase(1920, 1080, 4)]
    [TestCase(3840, 2160, 2)]
    [TestCase(16384, 16384, 1)]
    public void Frames_in_flight_are_bounded_by_the_cores_and_the_memory_budget(int width, int height, int memoryLimit)
    {
        int cores = Math.Max(1, Environment.ProcessorCount / 2);

        int limit = StoryboardStillWriter.GetMaxParallelStills(width, height);

        Assert.That(limit, Is.EqualTo(Math.Min(memoryLimit, cores)));
    }

    private static async Task WriteAsync(Bitmap bitmap, string path)
    {
        await using var writer = new StoryboardStillWriter(1, CancellationToken.None);
        await writer.AddAsync(new RenderedFrameAnalysis(MediaTime.Zero, bitmap, []), path, "still");
        await writer.CompleteAsync();
    }

    // As a renderer's snapshot: premultiplied RgbaF16 in linear sRGB, half of it translucent.
    private static Bitmap CreateLinearFrame(int width, int height) =>
        CreateFrame(width, height, CreateTemplatePixels(width, height));

    private static Half[] CreateTemplatePixels(int width, int height)
    {
        var pixels = new Half[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float alpha = x < width / 2 ? 1f : 0.5f;
                int i = (y * width + x) * 4;
                pixels[i] = (Half)(alpha * (x / (float)(width - 1)));
                pixels[i + 1] = (Half)(alpha * (y / (float)(height - 1)));
                pixels[i + 2] = (Half)(alpha * (((x * 7) + (y * 3)) % 64 / 63f));
                pixels[i + 3] = (Half)alpha;
            }
        }

        return pixels;
    }

    private static Bitmap CreateFrame(int width, int height, Half[] template)
    {
        var bitmap = new Bitmap(
            width,
            height,
            BitmapColorType.RgbaF16,
            BitmapAlphaType.Premul,
            BitmapColorSpace.LinearSrgb
        );
        template.CopyTo(bitmap.GetPixelSpan<Half>());
        return bitmap;
    }

    private static RenderedFrameAnalysis CreateSolidFrame(int width, int height, float red, float green, float blue)
    {
        var bitmap = new Bitmap(
            width,
            height,
            BitmapColorType.RgbaF16,
            BitmapAlphaType.Premul,
            BitmapColorSpace.LinearSrgb
        );
        Span<Half> pixels = bitmap.GetPixelSpan<Half>();
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (Half)red;
            pixels[i + 1] = (Half)green;
            pixels[i + 2] = (Half)blue;
            pixels[i + 3] = (Half)1f;
        }

        return new RenderedFrameAnalysis(MediaTime.Zero, bitmap, []);
    }

    private static bool ContainsDarkPixel(SKBitmap bitmap, int topInclusive, int bottomExclusive)
    {
        int top = Math.Clamp(topInclusive, 0, bitmap.Height);
        int bottom = Math.Clamp(bottomExclusive, top, bitmap.Height);
        for (int y = top; y < bottom; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                SKColor pixel = bitmap.GetPixel(x, y);
                if (pixel.Alpha > 0 && pixel.Red < 80 && pixel.Green < 80 && pixel.Blue < 80)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
