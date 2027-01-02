using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.FFmpegWorker.Decoding;
using Beutl.FFmpegWorker.Encoding;
using Beutl.Media;
using Beutl.Media.Decoding;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture]
public sealed class FFmpegReaderDecodingCorrectnessTests
{
    private string _workDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _workDir = Path.Combine(Path.GetTempPath(), $"beutl-reader-correctness-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (_workDir.Length > 0 && Directory.Exists(_workDir))
            Directory.Delete(_workDir, recursive: true);
    }

    [TestCase(0L, long.MinValue, 1.0 / 90000.0, 30.0, 0L)]
    [TestCase(90000L, long.MinValue, 1.0 / 90000.0, 30.0, 30L)]
    [TestCase(long.MinValue, 0L, 1.0 / 90000.0, 30.0, 0L)]
    [TestCase(long.MinValue, long.MinValue, 1.0 / 90000.0, 30.0, 0L)]
    [TestCase(180000L, 1_000_000L, 1.0 / 90000.0, 30.0, 30L)]
    public void ComputeVideoFrameNumber_GuardsAvNoptsValue(
        long pts, long originTime, double timeBase, double avgFrameRate, long expected)
    {
        Assert.That(ffmpeg.AV_NOPTS_VALUE, Is.EqualTo(long.MinValue));
        Assert.That(FFmpegReader.ComputeVideoFrameNumber(pts, originTime, timeBase, avgFrameRate),
            Is.EqualTo(expected));
    }

    [TestCase(0L, long.MinValue, 30.0, 0L)]
    [TestCase(30L, long.MinValue, 30.0, 1_000_000L)]
    [TestCase(30L, 500_000L, 30.0, 1_500_000L)]
    public void ComputeVideoSeekTimestamp_GuardsAvNoptsValue(
        long targetFrame, long originTime, double avgFrameRate, long expected)
    {
        Assert.That(FFmpegReader.ComputeVideoSeekTimestamp(targetFrame, originTime, avgFrameRate),
            Is.EqualTo(expected));
    }

    [Test]
    public unsafe void AudioFrameConverter_Reset_ClearsResamplingDelayBuffer()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        var stereo = new AVChannelLayout
        {
            order = AVChannelOrder.AV_CHANNEL_ORDER_NATIVE,
            nb_channels = 2,
            u = new AVChannelLayout_u { mask = ffmpeg.AV_CH_LAYOUT_STEREO }
        };

        using var converter = new FFmpegReader.AudioFrameConverter(48000, stereo);
        using var loud = CreateConstantFrame(stereo, 1024, 44100, 1.0f);
        using var silent = CreateConstantFrame(stereo, 1024, 44100, 0.0f);

        Assert.That(converter.ConvertToBuffer(loud), Is.GreaterThan(0));
        converter.Reset();

