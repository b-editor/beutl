using System.Buffers.Binary;
using System.Text;
using Beutl.Extensibility;
using Beutl.FFmpegWorker.Encoding;
using Beutl.Media;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture]
public sealed class EncodingContainerOptionsTests
{
    // The max_packet_size that FFmpeg's file protocol sets for a file opened for writing (libavformat/file.c). A larger
    // write fails with EIO.
    private const int FileProtocolMaxPacketSize = 262144;

    private string _workDir = string.Empty;

    [OneTimeSetUp]
    public void OneTimeSetUp() => FFmpegTestHelpers.RequireFFmpeg();

    [SetUp]
    public void SetUp()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "beutl-ffmpeg-container-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_workDir, recursive: true);

    [Test]
    public void Encoder_open_leaves_only_unconsumed_options_in_the_dictionary()
    {
        MediaCodec? codec = MediaCodec.FindEncoder("libx264");
        if (codec == null)
            Assert.Ignore("This FFmpeg build has no libx264 encoder.");
        var options = new MediaDictionary(
            new[] { KeyValuePair.Create("g", "30"), KeyValuePair.Create("no_such_option", "1") }
        );
        using (
            MediaEncoder encoder = MediaEncoder.Create(
                codec,
                context =>
                {
                    context.Width = 64;
                    context.Height = 64;
                    context.TimeBase = new AVRational { num = 1, den = 30 };
                    context.Framerate = new AVRational { num = 30, den = 1 };
                    context.PixFmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
                    context.BitRate = 1_000_000;
                },
                options
            )
        )
        {
            Assert.Multiple(() =>
            {
                Assert.That(options.ContainsKey("no_such_option"), Is.True);
                Assert.That(options.ContainsKey("g"), Is.False);
            });
        }
    }

    [Test]
    public async Task Faststart_container_option_moves_moov_before_mdat()
    {
        string faststartPath = Path.Combine(_workDir, "faststart.mp4");
        RequireDefaultEncoders(faststartPath);
        var faststart = CreateMp4Controller(
            faststartPath,
            rejectUnknownOptions: true,
            new() { ["movflags"] = "+faststart" }
        );
        await EncodeAsync(faststart);

        string plainPath = Path.Combine(_workDir, "plain.mp4");
        var plain = CreateMp4Controller(plainPath, rejectUnknownOptions: true);
        await EncodeAsync(plain);

        string[] faststartBoxes = ReadTopLevelBoxTypes(faststartPath);
        string[] plainBoxes = ReadTopLevelBoxTypes(plainPath);
        Assert.Multiple(() =>
        {
            Assert.That(faststartBoxes, Does.Contain("moov").And.Contain("mdat"));
            Assert.That(Array.IndexOf(faststartBoxes, "moov"), Is.LessThan(Array.IndexOf(faststartBoxes, "mdat")));
            Assert.That(plainBoxes, Does.Contain("moov").And.Contain("mdat"));
            Assert.That(Array.IndexOf(plainBoxes, "moov"), Is.GreaterThan(Array.IndexOf(plainBoxes, "mdat")));
        });
    }

