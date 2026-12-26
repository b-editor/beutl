using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class CompareSceneWithMediaToolTests
{
    [Test]
    public async Task Compare_scene_with_media_matches_the_reference_video()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateVideoScene(workspace, video, sceneStartSeconds: 0);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);
        double[] times = [0.1, 0.5, 1.5, 2.5];

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(video, timeSeconds: times, cancellationToken: CancellationToken.None)
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        CompareSceneWithMediaResponse response = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(response.SceneDurationSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.ReferenceDurationSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.SceneWidth, Is.EqualTo(160));
            Assert.That(response.SceneHeight, Is.EqualTo(90));
            Assert.That(response.ReferenceWidth, Is.EqualTo(160));
            Assert.That(response.ReferenceHeight, Is.EqualTo(90));
            Assert.That(response.ReferenceFrameRate, Is.EqualTo(30).Within(1e-6));
            Assert.That(response.ComparedRegion, Is.EqualTo(new ComparedRegion(0, 0, 160, 90)));
            Assert.That(response.PixelDeltaThreshold, Is.EqualTo(48));
            Assert.That(response.Frames, Has.Count.EqualTo(4));
            Assert.That(
                response.Frames.Select(frame => frame.ReferenceFrameIndex),
                Is.EqualTo(new[] { 3L, 15L, 45L, 75L })
            );
        });
        for (int i = 0; i < times.Length; i++)
        {
            ComparedFrame frame = response.Frames[i];
            Assert.Multiple(() =>
            {
                Assert.That(frame.SceneTimeSeconds, Is.EqualTo(times[i]).Within(1e-6));
                Assert.That(frame.ReferenceTimeSeconds, Is.EqualTo(times[i]).Within(1e-6));
                Assert.That(frame.StructuralSimilarity, Is.GreaterThanOrEqualTo(0.999));
                Assert.That(frame.ChangedPixelRatio, Is.EqualTo(0));
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(session.History.UndoCount, Is.Zero);
            Assert.That(session.History.HasPendingOperations, Is.False);
        });
    }

    [Test]
    public async Task Compare_scene_with_media_matches_the_reference_video_when_scene_start_is_not_zero()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateVideoScene(workspace, video, sceneStartSeconds: 2);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);
        double[] times = [0.1, 1.0, 2.5];

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(video, timeSeconds: times, cancellationToken: CancellationToken.None)
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        CompareSceneWithMediaResponse response = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(response.Frames, Has.Count.EqualTo(3));
            Assert.That(response.Frames.Select(frame => frame.ReferenceFrameIndex), Is.EqualTo(new[] { 3L, 30L, 75L }));
            Assert.That(
                response.Frames.Select(frame => frame.StructuralSimilarity),
                Is.All.GreaterThanOrEqualTo(0.999)
            );
            Assert.That(response.Frames.Select(frame => frame.ChangedPixelRatio), Is.All.EqualTo(0));
        });
    }

    [Test]
    public async Task Compare_scene_with_media_lowers_similarity_with_a_one_frame_reference_offset()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateVideoScene(workspace, video, sceneStartSeconds: 0);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> aligned = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(video, timeSeconds: [0.5], cancellationToken: CancellationToken.None)
        );
        ToolResult<CompareSceneWithMediaResponse> shifted = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: [0.5],
                referenceOffsetSeconds: 1.0 / 30,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(aligned.IsSuccess, Is.True, aligned.Error?.Message);
            Assert.That(shifted.IsSuccess, Is.True, shifted.Error?.Message);
            Assert.That(aligned.Value!.Frames.Single().ReferenceFrameIndex, Is.EqualTo(15));
            Assert.That(shifted.Value!.Frames.Single().ReferenceFrameIndex, Is.EqualTo(16));
            Assert.That(aligned.Value.Frames.Single().StructuralSimilarity, Is.GreaterThanOrEqualTo(0.999));
            Assert.That(
                shifted.Value.Frames.Single().StructuralSimilarity,
                Is.LessThan(aligned.Value.Frames.Single().StructuralSimilarity)
            );
            Assert.That(shifted.Value.Frames.Single().StructuralSimilarity, Is.LessThan(0.999));
            Assert.That(shifted.Value.Frames.Single().ChangedPixelRatio, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task Compare_scene_with_media_keeps_explicit_pair_order()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: [1.5, 0.5, 0.1],
                referenceTimeSeconds: [0.2, 1.8, 0.4],
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(
                result.Value!.Frames.Select(frame => frame.SceneTimeSeconds),
                Is.EqualTo(new[] { 1.5, 0.5, 0.1 }).Within(1e-6)
            );
            Assert.That(
                result.Value.Frames.Select(frame => frame.ReferenceTimeSeconds),
                Is.EqualTo(new[] { 0.2, 1.8, 0.4 }).Within(1e-6)
            );
            Assert.That(
                result.Value.Frames.Select(frame => frame.ReferenceFrameIndex),
                Is.EqualTo(new[] { 6L, 54L, 12L })
            );
        });
    }

    [Test]
    public async Task Compare_scene_with_media_fits_another_aspect_ratio_and_ignores_the_bars()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo { FrameSize = new PixelSize(160, 120), SolidColor = (255, 0, 0) };
        Scene scene = CreateColorScene(workspace, sideBars: true);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(video, timeSeconds: [0.5], cancellationToken: CancellationToken.None)
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        CompareSceneWithMediaResponse response = result.Value!;
        ComparedFrame frame = response.Frames.Single();
        Assert.Multiple(() =>
        {
            Assert.That(response.SceneWidth, Is.EqualTo(160));
            Assert.That(response.SceneHeight, Is.EqualTo(90));
            Assert.That(response.ReferenceWidth, Is.EqualTo(160));
            Assert.That(response.ReferenceHeight, Is.EqualTo(120));
            Assert.That(response.ComparedRegion, Is.EqualTo(new ComparedRegion(20, 0, 120, 90)));
            Assert.That(frame.StructuralSimilarity, Is.GreaterThanOrEqualTo(0.999));
            Assert.That(frame.ChangedPixelRatio, Is.EqualTo(0));
            Assert.That(frame.MeanAbsoluteDelta, Is.LessThan(1 / 255d));
        });
    }

    [Test]
    [TestCase(0.5)]
    [TestCase(-0.5)]
    public async Task Compare_scene_with_media_automatic_samples_follow_the_common_stretch_and_offset(double offset)
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);
        const int sampleCount = 5;

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                referenceOffsetSeconds: offset,
                sampleCount: sampleCount,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        double lower = Math.Max(0, -offset);
        double upper = Math.Min(3.0, 3.0 - offset);
        Assert.That(result.Value!.Frames, Has.Count.EqualTo(sampleCount));
        for (int i = 0; i < sampleCount; i++)
        {
            double sceneSeconds = lower + ((upper - lower) * ((i + 0.5) / sampleCount));
            double referenceSeconds = sceneSeconds + offset;
            long expectedFrame = (long)Math.Round(referenceSeconds * 30, MidpointRounding.AwayFromZero);
            ComparedFrame frame = result.Value.Frames[i];
            Assert.Multiple(() =>
            {
                Assert.That(frame.SceneTimeSeconds, Is.EqualTo(sceneSeconds).Within(1e-6));
                Assert.That(frame.ReferenceTimeSeconds, Is.EqualTo(referenceSeconds).Within(1e-6));
                Assert.That(frame.ReferenceFrameIndex, Is.EqualTo(expectedFrame));
            });
        }
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Compare_scene_with_media_writes_the_sheet_and_returns_image_only_when_requested(
        bool returnImageContent
    )
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        string outputPath = Path.Combine(workspace, "comparison.png");
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        CallToolResult call = await tools.CompareSceneWithMedia(
            video,
            timeSeconds: [0.5, 1.5],
            outputPath: outputPath,
            returnImageContent: returnImageContent,
            cancellationToken: CancellationToken.None
        );
        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(call);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.ComparisonSheetPath, Is.Not.Null);
        Assert.That(File.Exists(outputPath), Is.True);
        using SKBitmap sheet = SKBitmap.Decode(outputPath);
        StoryboardContactSheetLayout layout = StoryboardRenderer.CalculateLayout(
            frameCount: 4,
            sourceWidth: 160,
            sourceHeight: 90,
            maxColumns: 2
        );
        Assert.Multiple(() =>
        {
            Assert.That(sheet, Is.Not.Null);
            Assert.That(sheet.Width, Is.EqualTo(layout.Width));
            Assert.That(sheet.Height, Is.EqualTo(layout.Height));
        });
        ImageContentBlock[] images = call.Content.OfType<ImageContentBlock>().ToArray();
        if (returnImageContent)
        {
            Assert.That(images, Has.Length.EqualTo(1));
            Assert.That(images[0].MimeType, Is.EqualTo("image/png"));
            using SKBitmap preview = SKBitmap.Decode(images[0].DecodedData.ToArray());
            Assert.That(
                Math.Max(preview.Width, preview.Height),
                Is.LessThanOrEqualTo(ImagePreviewEncoder.DefaultMaxLongEdge)
            );
        }
        else
        {
            Assert.That(images, Is.Empty);
        }
    }

    [Test]
    public async Task Compare_scene_with_media_returns_image_content_without_output_path()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        CallToolResult call = await tools.CompareSceneWithMedia(
            video,
            timeSeconds: [0.5],
            returnImageContent: true,
            cancellationToken: CancellationToken.None
        );
        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(call);
        ImageContentBlock image = call.Content.OfType<ImageContentBlock>().Single();
        JsonObject json = JsonNode.Parse(call.Content.OfType<TextContentBlock>().Single().Text)!["value"]!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value!.ComparisonSheetPath, Is.Null);
            Assert.That(image.MimeType, Is.EqualTo("image/png"));
            Assert.That(json.ContainsKey("comparisonSheetPath"), Is.False);
            Assert.That(Directory.GetFiles(workspace, "*.png"), Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Compare_scene_with_media_keeps_the_largest_pair_count_visible_in_the_image(bool writeSheet)
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, new ReferenceMediaDecoderInfo());

        CallToolResult call = await tools.CompareSceneWithMedia(
            video,
            sampleCount: 24,
            outputPath: writeSheet ? Path.Combine(workspace, "sheet.png") : null,
            returnImageContent: true,
            cancellationToken: CancellationToken.None
        );
        using SKBitmap image = SKBitmap.Decode(call.Content.OfType<ImageContentBlock>().Single().DecodedData.ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(
                Math.Max(image.Width, image.Height),
                Is.LessThanOrEqualTo(ImagePreviewEncoder.DefaultMaxLongEdge)
            );
            Assert.That(Math.Min(image.Width, image.Height), Is.GreaterThan(400));
        });
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Compare_scene_with_media_rejects_output_path_equal_to_the_reference(bool confirmOverwrite)
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: [0.5],
                outputPath: video,
                confirmOverwrite: confirmOverwrite,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Target, Is.EqualTo("outputPath"));
            Assert.That(new FileInfo(video).Length, Is.Zero);
        });
    }

    [Test]
    [TestCase("empty-times", "timeSeconds")]
    [TestCase("too-many-times", "timeSeconds")]
    [TestCase("nan-time", "timeSeconds")]
    [TestCase("negative-time", "timeSeconds")]
    [TestCase("outside-scene", "timeSeconds")]
    [TestCase("reference-without-times", "referenceTimeSeconds")]
    [TestCase("reference-length-mismatch", "referenceTimeSeconds")]
    [TestCase("reference-with-offset", "referenceOffsetSeconds")]
    [TestCase("reference-negative", "referenceTimeSeconds")]
    [TestCase("reference-nan", "referenceTimeSeconds")]
    [TestCase("reference-past-end", "referenceTimeSeconds")]
    [TestCase("offset-nan", "referenceOffsetSeconds")]
    [TestCase("empty-overlap", "referenceOffsetSeconds")]
    [TestCase("derived-reference-negative", "referenceOffsetSeconds")]
    [TestCase("derived-reference-past-end", "referenceOffsetSeconds")]
    [TestCase("sample-count-zero", "sampleCount")]
    [TestCase("sample-count-25", "sampleCount")]
    [TestCase("relative-reference", "referencePath")]
    [TestCase("relative-output", "outputPath")]
    public async Task Compare_scene_with_media_rejects_invalid_arguments(string scenario, string expectedTarget)
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);
        string referencePath = video;
        double[]? timeSeconds = null;
        double[]? referenceTimeSeconds = null;
        double referenceOffsetSeconds = 0;
        int sampleCount = 5;
        string? outputPath = null;
        switch (scenario)
        {
            case "empty-times":
                timeSeconds = [];
                break;
            case "too-many-times":
                timeSeconds = Enumerable.Range(0, 25).Select(index => index * 0.1).ToArray();
                break;
            case "nan-time":
                timeSeconds = [double.NaN];
                break;
            case "negative-time":
                timeSeconds = [-0.1];
                break;
            case "outside-scene":
                timeSeconds = [3.5];
                break;
            case "reference-without-times":
                referenceTimeSeconds = [0.5];
                break;
            case "reference-length-mismatch":
                timeSeconds = [0.5];
                referenceTimeSeconds = [0.5, 1.0];
                break;
            case "reference-with-offset":
                timeSeconds = [0.5];
                referenceTimeSeconds = [0.5];
                referenceOffsetSeconds = 0.1;
                break;
            case "reference-negative":
                timeSeconds = [0.5];
                referenceTimeSeconds = [-0.1];
                break;
            case "reference-nan":
                timeSeconds = [0.5];
                referenceTimeSeconds = [double.NaN];
                break;
            case "reference-past-end":
                timeSeconds = [0.5, 1.0];
                referenceTimeSeconds = [0.5, 3.0];
                break;
            case "offset-nan":
                referenceOffsetSeconds = double.NaN;
                break;
            case "empty-overlap":
                referenceOffsetSeconds = 5;
                break;
            case "derived-reference-negative":
                timeSeconds = [0.1];
                referenceOffsetSeconds = -0.5;
                break;
            case "derived-reference-past-end":
                timeSeconds = [2.9];
                referenceOffsetSeconds = 0.5;
                break;
            case "sample-count-zero":
                sampleCount = 0;
                break;
            case "sample-count-25":
                sampleCount = 25;
                break;
            case "relative-reference":
                referencePath = "reference.testmedia";
                break;
            case "relative-output":
                outputPath = "comparison.png";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                referencePath,
                timeSeconds: timeSeconds,
                referenceTimeSeconds: referenceTimeSeconds,
                referenceOffsetSeconds: referenceOffsetSeconds,
                sampleCount: sampleCount,
                outputPath: outputPath,
                cancellationToken: CancellationToken.None
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected), scenario);
            Assert.That(result.Error.Target, Is.EqualTo(expectedTarget), scenario);
            if (scenario == "reference-past-end")
            {
                Assert.That(result.Error.Message, Does.Contain("referenceTimeSeconds[1]"));
            }
        });
    }

    [Test]
    public async Task Compare_scene_with_media_maps_an_unreadable_reference_to_media_unsupported()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo { FailAtFrame = 0 };
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(video, timeSeconds: [0.5], cancellationToken: CancellationToken.None)
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
            Assert.That(result.Error.Target, Is.EqualTo(video));
        });
    }

    [Test]
    public async Task Compare_scene_with_media_reports_media_not_found_for_a_missing_reference()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = Path.Combine(workspace, "missing.testmedia");
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(video, timeSeconds: [0.5], cancellationToken: CancellationToken.None)
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.MediaNotFound));
            Assert.That(result.Error.Target, Is.EqualTo(video));
        });
    }

    private static RenderTools CreateTools(AgentToolkitTestSession session, ReferenceMediaDecoderInfo decoder)
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(decoder);
        return TestRenderTools.Create(session.CreateManager(), decoders: decoders);
    }

    private static Scene CreateVideoScene(string workspace, string videoPath, double sceneStartSeconds)
    {
        var scene = new Scene(160, 90, "video-scene")
        {
            Duration = { Value = MediaTime.FromSeconds(3) },
            Uri = new Uri(Path.Combine(workspace, "Scene.scene")),
        };
        if (sceneStartSeconds != 0)
        {
            scene.Start.Value = MediaTime.FromSeconds(sceneStartSeconds);
        }

        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(sceneStartSeconds) },
            Length = { Value = MediaTime.FromSeconds(3) },
            Uri = new Uri(Path.Combine(workspace, "video.belm")),
        };
        var source = new VideoSource();
        source.ReadFrom(new Uri(videoPath));
        element.Objects.Add(
            new SourceVideo
            {
                Source = { Value = source },
                OffsetPosition = { Value = MediaTime.Zero },
                Speed = { Value = 100 },
            }
        );
        scene.Children.Add(element);
        return scene;
    }

    private static Scene CreateColorScene(string workspace, bool sideBars = false)
    {
        var scene = new Scene(160, 90, "color-scene")
        {
            Duration = { Value = MediaTime.FromSeconds(3) },
            Uri = new Uri(Path.Combine(workspace, "Scene.scene")),
        };
        if (sideBars)
        {
            AddRectElement(scene, workspace, "bars.belm", 160, 90, Colors.Black, zIndex: 0);
            AddRectElement(scene, workspace, "center.belm", 120, 90, Colors.Red, zIndex: 1);
        }
        else
        {
            AddRectElement(scene, workspace, "full.belm", 160, 90, Colors.Red, zIndex: 0);
        }

        return scene;
    }

    private static void AddRectElement(
        Scene scene,
        string workspace,
        string fileName,
        float width,
        float height,
        Color color,
        int zIndex
    )
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(3) },
            ZIndex = { Value = zIndex },
            Uri = new Uri(Path.Combine(workspace, fileName)),
        };
        element.Objects.Add(
            new RectShape
            {
                Width = { Value = width },
                Height = { Value = height },
                Fill = { Value = new SolidColorBrush(color) },
            }
        );
        scene.Children.Add(element);
    }

    private static string WriteVideo(string workspace)
    {
        string path = Path.Combine(workspace, "reference.testmedia");
        File.WriteAllBytes(path, []);
        return path;
    }
}
