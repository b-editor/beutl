using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

public sealed class SceneFrameSizeAndMisplacedIdTests
{
    [TestCase("""{"FrameSize":"1080, 1920","Duration":10}""", 1080, 1920)]
    [TestCase("""{"FrameSize":{"Width":1280,"Height":720}}""", 1280, 720)]
    [TestCase("""{"Width":1280,"Height":720}""", 1280, 720)]
    [TestCase("""{"FrameSize":"1280, 720","Width":1280,"Height":720}""", 1280, 720)]
    [TestCase("""{"FrameSize":"1280, 1080","Height":720}""", 1280, 720)]
    public void A_patch_resizes_the_scene_by_either_member(string patch, int width, int height)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(
            patch: JsonNode.Parse(patch)!.AsObject(), schemaVersion: SchemaVersion.Current, includeDocument: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(scene.FrameSize.Value, Is.EqualTo(new PixelSize(width, height)));
            Assert.That(result.Value!.Document!["Width"]!.GetValue<int>(), Is.EqualTo(width));
            Assert.That(result.Value.Document["FrameSize"]!.GetValue<string>(), Is.EqualTo($"{width}, {height}"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_full_document_resizes_the_scene_by_FrameSize(bool omitSides)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = session.Documents.Read(scene);
        desired["FrameSize"] = "640, 360";
        if (omitSides)
        {
            desired.Remove("Width");
            desired.Remove("Height");
        }

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(desired: desired);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(scene.FrameSize.Value, Is.EqualTo(new PixelSize(640, 360)));
    }

    [TestCase("""{"FrameSize":"1280, 720","Width":640}""")]
    [TestCase("""{"FrameSize":"large"}""")]
    [TestCase("""{"FrameSize":"0, 720"}""")]
    public void A_FrameSize_that_cannot_apply_is_refused(string patch)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(
            patch: JsonNode.Parse(patch)!.AsObject(), schemaVersion: SchemaVersion.Current);

        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That(scene.FrameSize.Value, Is.EqualTo(new PixelSize(1920, 1080)));
    }

    [Test]
    public async Task The_Id_of_an_object_given_for_an_element_is_explained()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(1));
        var shape = new RectShape();
        element.AddObject(shape);
        using var session = new AgentToolkitTestSession(scene);
        string id = shape.Id.Value.ToString();
        var configuration = new GlobalConfiguration();
        var timeline = new TimelineEditTools(session.CreateManager(), configuration, new DecoderRegistry(configuration.ExtensionConfig));

        ToolResult<ApplyEditResponse> edit = session.CreateEditTools().ApplyEdit(
            patch: new JsonObject { ["Elements"] = new JsonArray(new JsonObject { ["Id"] = id, ["Name"] = "x" }) },
            schemaVersion: SchemaVersion.Current);
        ToolResult<TimelineEditResponse> delete = await timeline.RippleDelete([id]);

        Assert.Multiple(() =>
        {
            Assert.That(edit.Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(edit.Error?.Hint, Does.Contain($"$/Elements[Id={element.Id.Value}]/Objects[Id={id}]"));
            Assert.That(delete.Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(delete.Error?.Hint, Does.Contain(element.Id.Value.ToString()));
        });
    }
}
