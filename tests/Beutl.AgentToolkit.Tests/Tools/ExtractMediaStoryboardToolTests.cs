using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Media;
using Beutl.Media.Decoding;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class ExtractMediaStoryboardToolTests
{
    [Test]
    public async Task Extract_media_storyboard_works_without_a_session()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(workspace);
        server.Services.GetRequiredService<DecoderRegistry>().Register(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        CallToolResult call = await server.Client.CallToolAsync(
            "extract_media_storyboard",
            new Dictionary<string, object?>
            {
                ["path"] = video,
                ["outputDirectory"] = outputDirectory,
                ["sampleCount"] = 3,
            }
        );
        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(call);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value!.Frames, Has.Count.EqualTo(3));
            Assert.That(result.Value.Frames.Select(frame => frame.FrameIndex), Is.EqualTo(new[] { 15L, 45L, 75L }));
            Assert.That(File.Exists(result.Value.ContactSheetPath), Is.True);
            Assert.That(result.Value.Frames.Select(frame => frame.StillPath), Has.All.Matches<string>(File.Exists));
            Assert.That(call.Content.OfType<TextContentBlock>(), Has.Exactly(1).Items);
            Assert.That(call.Content.OfType<ImageContentBlock>(), Is.Empty);
        });
    }

    [Test]
    public async Task Extract_media_storyboard_explicit_times_returns_frames_in_ascending_order()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        CallToolResult call = await tools.ExtractMediaStoryboard(
            video,
            outputDirectory,
            timeSeconds: [0.5, 0.1],
            basename: "explicit",
            cancellationToken: CancellationToken.None
        );
        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(call);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        MediaStoryboardResponse response = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(response.Width, Is.EqualTo(160));
            Assert.That(response.Height, Is.EqualTo(90));
            Assert.That(response.FrameRate, Is.EqualTo(30).Within(1e-6));
            Assert.That(response.DurationSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.Frames, Has.Count.EqualTo(2));
            Assert.That(response.Frames.Select(frame => frame.Name), Is.EqualTo(new[] { "t:0.1", "t:0.5" }));
            Assert.That(response.Frames.Select(frame => frame.FrameIndex), Is.EqualTo(new[] { 3L, 15L }));
            Assert.That(response.Frames[0].TimeSeconds, Is.EqualTo(0.1).Within(1e-6));
            Assert.That(response.Frames[1].TimeSeconds, Is.EqualTo(0.5).Within(1e-6));
            Assert.That(Path.GetFileName(response.Frames[0].StillPath), Is.EqualTo("explicit-frame-00-00000100ms.png"));
            Assert.That(Path.GetFileName(response.Frames[1].StillPath), Is.EqualTo("explicit-frame-01-00000500ms.png"));
            Assert.That(Path.GetFileName(response.ContactSheetPath), Is.EqualTo("explicit-contact-sheet.png"));
            Assert.That(response.Frames[0].ShotStartSeconds, Is.Null);
            Assert.That(response.Frames[0].ShotEndSeconds, Is.Null);
            Assert.That(File.Exists(response.ContactSheetPath), Is.True);
            Assert.That(response.Frames.Select(frame => frame.StillPath), Has.All.Matches<string>(File.Exists));
            JsonObject json = JsonNode.Parse(call.Content.OfType<TextContentBlock>().Single().Text)![
                "value"
            ]!.AsObject();
            Assert.That(json["frames"]![0]!.AsObject().ContainsKey("shotStartSeconds"), Is.False);
            Assert.That(json["frames"]![0]!.AsObject().ContainsKey("shotEndSeconds"), Is.False);
        });
    }

    [Test]
    public async Task Extract_media_storyboard_sample_count_uses_slice_midpoints()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                outputDirectory,
                sampleCount: 3,
                basename: "samples",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(
                result.Value!.Frames.Select(frame => frame.Name),
                Is.EqualTo(new[] { "sample-1", "sample-2", "sample-3" })
            );
            Assert.That(result.Value.Frames.Select(frame => frame.FrameIndex), Is.EqualTo(new[] { 15L, 45L, 75L }));
            Assert.That(
                result.Value.Frames.Select(frame => frame.TimeSeconds),
                Is.EqualTo(new[] { 0.5, 1.5, 2.5 }).Within(1e-6)
            );
            Assert.That(
                Path.GetFileName(result.Value.Frames[0].StillPath),
                Is.EqualTo("samples-frame-00-00000500ms.png")
            );
            Assert.That(result.Value.Frames.Select(frame => frame.ShotStartSeconds), Is.All.Null);
        });
    }

    [Test]
    public async Task Extract_media_storyboard_sample_count_respects_a_window()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                outputDirectory,
                sampleCount: 2,
                startSeconds: 1.0,
                durationSeconds: 1.0,
                basename: "window",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Frames.Select(frame => frame.FrameIndex), Is.EqualTo(new[] { 38L, 53L }));
            Assert.That(result.Value.Frames[0].TimeSeconds, Is.EqualTo(38 / 30.0).Within(1e-6));
            Assert.That(result.Value.Frames[1].TimeSeconds, Is.EqualTo(53 / 30.0).Within(1e-6));
        });
    }

    [Test]
    public async Task Extract_media_storyboard_sample_count_returns_each_window_frame_once_when_window_is_shorter()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                outputDirectory,
                sampleCount: 5,
                startSeconds: 0,
                durationSeconds: 0.05,
                basename: "short-window",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Frames.Select(frame => frame.Name), Is.EqualTo(new[] { "sample-1", "sample-2" }));
            Assert.That(result.Value.Frames.Select(frame => frame.FrameIndex), Is.EqualTo(new[] { 0L, 1L }));
        });
    }

    [Test]
    public async Task Extract_media_storyboard_without_times_samples_one_midpoint_per_detected_shot()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo { ShotStarts = [30, 60] };
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                outputDirectory,
                basename: "shots",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Frames, Has.Count.EqualTo(3));
            Assert.That(
                result.Value.Frames.Select(frame => frame.Name),
                Is.EqualTo(new[] { "shot-0", "shot-1", "shot-2" })
            );
            Assert.That(result.Value.Frames.Select(frame => frame.FrameIndex), Is.EqualTo(new[] { 15L, 45L, 75L }));
            Assert.That(
                result.Value.Frames.Select(frame => frame.ShotStartSeconds),
                Is.EqualTo(new[] { 0.0, 1.0, 2.0 }).Within(1e-3)
            );
            Assert.That(
                result.Value.Frames.Select(frame => frame.ShotEndSeconds),
                Is.EqualTo(new[] { 1.0, 2.0, 3.0 }).Within(1e-3)
            );
        });
    }

    [Test]
    public async Task Extract_media_storyboard_keeps_the_frame_of_a_one_frame_shot_inside_it()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo { ShotStarts = [30, 31] };
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                Path.Combine(workspace, "storyboard"),
                minIntervalSeconds: 0.01,
                basename: "short",
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Frames.Select(frame => frame.FrameIndex), Is.EqualTo(new[] { 15L, 30L, 60L }));
    }

    [Test]
    [TestCase(0, 160, 90)]
    [TestCase(80, 80, 45)]
    [TestCase(1000, 160, 90)]
    [TestCase(1280, 160, 90)]
    public async Task Extract_media_storyboard_scales_down_but_never_up(
        int maxLongEdge,
        int expectedWidth,
        int expectedHeight
    )
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                Path.Combine(workspace, "storyboard"),
                timeSeconds: [0.5],
                basename: "scaled",
                maxLongEdge: maxLongEdge,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using SKBitmap still = SKBitmap.Decode(result.Value!.Frames[0].StillPath);
        Assert.Multiple(() =>
        {
            Assert.That(still, Is.Not.Null);
            Assert.That(still.Width, Is.EqualTo(expectedWidth));
            Assert.That(still.Height, Is.EqualTo(expectedHeight));
            Assert.That(result.Value.Width, Is.EqualTo(160));
            Assert.That(result.Value.Height, Is.EqualTo(90));
        });
    }

    [Test]
    public async Task Extract_media_storyboard_refuses_overwrite_before_writing_any_file()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        string outputDirectory = Path.Combine(workspace, "storyboard");
        Directory.CreateDirectory(outputDirectory);
        string existing = Path.Combine(outputDirectory, "overwrite-frame-01-00001500ms.png");
        File.WriteAllText(existing, "existing");
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                outputDirectory,
                sampleCount: 3,
                basename: "overwrite",
                confirmOverwrite: false,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.DestructiveIntent));
            Assert.That(File.ReadAllText(existing), Is.EqualTo("existing"));
            Assert.That(File.Exists(Path.Combine(outputDirectory, "overwrite-frame-00-00000500ms.png")), Is.False);
            Assert.That(File.Exists(Path.Combine(outputDirectory, "overwrite-frame-02-00002500ms.png")), Is.False);
            Assert.That(File.Exists(Path.Combine(outputDirectory, "overwrite-contact-sheet.png")), Is.False);
        });
    }

    [Test]
    public async Task Extract_media_storyboard_returns_image_content_only_when_requested()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);

        CallToolResult withoutImage = await tools.ExtractMediaStoryboard(
            video,
            Path.Combine(workspace, "plain"),
            timeSeconds: [0.5],
            basename: "plain",
            cancellationToken: CancellationToken.None
        );
        CallToolResult withImage = await tools.ExtractMediaStoryboard(
            video,
            Path.Combine(workspace, "image"),
            timeSeconds: [0.5],
            basename: "image",
            returnImageContent: true,
            cancellationToken: CancellationToken.None
        );
        ToolResult<MediaStoryboardResponse> withImageResult = ToolResultReader.Read<MediaStoryboardResponse>(withImage);
        ImageContentBlock image = withImage.Content.OfType<ImageContentBlock>().Single();
        using SKBitmap decoded = SKBitmap.Decode(image.DecodedData.ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(withoutImage.Content.OfType<ImageContentBlock>(), Is.Empty);
            Assert.That(ToolResultReader.Read<MediaStoryboardResponse>(withoutImage).IsSuccess, Is.True);
            Assert.That(withImageResult.IsSuccess, Is.True, withImageResult.Error?.Message);
            Assert.That(withImage.Content.OfType<TextContentBlock>(), Has.Exactly(1).Items);
            Assert.That(image.MimeType, Is.EqualTo("image/png"));
            Assert.That(decoded, Is.Not.Null);
            Assert.That(
                Math.Max(decoded.Width, decoded.Height),
                Is.LessThanOrEqualTo(ImagePreviewEncoder.DefaultMaxLongEdge)
            );
        });
    }

    [Test]
    public async Task Extract_media_storyboard_uses_readable_frames_when_the_container_declares_more()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo { FrameCount = 150, ReadableFrames = 90 };
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                Path.Combine(workspace, "storyboard"),
                sampleCount: 3,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.DurationSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(result.Value.Frames.Select(frame => frame.FrameIndex), Is.EqualTo(new[] { 15L, 45L, 75L }));
        });
    }

    [Test]
    public async Task Extract_media_storyboard_rejects_more_than_48_detected_shots()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo
        {
            FrameCount = 100,
            ShotStarts = Enumerable.Range(1, 49).ToArray(),
        };
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                Path.Combine(workspace, "storyboard"),
                minIntervalSeconds: 0.001,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Hint, Does.Contain("sampleCount"));
            Assert.That(result.Error.Hint, Does.Contain("shorter window"));
        });
    }

    [Test]
    [TestCase("empty-times", "timeSeconds")]
    [TestCase("nan-time", "timeSeconds")]
    [TestCase("negative-time", "timeSeconds")]
    [TestCase("time-with-sample-count", "timeSeconds")]
    [TestCase("time-with-start", "timeSeconds")]
    [TestCase("time-with-duration", "timeSeconds")]
    [TestCase("too-many-times", "timeSeconds")]
    [TestCase("sample-count-zero", "sampleCount")]
    [TestCase("sample-count-49", "sampleCount")]
    [TestCase("threshold-low", "threshold")]
    [TestCase("min-interval-zero", "minIntervalSeconds")]
    [TestCase("start-negative", "startSeconds")]
    [TestCase("duration-zero", "durationSeconds")]
    [TestCase("max-long-edge-negative", "maxLongEdge")]
    [TestCase("start-past-end-sample", "startSeconds")]
    [TestCase("start-past-end-shots", "startSeconds")]
    [TestCase("time-at-end", "timeSeconds")]
    [TestCase("duplicate-frame", "timeSeconds")]
    [TestCase("relative-path", "path")]
    [TestCase("relative-output", "outputDirectory")]
    public async Task Extract_media_storyboard_rejects_invalid_arguments(string scenario, string expectedTarget)
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        string outputDirectory = Path.Combine(workspace, "storyboard");
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);
        double[]? timeSeconds = null;
        int? sampleCount = null;
        double? startSeconds = null;
        double? durationSeconds = null;
        double threshold = 0.3;
        double minIntervalSeconds = 0.5;
        int maxLongEdge = 1280;
        string path = video;
        switch (scenario)
        {
            case "empty-times":
                timeSeconds = [];
                break;
            case "nan-time":
                timeSeconds = [double.NaN];
                break;
            case "negative-time":
                timeSeconds = [-0.1];
                break;
            case "time-with-sample-count":
                timeSeconds = [0.5];
                sampleCount = 2;
                break;
            case "time-with-start":
                timeSeconds = [0.5];
                startSeconds = 0;
                break;
            case "time-with-duration":
                timeSeconds = [0.5];
                durationSeconds = 1;
                break;
            case "too-many-times":
                timeSeconds = Enumerable.Range(0, 49).Select(index => index * 0.05).ToArray();
                break;
            case "sample-count-zero":
                sampleCount = 0;
                break;
            case "sample-count-49":
                sampleCount = 49;
                break;
            case "threshold-low":
                threshold = 0;
                break;
            case "min-interval-zero":
                minIntervalSeconds = 0;
                break;
            case "start-negative":
                startSeconds = -1;
                break;
            case "duration-zero":
                durationSeconds = 0;
                break;
            case "max-long-edge-negative":
                maxLongEdge = -1;
                break;
            case "start-past-end-sample":
                sampleCount = 2;
                startSeconds = 3.5;
                break;
            case "start-past-end-shots":
                startSeconds = 3.5;
                break;
            case "time-at-end":
                timeSeconds = [3.0];
                break;
            case "duplicate-frame":
                timeSeconds = [1.0, 1.001];
                break;
            case "relative-path":
                path = "video.testmedia";
                break;
            case "relative-output":
                outputDirectory = "storyboard";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                path,
                outputDirectory,
                timeSeconds: timeSeconds,
                sampleCount: sampleCount,
                startSeconds: startSeconds,
                durationSeconds: durationSeconds,
                threshold: threshold,
                minIntervalSeconds: minIntervalSeconds,
                basename: "reject",
                maxLongEdge: maxLongEdge,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected), scenario);
            Assert.That(result.Error.Target, Is.EqualTo(expectedTarget), scenario);
            if (scenario == "too-many-times")
            {
                Assert.That(result.Error.Hint, Does.Contain("sampleCount"));
                Assert.That(result.Error.Hint, Does.Contain("shorter window"));
            }
        });
        if (!scenario.StartsWith("relative", StringComparison.Ordinal))
        {
            Assert.That(Directory.Exists(outputDirectory), Is.False, scenario);
        }
    }

    [Test]
    public async Task Extract_media_storyboard_maps_an_unreadable_video_to_media_unsupported()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo { FailAtFrame = 0 };
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                Path.Combine(workspace, "storyboard"),
                sampleCount: 2,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
            Assert.That(result.Error.Target, Is.EqualTo(video));
        });
    }

    [Test]
    public async Task Extract_media_storyboard_reports_media_not_found_for_a_missing_file()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = Path.Combine(workspace, "missing.testmedia");
        var decoder = new ReferenceMediaDecoderInfo();
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                video,
                Path.Combine(workspace, "storyboard"),
                sampleCount: 2,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.MediaNotFound));
            Assert.That(result.Error.Target, Is.EqualTo(video));
        });
    }

    private static RenderTools CreateTools(ReferenceMediaDecoderInfo decoder)
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        return TestRenderTools.Create(new AgentSessionManager(), decoders: decoders);
    }

    private static string WriteVideo(string workspace)
    {
        string path = Path.Combine(workspace, "reference.testmedia");
        File.WriteAllBytes(path, []);
        return path;
    }
}
