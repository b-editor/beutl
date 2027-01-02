using Beutl.Animation;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.JsonConverters;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

public static class KeyFrameNavigationHelper
{
    // Enumerates KeyFrameAnimations with their timeline-absolute offset:
    //   Pass 1 (EngineObject.Properties): offset = obj.TimeRange.Start (local clock)
    //     or Zero (global clock), matching KeyFrameAnimation<T>.GetAnimatedValue.
    //   Pass 2 (INodeMember.Property): offset = parent GraphNode.Start (local clock),
    //     matching GraphSnapshot.LoadAnimatedValues. IEnginePropertyBackedInputPort is
    //     excluded to avoid double-counting with pass 1.
    public static IEnumerable<(IKeyFrameAnimation Animation, MediaTime Offset)>
        EnumerateKeyFrameAnimations(Element root)
    {
        ArgumentNullException.ThrowIfNull(root);

        var visited = new HashSet<IKeyFrameAnimation>();

        var enginePass = new ObjectSearcher(root, v => v is EngineObject);
        foreach (EngineObject obj in enginePass.SearchAll().OfType<EngineObject>())
        {
            foreach (IProperty property in obj.Properties.SelectMany(p => p.GetPropertyAnimation() is IComponentAnimation components
                ? components.Components : new[] { p }))
            {
                if (property.GetKeyFrameAnimation() is { } kfa && visited.Add(kfa))
                {
                    MediaTime offset = kfa.UseGlobalClock.Value
                        ? MediaTime.Zero
                        : obj.TimeRange.Value.Start;
                    yield return (kfa, offset);
                }
            }
        }

        var memberPass = new ObjectSearcher(root, v => v is INodeMember);
        foreach (INodeMember member in memberPass.SearchAll().OfType<INodeMember>())
        {
            if (member is IEnginePropertyBackedInputPort)
                continue;

            if (member.Property is IAnimatablePropertyAdapter { Animation: { } kfa }
                && visited.Add(kfa))
            {
                MediaTime offset;
                if (kfa.UseGlobalClock.Value)
                {
                    offset = MediaTime.Zero;
                }
                else
                {
                    GraphNode? parent = member.FindHierarchicalParent<GraphNode>();
                    if (parent == null)
                        continue;
                    offset = parent.Start;
                }

                yield return (kfa, offset);
            }
        }
    }

    public static MediaTime? FindAdjacentKeyFrame(
        IEnumerable<Element> roots, MediaTime current, bool forward)
    {
        ArgumentNullException.ThrowIfNull(roots);

        MediaTime? target = null;
        foreach (Element el in roots)
        {
            Rational rate = el.FindHierarchicalParent<Scene>().GetFrameRate();
            foreach ((IKeyFrameAnimation anim, MediaTime offset) in EnumerateKeyFrameAnimations(el))
            {
                target = FindAdjacentKeyFrame(anim, offset, rate, current, forward, target);
            }
        }

        return target;
    }

    // The nearest keyframe of one animation strictly after or before current, or nearest when that is nearer.
    internal static MediaTime? FindAdjacentKeyFrame(
        IKeyFrameAnimation animation, MediaTime offset, Rational rate, MediaTime current, bool forward, MediaTime? nearest = null)
    {
        // Times within a tick of a frame, as a template's key times can be, count as that frame.
        offset = MediaTimeJsonConverter.SnapToFrame(offset, rate);
        foreach (IKeyFrame kf in animation.KeyFrames)
        {
            MediaTime time = MediaTimeJsonConverter.SnapToFrame(kf.KeyTime.Value, rate) + offset;
            bool inDirection = forward ? time > current : time < current;
            bool isCloser = nearest == null
                || (forward ? time < nearest.Value : time > nearest.Value);
            if (inDirection && isCloser)
                nearest = time;
        }

        return nearest;
    }
}
