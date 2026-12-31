using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes.Shaders;

/// <summary>Which iteration of a loop is being evaluated.</summary>
/// <param name="Time">Seconds on the node's own clock, like <see cref="Utilities.TimeNode"/>.</param>
internal readonly record struct ShaderLoopStep(int Index, int Count, double Time, double Delta);

/// <summary>A group that runs repeatedly: each state output feeds the state input of the same position.</summary>
/// <remarks>Evaluating the group only builds wire values, so the loop needs no recording of its own. What
/// its outputs carry is recorded when something asks for them, through one value per iteration.</remarks>
public abstract partial class ShaderLoopNode : GroupNode, IShaderPictureOwner
{
    private ShaderErrorReports? _errors;

    private protected ShaderLoopNode()
    {
        var input = new ShaderLoopInput();
        var output = new ShaderLoopOutput();
        var info = new ShaderLoopInfoNode();
        var state = new GroupInput.GroupInputPort<ShaderGraphValue<ShaderImage>>
        {
            Name = { Value = "Image" },
            Display = { Value = ShaderPortDisplays.Get("Image") }
        };
        var next = new GroupOutput.GroupOutputPort<ShaderGraphValue<ShaderImage>>
        {
            Name = { Value = "Image" },
            Display = { Value = ShaderPortDisplays.Get("Image") }
        };
        input.Items.Add(state);
        output.Items.Add(next);
        Group.Value.Nodes.Add(input);
        Group.Value.Nodes.Add(output);
        Group.Value.Nodes.Add(info);
        input.Position.Value = (20, 20);
        info.Position.Value = (20, 200);
        output.Position.Value = (360, 20);
        MirrorBoundaryPorts();
    }

    public NodeMonitor<string?> Error { get; private protected set; } = null!;

    private ShaderErrorReports Errors => _errors ??= new ShaderErrorReports(Error);

    void IShaderPictureOwner.ReportPictureFailure(object picture, string? message) => Errors.ReportPicture(picture, message);

    void IShaderPictureOwner.WithdrawPictureFailure(object picture) => Errors.WithdrawPicture(picture);

    public override void Deserialize(ICoreSerializationContext context)
    {
        // What the constructor mirrored belongs to the group the save is about to replace. A read without node-tree
        // keeps the group, and nothing would mirror its ports again.
        if (context.Contains("node-tree")) Items.RemoveRange(0, Items.Count - FixedPortCount);

        base.Deserialize(context);
    }

    // With node-tree the ports are built anew, and the entries are read as in any group.
    private protected override void ReadItems(ICoreSerializationContext context, JsonArray itemsArray)
    {
        if (context.Contains("node-tree")) base.ReadItems(context, itemsArray);
        else ReadIntoNamedPorts(itemsArray);
    }

    private protected override void ReadItemsByPlace(ICoreSerializationContext context, JsonArray itemsArray)
    {
        if (context.Contains("node-tree")) base.ReadItemsByPlace(context, itemsArray);
    }

