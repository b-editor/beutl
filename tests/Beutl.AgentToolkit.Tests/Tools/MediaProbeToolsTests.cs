using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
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
    public async Task Stdio_exposes_probe_media_without_a_session_in_schema_order()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        McpClientTool tool = tools.Single(tool => tool.Name == "probe_media");
        JsonElement schema = tool.JsonSchema;
        JsonElement probe = schema.GetProperty("properties");
        Assert.Multiple(() =>
        {
            Assert.That(tool.Description, Is.Not.Empty);
            Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint, Is.True);
            // Declaration order matches execution order; live targeting adds instanceId but no sceneId.
            Assert.That(probe.EnumerateObject().Select(property => property.Name),
                Is.EqualTo(new[] { "path", "paths", "instanceId" }));
            Assert.That(schema.TryGetProperty("required", out JsonElement required)
                ? required.EnumerateArray().Select(item => item.GetString())
                : [], Is.Empty);
        });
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
    public async Task Probe_reports_animated_image_duration_and_frame_rate()
    {
        string directory = TestWorkspace.CreateDirectory();
        string gif = Path.Combine(directory, "animated.gif");
        File.WriteAllBytes(gif, CreateTwoFrameGif());
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        ProbeMediaResponse response = await CallAsync(server.Client, new() { ["path"] = gif });

        ProbedMediaFile file = response.Files.Single();
        Assert.Multiple(() =>
        {
            Assert.That(file.Kind, Is.EqualTo("image"));
            Assert.That(file.Width, Is.EqualTo(1));
            Assert.That(file.Height, Is.EqualTo(1));
            Assert.That(file.Format, Is.EqualTo("Gif"));
            Assert.That(file.Animated, Is.True);
            Assert.That(file.FrameCount, Is.EqualTo(2));
            Assert.That(file.DurationSeconds, Is.EqualTo(0.2).Within(0.0001));
            Assert.That(file.FrameRate, Is.EqualTo(10).Within(0.0001));
            Assert.That(file.FrameRateNumerator, Is.EqualTo(10));
            Assert.That(file.FrameRateDenominator, Is.EqualTo(1));
            Assert.That(file.Error, Is.Null);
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
        string folder = Directory.CreateDirectory(Path.Combine(directory, "folder.png")).FullName;
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        ProbeMediaResponse response = await CallAsync(server.Client,
            new() { ["paths"] = new[] { wav, missing, corrupt, "relative.png", folder, "" } });

        Assert.Multiple(() =>
        {
            Assert.That(response.Files, Has.Count.EqualTo(6));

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

            ProbedMediaFile directoryPath = response.Files[4];
            Assert.That(directoryPath.Exists, Is.False);
            Assert.That(directoryPath.Error, Does.Contain("directory"));

            ProbedMediaFile empty = response.Files[5];
            Assert.That(empty.Exists, Is.False);
            Assert.That(empty.Error, Is.Not.Null.And.Not.Empty);
        });
    }

    [Test]
    public async Task Probe_deduplicates_path_and_paths_preserving_first_occurrence()
    {
        string directory = TestWorkspace.CreateDirectory();
        string first = WriteImage(directory, "first.png", 4, 3);
        string second = WriteImage(directory, "second.png", 2, 5);
        string alternateFirst = Path.Combine(directory, ".", Path.GetFileName(first));
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        ProbeMediaResponse combined = await CallAsync(server.Client, new()
        {
            ["path"] = first,
            ["paths"] = new[] { alternateFirst, second, first }
        });
        ProbeMediaResponse batch = await CallAsync(server.Client, new()
        {
            ["paths"] = new[] { second, alternateFirst, first, second }
        });

        Assert.Multiple(() =>
        {
            Assert.That(combined.Files.Select(file => file.Path), Is.EqualTo(new[] { first, second }));
            Assert.That(batch.Files.Select(file => file.Path), Is.EqualTo(new[] { second, first }));
        });
    }

    [Test]
    public async Task Probe_deduplicates_paths_by_the_volumes_actual_casing()
    {
        string directory = TestWorkspace.CreateDirectory();
        string lower = WriteImage(directory, "clip.png", 2, 2);
        string upper = Path.Combine(directory, "Clip.png");
        bool caseSensitive = !File.Exists(upper);
        if (caseSensitive)
            WriteImage(directory, "Clip.png", 3, 3);
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        ProbeMediaResponse response = await CallAsync(server.Client, new() { ["paths"] = new[] { lower, upper } });

        Assert.That(response.Files.Select(file => file.Path),
            Is.EqualTo(caseSensitive ? new[] { lower, upper } : new[] { lower }));
    }

    [Test]
    public async Task Probe_rejects_empty_requests_and_more_than_20_paths()
    {
        string directory = TestWorkspace.CreateDirectory();
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        string[] twenty = Enumerable.Range(0, 20)
            .Select(index => Path.Combine(directory, $"missing-{index}.png"))
            .ToArray();
        string[] twentyOne = [.. twenty, Path.Combine(directory, "missing-20.png")];

        ToolResult<ProbeMediaResponse> noArguments = ToolResultReader.Read<ProbeMediaResponse>(
            await server.Client.CallToolAsync("probe_media", new Dictionary<string, object?>()));
        ToolResult<ProbeMediaResponse> emptyPaths = ToolResultReader.Read<ProbeMediaResponse>(
            await server.Client.CallToolAsync("probe_media",
                new Dictionary<string, object?> { ["paths"] = Array.Empty<string>() }));
        ToolResult<ProbeMediaResponse> tooMany = ToolResultReader.Read<ProbeMediaResponse>(
            await server.Client.CallToolAsync("probe_media",
                new Dictionary<string, object?> { ["paths"] = twentyOne }));
        ToolResult<ProbeMediaResponse> pathAndTooMany = ToolResultReader.Read<ProbeMediaResponse>(
            await server.Client.CallToolAsync("probe_media",
                new Dictionary<string, object?> { ["path"] = twenty[0], ["paths"] = twenty }));
        ProbeMediaResponse atLimit = await CallAsync(server.Client,
            new() { ["paths"] = twenty });

        Assert.Multiple(() =>
        {
            Assert.That(noArguments.IsSuccess, Is.False);
            Assert.That(noArguments.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(emptyPaths.IsSuccess, Is.False);
            Assert.That(emptyPaths.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(tooMany.IsSuccess, Is.False);
            Assert.That(tooMany.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(tooMany.Error?.Message, Does.Contain("20"));
            Assert.That(tooMany.Error?.Target, Is.EqualTo("paths"));
            Assert.That(pathAndTooMany.IsSuccess, Is.False);
            Assert.That(pathAndTooMany.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(atLimit.Files.Select(file => file.Path), Is.EqualTo(twenty));
        });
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

        ToolResult<ProbeMediaResponse> result = await tools.ProbeMedia(path: clip);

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

    // A black and then a white 1 x 1 frame of 100 ms each: 2 frames over 0.2 s, or 10 fps.
    private static byte[] CreateTwoFrameGif()
    {
        return
        [
            .. "GIF89a"u8, 1, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF,
            .. Frame(colorIndex: 0),
            .. Frame(colorIndex: 1),
            0x3B,
        ];

        // The LZW data is a clear code, the color index and the end code.
        static byte[] Frame(int colorIndex)
            => [0x21, 0xF9, 4, 0, 10, 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, colorIndex == 0 ? (byte)0x44 : (byte)0x4C, 1, 0];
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
