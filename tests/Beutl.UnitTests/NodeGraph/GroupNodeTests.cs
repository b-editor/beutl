using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Collections;
using Beutl.Editor.Services;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public class GroupNodeTests
{
    [Test]
    public void PartialPopulateKeepsLoopPorts([Values] bool replay)
    {
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        var ports = loop.Items.ToArray();

        CoreSerializer.PopulateFromJsonObject(loop, new JsonObject { ["Name"] = "Changed" });

        Assert.That(loop.Name.Value, Is.EqualTo("Changed"));
        Assert.That(loop.Items, Is.EqualTo(ports));
    }

    // #6720: an Id that no port has, as a new entry's has, goes to the port of the entry's name and $type: a loop has an
    // input and an output of one name.
    [Test]
    public void AnUnknownIdGoesToTheLoopPortOfItsType([Values] bool replay, [Values] bool input)
    {
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        INodeMember named = input ? loop.Items.OfType<IInputPort>().First() : loop.Items.OfType<IOutputPort>().First();
        INodeMember other = loop.Items.Single(port => port.Name.Value == named.Name.Value && port != named);
        Guid otherId = other.Id.Value;
        JsonObject entry = CoreSerializer.SerializeToJsonObject(named);
        entry.WriteDiscriminator(named.GetType());
        var id = Guid.NewGuid();
        entry["Id"] = id.ToString();

        CoreSerializer.PopulateFromJsonObject(loop, new JsonObject { ["Items"] = new JsonArray(entry) });

        Assert.That(named.Id.Value, Is.EqualTo(id));
        Assert.That(other.Id.Value, Is.EqualTo(otherId));
    }

    // As when a patch writes a value by name: the port already has an entry with its Id, so this one is written into it
    // after that one, and the port keeps its Id.
    [Test]
    public void AnEntryByNameForALoopPortWithAnEntryOfItsOwnIsWrittenAfterIt([Values] bool replay)
    {
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        INodeMember own = loop is ShaderRepeatNode repeat ? repeat.Count : ((ShaderReplayNode)loop).StepsPerSecond;
        Guid[] ids = [.. loop.Items.Select(port => port.Id.Value)];
        var entries = new JsonArray(new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString(),
            ["Name"] = own.Name.Value,
            ["Setter"] = 8,
        });
        foreach (INodeMember port in loop.Items)
            entries.Add(CoreSerializer.SerializeToJsonObject(port));

        CoreSerializer.PopulateFromJsonObject(loop, new JsonObject { ["Items"] = entries });

        Assert.That(own.Property!.GetValue(), Is.EqualTo(8));
        Assert.That(loop.Items.Select(port => port.Id.Value), Is.EqualTo(ids));
    }

    // A loop reads an entry with the Id of a port into that port, with a Name or without one, and an entry that names no
    // port into none.
    [Test]
    public void ALoopReadsOnlyTheEntriesThatNameItsPorts()
    {
        var loop = new ShaderRepeatNode();
        Guid[] ids = [.. loop.Items.Select(port => port.Id.Value)];
        var unnamed = new JsonObject { ["Id"] = loop.Count.Id.Value.ToString(), ["Setter"] = 8 };
        var nameless = new JsonObject { ["Setter"] = 6 };
        var stranger = new JsonObject { ["Name"] = "Gone", ["Setter"] = 7 };

        CoreSerializer.PopulateFromJsonObject(loop,
            new JsonObject { ["Items"] = new JsonArray(unnamed, nameless, stranger, null, "Count") });

        Assert.That(loop.Count.Property!.GetValue(), Is.EqualTo(8));
        Assert.That(loop.Items.Select(port => port.Id.Value), Is.EqualTo(ids));
    }

    // Any other node reads an entry only by a Name that is a string.
    [Test]
    public void AnOrdinaryNodeReadsOnlyTheEntriesThatHaveAName()
    {
        var node = new RandomSingleNode();
        var nameless = new JsonObject { ["Setter"] = 5 };
        var named = new JsonObject { ["Name"] = new JsonObject(), ["Setter"] = 6 };
        var numbered = new JsonObject { ["Name"] = 7, ["Setter"] = 6 };
        var maximum = new JsonObject { ["Name"] = "Maximum", ["Setter"] = 8 };

        CoreSerializer.PopulateFromJsonObject(node,
            new JsonObject { ["Items"] = new JsonArray(null, "Maximum", nameless, named, numbered, maximum) });

        Assert.That(node.Maximum.Property!.GetValue(), Is.EqualTo(8));
    }

    // A loop that #6720 damaged can hold two ports with one Id, which an edit is still allowed to carry: each of their
    // entries goes to its own port.
    [Test]
    public void TwoLoopPortsWithOneIdTakeAnEntryEach()
    {
        var loop = new ShaderRepeatNode();
        loop.Items[0].Id.Value = loop.Count.Id.Value;
        var entries = new JsonArray([.. loop.Items.Select(port => (JsonNode)CoreSerializer.SerializeToJsonObject(port))]);
        entries[loop.Items.IndexOf(loop.Count)]!["Setter"] = 8;

        CoreSerializer.PopulateFromJsonObject(loop, new JsonObject { ["Items"] = entries });

        Assert.That(loop.Count.Property!.GetValue(), Is.EqualTo(8));
        Assert.That(loop.Items[0].Name.Value, Is.EqualTo("Image"));
    }

    // An entry renames the mirrored port that it names by Id, as in a node group, but none of the loop's own ports, which a
    // load finds by their names.
    [Test]
    public void AnEntryRenamesAMirroredLoopPortButNoneOfItsOwn([Values] bool replay, [Values] bool own)
    {
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        INodeMember named = !own ? loop.Items[0]
            : loop is ShaderRepeatNode repeat ? repeat.Count : ((ShaderReplayNode)loop).StepsPerSecond;
        (Guid, string)[] expected =
            [.. loop.Items.Select(port => (port.Id.Value, port == named && !own ? "Caption" : port.Name.Value))];
        var entry = new JsonObject { ["Id"] = named.Id.Value.ToString(), ["Name"] = "Caption" };

        CoreSerializer.PopulateFromJsonObject(loop, new JsonObject { ["Items"] = new JsonArray(entry) });

        Assert.That(loop.Items.Select(port => (port.Id.Value, port.Name.Value)), Is.EqualTo(expected));
    }

    // Of a mirrored port and one of the loop's own with one name, entries by name take them in order from the end: a lone
    // one takes the loop's own, and two keep their order.
    [Test]
    public void EntriesNamingAMirroredAndAnOwnLoopPortKeepTheirOrder([Values] bool typed, [Values] bool both)
    {
        var loop = new ShaderRepeatNode();
        loop.Group.Value.Input.Value!.Items.Add(new GroupInput.GroupInputPort<int> { Name = { Value = "Count" } });
        INodeMember led = loop.Items.First(port => port.Name.Value == "Count");
        JsonObject Entry(int value)
        {
            var entry = new JsonObject { ["Name"] = "Count", ["Setter"] = value };
            if (typed) entry.WriteDiscriminator(loop.Count.GetType());
            return entry;
        }

        CoreSerializer.PopulateFromJsonObject(loop,
            new JsonObject { ["Items"] = both ? new JsonArray(Entry(5), Entry(6)) : new JsonArray(Entry(6)) });

        Assert.That(led.Property!.GetValue(), Is.EqualTo(both ? 5 : 0));
        Assert.That(loop.Count.Property!.GetValue(), Is.EqualTo(6));
    }

    // #6766: opening a loop gave its own port the animation and the link of an input led out with the name of that port.
    // The port outside can also have another name than the one inside.
    [Test]
    public void ASavedLoopOpensWithThePortsItWasSavedWith(
        [Values] bool replay, [Values("led", "own", "both", "none")] string animated, [Values("led", "own", "both", "none")] string linked)
    {
        ShaderLoopNode loop = replay ? new ShaderReplayNode() : new ShaderRepeatNode();
        INodeMember own = loop is ShaderRepeatNode repeat ? repeat.Count : ((ShaderReplayNode)loop).StepsPerSecond;
        loop.Group.Value.Input.Value!.Items.Add(replay
            ? new GroupInput.GroupInputPort<double> { Name = { Value = own.Name.Value } }
            : new GroupInput.GroupInputPort<int> { Name = { Value = own.Name.Value } });
        INodeMember led = loop.Items.First(port => port.Name.Value == own.Name.Value);
        if (animated == "none") led.Name.Value = "Caption";
        var graph = new GraphModel();
        graph.Nodes.Add(loop);
        foreach ((INodeMember port, string name, int value) in new[] { (led, "led", 5), (own, "own", 3) })
        {
            if (replay) SetValue<double>(port, value, animated == name || animated == "both");
            else SetValue<int>(port, value, animated == name || animated == "both");
            if (linked != name && linked != "both") continue;
            graph.Connect((IInputPort)port, replay ? NodeGraphTestHelpers.Source(graph, 1d) : NodeGraphTestHelpers.Source(graph, 1));
        }

        string saved = CoreSerializer.SerializeToJsonString(graph);

        string text = saved;
        for (int i = 0; i < 2; i++)
        {
            text = CoreSerializer.SerializeToJsonString(
                (GraphModel)CoreSerializer.DeserializeFromJsonObject(JsonNode.Parse(text)!.AsObject(), typeof(GraphModel)));
            Assert.That(text, Is.EqualTo(saved));
        }

        static void SetValue<T>(INodeMember port, int value, bool isAnimated)
            where T : struct, System.Numerics.INumber<T>
        {
            var property = (NodePropertyAdapter<T>)port.Property!;
            property.SetValue(T.CreateChecked(value));
            if (!isAnimated) return;
            var animation = new KeyFrameAnimation<T>();
            animation.KeyFrames.Add(new KeyFrame<T> { Value = { Value = T.CreateChecked(value + 10) }, KeyTime = { Value = MediaTime.FromSeconds(1) } });
            property.Animation = animation;
        }
    }

    // #6753: a document that adds a group with its inner graph gave the entries to the first ports, whatever they named.
    [Test]
    public void AnEntryOfANewGroupGoesToThePortItNames(
        [Values(typeof(GroupNode), typeof(ShaderRepeatNode), typeof(ShaderReplayNode))] Type type, [Values] bool typed)
    {
        GroupNode original = CreateGroupWithThreeInputs(type);
        INodeMember named = original switch
        {
            ShaderRepeatNode repeat => repeat.Count,
            ShaderReplayNode replay => replay.StepsPerSecond,
            _ => original.Items[^2],
        };
        JsonObject json = CoreSerializer.SerializeToJsonObject(original);
        var entry = new JsonObject { ["Name"] = named.Name.Value, ["Setter"] = 8 };
        var id = Guid.NewGuid();
        if (typed)
        {
            entry.WriteDiscriminator(named.GetType());
            entry["Id"] = id.ToString();
        }

        json["Items"] = new JsonArray(entry);
        var added = (GroupNode)CoreSerializer.DeserializeFromJsonObject(json, type);

        Assert.That(added.Items.Select(port => (port.Name.Value, port.GetType())),
            Is.EqualTo(original.Items.Select(port => (port.Name.Value, port.GetType()))));
        INodeMember written = added.Items[original.Items.IndexOf(named)];
        Assert.That(written.Property!.GetValue(), Is.EqualTo(8));
        Assert.That(added.Items.Where(port => port != written).Select(port => port.Property?.GetValue()), Has.None.EqualTo(8));
        Assert.That(added.Items.Select(port => port.Id.Value), Is.Unique);
        if (typed) Assert.That(written.Id.Value, Is.EqualTo(id));
    }

    // #6753: the same for a group that stays, as when another copy of the project has removed the input S.
    [Test]
    public void EntriesOfAGroupThatStaysGoToThePortsTheyName([Values] bool byId)
    {
        GroupNode group = CreateGroupWithThreeInputs(typeof(GroupNode));
        Guid[] ids = [.. group.Items.Select(port => port.Id.Value)];
        JsonObject Entry(INodeMember port, int value)
            => new() { [byId ? "Id" : "Name"] = byId ? port.Id.Value.ToString() : port.Name.Value, ["Setter"] = value };

        CoreSerializer.PopulateFromJsonObject(group,
            new JsonObject { ["Items"] = new JsonArray(Entry(group.Items[1], 51), Entry(group.Items[2], 52)) });

        Assert.That(group.Items.Select(port => (port.Id.Value, port.Name.Value, port.Property!.GetValue())),
            Is.EqualTo(new (Guid, string, object?)[] { (ids[0], "S", 40f), (ids[1], "Gain", 51f), (ids[2], "Last", 52f) }));
    }

    // With the inputs S, Gain and Last, whose values are 40, 41 and 42.
    private static GroupNode CreateGroupWithThreeInputs(Type type)
    {
        GroupNode group = CreateAttachedGroup((GroupNode)Activator.CreateInstance(type)!);
        if (group.Group.Value.Input.Value is null) group.Group.Value.Nodes.Add(new GroupInput());
        foreach (string name in (string[])["S", "Gain", "Last"])
        {
            group.Group.Value.Input.Value!.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = name } });
            group.Items.Single(port => port.Name.Value == name).Property!.SetValue(40f + Array.IndexOf(["S", "Gain", "Last"], name));
        }

        return group;
    }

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

    // #6767: reading the links of a saved group gave each port the name of the inner one again.
    [Test]
    public void ARenamedPortKeepsItsName(
        [Values(typeof(GroupNode), typeof(ShaderRepeatNode), typeof(ShaderReplayNode))] Type type, [Values] bool outputSide)
    {
        GroupNode group = CreateAttachedGroup((GroupNode)Activator.CreateInstance(type)!);
        GraphModel inside = group.Group.Value;
        if (group is not ShaderLoopNode)
        {
            inside.Nodes.Add(new GroupOutput());
            inside.Nodes.Add(new GroupInput());
        }

        var random = new RandomSingleNode();
        inside.Nodes.Add(random);
        using var harness = new HistoryHarness(group);
        var service = new NodeGraphMutationService(harness.History);
        INodePort inner = outputSide ? random.Value : random.Maximum;
        (string, string?) named = (inner.Name.Value, inner.Display.Value?.GetName());
        GraphNode owner = Boundary(group);
        Assert.That(service.TryConnect(inside, owner, null, random, inner), Is.EqualTo(NodeConnectOutcome.PortAdded));
        Assert.That(named.Item2, Is.Not.Null);
        Assert.That(Labels(group), Is.EqualTo(new[] { named, named }));
        Assert.That(Labels(Reload(group)), Is.EqualTo(new[] { named, named }), "The label is not in the file.");

        // The label of the inner port would hide the new name.
        (string, string?) renamed = ("Speed", null);
        service.RenamePort((INodePort)owner.Items[^1], "Speed");
        Assert.That(Labels(group), Is.EqualTo(new[] { renamed, renamed }));
        harness.History.Undo();
        Assert.That(Labels(group), Is.EqualTo(new[] { named, named }));
        harness.History.Redo();
        Assert.That(Labels(group), Is.EqualTo(new[] { renamed, renamed }));
        Assert.That(Labels(Reload(group)), Is.EqualTo(new[] { renamed, renamed }));

        // The history brings the link back, which is not a new one.
        service.DisconnectAll(inside, (INodePort)owner.Items[^1]);
        harness.History.Undo();
        Assert.That(Labels(group), Is.EqualTo(new[] { renamed, renamed }));

        GraphNode Boundary(GroupNode node) => outputSide ? node.Group.Value.Output.Value! : node.Group.Value.Input.Value!;

        // Of the port inside, which is the last one there, and of its mirror outside.
        (string, string?)[] Labels(GroupNode node)
        {
            GraphNode boundary = Boundary(node);
            int mirror = (outputSide ? 0 : node.Group.Value.Output.Value!.Items.Count) + boundary.Items.Count - 1;
            return [.. new[] { boundary.Items[^1], node.Items[mirror] }.Select(port => (port.Name.Value, port.Display.Value?.GetName()))];
        }

        static GroupNode Reload(GroupNode node)
            => (GroupNode)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(node), node.GetType());
    }

    // #6252: the type of a port comes from an extension that is not loaded. The other ports lost their values as well.
    [Test]
    public void APortOfAMissingTypeIsSavedAsItWas([Values] bool outputSide)
    {
        GroupNode group = CreateGroupWithPorts(3, 3, out GroupOutput output, out _);
        GraphModel graph = group.FindHierarchicalParent<GraphModel>()!;
        var source = new RandomSingleNode();
        graph.Nodes.Add(source);
        for (int i = 3; i < 6; i++) ((IInputPort)group.Items[i]).Property!.SetValue((float)i);
        // One link is that of the port whose type is missing.
        graph.Connect((IInputPort)group.Items[4], source.Value);
        group.Group.Value.Nodes.Add(new RandomSingleNode());
        group.Group.Value.Connect((IInputPort)output.Items[1], group.Group.Value.Nodes.OfType<RandomSingleNode>().Single().Value);
        JsonObject saved = CoreSerializer.SerializeToJsonObject(graph), hidden = saved.DeepClone().AsObject();
        ForMissing(hidden, static type => "[Missing.Extension]" + type);

        GraphModel opened = Read(hidden);

        GroupNode without = opened.Nodes.OfType<GroupNode>().Single();
        Assert.That(without.Items.Select(port => port.Name.Value).ToArray(),
            Is.EqualTo(group.Items.Where((_, index) => index != (outputSide ? 1 : 4)).Select(port => port.Name.Value).ToArray()));
        Assert.That(without.Items.OfType<IInputPort>().Select(port => port.Property!.GetValue()), Is.EqualTo(outputSide ? new[] { 3f, 4f, 5f } : new[] { 3f, 5f }));
        Assert.That(JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(opened), hidden), Is.True);

        // Once the extension is back.
        JsonObject again = CoreSerializer.SerializeToJsonObject(opened);
        ForMissing(again, static type => type.Replace("[Missing.Extension]", "", StringComparison.Ordinal));
        GraphModel back = Read(again);
        Assert.That(JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(back), saved), Is.True);

        // Another port goes meanwhile, before the one whose type is missing.
        without.Group.Value.Output.Value!.Items.RemoveAt(0);
        JsonObject moved = JsonNode.Parse(CoreSerializer.SerializeToJsonString(opened).Replace("[Missing.Extension]", "", StringComparison.Ordinal))!.AsObject();
        Assert.That(Read(moved).Nodes.OfType<GroupNode>().Single().Items.OfType<IInputPort>().Select(port => (port.Name.Value, port.Property!.GetValue())),
            Is.EqualTo(group.Items.OfType<IInputPort>().Select(port => (port.Name.Value, port.Property!.GetValue()))));

        // A link goes with the node at its other end, whichever that is.
        GraphModel both = Read(hidden);
        NodeGraphMutationService.RemoveNodeCore(both, both.Nodes.OfType<GroupNode>().Single());
        Assert.That(both.AllConnections, Is.Empty);
        NodeGraphMutationService.RemoveNodeCore(opened, opened.Nodes.OfType<RandomSingleNode>().Single());
        Assert.That(CoreSerializer.SerializeToJsonObject(opened)["Nodes"]![0]!["Items"]![3]!["Connection"]!.GetValue<Guid>(), Is.EqualTo(Guid.Empty));

        void ForMissing(JsonObject json, Func<string, string> change)
        {
            JsonNode node = json["Nodes"]![0]!, boundary = node["node-tree"]!["Nodes"]![outputSide ? 0 : 1]!;
            foreach (JsonNode port in new[] { node["Items"]![outputSide ? 1 : 4]!, boundary["Items"]![1]! })
                port["$type"] = change(port["$type"]!.GetValue<string>());
        }

        static GraphModel Read(JsonObject json) => (GraphModel)CoreSerializer.DeserializeFromJsonObject(JsonNode.Parse(json.ToJsonString())!.AsObject(), typeof(GraphModel));
    }

    // The same for an input that the graph itself has, which the property panel shows as well.
    [Test]
    public void ARenamedInputOfTheGraphKeepsItsName()
    {
        var graph = new GraphModel();
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(graph);
        var layer = new LayerInputNode();
        var random = new RandomSingleNode();
        graph.Nodes.Add(layer);
        graph.Nodes.Add(random);
        using var harness = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(harness.History);
        string label = random.Maximum.Display.Value!.GetName()!;
        Assert.That(service.TryConnect(graph, layer, null, random, random.Maximum), Is.EqualTo(NodeConnectOutcome.PortAdded));
        Assert.That(Names(graph), Is.EqualTo(("Maximum", label, label)));
        Assert.That(Names(Reload(graph)), Is.EqualTo(("Maximum", label, label)));

        service.RenamePort((INodePort)layer.Items.Single(), "Speed");
        Assert.That(Names(graph), Is.EqualTo(("Speed", (string?)null, "Speed")));
        Assert.That(Names(Reload(graph)), Is.EqualTo(("Speed", (string?)null, "Speed")));
        harness.History.Undo();
        Assert.That(Names(graph), Is.EqualTo(("Maximum", label, label)));

        static (string, string?, string) Names(GraphModel graph)
        {
            INodeMember port = graph.Nodes.OfType<LayerInputNode>().Single().Items.Single();
            return (port.Name.Value, port.Display.Value?.GetName(), port.Property!.DisplayName);
        }

        static GraphModel Reload(GraphModel graph)
            => (GraphModel)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(graph), typeof(GraphModel));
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
    private static GroupNode CreateAttachedGroup() => CreateAttachedGroup(new GroupNode());

    private static GroupNode CreateAttachedGroup(GroupNode group)
    {
        var graph = new GraphModel();
        graph.Nodes.Add(group);
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(graph);
        return group;
    }
}
