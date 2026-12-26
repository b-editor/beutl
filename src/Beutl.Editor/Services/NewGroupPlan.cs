using Beutl.Audio;
using Beutl.Collections.Pooled;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>Where a new group and the elements for it go, worked out before anything moves.</summary>
/// <remarks>
/// The group goes on the row above its content. When there is no room, a row is put in. When other elements lie between
/// the content, the content gathers in front of the last of them that is behind its front-most element, and near that one.
/// </remarks>
internal sealed class NewGroupPlan
{
    private readonly Scene _scene;
    private readonly Type _operatorType;
    private readonly HashSet<Element> _content;
    private readonly TimeRange _range;

    // The groups that will hold the new one, and those that the content may leave.
    private readonly GroupElement[] _outer;
    private readonly GroupElement[] _others;

    // The content's rows, from the first to the last.
    private readonly int[] _contentRows;

    private int _layer;
    private (int At, int Count) _insertion;
    // Set when the content gathers: its rows then follow the group's one after another.
    private bool _gathers;

    // Moving elements whose files recovery keeps would not be saved.
    private bool CanApply => _insertion.Count == 0 || CreateInsertion().CanApply;

    private NewGroupPlan(Scene scene, Type operatorType, HashSet<Element> content, Element front)
    {
        _scene = scene;
        _operatorType = operatorType;
        _content = content;
        _range = content.Aggregate(content.First().Range, (range, element) => range.Union(element.Range));
        GroupElement[] groups = [.. scene.GroupElements.Where(group => !content.Contains(group.Element))];
        _outer = [.. groups.Where(group => group.Holds(front))];
        _others = [.. groups.Except(_outer)];

        // A group in the content takes all of its rows along, as far as the scene goes.
        int lastRow = scene.GetFirstFreeLayer() - 1;
        var rows = new SortedSet<int>(content.Select(element => element.ZIndex.Value));
        foreach (GroupElement group in scene.GroupElements)
        {
            if (!content.Contains(group.Element)) continue;
            for (int row = group.Layer; row <= Math.Min(group.LastLayer, lastRow); row++) rows.Add(row);
        }

        _contentRows = [.. rows];
    }

    // Null when there is nothing to group, or no group that could hold it.
    public static NewGroupPlan? Create(Scene scene, IReadOnlyCollection<Element> elements)
    {
        if (scene.Uri is null) return null;

        HashSet<Element> content = scene.IncludeGroupContents(elements.Where(element => !scene.IsElementLocked(element)));
        if (content.Count == 0 || content.Any(element => element.IsRecoveryProtected)) return null;

        HashSet<Element> held =
            [.. scene.GroupElements.Where(group => content.Contains(group.Element)).SelectMany(group => group.GetMembers(scene))];
        HashSet<Element> outermost = [.. content.Where(element => !held.Contains(element))];
        if (GetOperatorType(scene, outermost) is not { } operatorType) return null;

        var plan = new NewGroupPlan(scene, operatorType, content, outermost.MaxBy(element => element.ZIndex.Value)!);
        plan.Place();
        return plan.CanApply ? plan : null;
    }

    // Sounds alone make a sound group and 3D objects alone a 3D scene. Anything else makes a group of pictures, whose
    // sounds are heard as before.
    private static Type? GetOperatorType(Scene scene, HashSet<Element> elements)
    {
        FlowInputKind kinds = FlowInputKind.None;
        foreach (Element element in elements)
        {
            kinds |= GroupElement.Of(element) is { } group
                ? group.Element.Objects.OfType<IFlowOperator>().Cast<EngineObject>()
                    .Aggregate(FlowInputKind.None, (kind, obj) => kind | GetKind(obj))
                : element.Objects.Aggregate(FlowInputKind.None, (kind, obj) => kind | GetKind(obj));
        }

        if (kinds == FlowInputKind.Sound) return typeof(SoundGroup);
        if ((kinds & (FlowInputKind.Object3D | FlowInputKind.Light3D)) == 0) return typeof(DrawableGroup);

        // A 3D object only shows in a 3D scene, so it cannot leave its scene for another group.
        return (kinds & (FlowInputKind.Drawable | FlowInputKind.Sound)) == 0
               && !scene.GroupElements.Any(group => group.GetMembers(scene).Exists(elements.Contains))
            ? typeof(Scene3D)
            : null;
    }

    private static FlowInputKind GetKind(EngineObject obj) => obj switch
    {
        Drawable => FlowInputKind.Drawable,
        Object3D => FlowInputKind.Object3D,
        Light3D => FlowInputKind.Light3D,
        Sound => FlowInputKind.Sound,
        _ => FlowInputKind.None,
    };

    private void Place()
    {
        // The groups it does not go into, with the rows that are left of them once the content is out.
        (int First, long Last)[] others =
        [
            .. _others.Where(group => group.Element.Range.Intersects(_range))
                .Select(group => (group.Layer, GetLastLayerWithoutContent(group)))
        ];
        HashSet<int> taken = FindTakenRows(others);
        int first = _contentRows[0];
        int last = _contentRows[^1];
        if (!Enumerable.Range(first, last - first + 1).Any(taken.Contains))
        {
            // The content stays where it is, below the group.
            if (first > 0 && IsFree(first - 1))
                _layer = first - 1;
            else
                (_layer, _insertion) = (first, (first, 1));
            return;
        }

        _gathers = true;
        // Another element on the row of the front-most one is never seen together with that one, so it may end up in front.
        int needed = _contentRows.Length + 1;
        int behind = taken.Where(row => row < last).DefaultIfEmpty(-1).Max();
        _layer = Math.Max(behind + 1, (taken.Contains(last) ? last : last + 1) - needed);
        // Between the rows of another group it would become part of that group.
        foreach ((int groupFirst, long groupLast) in others.OrderBy(rows => rows.First))
        {
            if (groupFirst < _layer && _layer <= groupLast) _layer = (int)groupLast + 1;
        }

        int free = 0;
        while (free < needed && IsFree(_layer + free)) free++;
        if (free < needed) _insertion = (_layer + free, needed - free);

        bool IsFree(int row) => !taken.Contains(row) && !_scene.IsLayerLocked(row) && _outer.All(group => group.Layer < row && row <= group.LastLayer);
    }

