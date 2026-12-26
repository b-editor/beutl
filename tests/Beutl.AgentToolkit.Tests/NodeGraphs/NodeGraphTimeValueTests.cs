using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.AgentToolkit.Tools;
using Beutl.Extensibility;
using Beutl.NodeGraph;
using static Beutl.AgentToolkit.Tests.NodeGraphs.NodeGraphTestScene;

namespace Beutl.AgentToolkit.Tests.NodeGraphs;

// A node that takes a time takes it as every other place an agent writes one does: seconds, or a TimeSpan string.
public sealed class NodeGraphTimeValueTests
{
    [TestCase(2)]
    [TestCase(2.0)]
    [TestCase("2")]
    [TestCase("00:00:02")]
    public void A_time_member_takes_seconds_or_a_time_span(object time)
    {
        using var scene = new NodeGraphTestScene();

        ToolResult<EditNodeGraphResponse> result = scene.Edit(
            Add("clip", "SceneNode", new JsonObject { ["Time"] = Json(time) })
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        GraphNode node = scene.Node(result.Value!.Created.Single().Id);
        Assert.That(Member(node, "Time").Property!.GetValue(), Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [TestCase("8s")]
    [TestCase("abc")]
    public void A_time_member_names_both_forms_for_a_time_that_is_neither(string time)
    {
        using var scene = new NodeGraphTestScene();

        ToolResult<EditNodeGraphResponse> result = scene.Edit(
            Add("clip", "SceneNode", new JsonObject { ["Time"] = time })
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That($"{result.Error.Message} {result.Error.Hint}", Does.Contain("seconds").And.Contain("00:00:08"));
        });
    }

    // What read_node_graph shows applies again as it is: a time shows as a TimeSpan string, and a count of flicks would
    // read back as seconds.
    [Test]
    public void A_time_member_reads_back_as_a_time_span_that_applies_again()
    {
        using var scene = new NodeGraphTestScene();
        ToolResult<EditNodeGraphResponse> edit = scene.Edit(
            Add("clip", "SceneNode", new JsonObject { ["Time"] = 2.5 })
        );
        Assert.That(edit.IsSuccess, Is.True, edit.Error?.Message);
        string id = edit.Value!.Created.Single().Id;

        ToolResult<ReadNodeGraphResponse> read = scene.Tools.ReadNodeGraph(scene.GraphId);

        Assert.That(read.IsSuccess, Is.True, read.Error?.Message);
        MemberView time = read.Value!.Nodes!.Single(node => node.Id == id)
            .Members.Single(member => member.Name == "Time");
        Assert.That(time.Value!.GetValue<string>(), Is.EqualTo("00:00:02.5000000"));

        ToolResult<EditNodeGraphResponse> again = scene.Edit(
            new NodeGraphOperation
            {
                Op = "update",
                Node = id,
                Values = new JsonObject { ["Time"] = time.Value!.DeepClone() },
            }
        );

        Assert.That(again.IsSuccess, Is.True, again.Error?.Message);
        Assert.That(Member(scene.Node(id), "Time").Property!.GetValue(), Is.EqualTo(MediaTime.FromSeconds(2.5)));
    }

    // At 29.97 fps a frame falls between two ticks, so the TimeSpan string read_node_graph shows for it is a little off the
    // frame. Applied again, it reads on the scene's frame grid, as keyframes do, and comes back to the frame.
    [Test]
    public void A_frame_read_back_at_an_NTSC_rate_applies_again_to_the_same_frame()
    {
        using var scene = new NodeGraphTestScene();
        var rate = new Rational(30000, 1001);
        scene.Scene.FrameRate.Value = rate;
        ToolResult<EditNodeGraphResponse> edit = scene.Edit(Add("clip", "SceneNode"));
        Assert.That(edit.IsSuccess, Is.True, edit.Error?.Message);
        string id = edit.Value!.Created.Single().Id;
        MediaTime frame = MediaTime.FromFrames(1, rate);
        Member(scene.Node(id), "Time").Property!.SetValue(frame);

        ToolResult<ReadNodeGraphResponse> read = scene.Tools.ReadNodeGraph(scene.GraphId);
        Assert.That(read.IsSuccess, Is.True, read.Error?.Message);
        JsonNode shown = read.Value!.Nodes!.Single(node => node.Id == id)
            .Members.Single(member => member.Name == "Time")
            .Value!;

        ToolResult<EditNodeGraphResponse> again = scene.Edit(
            new NodeGraphOperation
            {
                Op = "update",
                Node = id,
                Values = new JsonObject { ["Time"] = shown.DeepClone() },
            }
        );

        Assert.That(again.IsSuccess, Is.True, again.Error?.Message);
        Assert.That(Member(scene.Node(id), "Time").Property!.GetValue(), Is.EqualTo(frame), shown.ToJsonString());
    }

    private static JsonNode Json(object value) =>
        value switch
        {
            string text => JsonValue.Create(text)!,
            int number => JsonValue.Create(number)!,
            double number => JsonValue.Create(number)!,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    private static INodeMember Member(GraphNode node, string name) =>
        node.Items.Single(item => item.Name.Value == name);
}
