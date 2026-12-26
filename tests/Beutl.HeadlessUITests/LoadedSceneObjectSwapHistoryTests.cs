using Beutl.Editor.Operations;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// A history whose operation set an extension's object, on a property or on a node's member such as a shape node's
// fill, holds that object after it left the scene, so a reload clears the history (b-editor/beutl#5442).
[TestFixture]
public sealed class LoadedSceneObjectSwapHistoryTests
{
    [Test]
    [TestCase("node-old", true)]
    [TestCase("node-new", true)]
    [TestCase("property-old", true)]
    [TestCase("node-old-list", true)]
    [TestCase("none", false)]
    public void An_operation_that_set_an_extension_object_holds_it(string where, bool holds)
    {
        // Stands for an object of the extension, such as a brush it defines.
        var probe = new ProbeValue();
        ChangeOperation operation = where switch
        {
            "node-old" => new UpdateNodeMemberOperation(null!, "Fill", "built-in", probe) { SequenceNumber = 1 },
            "node-new" => new UpdateNodeMemberOperation(null!, "Fill", probe, null) { SequenceNumber = 1 },
            "property-old" => new UpdatePropertyValueOperation<object?>(new Element(), "Fill", null, probe)
            {
                SequenceNumber = 1,
            },
            // A list a node's member kept, such as the effects of an output node's input.
            "node-old-list" => new UpdateNodeMemberOperation(null!, "Effects", null, new List<object> { probe })
            {
                SequenceNumber = 1,
            },
            _ => new UpdateNodeMemberOperation(null!, "Fill", "built-in", "other") { SequenceNumber = 1 },
        };

        Assert.That(
            LoadedSceneObjectSwap.HoldsObjectOf([operation], type => type == typeof(ProbeValue)),
            Is.EqualTo(holds)
        );
    }

    // Many operations on one scene look into it once, and still find what a later one holds.
    [Test]
    public void Operations_on_one_scene_look_into_it_once()
    {
        var scene = new Scene();
        for (int i = 0; i < 50; i++)
            scene.Children.Add(new Element());
        var probe = new ProbeValue();
        ChangeOperation[] operations =
        [
            .. Enumerable
                .Range(0, 200)
                .Select(i => new UpdatePropertyValueOperation<object?>(scene, "Name", null, null)
                {
                    SequenceNumber = i,
                }),
            new UpdateNodeMemberOperation(null!, "Fill", null, probe) { SequenceNumber = 200 },
        ];
        int looked = 0;

        bool holds = LoadedSceneObjectSwap.HoldsObjectOf(operations, type =>
        {
            if (type == typeof(Element))
                looked++;
            return type == typeof(ProbeValue);
        });

        Assert.Multiple(() =>
        {
            Assert.That(holds, Is.True);
            Assert.That(looked, Is.EqualTo(50), "Each element is looked into once, not once per operation.");
        });
    }

    private sealed class ProbeValue;
}
