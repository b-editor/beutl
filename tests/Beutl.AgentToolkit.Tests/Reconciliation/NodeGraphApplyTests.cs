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

    // #6720: an edit or a reload that leaves the boundary of a loop as it is applies, and leaves the loop every port in its
    // order, with its Id, name, value and links. Only the edited value differs after it, after undo and redo, after a second
    // edit and after the saved scene is opened again.
    [TestCaseSource(nameof(LoopEdits))]
    public void Edits_and_reloads_keep_the_ports_of_a_loop(bool replay, int states, bool nested, bool reload, string edit)
    {
        (Scene scene, ShaderLoopNode loop, ShaderImageNode source) = CreateLoopScene(replay, states, nested);
        using var session = new AgentToolkitTestSession(scene);
        Guid own = loop is ShaderRepeatNode repeat ? repeat.Count.Id.Value : ((ShaderReplayNode)loop).StepsPerSecond.Id.Value;
        Guid gain = loop.Items.Single(port => port.Name.Value == "Gain").Id.Value;
        Guid inner = loop.Group.Value.Nodes.OfType<ShaderLoopInfoNode>().Single().Id.Value;

        // A saved file also writes the loop's name on its group, and the group's name wins when the file is read.
        void Change(JsonObject json, bool saved)
        {
            if (edit == "other node") FindObject(json, source.Id.Value)["Name"] = "Renamed";
            if (edit.Contains("loop name"))
            {
                FindObject(json, loop.Id.Value)["Name"] = "Renamed";
                if (saved) FindObject(json, loop.Group.Value.Id.Value)["Name"] = "Renamed";
            }

            if (edit == "loop position") FindObject(json, loop.Id.Value)["Position"] = "11,22";
            if (edit.Contains("own port")) FindObject(json, own)["Setter"] = 7;
            if (edit.Contains("mirrored input")) FindObject(json, gain)["Setter"] = 17;
            if (edit.Contains("node inside")) FindObject(json, inner)["Name"] = "Renamed";
        }

        void Apply(Action<JsonObject, bool> change)
        {
            if (reload)
            {
                // Another program changes the element file, and the open scene reads it again.
                string path = scene.Children.Single().Uri!.LocalPath;
                JsonObject file = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                change(file, true);
                File.WriteAllText(path, file.ToJsonString());
                SceneReload.FromDisk(session, scene.Uri!);
            }
            else
            {
                JsonObject document = session.Documents.Read(scene);
                change(document, false);
                ToolResult<ApplyEditResponse> result = session.CreateEditTools()
                    .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);
                Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            }
        }

        JsonObject before = CoreSerializer.SerializeToJsonObject(GraphOf(scene));
        JsonObject edited = before.DeepClone().AsObject();
        Change(edited, saved: true);
        JsonObject editedAgain = edited.DeepClone().AsObject();
        FindObject(editedAgain, gain)["Setter"] = 23;

        Apply(Change);
        AssertGraph(scene, edited, "edit");
        Assert.That(session.History.Undo(), Is.True);
        AssertGraph(scene, before, "undo");
        Assert.That(session.History.Redo(), Is.True);
        AssertGraph(scene, edited, "redo");
        Apply((json, _) => FindObject(json, gain)["Setter"] = 23);
        AssertGraph(scene, editedAgain, "second edit");
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        AssertGraph(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!), editedAgain, "reopened");
    }

    // Each edit with both loops and both ways in. The number of states and the nesting rotate over them, so that each of
    // their values meets each edit, loop and way.
    private static IEnumerable<object[]> LoopEdits()
    {
        string[] edits = ["other node", "loop name", "loop position", "own port", "mirrored input", "node inside",
            "own port and mirrored input", "loop name and node inside"];
        for (int edit = 0; edit < edits.Length; edit++)
        {
            foreach (bool replay in new[] { false, true })
            {
                foreach (bool reload in new[] { false, true })
                {
                    int turn = edit + (replay ? 1 : 0);
                    yield return [replay, 1 + (turn + (reload ? 2 : 0)) % 3, (turn + (reload ? 1 : 0)) % 2 == 1, reload, edits[edit]];
                }
            }
        }
    }

    // A state that a document adds to the boundary of a loop reaches the ports outside, and the other ports keep their
    // objects, values and links.
    [Test]
    public void Loop_ports_follow_an_added_state()
    {
        (Scene scene, ShaderLoopNode loop, _) = CreateLoopScene(replay: false, states: 2, parameter: false);
        INodeMember[] ports = [.. loop.Items];
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        foreach (Guid boundary in new[] { loop.Group.Value.Input.Value!.Id.Value, loop.Group.Value.Output.Value!.Id.Value })
        {
            JsonArray items = FindObject(document, boundary)["Items"]!.AsArray();
            JsonObject state = items.Single(item => item!["Name"]!.GetValue<string>() == "State 1")!.DeepClone().AsObject();
            state.Remove("Id");
            state["Name"] = "State 2";
            items.Add(state);
        }

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(loop.Items.Select(port => port.Name.Value),
            Is.EqualTo(new[] { "Image", "State 1", "State 2", "Image", "State 1", "State 2", "Count", "Error" }));
        Assert.That(loop.Items, Is.SupersetOf(ports));
        Assert.That(((ShaderRepeatNode)loop).Count.Property!.GetValue(), Is.EqualTo(3));
        Assert.That(loop.Items.OfType<DefaultInputPort<float>>().First().GetProperty()!.GetValue(), Is.EqualTo(42));
        AssertLinks(GraphOf(scene), "added");
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        ShaderLoopNode opened = GraphOf(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!)).Nodes.OfType<ShaderLoopNode>().Single();
        Assert.That(opened.Items.Select(port => (port.Id.Value, port.Name.Value, port.GetType())),
            Is.EqualTo(loop.Items.Select(port => (port.Id.Value, port.Name.Value, port.GetType()))));
    }

    // A scene whose element holds a graph with a loop, inside a node group when nested. A picture is linked into the loop's
    // first state and its first way out into another node. The further states, the loop's own port and, with a parameter,
    // one more input hold values that are not their defaults.
    private static (Scene Scene, ShaderLoopNode Loop, ShaderImageNode Source) CreateLoopScene(
        bool replay, int states, bool nested = false, bool parameter = true)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, default, scene.Duration.Value);
        var drawable = new NodeGraphDrawable();
        element.AddObject(drawable);
        // As in the editor: a group node follows a replaced boundary node only while its scene hangs from the application.
        var project = new Project();
        project.Items.Add(scene);
        ((IModifiableHierarchical)new BeutlApplication()).AddChild(project);

        GraphModel graph = drawable.Model.Value!;
        if (nested)
        {
            var group = new GroupNode();
            graph.Nodes.Add(group);
            graph = group.Group.Value;
        }

        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        graph.Nodes.Add(loop);
        GroupInput input = loop.Group.Value.Input.Value!;
        GroupOutput output = loop.Group.Value.Output.Value!;
        for (int i = 1; i < states; i++)
        {
            input.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = $"State {i}" } });
            output.Items.Add(new GroupOutput.GroupOutputPort<float> { Name = { Value = $"State {i}" } });
        }

        if (parameter) input.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "Gain" } });
        foreach (DefaultInputPort<float> port in loop.Items.OfType<DefaultInputPort<float>>())
            port.GetProperty()!.SetValue(42);
        if (loop is ShaderRepeatNode repeat) repeat.Count.Property!.SetValue(3);
        else ((ShaderReplayNode)loop).StepsPerSecond.Property!.SetValue(30);
        loop.Position.Value = (40, 50);

        var source = new ShaderImageNode();
        var consumer = new ShaderImageNode();
        graph.Nodes.Add(source);
        graph.Nodes.Add(consumer);
        graph.Connect(loop.Items.OfType<IInputPort>().First(), source.Output);
        graph.Connect(consumer.Like, loop.Items.OfType<IOutputPort>().First());
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        return (scene, loop, source);
    }

    private static GraphModel GraphOf(Scene scene)
        => scene.Children.Single().Objects.OfType<NodeGraphDrawable>().Single().Model.Value!;

    // The graph saves as expected, and its links are whole.
    private static void AssertGraph(Scene scene, JsonObject expected, string stage)
    {
        GraphModel root = GraphOf(scene);
        Assert.That(Differences(expected, CoreSerializer.SerializeToJsonObject(root), "$").Take(5), Is.Empty, stage);
        AssertLinks(root, stage);
    }

    // Each link of the graphs ends at ports that their nodes hold, which hold the link in turn.
    private static void AssertLinks(GraphModel root, string stage)
    {
        foreach (GraphModel graph in root.EnumerateGraphs())
        {
            Dictionary<Guid, INodeMember> ports = graph.Nodes.SelectMany(node => node.Items).ToDictionary(port => port.Id.Value);
            foreach (Connection link in graph.AllConnections)
            {
                var input = (IInputPort)ports[link.Input.Value.Id];
                var output = (IOutputPort)ports[link.Output.Value.Id];
                Assert.That(link.Input.Value.Value, Is.SameAs(input), stage);
                Assert.That(link.Output.Value.Value, Is.SameAs(output), stage);
                Assert.That(input.Connection.Value.Value, Is.SameAs(link), stage);
                Assert.That(output.Connections.Select(reference => reference.Value), Does.Contain(link), stage);
            }
        }
    }

    // Where two documents differ, one line for each value.
    private static IEnumerable<string> Differences(JsonNode? expected, JsonNode? actual, string path)
    {
        if (JsonNode.DeepEquals(expected, actual)) return [];
        if (expected is JsonObject expectedObject && actual is JsonObject actualObject)
        {
            return expectedObject.Select(pair => pair.Key).Union(actualObject.Select(pair => pair.Key))
                .SelectMany(key => Differences(expectedObject[key], actualObject[key], $"{path}.{key}"));
        }

        if (expected is JsonArray expectedArray && actual is JsonArray actualArray && expectedArray.Count == actualArray.Count)
            return expectedArray.SelectMany((item, i) => Differences(item, actualArray[i], $"{path}[{i}]"));

        return [$"{path}: expected {expected?.ToJsonString() ?? "no value"}, was {actual?.ToJsonString() ?? "no value"}"];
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
