using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Collections;
using Beutl.Editor.Services;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Group;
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
    public void UnavailableBoundaryPortsSurviveElementEdits([Values(-1, 0, 1, 2)] int missingOutput,
        [Values(-1, 0, 1, 2)] int missingInput)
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
            const string missing = "[AbsentExtension]Example:Unavailable";
            var json = JsonNode.Parse(File.ReadAllText(file))!;
            var unavailable = new Dictionary<Guid, JsonObject>();
            bool Absent(int index) => index == missingOutput || index >= 3 && index - 3 == missingInput;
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

                CoreSerializer.StoreToUri(loaded, element.Uri);
            }
        }
        finally
        {
            directory.Delete(true);
        }

        static IEnumerable<JsonObject> Objects(JsonNode? node) => node switch
        {
            JsonObject obj => new[] { obj }.Concat(obj.SelectMany(pair => Objects(pair.Value))),
            JsonArray array => array.SelectMany(Objects),
            _ => [],
        };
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
