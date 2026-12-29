using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl;

// Looks into what single elements show without drawing a frame, for what has to know beforehand, such as which pictures of a video
// are shown.
public sealed partial class SceneCompositor
{
    /// <summary>The part of the scene in which element draws something, which a transition takes past its own range.</summary>
    internal TimeRange GetDrawnRange(Element element)
    {
        MediaTime start = element.Start.Value;
        MediaTime end = element.Range.End;
        if (GetTransitionParticipants().Contains(element))
        {
            if (ElementTransitions.GetBoundaryAtStart(element) is { } atStart && atStart.Region.Start < start)
                start = atStart.Region.Start;
            if (ElementTransitions.GetBoundaryAtEnd(element) is { } atEnd && atEnd.Region.End > end)
                end = atEnd.Region.End;
        }

        return TimeRange.FromRange(start, end);
    }

    /// <summary>The time at which element is evaluated for the frame at time: a side of a transition is held at its own end.</summary>
    internal MediaTime GetElementTime(Element element, MediaTime time)
    {
        if (!GetTransitionParticipants().Contains(element)
            || !ElementTransitions.TryGetActive(element, time, out TransitionBoundary boundary))
        {
            return time;
        }

        return ReferenceEquals(boundary.Outgoing, element) ? boundary.GetOutgoingTime(time) : boundary.GetIncomingTime(time);
    }

    /// <summary>The elements that the frame at time draws something of, both sides of a transition that is under way among them.</summary>
    internal void GetDrawnElements(MediaTime time, ICollection<Element> elements)
    {
        using var shown = new PooledList<Element>();
        SortLayers(time, shown, CompositionTarget.Graphics);
        foreach (Element element in shown)
        {
            if (GetTransitionParticipants().Contains(element)
                && ElementTransitions.TryGetActive(element, time, out TransitionBoundary boundary))
            {
                if (boundary.Outgoing is { } outgoing)
                    elements.Add(outgoing);
                if (boundary.Incoming is { } incoming)
                    elements.Add(incoming);
            }
            else
            {
                elements.Add(element);
            }
        }
    }

    /// <summary>
    /// Adds what element puts into a frame at time, without the other elements. A track matte, which changes nothing about what the
    /// element shows, is left out.
    /// </summary>
    internal void EvaluateElement(
        Element element, MediaTime time, IList<EngineObject.Resource> resources, CancellationToken cancellationToken = default)
    {
        DisposeDetachedResources();
        using var elements = new PooledList<Element>();
        elements.Add(element);
        using var tmpObjects = new PooledList<EngineObject>();
        var context = new CompositorContext(time, this, resources, elements, CompositionTarget.Graphics)
        {
            // An element that is hidden can still lend its pictures to the matte of another.
            IsMatteSource = true,
            GraphicsState = null,
            CancellationToken = cancellationToken,
        };
        CollectElementObjects(element, context, tmpObjects);
    }
}
