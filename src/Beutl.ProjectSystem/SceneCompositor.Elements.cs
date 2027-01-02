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

    /// <summary>
    /// The elements that the frame at time draws something of, both sides of a transition that is under way among them, and those that lend
    /// a track matte to one of them, which can be hidden.
    /// </summary>
    internal void GetDrawnElements(MediaTime time, ICollection<Element> elements)
    {
        var added = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        var layers = new HashSet<int>();
        var sources = new Queue<int>();
        using var shown = new PooledList<Element>();
        SortLayers(time, shown, CompositionTarget.Graphics);
        foreach (Element element in shown)
            AddSides(element, isSource: false);

        // As GetMatteSource collects them.
        while (sources.TryDequeue(out int zIndex))
        {
            shown.Clear();
            SortLayers(time, shown, CompositionTarget.Graphics, ignoreSolo: true);
            foreach (Element element in shown)
            {
                if (element.ZIndex.Value == zIndex)
                    AddSides(element, isSource: true);
            }
        }

        void AddSides(Element element, bool isSource)
        {
            if (GetTransitionParticipants().Contains(element)
                && ElementTransitions.TryGetActive(element, time, out TransitionBoundary boundary))
            {
                Add(boundary.Outgoing, isSource);
                Add(boundary.Incoming, isSource);
            }
            else
            {
                Add(element, isSource);
            }
        }

        void Add(Element? element, bool isSource)
        {
            if (element == null || !(isSource || element.IsVisibleInOutput.Value) || !added.Add(element))
                return;

            elements.Add(element);
            if (element.HasTrackMatte && element.GetMatteSourceZIndex(Scene, time) is { } zIndex && layers.Add(zIndex))
                sources.Enqueue(zIndex);
        }
    }

    /// <summary>
    /// Adds what element puts into a frame at time, without the other elements. A track matte, which changes nothing about what the
    /// element shows, is left out.
    /// </summary>
    internal void EvaluateElement(
        Element element, MediaTime time, IList<EngineObject.Resource> resources, Rational? frameRate = null,
        CancellationToken cancellationToken = default)
    {
        using EvaluationScope _ = EnterEvaluation(disposeDetached: true);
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
        if (frameRate is { } rate) context.FrameRate = rate;
        CollectElementObjects(element, context, tmpObjects);
    }
}
