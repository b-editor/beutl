using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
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
        var copy = (NodeGraphDrawable)scene.FindById(Guid.Parse(result.Value!.ObjectId))!;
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

    // #6720: a document that names only some ports writes those and leaves the others as they are. Each port of a loop is
    // left out in turn, next to an edit of another value, in turn in a desired document and in a patch.
    [Test]
    public void Omitted_ports_keep_everything([Values] bool replay)
    {
        (Scene scene, ShaderLoopNode loop, _) = CreateLoopScene(replay, states: 2);
        using var session = new AgentToolkitTestSession(scene);
        Guid gain = Port(loop, "Gain").Id.Value;
        Guid state = Port(loop, "State 1").Id.Value;
        INodeMember[] ports = [.. loop.Items];
        for (int i = 0; i < ports.Length; i++)
        {
            string way = i % 2 == 0 ? "desired" : "patch";
            Guid changed = ports[i].Id.Value == gain ? state : gain;
            JsonObject expected = CoreSerializer.SerializeToJsonObject(GraphOf(scene));
            FindObject(expected, changed)["Setter"] = 100 + i;

            EditPorts(session, scene, loop, way, changed, 100 + i, ports[i].Id.Value);

            AssertGraph(scene, expected, $"{way}, without port {i}, {ports[i].Name.Value}");
        }

        CoreSerializer.StoreToUri(scene, scene.Uri!);
        AssertGraph(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!),
            CoreSerializer.SerializeToJsonObject(GraphOf(scene)), "reopened");
    }

    // A file from which another copy of the scene removed an input: a reload writes each port the file names to its own
    // place, and the one that it does not name goes (#6735).
    [Test]
    public void A_reload_without_a_removed_port_writes_the_others_in_place([Values] bool replay)
    {
        (Scene scene, ShaderLoopNode loop, _) = CreateLoopScene(replay, states: 2);
        using var session = new AgentToolkitTestSession(scene);
        INodeMember removed = Port(loop, "Gain");
        GraphNode boundary = loop.Group.Value.Input.Value!;
        Guid inside = boundary.Items.Single(port => port.Name.Value == removed.Name.Value).Id.Value;
        Guid changed = Port(loop, "State 1").Id.Value;
        JsonArray written = [];

        Reload(session, scene, file =>
        {
            RemoveById(FindObject(file, boundary.Id.Value)["Items"]!.AsArray(), inside);
            RemoveById(FindObject(file, loop.Id.Value)["Items"]!.AsArray(), removed.Id.Value);
            FindObject(file, changed)["Setter"] = 17;
            written = FindObject(file, loop.Id.Value)["Items"]!.DeepClone().AsArray();
        });

        JsonObject live = CoreSerializer.SerializeToJsonObject(loop);
        foreach (JsonObject entry in written.OfType<JsonObject>())
        {
            Assert.That(Differences(entry, FindObject(live, Guid.Parse(entry["Id"]!.GetValue<string>())), "$"),
                Is.Empty, $"{entry["Name"]}");
        }

        Assert.That(loop.Items, Does.Not.Contain(removed));
        AssertLinks(GraphOf(scene), "removed");
    }

    // The file names the ports of both boundaries, so taking a state out of one takes no other port, such as the input that is no state,
    // out of the other.
    [Test]
    public void A_reload_without_a_state_of_a_loop_keeps_its_other_inputs([Values] bool replay)
    {
        (Scene scene, ShaderLoopNode loop, _) = CreateLoopScene(replay, states: 3);
        using var session = new AgentToolkitTestSession(scene);
        INodeMember[] expected = [.. loop.Items.Where(port => port.Name.Value != "State 1")];

        Reload(session, scene, file =>
        {
            foreach (GraphNode node in new GraphNode[] { loop.Group.Value.Input.Value!, loop.Group.Value.Output.Value!, loop })
            {
                JsonArray items = FindObject(file, node.Id.Value)["Items"]!.AsArray();
                foreach (INodeMember port in node.Items.Where(port => port.Name.Value == "State 1"))
                    RemoveById(items, port.Id.Value);
            }
        });

        Assert.That(loop.Items, Is.EqualTo(expected).Using<INodeMember>(ReferenceEquals));
        Assert.That(loop.Group.Value.Input.Value!.Items.Select(port => port.Name.Value), Is.EqualTo(new[] { "Image", "State 2", "Gain" }));
        Assert.That(loop.Group.Value.Output.Value!.Items.Select(port => port.Name.Value), Is.EqualTo(new[] { "Image", "State 2" }));
    }

    [Test]
    public void A_port_of_a_layer_input_comes_and_goes()
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        var layer = new LayerInputNode();
        var target = new RandomSingleNode();
        graph.Nodes.Add(layer);
        graph.Nodes.Add(target);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        JsonObject before = CoreSerializer.SerializeToJsonObject(graph);
        Assert.That(layer.AddNodePort(target.Items.OfType<IInputPort>().First(), out Connection? link), Is.True);
        layer.Items.Single().Property!.SetValue(5f);
        JsonObject added = CoreSerializer.SerializeToJsonObject(graph);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        graph.Disconnect(link!);
        layer.Items.Clear();
        AssertGraph(scene, before, "removed by hand");
        using var session = new AgentToolkitTestSession(scene);

        Reload(session, scene, _ => { });
        AssertGraph(scene, added, "reload");
        Apply(session, scene, document => FindObject(document, layer.Id.Value)["Items"]!.AsArray().Clear());
        AssertGraph(scene, before, "removed by an agent");
    }

    // #6720: a value written to a loop that keeps its ports goes into the port that its entry names, by Id and Name, by Id,
    // by Name and $type or by Name, and every other port, every Id, value, animation and link stay. The loop has an input led
    // out with the name of one of its own, of its type in a Repeat and of another in a Replay, and the Image input and
    // output, which share a name and take no value. Whether the ports are linked rotates over the loops and the ways, so
    // that every port and way of naming it meets both.
    [Test]
    public void A_value_goes_into_the_port_an_entry_names([Values] bool replay, [Values("desired", "patch")] string way)
    {
        (Scene scene, ShaderLoopNode loop) = CreateNamedPortScene(replay, linked: replay != (way == "patch"));
        using var session = new AgentToolkitTestSession(scene);
        INodeMember own = loop is ShaderRepeatNode repeat ? repeat.Count : ((ShaderReplayNode)loop).StepsPerSecond;
        INodeMember led = loop.Items.First(port => port.Name.Value == own.Name.Value);
        INodeMember[] named = [own, led, Port(loop, "Gain"), Port(loop, "Image"), Port(loop, "Image", output: true)];
        int value = 100;
        foreach (string form in (string[])["Id and Name", "Id", "Name and $type", "Name"])
        {
            foreach (INodeMember port in named)
            {
                bool valued = port.Name.Value != "Image";
                // A patch by Id that writes no value leaves the document as it is.
                if (way == "patch" && form.StartsWith("Id") && !valued) continue;
                // A patch that names the input led out by its name, and in a Repeat by its $type, names the loop's own.
                INodeMember target = way == "patch" && port == led && (form == "Name" || (form == "Name and $type" && !replay)) ? own : port;
                string stage = $"by {form}, port {Array.IndexOf(named, port)}, {port.Name.Value}";
                var entry = new JsonObject();
                if (form.StartsWith("Id")) entry["Id"] = port.Id.Value.ToString();
                if (form.Contains("Name")) entry["Name"] = port.Name.Value;
                if (form.Contains("$type")) entry["$type"] = IdentityHelper.WriteDiscriminator(port.GetType());
                if (valued) entry["Setter"] = ++value;
                JsonObject before = CoreSerializer.SerializeToJsonObject(GraphOf(scene));
                JsonObject expected = before.DeepClone().AsObject();
                if (valued) SetValue(FindObject(expected, target.Id.Value), value);

                if (way == "patch")
                {
                    ApplyPatch(session, GraphPatch(scene, new JsonObject
                    {
                        ["Id"] = loop.Id.Value.ToString(),
                        ["Items"] = new JsonArray(entry),
                    }), stage);
                }
                else
                {
                    Apply(session, scene, document =>
                    {
                        JsonArray items = FindObject(document, loop.Id.Value)["Items"]!.AsArray();
                        JsonNode held = items.Single(item => item!["Id"]!.GetValue<string>() == port.Id.Value.ToString())!;
                        items[items.IndexOf(held)] = entry;
                    }, stage);
                }

                AssertGraph(scene, expected, stage);
                if (!valued) continue;
                Assert.That(session.History.Undo(), Is.True, stage);
                AssertGraph(scene, before, stage + ", undone");
                Assert.That(session.History.Redo(), Is.True, stage);
                AssertGraph(scene, expected, stage + ", redone");
            }
        }

        CoreSerializer.StoreToUri(scene, scene.Uri!);
        AssertGraph(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!),
            CoreSerializer.SerializeToJsonObject(GraphOf(scene)), "reopened");

        // An animated port keeps its animation, so a value written to it replaces the value alone.
        static void SetValue(JsonObject port, int value)
        {
            if (port["Setter"] is JsonObject animated) animated["Value"] = value;
            else port["Setter"] = value;
        }
    }

    [Test]
    public void A_reload_drops_the_animation_and_the_value_that_a_port_no_longer_has([Values] bool inGroup)
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        GraphModel owner = graph;
        if (inGroup)
        {
            var group = new GroupNode();
            graph.Nodes.Add(group);
            owner = group.Group.Value;
        }

        var number = new RandomSingleNode();
        var shape = new GeometryShapeNode();
        owner.Nodes.AddRange([number, shape]);
        var maximum = ((DefaultInputPort<float>)number.Maximum).GetProperty()!;
        var fill = ((DefaultInputPort<Beutl.Media.Brush?>)shape.Fill).GetProperty()!;
        maximum.SetValue(5f);
        fill.SetValue(null);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        JsonObject saved = CoreSerializer.SerializeToJsonObject(graph);

        maximum.Animation = new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float> { Value = { Value = 9f } } } };
        fill.SetValue(new Beutl.Media.SolidColorBrush());
        fill.Animation = new KeyFrameAnimation<Beutl.Media.Brush?>
        {
            KeyFrames = { new KeyFrame<Beutl.Media.Brush?> { Value = { Value = new Beutl.Media.SolidColorBrush() } } }
        };
        JsonObject edited = CoreSerializer.SerializeToJsonObject(graph);
        using var session = new AgentToolkitTestSession(scene);

        Reload(session, scene, _ => { });

        Assert.Multiple(() =>
        {
            Assert.That(maximum.Animation, Is.Null);
            Assert.That(maximum.GetValue(), Is.EqualTo(5f));
            Assert.That(fill.Animation, Is.Null);
            Assert.That(fill.GetValue(), Is.Null);
        });
        AssertGraph(scene, saved, "reload");
        Assert.That(session.History.Undo(), Is.True);
        AssertGraph(scene, edited, "undo");
    }

    [Test]
    public void A_reload_keeps_the_animation_of_a_port_in_a_locked_element()
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        var number = new RandomSingleNode();
        graph.Nodes.Add(number);
        var maximum = ((DefaultInputPort<float>)number.Maximum).GetProperty()!;
        maximum.SetValue(5f);
        scene.Children.Single().IsLocked.Value = true;
        CoreSerializer.StoreToUri(scene, scene.Uri!);

        var animation = new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float> { Value = { Value = 9f } } } };
        maximum.Animation = animation;
        using var session = new AgentToolkitTestSession(scene);

        Assert.That(() => Reload(session, scene, _ => { }), Throws.TypeOf<ReconcileException>());
        Assert.That(maximum.Animation, Is.SameAs(animation));
    }

    // An ordinary node still takes a value from a patch that names the port without an Id.
    [Test]
    public void A_patch_naming_a_port_of_an_ordinary_node_writes_it()
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        var node = new RandomSingleNode();
        graph.Nodes.Add(node);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        using var session = new AgentToolkitTestSession(scene);

        ApplyPatch(session, GraphPatch(scene, new JsonObject
        {
            ["Id"] = node.Id.Value.ToString(),
            ["Items"] = new JsonArray(new JsonObject { ["Name"] = "Maximum", ["Setter"] = 77 }),
        }));

        Assert.That(node.Maximum.Property!.GetValue(), Is.EqualTo(77));
    }

    // A new loop written with only its own port keeps the ports its constructor gives it. Its picture can then be linked,
    // and the saved scene keeps the link. A new loop in a file cannot be reloaded at all, as its inputs are refused for
    // their Setter (#6736).
    [TestCase(false, true, "patch")]
    [TestCase(false, false, "desired")]
    [TestCase(true, true, "desired")]
    [TestCase(true, false, "patch")]
    public void A_new_loop_written_with_its_own_port_keeps_its_ports(bool replay, bool typed, string way)
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        using var session = new AgentToolkitTestSession(scene);
        ShaderLoopNode fresh = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        INodeMember own = Port(fresh, replay ? "StepsPerSecond" : "Count");
        var port = new JsonObject { ["Name"] = own.Name.Value, ["Setter"] = 8 };
        if (typed) port["$type"] = IdentityHelper.WriteDiscriminator(own.GetType());
        // A patch cannot give the Ids of what it inserts.
        Guid? id = typed && way != "patch" ? Guid.NewGuid() : null;
        if (id is not null) port["Id"] = id.ToString();
        var node = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(fresh.GetType()),
            ["Items"] = new JsonArray(port),
        };

        if (way == "patch")
            ApplyPatch(session, GraphPatch(scene, node));
        else
            Apply(session, scene, document => FindObject(document, graph.Id.Value)["Nodes"]!.AsArray().Add(node));

        ShaderLoopNode loop = graph.Nodes.OfType<ShaderLoopNode>().Single();
        Assert.That(loop.Items.Select(item => (item.Name.Value, item.GetType())),
            Is.EqualTo(fresh.Items.Select(item => (item.Name.Value, item.GetType()))));
        INodeMember written = Port(loop, own.Name.Value);
        Assert.That(written.Property!.GetValue(), Is.EqualTo(8));
        if (id is not null) Assert.That(written.Id.Value, Is.EqualTo(id));

        var consumer = new ShaderImageNode();
        graph.Nodes.Add(consumer);
        graph.Connect(consumer.Like, loop.Items.OfType<IOutputPort>().First());
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        AssertGraph(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!),
            CoreSerializer.SerializeToJsonObject(graph), "reopened");
    }

    // A patch can write a port again as a new entry, whose Id no port has yet: the port of its name and type takes it,
    // though the loop's output has the name too.
    [Test]
    public void A_patch_writing_an_input_again_leaves_the_output_of_its_name([Values] bool replay)
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        graph.Nodes.Add(loop);
        var consumer = new ShaderImageNode();
        graph.Nodes.Add(consumer);
        graph.Connect(consumer.Like, loop.Items.OfType<IOutputPort>().First());
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        using var session = new AgentToolkitTestSession(scene);
        INodeMember input = Port(loop, "Image");
        Guid old = input.Id.Value;
        Guid output = Port(loop, "Image", output: true).Id.Value;

        ApplyPatch(session, GraphPatch(scene, new JsonObject
        {
            ["Id"] = loop.Id.Value.ToString(),
            ["Items"] = new JsonArray(
                new JsonObject { ["Id"] = old.ToString(), ["$delete"] = true },
                new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(input.GetType()), ["Name"] = "Image" }),
        }));

        Assert.That(Port(loop, "Image").Id.Value, Is.Not.EqualTo(old));
        Assert.That(Port(loop, "Image", output: true).Id.Value, Is.EqualTo(output));
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        AssertGraph(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!),
            CoreSerializer.SerializeToJsonObject(graph), "reopened");
    }

    // #6735: a port that is taken out of the boundary of a group, inside alone or outside as well, goes with its links, and the
    // others keep their Ids, values and links. It comes back with an undo.
    [Test]
    public void A_removed_port_of_a_group_is_gone_inside_and_outside(
        [Values(typeof(GroupNode), typeof(ShaderRepeatNode), typeof(ShaderReplayNode))] Type type, [Values] bool output,
        [Values("desired", "patch", "reload")] string way)
    {
        // An agent can name the port on the outside as well.
        bool alsoOutside = way == "reload" || output == (way == "patch");
        (Scene scene, GroupNode group) = CreateGroupScene(type);
        using var session = new AgentToolkitTestSession(scene);
        GraphNode boundary = output ? group.Group.Value.Output.Value! : group.Group.Value.Input.Value!;
        INodeMember inside = boundary.Items.Single(port => port.Name.Value == "B"), outside = Port(group, "B", output);
        // The way out of a state goes with the state.
        GraphNode? otherBoundary = group is not ShaderLoopNode ? null : output ? group.Group.Value.Input.Value : group.Group.Value.Output.Value;
        INodeMember? partner = otherBoundary?.Items.Single(port => port.Name.Value == "B");
        JsonObject before = CoreSerializer.SerializeToJsonObject(GraphOf(scene));
        JsonObject expected = JsonNode.Parse(before.ToJsonString())!.AsObject();
        RemovePort(expected, removesLinks: true);

        void RemovePort(JsonObject document, bool removesLinks)
        {
            RemoveById(FindObject(document, boundary.Id.Value)["Items"]!.AsArray(), inside.Id.Value);
            if (!removesLinks && !alsoOutside) return;
            RemoveById(FindObject(document, group.Id.Value)["Items"]!.AsArray(), outside.Id.Value);
            if (!removesLinks) return;
            RemoveLinks(document, inside.Id.Value);
            RemoveLinks(document, outside.Id.Value);
            if (partner is null) return;
            INodeMember outerPartner = Port(group, "B", !output);
            RemoveById(FindObject(document, otherBoundary!.Id.Value)["Items"]!.AsArray(), partner.Id.Value);
            RemoveById(FindObject(document, group.Id.Value)["Items"]!.AsArray(), outerPartner.Id.Value);
            RemoveLinks(document, partner.Id.Value);
            RemoveLinks(document, outerPartner.Id.Value);
        }

        if (way == "patch")
        {
            JsonObject Deleted(INodeMember port) => new() { ["Id"] = port.Id.Value.ToString(), ["$delete"] = true };
            var node = new JsonObject
            {
                ["Id"] = group.Id.Value.ToString(),
                ["node-tree"] = new JsonObject
                {
                    ["Nodes"] = new JsonArray(new JsonObject { ["Id"] = boundary.Id.Value.ToString(), ["Items"] = new JsonArray(Deleted(inside)) }),
                },
            };
            if (alsoOutside) node["Items"] = new JsonArray(Deleted(outside));
            ApplyPatch(session, GraphPatch(scene, node));
        }
        else if (way == "desired")
        {
            Apply(session, scene, document => RemovePort(document, removesLinks: false));
        }
        else
        {
            // Another copy of Beutl saves neither the port nor its links.
            Reload(session, scene, file => RemovePort(file, removesLinks: true));
        }

        AssertGraph(scene, expected, way);
        Assert.That(session.History.Undo(), Is.True);
        // The next evaluation says again that the links that came back are connected.
        foreach (Connection link in GraphOf(scene).EnumerateGraphs().SelectMany(graph => graph.AllConnections))
            link.Status.Value = ConnectionStatus.Connected;
        AssertGraph(scene, before, "undo");
        Assert.That(session.History.Redo(), Is.True);
        AssertGraph(scene, expected, "redo");
    }

    [Test]
    public void A_link_that_moves_off_a_removed_port_stays()
    {
        (Scene scene, GroupNode group) = CreateGroupScene(typeof(GroupNode));
        using var session = new AgentToolkitTestSession(scene);
        INodeMember removed = Port(group, "B", output: true), kept = Port(group, "C", output: true);
        GraphNode boundary = group.Group.Value.Output.Value!;
        Connection link = ((IOutputPort)removed).Connections.Single().Value!;
        string id = link.Id.Value.ToString();
        INodeMember target = (INodeMember)link.Input.Value.Value!;

        Apply(session, scene, document =>
        {
            RemoveById(FindObject(document, boundary.Id.Value)["Items"]!.AsArray(), boundary.Items.Single(port => port.Name.Value == "B").Id.Value);
            FindObject(document, link.Id.Value)["Output"] = kept.Id.Value.ToString();
            FindObject(document, kept.Id.Value)["Connections"]!.AsArray().Add(id);
        });

        Assert.That(group.Items, Does.Not.Contain(removed));
        Assert.That(((IInputPort)target).Connection.Value.Value?.Output.Value.Value, Is.SameAs(kept));
        Assert.That(((IOutputPort)kept).Connections, Has.Count.EqualTo(2));
        AssertLinks(GraphOf(scene), "moved");
    }

    // #6736: another copy of Beutl adds a port to the boundary of a group, with a value or an animation, and this one reads the file.
    [Test]
    public void A_reload_brings_a_new_port_of_a_group(
        [Values(typeof(GroupNode), typeof(ShaderRepeatNode), typeof(ShaderReplayNode))] Type type, [Values] bool output, [Values] bool animated)
    {
        (Scene scene, GroupNode group) = CreateGroupScene(type);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject before = CoreSerializer.SerializeToJsonObject(GraphOf(scene));
        // As the other copy has it.
        var other = (GraphModel)CoreSerializer.DeserializeFromJsonObject(JsonNode.Parse(before.ToJsonString())!.AsObject(), typeof(GraphModel));
        var otherGroup = (GroupNode)other.Nodes.Single(node => node.Id.Value == group.Id.Value);
        INodeMember added = output
            ? new GroupOutput.GroupOutputPort<float> { Name = { Value = "D" } }
            : new GroupInput.GroupInputPort<float> { Name = { Value = "D" } };
        // An undo puts a port back between others.
        (output ? (GraphNode)otherGroup.Group.Value.Output.Value! : otherGroup.Group.Value.Input.Value!).Items.Insert(1, added);
        if (!output)
        {
            NodePropertyAdapter<float> value = ((DefaultInputPort<float>)Port(otherGroup, "D")).GetProperty()!;
            value.SetValue(43);
            if (animated)
            {
                value.Animation = new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float> { Value = { Value = 12 }, KeyTime = { Value = default } } } };
            }
        }

        JsonObject expected = CoreSerializer.SerializeToJsonObject(other);
        Reload(session, scene, file => FindObject(file, other.Id.Value).ReplaceWith(expected.DeepClone()));

        AssertGraph(scene, expected, "reload");
        Assert.That(session.History.Undo(), Is.True);
        AssertGraph(scene, before, "undo");
    }

    // #6252: the type of an input comes from an extension that is not loaded.
    [Test]
    public void An_input_of_a_missing_type_stays_through_edits_and_reloads([Values(typeof(GroupNode), typeof(ShaderRepeatNode))] Type type)
    {
        (Scene made, GroupNode group) = CreateGroupScene(type);
        string path = made.Children.Single().Uri!.LocalPath;
        JsonObject file = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        foreach (INodeMember port in new[] { Port(group, "B"), group.Group.Value.Input.Value!.Items.Single(port => port.Name.Value == "B") })
        {
            JsonObject entry = FindObject(file, port.Id.Value);
            entry["$type"] = "[Missing.Extension]" + entry["$type"]!.GetValue<string>();
        }

        File.WriteAllText(path, file.ToJsonString());
        var scene = CoreSerializer.RestoreFromUri<Scene>(made.Uri!);
        var project = new Project();
        project.Items.Add(scene);
        ((IModifiableHierarchical)new BeutlApplication()).AddChild(project);
        using var session = new AgentToolkitTestSession(scene);
        string before = CoreSerializer.SerializeToJsonString(GraphOf(scene));
        Assert.That(before, Does.Contain("[Missing.Extension]"));

        JsonObject document = session.Documents.Read(scene);
        FindObject(document, scene.Children.Single().Id.Value)[nameof(CoreObject.Name)] = "Renamed";
        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(CoreSerializer.SerializeToJsonString(GraphOf(scene)), Is.EqualTo(before));

        Reload(session, scene, changed => FindObject(changed, group.Id.Value)["Position"] = "12,34");
        Assert.That(GraphOf(scene).Nodes.Single(node => node.Id.Value == group.Id.Value).Position.Value, Is.EqualTo((12d, 34d)));
        GraphOf(scene).Nodes.Single(node => node.Id.Value == group.Id.Value).Position.Value = group.Position.Value;
        Assert.That(CoreSerializer.SerializeToJsonString(GraphOf(scene)), Is.EqualTo(before));

        // A patch names only the ports that it changes.
        var patch = new JsonObject
        {
            ["Id"] = group.Id.Value.ToString(),
            ["Items"] = new JsonArray([.. GraphOf(scene).Nodes.Single(node => node.Id.Value == group.Id.Value).Items
                .Select(port => (JsonNode)new JsonObject { ["Id"] = port.Id.Value.ToString(), ["Name"] = port.Name.Value })]),
        };
        result = session.CreateEditTools().ApplyEdit(patch: GraphPatch(scene, patch), schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(CoreSerializer.SerializeToJsonString(GraphOf(scene)), Is.EqualTo(before));

        // Another copy of the project removes it.
        Reload(session, scene, changed => ((JsonArray)FindObject(changed, group.Id.Value)["Items"]!).RemoveAll(IsMissing));
        Reload(session, scene, changed => ((JsonArray)FindObject(changed, group.Group.Value.Input.Value!.Id.Value)["Items"]!).RemoveAll(IsMissing));
        Assert.That(CoreSerializer.SerializeToJsonString(GraphOf(scene)), Does.Not.Contain("[Missing.Extension]"));

        static bool IsMissing(JsonNode? port) => port!["$type"]!.GetValue<string>().StartsWith("[Missing.Extension]", StringComparison.Ordinal);
    }

    [Test]
    public void Duplicate_object_copies_a_group_with_ports(
        [Values(typeof(GroupNode), typeof(ShaderRepeatNode), typeof(ShaderReplayNode))] Type type)
    {
        (Scene scene, _) = CreateGroupScene(type);
        var drawable = (NodeGraphDrawable)GraphOf(scene).HierarchicalParent!;
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<DuplicateObjectResponse> result = session.CreateEditTools().DuplicateObject(drawable.Id.Value.ToString());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        var copy = (NodeGraphDrawable)scene.FindById(Guid.Parse(result.Value!.ObjectId))!;
        JsonObject original = CoreSerializer.SerializeToJsonObject(drawable.Model.Value!), copied = CoreSerializer.SerializeToJsonObject(copy.Model.Value!);
        Assert.That(Values(copied), Is.EqualTo(Values(original)));
        AssertLinks(copy.Model.Value!, "duplicate");

        static string[] Values(JsonNode? node) => node switch
        {
            JsonObject obj => [.. obj.SelectMany(member => member.Key is "Setter" or "Name" ? [$"{member.Key}={member.Value?.ToJsonString()}"] : Values(member.Value))],
            JsonArray array => [.. array.SelectMany(Values)],
            _ => [],
        };
    }

    // A scene with an empty node graph in its element, hung from an application as in the editor: a group node follows a
    // replaced boundary node only then.
    private static (Scene Scene, GraphModel Graph) CreateGraphScene()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, default, scene.Duration.Value);
        var drawable = new NodeGraphDrawable();
        element.AddObject(drawable);
        var project = new Project();
        project.Items.Add(scene);
        ((IModifiableHierarchical)new BeutlApplication()).AddChild(project);
        return (scene, drawable.Model.Value!);
    }

    // A loop with an input Gain led out, and one with the name of one of its own: Count in a Repeat, of its type, and
    // StepsPerSecond in a Replay, of float where its own is double. The own port of that name is animated. Linked, every
    // input has a link in and the picture one out.
    private static (Scene Scene, ShaderLoopNode Loop) CreateNamedPortScene(bool replay, bool linked)
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        graph.Nodes.Add(loop);
        GroupInput input = loop.Group.Value.Input.Value!;
        input.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "Gain" } });
        input.Items.Add(replay
            ? (INodeMember)new GroupInput.GroupInputPort<float> { Name = { Value = "StepsPerSecond" } }
            : new GroupInput.GroupInputPort<int> { Name = { Value = "Count" } });
        if (loop is ShaderRepeatNode repeat) Animate((DefaultInputPort<int>)repeat.Count, 2);
        else Animate((DefaultInputPort<double>)((ShaderReplayNode)loop).StepsPerSecond, 12.0);
        if (linked)
        {
            var picture = new ShaderImageNode();
            var number = new RandomSingleNode();
            var consumer = new ShaderImageNode();
            graph.Nodes.Add(picture);
            graph.Nodes.Add(number);
            graph.Nodes.Add(consumer);
            foreach (IInputPort port in loop.Items.OfType<IInputPort>())
                graph.Connect(port, port.Name.Value == "Image" ? picture.Output : number.Value);
            graph.Connect(consumer.Like, loop.Items.OfType<IOutputPort>().First());
        }

        CoreSerializer.StoreToUri(scene, scene.Uri!);
        return (scene, loop);

        static void Animate<T>(DefaultInputPort<T> port, T value)
        {
            var animation = new KeyFrameAnimation<T>();
            animation.KeyFrames.Add(new KeyFrame<T> { Value = { Value = value }, KeyTime = { Value = default } });
            port.GetProperty()!.Animation = animation;
        }
    }

    // A group with the inputs and the outputs A, B and C, each with a link inside and outside. The inputs hold 40, 41 and 42.
    private static (Scene Scene, GroupNode Group) CreateGroupScene(Type type)
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        var group = (GroupNode)Activator.CreateInstance(type)!;
        graph.Nodes.Add(group);
        GraphGroup inner = group.Group.Value;
        if (inner.Input.Value is null) inner.Nodes.Add(new GroupInput());
        if (inner.Output.Value is null) inner.Nodes.Add(new GroupOutput());
        int value = 40;
        foreach (string name in (string[])["A", "B", "C"])
        {
            var input = new GroupInput.GroupInputPort<float> { Name = { Value = name } };
            var output = new GroupOutput.GroupOutputPort<float> { Name = { Value = name } };
            inner.Input.Value!.Items.Add(input);
            inner.Output.Value!.Items.Add(output);
            inner.Connect(output, input);
            input.Name.Value = output.Name.Value = name;
            ((DefaultInputPort<float>)Port(group, name)).GetProperty()!.SetValue(value++);
            var source = new RandomSingleNode();
            var target = new RandomSingleNode();
            graph.Nodes.Add(source);
            graph.Nodes.Add(target);
            graph.Connect((IInputPort)Port(group, name), source.Value);
            graph.Connect(target.Items.OfType<IInputPort>().First(), (IOutputPort)Port(group, name, output: true));
        }

        CoreSerializer.StoreToUri(scene, scene.Uri!);
        return (scene, group);
    }

    // Takes the links of a port out of a document, with what the ports at their other ends say of them.
    private static void RemoveLinks(JsonNode? node, Guid port)
    {
        JsonObject document = node!.AsObject();
        while (FindLink(document) is { } link)
        {
            string id = link["Id"]!.GetValue<string>();
            ((JsonArray)link.Parent!).Remove(link);
            Forget(document, id);
        }

        JsonObject? FindLink(JsonNode? within) => within switch
        {
            JsonObject obj when obj[nameof(GraphModel.AllConnections)] is JsonArray links
                                && links.OfType<JsonObject>().FirstOrDefault(link => link["Input"]?.ToString() == port.ToString()
                                                                                     || link["Output"]?.ToString() == port.ToString()) is { } found => found,
            JsonObject obj => obj.Select(member => FindLink(member.Value)).FirstOrDefault(found => found is not null),
            JsonArray array => array.Select(FindLink).FirstOrDefault(found => found is not null),
            _ => null,
        };

        static void Forget(JsonNode? within, string id)
        {
            if (within is JsonObject obj)
            {
                foreach ((string key, JsonNode? member) in obj.ToArray())
                {
                    if (key == "Connection" && member?.ToString() == id) obj[key] = Guid.Empty.ToString();
                    else Forget(member, id);
                }
            }
            else if (within is JsonArray array)
            {
                foreach (JsonNode? item in array.ToArray())
                {
                    if (item is JsonValue && item.ToString() == id) array.Remove(item);
                    else Forget(item, id);
                }
            }
        }
    }

    // Changes the value of one port and, when omitted is given, leaves that port out of the node's Items: in the desired
    // document, in a patch, or in the file the scene then reads again.
    private static void EditPorts(AgentToolkitTestSession session, Scene scene, GroupNode node, string way,
        Guid changed, int value, Guid? omitted = null)
    {
        void Change(JsonObject document)
        {
            if (omitted is { } id) RemoveById(FindObject(document, node.Id.Value)["Items"]!.AsArray(), id);
            FindObject(document, changed)["Setter"] = value;
        }

        if (way == "desired")
        {
            Apply(session, scene, Change);
        }
        else if (way == "reload")
        {
            Reload(session, scene, Change);
        }
        else
        {
            var entries = new JsonArray(new JsonObject { ["Id"] = changed.ToString(), ["Setter"] = value });
            if (omitted is { } id) entries.Add(new JsonObject { ["Id"] = id.ToString(), ["$delete"] = true });
            ApplyPatch(session, GraphPatch(scene, new JsonObject { ["Id"] = node.Id.Value.ToString(), ["Items"] = entries }));
        }
    }

    private static void Apply(AgentToolkitTestSession session, Scene scene, Action<JsonObject> change, string stage = "")
    {
        JsonObject document = session.Documents.Read(scene);
        change(document);
        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, $"{stage} {result.Error?.Message}");
    }

    private static void ApplyPatch(AgentToolkitTestSession session, JsonObject patch, string stage = "")
    {
        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, $"{stage} {result.Error?.Message}");
    }

    // Another program changes the element file, and the open scene reads it again.
    private static void Reload(AgentToolkitTestSession session, Scene scene, Action<JsonObject> change)
    {
        string path = scene.Children.Single().Uri!.LocalPath;
        JsonObject file = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        change(file);
        File.WriteAllText(path, file.ToJsonString());
        SceneReload.FromDisk(session, scene.Uri!);
    }

    // A patch of one node of the graph in the scene's element: a new one, or one named by its Id.
    private static JsonObject GraphPatch(Scene scene, JsonObject node)
    {
        Element element = scene.Children.Single();
        return new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["Id"] = element.Id.Value.ToString(),
                ["Objects"] = new JsonArray(new JsonObject
                {
                    ["Id"] = element.Objects.Single(item => item is NodeGraphDrawable).Id.Value.ToString(),
                    ["Model"] = new JsonObject { ["Nodes"] = new JsonArray(node) },
                }),
            }),
        };
    }

    private static void RemoveById(JsonArray items, Guid id)
        => items.Remove(items.Single(item => item!["Id"]!.GetValue<string>() == id.ToString()));

    // The port of a node with name, on the given side.
    private static INodeMember Port(GraphNode node, string name, bool output = false)
        => node.Items.Single(port => port.Name.Value == name && port is IOutputPort == output);

    // A scene whose element holds a graph with a loop, inside a node group when nested. A picture is linked into the loop's
    // first state and its first way out into another node. The further states, the loop's own port and, with a parameter,
    // one more input hold values that are not their defaults.
    private static (Scene Scene, ShaderLoopNode Loop, ShaderImageNode Source) CreateLoopScene(
        bool replay, int states, bool nested = false, bool parameter = true)
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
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
