using System.Buffers.Binary;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegIpc;
using Beutl.Media;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class ExportVideoEncoderSettingsTests
{
    [Test]
    public async Task Export_reports_the_encoder_settings_and_writes_a_faststart_mp4()
    {
        await RequireFFmpegWorkerAsync();
        string directory = TestWorkspace.CreateDirectory();
        string outputPath = Path.Combine(directory, "settings.mp4");
        using var session = new AgentToolkitTestSession(CreateScene(directory));
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), renderJobs: jobs);

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(
            outputPath,
            videoCodec: "libx264",
            encoderOptions: new Dictionary<string, string> { ["g"] = "30", ["preset"] = "veryfast" },
            audioBitrate: 192000,
            containerOptions: new Dictionary<string, string> { ["movflags"] = "+faststart" });

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ExportedEncoderSettings? settings = result.Value!.Result!.EncoderSettings;
        Assert.That(settings, Is.Not.Null);
        string[] boxes = ReadTopLevelBoxTypes(outputPath);
        Assert.Multiple(() =>
        {
            Assert.That(settings!.VideoCodec, Is.EqualTo("libx264"));
            Assert.That(settings.PixelFormat, Is.EqualTo("yuv420p"));
            Assert.That(settings.EncoderOptions["g"], Is.EqualTo("30"));
            Assert.That(settings.EncoderOptions["preset"], Is.EqualTo("veryfast"));
            Assert.That(settings.AudioBitrate, Is.EqualTo(192000));
            Assert.That(settings.ContainerOptions["movflags"], Is.EqualTo("+faststart"));
            Assert.That(boxes, Does.Contain("moov").And.Contain("mdat"));
            Assert.That(Array.IndexOf(boxes, "moov"), Is.LessThan(Array.IndexOf(boxes, "mdat")));
        });
    }

    [Test]
    public async Task Unknown_encoder_option_returns_an_error_and_writes_no_file()
    {
        await RequireFFmpegWorkerAsync();
        string directory = TestWorkspace.CreateDirectory();
        string outputPath = Path.Combine(directory, "unknown-option.mp4");
        using var session = new AgentToolkitTestSession(CreateScene(directory));
        using var jobs = new RenderJobManager();
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), renderJobs: jobs);

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(
            outputPath,
            videoCodec: "libx264",
            encoderOptions: new Dictionary<string, string> { ["no_such_option"] = "1" });

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain("no_such_option"));
            Assert.That(File.Exists(outputPath), Is.False);
        });
    }


    [Test]
    public async Task Mcp_binding_accepts_encoder_option_and_container_option_objects()
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server =
            await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        CallToolResult create = await server.Client.CallToolAsync("create_project", new Dictionary<string, object?>
        {
            ["path"] = Path.Combine(workspace, "bound.bep"),
            ["width"] = 320,
            ["height"] = 180,
            ["frameRate"] = 30,
            ["duration"] = "00:00:01",
        });
        Assert.That(string.Join("\n", create.Content.OfType<TextContentBlock>().Select(block => block.Text)),
            Does.Contain("\"isSuccess\":true"));

        CallToolResult result = await server.Client.CallToolAsync("export_video", new Dictionary<string, object?>
        {
            ["outputPath"] = Path.Combine(workspace, "bound.mp4"),
            ["crf"] = 23,
            ["encoderOptions"] = new Dictionary<string, string> { ["crf"] = "20" },
            ["containerOptions"] = new Dictionary<string, string> { ["movflags"] = "+faststart" },
        });
        string text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Not.Contain("An error occurred invoking 'export_video'"));
            Assert.That(text, Does.Contain("validation_rejected"));
            Assert.That(text, Does.Contain("crf"));
        });
    }

    [Test]
    public async Task Unknown_color_transfer_is_rejected_before_rendering()
    {
        string directory = TestWorkspace.CreateDirectory();
        string outputPath = Path.Combine(directory, "unknown-color.mp4");
        using var session = new AgentToolkitTestSession(CreateScene(directory));
        RenderTools tools = TestRenderTools.Create(session.CreateManager());

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(outputPath, colorTransfer: "no_such_transfer");

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain("colorTransfer"));
            Assert.That(result.Error.Message, Does.Contain("bt709"));
            Assert.That(File.Exists(outputPath), Is.False);
        });
    }

    private static async Task RequireFFmpegWorkerAsync()
    {
        if (!FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
        {
            Assert.Ignore("An FFmpeg worker is not available next to the test host.");
        }

        try
        {
            await Task.Run(() => FFmpegWorkerProcess.DecodingInstance.EnsureStarted());
        }
        catch (FFmpegLibrariesNotFoundException ex)
        {
            Assert.Ignore($"FFmpeg native libraries are not available: {ex.Message}");
        }
        catch (Exception ex)
        {
            Assert.Ignore($"The FFmpeg worker could not start: {ex.Message}");
        }
    }

    private static Scene CreateScene(string directory) => new(320, 180, "encoder-settings")
    {
        Uri = new Uri(Path.Combine(directory, "encoder-settings.scene")),
        Duration = { Value = MediaTime.FromSeconds(1) },
    };

    private static string[] ReadTopLevelBoxTypes(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        var types = new List<string>();
        int offset = 0;
        while (offset + 8 <= bytes.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            string type = System.Text.Encoding.ASCII.GetString(bytes, offset + 4, 4);
            types.Add(type);
            long boxSize;
            if (size == 1)
            {
                if (offset + 16 > bytes.Length) break;
                boxSize = (long)Math.Min(
                    BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(offset + 8, 8)),
                    (ulong)(bytes.Length - offset));
            }
            else if (size == 0)
            {
                break;
            }
            else
            {
                boxSize = size;
            }

            if (boxSize < 8) break;
            offset += (int)boxSize;
        }

        return [.. types];
    }
}