    // Without node-tree the ports stay, and the entries may name only some of them. Each goes to the port with its Id, else
    // to one of its name and $type, else to one of its name. A free port is taken first; where only ports that entries name
    // by Id fit, as for a value that a patch writes by name, it is written after those entries and leaves the port its Id.
    // The search starts at the end: ports of one name keep their order, and a lone entry takes the loop's own port, which
    // follows the mirrored ones.
    private void ReadIntoNamedPorts(JsonArray itemsArray)
    {
        JsonObject[] entries = [.. itemsArray.OfType<JsonObject>()];
        var ports = new INodeMember?[entries.Length];
        List<INodeMember> free = [.. Items];
        for (int i = 0; i < entries.Length; i++)
        {
            if (!Guid.TryParse(entries[i][nameof(Id)]?.ToString(), out Guid id)) continue;
            // A free one first: a damaged save can give two ports one Id, and each then takes an entry.
            ports[i] = free.Find(port => port.Id.Value == id) ?? Items.FirstOrDefault(port => port.Id.Value == id);
            if (ports[i] is { } found) free.Remove(found);
        }

        INodeMember[] taken = [.. Items.Except(free)];
        var again = new bool[entries.Length];
        Match(static (entry, port) => port.GetType() == entry.GetDiscriminator());
        Match(static (_, _) => true);

        // Those written into a port that another entry has come last.
        foreach (bool last in (bool[])[false, true])
        {
            for (int i = 0; i < entries.Length; i++)
            {
                if (ports[i] is not { } port || again[i] != last) continue;
                JsonObject entry = entries[i].DeepClone().AsObject();
                if (last) entry.Remove(nameof(Id));
                // A load finds the loop's own ports by name, so no entry renames them.
                if (Items.IndexOf(port) >= Items.Count - FixedPortCount) entry.Remove(nameof(Name));
                CoreSerializer.PopulateFromJsonObject(port, entry);
            }
        }

        void Match(Func<JsonObject, INodeMember, bool> fits)
        {
            for (int i = entries.Length - 1; i >= 0; i--)
            {
                if (ports[i] is not null || !entries[i].TryGetPropertyValueAsJsonValue(nameof(Name), out string? name))
                    continue;
                bool Named(INodeMember port) => port.Name.Value == name && fits(entries[i], port);
                if (free.FindLast(Named) is { } unused)
                {
                    free.Remove(unused);
                    ports[i] = unused;
                }
                else if (Array.FindLast(taken, Named) is { } used)
                {
                    ports[i] = used;
                    again[i] = true;
                }
            }
        }
    }

    /// <summary>Whether a node inside holds pictures, which stay the same render node from one evaluation to the next.</summary>
    /// <remarks>One set of such nodes would be every iteration's picture at once, and the next iteration would take
    /// the last one's picture as its own input, so these iterations each need their own.</remarks>
    private static bool HoldsPictures(GraphGroup group)
        => group.EnumerateGraphs()
            .SelectMany(graph => graph.Nodes)
            .SelectMany(node => node.EnumerateMembers())
            .Any(member => member.AssociatedType is { } type && typeof(RenderNode).IsAssignableFrom(type));

    /// <summary>The states whose next value can lead back to the last one without passing a picture.</summary>
    /// <remarks>Recording such a state records the one before it, and so on back through every iteration, unless the
    /// loop records them in order first. A way back through a picture stops there: the picture records its own
    /// graph. The search follows wires into and out of groups inside; a loop inside could hide either, so reaching
    /// one counts as a way back.</remarks>
    private static bool[] ChainedStates(GraphGroup group, int count)
    {
        var sources = new Dictionary<IInputPort, List<IOutputPort>>(ReferenceEqualityComparer.Instance);
        foreach (Connection connection in group.EnumerateGraphs().SelectMany(graph => graph.AllConnections))
        {
            if (connection.Input.Value.Value is not IInputPort input || connection.Output.Value.Value is not IOutputPort output)
                continue;
            if (!sources.TryGetValue(input, out List<IOutputPort>? list))
                sources.Add(input, list = []);
            list.Add(output);
        }

        var chained = new bool[count];
        if (group.Output.Value is not { } loopOutput) return chained;
        for (int i = 0; i < count && i < loopOutput.Items.Count; i++)
        {
            if (loopOutput.Items[i] is not IInputPort start) continue;
            var visited = new HashSet<IInputPort>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<IInputPort>();
            pending.Push(start);
            while (!chained[i] && pending.TryPop(out IInputPort? port))
            {
                if (!visited.Add(port)) continue;
                if (port.AssociatedType is { } type && typeof(RenderNode).IsAssignableFrom(type)) continue;
                if (!sources.TryGetValue(port, out List<IOutputPort>? outputs)) continue;
                foreach (IOutputPort output in outputs)
                {
                    // A picture's producer is a picture too, whatever its other inputs read.
                    if (output.AssociatedType is { } produced && typeof(RenderNode).IsAssignableFrom(produced)) continue;
                    GraphNode? node = output.FindHierarchicalParent<GraphNode>();
                    if (node is ShaderLoopInput || node is ShaderLoopNode)
                    {
                        chained[i] = true;
                        break;
                    }

                    if (node is GroupNode inner)
                    {
                        // Out of a group: on from what reaches its way out inside.
                        int index = inner.Items.IndexOf(output);
                        if (inner.Group.Value.Output.Value is { } boundary && index >= 0 && index < boundary.Items.Count
                            && boundary.Items[index] is IInputPort inside)
                            pending.Push(inside);
                        continue;
                    }

                    if (node is GroupInput groupInput)
                    {
                        // Into a group: on from what reaches the group's own input outside.
                        if (groupInput.FindHierarchicalParent<GraphGroup>()?.HierarchicalParent is GroupNode owner)
                        {
                            int index = groupInput.Items.IndexOf(output) + (owner.Group.Value.Output.Value?.Items.Count ?? 0);
                            if (index >= 0 && index < owner.Items.Count && owner.Items[index] is IInputPort outside)
                                pending.Push(outside);
                        }

                        continue;
                    }

                    if (node == null) continue;
                    foreach (IInputPort next in node.EnumerateMembers().OfType<IInputPort>())
                        pending.Push(next);
                }
            }
        }

        return chained;
    }

