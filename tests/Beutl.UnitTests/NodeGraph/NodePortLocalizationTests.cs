using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.NodeGraph.NodeGraphTestHelpers;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public class NodePortLocalizationTests
{
    [TestCase("ja-JP", "値", "最大値", "最小値", "左上")]
    [TestCase("en-US", "Value", "Maximum", "Minimum", "Top left")]
    public void BuiltInPortDisplayIsLocalizedWithoutChangingConnectionNames(
        string cultureName,
        string value,
        string maximum,
        string minimum,
        string topLeft
    )
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            var random = new RandomSingleNode();
            var rectangle = new Beutl.NodeGraph.Nodes.Utilities.Struct.RectNode();
            Assert.Multiple(() =>
            {
                Assert.That(random.Value.Name.Value, Is.EqualTo("Value"));
                Assert.That(random.Value.Display.Value?.GetName(), Is.EqualTo(value));
                Assert.That(random.Maximum.Name.Value, Is.EqualTo("Maximum"));
                Assert.That(random.Maximum.Display.Value?.GetName(), Is.EqualTo(maximum));
                Assert.That(random.Minimum.Name.Value, Is.EqualTo("Minimum"));
                Assert.That(random.Minimum.Display.Value?.GetName(), Is.EqualTo(minimum));
                Assert.That(rectangle.Position.Name.Value, Is.EqualTo("TopLeft"));
                Assert.That(rectangle.Position.Display.Value?.GetName(), Is.EqualTo(topLeft));
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void DynamicGroupPortInheritsLocalizedNameFromItsConnectedInput()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
        try
        {
            var graph = new GraphGroup();
            var random = new RandomSingleNode();
            var groupInput = new GroupInput();
            graph.Nodes.Add(random);
            graph.Nodes.Add(groupInput);

            bool added = groupInput.AddNodePort(random.Maximum, out _);

            Assert.That(added, Is.True);
            INodeMember port = groupInput.Items.Single();
            Assert.That(port.Name.Value, Is.EqualTo("Maximum"));
            Assert.That(port.Display.Value?.GetName(), Is.EqualTo("最大値"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void GroupNodeOutputPreservesTheInnerPortsLocalizedDisplay()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
        try
        {
            var root = new GraphModel();
            using SceneHistoryHarness scene = AttachToScene(root, "group-port-display");
            var group = new GroupNode();
            root.Nodes.Add(group);
            var source = new RandomSingleNode();
            var innerOutput = new GroupOutput();
            group.Group.Value.Nodes.Add(source);
            group.Group.Value.Nodes.Add(innerOutput);

            Assert.That(innerOutput.AddNodePort(source.Value, out _), Is.True);
            INodeMember outerPort = group.Items.Single();
            Assert.That(outerPort.Name.Value, Is.EqualTo("Value"));
            Assert.That(outerPort.Display.Value?.GetName(), Is.EqualTo("値"));

            ((NodeMember)innerOutput.Items.Single()).Display.Value = new DisplayAttribute
            {
                Name = nameof(NodeGraphStrings.Port_Maximum),
                ResourceType = typeof(NodeGraphStrings),
            };
            Assert.That(outerPort.Display.Value?.GetName(), Is.EqualTo("最大値"));

            var consumer = new RandomSingleNode();
            var innerInput = new GroupInput();
            group.Group.Value.Nodes.Add(consumer);
            group.Group.Value.Nodes.Add(innerInput);
            Assert.That(innerInput.AddNodePort(consumer.Maximum, out _), Is.True);
            INodeMember outerInput = group.Items.OfType<IInputPort>().Single();
            Assert.That(outerInput.Display.Value?.GetName(), Is.EqualTo("最大値"));
            ((NodeMember)innerInput.Items.Single()).Display.Value = new DisplayAttribute
            {
                Name = nameof(NodeGraphStrings.Port_Minimum),
                ResourceType = typeof(NodeGraphStrings),
            };
            Assert.That(outerInput.Display.Value?.GetName(), Is.EqualTo("最小値"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void SerializedNodeKeepsPortIdentifiersAndRebuildsLocalizedDisplay()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
        try
        {
            var json = CoreSerializer.SerializeToJsonObject(new RandomSingleNode());
            var restored = (RandomSingleNode)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphNode));

            Assert.That(json.ToJsonString(), Does.Not.Contain("Port_Maximum"));
            Assert.That(restored.Maximum.Name.Value, Is.EqualTo("Maximum"));
            Assert.That(restored.Maximum.Display.Value?.GetName(), Is.EqualTo("最大値"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void RegisteredBuiltInNodesHaveLocalizedDisplayMetadataForMembers()
    {
        if (GraphNodeRegistry.FindItem(typeof(RandomSingleNode)) == null)
            NodesRegistrar.RegisterAll();

        string[] missing = GraphNodeRegistry
            .GetRegistered()
            .SelectMany(Leaves)
            .Where(item => item.Type.Assembly == typeof(NodesRegistrar).Assembly)
            .SelectMany(item =>
                ((GraphNode)Activator.CreateInstance(item.Type)!)
                    .EnumerateMembers()
                    // A shader's ports show the names in its code, which no translation applies to.
                    .Where(member =>
                        !(
                            item.Type.IsAssignableTo(typeof(ShaderPassNode))
                            && (member.Name.Value.StartsWith("In.") || member.Name.Value.StartsWith("Out."))
                        )
                    )
                    .Where(member =>
                        member.Display.Value is not { ResourceType: not null } display
                        || string.IsNullOrWhiteSpace(display.GetName())
                    )
                    .Select(member => $"{item.Type.Name}.{member.Name.Value}")
            )
            .ToArray();

        Assert.That(missing, Is.Empty, string.Join(", ", missing));

        static IEnumerable<GraphNodeRegistry.RegistryItem> Leaves(GraphNodeRegistry.BaseRegistryItem item)
        {
            if (item is GraphNodeRegistry.RegistryItem leaf)
                yield return leaf;
            else if (item is GraphNodeRegistry.GroupableRegistryItem group)
            {
                foreach (GraphNodeRegistry.RegistryItem child in group.Items.SelectMany(Leaves))
                    yield return child;
            }
        }
    }
}
