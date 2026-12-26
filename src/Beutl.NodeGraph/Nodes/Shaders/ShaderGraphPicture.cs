using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes.Group;

namespace Beutl.NodeGraph.Nodes.Shaders;

/// <summary>A node that can say why the picture made from its image output failed.</summary>
internal interface IShaderPictureOwner
{
    void ReportPictureFailure(object picture, string? message);

    /// <summary>Takes back what <paramref name="picture"/> said, once the node no longer makes it.</summary>
    void WithdrawPictureFailure(object picture);
}

/// <summary>What a node's error monitor shows: its own problem first, then why the picture made from it failed.</summary>
/// <remarks>Kept apart because each is cleared on its own schedule, and sharing one value would make it flicker.</remarks>
internal sealed class ShaderErrorReports(NodeMonitor<string?> monitor)
{
    private string? _own;
    private string? _picture;

    // Two pictures can be made from one node, and the last to speak is shown.
    private object? _pictureSource;

    public void ReportOwn(string? message)
    {
        _own = message;
        Show();
    }

    public void ReportPicture(object? source, string? message)
    {
        _picture = message;
        _pictureSource = source;
        Show();
    }

    // A picture that is gone takes back what it said, unless another has spoken since.
    public void WithdrawPicture(object source)
    {
        if (!ReferenceEquals(_pictureSource, source))
            return;
        _picture = null;
        _pictureSource = null;
        Show();
    }

    private void Show()
    {
        string? shown = _own ?? _picture;
        if (monitor.Value != shown)
            monitor.Value = shown;
    }
}

/// <summary>The picture form of an image wire: one recording of what the wire reaches, run over the pictures it reads.</summary>
/// <remarks>This is the boundary of a recording. A wire can be followed into any number of passes, but each output
/// that ends in a picture records and runs them once more.</remarks>
internal sealed class ShaderGraphPicture : IWirePicture
{
    private readonly ShaderGraphEffect _effect = new();

    // A render reports what it ran into on its own thread, which can be after the picture is gone.
    private readonly object _reportGate = new();
    private ShaderGraphEffect.Resource? _effectResource;
    private ShaderGraphRenderNode? _renderNode;
    private Exception? _recordingFailure;
    private string? _executionError;
    private IShaderPictureOwner? _explainer;
    private bool _disposed;

    public RenderNode? RenderNode => _renderNode;

    public bool HasFailed => _recordingFailure != null || _executionError != null;

    public void Update(
        ShaderGraphValue<ShaderImage> image,
        GraphNode owner,
        INodeMember output,
        GraphCompositionContext context
    )
    {
        IShaderPictureOwner? explainer = FindExplainer(owner, output, image, context);
        ShaderGraphDescription? description = null;
        RenderNode? source = null;
        IReadOnlyList<RenderNode> externals = [];
        _recordingFailure = null;
        bool recorded = false;
        try
        {
            description = ShaderGraphRecordingContext.Build(image, out source, out externals);
            recorded = IsRecorded(description);
            if (!recorded)
                ShaderGraphPreflight.Validate(description);
        }
        catch (Exception ex)
        {
            description = null;
            source = null;
            externals = [];
            _recordingFailure = ex;
        }

        // What a render refused stands until a graph runs, which takes the renderer to find out.
        if (description == null)
            _executionError = null;
        Report(explainer);

        // The same graph again keeps what the renderer has cached for it.
        if (!recorded)
        {
            description?.ExecutionObserver = OnExecuted;
            _effect.Description.Value = description;
        }

        bool changed = false;
        ResourceReconciler.ReconcileResource(context, _effect, ref _effectResource, ref changed);
        _renderNode ??= new ShaderGraphRenderNode(_effectResource!);
        _renderNode.Update(_effectResource!);
        _renderNode.SetGraph(_effect.Description.Value, source, externals);
    }

    private bool IsRecorded(ShaderGraphDescription description) =>
        _effect.Description.Value?.OutputIdentity.Equals(description.OutputIdentity) == true;

    private void OnExecuted(Exception? failure)
    {
        _executionError = failure?.Message;
        Report(_explainer);
    }