    public partial class Resource
    {
        // Far past what a frame can render; the check exists so a mistyped time reports instead of hanging.
        private const int MaximumSteps = 100_000;

        // The graphs of the iterations after the first, which uses the group's own, when the body holds pictures.
        private readonly List<GraphSnapshot> _stepSnapshots = [];
        private bool _stepTopologyChanged;

        public override void Initialize(GraphCompositionContext context)
        {
            base.Initialize(context);
            RequireOriginal().Group.Value.TopologyChanged += OnStepTopologyChanged;
        }

        public override void Uninitialize()
        {
            RequireOriginal().Group.Value.TopologyChanged -= OnStepTopologyChanged;
            TrimStepSnapshots(0);
            base.Uninitialize();
        }

        // An edit raises this on the document thread while a render may be growing or trimming the list, so only the
        // render thread, which owns the list, marks the snapshots.
        private void OnStepTopologyChanged(object? sender, EventArgs e) => Volatile.Write(ref _stepTopologyChanged, true);

        private GraphSnapshot StepSnapshot(GraphSnapshot first, int index, GraphGroup group, GraphCompositionContext context)
        {
            if (index == 0) return first;
            if (Interlocked.Exchange(ref _stepTopologyChanged, false))
            {
                foreach (GraphSnapshot built in _stepSnapshots)
                    built.MarkDirty();
            }

            while (_stepSnapshots.Count < index)
                _stepSnapshots.Add(new GraphSnapshot());
            GraphSnapshot snapshot = _stepSnapshots[index - 1];
            snapshot.Build(group, context);
            return snapshot;
        }

        private void TrimStepSnapshots(int count)
        {
            for (int i = _stepSnapshots.Count - 1; i >= count; i--)
            {
                GraphSnapshot snapshot = _stepSnapshots[i];
                _stepSnapshots.RemoveAt(i);
                snapshot.Dispose();
            }
        }

        /// <summary>The iterations to evaluate, or null with a message for a request that cannot run.</summary>
        private protected abstract ShaderLoopStep[]? GetSteps(GraphCompositionContext context, out string? error);

        private protected static string TooManySteps(long count)
            => string.Format(NodeGraphStrings.ShaderError_TooManySteps, count, MaximumSteps);

        private protected static bool IsTooMany(long count) => count > MaximumSteps;

