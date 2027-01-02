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
    public long LastLayer => (long)Layer + Rows;

    // How many rows it holds. A saved count can be negative.
    public int Rows => Math.Max(Portal.Count.Value, 0);

    // With an expression the rows follow its value, so an edit leaves them alone.
    public bool CanResize => !Portal.Count.HasExpression;

    // What the element brings itself: objects ahead of its portal, or in the object that works on the content.
    public bool HasContentOfItsOwn
    {
        get
        {
            PortalObject portal = Portal;
            return (!portal.Clear.Value && Element.Objects.TakeWhile(obj => obj != portal).Any(obj => obj is not (PortalObject or IFlowOperator)))
                   || Element.Objects.Any(obj => obj is IFlowInputOperator { HasNestedInput: true });
        }
    }

    // Whether an object of the group holds something itself that it takes in from other elements too.
    public bool HoldsOwnInput => Element.Objects.Any(obj =>
        obj is IFlowInputOperator input
        && (input.HasNestedInput
            || obj.Properties.Any(property => property is IListProperty { Count: > 0 } && FlowInputDiagnostics.IsOwnInput(input, property))));

    // Null for an element that holds nothing of others, and for one with several portals that take rows, as each takes its
    // own. An object added to a group, such as a change of its speed, comes with a portal that takes none.
    public static GroupElement? Of(Element element)
    {
        PortalObject? portal = null;
        bool worksOnContent = false;
        foreach (EngineObject obj in element.Objects)
        {
            if (obj is PortalObject other)
            {
                if (portal is not null && !TakesRows(other)) continue;
                if (portal is not null && TakesRows(portal)) return null;
                portal = other;
                worksOnContent = false;
            }
            else if (portal is not null && obj is IFlowOperator)
            {
                worksOnContent = true;
            }
        }

        return portal is not null && worksOnContent ? new GroupElement(element, portal) : null;
    }

    private static bool TakesRows(PortalObject portal) => portal.Count.HasExpression || portal.Count.Value > 0;

    // Whether the group speaks for the portal, which then needs no place of its own beside the group's content. One that
    // is off or drops what came before it does something else.
    public bool Covers(PortalObject portal)
        => portal.IsEnabled.Value && (portal == Portal || (!TakesRows(portal) && !portal.Clear.Value));

    public GroupSpan Span => new(this, Layer, LastLayer, Element.Range);

    // Whether the element is in the group, for all of its time or a part of it. That holds for one that is hidden or turned
    // off too.
    public bool Holds(Element element) => Span.Holds(element, element.ZIndex.Value, element.Range);

    // Whether an object of the group takes in what the element shows or plays.
    public bool WorksOn(Element element) => WorksOn(FlowInputDiagnostics.GetOutputKinds(element));

    public bool WorksOn(FlowInputKind output) => output == FlowInputKind.None || Takes(output);

    // Whether an object of the group takes in one of the kinds.
    public bool Takes(FlowInputKind kinds)
    {
        foreach (EngineObject obj in Element.Objects)
        {
            if (obj is IFlowInputOperator input ? ((input.RequiredInput | input.ConsumedInputs) & kinds) != 0 : obj is IFlowOperator)
                return true;
        }

        return false;
    }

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

    // Ends the rows with the content.
    public void FitTo(IEnumerable<Element> members) => Portal.Count.Value = (int)(GetContentEnd(members) - Layer);
}

// The rows and the time of a group, as they are or as a drag would make them.
internal readonly record struct GroupSpan(GroupElement Group, int Layer, long LastLayer, TimeRange Range)
{
    public bool Holds(Element element, int layer, TimeRange range)
        => layer > Layer && layer <= LastLayer && TakesIn(element, range);

    // Whether the element would be in the group at that time, on one of its rows. What the group does nothing with is in it
    // only for its whole time: music on the row of a title just passes by.
    public bool TakesIn(Element element, TimeRange range)
        => range.Intersects(Range) && (Covers(range) || Group.WorksOn(element));

    // The same for an element that is not made yet, by what it will show or play.
    public bool TakesIn(FlowInputKind output, TimeRange range)
        => range.Intersects(Range) && (Covers(range) || Group.WorksOn(output));

    private bool Covers(TimeRange range) => range.Start >= Range.Start && range.End <= Range.End;
}
