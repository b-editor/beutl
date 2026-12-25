using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>The scene's groups while elements are dragged, as they would be if the drag ended where it is.</summary>
internal sealed class GroupDrag
{
    private readonly Scene _scene;
    private readonly GroupBoxKeeper? _boxes;
    private readonly Dictionary<Element, ElementPlace> _places;
    private Dictionary<GroupElement, int> _rows = [];

    public GroupDrag(Scene scene, IReadOnlyCollection<Element> elements)
    {
        _scene = scene;
        _boxes = GroupBoxKeeper.Capture(scene, elements);
        _places = elements.ToDictionary(element => element, element => new ElementPlace(element.ZIndex.Value, element.Range));
        Elements = new HashSet<Element>(elements);
    }

    public IReadOnlySet<Element> Elements { get; }

    public ElementPlace GetPlace(Element element)
        => _places.TryGetValue(element, out ElementPlace place) ? place : new ElementPlace(element.ZIndex.Value, element.Range);

    /// <summary>The folded group whose bar the elements are over, which takes them in wherever its own rows are.</summary>
    public Element? Target { get; private set; }

    public void MoveTo(MediaTime deltaStart, int deltaLayer, Element? target = null)
    {
        Target = target;
        foreach (Element element in Elements)
            _places[element] = new ElementPlace(element.ZIndex.Value + deltaLayer, element.Range.AddStart(deltaStart));

        _rows = _boxes?.GetNewRows(element => GetPlace(element)) ?? [];
    }

    public GroupSpan GetSpan(GroupElement group)
    {
        ElementPlace place = GetPlace(group.Element);
        long rows = _rows.TryGetValue(group, out int count) ? count : group.LastLayer - group.Layer;
        return new GroupSpan(group, place.Layer, place.Layer + rows, place.Range);
    }

    /// <summary>The group that the element would come into, or else the one that it would leave.</summary>
    public (Element Group, bool Joins)? GetChange(Element element)
    {
        if (Target is not null) return (Target, true);

        ElementPlace place = GetPlace(element);
        Element? before = FindGroup(group => group.Holds(element));
        Element? after = FindGroup(group => GetSpan(group).Holds(element, place.Layer, place.Range));
        if (before == after) return null;
        return after is not null ? (after, true) : (before!, false);
    }

    // The innermost of the groups.
    private Element? FindGroup(Func<GroupElement, bool> holds)
        => _scene.GroupElements.Where(holds).Select(group => group.Element).MaxBy(element => element.ZIndex.Value);
}
