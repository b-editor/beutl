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
    [TestCase("""{"FrameSize":"1280, 720","Width":1920}""")]
    [TestCase("""{"FrameSize":"1920, 1080","Height":720}""")]
    [TestCase("""{"Width":"wide"}""")]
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
    public void A_full_document_may_change_each_side_in_another_member()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = session.Documents.Read(scene);
        desired["FrameSize"] = "1280, 1080";
        desired["Height"] = 720;

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(desired: desired);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(scene.FrameSize.Value, Is.EqualTo(new PixelSize(1280, 720)));
    }

    [Test]
    public async Task An_Id_outside_every_element_is_explained_only_when_the_scene_has_it()
    {
        Scene scene = TestWorkspace.CreateScene();
        var layer = new TimelineLayer();
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        var configuration = new GlobalConfiguration();
        var timeline = new TimelineEditTools(session.CreateManager(), configuration, new DecoderRegistry(configuration.ExtensionConfig));

        ToolResult<TimelineEditResponse> known = await timeline.RippleDelete([layer.Id.Value.ToString()]);
        ToolResult<TimelineEditResponse> unknown = await timeline.RippleDelete([Guid.NewGuid().ToString()]);
        ToolResult<ApplyEditResponse> edit = session.CreateEditTools().ApplyEdit(
            patch: new JsonObject { ["Elements"] = new JsonArray(new JsonObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = "x" }) },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(known.Error?.Hint, Does.Contain(nameof(TimelineLayer)));
            Assert.That(unknown.Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(unknown.Error?.Hint, Is.Null);
            Assert.That(edit.Error?.Hint, Does.StartWith("Omit Id"));
        });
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
