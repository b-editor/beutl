using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.Serialization;
using static Beutl.UnitTests.NodeGraph.NodeGraphTestHelpers;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public sealed class GroupNodeTemplatesTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-node-templates-" + Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void ATemplateKeepsTheWorkflow()
    {
        var store = new GroupNodeTemplates(_directory);
        var (group, _, shape) = CreateGroup();

        GroupNodeTemplate saved = store.Save(group, "Card pipeline")!;
        GroupNode copy = store.Instantiate(saved)!;

        RectGeometryNode copiedRect = copy.Group.Value.Nodes.OfType<RectGeometryNode>().Single();
        GeometryShapeNode copiedShape = copy.Group.Value.Nodes.OfType<GeometryShapeNode>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(store.List().Select(t => t.Name), Is.EqualTo(new[] { "Card pipeline" }));
            Assert.That(copiedRect.Object.Value.Width.Value, Is.EqualTo(120));
            Assert.That(
                copiedShape.Geometry.Connection.Value.Value?.Output.Value.Value,
                Is.SameAs(copiedRect.OutputPort),
                "The connection inside the group points at the copy, not the original."
            );
            Assert.That(copiedShape.Id.Value, Is.Not.EqualTo(shape.Id.Value));
            Assert.That(copy.Id.Value, Is.Not.EqualTo(group.Id.Value));
        });
    }

    [Test]
    public void ATemplateCanBeAddedTwiceWithoutSharingAnything()
    {
        var store = new GroupNodeTemplates(_directory);
        var (group, _, _) = CreateGroup();
        GroupNodeTemplate saved = store.Save(group, "Card pipeline")!;

        GroupNode first = store.Instantiate(saved)!;
        GroupNode second = store.Instantiate(saved)!;
        var graph = new GraphModel();
        graph.Nodes.Add(first);
        graph.Nodes.Add(second);

        GeometryShapeNode a = first.Group.Value.Nodes.OfType<GeometryShapeNode>().Single();
        GeometryShapeNode b = second.Group.Value.Nodes.OfType<GeometryShapeNode>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(a.Id.Value, Is.Not.EqualTo(b.Id.Value));
            Assert.That(a.Geometry.Id.Value, Is.Not.EqualTo(b.Geometry.Id.Value));
            Assert.That(
                b.Geometry.Connection.Value.Value?.Output.Value.Value,
                Is.SameAs(second.Group.Value.Nodes.OfType<RectGeometryNode>().Single().OutputPort)
            );
            Assert.That(
                Ids(first).Intersect(Ids(second)),
                Is.Empty,
                "No object anywhere in the two copies shares an identifier."
            );
        });
    }

    private static HashSet<string> Ids(GroupNode group)
    {
        string json = CoreSerializer.SerializeToJsonObject(group).ToJsonString();
        return System
            .Text.RegularExpressions.Regex.Matches(json, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
            .Select(match => match.Value)
            .Where(id => id != Guid.Empty.ToString())
            .ToHashSet();
    }

    // A template records no version, and one from before 2.0.0-preview.9 names a nested time port over TimeSpan (#2885).
    [Test]
    public void ATemplateSavedBeforeFlickCountsKeepsTheConnectionOfANestedTimePort()
    {
        var store = new GroupNodeTemplates(_directory);
        var group = new GroupNode();
        var factory = new FactoryNode<DrawableBrush>();
        var video = new SourceVideo();
        factory.Object.Value.Drawable.Value = video;
        group.Group.Value.Nodes.Add(factory);
        INestedInputPort port = Find(factory, video.OffsetPosition);
        Connection connection = group.Group.Value.Connect(port, Source(group.Group.Value, 2f));
        GroupNodeTemplate saved;
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
            saved = store.Save(group, "Video offset")!;
        string text = File.ReadAllText(saved.FilePath);
        Assert.That(text, Does.Contain("[Beutl.Core]Beutl:MediaTime"));
        File.WriteAllText(
            saved.FilePath,
            text.Replace("[Beutl.Core]Beutl:MediaTime", "[System.Private.CoreLib]System:TimeSpan")
        );

        GroupNode loaded = store.Load(saved)!;
        var loadedVideo = (SourceVideo)
            loaded.Group.Value.Nodes.OfType<FactoryNode<DrawableBrush>>().Single().Object.Value.Drawable.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(loaded.Group.Value.AllConnections.Single().Id.Value, Is.EqualTo(connection.Id.Value));
            Assert.That(loaded.Group.Value.FindNodePort(port.Id.Value), Is.InstanceOf<NestedInputPort<MediaTime>>());
            Assert.That(loadedVideo.OffsetPosition.Expression, Is.InstanceOf<NodePortExpression<MediaTime>>());
        });
    }

    [TestCase("")]
    [TestCase("a/b")]
    [TestCase("..")]
    public void ANameThatCannotBeAFileIsRefused(string name)
    {
        var (group, _, _) = CreateGroup();
        Assert.That(new GroupNodeTemplates(_directory).Save(group, name), Is.Null);
    }

    [Test]
    public void SavingUnderATakenNameKeepsBoth()
    {
        var store = new GroupNodeTemplates(_directory);
        var (group, _, _) = CreateGroup();
        store.Save(group, "Cat");
        store.Save(group, "Cat");
        Assert.That(store.List().Select(t => t.Name), Is.EqualTo(new[] { "Cat", "Cat (2)" }));
    }

    [TestCase("[]")]
    [TestCase("null")]
    public void ATemplateThatIsNotAnObjectFailsToLoadInsteadOfThrowing(string content)
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, "Broken.json");
        File.WriteAllText(path, content);

        Assert.That(new GroupNodeTemplates(_directory).Instantiate(new GroupNodeTemplate("Broken", path)), Is.Null);
    }

    private static (GroupNode Group, RectGeometryNode Rect, GeometryShapeNode Shape) CreateGroup()
    {
        var group = new GroupNode();
        var rect = new RectGeometryNode();
        rect.Object.Value.Width.Value = 120;
        var shape = new GeometryShapeNode();
        group.Group.Value.Nodes.Add(rect);
        group.Group.Value.Nodes.Add(shape);
        group.Group.Value.Connect(shape.Geometry, rect.OutputPort);
        return (group, rect, shape);
    }
}
