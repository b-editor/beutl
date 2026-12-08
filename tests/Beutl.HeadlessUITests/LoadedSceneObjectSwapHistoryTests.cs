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
    [TestCase("none", false)]
    public void An_operation_that_set_an_extension_object_holds_it(string where, bool holds)
    {
        // Stands for an object of the extension, such as a brush it defines.
        var probe = new ProbeValue();
        ChangeOperation operation = where switch
        {
            "node-old" => new UpdateNodeMemberOperation(null!, "Fill", "built-in", probe) { SequenceNumber = 1 },
            "node-new" => new UpdateNodeMemberOperation(null!, "Fill", probe, null) { SequenceNumber = 1 },
            "property-old" => new UpdatePropertyValueOperation<object?>(new Element(), "Fill", null, probe) { SequenceNumber = 1 },
            _ => new UpdateNodeMemberOperation(null!, "Fill", "built-in", "other") { SequenceNumber = 1 },
        };

        Assert.That(LoadedSceneObjectSwap.HoldsObjectOf([operation], type => type == typeof(ProbeValue)), Is.EqualTo(holds));
    }

    private sealed class ProbeValue;
}