    // Says on the node that explains this picture why it failed, and takes back what it said on another one.
    private void Report(IShaderPictureOwner? explainer)
    {
        lock (_reportGate)
        {
            if (_disposed)
                return;
            if (!ReferenceEquals(_explainer, explainer))
                _explainer?.WithdrawPictureFailure(this);
            _explainer = explainer;
            string? message =
                _recordingFailure is ShaderPassFailureException ? null : _recordingFailure?.Message ?? _executionError;
            explainer?.ReportPictureFailure(this, message);
        }
    }

    // The node whose output became the picture, or, behind nodes that only hand it on, the node that made it: a plain
    // group leads to the node inside, and any other node back along the input that holds the same value, which for a
    // group's input is one of the group's own.
    private static IShaderPictureOwner? FindExplainer(
        GraphNode node,
        INodeMember output,
        object wire,
        GraphCompositionContext context
    )
    {
        GraphSnapshot snapshot = context.Snapshot;
        GraphCompositionContext? outer = context.Outer;
        while (node is not IShaderPictureOwner)
        {
            (GraphNode Node, INodeMember Output)? next;
            if (node is GroupNode group && group.FindInnerSource(output) is { } inner)
            {
                outer = snapshot.GetContext(snapshot.FindSlotIndex(group));
                if (outer?.Resource is not GroupNode.Resource { InnerSnapshot: { } body })
                    return null;

                snapshot = body;
                next = inner;
            }
            else if (node is GroupInput && outer is not null)
            {
                snapshot = outer.Snapshot;
                next = FindHandedOn(outer.Resource.RequireOriginal(), wire, snapshot);
                outer = outer.Outer;
            }
            else
            {
                next = FindHandedOn(node, wire, snapshot);
            }

            if (next is not { } step)
                return null;
            (node, output) = step;
        }

        return (IShaderPictureOwner)node;
    }

    private static (GraphNode Node, INodeMember Output)? FindHandedOn(
        GraphNode node,
        object wire,
        GraphSnapshot snapshot
    )
    {
        int slot = snapshot.FindSlotIndex(node);
        for (int i = 0; slot >= 0 && i < node.Items.Count; i++)
        {
            if (
                node.Items[i] is IInputPort port
                && ReferenceEquals(snapshot.GetItemValue(slot, i)?.GetBoxed(), wire)
                && FindSource(port) is { } source
            )
            {
                return source;
            }
        }

        return null;
    }

    private static (GraphNode Node, INodeMember Output)? FindSource(IInputPort port) =>
        port.Connection.Value.Value is { } connection
        && connection.Output.Value.Value is INodeMember source
        && source.FindHierarchicalParent<GraphNode>() is { } node
            ? (node, source)
            : null;

    public void Dispose()
    {
        // The output no longer makes this picture, so what the picture failed on no longer stands.
        lock (_reportGate)
        {
            _disposed = true;
            _explainer?.WithdrawPictureFailure(this);
            _explainer = null;
        }

        _renderNode?.Dispose();
        _renderNode = null;
        _effectResource?.Dispose();
        _effectResource = null;
    }
}

/// <summary>Runs a recorded graph over the picture it treats as its source, with the other pictures it reads.</summary>
/// <remarks>Pictures are children, so that a change in one is seen and each is recorded where the graph sits: in an
/// effect, reading what the effect was given.</remarks>
internal sealed class ShaderGraphRenderNode(FilterEffect.Resource effect) : FilterEffectRenderNode(effect)
{
    private ShaderGraphDescription? _description;
    private RenderNode? _source;
    private IReadOnlyList<RenderNode> _externals = [];

    internal ShaderGraphDescription? Description => _description;

    public void SetGraph(ShaderGraphDescription? description, RenderNode? source, IReadOnlyList<RenderNode> externals)
    {
        bool changed = !ReferenceEquals(_description, description);
        _description = description;
        if (!ReferenceEquals(_source, source) || !SamePictures(_externals, externals))
        {
            ReplacePictures(source, externals);
            changed = true;
        }

        foreach (RenderNode child in Children)
        {
            changed |= child switch
            {
                PictureInput input => input.Refresh(),
                ReferencesChildRenderNode reference => reference.Update(reference.Child),
                _ => false,
            };
        }

        if (changed)
            MarkChanged();
    }