        public override void Update(GraphCompositionContext context)
        {
            ShaderLoopNode node = RequireOriginal();
            if (InnerSnapshot is not { } snapshot) return;

            GraphGroup group = node.Group.Value;
            snapshot.Build(group, context);
            GroupInput? inputNode = group.Input.Value;
            GroupOutput? outputNode = group.Output.Value;
            int inputCount = Math.Min(inputNode?.Items.Count ?? 0, MirroredInputValues.Length);
            int outputCount = MirroredOutputCount;

            var states = new IItemValue[inputCount];
            for (int i = 0; i < inputCount; i++)
            {
                states[i] = inputNode!.Items[i].CreateItemValue();
                states[i].PropagateFrom(MirroredInputValues[i]);
            }

            ShaderLoopStep[]? steps = GetSteps(context, out string? error);
            node.Errors.ReportOwn(error);
            bool ownGraphs = HoldsPictures(group);
            // Sharing one graph, a state's next value is recorded only through the wires, so all are recorded in order.
            bool[] chained = ownGraphs ? ChainedStates(group, Math.Min(inputCount, outputCount)) : [];
            TrimStepSnapshots(ownGraphs && steps != null ? Math.Max(steps.Length - 1, 0) : 0);
            try
            {
                var ordered = new List<IShaderGraphValue>();
                if (steps is { Length: > 0 })
                {
                    var stepContext = new GraphCompositionContext(context.Time)
                    {
                        Resource = this,
                        Snapshot = context.Snapshot,
                        Outer = context.Outer
                    };
                    stepContext.Inherit(context);
                    // A pass can run at a time of its own, so the one on screen is pinned before it moves.
                    stepContext.DisplayTime = context.DisplayedTime;
                    GraphSnapshot current = snapshot;
                    int outputSlot = -1;
                    for (int index = 0; index < steps.Length; index++)
                    {
                        ShaderLoopStep step = steps[index];
                        if (index == 0 || ownGraphs)
                        {
                            current = ownGraphs ? StepSnapshot(snapshot, index, group, context) : snapshot;
                            outputSlot = current.FindSlotIndex(outputNode);
                            var inputResource = current.GetResource(current.FindSlotIndex(inputNode)) as GroupInput.Resource;
                            inputResource?.OuterInputValues = states;
                        }

                        stepContext.Time = StepTime(node, context, step);
                        stepContext.LoopStep = step;
                        current.Evaluate(stepContext);
                        for (int i = 0; i < Math.Min(inputCount, outputCount); i++)
                        {
                            // A state nothing writes keeps its value.
                            if (current.HasInputConnection(outputSlot, i)
                                && current.GetItemValue(outputSlot, i) is { } next)
                                states[i].PropagateFrom(next);
                        }

                        for (int i = 0; i < states.Length; i++)
                        {
                            // A state that reads the last one only through a picture records nothing of the iterations
                            // before it. Recording it early would draw its pictures once more and let the first one,
                            // not the last, decide what the result covers.
                            if (ownGraphs && (i >= chained.Length || !chained[i])) continue;
                            if (states[i].GetBoxed() is IShaderGraphValue value and not ShaderPictureValue)
                                ordered.Add(value);
                        }
                    }

                    for (int i = Math.Min(inputCount, outputCount); i < outputCount; i++)
                    {
                        if (current.GetItemValue(outputSlot, i) is { } last)
                            ItemValues[i].PropagateFrom(last);
                    }
                }

                // Recording state by state, in iteration order, keeps the depth of the call
                // stack to one iteration; a long replay would otherwise overflow it.
                for (int i = 0; i < Math.Min(inputCount, outputCount); i++)
                {
                    ItemValues[i].PropagateFrom(states[i].GetBoxed() is IShaderGraphValue value && ordered.Count > 0
                        ? (IItemValue)new ItemValue<object?> { Value = value.After(ordered) }
                        : states[i]);
                }
            }
            finally
            {
                foreach (IItemValue state in states)
                    state.Dispose();
            }
        }

        private protected virtual MediaTime StepTime(ShaderLoopNode node, GraphCompositionContext context, ShaderLoopStep step)
            => context.Time;
    }
}

