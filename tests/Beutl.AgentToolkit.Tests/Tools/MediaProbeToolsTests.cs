using System.Diagnostics.CodeAnalysis;
using System.Text;
using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using ModelContextProtocol.Client;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class MediaProbeToolsTests
{
    [Test]
    public async Task Stdio_exposes_probe_media_without_a_session()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        var probe = tools.Single(tool => tool.Name == "probe_media").JsonSchema.GetProperty("properties");
        Assert.That(probe.EnumerateObject().Select(property => property.Name),
            Is.EquivalentTo(new[] { "paths", "path", "instanceId" }));
    }

    [Test]
    public async Task Probe_reports_still_image_dimensions_and_format()
    {
        string directory = TestWorkspace.CreateDirectory();
        string png = WriteImage(directory, "still.png", 8, 6);
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        ProbeMediaResponse response = await CallAsync(server.Client, new() { ["path"] = png });

        ProbedMediaFile file = response.Files.Single();
        Assert.Multiple(() =>
        {
            Assert.That(file.Path, Is.EqualTo(png));
            Assert.That(file.Exists, Is.True);
            Assert.That(file.FileSizeBytes, Is.EqualTo(new FileInfo(png).Length));
            Assert.That(file.Kind, Is.EqualTo("image"));
            Assert.That(file.Error, Is.Null);
            Assert.That(file.Width, Is.EqualTo(8));
            Assert.That(file.Height, Is.EqualTo(6));
            Assert.That(file.Format, Is.EqualTo("Png"));
            Assert.That(file.Animated, Is.False);
        });
    }

    [Test]
    public async Task Probe_reports_audio_stream_and_batch_errors_per_file()
    {
        string directory = TestWorkspace.CreateDirectory();
        string wav = Path.Combine(directory, "tone.wav");
        WriteWav(wav, sampleRate: 44100, channels: 2, seconds: 1);
        string missing = Path.Combine(directory, "missing.png");
        string corrupt = Path.Combine(directory, "corrupt.xyz");
        File.WriteAllText(corrupt, "not media");
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        ProbeMediaResponse response = await CallAsync(server.Client,
            new() { ["paths"] = new[] { wav, missing, corrupt, "relative.png" } });

        Assert.Multiple(() =>
        {
            Assert.That(response.Files, Has.Count.EqualTo(4));

            ProbedMediaFile audio = response.Files[0];
            Assert.That(audio.Kind, Is.EqualTo("audio"));
            Assert.That(audio.SampleRate, Is.EqualTo(44100));
            Assert.That(audio.Channels, Is.EqualTo(2));
            Assert.That(audio.DurationSeconds, Is.EqualTo(1).Within(0.01));
            Assert.That(audio.AudioCodec, Is.Not.Null.And.Not.Empty);
            Assert.That(audio.HasAudio, Is.True);
            Assert.That(audio.HasVideo, Is.False);
            Assert.That(audio.Error, Is.Null);

            ProbedMediaFile absent = response.Files[1];
            Assert.That(absent.Path, Is.EqualTo(missing));
            Assert.That(absent.Exists, Is.False);
            Assert.That(absent.FileSizeBytes, Is.Null);
            Assert.That(absent.Kind, Is.EqualTo("image"));
            Assert.That(absent.Error, Is.Not.Null.And.Not.Empty);

            ProbedMediaFile unreadable = response.Files[2];
            Assert.That(unreadable.Exists, Is.True);
            Assert.That(unreadable.Kind, Is.EqualTo("unknown"));
            Assert.That(unreadable.Error, Is.Not.Null.And.Not.Empty);

            ProbedMediaFile relative = response.Files[3];
            Assert.That(relative.Exists, Is.False);
            Assert.That(relative.Kind, Is.EqualTo("unknown"));
            Assert.That(relative.Error, Does.Contain("absolute"));
        });
    }

    [Test]
    public async Task Probe_without_any_path_is_a_validation_error()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        ToolResult<ProbeMediaResponse> result = ToolResultReader.Read<ProbeMediaResponse>(
            await server.Client.CallToolAsync("probe_media", new Dictionary<string, object?>()));

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
    }

    [Test]
    public async Task Probe_reports_video_stream_from_a_registered_decoder()
    {
        string directory = TestWorkspace.CreateDirectory();
        string clip = Path.Combine(directory, "clip.fakevid");
        File.WriteAllBytes(clip, [0]);
        var decoders = new DecoderRegistry(new ExtensionConfig());
        decoders.Register(new FakeDecoderInfo());
        var tools = new MediaProbeTools(decoders);

        ToolResult<ProbeMediaResponse> result = await tools.ProbeMedia(paths: [clip]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.ToString());
        ProbedMediaFile file = result.Value!.Files.Single();
        Assert.Multiple(() =>
        {
            Assert.That(file.Kind, Is.EqualTo("video"));
            Assert.That(file.Width, Is.EqualTo(640));
            Assert.That(file.Height, Is.EqualTo(360));
            Assert.That(file.FrameRateNumerator, Is.EqualTo(30000));
            Assert.That(file.FrameRateDenominator, Is.EqualTo(1001));
            Assert.That(file.FrameRate, Is.EqualTo(29.9700).Within(0.0001));
            Assert.That(file.DurationSeconds, Is.EqualTo(2).Within(0.0001));
            Assert.That(file.FrameCount, Is.EqualTo(60));
            Assert.That(file.HasVideo, Is.True);
            Assert.That(file.HasAudio, Is.True);
            Assert.That(file.VideoCodec, Is.EqualTo("fake-h264"));
            Assert.That(file.AudioCodec, Is.EqualTo("fake-aac"));
            Assert.That(file.SampleRate, Is.EqualTo(48000));
            Assert.That(file.Channels, Is.EqualTo(2));
            Assert.That(file.ColorTransfer, Is.EqualTo("Bt709"));
            Assert.That(file.ColorPrimaries, Is.EqualTo("Bt709"));
            Assert.That(file.ColorMatrix, Is.EqualTo("Bt709"));
            Assert.That(file.ColorRange, Is.EqualTo("Limited"));
            Assert.That(file.HasIccProfile, Is.True);
            Assert.That(file.Error, Is.Null);
        });
    }

    private static async Task<ProbeMediaResponse> CallAsync(
        McpClient client, Dictionary<string, object?> arguments)
    {
        ToolResult<ProbeMediaResponse> result = ToolResultReader.Read<ProbeMediaResponse>(
            await client.CallToolAsync("probe_media", arguments));
        Assert.That(result.IsSuccess, Is.True, result.Error?.ToString());
        return result.Value!;
    }

    private static string WriteImage(string directory, string name, int width, int height)
    {
        using var image = new SKBitmap(width, height);
        image.Erase(SKColors.Red);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, png.ToArray());
        return path;
    }

    // 16-bit PCM silence with a plain WAV header, as the rhythm tests write.
    private static void WriteWav(string path, int sampleRate, int channels, double seconds)
    {
        int sampleCount = (int)Math.Round(seconds * sampleRate);
        int dataBytes = sampleCount * channels * sizeof(short);
        using var stream = new FileStream(path, FileMode.CreateNew);
        using var writer = new BinaryWriter(stream);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * sizeof(short));
        writer.Write((short)(channels * sizeof(short)));
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        writer.Write(new byte[dataBytes]);
    }

    private sealed class FakeDecoderInfo : IDecoderInfo
    {
        public string Name => "Fake Decoder";

        public MediaReader? Open(string file, MediaOptions options) => new FakeReader();

        public IEnumerable<string> VideoExtensions() => [".fakevid"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    private sealed class FakeReader : MediaReader
    {
        public override VideoStreamInfo VideoInfo => new(
            "fake-h264",
            new Rational(2, 1),
            new PixelSize(640, 360),
            new Rational(30000, 1001))
        {
            NumFrames = 60,
            ColorTags = new VideoColorTags(
                BitmapColorTransfer.Bt709,
                BitmapColorPrimaries.Bt709,
                VideoColorMatrix.Bt709,
                VideoColorRange.Limited),
            HasIccProfile = true
        };

        public override AudioStreamInfo AudioInfo => new("fake-aac", new Rational(2, 1), 48000, 2);

        public override bool HasVideo => true;

        public override bool HasAudio => true;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }
}