    private static bool SamePictures(IReadOnlyList<RenderNode> current, IReadOnlyList<RenderNode> next)
    {
        if (current.Count != next.Count)
            return false;
        for (int i = 0; i < current.Count; i++)
        {
            if (!ReferenceEquals(current[i], next[i]))
                return false;
        }

        return true;
    }

    // The source stays one child when nothing else is read, for the same path a script effect takes.
    private void ReplacePictures(RenderNode? source, IReadOnlyList<RenderNode> externals)
    {
        RenderNode[] children = [.. Children];
        RemoveRange(0, children.Length);
        foreach (RenderNode child in children)
            child.Dispose();

        _source = source;
        // The recording that made the list has finished with it.
        _externals = externals;
        if (source != null)
            AddChild(
                externals.Count == 0 ? new ReferencesChildRenderNode(source) : new PictureInput(source, single: false)
            );
        foreach (RenderNode external in externals)
            AddChild(new PictureInput(external, single: true));
    }

    public override void Process(RenderNodeContext context)
    {
        // A failure leaves no description and publishes nothing, so that a mistake does not pass for a working result.
        if (_description is not { } description)
            return;

        Rect? frame = context.TargetDomain;
        bool generates = _source == null && frame.HasValue;
        if (!generates && _externals.Count == 0)
        {
            base.Process(context);
            return;
        }

        IReadOnlyList<RenderFragmentHandle> inputs = context.Inputs;
        int sourceCount = inputs.Count - _externals.Count;
        int firstExternal = Math.Max(sourceCount, 0);
        var externals = new RenderFragmentHandle[inputs.Count - firstExternal];
        for (int i = 0; i < externals.Length; i++)
            externals[i] = inputs[firstExternal + i];

        if (generates)
        {
            context.Publish(context.ShaderGraph(PictureInput.Empty(context, frame!.Value), description, externals));
        }
        else
        {
            for (int i = 0; i < sourceCount; i++)
                context.Publish(context.ShaderGraph(inputs[i], description, externals));
        }
    }

    // Keeps pictures apart among a node's inputs, which arrive as one list: an external image is always one value.
    private sealed class PictureInput : ContainerRenderNode
    {
        private readonly ReferencesChildRenderNode _picture;
        private readonly bool _single;

        public PictureInput(RenderNode picture, bool single)
        {
            _picture = new ReferencesChildRenderNode(picture);
            _single = single;
            AddChild(_picture);
        }

        public bool Refresh()
        {
            if (_picture.Update(_picture.Child))
                MarkChanged();
            return HasChanges;
        }

        public override void Process(RenderNodeContext context)
        {
            IReadOnlyList<RenderFragmentHandle> inputs = context.Inputs;
            Rect domain =
                context.TryCalculateFiniteIsolationDomain(out Rect isolation)
                && isolation is { Width: > 0, Height: > 0 }
                    ? isolation
                    : context.TargetDomain ?? new Rect(0, 0, 1, 1);
            if (!_single)
            {
                foreach (RenderFragmentHandle input in inputs)
                    context.Publish(input.CanBeUsedAsValueInput ? input : context.Layer([input], domain));
            }
            else if (inputs is [{ CanBeUsedAsValueInput: true } value])
            {
                context.Publish(value);
            }
            else
            {
                context.Publish(inputs.Count == 0 ? Empty(context, domain) : context.Layer(inputs, domain));
            }
        }

        public static RenderFragmentHandle Empty(RenderNodeContext context, Rect bounds) =>
            context.PaintedSource(
                0,
                static (_, _, _, _) => { },
                null,
                null,
                bounds,
                RenderHitTestContract.OutputBounds,
                RenderScaleContract.Vector
            );
    }
}

// The renderer takes a graph through a filter effect; a picture owns this one and it is never saved.
internal sealed partial class ShaderGraphEffect : FilterEffect
{
    public ShaderGraphEffect()
    {
        ScanProperties<ShaderGraphEffect>();
    }

    [NotAutoSerialized]
    public IProperty<ShaderGraphDescription?> Description { get; } =
        new ValueOnlyProperty<ShaderGraphDescription?>(null);

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            if (Description is { } description)
                context.ShaderGraph(description);
        }
    }
}
