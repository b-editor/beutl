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

    // Whether nothing may be put there: the layer is locked, or a group whose content it would join.
    internal bool IsPlaceLocked(int layer, TimeRange range) => IsLayerLocked(layer) || IsInLockedGroup(layer, range);

    // Whether a locked group holds that place. A locked group locks everything in it, down through the groups in it.
    internal bool IsInLockedGroup(int layer, TimeRange range)
    {
        if (!_hasLockedGroup) return false;

        // Groups that are in one another all hold it, so each is asked only once.
        var holders = new List<GroupElement>();
        AddHolders(layer, range);
        for (int i = 0; i < holders.Count; i++)
        {
            if (holders[i].Element.IsLocked.Value) return true;
            AddHolders(holders[i].Layer, holders[i].Element.Range);
        }

        return false;

        void AddHolders(int row, TimeRange time)
            => holders.AddRange(_groupElements.Where(group => group.Holds(row, time) && !holders.Contains(group)));
    }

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