    // libx264 at crf 1 keeps noise nearly whole, so each picture is a packet over the 256 KiB that FFmpeg's file protocol
    // takes in one write. An export with container options opens the file by its path, and MediaMuxer.Create(path) opens
    // it with AVIO_FLAG_DIRECT, which hands every packet to that protocol as it is: the first such packet failed with EIO.
    [TestCase("movflags", "+faststart", true)]
    [TestCase("avoid_negative_ts", "auto", false)]
    public async Task A_packet_over_the_file_protocol_write_limit_is_written_when_container_options_are_set(
        string option,
        string value,
        bool moovFirst
    )
    {
        if (MediaCodec.FindEncoder("libx264") == null)
            Assert.Ignore("This FFmpeg build has no libx264 encoder.");
        string outputPath = Path.Combine(_workDir, "large-packets.mp4");
        RequireDefaultEncoders(outputPath);
        const int width = 1280,
            height = 720,
            frameCount = 3;
        var frameRate = new Rational(30, 1);
        var controller = FFmpegTestHelpers.CreateController(
            outputPath,
            new PixelSize(width, height),
            frameRate,
            sampleRate: 44100,
            channels: 2
        );
        controller.ContainerOptions = new() { [option] = value };
        controller.VideoSettings.Codec.Value = new CodecRecord("libx264", "H.264");
        controller.VideoSettings.Options.Value.Clear();
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("preset", "ultrafast"));
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("crf", "1"));

        using var frames = new NoiseFrameProvider(frameCount, frameRate, width, height);
        using var samples = new SineSampleProvider(4410, 44100);
        await controller.Encode(frames, samples, CancellationToken.None);

        // Read the packets back, so the test cannot pass on a scene that never produced one over the limit.
        (int packetCount, int largestPacket) = ReadVideoPacketSizes(outputPath);
        string[] boxes = ReadTopLevelBoxTypes(outputPath);
        Assert.Multiple(() =>
        {
            Assert.That(packetCount, Is.EqualTo(frameCount));
            Assert.That(
                largestPacket,
                Is.GreaterThan(FileProtocolMaxPacketSize),
                $"The largest video packet is {largestPacket} bytes."
            );
            Assert.That(boxes, Does.Contain("moov").And.Contain("mdat"));
            Assert.That(Array.IndexOf(boxes, "moov") < Array.IndexOf(boxes, "mdat"), Is.EqualTo(moovFirst));
            Assert.That(controller.Warnings, Is.Empty);
        });
    }

    [Test]
    public async Task A_failed_open_with_container_options_reports_the_ffmpeg_error()
    {
        string outputPath = Path.Combine(_workDir, "missing-folder", "out.mp4");
        var controller = CreateMp4Controller(
            outputPath,
            rejectUnknownOptions: true,
            new() { ["movflags"] = "+faststart" }
        );

        FFmpegException? exception = await Assert.ThrowsAsync<FFmpegException>(async () =>
            await EncodeAsync(controller)
        );

        Assert.Multiple(() =>
        {
            // AVERROR(ENOENT): the folder the file would go into does not exist.
            Assert.That(exception!.ErrorCode, Is.EqualTo(-2));
            Assert.That(File.Exists(outputPath), Is.False);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Unknown_container_option_fails_when_strict_and_warns_otherwise(bool rejectUnknownOptions)
    {
        string outputPath = Path.Combine(_workDir, "unknown-container.mp4");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions, new() { ["no_such_mux_option"] = "1" });

        if (rejectUnknownOptions)
        {
            InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await EncodeAsync(controller)
            );
            Assert.That(
                exception!.Message,
                Is.EqualTo("The mp4 muxer does not know the option(s): no_such_mux_option.")
            );
        }
        else
        {
            await EncodeAsync(controller);

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(outputPath), Is.True);
                Assert.That(
                    controller.Warnings,
                    Is.EqualTo(new[] { "The mp4 muxer ignored the option(s): no_such_mux_option." })
                );
            });
        }
    }

    [Test]
    public async Task Unknown_video_option_fails_when_strict()
    {
        if (MediaCodec.FindEncoder("libx264") == null)
            Assert.Ignore("This FFmpeg build has no libx264 encoder.");
        string outputPath = Path.Combine(_workDir, "unknown-video.mp4");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: true);
        controller.VideoSettings.Codec.Value = new CodecRecord("libx264", "H.264");
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("no_such_option", "1"));
        controller.ExplicitVideoOptions = ["no_such_option"];

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EncodeAsync(controller)
        );

        Assert.That(exception!.Message, Is.EqualTo("The libx264 encoder does not know the option(s): no_such_option."));
    }

    [Test]
    public async Task Known_video_option_succeeds_when_strict()
    {
        if (MediaCodec.FindEncoder("libx264") == null)
            Assert.Ignore("This FFmpeg build has no libx264 encoder.");
        string outputPath = Path.Combine(_workDir, "known-video.mp4");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: true);
        controller.VideoSettings.Codec.Value = new CodecRecord("libx264", "H.264");
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("g", "30"));

        await EncodeAsync(controller);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(outputPath), Is.True);
            Assert.That(controller.Warnings, Is.Empty);
        });
    }

    [Test]
    public async Task Unparsable_video_option_fails_when_strict()
    {
        if (MediaCodec.FindEncoder("libx264") == null)
            Assert.Ignore("This FFmpeg build has no libx264 encoder.");
        string outputPath = Path.Combine(_workDir, "invalid-video.mp4");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: true);
        controller.VideoSettings.Codec.Value = new CodecRecord("libx264", "H.264");
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("g", "abc"));
        controller.ExplicitVideoOptions = ["g"];

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EncodeAsync(controller)
        );

        Assert.That(exception!.Message, Is.EqualTo("The libx264 encoder cannot use 'abc' for 'g'."));
    }

    // The defaults suit libx264; an encoder without crf, such as prores_ks, leaves the default out instead of failing.
    [Test]
    public async Task Strict_check_leaves_out_defaults_the_chosen_encoder_lacks()
    {
        if (MediaCodec.FindEncoder("prores_ks") == null)
            Assert.Ignore("This FFmpeg build has no prores_ks encoder.");
        string outputPath = Path.Combine(_workDir, "prores.mov");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: true);
        controller.VideoSettings.Codec.Value = new CodecRecord("prores_ks", "ProRes");

        await EncodeAsync(controller);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(outputPath), Is.True);
            Assert.That(controller.VideoCodecName, Is.EqualTo("prores_ks"));
            Assert.That(controller.WrittenVideoOptions!.Keys, Does.Not.Contain("crf"));
        });
    }

    [Test]
    public async Task Strict_check_fails_on_an_option_the_caller_named_that_the_encoder_lacks()
    {
        if (MediaCodec.FindEncoder("prores_ks") == null)
            Assert.Ignore("This FFmpeg build has no prores_ks encoder.");
        string outputPath = Path.Combine(_workDir, "prores-crf.mov");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: true);
        controller.VideoSettings.Codec.Value = new CodecRecord("prores_ks", "ProRes");
        controller.ExplicitVideoOptions = ["crf"];

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EncodeAsync(controller)
        );

        Assert.That(exception!.Message, Is.EqualTo("The prores_ks encoder does not know the option(s): crf."));
    }

    // libopus takes 16-bit or packed float samples, not the planar float the settings default to.
    [Test]
    public async Task An_audio_encoder_picks_its_own_sample_format_when_none_is_set()
    {
        if (MediaCodec.FindEncoder("libopus") == null)
            Assert.Ignore("This FFmpeg build has no libopus encoder.");
        string outputPath = Path.Combine(_workDir, "opus.mkv");
        RequireDefaultEncoders(outputPath);
        var controller = FFmpegTestHelpers.CreateController(
            outputPath,
            new PixelSize(64, 64),
            new Rational(30, 1),
            sampleRate: 48000,
            channels: 2
        );
        controller.AudioSettings.Codec.Value = new CodecRecord("libopus", "Opus");
        controller.AudioSettings.Format.Value = FFmpegAudioEncoderSettings.AudioFormat.Default;

        using var frames = new GradientFrameProvider(3, new Rational(30, 1), 64, 64);
        using var samples = new SineSampleProvider(4800, 48000);
        await controller.Encode(frames, samples, CancellationToken.None);

        Assert.That(controller.AudioCodecName, Is.EqualTo("libopus"));
    }

    [Test]
    public async Task The_written_options_and_color_tags_are_reported()
    {
        string outputPath = Path.Combine(_workDir, "tags.mp4");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: false);
        // The encoder ignores an option it does not know, so the report leaves it out.
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("no_such_option", "1"));
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("g", "30"));

        await EncodeAsync(controller);

        Assert.Multiple(() =>
        {
            Assert.That(controller.ColorPrimariesName, Is.EqualTo("bt709"));
            Assert.That(controller.ColorTransferName, Is.EqualTo("bt709"));
            Assert.That(controller.ColorMatrixName, Is.EqualTo("bt709"));
            Assert.That(controller.ColorRangeName, Is.EqualTo("tv"));
            Assert.That(controller.WrittenVideoOptions, Does.ContainKey("g"));
            Assert.That(controller.WrittenVideoOptions, Does.Not.ContainKey("no_such_option"));
        });
    }

    // An encoder option such as color_primaries is applied when the encoder opens, so the report reads the tags after it.
    [Test]
    public async Task A_color_tag_set_by_an_encoder_option_is_reported()
    {
        string outputPath = Path.Combine(_workDir, "bt2020.mp4");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: false);
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("color_primaries", "bt2020"));

        await EncodeAsync(controller);

        Assert.That(controller.ColorPrimariesName, Is.EqualTo("bt2020"));
    }

    [Test]
    public async Task Default_mp4_reports_the_resolved_encoder_and_pixel_format()
    {
        string outputPath = Path.Combine(_workDir, "default.mp4");
        RequireDefaultEncoders(outputPath);
        OutputFormat format = OutputFormat.GuessFormat(null, outputPath, null);
        MediaCodec videoCodec = MediaCodec.FindEncoder(format.VideoCodec)
            ?? throw new AssertionException($"No default video encoder for {format.Name}.");
        MediaCodec audioCodec = MediaCodec.FindEncoder(format.AudioCodec)
            ?? throw new AssertionException($"No default audio encoder for {format.Name}.");
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: true);

        await EncodeAsync(controller);

        Assert.Multiple(() =>
        {
            Assert.That(controller.VideoCodecName, Is.EqualTo(videoCodec.Name));
            Assert.That(controller.ResolvedPixelFormatName, Is.EqualTo("yuv420p"));
            Assert.That(controller.AudioCodecName, Is.EqualTo(audioCodec.Name));
            Assert.That(controller.AudioBitrate, Is.GreaterThan(0));
        });
    }

    [TestCase("yuv420p", true)]
    [TestCase("no_such_pix_fmt", false)]
    public async Task Requested_pixel_format_name_is_resolved_and_unknown_names_fail(string name, bool succeeds)
    {
        if (MediaCodec.FindEncoder("libx264") == null)
            Assert.Ignore("This FFmpeg build has no libx264 encoder.");
        string outputPath = Path.Combine(_workDir, "pixfmt.mp4");
        RequireDefaultEncoders(outputPath);
        var controller = CreateMp4Controller(outputPath, rejectUnknownOptions: true);
        controller.VideoSettings.Codec.Value = new CodecRecord("libx264", "H.264");
        controller.PixelFormatName = name;

        if (succeeds)
        {
            await EncodeAsync(controller);

            Assert.That(controller.ResolvedPixelFormatName, Is.EqualTo(name));
        }
        else
        {
            InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await EncodeAsync(controller)
            );

            Assert.That(exception!.Message, Is.EqualTo($"Unknown pixel format '{name}'."));
        }
    }

    private FFmpegEncodingController CreateMp4Controller(
        string outputPath,
        bool rejectUnknownOptions,
        Dictionary<string, string>? containerOptions = null
    )
    {
        var controller = FFmpegTestHelpers.CreateController(
            outputPath,
            new PixelSize(64, 64),
            new Rational(30, 1),
            sampleRate: 44100,
            channels: 2
        );
        controller.RejectUnknownOptions = rejectUnknownOptions;
        if (containerOptions != null)
            controller.ContainerOptions = containerOptions;
        return controller;
    }

    private static async Task EncodeAsync(FFmpegEncodingController controller)
    {
        using var frames = new GradientFrameProvider(3, new Rational(30, 1), 64, 64);
        using var samples = new SineSampleProvider(4410, 44100);
        await controller.Encode(frames, samples, CancellationToken.None);
    }

    private static void RequireDefaultEncoders(string outputPath)
    {
        OutputFormat format = OutputFormat.GuessFormat(null, outputPath, null);
        if (MediaCodec.FindEncoder(format.VideoCodec) == null || MediaCodec.FindEncoder(format.AudioCodec) == null)
            Assert.Ignore($"This FFmpeg build has no default encoders for {Path.GetExtension(outputPath)}.");
    }

    private static string[] ReadTopLevelBoxTypes(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        var types = new List<string>();
        int offset = 0;
        while (offset + 8 <= bytes.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            string type = System.Text.Encoding.ASCII.GetString(bytes, offset + 4, 4);
            types.Add(type);
            long boxSize;
            if (size == 1)
            {
                if (offset + 16 > bytes.Length)
                    break;
                boxSize = (long)
                    Math.Min(
                        BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(offset + 8, 8)),
                        (ulong)(bytes.Length - offset)
                    );
            }
            else if (size == 0)
            {
                break;
            }
            else
            {
                boxSize = size;
            }

            if (boxSize < 8)
                break;
            offset += (int)boxSize;
        }

        return [.. types];
    }

    private static (int Count, int LargestSize) ReadVideoPacketSizes(string path)
    {
        using var demuxer = MediaDemuxer.Open(path);
        MediaStream video = demuxer.Single(s => s.CodecparRef.codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO);
        using var packet = new MediaPacket();
        int count = 0,
            largest = 0;
        foreach (MediaPacket read in demuxer.ReadPackets(packet))
        {
            if (read.StreamIndex != video.Index)
                continue;
            count++;
            largest = Math.Max(largest, read.Size);
        }

        return (count, largest);
    }

    // A new random picture per frame, with opaque alpha so that no premultiplication thins it out.
    private sealed class NoiseFrameProvider(long frameCount, Rational frameRate, int width, int height) : IFrameProvider
    {
        private readonly Random _random = new(5770);
        private long _nextFrame;

        public long FrameCount => frameCount;

        public Rational FrameRate => frameRate;

        public ValueTask<Bitmap?> ReadNextFrame()
        {
            if (_nextFrame >= frameCount)
                return ValueTask.FromResult<Bitmap?>(null);

            _nextFrame++;
            var bitmap = new Bitmap(width, height);
            for (int y = 0; y < height; y++)
            {
                Span<byte> row = bitmap.GetRow(y);
                _random.NextBytes(row);
                for (int x = 3; x < row.Length; x += 4)
                    row[x] = 255;
            }

            return ValueTask.FromResult<Bitmap?>(bitmap);
        }

        public void Dispose() { }
    }
}
