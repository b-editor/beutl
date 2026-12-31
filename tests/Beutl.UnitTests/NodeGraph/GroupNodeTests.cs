using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Collections;
using Beutl.Editor.Services;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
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
    // input and an output of one name, and a group can.
    [Test]
    public void AnUnknownIdGoesToThePortOfItsType([Values("repeat", "replay", "group")] string kind, [Values] bool input)
    {
        GroupNode node = CreateNodeWithASharedName(kind);
        INodeMember named = input ? node.Items.OfType<IInputPort>().First() : node.Items.OfType<IOutputPort>().First();
        INodeMember other = node.Items.Single(port => port.Name.Value == named.Name.Value && port != named);
        Guid otherId = other.Id.Value;
        JsonObject entry = CoreSerializer.SerializeToJsonObject(named);
        entry.WriteDiscriminator(named.GetType());
        var id = Guid.NewGuid();
        entry["Id"] = id.ToString();

        CoreSerializer.PopulateFromJsonObject(node, new JsonObject { ["Items"] = new JsonArray(entry) });

        Assert.That(named.Id.Value, Is.EqualTo(id));
        Assert.That(other.Id.Value, Is.EqualTo(otherId));
    }

    // A patch inserts a port as a new entry; the port another entry names by its Id takes it not.
    [Test]
    public void APortNamedByItsIdTakesNoOtherEntry([Values("repeat", "replay", "group")] string kind, [Values] bool input)
    {
        GroupNode node = CreateNodeWithASharedName(kind);
        INodeMember named = input ? node.Items.OfType<IInputPort>().First() : node.Items.OfType<IOutputPort>().First();
        Guid[] ids = [.. node.Items.Select(port => port.Id.Value)];
        var entries = new JsonArray();
        foreach (INodeMember port in node.Items)
            entries.Add(CoreSerializer.SerializeToJsonObject(port));
        JsonObject extra = CoreSerializer.SerializeToJsonObject(named);
        extra.WriteDiscriminator(named.GetType());
        extra["Id"] = Guid.NewGuid().ToString();
        entries.Add(extra);

        CoreSerializer.PopulateFromJsonObject(node, new JsonObject { ["Items"] = entries });

        Assert.That(node.Items.Select(port => port.Id.Value), Is.EqualTo(ids));
    }

    // An entry renames the port that it names by its Id.
    [Test]
    public void AnEntryRenamesThePortItNamesByItsId([Values] bool input)
    {
        GroupNode group = CreateNodeWithASharedName("group");
        INodeMember named = input ? group.Items.OfType<IInputPort>().First() : group.Items.OfType<IOutputPort>().First();
        var entry = new JsonObject { ["Id"] = named.Id.Value.ToString(), ["Name"] = "Renamed" };

        CoreSerializer.PopulateFromJsonObject(group, new JsonObject { ["Items"] = new JsonArray(entry) });

        Assert.That(group.Items.Single(port => port.Name.Value == "Renamed"), Is.SameAs(named));
    }

    // A read that adds a port to a boundary node, with the name of one the node has, adds it and leaves that one.
    [Test]
    public void ASecondBoundaryPortOfOneNameIsAdded()
    {
        var input = new GroupInput();
        INodeMember first = CreatePort(false, "X");
        input.Items.Add(first);
        Guid id = first.Id.Value;
        JsonObject kept = CoreSerializer.SerializeToJsonObject(first);
        kept.WriteDiscriminator(first.GetType());
        var added = (JsonObject)kept.DeepClone();
        var addedId = Guid.NewGuid();
        added["Id"] = addedId.ToString();

        CoreSerializer.PopulateFromJsonObject(input, new JsonObject { ["Items"] = new JsonArray(kept, added) });

        Assert.That(input.Items.Select(port => port.Id.Value), Is.EqualTo(new[] { id, addedId }));
        Assert.That(input.Items[0], Is.SameAs(first));
    }

    // A load finds the ports that a node builds by their names, so an entry renames none of them: what was saved under
    // another name would not be found again.
    [Test]
    public void AnEntryRenamesNoPortThatALoadFindsByName([Values("repeat", "text")] string kind)
    {
        GraphNode node = kind == "repeat" ? new ShaderRepeatNode() : new TextNode();
        INodeMember named = node.Items.Single(port => port.Name.Value == (kind == "repeat" ? "Count" : "Size"));
        string name = named.Name.Value;
        var entry = new JsonObject { ["Id"] = named.Id.Value.ToString(), ["Name"] = "Caption" };

        CoreSerializer.PopulateFromJsonObject(node, new JsonObject { ["Items"] = new JsonArray(entry) });

        Assert.That(named.Name.Value, Is.EqualTo(name));
    }

    // An entry that is no object, has no Name, or has the name of no port, is read into no port.
    [Test]
    public void AnEntryOfNoPortIsReadNowhere()
    {
        var loop = new ShaderRepeatNode();
        Guid[] ids = [.. loop.Items.Select(port => port.Id.Value)];
        var unnamed = new JsonObject { ["Id"] = loop.Count.Id.Value.ToString(), ["Setter"] = 8 };
        var stranger = new JsonObject { ["Name"] = "Gone", ["Setter"] = 9 };

        CoreSerializer.PopulateFromJsonObject(loop,
            new JsonObject { ["Items"] = new JsonArray(null, "Count", unnamed, stranger) });

        Assert.That(loop.Count.Property!.GetValue(), Is.EqualTo(1));
        Assert.That(loop.Items.Select(port => port.Id.Value), Is.EqualTo(ids));
    }

    // A load finds ports by name only, as they are all new, and gives ports of one name their places, whether the name is
    // two inputs' or also the loop's own.
    [Test]
    public void ALoadKeepsPortsOfOneNameInPlace([Values("repeat", "replay", "group")] string kind)
    {
        GroupNode node = CreateNodeWithASharedName(kind);
        GroupInput boundary = node.Group.Value.Input.Value!;
        boundary.Items.Add(new GroupInput.GroupInputPort<int> { Name = { Value = "Count" } });
        boundary.Items.Add(new GroupInput.GroupInputPort<int> { Name = { Value = "Count" } });
        int value = 1;
        foreach (DefaultInputPort<int> port in node.Items.OfType<DefaultInputPort<int>>())
            port.GetProperty()!.SetValue(value++);
        var animation = new KeyFrameAnimation<int>();
        animation.KeyFrames.Add(new KeyFrame<int> { Value = { Value = 5 }, KeyTime = { Value = default } });
        node.Items.OfType<DefaultInputPort<int>>().First().GetProperty()!.Animation = animation;

        var loaded = (GroupNode)CoreSerializer.DeserializeFromJsonObject(
            CoreSerializer.SerializeToJsonObject(node), typeof(GroupNode));

        Assert.That(loaded.Items.Select(port => CoreSerializer.SerializeToJsonObject(port).ToJsonString()),
            Is.EqualTo(node.Items.Select(port => CoreSerializer.SerializeToJsonObject(port).ToJsonString())));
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

    // A node with an input and an output of one name: a loop's Image, or a group's Value.
    private static GroupNode CreateNodeWithASharedName(string kind)
    {
        if (kind == "repeat") return new ShaderRepeatNode();
        if (kind == "replay") return new ShaderReplayNode();
        GroupNode group = CreateAttachedGroup();
        group.Group.Value.Nodes.Add(new GroupOutput());
        group.Group.Value.Nodes.Add(new GroupInput());
        group.Group.Value.Output.Value!.Items.Add(CreatePort(true, "Value"));
        group.Group.Value.Input.Value!.Items.Add(CreatePort(false, "Value"));
        return group;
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
