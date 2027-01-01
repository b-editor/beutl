using System.ComponentModel.DataAnnotations;
using Beutl.Audio.Graph;
using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Audio;

[Display(Name = nameof(AudioStrings.SoundGroup), ResourceType = typeof(AudioStrings))]
public sealed partial class SoundGroup : Sound, IFlowInputOperator, INestedInputs
{
    public SoundGroup()
    {
        ScanProperties<SoundGroup>();
        HideProperties(OffsetPosition, Speed);
    }

    [SuppressResourceClassGeneration]
    public IListProperty<Sound> Children { get; } = Property.CreateList<Sound>();

    IEnumerable<EngineObject> INestedInputs.NestedInputs => Children;

    FlowInputKind IFlowInputOperator.RequiredInput => FlowInputKind.Sound;

    bool IFlowInputOperator.HasNestedInput => Children.Count > 0;

    string IFlowInputOperator.MissingInputMessage => MessageStrings.FlowInputMissingSound;

    public override void Compose(AudioContext context, Sound.Resource resource)
    {
        var r = (Resource)resource;
        // A disabled group is silent as a disabled sound is, whatever its children play.
        if (!IsEnabled.Value || r.Children.Count == 0)
        {
            return;
        }

        // このSoundGroupが1-5秒で、処理範囲が0-2秒の場合、0-1秒はそのまま通して、1-2秒はSoundGroupの処理を加える必要がある
        // そのまま通す
        foreach (var child in r.Children)
        {
            Sound original = child.RequireOriginal();
            if (original.TimeRange.Value.Start < TimeRange.Value.Start)
            {
                PassThroughOutsideGroup(
                    context, original, child,
                    original.TimeRange.Value.Start, TimeRange.Value.Start - original.TimeRange.Value.Start);
            }

            if (original.TimeRange.Value.End > TimeRange.Value.End)
            {
                PassThroughOutsideGroup(
                    context, original, child,
                    TimeRange.Value.End, original.TimeRange.Value.End - TimeRange.Value.End);
            }
        }

        // SoundGroupの処理を加える
        TimeRange? openRange = Effect.Value is { IsEnabled.Value: true, ChangesSpeed: true } ? TimeRange.Value : context.OpenRange;
        var childOutputs = new List<(AudioNode Output, Sound Original)>();
        foreach (var child in r.Children)
        {
            Sound original = child.RequireOriginal();
            foreach (var outputNode in ComposeChildInto(context, original, child, openRange))
            {
                childOutputs.Add((outputNode, original));
            }
        }

        // A disabled child, or one whose source has no audio, composes no node. A group left without any is
        // silent, as a mixer needs at least one input.
        if (childOutputs.Count == 0)
        {
            return;
        }

        var mixerNode = context.CreateMixerNode();
        foreach ((AudioNode outputNode, Sound original) in childOutputs)
        {
            // ShiftNodeでSoundGroupのStartを加算して打ち消す
            var shiftNode = context.CreateShiftNode(TimeRange.Value.Start);
            // The tap reads the child on the scene timeline, before the group's own gain and effects, so ducking
            // can detect a layer that the group mixes instead of exposing as a top-level entry. The group's
            // outer clip made this context group-local, so the tap adds the group's start back.
            var tapNode = context.CreateLevelTapNode(original.ZIndex.Value, TimeRange.Value.Start);
            context.Connect(outputNode, shiftNode);
            context.Connect(shiftNode, tapNode);
            context.Connect(tapNode, mixerNode);
            // Let the mixer skip a child's already-recovered tail.
            if (openRange == original.TimeRange.Value)
                mixerNode.ClearBranchEndTime(tapNode);
            else
                mixerNode.SetBranchEndTime(tapNode,
                    original.TimeRange.Value.End + context.GetMargins(original.TimeRange.Value).After - TimeRange.Value.Start);
        }

        ComposeOutputStages(context, mixerNode, context.ChannelLayout);
    }

    // Composes the child in a private context that reuses the child's previous nodes, moves its nodes into
    // the group's context and returns the child's outputs for the caller to route.
    private static IEnumerable<AudioNode> ComposeChildInto(
        AudioContext context, Sound original, Sound.Resource child, TimeRange? openRange = null)
    {
        AudioContext internalContext = context.CreateChildContext(openRange);
        original.Compose(internalContext, child);
        foreach (AudioNode node in internalContext.Nodes)
        {
            context.AddNode(node);
        }

        return internalContext.GetOutputNodes();
    }

    // Routes the part of a child outside the group's range straight to the output, bypassing the group's
    // gain and effect; start is both the shift and the clip start.
    private static void PassThroughOutsideGroup(
        AudioContext context,
        Sound original,
        Sound.Resource child,
        MediaTime start,
        MediaTime duration)
    {
        foreach (var outputNode in ComposeChildInto(context, original, child))
        {
            var shiftNode = context.CreateShiftNode(start);
            // The pass-through clip below makes the context local by subtracting its start; add it back so the
            // tap records scene time, including for the tail after the group's end.
            var tapNode = context.CreateLevelTapNode(original.ZIndex.Value, start);
            var clipNode2 = context.CreateClipNode(start, duration);
            context.Connect(outputNode, shiftNode);
            context.Connect(shiftNode, tapNode);
            context.Connect(tapNode, clipNode2);
            context.MarkAsOutput(clipNode2);
        }
    }

    public partial class Resource
    {
        private readonly PooledList<int> _childrenVersion = [];

        public List<Sound.Resource> Children { get; set; } = [];

        public override SoundSource.Resource? GetSoundSource() => null;

        partial void PreReconcile(SoundGroup obj, CompositionContext context)
        {
            if (ResourceReconciler.ReconcileChildrenFromFlow(context, obj.Children, Children, _childrenVersion))
                Version++;
        }

        partial void PostDispose(bool disposing)
        {
            ResourceReconciler.ReleaseReconciledChildren(Children, _childrenVersion);
        }
    }
}
