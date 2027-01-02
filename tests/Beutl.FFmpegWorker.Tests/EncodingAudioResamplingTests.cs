using Beutl.Audio;
using Beutl.FFmpegWorker.Decoding;
using Beutl.FFmpegWorker.Encoding;
using Beutl.Media;
using Beutl.Media.Decoding;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture]
public sealed class EncodingAudioResamplingTests
{
    private string _workDir = string.Empty;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        FFmpegTestHelpers.RequireFFmpeg();
    }

    [SetUp]
    public void SetUp()
    {
        _workDir = Path.Combine(Path.GetTempPath(), $"beutl-audio-resample-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (_workDir.Length > 0 && Directory.Exists(_workDir))
            Directory.Delete(_workDir, recursive: true);
    }

    [TestCase(44100, 48000, "aac", "mp4")]
    [TestCase(48000, 44100, "aac", "mp4")]
    [TestCase(44100, 48000, "libopus", "mkv")]
    [TestCase(44100, 0, "libopus", "mkv")]
    [TestCase(44100, 48000, "pcm_s16le", "mov")]
    public async Task AudioAtDifferentProviderRate_IsResampledToEncoderRate(
        int providerRate, int configuredEncoderRate, string audioCodec, string extension)
    {
        if (MediaCodec.FindEncoder(audioCodec) == null)
            Assert.Ignore($"This FFmpeg build has no {audioCodec} encoder.");

        string path = Path.Combine(_workDir, $"resampled-{providerRate}-{configuredEncoderRate}.{extension}");
        const int durationSeconds = 1;
        long sampleCount = (long)providerRate * durationSeconds;

        var controller = new FFmpegEncodingController(path, new FFmpegEncodingSettings());
        controller.AudioSettings.Codec.Value = new CodecRecord(audioCodec, audioCodec);
        controller.AudioSettings.SampleRate.Value = configuredEncoderRate;
        controller.AudioSettings.Channels.Value = 2;
        controller.AudioSettings.Format.Value = FFmpegAudioEncoderSettings.AudioFormat.Default;

        using (var frames = new GradientFrameProvider(0, new Rational(30), 32, 32))
        using (var samples = new SineSampleProvider(sampleCount, providerRate))
        {
            await controller.Encode(frames, samples, CancellationToken.None);
        }

        using var reader = new FFmpegReader(path, new MediaOptions(MediaMode.Audio), new FFmpegDecodingSettings());
        int actualOutputRate = reader.AudioInfo.SampleRate;
        int expectedRate = configuredEncoderRate > 0 ? configuredEncoderRate : actualOutputRate;
        Assert.That(actualOutputRate, Is.EqualTo(expectedRate));
        Assert.That(actualOutputRate, Is.Not.EqualTo(providerRate),
            "Test case must exercise a real sample-rate conversion.");

        // Measure the middle half-second to avoid codec priming / trailing fade edges.
        int start = actualOutputRate / 4;
        int length = actualOutputRate / 2;
        Assert.That(reader.ReadAudio(start, length, out AudioBuffer? decoded), Is.True);
        using (decoded)
        {
            ReadOnlySpan<float> left = decoded!.GetChannelData(0);
            int shiftedFrequency = (int)Math.Round(440.0 * actualOutputRate / providerRate);
            double originalTone = SpeakerToneSampleProvider.ToneLevel(left, 440, actualOutputRate);
            double shiftedTone = SpeakerToneSampleProvider.ToneLevel(left, shiftedFrequency, actualOutputRate);

            Assert.Multiple(() =>
            {
                Assert.That(reader.AudioInfo.Duration.ToDouble(), Is.EqualTo(durationSeconds).Within(0.08));
                Assert.That(originalTone, Is.GreaterThan(0.15), "Resampled audio must preserve the 440 Hz tone.");
                Assert.That(originalTone, Is.GreaterThan(shiftedTone * 10),
                    $"Audio was not resampled cleanly: 440 Hz level={originalTone:F4}, pitch-shifted {shiftedFrequency} Hz level={shiftedTone:F4}.");
            });
        }
    }
}