    // The box of a group that ended with its content draws back when the content leaves it.
    private long GetLastLayerWithoutContent(GroupElement group)
    {
        List<Element> members = group.GetMembers(_scene);
        return group.CanResize && group.Fits(members)
            ? group.GetContentEnd(members.Where(member => !_content.Contains(member)))
            : group.LastLayer;
    }

    // The rows where the time of the new group is taken: by other elements, and by the groups it does not go into.
    private HashSet<int> FindTakenRows((int First, long Last)[] others)
    {
        var taken = new HashSet<int>();
        using var found = new PooledList<Element>();
        _scene.ElementIndex.Query(_range.Start, _range.End, found);
        foreach (Element element in found)
        {
            if (!_content.Contains(element) && element.Range.Intersects(_range)) taken.Add(element.ZIndex.Value);
        }

        int lastRow = _scene.GetFirstFreeLayer() - 1;
        foreach ((int first, long last) in others)
        {
            for (int row = first; row <= Math.Min(last, lastRow); row++) taken.Add(row);
        }

        return taken;
    }

    private SceneRowInsertion CreateInsertion()
        => new(_scene, _insertion.At, _insertion.Count, _gathers ? _content : new HashSet<Element>());

    /// <summary>Makes the group. The caller owns the history transaction.</summary>
    public Element Apply(bool autoAdjustDuration)
    {
        (Element Matte, Element Source)[] mattes = FindMattes();
        (GroupElement Group, List<Element> Members, bool Fits)[] boxes =
        [
            .. _outer.Concat(_others)
                .Where(group => group.CanResize)
                .OrderByDescending(group => group.Layer)
                .Select(group => (group, group.GetMembers(_scene)))
                .Select(item => (item.group, item.Item2, item.group.Fits(item.Item2)))
        ];

        SceneRowInsertion? insertion = _insertion.Count > 0 ? CreateInsertion() : null;
        insertion?.Apply();
        if (_gathers)
        {
            foreach (Element element in _content)
                element.ZIndex.Value = _layer + 1 + Array.IndexOf(_contentRows, element.ZIndex.Value);
        }

        int last = _gathers ? _layer + _contentRows.Length
            : insertion?.GetRow(_contentRows[^1]) ?? _contentRows[^1];
        CutSpareRows(last);
        Element created = CreateElement(last);
        _scene.AddChild(created, ElementOverlapHandling.Allow, autoAdjustDuration);

        // The groups that hold the new one reach around it, and those that the content left draw back from it.
        foreach ((GroupElement group, List<Element> members, bool fits) in boxes)
        {
            IEnumerable<Element> left = members.Where(member => !_content.Contains(member));
            long end = group.GetContentEnd(_outer.Contains(group) ? left.Append(created) : left);
            if (fits || end > group.LastLayer) group.Portal.Count.Value = (int)(end - group.Layer);
        }

        foreach ((Element matte, Element source) in mattes)
        {
            if (matte.GetMatteSourceZIndex(_scene, matte.Start.Value) == source.ZIndex.Value) continue;
            matte.MatteSourceKind.Value = MatteSourceKind.Layer;
            matte.MatteSourceZIndex.Value = source.ZIndex.Value;
        }

        return created;
    }

    private Element CreateElement(int last)
    {
        var value = (EngineObject)Activator.CreateInstance(_operatorType)!;
        Element element = ElementDescriptionMaterializer.CreateElement(
            value, TypeDisplayHelpers.GetLocalizedName(_operatorType), _range.Start, _range.Duration, _layer, position: null);
        element.Objects.OfType<PortalObject>().Single().Count.Value = last - _layer;
        element.Uri = ElementFileNaming.GetUri(_scene.Uri!, element.Id.Value);
        return element;
    }

    // A group in the content can hold rows past the last one there is, where the other elements may have moved to now.
    private void CutSpareRows(int last)
    {
        foreach (GroupElement group in _scene.GroupElements)
        {
            if (_content.Contains(group.Element) && group.CanResize && group.LastLayer > last)
                group.Portal.Count.Value = last - group.Layer;
        }
    }

    // Each element with a track matte, with the element that is the matte when it starts. New rows and another order of the
    // content must not give it another one.
    private (Element Matte, Element Source)[] FindMattes()
    {
        var mattes = new List<(Element Matte, Element Source)>();
        foreach (Element element in _scene.Children)
        {
            if (!element.HasTrackMatte) continue;
            MediaTime start = element.Start.Value;
            if (element.GetMatteSourceZIndex(_scene, start) is { } layer
                && _scene.Children.FirstOrDefault(other => other != element && other.ZIndex.Value == layer && other.Range.Contains(start))
                    is { } source)
            {
                mattes.Add((element, source));
            }
        }

        return [.. mattes];
    }
}
