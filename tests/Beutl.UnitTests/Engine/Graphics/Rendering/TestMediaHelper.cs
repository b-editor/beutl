using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

internal static class TestMediaHelper
{
    public static Uri CreateTestImageUri(int width, int height, Color? fillColor = null)
    {
        using var bitmap = new Bitmap(width, height);

        var color = fillColor ?? Colors.White;
        var pixel = new Bgra8888(color.B, color.G, color.R, color.A);
        bitmap.GetPixelSpan<Bgra8888>().Fill(pixel);

        using var stream = new MemoryStream();
        bitmap.Save(stream, EncodedImageFormat.Png);
        byte[] data = stream.ToArray();

        return UriHelper.CreateBase64DataUri("image/png", data);
    }

    public static DecoderRegistry CreateRegistry()
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(new TestDecoderInfo());
        decoders.Register(BuiltInDecoders.Wave);
        return decoders;
    }

    public static string CreateTestVideoFile(int width, int height, Rational frameRate, int frameCount)
    {
        // Encode parameters in the file name so the test decoder can read them
        var fileName = $"test-video-{width}x{height}@{frameRate.Numerator}_{frameRate.Denominator}f{frameCount}.testvideo";
        var filePath = Path.Combine(Path.GetTempPath(), fileName);

        if (!File.Exists(filePath))
        {
            File.WriteAllBytes(filePath, []);
        }

        return filePath;
    }

    public static (int Width, int Height, Rational FrameRate, int FrameCount) ParseTestVideoPath(string path)
    {
        var fileName = Path.GetFileNameWithoutExtension(path);
        // Format: test-video-100x100@30_1f300
        var match = System.Text.RegularExpressions.Regex.Match(
            fileName,
            @"test-video-(\d+)x(\d+)@(\d+)_(\d+)f(\d+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (!match.Success)
            throw new FormatException($"Invalid test video path: {path}");

        return (
            int.Parse(match.Groups[1].Value),
            int.Parse(match.Groups[2].Value),
            new Rational(int.Parse(match.Groups[3].Value), int.Parse(match.Groups[4].Value)),
            int.Parse(match.Groups[5].Value)
        );
    }

    // The file NAME encodes the audio params for TestAudioReader to read back; duration is in milliseconds to keep
    // the name integer-only. The audio path routes to a separate TestAudioReader, so .testvideo is untouched.
    public static string CreateTestAudioFile(int sampleRate = 44100, int channels = 2, double durationSeconds = 2.0)
    {
        int ms = (int)Math.Round(durationSeconds * 1000);
        var fileName = $"test-audio-{sampleRate}_{channels}_{ms}.testaudio";
        var filePath = Path.Combine(Path.GetTempPath(), fileName);
        if (!File.Exists(filePath))
        {
            File.WriteAllBytes(filePath, []);
        }

        return filePath;
    }

    public static (int SampleRate, int Channels, int DurationMs) ParseTestAudioPath(string path)
    {
        var fileName = Path.GetFileNameWithoutExtension(path);
        // Format: test-audio-44100_2_2000
        var match = System.Text.RegularExpressions.Regex.Match(
            fileName,
            @"test-audio-(\d+)_(\d+)_(\d+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
            throw new FormatException($"Invalid test audio path: {path}");

        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value));
    }
}

internal sealed class TestDecoderInfo : IDecoderInfo
{
    public Action<Bitmap>? PaintFrame { get; init; }

    public string Name => "Test Decoder";

    public MediaReader? Open(string file, MediaOptions options)
    {
        if (Path.GetExtension(file).Equals(".testaudio", StringComparison.OrdinalIgnoreCase))
        {
            var (rate, channels, ms) = TestMediaHelper.ParseTestAudioPath(file);
            return new TestAudioReader(rate, channels, MediaTime.FromSeconds(ms / 1000d));
        }

        if (!IsSupported(file))
            return null;

        var (width, height, frameRate, frameCount) = TestMediaHelper.ParseTestVideoPath(file);
        return new TestMediaReader(new PixelSize(width, height), frameRate, frameCount) { PaintFrame = PaintFrame };
    }

    public bool IsSupported(string file)
    {
        var ext = Path.GetExtension(file);
        return ext.Equals(".testvideo", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".testaudio", StringComparison.OrdinalIgnoreCase);
    }

    public IEnumerable<string> VideoExtensions() => [".testvideo"];

    public IEnumerable<string> AudioExtensions() => [".testaudio"];
}

internal sealed class TestMediaReader : MediaReader
{
    private readonly PixelSize _frameSize;
    private readonly int _frameCount;
    private readonly VideoStreamInfo _videoInfo;
    private readonly AudioStreamInfo _audioInfo;

    public Action<Bitmap>? PaintFrame { get; init; }

    public TestMediaReader(PixelSize frameSize, Rational frameRate, int frameCount)
    {
        _frameSize = frameSize;
        _frameCount = frameCount;
        _videoInfo = new VideoStreamInfo(
            "test",
            frameCount,
            frameSize,
            frameRate);
        _audioInfo = new AudioStreamInfo(
            "test",
            Rational.Zero,
            44100,
            2);
    }

    public override VideoStreamInfo VideoInfo => _videoInfo;

    public override AudioStreamInfo AudioInfo => _audioInfo;

    public override bool HasVideo => true;

    public override bool HasAudio => false;

    public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        if (frame < 0 || frame >= _frameCount)
        {
            image = null;
            return false;
        }

        var bitmap = new Bitmap(_frameSize.Width, _frameSize.Height);
        byte colorValue = (byte)((frame * 10) % 256);
        bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(colorValue, colorValue, colorValue, 255));
        PaintFrame?.Invoke(bitmap);
        image = Ref<Bitmap>.Create(bitmap);
        return true;
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        sound = null;
        return false;
    }
}

// Emits a synthetic 440 Hz stereo sine so a SourceSound-backed visualizer composes non-empty samples. Separate
// from the video TestMediaReader so the .testvideo path is untouched.
internal sealed class TestAudioReader : MediaReader
{
    private readonly VideoStreamInfo _videoInfo;
    private readonly AudioStreamInfo _audioInfo;

    public TestAudioReader(int sampleRate, int channels, MediaTime duration)
    {
        _videoInfo = new VideoStreamInfo("test", 0, default, new Rational(1, 1));
        _audioInfo = new AudioStreamInfo(
            "test",
            new Rational(duration.Flicks, MediaTime.FlicksPerSecond),
            sampleRate,
            channels);
    }

    public override VideoStreamInfo VideoInfo => _videoInfo;

    public override AudioStreamInfo AudioInfo => _audioInfo;

    public override bool HasVideo => false;

    public override bool HasAudio => true;

    public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        image = null;
        return false;
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        if (length <= 0)
        {
            sound = null;
            return false;
        }

        int rate = _audioInfo.SampleRate;
        var audio = new AudioBuffer(rate, 2, length);
        Span<float> left = audio.GetChannelData(0);
        Span<float> right = audio.GetChannelData(1);
        const float freq = 440f;
        for (int i = 0; i < length; i++)
        {
            // start may be negative (window centred before t=0); emit a continuous tone regardless.
            long n = (long)start + i;
            float v = 0.5f * MathF.Sin(2f * MathF.PI * freq * n / rate);
            left[i] = v;
            right[i] = v;
        }

        sound = audio;
        return true;
    }
}
