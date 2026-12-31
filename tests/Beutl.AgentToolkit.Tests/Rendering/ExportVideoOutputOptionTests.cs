using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class ExportVideoOutputOptionTests
{
    private static readonly Rational s_rate = new(30);

    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = TestWorkspace.CreateDirectory();

    [TestCase(null, null, 0, 60)]
    [TestCase(0.5, 1.0, 15, 30)]
    [TestCase(null, 0.5, 0, 15)]
    [TestCase(1.5, 60.0, 45, 15)]
    [TestCase(1.99, 0.001, 59, 1)]
    public async Task Part_counts_from_the_start_of_the_scene(double? start, double? duration, int firstFrame, int frameCount)
    {
        Scene scene = CreateScene(new PixelSize(16, 16));
        var white = new List<int>();
        var encoder = new DelegateEncoder(".option-test", async (controller, frames, _, token) =>
        {
            for (int i = 0; i < frames.FrameCount; i++)
            {
                using Bitmap? frame = await frames.ReadNextFrame();
                if (frame!.SKBitmap.GetPixel(8, 8).Red > 128) white.Add(i);
            }

            await File.WriteAllTextAsync(controller.OutputFile, "encoded", token);
        }, audioEnabled: false);

        ExportVideoResponse exported = await ExportAsync(
            scene, encoder, (tools, path) => tools.ExportVideo(path, startSeconds: start, durationSeconds: duration));

        int expected = 45 - firstFrame;
        Assert.Multiple(() =>
        {
            Assert.That(exported.Frames, Is.EqualTo(frameCount));
            Assert.That(white, Is.EqualTo(expected >= 0 && expected < frameCount ? new[] { expected } : []));
            Assert.That(scene.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "the scene keeps its own range");
            Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [TestCase(null, 64, 36)]
    [TestCase("letterbox", 64, 36)]
    [TestCase("crop", 20, 36)]
    [TestCase("blurred_background", 90, 160)]
    public async Task Another_shape_is_written_at_the_size_that_was_asked_for(string? fit, int width, int height)
    {
        Scene scene = CreateScene(new PixelSize(64, 36));
        PixelSize provided = default;
        PixelSize told = default;
        var encoder = new DelegateEncoder(".option-test", async (controller, frames, _, token) =>
        {
            using Bitmap? frame = await frames.ReadNextFrame();
            provided = new PixelSize(frame!.Width, frame.Height);
            told = controller.VideoSettings.SourceSize.Value;
            await File.WriteAllTextAsync(controller.OutputFile, "encoded", token);
        }, audioEnabled: false);

        ExportVideoResponse exported = await ExportAsync(
            scene, encoder, (tools, path) => tools.ExportVideo(path, width: 90, height: 160, frameFit: fit, durationSeconds: 0.1));

        Assert.Multiple(() =>
        {
            Assert.That(provided, Is.EqualTo(new PixelSize(width, height)));
            Assert.That(told, Is.EqualTo(provided), "the encoder knows the size of the frames that it gets");
            Assert.That(encoder.Controller!.VideoSettings.DestinationSize.Value, Is.EqualTo(new PixelSize(90, 160)));
            Assert.That((exported.Width, exported.Height), Is.EqualTo(((int?)90, (int?)160)));
            Assert.That(scene.FrameSize.Value, Is.EqualTo(new PixelSize(64, 36)));
        });
    }

    [Test]
    public async Task What_the_file_cannot_hold_is_reported()
    {
        Scene scene = CreateScene(new PixelSize(16, 16));
        ExportVideoResponse sound = await ExportAsync(
            scene, CreateIdleEncoder(videoEnabled: false), (tools, path) => tools.ExportVideo(path, width: 32, height: 32));
        ExportVideoResponse picture = await ExportAsync(
            scene, CreateIdleEncoder(audioEnabled: false), (tools, path) => tools.ExportVideo(path, loudnessLufs: -14));
        ExportVideoResponse silence = await ExportAsync(
            scene, CreateIdleEncoder(videoEnabled: false), (tools, path) => tools.ExportVideo(path, loudnessLufs: -14));

        Assert.Multiple(() =>
        {
            Assert.That(sound.Warnings, Has.One.Contains("width, height and frameFit were ignored"));
            Assert.That((sound.Width, sound.Height), Is.EqualTo(((int?)null, (int?)null)));
            Assert.That(picture.Warnings, Has.One.Contains("loudnessLufs was ignored: this format holds no audio"));
            Assert.That(silence.Warnings, Has.One.Contains("loudnessLufs was ignored: the mix is silent"));
        });
    }

    [TestCase(1920, null, null, null, null, null, null, "height")]
    [TestCase(null, 1920, null, null, null, null, null, "width")]
    [TestCase(1081, 1920, null, null, null, null, null, "width")]
    [TestCase(8, 1920, null, null, null, null, null, "width")]
    [TestCase(null, null, "crop", null, null, null, null, "frameFit")]
    [TestCase(1080, 1920, "stretch", null, null, null, null, "frameFit")]
    [TestCase(null, null, null, -1.0, null, null, null, "startSeconds")]
    [TestCase(null, null, null, 2.0, null, null, null, "startSeconds")]
    [TestCase(null, null, null, null, 0.0, null, null, "durationSeconds")]
    [TestCase(null, null, null, null, null, 14.0, null, "loudnessLufs")]
    [TestCase(null, null, null, null, null, null, -1.0, "peakLimitDbtp")]
    [TestCase(null, null, null, null, null, -14.0, 3.0, "peakLimitDbtp")]
    public async Task Values_that_cannot_be_used_are_rejected_by_name(
        int? width, int? height, string? frameFit, double? start, double? duration, double? loudness, double? peak, string target)
    {
        using var session = new AgentToolkitTestSession(CreateScene(new PixelSize(16, 16)));
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), new EncoderRegistration(CreateIdleEncoder()), jobs);
        string output = Path.Combine(_directory, "rejected.option-test");

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(
            output, width: width, height: height, frameFit: frameFit, startSeconds: start, durationSeconds: duration,
            loudnessLufs: loudness, peakLimitDbtp: peak);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error?.Target, Is.EqualTo(target));
            Assert.That(File.Exists(output), Is.False);
        });
    }

    private async Task<ExportVideoResponse> ExportAsync(
        Scene scene, DelegateEncoder encoder, Func<RenderTools, string, ValueTask<ToolResult<ExportVideoResult>>> export)
    {
        using var session = new AgentToolkitTestSession(scene);
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), new EncoderRegistration(encoder), jobs);

        ToolResult<ExportVideoResult> result = await export(tools, Path.Combine(_directory, $"{Guid.NewGuid()}.option-test"));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!.Result!;
    }

    private static DelegateEncoder CreateIdleEncoder(bool videoEnabled = true, bool audioEnabled = true)
        => new(".option-test", static (controller, _, _, token) => File.WriteAllTextAsync(controller.OutputFile, "encoded", token),
            videoEnabled, audioEnabled);

    // Starts at one second and lasts two. Its frame 45 is white, and the others are empty.
    private Scene CreateScene(PixelSize size)
    {
        var scene = new Scene(size.Width, size.Height, "options")
        {
            Uri = new Uri(Path.Combine(_directory, "options.scene")),
            Start = { Value = MediaTime.FromSeconds(1) },
            Duration = { Value = MediaTime.FromSeconds(2) },
        };
        scene.FrameRate.Value = s_rate;
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(2.5) },
            Length = { Value = MediaTime.FromFrames(1, s_rate) },
            Uri = new Uri(Path.Combine(_directory, "flash.belm")),
        };
        element.AddObject(new RectShape
        {
            Width = { Value = size.Width },
            Height = { Value = size.Height },
            Fill = { Value = Brushes.White },
        });
        scene.Children.Add(element);
        return scene;
    }
}
