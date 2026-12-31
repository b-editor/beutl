using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// A node graph stays editable for an agent while its ports hold values of their own or a property of their node (#3450).
public sealed class NodeGraphApplyTests
{
    [TestCase(typeof(TransformNode))]
    [TestCase(typeof(TextNode))]
    public void Apply_edit_of_the_unchanged_document_succeeds(Type nodeType)
    {
        (Scene scene, _) = CreateScene(nodeType);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: session.Documents.Read(scene), schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
    }

    [TestCase(typeof(TransformNode))]
    [TestCase(typeof(TextNode))]
    public void Apply_edit_next_to_the_node_applies(Type nodeType)
    {
        (Scene scene, NodeGraphDrawable drawable) = CreateScene(nodeType);
        GraphNode node = drawable.Model.Value!.Nodes.Single();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        FindObject(document, drawable.Id.Value)[nameof(CoreObject.Name)] = "Renamed";

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(drawable.Name.Value, Is.EqualTo("Renamed"));
            Assert.That(drawable.Model.Value!.Nodes.Single(), Is.SameAs(node));
        });
    }

    [Test]
    public void Renaming_a_node_keeps_the_graph_and_both_nodes()
    {
        (Scene scene, NodeGraphDrawable drawable) = CreateScene(typeof(TransformNode));
        GraphModel graph = drawable.Model.Value!;
        GraphNode first = graph.Nodes.Single();
        var second = new TextNode();
        graph.Nodes.Add(second);
        var output = new OutputNode();
        graph.Nodes.Add(output);
        Connection link = graph.Connect(output.InputPort, second.Output);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        FindObject(document, first.Id.Value)["Name"] = "Moved";

        var result = session.CreateEditTools().ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(graph.Nodes[0], Is.SameAs(first));
        Assert.That(graph.Nodes[1], Is.SameAs(second));
        Assert.That(graph.AllConnections.Single(), Is.SameAs(link));
        Assert.That(link.Input.Value.Value, Is.SameAs(output.InputPort));
        Assert.That(link.Output.Value.Value, Is.SameAs(second.Output));
        Assert.That(first.Name.Value, Is.EqualTo("Moved"));
        Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1));
    }

    [Test]
    public void Renaming_a_shader_inside_a_group_keeps_its_dynamic_ports()
    {
        (Scene scene, NodeGraphDrawable drawable) = CreateScene(typeof(GroupNode));
        var group = (GroupNode)drawable.Model.Value!.Nodes.Single();
        var shader = new ShaderDrawNode();
        group.Group.Value.Nodes.Add(shader);
        INodeMember[] ports = [.. shader.Items];
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        FindObject(document, shader.Id.Value)["Name"] = "Draw";

        var result = session.CreateEditTools().ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(group.Group.Value.Nodes.Single(), Is.SameAs(shader));
        Assert.That(shader.Name.Value, Is.EqualTo("Draw"));
        Assert.That(shader.Items, Is.EqualTo(ports).Using<INodeMember>(ReferenceEquals));
    }

    [Test]
    public void Renaming_a_group_does_not_mirror_its_ports_again()
    {
        var original = new GroupNode();
        var input = new GroupInput();
        input.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "Size" } });
        original.Group.Value.Nodes.Add(input);
        var group = (GroupNode)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(original), typeof(GroupNode));
        INodeMember port = group.Items.Single();
        using var session = new AgentToolkitTestSession(group);
        JsonObject document = session.Documents.Read(group);
        document["Name"] = "Group A";

        session.Documents.Write(group, document);

        Assert.That(group.Items.Single(), Is.SameAs(port));
        Assert.That(group.Name.Value, Is.EqualTo("Group A"));
    }

    [Test]
    public void Renaming_a_layer_input_port_updates_it_without_duplicating_its_id()
    {
        var layer = new LayerInputNode();
        var port = new LayerInputNode.LayerInputPort<float> { Name = { Value = "Old" } };
        layer.Items.Add(port);
        var graph = new GraphModel();
        graph.Nodes.Add(layer);
        using var session = new AgentToolkitTestSession(graph);
        JsonObject document = session.Documents.Read(graph);
        FindObject(document, layer.Id.Value)[nameof(GraphNode.Items)]![0]!["Name"] = "New";

        session.Documents.Write(graph, document);

        Assert.That(layer.Items, Has.Count.EqualTo(1));
        Assert.That(layer.Items.Single(), Is.SameAs(port));
        Assert.That(layer.Items.Single().Id.Value, Is.EqualTo(port.Id.Value));
        Assert.That(port.Name.Value, Is.EqualTo("New"));
    }

    [Test]
    public void Adding_a_link_resolves_its_ports_and_keeps_the_other_link()
    {
        (Scene scene, NodeGraphDrawable drawable) = CreateScene(typeof(TextNode));
        GraphModel graph = drawable.Model.Value!;
        var first = (TextNode)graph.Nodes.Single();
        var output = new OutputNode();
        var second = new TextNode();
        var other = new OutputNode();
        graph.Nodes.Add(output);
        graph.Nodes.Add(second);
        graph.Nodes.Add(other);
        Connection kept = graph.Connect(output.InputPort, first.Output);
        Connection added = graph.Connect(other.InputPort, second.Output);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        graph.Disconnect(added);

        // The graph tools allocate an Id for a new link so the ports can refer to it in the same edit.
        new Reconciler(session.Fonts).Apply(session, document, knownNewIds: new HashSet<Guid> { added.Id.Value });

        Assert.That(graph.AllConnections, Has.Count.EqualTo(2));
        Assert.That(graph.AllConnections[0], Is.SameAs(kept));
        Assert.That(graph.AllConnections[1].Input.Value.Value, Is.SameAs(other.InputPort));
        Assert.That(graph.AllConnections[1].Output.Value.Value, Is.SameAs(second.Output));
        Assert.That(other.InputPort.Connection.Value.Value, Is.SameAs(graph.AllConnections[1]));
        Assert.That(second.Output.Connections.Single().Value, Is.SameAs(graph.AllConnections[1]));
    }

    // On a port whose value the current document writes, on a new object, and on the port of a new node.
    [TestCase("port")]
    [TestCase("new object")]
    [TestCase("port of a new node")]
    public void Apply_edit_still_rejects_a_misspelled_member(string place)
    {
        (Scene scene, NodeGraphDrawable drawable) = CreateScene(typeof(TransformNode));
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        JsonObject target = FindObject(document, drawable.Id.Value).AsObject();
        if (place == "new object")
        {
            target = new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)) };
            document["Elements"]![0]![nameof(Element.Objects)]!.AsArray().Add(target);
        }
        else if (place == "port of a new node")
        {
            target = FindObjectWith(AddCopyOfTheNode(document, drawable), "Setter")!;
        }
        else
        {
            target = FindObjectWith(target, "Setter")!;
        }

        target["Settter"] = 1;

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error?.Message, Does.Contain("'Settter'"));
        });
    }

    // The copy's ports have new Ids, so they take their members from the ports that a new node creates.
    [Test]
    public void Duplicate_object_copies_a_node_graph_whose_port_has_a_value()
    {
        (Scene scene, NodeGraphDrawable drawable) = CreateScene(typeof(TransformNode));
        Matrix matrix = SetMatrix(drawable);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result = session.CreateEditTools().DuplicateObject(drawable.Id.Value.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        var copy = (NodeGraphDrawable)scene.Children.Single().Objects.Single(item => item.Id.Value.ToString() == result.Value!.ObjectId);
        Assert.That(MatrixOf(copy), Is.EqualTo(matrix));
    }

    [Test]
    public void Apply_edit_adds_a_node_whose_port_has_a_value()
    {
        (Scene scene, NodeGraphDrawable drawable) = CreateScene(typeof(TransformNode));
        Matrix matrix = SetMatrix(drawable);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        AddCopyOfTheNode(document, drawable);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(drawable.Model.Value!.Nodes.OfType<TransformNode>().Select(MatrixOf), Is.EqualTo(new[] { matrix, matrix }));
        });
    }

    // A mistyped port type used to turn its boundary into a fallback, which apply_edit refused (#6252).
    [Test]
    public void Apply_edit_refuses_a_new_group_port_of_a_missing_type(
        [Values] bool outputSide, [Values] bool newGroup, [Values] bool mistyped)
    {
        (Scene scene, NodeGraphDrawable drawable, GroupNode group) = CreateGroupScene(outputSide);
        GraphNode boundary = group.Group.Value.Nodes.Single();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        JsonObject boundaryJson = FindObject(document, boundary.Id.Value);
        string type = FindObject(document, boundary.Items[0].Id.Value)["$type"]!.ToString();
        var port = new JsonObject { ["$type"] = mistyped ? type.Replace("System:Single", "System:Sngle") : type, ["Name"] = "Added" };
        var copy = new JsonObject { ["$type"] = boundaryJson["$type"]!.DeepClone(), ["Items"] = new JsonArray() };
        if (newGroup)
        {
            var added = new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(typeof(GroupNode)) };
            added["node-tree"] = new JsonObject { ["Nodes"] = new JsonArray(copy) };
            FindObject(document, drawable.Model.Value!.Id.Value)["Nodes"]!.AsArray().Add(added);
        }

        (newGroup ? copy : boundaryJson)["Items"]!.AsArray().Add(port);

        var result = session.CreateEditTools().ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.EqualTo(!mistyped), result.Error?.Message);
        Assert.That(drawable.Model.Value!.Nodes.Cast<GroupNode>().Sum(node => node.Items.Count), Is.EqualTo(mistyped ? 2 : 3));
    }

    [Test]
    public void Apply_edit_next_to_a_group_port_of_a_missing_type_applies([Values] bool outputSide)
    {
        (Scene scene, _, GroupNode group) = CreateGroupScene(outputSide, missing: true);
        INodeMember sibling = group.Group.Value.Nodes.Single().Items.Single();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        FindObject(document, sibling.Id.Value)["Name"] = "Renamed";

        var result = session.CreateEditTools().ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(sibling.Name.Value, Is.EqualTo("Renamed"));
        Assert.That(CoreSerializer.SerializeToJsonObject(group).ToJsonString(), Does.Contain("System:Sngle"));
    }

    // A scene whose graph holds a group, loaded as from a file, with a float and an int port on one side.
    private static (Scene, NodeGraphDrawable, GroupNode) CreateGroupScene(bool outputSide, bool missing = false)
    {
        var original = new GroupNode();
        GraphNode boundary = outputSide ? new GroupOutput() : new GroupInput();
        original.Group.Value.Nodes.Add(boundary);
        boundary.Items.Add(outputSide ? new GroupOutput.GroupOutputPort<float>() : new GroupInput.GroupInputPort<float>());
        boundary.Items.Add(outputSide ? new GroupOutput.GroupOutputPort<int>() : new GroupInput.GroupInputPort<int>());
        foreach (INodeMember port in boundary.Items) ((NodeMember)port).Name.Value = port.AssociatedType!.Name;
        string json = CoreSerializer.SerializeToJsonObject(original).ToJsonString();
        if (missing) json = json.Replace("System:Single", "System:Sngle");
        var group = (GroupNode)CoreSerializer.DeserializeFromJsonObject(JsonNode.Parse(json)!.AsObject(), typeof(GroupNode));
        (Scene scene, NodeGraphDrawable drawable) = CreateScene(typeof(TransformNode));
        drawable.Model.Value!.Nodes[0] = group;
        return (scene, drawable, group);
    }

    // A scene whose element holds a node graph with one node of nodeType.
    private static (Scene Scene, NodeGraphDrawable Drawable) CreateScene(Type nodeType)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, default, scene.Duration.Value);
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add((GraphNode)Activator.CreateInstance(nodeType)!);
        element.AddObject(drawable);
        return (scene, drawable);
    }

    // Gives the transform node's port a value that is not its default.
    private static Matrix SetMatrix(NodeGraphDrawable drawable)
    {
        Matrix matrix = Matrix.CreateTranslation(10, 20);
        ((DefaultInputPort<Matrix>)((TransformNode)drawable.Model.Value!.Nodes.Single()).Matrix).GetProperty()!.SetValue(matrix);
        return matrix;
    }

    private static Matrix MatrixOf(NodeGraphDrawable drawable) => MatrixOf((TransformNode)drawable.Model.Value!.Nodes.Single());

    private static Matrix MatrixOf(TransformNode node) => ((DefaultInputPort<Matrix>)node.Matrix).GetProperty()!.GetValue();

    // Adds a copy of the graph's node to the document, as a new node without Ids.
    private static JsonObject AddCopyOfTheNode(JsonObject document, NodeGraphDrawable drawable)
    {
        JsonArray nodes = FindObject(document, drawable.Model.Value!.Id.Value)[nameof(GraphModel.Nodes)]!.AsArray();
        JsonNode copy = nodes[0]!.DeepClone();
        RemoveIds(copy);
        nodes.Add(copy);
        return copy.AsObject();

        static void RemoveIds(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                obj.Remove(nameof(CoreObject.Id));
                foreach (KeyValuePair<string, JsonNode?> pair in obj)
                    RemoveIds(pair.Value);
            }
            else if (node is JsonArray array)
            {
                foreach (JsonNode? item in array)
                    RemoveIds(item);
            }
        }
    }

    private static JsonObject FindObject(JsonObject document, Guid id)
        => FindObjectWith(document, nameof(CoreObject.Id), id.ToString())
           ?? throw new InvalidOperationException($"The document has no object {id}.");

    // The first object in node, depth first, that has the member name, with the given value if there is one.
    private static JsonObject? FindObjectWith(JsonNode? node, string name, string? value = null)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj.TryGetPropertyValue(name, out JsonNode? member)
                    && (value is null || member is JsonValue text && text.TryGetValue(out string? s) && s == value))
                {
                    return obj;
                }

                return obj.Select(pair => FindObjectWith(pair.Value, name, value)).FirstOrDefault(found => found is not null);
            case JsonArray array:
                return array.Select(item => FindObjectWith(item, name, value)).FirstOrDefault(found => found is not null);
            default:
                return null;
        }
    }
}
