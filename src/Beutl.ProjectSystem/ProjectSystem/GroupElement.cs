using Beutl.Collections.Pooled;
using Beutl.Engine;
using Beutl.Media;

namespace Beutl.ProjectSystem;

// An element that holds the elements on the rows below it and shows them as one: its portal brings them in, and an object
// behind the portal, such as a group, a 3D scene or an effect, works on them. Scene.Groups is something else: it links
// elements, so that none of them is selected, moved or deleted without the others.
internal readonly record struct GroupElement(Element Element, PortalObject Portal)
{
    // The row of the group itself. The rows it holds start right below it.
    public int Layer => Element.ZIndex.Value;

    // The last row it holds, or its own while it holds none. A long, as a saved count can be as large as an int gets.
    public long LastLayer => (long)Layer + Math.Max(Portal.Count.Value, 0);

    // With an expression the rows follow its value, so an edit leaves them alone.
    public bool CanResize => !Portal.Count.HasExpression;

    // Null for an element that holds nothing of others, and for one with several portals, as each takes rows of its own.
    public static GroupElement? Of(Element element)
    {
        PortalObject? portal = null;
        bool worksOnContent = false;
        foreach (EngineObject obj in element.Objects)
        {
            if (obj is PortalObject other)
            {
                if (portal is not null) return null;
                portal = other;
            }
            else if (portal is not null && obj is IFlowOperator)
            {
                worksOnContent = true;
            }
        }

        return portal is not null && worksOnContent ? new GroupElement(element, portal) : null;
    }

    // Whether something at that place is in the group, for all of its time or a part of it. That holds for what is hidden or
    // turned off too.
    public bool Holds(int layer, TimeRange range)
        => layer > Layer && layer <= LastLayer && range.Intersects(Element.Range);

    public bool Holds(Element element) => Holds(element.ZIndex.Value, element.Range);

    public List<Element> GetMembers(Scene scene)
    {
        using var candidates = new PooledList<Element>();
        scene.ElementIndex.Query(Element.Start.Value, Element.Range.End, candidates);
        var members = new List<Element>();
        foreach (Element candidate in candidates)
        {
            if (Holds(candidate)) members.Add(candidate);
        }

        return members;
    }

    // The last row the members reach, or the group's own when there are none. A group among them reaches as far as its rows.
    public long GetContentEnd(IEnumerable<Element> members)
    {
        long end = Layer;
        foreach (Element member in members)
            end = Math.Max(end, Of(member)?.LastLayer ?? member.ZIndex.Value);

        return end;
    }

    // Whether the rows end with the content, with none to spare below it.
    public bool Fits(IEnumerable<Element> members) => LastLayer == GetContentEnd(members);
}
