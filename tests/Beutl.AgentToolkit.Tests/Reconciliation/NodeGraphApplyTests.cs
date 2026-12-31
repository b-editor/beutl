using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Graphics;
using Beutl.Graphics.Shaders;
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

    // #6720: a document that names only some ports writes those and leaves the others as they are, wherever they stand.
    // An input, an output and the loop's own port are left out one at a time, next to an edit of another value, in turn in
    // a desired document and in a patch.
    [Test]
    public void Omitted_ports_keep_everything([Values("repeat", "replay", "group")] string kind)
    {
        (Scene scene, GroupNode node) = CreatePortScene(kind);
        using var session = new AgentToolkitTestSession(scene);
        Guid gain = Port(node, "Gain").Id.Value;
        (string Name, bool Output)[] omitted = kind == "group"
            ? [("Size", false), ("Amount", true), ("Image", true)]
            : [(kind == "repeat" ? "Count" : "StepsPerSecond", false), ("State 1", false), ("State 1", true)];
        for (int i = 0; i < omitted.Length; i++)
        {
            string way = (i + (kind == "replay" ? 1 : 0)) % 2 == 0 ? "desired" : "patch";
            Guid id = Port(node, omitted[i].Name, omitted[i].Output).Id.Value;
            JsonObject expected = CoreSerializer.SerializeToJsonObject(GraphOf(scene));
            FindObject(expected, gain)["Setter"] = 17 + i;

            EditPorts(session, scene, node, way, gain, 17 + i, id);

            AssertGraph(scene, expected, $"{kind}, {way}, without {omitted[i]}");
        }

        CoreSerializer.StoreToUri(scene, scene.Uri!);
        AssertGraph(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!),
            CoreSerializer.SerializeToJsonObject(GraphOf(scene)), "reopened");
    }

    // A file from which another copy of the scene removed a port: a reload writes each port the file names to its own
    // place, and none into the one that is left, as a reload does not make a boundary smaller.
    [Test]
    public void A_reload_without_a_removed_port_writes_the_others_in_place([Values("repeat", "replay", "group")] string kind)
    {
        (Scene scene, GroupNode node) = CreatePortScene(kind);
        using var session = new AgentToolkitTestSession(scene);
        INodeMember removed = kind == "group" ? Port(node, "Amount", output: true) : Port(node, "Gain");
        GraphNode boundary = kind == "group" ? node.Group.Value.Output.Value! : node.Group.Value.Input.Value!;
        Guid inside = boundary.Items.Single(port => port.Name.Value == removed.Name.Value).Id.Value;
        Guid changed = Port(node, kind == "group" ? "Size" : "State 1").Id.Value;
        JsonObject kept = CoreSerializer.SerializeToJsonObject(removed);
        JsonArray written = [];

        Reload(session, scene, file =>
        {
            RemoveById(FindObject(file, boundary.Id.Value)["Items"]!.AsArray(), inside);
            RemoveById(FindObject(file, node.Id.Value)["Items"]!.AsArray(), removed.Id.Value);
            FindObject(file, changed)["Setter"] = 17;
            written = FindObject(file, node.Id.Value)["Items"]!.DeepClone().AsArray();
        });

        JsonObject live = CoreSerializer.SerializeToJsonObject(node);
        foreach (JsonObject entry in written.OfType<JsonObject>())
        {
            Assert.That(Differences(entry, FindObject(live, Guid.Parse(entry["Id"]!.GetValue<string>())), "$"),
                Is.Empty, $"{kind}: {entry["Name"]}");
        }

        if (node.Items.Contains(removed))
            Assert.That(Differences(kept, CoreSerializer.SerializeToJsonObject(removed), "$"), Is.Empty, kind);
        AssertLinks(GraphOf(scene), kind);
    }

    // The loop's own port and an input led out from inside can share a name. Each keeps its own value and animation when
    // the saved scene is opened, through an edit of another value, and through an edit that leaves the own port out.
    [TestCase(false, true, "desired")]
    [TestCase(false, false, "patch")]
    [TestCase(false, true, "reload")]
    [TestCase(true, false, "desired")]
    [TestCase(true, true, "patch")]
    [TestCase(true, false, "reload")]
    public void A_mirrored_input_named_like_a_port_of_the_loop_stays_apart(bool replay, bool animateOwn, string way)
    {
        (Scene scene, ShaderLoopNode loop) = CreateSameNameScene(replay, animateOwn);
        JsonObject saved = CoreSerializer.SerializeToJsonObject(GraphOf(scene));
        AssertGraph(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!), saved, "opened");

        using var session = new AgentToolkitTestSession(scene);
        Guid gain = Port(loop, "Gain").Id.Value;
        Guid own = loop is ShaderRepeatNode repeat ? repeat.Count.Id.Value : ((ShaderReplayNode)loop).StepsPerSecond.Id.Value;
        JsonObject expected = saved.DeepClone().AsObject();
        FindObject(expected, gain)["Setter"] = 17;
        EditPorts(session, scene, loop, way, gain, 17);
        AssertGraph(scene, expected, "edit");

        // A file cannot leave a port out of Items alone: it is read whole, as a new node.
        if (way != "reload")
        {
            FindObject(expected, gain)["Setter"] = 23;
            EditPorts(session, scene, loop, way, gain, 23, own);
            AssertGraph(scene, expected, "without the own port");
        }

        CoreSerializer.StoreToUri(scene, scene.Uri!);
        AssertGraph(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!), expected, "reopened");
    }

    // A new loop is written with one of its ports, found by name, and keeps the ports its constructor gives it. Its
    // picture can then be linked, and the saved scene keeps the link. Every pair of the four parameters is met. A new loop
    // in a file cannot be reloaded at all, as its inputs are refused for their Setter.
    [TestCase(false, "own", true, "patch")]
    [TestCase(true, "own", false, "desired")]
    [TestCase(true, "input", true, "desired")]
    [TestCase(false, "input", false, "patch")]
    [TestCase(false, "output", true, "desired")]
    [TestCase(true, "output", false, "patch")]
    public void A_new_loop_written_with_one_port_keeps_its_ports(bool replay, string entry, bool typed, string way)
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        using var session = new AgentToolkitTestSession(scene);
        ShaderLoopNode fresh = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        INodeMember named = entry switch
        {
            "own" => Port(fresh, replay ? "StepsPerSecond" : "Count"),
            "input" => Port(fresh, "Image"),
            _ => Port(fresh, "Image", output: true),
        };
        var port = new JsonObject { ["Name"] = named.Name.Value };
        if (typed) port["$type"] = IdentityHelper.WriteDiscriminator(named.GetType());
        if (entry == "own") port["Setter"] = 8;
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
        if (entry == "own") Assert.That(Port(loop, named.Name.Value).Property!.GetValue(), Is.EqualTo(8));
        if (id is not null) Assert.That(loop.Items.Single(item => item.Id.Value == id).GetType(), Is.EqualTo(named.GetType()));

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

    // As CreateLoopScene with two states, or a node group with inputs and outputs of its own, each holding a value of its
    // own.
    private static (Scene Scene, GroupNode Node) CreatePortScene(string kind)
    {
        if (kind != "group")
        {
            (Scene loopScene, ShaderLoopNode loop, _) = CreateLoopScene(kind == "replay", states: 2);
            return (loopScene, loop);
        }

        (Scene scene, GraphModel graph) = CreateGraphScene();
        var group = new GroupNode();
        graph.Nodes.Add(group);
        var output = new GroupOutput();
        var input = new GroupInput();
        group.Group.Value.Nodes.Add(output);
        group.Group.Value.Nodes.Add(input);
        output.Items.Add(new GroupOutput.GroupOutputPort<ShaderGraphValue<ShaderImage>> { Name = { Value = "Image" } });
        output.Items.Add(new GroupOutput.GroupOutputPort<float> { Name = { Value = "Amount" } });
        input.Items.Add(new GroupInput.GroupInputPort<ShaderGraphValue<ShaderImage>> { Name = { Value = "Image" } });
        input.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "Size" } });
        input.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "Gain" } });
        float value = 41;
        foreach (DefaultInputPort<float> port in group.Items.OfType<DefaultInputPort<float>>())
            port.GetProperty()!.SetValue(value++);
        var source = new ShaderImageNode();
        var consumer = new ShaderImageNode();
        graph.Nodes.Add(source);
        graph.Nodes.Add(consumer);
        graph.Connect(group.Items.OfType<IInputPort>().First(), source.Output);
        graph.Connect(consumer.Like, group.Items.OfType<IOutputPort>().First());
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        return (scene, group);
    }

    // A loop whose inner ports led out are named like its own: Count of a Repeat, Time and StepsPerSecond of a Replay.
    // The own port or the input of that name has an animation, and every input a value of its own.
    private static (Scene Scene, ShaderLoopNode Loop) CreateSameNameScene(bool replay, bool animateOwn)
    {
        (Scene scene, GraphModel graph) = CreateGraphScene();
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        graph.Nodes.Add(loop);
        GroupInput input = loop.Group.Value.Input.Value!;
        input.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "Gain" } });
        if (replay)
        {
            input.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "Time" } });
            input.Items.Add(new GroupInput.GroupInputPort<double> { Name = { Value = "StepsPerSecond" } });
        }
        else
        {
            input.Items.Add(new GroupInput.GroupInputPort<int> { Name = { Value = "Count" } });
        }

        foreach (DefaultInputPort<float> port in loop.Items.OfType<DefaultInputPort<float>>())
            port.GetProperty()!.SetValue(port.Name.Value == "Time" ? 1.5f : 42);
        if (loop is ShaderRepeatNode repeat)
        {
            repeat.Count.Property!.SetValue(3);
            var mirrored = loop.Items.OfType<DefaultInputPort<int>>().First();
            mirrored.GetProperty()!.SetValue(11);
            Animate(animateOwn ? (DefaultInputPort<int>)repeat.Count : mirrored, 2);
        }
        else
        {
            var steps = (DefaultInputPort<double>)((ShaderReplayNode)loop).StepsPerSecond;
            steps.GetProperty()!.SetValue(30);
            var mirrored = loop.Items.OfType<DefaultInputPort<double>>().First();
            mirrored.GetProperty()!.SetValue(24);
            Animate(animateOwn ? steps : mirrored, 12.0);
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

    private static void Apply(AgentToolkitTestSession session, Scene scene, Action<JsonObject> change)
    {
        JsonObject document = session.Documents.Read(scene);
        change(document);
        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
    }

    private static void ApplyPatch(AgentToolkitTestSession session, JsonObject patch)
    {
        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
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
