using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

// What extract_media_storyboard writes. The tool writes its stills on the thread pool while it reads the next frame, and
// draws the contact sheet from scaled-down copies it keeps in memory. These tests hold the output to what the tool wrote
// before that: the same pixels in the stills, and a sheet made of the same cells.
public sealed class ExtractMediaStoryboardOutputTests
{
    private static readonly PixelSize s_fullHd = new(1920, 1080);

    // The frame a still holds is scaled down to maxLongEdge through MediaFrameComparer.ToMeasurable and written with
    // Bitmap.Save: that is how the tool wrote it before, and it is how the test writes the file to compare with.
    [TestCase(1280, 1280, 720)]
    [TestCase(0, 1920, 1080)]
    public async Task Stills_hold_the_pixels_Bitmap_Save_wrote_for_the_same_frame(
        int maxLongEdge,
        int expectedWidth,
        int expectedHeight
    )
    {
        string workspace = TestWorkspace.CreateDirectory();
        var decoder = new PatternMediaDecoderInfo(s_fullHd);
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                timeSeconds: [0.5, 1.5, 2.5],
                basename: "pixels",
                maxLongEdge: maxLongEdge,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Frames, Has.Count.EqualTo(3));
        foreach (MediaStoryboardFrame frame in result.Value.Frames)
        {
            string expectedPath = Path.Combine(workspace, $"expected-{frame.FrameIndex}.png");
            SaveAsTheToolSavedBefore(
                decoder,
                (int)frame.FrameIndex,
                new PixelSize(expectedWidth, expectedHeight),
                expectedPath
            );

            using SKBitmap expected = SKBitmap.Decode(expectedPath);
            using SKBitmap actual = SKBitmap.Decode(frame.StillPath);
            Assert.Multiple(() =>
            {
                Assert.That(actual.Info.Size, Is.EqualTo(new SKSizeI(expectedWidth, expectedHeight)));
                Assert.That(actual.ColorType, Is.EqualTo(expected.ColorType));
                Assert.That(actual.AlphaType, Is.EqualTo(expected.AlphaType));
                Assert.That(SKColorSpace.Equal(actual.ColorSpace, expected.ColorSpace), Is.True);
                Assert.That(
                    actual.GetPixelSpan().ToArray(),
                    Is.EqualTo(expected.GetPixelSpan().ToArray()),
                    $"The still of frame {frame.FrameIndex}."
                );
            });
        }
    }

    [Test]
    public async Task Stills_and_the_sheet_are_encoded_at_the_fastest_zlib_level()
    {
        string workspace = TestWorkspace.CreateDirectory();
        RenderTools tools = CreateTools(new PatternMediaDecoderInfo(new PixelSize(640, 360)));

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 3,
                basename: "level",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(
                result.Value!.Frames.Select(frame => PngInspector.ZlibLevelFlag(frame.StillPath)),
                Has.All.EqualTo(PngInspector.FastestZlibLevelFlag)
            );
            Assert.That(
                PngInspector.ZlibLevelFlag(result.Value.ContactSheetPath),
                Is.EqualTo(PngInspector.FastestZlibLevelFlag)
            );
        });
    }

    // 20 frames of 1920 x 1080 made a sheet of 46 megapixels: 3 columns of 1920 px, or of 1280 px when the stills were scaled
    // down to the default maxLongEdge, and a row for every 3 frames.
    [TestCase(1280, 1280, 720)]
    [TestCase(0, 1920, 1080)]
    public async Task The_sheet_is_drawn_from_cells_of_at_most_960_px_whatever_the_size_of_the_stills(
        int maxLongEdge,
        int stillWidth,
        int stillHeight
    )
    {
        string workspace = TestWorkspace.CreateDirectory();
        RenderTools tools = CreateTools(new PatternMediaDecoderInfo(s_fullHd));

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 7,
                basename: "cells",
                maxLongEdge: maxLongEdge,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        StoryboardContactSheetLayout layout = StoryboardRenderer.CalculateLayout(7, 960, 540);
        using SKCodec sheet = SKCodec.Create(result.Value!.ContactSheetPath);
        using SKCodec firstStill = SKCodec.Create(result.Value.Frames[0].StillPath);
        Assert.Multiple(() =>
        {
            // The stills keep their size: the cells are copies.
            Assert.That(firstStill.Info.Size, Is.EqualTo(new SKSizeI(stillWidth, stillHeight)));
            Assert.That(sheet.Info.Size, Is.EqualTo(new SKSizeI(layout.Width, layout.Height)));
        });
    }

    // The cell of a scaled-down still is what StoryboardRenderer.CreateCell makes of the still file, to within the rounding of
    // decoding the file into another pixel format.
    [Test]
    public async Task Each_cell_of_the_sheet_is_its_still_scaled_to_the_cell()
    {
        string workspace = TestWorkspace.CreateDirectory();
        RenderTools tools = CreateTools(new PatternMediaDecoderInfo(s_fullHd));

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 4,
                basename: "scaled",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        StoryboardContactSheetLayout layout = StoryboardRenderer.CalculateLayout(4, 960, 540);
        using SKBitmap sheet = SKBitmap.Decode(result.Value!.ContactSheetPath);
        for (int i = 0; i < result.Value.Frames.Count; i++)
        {
            using SKBitmap still = SKBitmap.Decode(result.Value.Frames[i].StillPath);
            using SKBitmap expected = StoryboardRenderer.CreateCell(still);
            int left =
                StoryboardRenderer.Padding + (i % layout.ColumnCount) * (layout.CellWidth + StoryboardRenderer.CellGap);
            int top =
                StoryboardRenderer.Padding
                + (i / layout.ColumnCount)
                    * (layout.ImageHeight + StoryboardRenderer.LabelHeight + StoryboardRenderer.CellGap);

            int largestDifference = LargestChannelDifference(sheet, left, top, expected);

            Assert.That(expected.Info.Size, Is.EqualTo(new SKSizeI(960, 540)));
            Assert.That(largestDifference, Is.LessThanOrEqualTo(1), $"Cell {i}.");
        }
    }

    // A cell is drawn as it is when the still is no larger than the limit, so the sheet is the one that drawing the stills from
    // their files gives, pixel for pixel, labels and all.
    [Test]
    public async Task The_sheet_keeps_its_pixels_when_no_cell_is_scaled()
    {
        string workspace = TestWorkspace.CreateDirectory();
        RenderTools tools = CreateTools(new PatternMediaDecoderInfo(new PixelSize(640, 360)));

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 5,
                basename: "same",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        string fromFiles = Path.Combine(workspace, "sheet-from-files.png");
        new StoryboardRenderer().RenderContactSheet(
            [
                .. result.Value!.Frames.Select(frame => new RenderStoryboardShot(
                    frame.Name,
                    frame.TimeSeconds,
                    frame.StillPath,
                    VisibilityAnalysis: null
                )),
            ],
            fromFiles
        );

        using SKBitmap expected = SKBitmap.Decode(fromFiles);
        using SKBitmap actual = SKBitmap.Decode(result.Value.ContactSheetPath);
        Assert.Multiple(() =>
        {
            Assert.That(actual.Info.Size, Is.EqualTo(expected.Info.Size));
            Assert.That(actual.ColorType, Is.EqualTo(expected.ColorType));
            Assert.That(actual.AlphaType, Is.EqualTo(expected.AlphaType));
            Assert.That(actual.GetPixelSpan().ToArray(), Is.EqualTo(expected.GetPixelSpan().ToArray()));
        });
    }

    // The frame of FFmpeg's reader points into a slot of shared memory that the worker writes the next frame into, and the
    // stills are written after the read returns. A reader that poisons its buffer once the frame is released, and rewrites it
    // for the next read, stands for that slot.
    [Test]
    public async Task Stills_hold_the_frames_as_they_were_read_when_the_reader_reuses_its_memory()
    {
        string workspace = TestWorkspace.CreateDirectory();
        using var decoder = new PatternMediaDecoderInfo(new PixelSize(640, 360), reuseOneBuffer: true);
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 8,
                basename: "reuse",
                maxLongEdge: 0,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Frames, Has.Count.EqualTo(8));
        foreach (MediaStoryboardFrame frame in result.Value.Frames)
        {
            string expectedPath = Path.Combine(workspace, $"expected-{frame.FrameIndex}.png");
            using (
                Bitmap expectedFrame = PatternMediaReader.CreateFrame(new PixelSize(640, 360), (int)frame.FrameIndex)
            )
            {
                Assert.That(expectedFrame.Save(expectedPath, EncodedImageFormat.Png), Is.True);
            }

            using SKBitmap expected = SKBitmap.Decode(expectedPath);
            using SKBitmap actual = SKBitmap.Decode(frame.StillPath);
            Assert.That(
                actual.GetPixelSpan().ToArray(),
                Is.EqualTo(expected.GetPixelSpan().ToArray()),
                $"The still of frame {frame.FrameIndex}."
            );
        }
    }

    [Test]
    public async Task A_frame_that_cannot_be_read_stops_the_call_with_every_earlier_still_whole_and_nothing_staged()
    {
        string workspace = TestWorkspace.CreateDirectory();
        // Frames 15, 45 and 75 are sampled; the second cannot be read while the first is still being written.
        var decoder = new PatternMediaDecoderInfo(s_fullHd) { FailAtFrame = 45 };
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                outputDirectory,
                sampleCount: 3,
                basename: "broken",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
            Assert.That(Directory.GetDirectories(outputDirectory), Is.Empty);
            Assert.That(Directory.GetFiles(outputDirectory, "*.png"), Has.Length.LessThanOrEqualTo(1));
            foreach (string still in Directory.GetFiles(outputDirectory, "*.png"))
            {
                using SKBitmap decoded = SKBitmap.Decode(still);
                Assert.That(decoded, Is.Not.Null, still);
            }

            Assert.That(File.Exists(Path.Combine(outputDirectory, "broken-contact-sheet.png")), Is.False);
        });
    }

    // The second frame is read while the first is being written, and the call is cancelled with it.
    [Test]
    public async Task A_call_cancelled_while_frames_are_being_written_leaves_no_sheet_and_gives_every_frame_back()
    {
        string workspace = TestWorkspace.CreateDirectory();
        using var cancellation = new CancellationTokenSource();
        var decoder = new PatternMediaDecoderInfo(s_fullHd)
        {
            OnRead = frame =>
            {
                if (frame == 45)
                {
                    cancellation.Cancel();
                }
            },
        };
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                outputDirectory,
                sampleCount: 3,
                basename: "cancelled",
                cancellationToken: cancellation.Token
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(decoder.ReadFrames, Is.GreaterThanOrEqualTo(2));
            Assert.That(decoder.ReleasedFrames, Is.EqualTo(decoder.ReadFrames));
            Assert.That(Directory.GetDirectories(outputDirectory), Is.Empty);
            Assert.That(File.Exists(Path.Combine(outputDirectory, "cancelled-contact-sheet.png")), Is.False);
            foreach (string still in Directory.GetFiles(outputDirectory, "*.png"))
            {
                using SKBitmap decoded = SKBitmap.Decode(still);
                Assert.That(decoded, Is.Not.Null, still);
            }
        });
    }

    // The preview is the whole sheet, its labels, gaps and padding with it, scaled down to the preview limit, so that its frames stay
    // visible however many there are. With 48 frames the captions, gaps and padding alone take 784 px, more than the limit, so a
    // sheet that shrank only its pictures to fit would leave nothing of them. The reference video makes a new shot at every frame,
    // each of one flat color out of four in turn, so the pixel at the middle of a cell tells which frame it holds.
    [TestCase(3)]
    [TestCase(48)]
    public async Task The_image_content_is_the_whole_sheet_scaled_down_to_the_preview_limit(int sampleCount)
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = Path.Combine(workspace, "reference.testmedia");
        File.WriteAllBytes(video, []);
        var decoder = new ReferenceMediaDecoderInfo
        {
            FrameSize = new PixelSize(1280, 720),
            ShotStarts = [.. Enumerable.Range(1, 89)],
        };
        RenderTools tools = CreateTools(decoder);

        CallToolResult call = await tools.ExtractMediaStoryboard(
            video,
            Path.Combine(workspace, "storyboard"),
            sampleCount: sampleCount,
            basename: "preview",
            returnImageContent: true,
            cancellationToken: CancellationToken.None
        );

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(call);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        MediaStoryboardResponse response = result.Value!;
        Assert.That(response.Frames, Has.Count.EqualTo(sampleCount));
        ImageContentBlock image = call.Content.OfType<ImageContentBlock>().Single();
        using SKBitmap preview = SKBitmap.Decode(image.DecodedData.ToArray());
        StoryboardContactSheetLayout layout = StoryboardRenderer.CalculateLayout(sampleCount, 960, 540);
        using SKCodec sheet = SKCodec.Create(response.ContactSheetPath);
        double scaleX = preview.Width / (double)layout.Width;
        double scaleY = preview.Height / (double)layout.Height;
        // The colors of the first four shots of the reference video; the next shots repeat them.
        (byte Red, byte Green, byte Blue)[] shotColors = [(200, 80, 40), (40, 180, 90), (50, 90, 200), (220, 210, 200)];
        Assert.Multiple(() =>
        {
            Assert.That(sheet.Info.Size, Is.EqualTo(new SKSizeI(layout.Width, layout.Height)));
            Assert.That(Math.Max(preview.Width, preview.Height), Is.EqualTo(ImagePreviewEncoder.DefaultMaxLongEdge));
            // A frame of the preview is tens of pixels high, not one.
            Assert.That(layout.ImageHeight * scaleY, Is.GreaterThan(30));
            for (int i = 0; i < response.Frames.Count; i++)
            {
                (byte red, byte green, byte blue) = shotColors[(int)(response.Frames[i].FrameIndex % 4)];
                int x = (int)(
                    (
                        StoryboardRenderer.Padding
                        + (i % layout.ColumnCount) * (layout.CellWidth + StoryboardRenderer.CellGap)
                        + layout.CellWidth / 2
                    ) * scaleX
                );
                int y = (int)(
                    (
                        StoryboardRenderer.Padding
                        + (i / layout.ColumnCount)
                            * (layout.ImageHeight + StoryboardRenderer.LabelHeight + StoryboardRenderer.CellGap)
                        + layout.ImageHeight / 2
                    ) * scaleY
                );
                SKColor cell = preview.GetPixel(x, y);
                Assert.That(cell.Red, Is.EqualTo(red).Within(6), $"Red of cell {i}.");
                Assert.That(cell.Green, Is.EqualTo(green).Within(6), $"Green of cell {i}.");
                Assert.That(cell.Blue, Is.EqualTo(blue).Within(6), $"Blue of cell {i}.");
            }
        });
    }

    // The largest difference, over the red, green and blue channels, between the cell and the part of the sheet at (left, top).
    // The sheet strokes a border over the edge of each cell, so the outermost pixels are left out.
    private static int LargestChannelDifference(SKBitmap sheet, int left, int top, SKBitmap cell)
    {
        const int Border = 2;
        int largest = 0;
        for (int y = Border; y < cell.Height - Border; y++)
        {
            for (int x = Border; x < cell.Width - Border; x++)
            {
                SKColor expected = cell.GetPixel(x, y);
                SKColor actual = sheet.GetPixel(left + x, top + y);
                largest = Math.Max(largest, Math.Abs(actual.Red - expected.Red));
                largest = Math.Max(largest, Math.Abs(actual.Green - expected.Green));
                largest = Math.Max(largest, Math.Abs(actual.Blue - expected.Blue));
            }
        }

        return largest;
    }

    private static void SaveAsTheToolSavedBefore(
        PatternMediaDecoderInfo decoder,
        int frameIndex,
        PixelSize stillSize,
        string path
    )
    {
        using MediaReader reader = decoder.Open("pattern.patternmedia", new MediaOptions(MediaMode.Video))!;
        Assert.That(reader.ReadVideo(frameIndex, out Ref<Bitmap>? frame), Is.True);
        using (frame)
        {
            Bitmap source = frame.Value;
            Bitmap? scaled = null;
            try
            {
                if (stillSize.Width != source.Width || stillSize.Height != source.Height)
                {
                    scaled = MediaFrameComparer.ToMeasurable(
                        source,
                        new PixelRect(0, 0, source.Width, source.Height),
                        stillSize
                    );
                }

                Assert.That((scaled ?? source).Save(path, EncodedImageFormat.Png), Is.True);
            }
            finally
            {
                scaled?.Dispose();
            }
        }
    }

    private static RenderTools CreateTools(IDecoderInfo decoder)
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        return TestRenderTools.Create(new AgentSessionManager(), decoders: decoders);
    }

    private static string WriteVideo(string workspace)
    {
        string path = Path.Combine(workspace, "pattern.patternmedia");
        File.WriteAllBytes(path, []);
        return path;
    }

    // A video of 90 frames at 30 fps, of frames that differ from each other and hold detail in every pixel, so that a scale
    // by another filter, a skipped conversion or a frame read from the wrong place changes pixels.
    private sealed class PatternMediaDecoderInfo(PixelSize frameSize, bool reuseOneBuffer = false)
        : IDecoderInfo,
            IDisposable
    {
        private PatternMediaReader? _reader;
        private int _readFrames;
        private int _releasedFrames;

        public string Name => "Pattern Media Test Decoder";

        public int? FailAtFrame { get; set; }

        // Called with the index of each frame a reader is asked for, before it answers.
        public Action<int>? OnRead { get; set; }

        // Frames handed out, and frames given back, which the tool does once it has what it needs of each.
        public int ReadFrames => Volatile.Read(ref _readFrames);

        public int ReleasedFrames => Volatile.Read(ref _releasedFrames);

        public MediaReader? Open(string file, MediaOptions options)
        {
            if (!Path.GetExtension(file).Equals(".patternmedia", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return _reader = new PatternMediaReader(
                frameSize,
                reuseOneBuffer,
                FailAtFrame,
                frame => OnRead?.Invoke(frame),
                () => Interlocked.Increment(ref _readFrames),
                () => Interlocked.Increment(ref _releasedFrames)
            );
        }

        public IEnumerable<string> VideoExtensions() => [".patternmedia"];

        public IEnumerable<string> AudioExtensions() => [];

        public void Dispose() => _reader?.Dispose();
    }

    private sealed unsafe class PatternMediaReader : MediaReader
    {
        private const int FrameCount = 90;

        private readonly PixelSize _frameSize;
        private readonly int? _failAtFrame;
        private readonly Action<int> _onRead;
        private readonly Action _onFrameRead;
        private readonly Action _onFrameReleased;
        private readonly VideoStreamInfo _videoInfo;
        private readonly AudioStreamInfo _audioInfo = new("pattern-test", Rational.Zero, 44100, 2);
        private readonly IntPtr _buffer;

        public PatternMediaReader(
            PixelSize frameSize,
            bool reuseOneBuffer,
            int? failAtFrame,
            Action<int> onRead,
            Action onFrameRead,
            Action onFrameReleased
        )
        {
            _frameSize = frameSize;
            _failAtFrame = failAtFrame;
            _onRead = onRead;
            _onFrameRead = onFrameRead;
            _onFrameReleased = onFrameReleased;
            _videoInfo = new VideoStreamInfo("pattern-test", FrameCount, frameSize, new Rational(30, 1));
            if (reuseOneBuffer)
            {
                _buffer = Marshal.AllocHGlobal(frameSize.Width * frameSize.Height * 4);
            }
        }

        public override VideoStreamInfo VideoInfo => _videoInfo;

        public override AudioStreamInfo AudioInfo => _audioInfo;

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public static Bitmap CreateFrame(PixelSize size, int frame)
        {
            var bitmap = new Bitmap(
                size.Width,
                size.Height,
                BitmapColorType.Bgra8888,
                BitmapAlphaType.Unpremul,
                BitmapColorSpace.Srgb
            );
            Fill(bitmap.GetPixelSpan(), size, frame);
            return bitmap;
        }

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            _onRead(frame);
            if (frame < 0 || frame >= FrameCount || frame == _failAtFrame)
            {
                image = null;
                return false;
            }

            _onFrameRead();
            if (_buffer == IntPtr.Zero)
            {
                image = Ref<Bitmap>.Create(CreateFrame(_frameSize, frame), onRelease: _onFrameReleased);
                return true;
            }

            // The one buffer the reader has: this read overwrites what the last one returned.
            int byteCount = _frameSize.Width * _frameSize.Height * 4;
            Fill(new Span<byte>((void*)_buffer, byteCount), _frameSize, frame);
            var info = new SKImageInfo(
                _frameSize.Width,
                _frameSize.Height,
                SKColorType.Bgra8888,
                SKAlphaType.Unpremul,
                BitmapColorSpace.Srgb.SKColorSpace
            );
            var skBitmap = new SKBitmap();
            if (!skBitmap.InstallPixels(info, _buffer, _frameSize.Width * 4))
            {
                skBitmap.Dispose();
                throw new InvalidOperationException("Failed to install the pixels of the reused buffer.");
            }

            // The slot goes back to its owner when the frame is released, which then writes into it again.
            image = Ref<Bitmap>.Create(new Bitmap(skBitmap), onRelease: () =>
            {
                new Span<byte>((void*)_buffer, byteCount).Fill(0xEE);
                _onFrameReleased();
            });
            return true;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (_buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buffer);
            }

            base.Dispose(disposing);
        }

        // Blue and green are gradients across and down the frame, and red runs in diagonal stripes that move with the frame.
        private static void Fill(Span<byte> pixels, PixelSize size, int frame)
        {
            for (int y = 0; y < size.Height; y++)
            {
                for (int x = 0; x < size.Width; x++)
                {
                    int i = (y * size.Width + x) * 4;
                    pixels[i] = (byte)(x * 255 / (size.Width - 1));
                    pixels[i + 1] = (byte)(y * 255 / (size.Height - 1));
                    pixels[i + 2] = (byte)((frame * 37 + x * 3 + y * 5) & 0xFF);
                    pixels[i + 3] = 255;
                }
            }
        }
    }
}
