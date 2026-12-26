using System.Runtime.InteropServices;
using Beutl.Extensibility;
using Beutl.FFmpegWorker.Encoding;
using Beutl.Media;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;

namespace Beutl.FFmpegWorker.Tests;

// An export that stops before its encode loop ends, by a cancellation or by an error, still holds pictures inside the
// video encoder: libx264 keeps a lookahead and B-frames until it is flushed. Each of those packets has to go into the
// video stream. MediaMuxer.FlushCodecs wrote all of them to stream 0, which is the audio stream of an MP4, where the
// muxer refused them with "non monotonically increasing dts" and the file lost its last pictures.
[TestFixture, NonParallelizable]
public sealed class EncodingEarlyStopTests
{
    private const int Width = 64;
    private const int Height = 64;
    private const int SampleRate = 44100;

    // Fewer than the 40 frames of libx264's lookahead, so no packet has left the encoder when the export stops.
    private const int FramesBeforeStop = 12;
    private const string StopMessage = "The scene failed to render.";

    private static readonly Rational s_frameRate = new(30, 1);

    private string _workDir = string.Empty;

    [OneTimeSetUp]
    public void OneTimeSetUp() => FFmpegTestHelpers.RequireFFmpeg();

    [SetUp]
    public void SetUp()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "beutl-ffmpeg-early-stop-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_workDir, recursive: true);
        }
        catch
        { /* best-effort cleanup */
        }
    }

    [Test]
    public async Task A_cancelled_export_flushes_each_encoder_into_its_own_stream()
    {
        string outputPath = Path.Combine(_workDir, "cancelled.mp4");
        FFmpegEncodingController controller = CreateController(outputPath);
        using var cts = new CancellationTokenSource();
        using var frames = new StoppingFrameProvider(FramesBeforeStop, cts);
        using var samples = new SineSampleProvider(SampleRate * 2, SampleRate);
        using var log = new NativeLogCapture();

        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await controller.Encode(frames, samples, cts.Token)
        );

        AssertEveryFrameIsInTheVideoStream(outputPath, FramesBeforeStop, log);
    }

    [Test]
    public async Task An_export_that_fails_flushes_each_encoder_into_its_own_stream()
    {
        string outputPath = Path.Combine(_workDir, "failed.mp4");
        FFmpegEncodingController controller = CreateController(outputPath);
        using var frames = new StoppingFrameProvider(FramesBeforeStop, cancelAfter: null);
        using var samples = new SineSampleProvider(SampleRate * 2, SampleRate);
        using var log = new NativeLogCapture();

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await controller.Encode(frames, samples, CancellationToken.None)
        );

        // Finishing the file must not replace the error that stopped the export.
        Assert.That(exception!.Message, Is.EqualTo(StopMessage));
        AssertEveryFrameIsInTheVideoStream(outputPath, FramesBeforeStop, log);
    }

    // The encode loop has flushed both encoders by the time it ends, so there is nothing left for the final flush.
    [Test]
    public async Task A_completed_export_writes_each_packet_once()
    {
        string outputPath = Path.Combine(_workDir, "completed.mp4");
        FFmpegEncodingController controller = CreateController(outputPath);
        using var frames = new GradientFrameProvider(FramesBeforeStop, s_frameRate, Width, Height);
        using var samples = new SineSampleProvider(SampleRate * FramesBeforeStop / 30, SampleRate);
        using var log = new NativeLogCapture();

        await controller.Encode(frames, samples, CancellationToken.None);

        AssertEveryFrameIsInTheVideoStream(outputPath, FramesBeforeStop, log);
    }

    private static FFmpegEncodingController CreateController(string outputPath)
    {
        if (MediaCodec.FindEncoder("libx264") == null)
            Assert.Ignore("This FFmpeg build has no libx264 encoder.");
        if (MediaCodec.FindEncoder("aac") == null)
            Assert.Ignore("This FFmpeg build has no AAC encoder.");

        FFmpegEncodingController controller = FFmpegTestHelpers.CreateController(
            outputPath,
            new PixelSize(Width, Height),
            s_frameRate,
            SampleRate,
            channels: 2
        );
        // The audio encoder is added first, so the audio is stream 0 and the video stream 1.
        controller.VideoSettings.Codec.Value = new CodecRecord("libx264", "H.264");
        controller.AudioSettings.Codec.Value = new CodecRecord("aac", "AAC");
        // With the default keyframe interval of 12 frames libx264 looks ahead 12 frames, which a dozen pictures would just
        // fill. A long interval leaves it the 40 frames of its default.
        controller.VideoSettings.KeyframeRate.Value = 250;
        return controller;
    }

    // Reads the file with FFmpeg, which needs its trailer to open an MP4, and checks every packet by its stream.
    private static void AssertEveryFrameIsInTheVideoStream(string path, int frames, NativeLogCapture log)
    {
        // What FFmpeg logged, for the report of a failure.
        foreach (string line in log.Lines)
            TestContext.Out.Write("ffmpeg: " + line);

        using MediaDemuxer demuxer = MediaDemuxer.Open(path);
        MediaStream? video = demuxer.FirstOrDefault(s => s.CodecparRef.codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO);
        MediaStream? audio = demuxer.FirstOrDefault(s => s.CodecparRef.codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO);

        Assert.Multiple(() =>
        {
            Assert.That(
                log.Lines.Where(line => line.Contains("non monotonically increasing dts")),
                Is.Empty,
                "The muxer refused no packet."
            );
            // An MP4 leaves out a track that holds no packet.
            Assert.That(video, Is.Not.Null, "The file has a video stream.");
            Assert.That(audio, Is.Not.Null, "The file has an audio stream.");
            if (video is null || audio is null)
                return;

            var videoDts = new List<long>();
            var audioDts = new List<long>();
            long decodedFrames = 0;
            using (MediaDecoder decoder = MediaDecoder.CreateDecoder(video.CodecparRef))
            using (var frame = new MediaFrame())
            {
                // The demuxer ends with an empty packet, which belongs to no stream.
                foreach (MediaPacket packet in demuxer.ReadPackets().Where(p => p.Size > 0))
                {
                    if (packet.StreamIndex == video.Index)
                    {
                        videoDts.Add(packet.Dts);
                        decodedFrames += decoder.DecodePacket(packet, frame).Count();
                    }
                    else if (packet.StreamIndex == audio.Index)
                    {
                        audioDts.Add(packet.Dts);
                    }
                }

                // A null packet drains the pictures the decoder still holds.
                decodedFrames += decoder.DecodePacket(null, frame).Count();
            }

            Assert.That(videoDts, Has.Count.EqualTo(frames), "Every picture is a packet of the video stream.");
            Assert.That(decodedFrames, Is.EqualTo(frames), "Every packet of the video stream decodes.");
            Assert.That(videoDts, Is.Ordered.Ascending.And.Unique, "The video stream's dts increase.");
            // Video packets written to the audio stream would be refused, and any that were taken would break its order.
            Assert.That(audioDts, Is.Not.Empty);
            Assert.That(audioDts, Is.Ordered.Ascending.And.Unique, "The audio stream's dts increase.");
            // The trailer has its duration: one frame interval for each picture.
            Assert.That(video.Duration * ffmpeg.av_q2d(video.TimeBase), Is.EqualTo(frames / 30.0).Within(0.05));
            Assert.That(demuxer.Duration / (double)ffmpeg.AV_TIME_BASE, Is.GreaterThanOrEqualTo(frames / 30.0 - 0.05));
        });
    }

    // Hands out gradient frames. After `frames` of them it cancels, or without a token source it fails on the next read.
    private sealed class StoppingFrameProvider(int frames, CancellationTokenSource? cancelAfter) : IFrameProvider
    {
        private readonly GradientFrameProvider _inner = new(1000, s_frameRate, Width, Height);
        private int _handedOut;

        public long FrameCount => _inner.FrameCount;

        public Rational FrameRate => _inner.FrameRate;

        public async ValueTask<Bitmap?> ReadNextFrame()
        {
            if (cancelAfter is null && _handedOut == frames)
                throw new InvalidOperationException(StopMessage);

            Bitmap? bitmap = await _inner.ReadNextFrame();
            // The frame just read is still encoded; the loop sees the cancellation on its next turn.
            if (++_handedOut == frames)
                cancelAfter?.Cancel();
            return bitmap;
        }

        public void Dispose() => _inner.Dispose();
    }

    // Collects the lines FFmpeg logs. The worker leaves them to av_log's default writer on stderr, where the host reads them.
    private sealed unsafe class NativeLogCapture : IDisposable
    {
        private readonly List<string> _lines = [];
        private readonly av_log_set_callback_callback _callback;

        public NativeLogCapture()
        {
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_WARNING);
            // The delegate stays in a field: FFmpeg keeps calling it for as long as it is installed.
            _callback = Capture;
            ffmpeg.av_log_set_callback(_callback);
        }

        public string[] Lines
        {
            get
            {
                lock (_lines)
                    return [.. _lines];
            }
        }

        private void Capture(void* context, int level, string format, byte* arguments)
        {
            if (level > ffmpeg.av_log_get_level())
                return;

            byte* buffer = stackalloc byte[1024];
            int printPrefix = 1;
            ffmpeg.av_log_format_line2(context, level, format, arguments, buffer, 1024, &printPrefix);
            string line = Marshal.PtrToStringUTF8((IntPtr)buffer) ?? string.Empty;
            lock (_lines)
                _lines.Add(line);
        }

        public void Dispose() => FFmpegLoaderWorker.SetupLogging();
    }
}