/// <summary>Records its contents the given number of times.</summary>
public partial class ShaderRepeatNode : ShaderLoopNode
{
    public ShaderRepeatNode()
    {
        Count = AddInput<int>("Count", ShaderPortDisplays.Get("Count"));
        Count.Property?.SetValue(1);
        Error = AddTextMonitor("Error", NodePortDisplays.Error);
    }

    public InputPort<int> Count { get; }

    private protected override int FixedPortCount => 2;

    public partial class Resource
    {
        private protected override ShaderLoopStep[]? GetSteps(GraphCompositionContext context, out string? error)
        {
            int count = Math.Max(Count, 0);
            if (IsTooMany(count))
            {
                error = TooManySteps(count);
                return null;
            }

            error = null;
            var steps = new ShaderLoopStep[count];
            double time = (context.Time - RequireOriginal().Start).ToSeconds();
            for (int i = 0; i < count; i++)
                steps[i] = new(i, count, time, 0);
            return steps;
        }
    }
}

/// <summary>Rebuilds a simulation from its start for the requested time, in fixed steps, so a seek gives the same picture as playing.</summary>
public partial class ShaderReplayNode : ShaderLoopNode
{
    public ShaderReplayNode()
    {
        Time = AddInput<object?>("Time", NodePortDisplays.Time);
        StepsPerSecond = AddInput<double>("StepsPerSecond", ShaderPortDisplays.Get("StepsPerSecond"));
        StepsPerSecond.Property?.SetValue(60d);
        ResetTime = AddInput<double>("ResetTime", ShaderPortDisplays.Get("ResetTime"));
        Error = AddTextMonitor("Error", NodePortDisplays.Error);
    }

    /// <summary>The time to reach, in seconds. It takes a connection only: left alone, it is the time being rendered.</summary>
    public InputPort<object?> Time { get; }

    public InputPort<double> StepsPerSecond { get; }

    public InputPort<double> ResetTime { get; }

    private protected override int FixedPortCount => 4;

    public partial class Resource
    {
        // Past this a TimeSpan runs out of range, well before any loop could finish.
        private const double MaximumSeconds = 100_000_000;

        private protected override ShaderLoopStep[]? GetSteps(GraphCompositionContext context, out string? error)
        {
            double target;
            try
            {
                target = Time is IConvertible connected
                    ? connected.ToDouble(CultureInfo.InvariantCulture)
                    : (context.Time - RequireOriginal().Start).ToSeconds();
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                error = NodeGraphStrings.ShaderError_InvalidReplayTime;
                return null;
            }

            if (!(StepsPerSecond > 0) || !double.IsFinite(StepsPerSecond) || !double.IsFinite(target) || !double.IsFinite(ResetTime)
                || Math.Abs(target) > MaximumSeconds || Math.Abs(ResetTime) > MaximumSeconds || 1 / StepsPerSecond > MaximumSeconds)
            {
                error = NodeGraphStrings.ShaderError_InvalidReplayTime;
                return null;
            }

            TimeSpan time = TimeSpan.FromSeconds(target);
            TimeSpan step = TimeSpan.FromSeconds(1 / StepsPerSecond);
            TimeSpan reset = TimeSpan.FromSeconds(ResetTime);
            if (step.Ticks <= 0)
            {
                error = NodeGraphStrings.ShaderError_InvalidReplayTime;
                return null;
            }

            long count = ShaderGraphBuilder.CountReplaySteps(time, step, reset, out _);
            if (IsTooMany(count))
            {
                error = TooManySteps(count);
                return null;
            }

            error = null;
            var steps = new ShaderLoopStep[count];
            foreach (ShaderTimeStep s in ShaderGraphBuilder.ReplaySteps(time, step, reset))
                steps[s.Index] = new(s.Index, steps.Length, s.Time.TotalSeconds, s.Delta.TotalSeconds);
            return steps;
        }

