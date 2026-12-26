using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class ExportVideoEncoderSettingsTests
{
    [Test]
    public async Task Mcp_binding_accepts_encoder_option_and_container_option_objects()
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        CallToolResult create = await server.Client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(workspace, "bound.bep"),
                ["width"] = 320,
                ["height"] = 180,
                ["frameRate"] = 30,
                ["duration"] = "00:00:01",
            }
        );
        Assert.That(
            string.Join("\n", create.Content.OfType<TextContentBlock>().Select(block => block.Text)),
            Does.Contain("\"isSuccess\":true")
        );

        CallToolResult result = await server.Client.CallToolAsync(
            "export_video",
            new Dictionary<string, object?>
            {
                ["outputPath"] = Path.Combine(workspace, "bound.mp4"),
                ["crf"] = 23,
                ["encoderOptions"] = new Dictionary<string, string> { ["crf"] = "20" },
                ["containerOptions"] = new Dictionary<string, string> { ["movflags"] = "+faststart" },
            }
        );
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

    private static Scene CreateScene(string directory) =>
        new(320, 180, "encoder-settings")
        {
            Uri = new Uri(Path.Combine(directory, "encoder-settings.scene")),
            Duration = { Value = MediaTime.FromSeconds(1) },
        };
}
