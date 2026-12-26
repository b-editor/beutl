using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>
/// Empty rows put into a scene. What is on the rows below moves down, only as far as the next empty rows reach, so the
/// rest of the timeline stays where it is. The rows' names and locks, the rows that mattes name and the rows that groups
/// hold move along.
/// </summary>
internal sealed class SceneRowInsertion
{
    private readonly Scene _scene;
    private readonly IReadOnlySet<Element> _leaving;

    // The new rows of the rows that move, and the empty rows that others move onto.
    private readonly Dictionary<int, int> _moved = [];
    private readonly HashSet<int> _filled = [];

    /// <param name="leaving">Elements that the caller puts on other rows itself, which leave theirs empty.</param>
    public SceneRowInsertion(Scene scene, int at, int count, IReadOnlySet<Element> leaving)
    {
        _scene = scene;
        _leaving = leaving;
        var used = new HashSet<int>(scene.Layers.Select(layer => layer.ZIndex.Value));
        used.UnionWith(
            scene.Children.Where(element => !leaving.Contains(element)).Select(element => element.ZIndex.Value)
        );
        for (int row = at, left = count; left > 0; row++)
        {
            if (used.Contains(row))
            {
                _moved.Add(row, row + left);
            }
            else
            {
                _filled.Add(row);
                left--;
            }
        }
    }

    // Edits of an element whose file recovery keeps would not be saved, and a group whose rows an expression counts would
    // lose its last ones. Locks do not matter: locked rows stay as they are but for their number.
    public bool CanApply =>
        _scene.Children.All(element =>
            !element.IsRecoveryProtected
            || _leaving.Contains(element)
            || (!_moved.ContainsKey(element.ZIndex.Value) && GetNewMatteSource(element) is null)
        )
        && _scene.GroupElements.All(group =>
            (group.CanResize && !group.Element.IsRecoveryProtected)
            || _leaving.Contains(group.Element)
            || GetRows(group) == Math.Max(group.Portal.Count.Value, 0)
        );

    public int GetRow(int row) => _moved.GetValueOrDefault(row, row);

    public void Apply()
    {
        // Worked out before anything moves. A group that leaves takes its rows along.
        (GroupElement Group, int Rows)[] groups =
        [
            .. _scene
                .GroupElements.Where(group => group.CanResize && !_leaving.Contains(group.Element))
                .Select(group => (group, GetRows(group))),
        ];
        Element[] elements = [.. _scene.Children.Where(element => !_leaving.Contains(element))];
        foreach (Element element in elements)
        {
            if (_moved.TryGetValue(element.ZIndex.Value, out int row))
                element.ZIndex.Value = row;
        }

        foreach (TimelineLayer layer in _scene.Layers.ToArray())
        {
            if (_moved.TryGetValue(layer.ZIndex.Value, out int row))
                layer.ZIndex.Value = row;
        }

        foreach (Element element in _scene.Children)
        {
            if (GetNewMatteSource(element) is { } row)
                element.MatteSourceZIndex.Value = row;
        }

        foreach ((GroupElement group, int rows) in groups)
        {
            if (rows != Math.Max(group.Portal.Count.Value, 0))
                group.Portal.Count.Value = rows;
        }
    }

    // The new row of the one that the element's matte names, if that moves.
    private int? GetNewMatteSource(Element element) =>
        element.MatteSourceKind.Value == MatteSourceKind.Layer
        && element.MatteSourceZIndex.Value is { } source
        && _moved.TryGetValue(source, out int row)
            ? row
            : null;

    // How many rows the group holds afterwards. An empty row that others move onto is no longer the group's.
    private int GetRows(GroupElement group)
    {
        long last = group.LastLayer;
        while (last > group.Layer && last <= int.MaxValue && _filled.Contains((int)last))
            last--;
        if (last <= int.MaxValue)
            last = GetRow((int)last);
        return (int)Math.Clamp(last - GetRow(group.Layer), 0, int.MaxValue);
    }
}
