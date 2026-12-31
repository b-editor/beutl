using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using static Beutl.AgentToolkit.Tests.NodeGraphs.NodeGraphTestScene;

namespace Beutl.AgentToolkit.Tests.NodeGraphs;

public sealed class SceneInputsNodeToolTests
{
    [Test]
    public void An_agent_connects_the_inputs_of_the_scene_by_name_and_makes_new_ones()
    {
        using var scene = new NodeGraphTestScene();
        var input = new SceneInput { Name = { Value = "Band width" } };
        input.PropertyNames.Add(nameof(RectShape.Width));
        input.Holder.Value = new RectShape { Width = { Value = 320 } };
        scene.Scene.Inputs.Add(input);

        ToolResult<EditNodeGraphResponse> result = scene.Edit(
            Add("inputs", "SceneInputsNode"),
            Add("rect", "RectGeometryNode"),
            Connect("inputs.Band width", "rect.Width"),
            Connect("inputs", "rect.Height"));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Ports["inputs"].Select(port => port.Name), Is.EqualTo(new[] { "Band width", "Height" }));
            Assert.That(scene.Scene.Inputs.Select(item => item.Name.Value), Is.EqualTo(new[] { "Band width", "Height" }));
            Assert.That(SceneInputOperations.FindWires(scene.Scene, input), Has.Count.EqualTo(1));
        });

        Assert.That(scene.Session.History.Undo(), Is.True);
        Assert.That((scene.Scene.Inputs.Count, scene.Graph.Nodes.Count), Is.EqualTo((1, 0)));
    }

    [Test]
    public void A_port_whose_value_no_input_can_hold_is_refused()
    {
        using var scene = new NodeGraphTestScene();

        ToolResult<EditNodeGraphResponse> result = scene.Edit(
            Add("inputs", "SceneInputsNode"), Add("output", "OutputNode"), Connect("inputs", "output.Output"));

        Assert.That(result.Error?.Message, Does.Contain("no value that an input of the scene could hold"));
        Assert.That(scene.Scene.Inputs, Is.Empty);
    }
}
