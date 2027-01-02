using Beutl.Engine;
using Beutl.Media;

namespace Beutl.ProjectSystem;

public partial class Scene
{
    // Replaced as a whole after every change, so a reader needs no lock.
    private GroupElement[] _groupElements = [];

    // Whether one of them is locked. Without any, which is the usual, no element has to ask each group.
    private bool _hasLockedGroup;

    // The elements that hold others as a group.
    internal IReadOnlyList<GroupElement> GroupElements => _groupElements;

    // Raised when a group comes or goes, moves, holds more or fewer rows, or is locked or unlocked.
    internal event EventHandler? GroupElementsChanged;

    // After the element joined or left the scene, or its objects changed.
    internal void UpdateGroupElement(Element element, bool isInScene = true)
    {
        GroupElement[] groups = _groupElements;
        int index = Array.FindIndex(groups, group => ReferenceEquals(group.Element, element));
        GroupElement? group = isInScene ? GroupElement.Of(element) : null;
        if (index < 0)
        {
            if (group is not { } added) return;
            _groupElements = [.. groups, added];
        }
        else if (group is { } changed)
        {
            if (changed == groups[index]) return;
            _groupElements = [.. groups[..index], changed, .. groups[(index + 1)..]];
        }
        else
        {
            _groupElements = [.. groups[..index], .. groups[(index + 1)..]];
        }

        OnGroupElementsChanged();
    }

    // After the element moved, was locked or unlocked, or its portal takes more or fewer rows.
    internal void NotifyGroupElementChanged(Element element)
    {
        if (Array.Exists(_groupElements, group => ReferenceEquals(group.Element, element)))
            OnGroupElementsChanged();
    }

    private void OnGroupElementsChanged()
    {
        _hasLockedGroup = Array.Exists(_groupElements, group => group.Element.IsLocked.Value);
        GroupElementsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Whether the element may not be put there: the layer is locked, or a group that it would join.
    internal bool IsPlaceLocked(Element element, int layer, TimeRange range)
        => IsLayerLocked(layer) || IsInLockedGroup(element, layer, range);

    internal bool IsInLockedGroup(Element element) => IsInLockedGroup(element, element.ZIndex.Value, element.Range);

    // Whether a locked group holds the element at that place. It locks everything in it, down through the groups in it.
    // The locks of the groups in ignored do not count.
    internal bool IsInLockedGroup(Element element, int layer, TimeRange range, IReadOnlySet<Element>? ignored = null)
    {
        if (!_hasLockedGroup) return false;

        // Groups that are in one another all hold it, so each is asked only once.
        return IsAnyLocked([.. _groupElements.Where(group => group.Span.Holds(element, layer, range))], ignored);
    }

    // The same for an element that is not made yet, by what it will show or play.
    internal bool IsInLockedGroup(FlowInputKind output, int layer, TimeRange range)
        => _hasLockedGroup && IsAnyLocked(
            [.. _groupElements.Where(group => layer > group.Layer && layer <= group.LastLayer && group.Span.TakesIn(output, range))], null);

    private bool IsAnyLocked(List<GroupElement> holders, IReadOnlySet<Element>? ignored)
    {
        for (int i = 0; i < holders.Count; i++)
        {
            Element holder = holders[i].Element;
            if (holder.IsLocked.Value && ignored?.Contains(holder) != true) return true;
            AddHolders(holder, holder.ZIndex.Value, holder.Range);
        }

        return false;

        void AddHolders(Element held, int row, TimeRange time)
            => holders.AddRange(_groupElements.Where(group => group.Span.Holds(held, row, time) && !holders.Contains(group)));
    }

    // Whether the row is one of a locked group for a part of that time, whatever is to go there.
    internal bool IsInLockedGroup(int layer, TimeRange range)
        => _hasLockedGroup && Array.Exists(_groupElements, group =>
            layer > group.Layer && layer <= group.LastLayer && group.Element.Range.Intersects(range)
            && (group.Element.IsLocked.Value || IsInLockedGroup(group.Element)));

    // The elements and everything in the groups among them.
    internal HashSet<Element> IncludeGroupContents(IEnumerable<Element> elements)
    {
        var included = new HashSet<Element>(elements);
        if (_groupElements.Length == 0) return included;

        var open = new Queue<Element>(included);
        while (open.TryDequeue(out Element? element))
        {
            if (!ReferenceEquals(element.HierarchicalParent, this) || GroupElement.Of(element) is not { } group) continue;

            foreach (Element member in group.GetMembers(this))
            {
                if (included.Add(member)) open.Enqueue(member);
            }
        }

        return included;
    }

    // The elements with what the groups among them hold, for a move in time. The content of a group stays when a part of
    // it is locked or would run into something that does not move, as the elements below an effect do that others follow.
    internal HashSet<Element> IncludeContentsWithRoom(IReadOnlyCollection<Element> elements, MediaTime delta)
    {
        HashSet<Element> asked = [.. elements];
        SceneElementIndex index = ElementIndex;
        HashSet<Element>[] contents =
            [.. asked.Where(element => GroupElement.Of(element) is not null).Select(element => IncludeGroupContents([element]))];
        while (true)
        {
            HashSet<Element> moving = [.. asked, .. contents.SelectMany(content => content)];
            // What stays can be in the way of the content of another group.
            HashSet<Element>[] withRoom = [.. contents.Where(content => content.All(HasRoom))];
            if (withRoom.Length == contents.Length) return moving;
            contents = withRoom;

            bool HasRoom(Element element)
                => asked.Contains(element)
                   || (!IsElementLocked(element)
                       && element.Start.Value + delta >= MediaTime.Zero
                       && !index.Intersects(element.ZIndex.Value, element.Range.AddStart(delta), moving));
        }
    }
}