        int outSamples = converter.ConvertToBuffer(silent);
        Assert.That(outSamples, Is.GreaterThan(0));
        float[] samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
            converter.GetConvertedBytes(0, outSamples)).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(samples, Is.All.EqualTo(0f), "Pre-seek samples must not bleed through after Reset().");
            Assert.That(converter.ReconfigureCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void SeekAudio_InAudioVideoMode_MarksVideoForExactReseek()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "marker-bframes.mp4");
        var settings = new FFmpegDecodingSettings();
        settings.ThreadCount.Value = 1;

        using var videoOnly = new FFmpegReader(path, new MediaOptions(MediaMode.Video), settings);
        using var audioVideo = new FFmpegReader(path, new MediaOptions(MediaMode.AudioVideo), settings);

        for (int frame = 0; frame < 5; frame++)
        {
            Assert.That(videoOnly.ReadVideo(frame, out var expected), Is.True, $"ref frame {frame}");
            Assert.That(audioVideo.ReadVideo(frame, out var actual), Is.True, $"av frame {frame}");
            using (expected)
            using (actual)
            {
                Assert.That(actual!.Value.GetPixelSpan().SequenceEqual(expected!.Value.GetPixelSpan()), Is.True,
                    $"initial frame {frame}");
            }
        }

        // Seek audio forward on the shared demuxer; subsequent sequential ReadVideo must still re-seek cleanly.
        Assert.That(audioVideo.ReadAudio(audioVideo.AudioInfo.SampleRate, 1024, out AudioBuffer? audio), Is.True);
        audio!.Dispose();

        for (int frame = 5; frame < 8; frame++)
        {
            Assert.That(videoOnly.ReadVideo(frame, out var expected), Is.True, $"ref frame {frame}");
            Assert.That(audioVideo.ReadVideo(frame, out var actual), Is.True, $"av frame {frame} after audio seek");
            using (expected)
            using (actual)
            {
                Assert.That(actual!.Value.GetPixelSpan().SequenceEqual(expected!.Value.GetPixelSpan()), Is.True,
                    $"frame {frame} after audio seek");
            }
        }
    }

    [Test]
    public async Task ReadAudio_AfterEarlierVideoRead_InAudioVideoMode_DoesNotRepeatEarlierAudio()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        const int sampleRate = 48000;
        const int fps = 30;
        int[] tonesBySecond = [440, 880, 1320, 1760];
        string path = await EncodeDistinctTonesPerSecondAsync("av-seek-back.mp4", sampleRate, fps, tonesBySecond);

        var settings = new FFmpegDecodingSettings();
        settings.ThreadCount.Value = 1;
        using var reader = new FFmpegReader(path, new MediaOptions(MediaMode.AudioVideo), settings);

        // 1. Read audio ahead (1.0 - 2.0 s).
        Assert.That(reader.ReadAudio(sampleRate, sampleRate, out AudioBuffer? second1), Is.True);
        using (second1)
        {
            AssertDominantTone(second1!.GetChannelData(0), sampleRate, expectedHz: 880, otherHz: [440, 1320, 1760],
                "1.0-2.0 s ahead read");
        }

        // 2. Read an earlier video frame (frame 0), which seeks the shared demuxer backward.
        Assert.That(reader.ReadVideo(0, out var frame0), Is.True);
        frame0!.Dispose();

        // 3. Continue reading audio (2.0 - 3.0 s); samples must match 2.0 - 3.0 s (1320 Hz), not repeat earlier audio.
        Assert.That(reader.ReadAudio(sampleRate * 2, sampleRate, out AudioBuffer? second2), Is.True);
        using (second2)
        {
            ReadOnlySpan<float> full = second2!.GetChannelData(0);
            AssertDominantTone(full, sampleRate, expectedHz: 1320, otherHz: [440, 880, 1760],
                "2.0-3.0 s after earlier video read");
            AssertDominantTone(full.Slice(sampleRate / 2), sampleRate, expectedHz: 1320, otherHz: [440, 880, 1760],
                "2.5-3.0 s tail after cached audio frame runs out");
        }

        // 4. Seek video backward again and continue reading audio (3.0 - 3.9 s).
        Assert.That(reader.ReadVideo(0, out var frame0Again), Is.True);
        frame0Again!.Dispose();

        Assert.That(reader.ReadAudio(sampleRate * 3, sampleRate * 9 / 10, out AudioBuffer? second3), Is.True);
        using (second3)
        {
            AssertDominantTone(second3!.GetChannelData(0), sampleRate, expectedHz: 1760, otherHz: [440, 880, 1320],
                "3.0-3.9 s after second earlier video read");
        }
    }

    [Test]
    public async Task ReadAudioAndVideo_Interleaved_InAudioVideoMode_PreservesExactStreams()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        const int sampleRate = 48000;
        const int fps = 30;
        int[] tonesBySecond = [440, 880, 1320];
        string path = await EncodeDistinctTonesPerSecondAsync("av-interleaved.mp4", sampleRate, fps, tonesBySecond);

        var settings = new FFmpegDecodingSettings();
        settings.ThreadCount.Value = 1;
        using var videoOnly = new FFmpegReader(path, new MediaOptions(MediaMode.Video), settings);
        using var audioVideo = new FFmpegReader(path, new MediaOptions(MediaMode.AudioVideo), settings);

        int totalFrames = tonesBySecond.Length * fps;
        int samplesPerFrame = sampleRate / fps;
        float[] collectedAudio = new float[totalFrames * samplesPerFrame];

        for (int frame = 0; frame < totalFrames; frame++)
        {
            Assert.That(videoOnly.ReadVideo(frame, out var expectedFrame), Is.True, $"ref frame {frame}");
            Assert.That(audioVideo.ReadVideo(frame, out var actualFrame), Is.True, $"av frame {frame}");
            using (expectedFrame)
            using (actualFrame)
            {
                Assert.That(actualFrame!.Value.GetPixelSpan().SequenceEqual(expectedFrame!.Value.GetPixelSpan()),
                    Is.True, $"interleaved video frame {frame}");
            }

            int audioStart = frame * samplesPerFrame;
            Assert.That(audioVideo.ReadAudio(audioStart, samplesPerFrame, out AudioBuffer? chunk), Is.True,
                $"interleaved audio frame {frame}");
            using (chunk)
            {
                chunk!.GetChannelData(0).CopyTo(collectedAudio.AsSpan(audioStart, samplesPerFrame));
            }
        }

        // Check the middle 0.8 s of each second to avoid AAC frame edge overlap at tone transitions.
        int margin = sampleRate / 10;
        int window = sampleRate - (margin * 2);
        for (int sec = 0; sec < tonesBySecond.Length; sec++)
        {
            int expectedHz = tonesBySecond[sec];
            int[] otherHz = tonesBySecond.Where(hz => hz != expectedHz).ToArray();
            AssertDominantTone(
                collectedAudio.AsSpan(sec * sampleRate + margin, window),
                sampleRate,
                expectedHz,
                otherHz,
                $"interleaved audio second {sec}");
        }
    }

    [Test]
    public async Task GrabAudio_DrainsAllBufferedFramesFromMultiFramePackets()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        if (MediaCodec.FindEncoder("mp2") == null || MediaCodec.FindDecoder(AVCodecID.AV_CODEC_ID_MP2) == null)
            Assert.Ignore("This FFmpeg build does not support mp2.");

        string singlePacketPath = Path.Combine(_workDir, "single.mkv");
        string multiFramePath = Path.Combine(_workDir, "multiframe.mkv");
        const int sampleRate = 44100;
        const int sampleCount = sampleRate * 2;
        var controller = new FFmpegEncodingController(singlePacketPath, new FFmpegEncodingSettings());
        controller.AudioSettings.Codec.Value = new CodecRecord("mp2", "MP2");
        controller.AudioSettings.SampleRate.Value = sampleRate;
        controller.AudioSettings.Channels.Value = 2;
        controller.AudioSettings.Bitrate.Value = 192000;
        controller.AudioSettings.Format.Value = FFmpegAudioEncoderSettings.AudioFormat.Default;

        using (var frames = new GradientFrameProvider(0, new Rational(30), 32, 32))
        using (var samples = new SineSampleProvider(sampleCount, sampleRate))
        {
            await controller.Encode(frames, samples, CancellationToken.None);
        }

        // Pack 4 encoded MP2 frames into each muxed packet so one demuxed packet yields 4 decoded frames.
        PackMultipleFramesPerPacket(singlePacketPath, multiFramePath, framesPerPacket: 4);

        // Verify the fixture actually produces multiple decoded frames per packet and count total decoded samples.
        int packetCount = 0;
        int frameCount = 0;
        long totalReferenceSamples = 0;
        using (var demuxer = MediaDemuxer.Open(multiFramePath))
        {
            MediaStream audioStream = demuxer.Single(s => s.CodecparRef.codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO);
            using var decoder = MediaDecoder.CreateDecoder(audioStream.CodecparRef);
            using var packet = new MediaPacket();
            using var frame = new MediaFrame();
            foreach (MediaPacket p in demuxer.ReadPackets(packet))
            {
                if (p.StreamIndex != audioStream.Index)
                    continue;
                packetCount++;
                foreach (MediaFrame f in decoder.DecodePacket(p, frame))
                {
                    frameCount++;
                    totalReferenceSamples += f.NbSamples;
                }
            }

            foreach (MediaFrame f in decoder.DecodePacket(null, frame))
            {
                frameCount++;
                totalReferenceSamples += f.NbSamples;
            }
        }

        Assert.That(frameCount, Is.GreaterThanOrEqualTo(packetCount * 3),
            "The packed fixture must emit multiple decoded frames from each packet to exercise GrabAudio draining.");

        // Read through the entire duration via FFmpegReader; if packets were dropped on EAGAIN, later audio would be
        // missing/silent and phase continuity would break.
        using var reader = new FFmpegReader(multiFramePath, new MediaOptions(MediaMode.Audio), new FFmpegDecodingSettings());
        const int readStart = sampleRate / 4;
        const int readLength = sampleRate + (sampleRate / 2);
        Assert.That(reader.ReadAudio(readStart, readLength, out AudioBuffer? decoded), Is.True);
        using (decoded)
        {
            ReadOnlySpan<float> channel = decoded!.GetChannelData(0);
            ReadOnlySpan<float> tail = channel.Slice(channel.Length - (sampleRate / 2), sampleRate / 2);
            double full440 = SpeakerToneSampleProvider.ToneLevel(channel, 440, sampleRate);
            double tail440 = SpeakerToneSampleProvider.ToneLevel(tail, 440, sampleRate);
            double neighbor = SpeakerToneSampleProvider.ToneLevel(channel, 880, sampleRate);
            Assert.Multiple(() =>
            {
                Assert.That(totalReferenceSamples, Is.GreaterThan(readStart + readLength));
                Assert.That(full440, Is.GreaterThan(0.15), "Dropped packets would break phase continuity and collapse the 440 Hz tone.");
                Assert.That(tail440, Is.GreaterThan(0.15), "Dropped packets would truncate the tail of the audio stream.");
                Assert.That(full440, Is.GreaterThan(neighbor * 10));
            });
        }
    }

    private static unsafe void PackMultipleFramesPerPacket(string inputPath, string outputPath, int framesPerPacket)
    {
        using var demuxer = MediaDemuxer.Open(inputPath);
        MediaStream inStream = demuxer.Single(s => s.CodecparRef.codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO);
        var chunks = new List<(byte[] Data, long Pts, long Duration)>();
        using (var pkt = new MediaPacket())
        {
            foreach (MediaPacket p in demuxer.ReadPackets(pkt))
            {
                if (p.StreamIndex != inStream.Index)
                    continue;
                AVPacket* native = p;
                var bytes = new byte[native->size];
                new ReadOnlySpan<byte>(native->data, native->size).CopyTo(bytes);
                chunks.Add((bytes, native->pts, native->duration));
            }
        }

        OutputFormat outFormat = OutputFormat.GuessFormat(null, outputPath, null);
        using var fs = File.Create(outputPath);
        using var muxer = MediaMuxer.Create(fs, outFormat);
        MediaStream outStream = muxer.AddStream(inStream.CodecparRef);
        outStream.TimeBase = inStream.TimeBase;
        muxer.WriteHeader();

        using var outPacket = new MediaPacket();
        for (int i = 0; i < chunks.Count; i += framesPerPacket)
        {
            int count = Math.Min(framesPerPacket, chunks.Count - i);
            int totalBytes = 0;
            long totalDuration = 0;
            for (int j = 0; j < count; j++)
            {
                totalBytes += chunks[i + j].Data.Length;
                totalDuration += chunks[i + j].Duration;
            }

            AVPacket* native = outPacket;
            ffmpeg.av_new_packet(native, totalBytes).ThrowIfError();
            int offset = 0;
            for (int j = 0; j < count; j++)
            {
                byte[] data = chunks[i + j].Data;
                data.CopyTo(new Span<byte>(native->data + offset, data.Length));
                offset += data.Length;
            }

            native->stream_index = outStream.Index;
            native->pts = chunks[i].Pts;
            native->dts = chunks[i].Pts;
            native->duration = totalDuration;
            ffmpeg.av_packet_rescale_ts(native, inStream.TimeBase, outStream.TimeBase);
            muxer.WritePacket(outPacket).ThrowIfError();
            outPacket.Unref();
        }

        muxer.WriteTrailer();
    }

    private static unsafe MediaFrame CreateConstantFrame(AVChannelLayout layout, int samples, int rate, float value)
    {
        var frame = new MediaFrame
        {
            ChLayout = layout,
            SampleRate = rate,
            Format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP,
            NbSamples = samples
        };
        frame.AllocateBuffer();
        AVFrame* native = frame;
        for (int c = 0; c < layout.nb_channels; c++)
        {
            float* data = (float*)native->extended_data[c];
            for (int i = 0; i < samples; i++)
                data[i] = value;
        }
        return frame;
    }

    private async Task<string> EncodeDistinctTonesPerSecondAsync(
        string fileName, int sampleRate, int fps, int[] tonesBySecond)
    {
        string? videoCodec = MediaCodec.FindEncoder("libx264") != null
            ? "libx264"
            : MediaCodec.FindEncoder("mpeg4") != null
                ? "mpeg4"
                : null;
        if (videoCodec == null || MediaCodec.FindEncoder("aac") == null)
            Assert.Ignore("This FFmpeg build does not support the required video/aac encoders.");

        string path = Path.Combine(_workDir, fileName);
        var size = new PixelSize(64, 48);
        var frameRate = new Rational(fps, 1);
        long frameCount = (long)tonesBySecond.Length * fps;
        long sampleCount = (long)tonesBySecond.Length * sampleRate;

        var controller = FFmpegTestHelpers.CreateController(path, size, frameRate, sampleRate, channels: 2);
        controller.VideoSettings.Codec.Value = new CodecRecord(videoCodec, videoCodec);
        controller.VideoSettings.Format.Value = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        controller.AudioSettings.Codec.Value = new CodecRecord("aac", "AAC");
        controller.AudioSettings.Bitrate.Value = 192000;
        controller.AudioSettings.Format.Value = FFmpegAudioEncoderSettings.AudioFormat.Default;

        using var frames = new GradientFrameProvider(frameCount, frameRate, size.Width, size.Height);
        using var samples = new PerSecondToneSampleProvider(sampleCount, sampleRate, tonesBySecond);
        await controller.Encode(frames, samples, CancellationToken.None);
        return path;
    }

    private static void AssertDominantTone(
        ReadOnlySpan<float> samples, int sampleRate, int expectedHz, int[] otherHz, string context)
    {
        double expectedLevel = SpeakerToneSampleProvider.ToneLevel(samples, expectedHz, sampleRate);
        Assert.That(expectedLevel, Is.GreaterThan(0.15),
            $"{context}: expected {expectedHz} Hz level={expectedLevel:F4} to be strong.");
        foreach (int hz in otherHz)
        {
            double otherLevel = SpeakerToneSampleProvider.ToneLevel(samples, hz, sampleRate);
            Assert.That(expectedLevel, Is.GreaterThan(otherLevel * 10),
                $"{context}: expected {expectedHz} Hz ({expectedLevel:F4}) to dominate {hz} Hz ({otherLevel:F4}).");
        }
    }

    private sealed class PerSecondToneSampleProvider(long sampleCount, int sampleRate, int[] tonesBySecond)
        : ISampleProvider
    {
        private long _nextSample;

        public AudioChannelLayout ChannelLayout => AudioChannelLayout.Stereo;

        public long SampleCount => sampleCount;

        public long SampleRate => sampleRate;

        public ValueTask<AudioBuffer?> ReadNextSamples(int length)
        {
            long offset = _nextSample;
            if (offset >= SampleCount)
                return ValueTask.FromResult<AudioBuffer?>(null);

            _nextSample += length;
            var audio = new AudioBuffer(sampleRate, 2, length);
            Span<float> left = audio.GetChannelData(0);
            Span<float> right = audio.GetChannelData(1);
            long count = Math.Min(length, SampleCount - offset);
            for (int i = 0; i < count; i++)
            {
                long sampleIndex = offset + i;
                int second = (int)Math.Min(sampleIndex / sampleRate, tonesBySecond.Length - 1);
                int frequency = tonesBySecond[second];
                float value = MathF.Sin(2f * MathF.PI * frequency * sampleIndex / sampleRate) * 0.25f;
                left[i] = value;
                right[i] = value;
            }

            return ValueTask.FromResult<AudioBuffer?>(audio);
        }

        public void Dispose()
        {
        }
    }
}