        // Inner animations read the time the step stands for, not the frame being rendered.
        private protected override MediaTime StepTime(ShaderLoopNode node, GraphCompositionContext context, ShaderLoopStep step)
            => node.Start + MediaTime.FromSeconds(step.Time);
    }
}

/// <summary>Where a loop's state comes in. A new state also gets its way out, and keeps its value until that is connected.</summary>
public partial class ShaderLoopInput : GroupInput
{
    public ShaderLoopInput()
    {
        Items.CollectionChanged += OnItemsChanged;
    }

    public override bool AddNodePort(INodePort port, [NotNullWhen(true)] out Connection? connection)
    {
        if (!base.AddNodePort(port, out connection)) return false;
        if (this.FindHierarchicalParent<GraphGroup>()?.Output.Value is ShaderLoopOutput output
            && Items[^1] is IOutputPort state)
            ShaderLoopBoundary.AddPartner(output, state, typeof(GroupOutput.GroupOutputPort<>));
        return true;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Remove && !HistoryReplay.IsActive
            && this.FindHierarchicalParent<GraphGroup>() is { Output.Value: ShaderLoopOutput output } group)
            ShaderLoopBoundary.RemovePartner(group, output, Items.Count, e.OldStartingIndex);
    }
}

/// <summary>Where a loop's state goes out, to the next iteration and finally to the loop's outputs.</summary>
public partial class ShaderLoopOutput : GroupOutput
{
    public ShaderLoopOutput()
    {
        Items.CollectionChanged += OnItemsChanged;
    }

    public override bool AddNodePort(INodePort port, [NotNullWhen(true)] out Connection? connection)
    {
        if (!base.AddNodePort(port, out connection)) return false;
        if (this.FindHierarchicalParent<GraphGroup>()?.Input.Value is ShaderLoopInput input
            && Items[^1] is IInputPort next)
            ShaderLoopBoundary.AddPartner(input, next, typeof(GroupInput.GroupInputPort<>));
        return true;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Remove && !HistoryReplay.IsActive
            && this.FindHierarchicalParent<GraphGroup>() is { Input.Value: ShaderLoopInput input } group)
            ShaderLoopBoundary.RemovePartner(group, input, Items.Count, e.OldStartingIndex);
    }
}

internal static class ShaderLoopBoundary
{
    // Adds to one boundary node the port that pairs with source on the other: the state a way out writes, or the way out
    // of a state.
    public static void AddPartner(GraphNode partner, INodeMember source, Type openPortType)
    {
        var port = (INodeMember)Activator.CreateInstance(openPortType.MakeGenericType(source.AssociatedType!))!;
        port.Name.Value = source.Name.Value;
        port.Display.Value = source.Display.Value;
        partner.Items.Add(port);
    }

    // The partner holds one more port than the node that lost one, unless it is the partner following.
    public static void RemovePartner(GraphGroup group, GraphNode partner, int remaining, int index)
    {
        if (partner.Items.Count != remaining + 1 || index >= partner.Items.Count) return;
        INodeMember port = partner.Items[index];
        group.DisconnectPort(port);
        partner.Items.Remove(port);
    }
}

/// <summary>The iteration being evaluated: its number and, in a replay, the time it stands for.</summary>
public partial class ShaderLoopInfoNode : GraphNode
{
    public ShaderLoopInfoNode()
    {
        Index = AddOutput<int>("Index", ShaderPortDisplays.Get("Index"));
        Count = AddOutput<int>("Count", ShaderPortDisplays.Get("Count"));
        Time = AddOutput<float>("Time", NodePortDisplays.Time);
        Delta = AddOutput<float>("Delta", ShaderPortDisplays.Get("Delta"));
    }

    public OutputPort<int> Index { get; }

    public OutputPort<int> Count { get; }

    public OutputPort<float> Time { get; }

    public OutputPort<float> Delta { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            ShaderLoopStep step = context.LoopStep ?? default;
            Index = step.Index;
            Count = step.Count;
            Time = (float)step.Time;
            Delta = (float)step.Delta;
        }
    }
}
