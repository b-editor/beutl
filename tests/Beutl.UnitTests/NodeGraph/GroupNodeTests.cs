using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Transformation;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public class GroupNodeTests
{
    [Test]
    public void RemovingAPortAfterTheFirstStopsMirroringIt([Values] bool outputSide)
    {
        GroupNode group = CreateAttachedGroup();
        GraphNode ioNode = outputSide ? new GroupOutput() : new GroupInput();
        group.Group.Value.Nodes.Add(ioNode);
        string prefix = outputSide ? "Out" : "In";
        INodeMember[] ports = [.. Enumerable.Range(0, 3).Select(i => CreatePort(outputSide, $"{prefix}{i}"))];
        foreach (INodeMember port in ports)
            ioNode.Items.Add(port);
        INodeMember mirror = group.Items[2];

        ioNode.Items.RemoveAt(2);
        ports[2].Name.Value = "Renamed";

        Assert.That(mirror.Name.Value, Is.EqualTo($"{prefix}2"));
    }

    [Test]
    public void ClearingPortsWithResetRemovesMirrorsAndSubscriptions([Values] bool outputSide)
    {
        GroupNode group = CreateGroupWithPorts(2, 2, out GroupOutput output, out GroupInput input);
        var ports = (CoreList<INodeMember>)(outputSide ? output.Items : input.Items).Value;
        ports.ResetBehavior = ResetBehavior.Reset;
        INodeMember[] oldPorts = [.. ports];
        INodeMember[] oldMirrors = [.. group.Items.Skip(outputSide ? 0 : output.Items.Count).Take(ports.Count)];
        INodeMember[] oppositeMirrors = [.. group.Items.Except(oldMirrors)];

        ports.Clear();

        AssertMirrors(group, output, input);
        Assert.That(group.Items, Is.EqualTo(oppositeMirrors));
        AssertStopsMirroring(oldPorts, oldMirrors);

        ports.Add(CreatePort(outputSide, "AddedAfterClear"));
        AssertMirrors(group, output, input);
        ports.RemoveAt(0);
        Assert.That(group.Items, Is.EqualTo(oppositeMirrors));
    }

    [Test]
    public void ReplacingPortsWithResetRebuildsMirrorsAndSubscriptions(
        [Values] bool outputSide, [Values(0, 2)] int oldCount, [Values(0, 1, 2, 5)] int newCount)
    {
        GroupNode group = CreateGroupWithPorts(outputSide ? oldCount : 2, outputSide ? 2 : oldCount,
            out GroupOutput output, out GroupInput input);
        var ports = (CoreList<INodeMember>)(outputSide ? output.Items : input.Items).Value;
        ports.ResetBehavior = ResetBehavior.Reset;
        INodeMember[] oldPorts = [.. ports];
        INodeMember[] oldMirrors = [.. group.Items.Skip(outputSide ? 0 : output.Items.Count).Take(ports.Count)];
        INodeMember[] oppositeMirrors = [.. group.Items.Except(oldMirrors)];
        INodeMember[] newPorts = [.. Enumerable.Range(0, newCount).Select(i => CreatePort(outputSide, $"New{i}"))];

        ports.Replace(newPorts);

        AssertMirrors(group, output, input);
        Assert.That(group.Items.Where(oppositeMirrors.Contains), Is.EqualTo(oppositeMirrors));
        AssertStopsMirroring(oldPorts, oldMirrors);

        foreach (INodeMember port in newPorts)
        {
            port.Name.Value += "Renamed";
            ((NodeMember)port).Display.Value = new DisplayAttribute { Name = port.Name.Value };
        }
        AssertMirrors(group, output, input);

        INodeMember[] newMirrors = [.. group.Items.Except(oppositeMirrors)];
        ports.Clear();
        Assert.That(group.Items, Is.EqualTo(oppositeMirrors));
        AssertStopsMirroring(newPorts, newMirrors);
    }

    [Test]
    public void EditingInputPortsAfterAnOutputResetKeepsBothSidesInOrder()
    {
        GroupNode group = CreateGroupWithPorts(2, 2, out GroupOutput output, out GroupInput input);
        ((CoreList<INodeMember>)output.Items.Value).ResetBehavior = ResetBehavior.Reset;
        ((CoreList<INodeMember>)input.Items.Value).ResetBehavior = ResetBehavior.Reset;
        INodeMember survivingInputMirror = group.Items[3];

        output.Items.Clear();
        input.Items.RemoveAt(0);

        Assert.That(group.Items, Is.EqualTo(new[] { survivingInputMirror }));
        AssertMirrors(group, output, input);

        output.Items.Add(CreatePort(true, "NewOutput"));
        ((CoreList<INodeMember>)input.Items.Value).Replace([CreatePort(false, "NewInput")]);
        AssertMirrors(group, output, input);

        ((CoreList<INodeMember>)output.Items.Value).Replace([CreatePort(true, "Out0"), CreatePort(true, "Out1")]);
        input.Items.Add(CreatePort(false, "AddedInput"));
        input.Items.RemoveAt(0);
        AssertMirrors(group, output, input);
    }

    [Test]
    public void RemovingAnotherPortAfterUndoKeepsMirrorsInSync([Values] bool outputSide)
    {
        GroupNode group = CreateGroupWithPorts(2, 2, out GroupOutput output, out GroupInput input);
        GraphNode owner = outputSide ? output : input;
        INodeMember[] originalMirrors = [.. group.Items];
        var first = (INodePort)owner.Items[0];
        var second = (INodePort)owner.Items[1];
        using var harness = new HistoryHarness(group);
        var service = new NodeGraphMutationService(harness.History);

        Assert.That(service.RemovePort(owner, first), Is.True);
        AssertMirrors(group, output, input);
        harness.History.Undo();
        Assert.That(group.Items, Is.EqualTo(originalMirrors));
        AssertMirrors(group, output, input);

        Assert.That(service.RemovePort(owner, second), Is.True);
        AssertMirrors(group, output, input);
        RenamePortsAndAssertMirrors(group, output, input);
    }

    [Test]
    public void RestoredPortsMirrorNamesAndDisplayAfterUndoAndRedo([Values] bool outputSide)
    {
        GroupNode group = CreateGroupWithPorts(2, 2, out GroupOutput output, out GroupInput input);
        GraphNode owner = outputSide ? output : input;
        using var harness = new HistoryHarness(group);
        var service = new NodeGraphMutationService(harness.History);
        INodeMember port = owner.Items[0];
        INodeMember mirror = group.Items[outputSide ? 0 : output.Items.Count];

        service.RemovePort(owner, (INodePort)port);
        harness.History.Undo();
        harness.History.Redo();
        AssertMirrors(group, output, input);
        harness.History.Undo();
        RenamePortsAndAssertMirrors(group, output, input);
        harness.History.Commit("Rename ports");
        harness.History.Undo();
        AssertMirrors(group, output, input);
        harness.History.Redo();
        AssertMirrors(group, output, input);

        service.RemovePort(owner, (INodePort)port);
        AssertStopsMirroring([port], [mirror]);
    }

    [Test]
    public void ClearingPortsAfterUndoingAnAdditionKeepsTheOtherSide([Values] bool outputSide)
    {
        GroupNode group = CreateGroupWithPorts(2, 2, out GroupOutput output, out GroupInput input);
        var ports = (CoreList<INodeMember>)(outputSide ? output.Items : input.Items).Value;
        ports.ResetBehavior = ResetBehavior.Reset;
        INodeMember added = CreatePort(outputSide, "Added");
        using var harness = new HistoryHarness(group);

        ports.Add(added);
        INodeMember mirror = group.Items[outputSide ? ports.Count - 1 : group.Items.Count - 1];
        harness.History.Commit("Add port");
        harness.History.Undo();
        AssertMirrors(group, output, input);
        AssertStopsMirroring([added], [mirror]);

        ports.Clear();
        AssertMirrors(group, output, input);
        RenamePortsAndAssertMirrors(group, output, input);
    }

    [Test]
    public void PortEditsPreserveMirrorIdentityThroughUndoAndRedo(
        [Values] bool outputSide, [Values("Add", "Move", "Replace", "Reset")] string edit)
    {
        GroupNode group = CreateGroupWithPorts(2, 2, out GroupOutput output, out GroupInput input);
        var ports = (CoreList<INodeMember>)(outputSide ? output.Items : input.Items).Value;
        ports.ResetBehavior = ResetBehavior.Reset;
        INodeMember[] originalMirrors = [.. group.Items];
        using var harness = new HistoryHarness(group);

        switch (edit)
        {
            case "Add":
                ports.Add(CreatePort(outputSide, "Added"));
                break;
            case "Move":
                ports.Move(0, 1);
                break;
            case "Replace":
                ports[0] = CreatePort(outputSide, "Replacement");
                break;
            case "Reset":
                ports.Replace([CreatePort(outputSide, "Reset0"), CreatePort(outputSide, "Reset1"),
                    CreatePort(outputSide, "Reset2")]);
                break;
        }

        harness.History.Commit(edit);
        INodeMember[] editedMirrors = [.. group.Items];
        AssertMirrors(group, output, input);
        harness.History.Undo();
        Assert.That(group.Items, Is.EqualTo(originalMirrors));
        AssertMirrors(group, output, input);
        harness.History.Redo();
        Assert.That(group.Items, Is.EqualTo(editedMirrors));
        AssertMirrors(group, output, input);
        RenamePortsAndAssertMirrors(group, output, input);
    }

    [Test]
    public void RollingBackPortEditsRestoresSubscriptions([Values] bool outputSide, [Values] bool addPort)
    {
        GroupNode group = CreateGroupWithPorts(2, 2, out GroupOutput output, out GroupInput input);
        GraphNode owner = outputSide ? output : input;
        INodeMember[] originalMirrors = [.. group.Items];
        using var harness = new HistoryHarness(group);

        if (addPort)
            owner.Items.Add(CreatePort(outputSide, "Added"));
        else
            owner.Items.RemoveAt(0);

        harness.History.Rollback();
        Assert.That(group.Items, Is.EqualTo(originalMirrors));
        AssertMirrors(group, output, input);
        RenamePortsAndAssertMirrors(group, output, input);
        owner.Items.RemoveAt(1);
        AssertMirrors(group, output, input);
    }

    [Test]
    public void RestoringAGroupIONodeReattachesItsPortSubscriptions([Values] bool outputSide)
    {
        GroupNode group = CreateGroupWithPorts(2, 2, out GroupOutput output, out GroupInput input);
        GraphNode owner = outputSide ? output : input;
        INodeMember[] originalMirrors = [.. group.Items];
        INodeMember[] oppositeMirrors = [.. group.Items.Where(port => outputSide ? port is IInputPort : port is IOutputPort)];
        using var harness = new HistoryHarness(group);
        var service = new NodeGraphMutationService(harness.History);

        service.RemoveNode(group.Group.Value, owner);
        Assert.That(group.Items, Is.EqualTo(oppositeMirrors));
        harness.History.Undo();
        Assert.That(group.Items, Is.EqualTo(originalMirrors));
        AssertMirrors(group, output, input);
        harness.History.Redo();
        Assert.That(group.Items, Is.EqualTo(oppositeMirrors));
        harness.History.Undo();
        RenamePortsAndAssertMirrors(group, output, input);
        service.RemovePort(owner, (INodePort)owner.Items[1]);
        AssertMirrors(group, output, input);
    }

    private static void RenamePortsAndAssertMirrors(GroupNode group, GroupOutput output, GroupInput input)
    {
        foreach (INodeMember port in output.Items.Concat(input.Items))
        {
            port.Name.Value += "Renamed";
            ((NodeMember)port).Display.Value = new DisplayAttribute { Name = port.Name.Value };
        }

        AssertMirrors(group, output, input);
    }

    [Test]
    public void UnavailableBoundaryPortsSurviveElementEdits([Values(-1, 0, 1, 2, 3)] int missingOutput,
        [Values(-1, 0, 1, 2, 3)] int missingInput)
    {
        var graph = new GraphModel();
        var group = new GroupNode();
        var source = new GroupInput();
        var sink = new GroupOutput();
        graph.Nodes.Add(group);
        graph.Nodes.Add(source);
        graph.Nodes.Add(sink);
        var element = new Element();
        element.AddObject(new NodeGraphDrawable { Model = { Value = graph } });
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(element);
        var output = new GroupOutput();
        var input = new GroupInput();
        group.Group.Value.Nodes.Add(output);
        group.Group.Value.Nodes.Add(input);
        float[] values = [11, 22, 33];
        for (int i = 0; i < 3; i++)
        {
            output.Items.Add(CreatePort(true, $"Out{i}"));
            input.Items.Add(CreatePort(false, $"In{i}"));
            source.Items.Add(CreatePort(false, $"Source{i}"));
            sink.Items.Add(CreatePort(true, $"Sink{i}"));
        }

        for (int i = 0; i < 3; i++)
        {
            var port = (DefaultInputPort<float>)group.Items[i + 3];
            var property = port.GetProperty()!;
            property.SetValue(values[i]);
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100 + i } });
            property.Animation = animation;
            graph.Connect(port, (IOutputPort)source.Items[i]);
            graph.Connect((IInputPort)sink.Items[i], (IOutputPort)group.Items[i]);
        }

        Guid[] ids = [.. group.Items.Select(p => p.Id.Value)];
        Guid[] boundaryIds = [.. output.Items.Concat(input.Items).Select(p => p.Id.Value)];
        var links = graph.AllConnections.Select(c => (c.Id.Value, c.Input.Value.Id, c.Output.Value.Id)).ToArray();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            element.Uri = new Uri(Path.Combine(directory.FullName, "group.belm"));
            CoreSerializer.StoreToUri(element, element.Uri);
            string file = element.Uri.LocalPath;
            const string known = "[System.Private.CoreLib]System:Single";
            const string missing = Missing;
            var json = JsonNode.Parse(File.ReadAllText(file))!;
            var unavailable = new Dictionary<Guid, JsonObject>();
            bool Absent(int index)
            {
                int selected = index < 3 ? missingOutput : missingInput;
                // The fourth selection hides both ends of the boundary.
                return selected == 3 ? index % 3 != 1 : index % 3 == selected;
            }
            for (int i = 0; i < ids.Length; i++)
            {
                if (!Absent(i)) continue;
                foreach (Guid id in new[] { ids[i], boundaryIds[i] })
                {
                    JsonObject item = Objects(json).Single(o => o["Id"]?.ToString() == id.ToString());
                    string type = item["$type"]!.ToString();
                    Assert.That(type, Does.Contain(known));
                    item["$type"] = type.Replace(known, missing);
                    unavailable.Add(id, item);
                }
            }
            File.WriteAllText(file, json.ToJsonString());

            for (int cycle = 0; cycle <= 2; cycle++)
            {
                if (cycle == 2)
                    File.WriteAllText(file, File.ReadAllText(file).Replace(missing, known));
                var loaded = CoreSerializer.RestoreFromUri<Element>(element.Uri);
                ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(loaded);
                var model = ((NodeGraphDrawable)loaded.Objects.Single()).Model.Value!;
                var restored = model.Nodes.OfType<GroupNode>().Single();
                if (cycle == 0)
                {
                    loaded.Name.Value = "Edited";
                    CoreSerializer.StoreToUri(loaded, element.Uri);
                    var saved = JsonNode.Parse(File.ReadAllText(file));
                    foreach ((Guid id, JsonObject original) in unavailable)
                    {
                        var item = Objects(saved).SingleOrDefault(o => o["Id"]?.ToString() == id.ToString());
                        Assert.That(JsonNode.DeepEquals(item, original), Is.True, $"Lost port {id}");
                    }
                }
                int[] live = [.. Enumerable.Range(0, 6).Where(i => cycle == 2 || !Absent(i))];
                Assert.That(restored.Items.Select(p => p.Id.Value), Is.EqualTo(live.Select(i => ids[i])), $"cycle {cycle}");
                Assert.That(restored.Group.Value.Output.Value!.Items.Concat(restored.Group.Value.Input.Value!.Items)
                    .Select(p => p.Id.Value), Is.EqualTo(live.Select(i => boundaryIds[i])));
                Assert.That(model.AllConnections.Select(c => (c.Id.Value, c.Input.Value.Id, c.Output.Value.Id)), Is.EqualTo(links));
                foreach (int index in live)
                {
                    var mirror = restored.Items.Single(p => p.Id.Value == ids[index]);
                    if (index < 3)
                    {
                        Assert.That(((IOutputPort)mirror).Connections.Single().Value?.Output.Value.Value, Is.SameAs(mirror));
                        continue;
                    }
                    var port = (DefaultInputPort<float>)mirror;
                    Assert.That(port.Connection.Value.Value?.Input.Value.Value, Is.SameAs(port));
                    int i = index - 3;
                    var property = port.GetProperty()!;
                    Assert.That(property.GetValue(), Is.EqualTo(values[i]));
                    Assert.That(property.Animation!.KeyFrames.OfType<KeyFrame<float>>().Single().Value.Value, Is.EqualTo(100 + i));
                    if (cycle == 1) property.SetValue(++values[i]);
                }
                if (cycle != 1) continue;

                // apply_edit populates the retained boundary without repopulating the owning group.
                foreach (GraphNode boundary in restored.Group.Value.Nodes)
                {
                    JsonObject data = CoreSerializer.SerializeToJsonObject(boundary);
                    var first = boundary.Items.First();
                    data["Items"]!.AsArray().Single(o => o!["Id"]!.ToString() == first.Id.Value.ToString())!["Name"] = "Renamed";
                    CoreSerializer.PopulateFromJsonObject(boundary, data);
                }

                CoreSerializer.StoreToUri(loaded, element.Uri);
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public void UnmatchedItemsSurvivePartialPopulateAndDeletionOfALivePort()
    {
        GroupNode group = CreateGroupWithPorts(0, 1, out _, out _);
        JsonObject json = CoreSerializer.SerializeToJsonObject(group);
        var unmatched = new JsonObject { ["Id"] = Guid.NewGuid(), ["Name"] = "Unknown", ["Data"] = 42 };
        json["Items"]!.AsArray().Add(unmatched);

        var loaded = new GroupNode();
        CoreSerializer.PopulateFromJsonObject(loaded, json);
        CoreSerializer.PopulateFromJsonObject(loaded, new JsonObject { ["Name"] = "Edited" });
        loaded.Group.Value.Input.Value!.Items.RemoveAt(0);

        JsonNode? saved = CoreSerializer.SerializeToJsonObject(loaded)["Items"]!.AsArray().Single();
        Assert.That(JsonNode.DeepEquals(saved, unmatched), Is.True);
    }

    private const string Missing = "[AbsentExtension]Example:Unavailable";
    private const string Known = "[System.Private.CoreLib]System:Single";

    private static Scene RestoreScene(Uri uri)
    {
        Scene scene = CoreSerializer.RestoreFromUri<Scene>(uri);
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(scene);
        return scene;
    }

    // What a saved list of mirrors has: every port; nothing of a side of which an earlier version could not read a port;
    // or only the ports that load now.
    public enum SavedMirrors { All, WithoutOutputs, WithoutInputs, WithoutEither, LiveOnly }

    [Test]
    public void AvailablePortsKeepTheirDataWhateverTypeIsMissing([Values] SavedMirrors mirrors,
        [Values(typeof(GroupNode), typeof(ShaderRepeatNode), typeof(ShaderReplayNode))] Type type)
    {
        var failures = new List<string>();
        // The sides the file is saved without: 1 the outputs, 2 the inputs. Such a side had a port to lose.
        int side = mirrors == SavedMirrors.LiveOnly ? 0 : (int)mirrors;
        for (int outputs = side & 1; outputs <= 3; outputs++)
            for (int inputs = side >> 1; inputs <= 3; inputs++)
            {
                (JsonObject file, INodeMember[] ports) = SaveGroup(type, outputs, inputs);
                foreach (string[] missing in MissingPorts(outputs, inputs))
                    if (Reopen(mirrors, file, ports, side, missing) is { } failure)
                        failures.Add($"{outputs} outputs, {inputs} inputs, missing {string.Join('+', missing)}: {failure}");
            }

        Assert.That(failures, Is.Empty);
    }

    // Opens the file without the missing types, gives the ports that load new data, reopens it twice and restores them.
    private static string? Reopen(SavedMirrors mirrors, JsonObject file, INodeMember[] ports, int side, string[] missing)
    {
        static int SideOf(INodeMember port) => port is IOutputPort ? 1 : port.Name.Value.StartsWith("In") ? 2 : 0;
        bool Kept(INodeMember port) => mirrors == SavedMirrors.LiveOnly
            ? !missing.Contains(port.Name.Value) : (SideOf(port) & side) == 0;
        var json = (JsonObject)file.DeepClone();
        if (mirrors != SavedMirrors.All)
            Objects(json).Single(o => o.ContainsKey("node-tree"))["Items"] = new JsonArray([.. ports.Where(Kept)
                .Select(p => side != 0 && SideOf(p) != 0
                    ? OldMirror(p) : Objects(file).Single(o => o["Id"]?.ToString() == p.Id.Value.ToString()).DeepClone())]);

        foreach (JsonObject item in Objects(json).Where(o => o["$type"] != null && missing.Contains(o["Name"]?.ToString())).ToArray())
            item["$type"] = item["$type"]!.ToString().Replace(Known, Missing);
        var data = ports.ToDictionary(p => p.Name.Value, p => Kept(p) ? Describe(p) : null);
        GraphModel graph = Load(json);
        if (Check(graph, data.Keys.Except(missing), data) is { } opened) return $"opened, {opened}";
        INodeMember[] live = [.. graph.Nodes.OfType<GroupNode>().Single().Items];
        for (int i = 0; i < live.Length; i++)
        {
            Give(graph, live[i], 500 + i);
            data[live[i].Name.Value] = Describe(live[i]);
        }

        JsonObject saved = CoreSerializer.SerializeToJsonObject(graph);
        graph = Load(saved);
        if (Check(graph, data.Keys.Except(missing), data) is { } reopened) return $"reopened, {reopened}";
        if (!JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(graph), saved)) return "a second save differs";
        graph = Load(JsonNode.Parse(saved.ToJsonString().Replace(Missing, Known))!.AsObject());
        return Check(graph, data.Keys, data) is { } recovered ? $"recovered, {recovered}" : null;
    }

    // A saved graph with a group of float ports, each with an Id and, where it can hold them, a value, key frame and link.
    private static (JsonObject File, INodeMember[] Ports) SaveGroup(Type type, int outputs, int inputs)
    {
        var graph = new GraphModel();
        var group = (GroupNode)Activator.CreateInstance(type)!;
        graph.Nodes.Add(group);
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(graph);
        GraphGroup inner = group.Group.Value;
        if (inner.Output.Value is not { } output) inner.Nodes.Add(output = new GroupOutput());
        if (inner.Input.Value is not { } input) inner.Nodes.Add(input = new GroupInput());
        output.Items.Clear();
        input.Items.Clear();
        for (int i = 0; i < outputs; i++) output.Items.Add(CreatePort(true, $"Out{i}"));
        for (int i = 0; i < inputs; i++) input.Items.Add(CreatePort(false, $"In{i}"));
        for (int i = 0; i < group.Items.Count; i++) Give(graph, group.Items[i], 100 + i);
        return (CoreSerializer.SerializeToJsonObject(graph), [.. group.Items]);
    }

    // None, or one or two ports of either side or of both: first, middle or last, and two also as the two ends.
    private static IEnumerable<string[]> MissingPorts(int outputs, int inputs)
    {
        static string[] Pick(string name, int count, int place, int size)
            => size > count ? [] : [.. Enumerable.Range(place * (count - size) / 2, size)
                .Select(i => $"{name}{(place == 1 && size == 2 && i > 0 ? count - 1 : i)}")];
        return (from place in Enumerable.Range(0, 3)
                from size in new[] { 1, 2 }
                let outs = Pick("Out", outputs, place, size)
                let ins = Pick("In", inputs, place, size)
                from missing in new string[][] { [], outs, ins, [.. outs, .. ins] }
                select missing).DistinctBy(missing => string.Join('+', missing));
    }

    private static void Give(GraphModel graph, INodeMember port, int seed)
    {
        if (port is DefaultInputPort<float> number) Animate(number, seed);
        if (port is DefaultInputPort<int> count) Animate(count, seed);
        if (port is DefaultInputPort<double> rate) Animate(rate, seed);
        if (port is IInputPort { Connection.Value.IsNull: true } reader)
            graph.Connect(reader, NodeGraphTestHelpers.Source(graph, 1f, $"S{seed}"));
        if (port is IOutputPort { Connections.Count: 0 } writer)
        {
            var sink = new ExpressionNode();
            graph.Nodes.Add(sink);
            graph.Connect(sink.InputPort, writer);
        }
    }

    private static void Animate<T>(DefaultInputPort<T> port, T value)
    {
        port.GetProperty()!.SetValue(value);
        port.GetProperty()!.Animation = new KeyFrameAnimation<T> { KeyFrames = { new KeyFrame<T> { Value = { Value = value } } } };
    }

    // A mirror as an earlier version's file has it.
    private static JsonObject OldMirror(INodeMember port)
    {
        Guid link = GraphModel.GetPortConnections(port).Single().Id;
        object? value = port.Property?.GetValue();
        string data = port is IOutputPort ? $$""" "Connections": ["{{link}}"] """ : $$"""
            "Connection": "{{link}}", "Setter": { "Value": {{value}}, "Animation": { "KeyFrames":
              [{ "Value": {{value}}, "KeyTime": 0, "$type": "[Beutl.Engine]Beutl.Animation:KeyFrame<{{Known}}>" }],
              "$type": "[Beutl.Engine]Beutl.Animation:KeyFrameAnimation<{{Known}}>" } }
            """;
        return JsonNode.Parse($$"""
            { "IsEnabled": true, "Id": "{{port.Id.Value}}", "Name": "{{port.Name.Value}}", "Animations": {}, "Expressions": {},
              {{data}}, "$type": "[Beutl.NodeGraph]:{{(port is IOutputPort ? "OutputPort" : "DefaultInputPort")}}<{{Known}}>" }
            """)!.AsObject();
    }

    private static GraphModel Load(JsonObject file)
    {
        var graph = (GraphModel)CoreSerializer.DeserializeFromJsonObject(file.DeepClone().AsObject(), typeof(GraphModel));
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(graph);
        return graph;
    }

    // The group has the available ports only, in order, each with its data, or with no data of any port.
    private static string? Check(GraphModel graph, IEnumerable<string> available, Dictionary<string, string?> data)
    {
        INodeMember[] ports = [.. graph.Nodes.OfType<GroupNode>().Single().Items];
        if (!ports.Select(p => p.Name.Value).SequenceEqual(available))
            return $"ports are [{string.Join(' ', ports.Select(p => p.Name.Value))}]";
        return ports.Select(p => (Actual: Describe(p),
                Expected: data[p.Name.Value] ?? $"{p.Name.Value} {p.Id.Value} {(p is IInputPort ? "0" : "")} [] "))
            .Where(p => p.Actual != p.Expected).Select(p => $"expected '{p.Expected}', got '{p.Actual}'").FirstOrDefault();
    }

    private static string Describe(INodeMember port) => $"{port.Name.Value} {port.Id.Value} {port.Property?.GetValue()} "
        + $"[{string.Join(',', (port.Property as IAnimatablePropertyAdapter)?.Animation?.KeyFrames.Select(k => k.Value) ?? [])}] "
        + string.Join(',', GraphModel.GetPortConnections(port).Where(r => !r.IsNull).Select(r => r.Value?.Id.Value));

    private static GraphModel Model(Scene scene)
        => scene.Children.Single().Objects.OfType<NodeGraphDrawable>().Single().Model.Value!;

    private static GroupNode Group(Scene scene) => Model(scene).Nodes.OfType<GroupNode>().Single();

    private static IEnumerable<JsonObject> Objects(JsonNode? node) => node switch
    {
        JsonObject obj => new[] { obj }.Concat(obj.SelectMany(pair => Objects(pair.Value))),
        JsonArray array => array.SelectMany(Objects),
        _ => [],
    };

    // Replaces the type argument of the ports with these Ids, and gives back what was there.
    private static Dictionary<string, string> Hide(string path, params Guid[] ids)
    {
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        var types = new Dictionary<string, string>();
        foreach (Guid id in ids)
        {
            JsonObject item = Objects(json).Single(o => o["Id"]?.ToString() == id.ToString() && o["$type"] != null);
            string type = item["$type"]!.ToString();
            types[id.ToString()] = type;
            item["$type"] = type[..(type.IndexOf('<') + 1)] + Missing + ">";
        }
        File.WriteAllText(path, json.ToJsonString());
        return types;
    }

    private static void Show(string path, Dictionary<string, string> types)
    {
        var json = JsonNode.Parse(File.ReadAllText(path))!;

        foreach (JsonObject item in Objects(json).ToArray())
        {
            if (item["Id"]?.ToString() is { } id && types.TryGetValue(id, out string? type) && item["$type"]?.ToString().Contains(Missing) == true)
            {
                item["$type"] = type;
            }
        }
        File.WriteAllText(path, json.ToJsonString());
    }

    [Test]
    public void NestedOuterLinkSurvivesMissingType([Values] bool missing)
    {
        var graph = new GraphModel();
        var group = new GroupNode();
        graph.Nodes.Add(group);
        using SceneHistoryHarness fixture = NodeGraphTestHelpers.AttachToScene(graph, "nested-group");
        var input = new GroupInput();
        group.Group.Value.Nodes.Add(input);
        input.Items.Add(new GroupInput.GroupInputPort<Transform> { Name = { Value = "T" } });
        input.Items.Add(CreatePort(false, "F"));
        var transform = new TranslateTransform();
        ((DefaultInputPort<Transform>)group.Items[0]).GetProperty()!.SetValue(transform);
        INestedInputPort nested = NodeGraphTestHelpers.Find(group, transform.X);
        Guid connection = graph.Connect(nested, NodeGraphTestHelpers.Source(graph, 42f)).Id.Value;
        Uri uri = fixture.Scene.Uri!;
        string path = fixture.Scene.Children.Single().Uri!.LocalPath;
        CoreSerializer.StoreToUri(fixture.Scene, uri);
        var types = missing ? Hide(path, group.Items[0].Id.Value, input.Items[0].Id.Value) : [];

        Scene scene = RestoreScene(uri);
        scene.Children.Single().Name.Value = "Edited";
        CoreSerializer.StoreToUri(scene, uri);
        Show(path, types);

        Scene recovered = RestoreScene(uri);
        GroupNode group2 = Group(recovered);
        var transform2 = ((DefaultInputPort<Transform>)group2.Items[0]).GetProperty()!.GetValue() as TranslateTransform;
        INestedInputPort? port = transform2 == null ? null : NodeGraphTestHelpers.Find(group2, transform2.X);
        Assert.That(port?.Id.Value, Is.EqualTo(nested.Id.Value));
        Assert.That(port?.Connection.Value.Value?.Id.Value, Is.EqualTo(connection));
    }

    [Test]
    public void MissingPortsKeepLinksUntilDisconnectedOrDeleted(
        [Values("inner source", "outer source", "inner sink", "outer sink", "group", "input", "output")] string which,
        [Values] bool disconnect)
    {
        var graph = new GraphModel();
        var group = new GroupNode();
        var outerSink = new GroupOutput();
        outerSink.Items.Add(CreatePort(true, "Sink"));
        graph.Nodes.Add(group);
        graph.Nodes.Add(outerSink);
        using var fixture = NodeGraphTestHelpers.AttachToScene(graph, "missing-group");
        var output = new GroupOutput();
        var input = new GroupInput();
        var innerSink = new ExpressionNode();
        GraphModel inner = group.Group.Value;
        inner.Nodes.Add(output);
        inner.Nodes.Add(input);
        inner.Nodes.Add(innerSink);
        output.Items.Add(CreatePort(true, "Out"));
        input.Items.Add(CreatePort(false, "In"));
        var innerSource = NodeGraphTestHelpers.Source(inner, 1f, "InnerSource");
        var outerSource = NodeGraphTestHelpers.Source(graph, 2f, "OuterSource");
        var innerIn = inner.Connect(innerSink.InputPort, (IOutputPort)input.Items[0]);
        var innerOut = inner.Connect((IInputPort)output.Items[0], innerSource);
        var outerIn = graph.Connect((IInputPort)group.Items[1], outerSource);
        var outerOut = graph.Connect((IInputPort)outerSink.Items[0], (IOutputPort)group.Items[0]);
        (GraphNode node, Connection link) = which switch
        {
            "inner source" => (innerSource.FindRequiredHierarchicalParent<GraphNode>(), innerOut),
            "outer source" => (outerSource.FindRequiredHierarchicalParent<GraphNode>(), outerIn),
            "inner sink" => (innerSink, innerIn),
            "outer sink" => (outerSink, outerOut),
            "input" => (input, innerIn),
            "output" => (output, innerOut),
            _ => (group, outerIn),
        };
        Uri uri = fixture.Scene.Uri!;
        string path = fixture.Scene.Children.Single().Uri!.LocalPath;
        CoreSerializer.StoreToUri(fixture.Scene, uri);
        var types = Hide(path, output.Items[0].Id.Value, input.Items[0].Id.Value, group.Items[0].Id.Value, group.Items[1].Id.Value);
        Scene scene = RestoreScene(uri);
        using var history = new HistoryHarness(scene);
        var service = new NodeGraphMutationService(history.History);
        GraphModel owner = Model(scene).EnumerateGraphs().Single(g => g.Nodes.Any(n => n.Id.Value == node.Id.Value));
        if (disconnect)
            service.DisconnectConnection(owner, owner.AllConnections.Single(c => c.Id.Value == link.Id.Value));
        else
            service.RemoveNode(owner, owner.Nodes.Single(n => n.Id.Value == node.Id.Value));

        CheckSaved(false);
        history.History.Undo();
        CheckSaved(true);
        history.History.Redo();
        CheckSaved(false);

        void CheckSaved(bool undone)
        {
            CoreSerializer.StoreToUri(scene, uri);
            Show(path, types);
            GraphModel restored = Model(RestoreScene(uri));
            var graphs = restored.EnumerateGraphs().ToArray();
            int expected = undone ? 4 : disconnect ? 3 : which switch
            {
                "group" => 0,
                "input" or "output" => 2,
                _ => 3,
            };
            Assert.That(graphs.Sum(g => g.AllConnections.Count), Is.EqualTo(expected));
            Assert.That(graphs.SelectMany(g => g.AllConnections).Any(c => c.Id.Value == link.Id.Value), Is.EqualTo(undone));
            foreach (GraphModel current in graphs)
            {
                foreach (Connection connection in current.AllConnections)
                {
                    Assert.That(connection.Input.Value.Value, Is.Not.Null);
                    Assert.That(connection.Output.Value.Value, Is.Not.Null);
                    Assert.That(GraphModel.GetPortConnections((INodeMember)connection.Input.Value.Value!).Any(r => r.Value == connection), Is.True);
                    Assert.That(GraphModel.GetPortConnections((INodeMember)connection.Output.Value.Value!).Any(r => r.Value == connection), Is.True);
                }
                foreach (var member in current.Nodes.SelectMany(n => n.EnumerateMembers()))
                {
                    foreach (var reference in GraphModel.GetPortConnections(member).Where(r => !r.IsNull))
                        Assert.That(current.AllConnections, Has.Member(reference.Value), member.Name.Value);
                }
            }
        }
    }

    [Test]
    public void MultipleMissingPortsSurviveLiveEdits([Values] bool outputSide)
    {
        var graph = new GraphModel();
        var group = new GroupNode();
        graph.Nodes.Add(group);
        using var fixture = NodeGraphTestHelpers.AttachToScene(graph, "group-edits");
        GraphNode side = outputSide ? new GroupOutput() : new GroupInput();
        group.Group.Value.Nodes.Add(side);
        for (int i = 0; i < 4; i++) side.Items.Add(CreatePort(outputSide, $"Port{i}"));
        Guid[] original = [.. group.Items.Select(p => p.Id.Value)];
        Uri uri = fixture.Scene.Uri!;
        string path = fixture.Scene.Children.Single().Uri!.LocalPath;
        CoreSerializer.StoreToUri(fixture.Scene, uri);
        var types = Hide(path, original[1], original[3], side.Items[1].Id.Value, side.Items[3].Id.Value);
        var project = new Project();
        Scene scene;
        using (RootFileVersions.BeginReading(project))
            scene = CoreSerializer.RestoreFromUri<Scene>(uri);
        project.Items.Add(scene);
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(project);
        Assert.That(KeptUnknownDataNotice.Create(project), Is.Not.Null);
        Assert.That(UndisplayableDataScanner.Scan(scene).Select(e => e.Kind), Is.EqualTo(new[] { UndisplayableDataKind.TypeNotFound }));
        Assert.That(UndisplayableDataScanner.CountIssues(scene.Children.Single())[UndisplayableDataKind.TypeNotFound], Is.EqualTo(1));
        Assert.That(ProjectAssetReferences.Capture(project, [], [], default).Incomplete, Is.True);
        using var history = new HistoryHarness(scene);
        GroupNode loaded = Group(scene);
        GraphNode boundary = loaded.Group.Value.Nodes.Single();
        var service = new NodeGraphMutationService(history.History);
        Assert.That(service.RemovePort(boundary, (INodePort)boundary.Items[0]), Is.True);
        Check([original[2], original[1], original[3]]);
        history.History.Undo();
        Check(original);
        history.History.Redo();
        Check([original[2], original[1], original[3]]);
        boundary.Items.Add(CreatePort(outputSide, "Added"));
        Guid added = loaded.Items.Last().Id.Value;
        history.History.Commit("add");
        Check([original[2], original[1], added, original[3]]);
        history.History.Undo();
        Check([original[2], original[1], original[3]]);
        history.History.Redo();
        Check([original[2], original[1], added, original[3]]);

        void Check(Guid[] expected)
        {
            CoreSerializer.StoreToUri(scene, uri);
            Scene reopened = RestoreScene(uri);
            Assert.That(Group(reopened).Items.Select(p => p.Id.Value), Is.EqualTo(loaded.Items.Select(p => p.Id.Value)));
            Show(path, types);
            var restored = Group(RestoreScene(uri));
            Assert.That(restored.Items.Select(p => p.Id.Value), Is.EqualTo(expected));
            Assert.That(restored.Items.Select(p => p.Name.Value), Is.EqualTo(restored.Group.Value.Nodes.Single().Items.Select(p => p.Name.Value)));
        }
    }

    private static GroupNode CreateGroupWithPorts(int outputCount, int inputCount,
        out GroupOutput output, out GroupInput input)
    {
        GroupNode group = CreateAttachedGroup();
        output = new GroupOutput();
        input = new GroupInput();
        group.Group.Value.Nodes.Add(output);
        group.Group.Value.Nodes.Add(input);
        for (int i = 0; i < outputCount; i++) output.Items.Add(CreatePort(true, $"Out{i}"));
        for (int i = 0; i < inputCount; i++) input.Items.Add(CreatePort(false, $"In{i}"));
        return group;
    }

    private static INodeMember CreatePort(bool outputSide, string name)
    {
        INodeMember port = outputSide
            ? new GroupOutput.GroupOutputPort<float>()
            : new GroupInput.GroupInputPort<float>();
        port.Name.Value = name;
        ((NodeMember)port).Display.Value = new DisplayAttribute { Name = name };
        return port;
    }

    private static void AssertMirrors(GroupNode group, GroupOutput output, GroupInput input)
    {
        INodeMember[] sources = [.. output.Items, .. input.Items];
        Assert.That(group.Items.Count, Is.EqualTo(sources.Length));
        for (int i = 0; i < sources.Length; i++)
        {
            INodeMember mirror = group.Items[i];
            Assert.That(mirror, i < output.Items.Count ? Is.InstanceOf<IOutputPort>() : Is.InstanceOf<IInputPort>());
            Assert.That(mirror.Name.Value, Is.EqualTo(sources[i].Name.Value));
            Assert.That(mirror.AssociatedType, Is.EqualTo(sources[i].AssociatedType));
            Assert.That(((NodeMember)mirror).Display.Value, Is.SameAs(((NodeMember)sources[i]).Display.Value));
        }
    }

    private static void AssertStopsMirroring(INodeMember[] ports, INodeMember[] mirrors)
    {
        Assert.That(mirrors.Length, Is.EqualTo(ports.Length));
        for (int i = 0; i < ports.Length; i++)
        {
            string name = mirrors[i].Name.Value;
            DisplayAttribute? display = ((NodeMember)mirrors[i]).Display.Value;
            ports[i].Name.Value = $"Detached{i}";
            ((NodeMember)ports[i]).Display.Value = new DisplayAttribute { Name = $"Detached{i}" };
            Assert.That(mirrors[i].Name.Value, Is.EqualTo(name));
            Assert.That(((NodeMember)mirrors[i]).Display.Value, Is.SameAs(display));
        }
    }

    // GroupNode only follows the group's input and output nodes once it is attached to a hierarchy root.
    private static GroupNode CreateAttachedGroup()
    {
        var graph = new GraphModel();
        var group = new GroupNode();
        graph.Nodes.Add(group);
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(graph);
        return group;
    }
}
