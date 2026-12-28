using System.Diagnostics;
using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.Embedding.MediaFoundation.Decoding;
using Beutl.Embedding.MediaFoundation.Encoding;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Media.Decoding;
using Vortice.MediaFoundation;

namespace Beutl.Extensions.MediaFoundation.Tests;

[TestFixture]
[Platform("Win")]
public class MFEncodingTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-mf-encoding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [TestCase(false, 192)]
    [TestCase(true, 192)]
    [TestCase(false, 194)]
    public async Task Encode_H264PixelsMatchBt709TransferMatrixAndLimitedRange(bool hardware, int width)
    {
        var controller = CreateController();
        controller.VideoSettings.UseHardwareAcceleration.Value = hardware;
        controller.VideoSettings.SourceSize.Value = new PixelSize(ColorBarsFrameProvider.Width, ColorBarsFrameProvider.Height);
        controller.VideoSettings.DestinationSize.Value = new PixelSize(width, ColorBarsFrameProvider.Height);
        using var frames = new ColorBarsFrameProvider();
        using var samples = new TrackedSamples(0, 0);
        await controller.Encode(frames, samples, CancellationToken.None);

        MFThread.Dispatcher.Invoke(() =>
        {
            using var source = MediaFactory.MFCreateSourceReaderFromURL(controller.OutputFile, null);
            int stream = (int)SourceReaderIndex.FirstVideoStream;
            source.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
            source.SetStreamSelection(stream, true);
            using var type = MediaFactory.MFCreateMediaType();
            type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
            // Decode directly to YUV so an RGB converter cannot hide a wrong encoded matrix or range.
            type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12).CheckError();
            source.SetCurrentMediaType(stream, type);
            using var sample = source.ReadSample(stream, SourceReaderControlFlag.None, out _, out _, out _);
            Assert.That(sample, Is.Not.Null);
            // The first decode can change the output type to the macroblock-aligned coded size.
            using var current = source.GetCurrentMediaType(stream);
            ulong frameSize = current.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            int decodedHeight = (int)(uint)frameSize;
            int stride = (int)MediaFactory.MFGetAttributeUInt32(current, MediaTypeAttributeKeys.DefaultStride, (uint)(frameSize >> 32));
            using var buffer = sample.ConvertToContiguousBuffer();
            byte[] bytes = CopyBuffer(buffer);

            // Red/green/blue, sRGB gray 128 converted to BT.709, black and white.
            int[][] expected = [[63, 102, 240], [173, 42, 26], [32, 240, 118], [116, 128, 128], [16, 128, 128], [235, 128, 128]];
            Assert.Multiple(() =>
            {
                for (int patch = 0; patch < expected.Length; patch++)
                {
                    int x = (patch * 32 + 16) * width / ColorBarsFrameProvider.Width;
                    int chroma = stride * decodedHeight + 16 * stride + (x & ~1);
                    Assert.That(bytes[32 * stride + x], Is.EqualTo(expected[patch][0]).Within(3), $"Patch {patch}, Y");
                    Assert.That(bytes[chroma], Is.EqualTo(expected[patch][1]).Within(3), $"Patch {patch}, U");
                    Assert.That(bytes[chroma + 1], Is.EqualTo(expected[patch][2]).Within(3), $"Patch {patch}, V");
                }
            });
        });
    }

    // MFReader follows the BT.709 matrix and transfer tags, so an export reads back as it was rendered.
    [Test]
    public async Task Encode_H264ReadsBackThroughMFReaderAsRendered()
    {
        var controller = CreateController();
        controller.VideoSettings.SourceSize.Value = controller.VideoSettings.DestinationSize.Value =
            new PixelSize(ColorBarsFrameProvider.Width, ColorBarsFrameProvider.Height);
        using var frames = new ColorBarsFrameProvider();
        using var samples = new TrackedSamples(0, 0);
        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = new MFDecoderInfo(new MFDecodingExtension())
            .Open(controller.OutputFile, new MediaOptions(MediaMode.Video));
        Assert.That(reader!.ReadVideo(0, out var decoded), Is.True);
        using (decoded)
        {
            Bitmap actual = decoded!.Value;
            var colorSpace = BitmapColorSpaceMapping.BuildTargetColorSpace(BitmapColorTransfer.Bt709, BitmapColorPrimaries.Bt709);
            Assert.That(actual.ColorSpace, Is.EqualTo(colorSpace));
            using Bitmap source = ColorBarsFrameProvider.CreateFrame();
            using Bitmap expected = source.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, colorSpace);
            Assert.Multiple(() =>
            {
                for (int patch = 0; patch < 6; patch++)
                {
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int offset = (patch * 32 + 16) * 4 + channel;
                        Assert.That(actual.GetRow(32)[offset], Is.EqualTo(expected.GetRow(32)[offset]).Within(5),
                            $"Patch {patch}, channel {channel}");
                    }
                }
            });
        }
    }

    // An even size is off by a pixel or so for many shapes.
    [Test]
    public async Task Encode_HasNoBarsForAnOutputOfAlmostTheSameShape()
    {
        var controller = CreateController();
        controller.VideoSettings.SourceSize.Value = new PixelSize(128, 127);
        controller.VideoSettings.DestinationSize.Value = new PixelSize(128, 128);
        using var frames = new SolidFrameProvider(new PixelSize(128, 127));
        using var samples = new TrackedSamples(0, 0);
        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = new MFDecoderInfo(new MFDecodingExtension())
            .Open(controller.OutputFile, new MediaOptions(MediaMode.Video));
        Assert.That(reader!.ReadVideo(0, out var decoded), Is.True);
        using (decoded)
        {
            byte[] middle = decoded!.Value.GetRow(64).Slice(64 * 4, 3).ToArray();
            Assert.That(decoded.Value.GetRow(0).Slice(64 * 4, 3).ToArray(), Is.EqualTo(middle).Within(4));
            Assert.That(decoded.Value.GetRow(127).Slice(64 * 4, 3).ToArray(), Is.EqualTo(middle).Within(4));
        }
    }

    // The bars are black, as with the other encoders.
    [TestCase(256, 64)]
    [TestCase(64, 256)]
    public async Task Encode_ShowsTheWholeFrameInAnOutputOfAnotherShape(int width, int height)
    {
        var controller = CreateController();
        controller.VideoSettings.SourceSize.Value = new PixelSize(64, 64);
        controller.VideoSettings.DestinationSize.Value = new PixelSize(width, height);
        using var frames = new SolidFrameProvider(new PixelSize(64, 64));
        using var samples = new TrackedSamples(0, 0);
        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = new MFDecoderInfo(new MFDecodingExtension())
            .Open(controller.OutputFile, new MediaOptions(MediaMode.Video));
        Assert.That(reader!.ReadVideo(0, out var decoded), Is.True);
        using (decoded)
        {
            Bitmap picture = decoded!.Value;
            Assert.Multiple(() =>
            {
                Assert.That((picture.Width, picture.Height), Is.EqualTo((width, height)));
                Assert.That(Brightest(width / 2, height / 2), Is.GreaterThan(100), "The middle is the frame.");
                Assert.That(Brightest(width == 64 ? 32 : 40, height == 64 ? 32 : 40), Is.LessThan(20), "The start is a bar.");
                Assert.That(Brightest(width == 64 ? 32 : 216, height == 64 ? 32 : 216), Is.LessThan(20), "The end is a bar.");
            });

            int Brightest(int x, int y) => picture.GetRow(y).Slice(x * 4, 3).ToArray().Max();
        }
    }

    [TestCase(false, 44100, 2)]
    [TestCase(false, 48000, 1)]
    [TestCase(true, 48000, 2)]
    public async Task Encode_RoundTripsScaledVideoAndConvertedAudio(bool hardware, int sampleRate, int channels)
    {
        var controller = CreateController();
        controller.VideoSettings.UseHardwareAcceleration.Value = hardware;
        controller.VideoSettings.DestinationSize.Value = new PixelSize(128, 96);
        controller.AudioSettings.SampleRate.Value = sampleRate;
        controller.AudioSettings.Channels.Value = channels;
        File.WriteAllText(controller.OutputFile, "replace only after encoding succeeds");
        using var frames = new GradientFrameProvider(30, new Rational(30, 1), 64, 48);
        // Deliberately differs from the output rate, and ends in a partial 1024-sample block.
        using var samples = new TrackedSamples(44100 + 137, 44100);
        await controller.Encode(frames, samples, CancellationToken.None);

        Assert.That(Directory.GetDirectories(_directory), Is.Empty);
        Assert.That(samples.WasDisposed, Is.False, "Providers belong to the caller.");
        Assert.That(samples.RequestedSamples, Is.EqualTo(samples.SampleCount));
        MFThread.Dispatcher.Invoke(() =>
        {
            using var source = MediaFactory.MFCreateSourceReaderFromURL(controller.OutputFile, null);
            using var video = source.GetNativeMediaType((int)SourceReaderIndex.FirstVideoStream, 0);
            using var audio = source.GetNativeMediaType((int)SourceReaderIndex.FirstAudioStream, 0);
            Assert.That(video.GetGUID(MediaTypeAttributeKeys.Subtype), Is.EqualTo(VideoFormatGuids.H264));
            Assert.That(video.GetUInt32(MediaTypeAttributeKeys.VideoPrimaries), Is.EqualTo((uint)VideoPrimaries.Bt709));
            Assert.That(video.GetUInt32(MediaTypeAttributeKeys.TransferFunction), Is.EqualTo((uint)VideoTransferFunction.Func709));
            Assert.That(video.GetUInt32(MediaTypeAttributeKeys.YuvMatrix), Is.EqualTo((uint)VideoTransferMatrix.Bt709));
            Assert.That(video.GetUInt32(MediaTypeAttributeKeys.VideoNominalRange), Is.EqualTo((uint)NominalRange.Range16_235));
            Assert.That(audio.GetGUID(MediaTypeAttributeKeys.Subtype), Is.EqualTo(AudioFormatGuids.Aac));
            Assert.That(audio.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels), Is.EqualTo(channels));
            Assert.That(audio.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond), Is.EqualTo(sampleRate));
        });

        using var reader = new MFDecoderInfo(new MFDecodingExtension())
            .Open(controller.OutputFile, new MediaOptions(MediaMode.AudioVideo));
        Assert.That(reader, Is.Not.Null);
        Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(128, 96)));
        Assert.That(reader.VideoInfo.FrameRate.ToDouble(), Is.EqualTo(30).Within(0.001));
        Assert.That(reader.VideoInfo.Duration.ToDouble(), Is.EqualTo(1).Within(0.05));
        Assert.That(reader.ReadVideo(0, out var image), Is.True);
        using (image)
        {
            using var bitmap = image!.Value.Convert(BitmapColorType.Bgra8888);
            // Green increases from top to bottom; blue increases left to right. Detect flips and B/R swaps.
            Assert.That(bitmap.GetRow(80)[16 * 4 + 1], Is.GreaterThan(bitmap.GetRow(16)[16 * 4 + 1] + 80));
            Assert.That(bitmap.GetRow(16)[100 * 4], Is.GreaterThan(bitmap.GetRow(16)[16 * 4] + 100));
            Assert.That(bitmap.GetRow(16)[100 * 4 + 2], Is.LessThan(40));
        }

        Assert.That(reader.ReadAudio(sampleRate / 4, 1024, out var pcm), Is.True);
        using (pcm)
        {
            var data = pcm!.GetChannelData(0).ToArray();
            Assert.That(data.Length, Is.EqualTo(1024));
            Assert.That(data.Any(s => Math.Abs(s) > 0.05f), Is.True, "AAC should contain the input signal.");
        }
        AssertAudioSignal(controller.OutputFile, MFAudioCodec.AAC, samples, sampleRate);
    }

    [TestCase(MFVideoCodec.H264, ".mp4", 15)]
    [TestCase(MFVideoCodec.H264, ".mp4", 30)]
    [TestCase(MFVideoCodec.WMV7, ".wmv", 15)]
    [TestCase(MFVideoCodec.WMV7, ".wmv", 30)]
    [TestCase(MFVideoCodec.WMV8, ".wmv", 15)]
    [TestCase(MFVideoCodec.WMV8, ".wmv", 30)]
    [TestCase(MFVideoCodec.WMV9, ".wmv", 15)]
    [TestCase(MFVideoCodec.WMV9, ".wmv", 30)]
    [TestCase(MFVideoCodec.VC1, ".wmv", 15)]
    [TestCase(MFVideoCodec.VC1, ".wmv", 30)]
    public async Task Encode_UsesRequestedKeyframeInterval(MFVideoCodec codec, string extension, int interval)
    {
        const int frameCount = 120;
        var controller = CreateController(extension);
        controller.VideoSettings.Codec.Value = codec;
        controller.VideoSettings.KeyframeRate.Value = interval;
        // A static scene avoids additional scene-change keyframes.
        using var frames = new SolidFrameProvider(new PixelSize(64, 48), frameCount);
        using var samples = new TrackedSamples(0, 0);
        await controller.Encode(frames, samples, CancellationToken.None);

        MFThread.Dispatcher.Invoke(() =>
        {
            using var source = MediaFactory.MFCreateSourceReaderFromURL(controller.OutputFile, null);
            int stream = (int)SourceReaderIndex.FirstVideoStream;
            using var type = source.GetCurrentMediaType(stream);
            Assert.That(type.GetGUID(MediaTypeAttributeKeys.Subtype), Is.EqualTo(MFEncodingFormat.VideoSubtype(codec)));
            var keyframes = new List<int>();
            int count = 0;
            while (true)
            {
                using var sample = source.ReadSample(stream, SourceReaderControlFlag.None, out _, out var flags, out _);
                if (sample != null)
                {
                    if (MediaFactory.MFGetAttributeUInt32(sample, SampleAttributeKeys.CleanPoint) != 0)
                        keyframes.Add((int)Math.Round(sample.SampleTime * 30.0 / TimeSpan.TicksPerSecond));
                    count++;
                }
                if (flags.HasFlag(SourceReaderFlag.EndOfStream))
                    break;
            }
            // Windows Media can omit unchanged frames; their timestamps still identify keyframe spacing.
            if (codec == MFVideoCodec.H264)
                Assert.That(count, Is.EqualTo(frameCount));
            Assert.That(keyframes, Is.EqualTo(Enumerable.Range(0, frameCount / interval).Select(i => i * interval)));
        });
    }

    [Test]
    public async Task Encode_VideoOnly_UsesFractionalFrameRateAndDoesNotReadAudio()
    {
        var controller = CreateController();
        controller.VideoSettings.FrameRate.Value = new Rational(30000, 1001);
        using var frames = new GradientFrameProvider(30, controller.VideoSettings.FrameRate.Value, 64, 48);
        using var samples = new TrackedSamples(0, 0);
        await controller.Encode(frames, samples, CancellationToken.None);
        using var reader = new MFDecoderInfo(new MFDecodingExtension())
            .Open(controller.OutputFile, new MediaOptions(MediaMode.Video));
        Assert.That(reader, Is.Not.Null);
        Assert.That(reader!.HasAudio, Is.False);
        Assert.That(reader.VideoInfo.FrameRate.ToDouble(), Is.EqualTo(30000d / 1001).Within(0.001));
        Assert.That(reader.VideoInfo.Duration.ToDouble(), Is.EqualTo(1.001).Within(0.01));
        Assert.That(samples.RequestedSamples, Is.Zero);
    }

    [TestCase(".m4a", MFAudioCodec.Auto, MFAudioCodec.AAC, MFAudioBitDepth.Bit16)]
    [TestCase(".m4a", MFAudioCodec.MP3, MFAudioCodec.MP3, MFAudioBitDepth.Bit16)]
    [TestCase(".m4a", MFAudioCodec.ALAC, MFAudioCodec.ALAC, MFAudioBitDepth.Bit16)]
    [TestCase(".m4a", MFAudioCodec.ALAC, MFAudioCodec.ALAC, MFAudioBitDepth.Bit24)]
    [TestCase(".mp3", MFAudioCodec.Auto, MFAudioCodec.MP3, MFAudioBitDepth.Bit16)]
    [TestCase(".wma", MFAudioCodec.Auto, MFAudioCodec.WMA, MFAudioBitDepth.Bit16)]
    [TestCase(".wma", MFAudioCodec.WMAPro, MFAudioCodec.WMAPro, MFAudioBitDepth.Bit16)]
    [TestCase(".flac", MFAudioCodec.Auto, MFAudioCodec.FLAC, MFAudioBitDepth.Bit16)]
    [TestCase(".flac", MFAudioCodec.Auto, MFAudioCodec.FLAC, MFAudioBitDepth.Bit24)]
    [TestCase(".wav", MFAudioCodec.Auto, MFAudioCodec.PCM, MFAudioBitDepth.Bit8)]
    [TestCase(".wav", MFAudioCodec.Auto, MFAudioCodec.PCM, MFAudioBitDepth.Bit16)]
    [TestCase(".wav", MFAudioCodec.PCM, MFAudioCodec.PCM, MFAudioBitDepth.Bit24)]
    [TestCase(".wav", MFAudioCodec.PCM, MFAudioCodec.PCM, MFAudioBitDepth.Bit32)]
    [TestCase(".wav", MFAudioCodec.Float, MFAudioCodec.Float, MFAudioBitDepth.Bit16)]
    [TestCase(".aac", MFAudioCodec.Auto, MFAudioCodec.AAC, MFAudioBitDepth.Bit16)]
    [TestCase(".adts", MFAudioCodec.Auto, MFAudioCodec.AAC, MFAudioBitDepth.Bit16)]
    public async Task Encode_AudioContainers_SkipVideoAndRoundTripSignal(
        string extension, MFAudioCodec codec, MFAudioCodec expected, MFAudioBitDepth bitDepth)
    {
        var controller = CreateController(extension);
        controller.AudioSettings.Codec.Value = codec;
        controller.AudioSettings.BitDepth.Value = bitDepth;
        // These settings and the non-empty frame provider must be ignored for audio-only output.
        controller.VideoSettings.DestinationSize.Value = default;
        using var frames = new FailingFrames();
        // Keep codec-frame allowances small relative to the input, with a partial final block.
        using var samples = new TrackedSamples(5 * 44100 + 137, 44100);
        await controller.Encode(frames, samples, CancellationToken.None);
        Assert.That(samples.RequestedSamples, Is.EqualTo(samples.SampleCount));
        Assert.That(samples.WasDisposed || frames.WasDisposed, Is.False);

        MFThread.Dispatcher.Invoke(() =>
        {
            using var source = MediaFactory.MFCreateSourceReaderFromURL(controller.OutputFile, null);
            using var audio = source.GetNativeMediaType((int)SourceReaderIndex.FirstAudioStream, 0);
            Assert.That(audio.GetGUID(MediaTypeAttributeKeys.Subtype), Is.EqualTo(AudioSourceSubtype(expected)));
            Assert.That(audio.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond), Is.EqualTo(44100));
            Assert.That(audio.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels), Is.EqualTo(2));
            if (expected is MFAudioCodec.PCM or MFAudioCodec.FLAC or MFAudioCodec.ALAC or MFAudioCodec.Float)
                Assert.That(audio.GetUInt32(MediaTypeAttributeKeys.AudioBitsPerSample),
                    Is.EqualTo(expected == MFAudioCodec.Float ? 32 : (int)bitDepth));
        });
        AssertAudioSignal(controller.OutputFile, expected, samples, controller.AudioSettings.SampleRate.Value);
    }

    [TestCase(".wmv", MFVideoCodec.Auto, MFVideoCodec.WMV9, MFAudioCodec.Auto, MFAudioCodec.WMA)]
    [TestCase(".asf", MFVideoCodec.WMV7, MFVideoCodec.WMV7, MFAudioCodec.Auto, MFAudioCodec.WMA)]
    [TestCase(".wmv", MFVideoCodec.WMV8, MFVideoCodec.WMV8, MFAudioCodec.WMAPro, MFAudioCodec.WMAPro)]
    [TestCase(".wmv", MFVideoCodec.VC1, MFVideoCodec.VC1, MFAudioCodec.Auto, MFAudioCodec.WMA)]
    [TestCase(".avi", MFVideoCodec.Auto, MFVideoCodec.RGB32, MFAudioCodec.Auto, MFAudioCodec.PCM)]
    [TestCase(".mp4", MFVideoCodec.HEVC, MFVideoCodec.HEVC, MFAudioCodec.Auto, MFAudioCodec.AAC)]
    [TestCase(".mp4", MFVideoCodec.Auto, MFVideoCodec.H264, MFAudioCodec.MP3, MFAudioCodec.MP3)]
    [TestCase(".mov", MFVideoCodec.Auto, MFVideoCodec.H264, MFAudioCodec.ALAC, MFAudioCodec.ALAC)]
    [TestCase(".m4v", MFVideoCodec.Auto, MFVideoCodec.H264, MFAudioCodec.Auto, MFAudioCodec.AAC)]
    [TestCase(".3gp", MFVideoCodec.Auto, MFVideoCodec.H264, MFAudioCodec.Auto, MFAudioCodec.AAC)]
    [TestCase(".3gpp", MFVideoCodec.Auto, MFVideoCodec.H264, MFAudioCodec.Auto, MFAudioCodec.AAC)]
    [TestCase(".3g2", MFVideoCodec.Auto, MFVideoCodec.H264, MFAudioCodec.Auto, MFAudioCodec.AAC)]
    [TestCase(".3gp2", MFVideoCodec.Auto, MFVideoCodec.H264, MFAudioCodec.Auto, MFAudioCodec.AAC)]
    public async Task Encode_VideoContainers_RoundTripBothStreams(
        string extension, MFVideoCodec codec, MFVideoCodec expectedVideo, MFAudioCodec audioCodec, MFAudioCodec expectedAudio)
    {
        if (expectedVideo == MFVideoCodec.HEVC
            && !MFThread.Dispatcher.Invoke(() => MFEncodingController.IsVideoEncoderAvailable(expectedVideo, true)))
            Assert.Ignore("No HEVC encoder is installed on this system.");

        async Task<(MFEncodingController, TrackedSamples)> Encode()
        {
            // Two tries fit in CI's two-minute hang limit.
            var created = Configure(new MFEncodingController(Path.Combine(_directory, "output" + extension))
            {
                FinalizeStallLimit = TimeSpan.FromSeconds(30),
            });
            created.VideoSettings.Codec.Value = codec;
            created.VideoSettings.UseHardwareAcceleration.Value = expectedVideo == MFVideoCodec.HEVC;
            created.VideoSettings.DestinationSize.Value = new PixelSize(320, 240);
            created.AudioSettings.Codec.Value = audioCodec;
            using var frames = new GradientFrameProvider(30, new Rational(30, 1), 64, 48);
            var encoded = new TrackedSamples(44100 + 137, 44100);
            await created.Encode(frames, encoded, CancellationToken.None);
            return (created, encoded);
        }

        MFEncodingController controller;
        TrackedSamples samples;
        try
        {
            (controller, samples) = await Encode();
        }
        catch (TimeoutException ex)
        {
            // Windows stalling (#4006) is not what this test checks, and must not take an unrelated PR out of the merge
            // queue. The stalled writer keeps its file, so the second try needs another folder.
            TestContext.Out.WriteLine($"Retrying after a stall: {ex.Message}");
            SetUp();
            (controller, samples) = await Encode();
        }

        MFThread.Dispatcher.Invoke(() =>
        {
            using var source = MediaFactory.MFCreateSourceReaderFromURL(controller.OutputFile, null);
            using var video = source.GetNativeMediaType((int)SourceReaderIndex.FirstVideoStream, 0);
            using var audio = source.GetNativeMediaType((int)SourceReaderIndex.FirstAudioStream, 0);
            Assert.That(video.GetGUID(MediaTypeAttributeKeys.Subtype), Is.EqualTo(MFEncodingFormat.VideoSubtype(expectedVideo)));
            Assert.That(audio.GetGUID(MediaTypeAttributeKeys.Subtype), Is.EqualTo(AudioSourceSubtype(expectedAudio)));
        });
        MFThread.Dispatcher.Invoke(() =>
        {
            using var attributes = MediaFactory.MFCreateAttributes(1);
            attributes.Set(SourceReaderAttributeKeys.EnableVideoProcessing, true).CheckError();
            using var source = MediaFactory.MFCreateSourceReaderFromURL(controller.OutputFile, attributes);
            int stream = (int)SourceReaderIndex.FirstVideoStream;
            source.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
            source.SetStreamSelection(stream, true);
            using var type = MediaFactory.MFCreateMediaType();
            type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
            type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Rgb32).CheckError();
            source.SetCurrentMediaType(stream, type);
            using var current = source.GetCurrentMediaType(stream);
            Assert.That(current.GetUInt64(MediaTypeAttributeKeys.FrameSize), Is.EqualTo(((ulong)320 << 32) | 240));
            using var sample = source.ReadSample(stream, SourceReaderControlFlag.None, out _, out _, out _);
            Assert.That(sample, Is.Not.Null);
            using var buffer = sample.ConvertToContiguousBuffer();
            var data = CopyBuffer(buffer);
            int stride = unchecked((int)current.GetUInt32(MediaTypeAttributeKeys.DefaultStride));
            int top = stride < 0 ? 239 * -stride : 0;
            Assert.That(data[top + 200 * stride + 40 * 4 + 1], Is.GreaterThan(data[top + 40 * stride + 40 * 4 + 1] + 80));
            Assert.That(data[top + 40 * stride + 250 * 4], Is.GreaterThan(data[top + 40 * stride + 40 * 4] + 100));
        });
        AssertAudioSignal(controller.OutputFile, expectedAudio, samples, controller.AudioSettings.SampleRate.Value);
    }

    // The MP4 source reports ALAC using its sample-entry FourCC rather than the WAVEFORMAT GUID.
    private static Guid AudioSourceSubtype(MFAudioCodec codec) => codec == MFAudioCodec.ALAC
        ? new Guid("616c6163-767a-494d-b478-f29d25dc9037") : MFEncodingFormat.AudioSubtype(codec);

    private static void AssertAudioSignal(string file, MFAudioCodec codec, ISampleProvider input, int sampleRate)
    {
        MFThread.Dispatcher.Invoke(() =>
        {
            using var source = MediaFactory.MFCreateSourceReaderFromURL(file, null);
            int stream = (int)SourceReaderIndex.FirstAudioStream;
            source.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
            source.SetStreamSelection(stream, true);
            using var type = MFEncodingController.CreatePcm(AudioFormatGuids.Float, sampleRate, AudioChannelLayout.Stereo, 32);
            source.SetCurrentMediaType(stream, type);
            bool signal = false;
            long sampleCount = 0;
            while (true)
            {
                using var sample = source.ReadSample(stream, SourceReaderControlFlag.None, out _, out var flags, out _);
                if (sample != null)
                {
                    using var buffer = sample.ConvertToContiguousBuffer();
                    byte[] bytes = CopyBuffer(buffer);
                    var floats = MemoryMarshal.Cast<byte, float>(bytes);
                    sampleCount += floats.Length / 2;
                    foreach (float value in floats)
                        signal |= Math.Abs(value) > 0.05f;
                }
                if (flags.HasFlag(SourceReaderFlag.EndOfStream))
                    break;
            }
            Assert.That(signal, Is.True, $"{codec} must contain the input signal.");
            long expectedSamples = (long)Math.Round((double)input.SampleCount * sampleRate / input.SampleRate);
            // Bound native frame padding instead of allowing a fixed fraction of the clip.
            int padding = codec switch
            {
                MFAudioCodec.AAC => 2 * 1024,
                MFAudioCodec.MP3 => 2 * 1152,
                MFAudioCodec.WMA => 2 * 2048,
                MFAudioCodec.ALAC => 4096,
                _ => 0,
            };
            // Budget three MP3 frames for priming/trimming and 5 ms for AVI timestamp rounding.
            // Other paths permit only a single sample of resampling rounding.
            int trimming = codec == MFAudioCodec.MP3 ? 3 * 1152
                : Path.GetExtension(file) == ".avi" ? sampleRate / 200 : input.SampleRate == sampleRate ? 0 : 1;
            Assert.That(sampleCount, Is.InRange(expectedSamples - trimming, expectedSamples + padding),
                $"{codec} must preserve the input duration within codec framing and container rounding limits.");
        });
    }

    private static byte[] CopyBuffer(IMFMediaBuffer buffer)
    {
        buffer.Lock(out nint data, out _, out int length);
        try
        {
            byte[] result = new byte[length];
            Marshal.Copy(data, result, 0, length);
            return result;
        }
        finally
        {
            buffer.Unlock();
        }
    }

    [Test]
    public async Task Encode_DisabledVideo_DoesNotRenderFrames()
    {
        var controller = CreateController();
        controller.VideoSettings.Codec.Value = MFVideoCodec.None;
        using var frames = new FailingFrames();
        using var samples = new TrackedSamples(44100, 44100);
        await controller.Encode(frames, samples, CancellationToken.None);
        using var reader = new MFDecoderInfo(new MFDecodingExtension())
            .Open(controller.OutputFile, new MediaOptions(MediaMode.Audio));
        Assert.That(reader, Is.Not.Null);
        Assert.That(reader!.HasVideo, Is.False);
    }

    [Test]
    public async Task Encode_DisabledAudio_DoesNotRequestSamples()
    {
        var controller = CreateController();
        controller.AudioSettings.Codec.Value = MFAudioCodec.None;
        using var frames = new GradientFrameProvider(1, new Rational(30, 1), 64, 48);
        using var samples = new TrackedSamples(44100, 0);
        await controller.Encode(frames, samples, CancellationToken.None);
        Assert.That(samples.RequestedSamples, Is.Zero);
        using var reader = new MFDecoderInfo(new MFDecodingExtension())
            .Open(controller.OutputFile, new MediaOptions(MediaMode.Video));
        Assert.That(reader, Is.Not.Null);
        Assert.That(reader!.HasAudio, Is.False);
    }

    [TestCase(".mp4", MFVideoCodec.WMV9, MFAudioCodec.Auto)]
    [TestCase(".wmv", MFVideoCodec.H264, MFAudioCodec.Auto)]
    [TestCase(".wav", MFVideoCodec.Auto, MFAudioCodec.AAC)]
    [TestCase(".mp3", MFVideoCodec.Auto, MFAudioCodec.None)]
    [TestCase(".avi", MFVideoCodec.None, MFAudioCodec.Auto)]
    public void Encode_InvalidCodecCombination_DoesNotTruncateExistingFile(
        string extension, MFVideoCodec videoCodec, MFAudioCodec audioCodec)
    {
        var controller = CreateController(extension);
        controller.VideoSettings.Codec.Value = videoCodec;
        controller.AudioSettings.Codec.Value = audioCodec;
        File.WriteAllText(controller.OutputFile, "keep existing file");
        using var frames = new FailingFrames();
        using var samples = new TrackedSamples(44100, 44100);
        Assert.That(async () => await controller.Encode(frames, samples, CancellationToken.None), Throws.ArgumentException);
        Assert.That(File.ReadAllText(controller.OutputFile), Is.EqualTo("keep existing file"));
    }

    [Test]
    public void Encode_UnsupportedAudioRate_DoesNotTruncateExistingFile()
    {
        var controller = CreateController(".mp3");
        controller.AudioSettings.SampleRate.Value = 12345;
        File.WriteAllText(controller.OutputFile, "keep existing file");
        using var frames = new FailingFrames();
        using var samples = new TrackedSamples(44100, 44100);
        Assert.That(async () => await controller.Encode(frames, samples, CancellationToken.None),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("12345"));
        Assert.That(File.ReadAllText(controller.OutputFile), Is.EqualTo("keep existing file"));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void Encode_CancellationThrowsAndReleasesOutput(bool beforeStart, bool existingFile)
    {
        var controller = CreateController();
        if (existingFile) File.WriteAllText(controller.OutputFile, "keep existing file");
        using var cancellation = new CancellationTokenSource();
        using var frames = new CancelAfterFirstFrameProvider(cancellation, 30, new Rational(30, 1), 64, 48);
        using var samples = new TrackedSamples(44100, 44100);
        if (beforeStart) cancellation.Cancel();

        Assert.That(async () => await controller.Encode(frames, samples, cancellation.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(samples.WasDisposed, Is.False);
        Assert.That(Directory.GetDirectories(_directory), Is.Empty);
        if (existingFile)
            Assert.That(File.ReadAllText(controller.OutputFile), Is.EqualTo("keep existing file"));
        else if (beforeStart)
            Assert.That(File.Exists(controller.OutputFile), Is.False);
        else
            using (File.Open(controller.OutputFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Test]
    public void Encode_UnsupportedVideoSize_DoesNotTruncateExistingFile()
    {
        var controller = CreateController();
        controller.VideoSettings.DestinationSize.Value = new PixelSize(2, 2);
        File.WriteAllText(controller.OutputFile, "keep existing file");
        using var frames = new FailingFrames();
        using var samples = new TrackedSamples(0, 0);
        Assert.That(async () => await controller.Encode(frames, samples, CancellationToken.None),
            Throws.TypeOf<SharpGen.Runtime.SharpGenException>());
        Assert.That(File.ReadAllText(controller.OutputFile), Is.EqualTo("keep existing file"));
        Assert.That(Directory.GetDirectories(_directory), Is.Empty);
    }

    [Test]
    public void Encode_InvalidSettingsDoNotTruncateExistingFile()
    {
        var controller = CreateController();
        controller.VideoSettings.DestinationSize.Value = new PixelSize(63, 48);
        File.WriteAllText(controller.OutputFile, "keep existing file");
        using var frames = new GradientFrameProvider(1, new Rational(30, 1), 64, 48);
        using var samples = new TrackedSamples(0, 0);
        Assert.That(async () => await controller.Encode(frames, samples, CancellationToken.None),
            Throws.ArgumentException.With.Message.Contains("even"));
        Assert.That(File.ReadAllText(controller.OutputFile), Is.EqualTo("keep existing file"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Encode_AsynchronousProviderFailurePropagatesAndReleasesOutput(bool existingFile)
    {
        var controller = CreateController();
        if (existingFile) File.WriteAllText(controller.OutputFile, "keep existing file");
        using var frames = new FailingFrames();
        using var samples = new TrackedSamples(44100, 44100);
        Assert.That(async () => await controller.Encode(frames, samples, CancellationToken.None),
            Throws.InvalidOperationException.With.Message.EqualTo("Render failed."));
        Assert.That(frames.WasDisposed, Is.False);
        Assert.That(samples.WasDisposed, Is.False);
        Assert.That(Directory.GetDirectories(_directory), Is.Empty);
        if (existingFile)
            Assert.That(File.ReadAllText(controller.OutputFile), Is.EqualTo("keep existing file"));
        using (File.Open(controller.OutputFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Test]
    public async Task A_stalled_finalize_fails_the_export_without_holding_the_media_foundation_thread()
    {
        using var stall = new StalledFinalize();
        var controller = Configure(new MFEncodingController(Path.Combine(_directory, "output.avi"))
        {
            FinalizeStallLimit = TimeSpan.FromSeconds(1),
            FinalizeWriter = stall.Run,
        });
        using var frames = new GradientFrameProvider(3, new Rational(30, 1), 64, 48);
        using var samples = new TrackedSamples(0, 0);

        Task encode = controller.Encode(frames, samples, CancellationToken.None).AsTask();
        await stall.Entered.WaitAsync(TimeSpan.FromMinutes(1));

        // Every reader waits for this thread.
        await MFThread.Dispatcher.InvokeAsync(() => { }).WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<TimeoutException>(() => encode);
        Assert.That(stall.HasReturned, Is.False, "The call is given up on, not finished.");

        stall.Release();
        await WaitUntilClosed(controller.OutputFile);
    }

    [Test]
    public async Task Cancelling_a_stalled_finalize_stops_the_export()
    {
        using var stall = new StalledFinalize();
        using var cancellation = new CancellationTokenSource();
        var controller = Configure(new MFEncodingController(Path.Combine(_directory, "output.avi"))
        {
            FinalizeWriter = stall.Run,
        });
        using var frames = new GradientFrameProvider(3, new Rational(30, 1), 64, 48);
        using var samples = new TrackedSamples(0, 0);

        Task encode = controller.Encode(frames, samples, cancellation.Token).AsTask();
        await stall.Entered.WaitAsync(TimeSpan.FromMinutes(1));
        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => encode);
        Assert.That(stall.HasReturned, Is.False, "The call is given up on, not finished.");

        stall.Release();
        await WaitUntilClosed(controller.OutputFile);
    }

    // The writer's last reference goes just after the call returns.
    private static async Task WaitUntilClosed(string file)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException) when (attempt < 300)
            {
                await Task.Delay(100);
            }
        }
    }

    private MFEncodingController CreateController(string extension = ".mp4")
        => Configure(new MFEncodingController(Path.Combine(_directory, "output" + extension)));

    private static MFEncodingController Configure(MFEncodingController controller)
    {
        controller.VideoSettings.UseHardwareAcceleration.Value = false;
        controller.VideoSettings.SourceSize.Value = new PixelSize(64, 48);
        controller.VideoSettings.DestinationSize.Value = new PixelSize(64, 48);
        return controller;
    }

    private sealed class TrackedSamples(long count, int rate) : ISampleProvider
    {
        public AudioChannelLayout ChannelLayout => AudioChannelLayout.Stereo;

        private readonly SineSampleProvider _inner = new(count, rate);
        public long SampleCount => count;
        public long SampleRate => rate;
        public long RequestedSamples { get; private set; }
        public bool WasDisposed { get; private set; }

        public async ValueTask<AudioBuffer?> ReadNextSamples(int length)
        {
            await Task.Yield();
            Assert.That(length, Is.InRange(1, count - RequestedSamples));
            RequestedSamples += length;
            return await _inner.ReadNextSamples(length);
        }

        public void Dispose() => WasDisposed = true;
    }

    // A Finalize that does not return until the test lets it.
    private sealed class StalledFinalize : IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();

        public Task Entered => _entered.Task;

        public bool HasReturned { get; private set; }

        public void Run(IMFSinkWriter writer)
        {
            _entered.SetResult();
            _released.Wait();
            writer.Finalize();
            HasReturned = true;
        }

        public void Release() => _released.Set();

        // A failed test must not leave the call waiting on a disposed event.
        public void Dispose() => Release();
    }

    private sealed class FailingFrames : IFrameProvider
    {
        public long FrameCount => 30;
        public Rational FrameRate => new(30, 1);
        public bool WasDisposed { get; private set; }

        public async ValueTask<Bitmap?> ReadNextFrame()
        {
            await Task.Yield();
            throw new InvalidOperationException("Render failed.");
        }

        public void Dispose() => WasDisposed = true;
    }
}

[TestFixture]
public class MFFinalizeWaitTests
{
    // short wait: what the tests let pass
    private static readonly TimeSpan s_limit = TimeSpan.FromMilliseconds(600);

    [Test]
    public async Task A_call_that_keeps_writing_is_waited_for()
    {
        var finalizing = new TaskCompletionSource();
        long length = 0;
        var elapsed = Stopwatch.StartNew();

        await MFEncodingController.WaitForFinalize(finalizing.Task, () =>
        {
            if (elapsed.Elapsed >= s_limit * 3) finalizing.TrySetResult();
            return ++length;
        }, s_limit, CancellationToken.None);

        Assert.That(finalizing.Task.IsCompleted, Is.True);
    }

    [Test]
    public async Task A_call_that_stops_writing_is_reported()
    {
        var elapsed = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() => MFEncodingController.WaitForFinalize(
            new TaskCompletionSource().Task, () => 0, s_limit, CancellationToken.None));

        Assert.That(elapsed.Elapsed, Is.GreaterThanOrEqualTo(s_limit));
    }

    [Test]
    public async Task A_failed_call_reports_its_failure()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => MFEncodingController.WaitForFinalize(
            Task.FromException(new InvalidOperationException()), () => 0, s_limit, CancellationToken.None));
    }

    [Test]
    public async Task Cancelling_gives_up_on_a_call_that_stopped_writing()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.CancelAfter(s_limit);

        await Assert.CatchAsync<OperationCanceledException>(() => MFEncodingController.WaitForFinalize(
            new TaskCompletionSource().Task, () => 0, TimeSpan.FromHours(1), cancellation.Token));
    }

    [Test]
    public async Task Cancelling_gives_up_on_a_call_that_keeps_writing()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        long length = 0;

        await Assert.CatchAsync<OperationCanceledException>(() => MFEncodingController.WaitForFinalize(
                new TaskCompletionSource().Task, () => ++length, TimeSpan.FromHours(1), cancellation.Token)
            .WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Test]
    public async Task Cancelling_lets_a_call_about_to_return_release_the_file()
    {
        var finalizing = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        _ = Task.Delay(s_limit).ContinueWith(_ => finalizing.SetResult(), TaskScheduler.Default);

        await Assert.CatchAsync<OperationCanceledException>(() => MFEncodingController.WaitForFinalize(
            finalizing.Task, () => 0, TimeSpan.FromHours(1), cancellation.Token));

        Assert.That(finalizing.Task.IsCompleted, Is.True);
    }
}

[TestFixture]
public class MFEncodingTimestampTests
{
    [Test]
    public void FractionalRateDoesNotAccumulateRoundingError()
    {
        Assert.That(MFEncodingController.GetTimestamp(30000, 30000, 1001), Is.EqualTo(1001L * TimeSpan.TicksPerSecond));
        Assert.That(MFEncodingController.GetTimestamp(1, 30000, 1001), Is.EqualTo(333666));
        Assert.That(MFEncodingController.GetTimestamp(2, 30000, 1001), Is.EqualTo(667333));
    }

    [Test]
    public void LongTimelineDoesNotOverflowIntermediateProduct()
    {
        long position = 44100L * 86400 * 365;
        Assert.That(MFEncodingController.GetTimestamp(position, 44100), Is.EqualTo(TimeSpan.TicksPerDay * 365));
    }
}
