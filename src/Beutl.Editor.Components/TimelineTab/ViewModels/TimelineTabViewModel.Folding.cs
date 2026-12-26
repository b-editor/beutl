using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel
{
    // One line of what lies beside the bar of a folded group.
    internal const double FoldedLineHeight = 16;

    private GroupFolding _folding = GroupFolding.None;
    private Action<double>? _moveRows;

    // The groups that show as their bar alone. Like the thumbnails' switches, this belongs to the view and not to the scene.
    internal CoreList<Guid> FoldedGroups { get; } = [];

    internal GroupFolding Folding => _folding;

    internal bool IsFolded(Element group) => FoldedGroups.Contains(group.Id.Value);

    // The elements that are on their way into the bar of a group that folds, or out of one that opens, and how much of them
    // shows, from 1 down to 0.
    internal (IReadOnlySet<Element> Clips, double Opacity)? FoldMotion { get; private set; }

    // Set by the view: calls what it is given with the progress of a motion, from 0 to 1. Without it a group folds at once.
    internal Action<Action<double>>? RunFoldMotion { get; set; }

    internal void ToggleFold(Element group)
    {
        // A motion under way goes on from what it has reached.
        (
            double[] Heights,
            Dictionary<Element, double> Tops,
            (IReadOnlySet<Element> Clips, double Opacity)? Motion
        ) start = (
            [.. LayerHeaders.Select(header => header.Height.Value)],
            Scene
                .IncludeGroupContents([group])
                .Union(_folding.Tails.Keys)
                .Select(FindViewModelFor)
                .OfType<ElementViewModel>()
                .ToDictionary(clip => clip.Model, clip => clip.Margin.Value.Top),
            FoldMotion
        );
        EndFoldMotion();
        GroupFolding before = _folding;
        if (!FoldedGroups.Remove(group.Id.Value))
            FoldedGroups.Add(group.Id.Value);
        UpdateGroups();
        if (RunFoldMotion is { } run)
            MoveRows(run, before, start.Heights, start.Tops, start.Motion);

        // The group is selected in place of what it hides.
        Element[] selected =
        [
            .. _selection
                .SelectedElements.Select(element => before.Hides(element) ? element : _folding.GetShown(element))
                .Distinct(),
        ];
        if (!selected.SequenceEqual(_selection.SelectedElements))
            SelectAndSettle(selected);
    }

    // The rows close up or make room, and everything on them moves along. What shows beside the bar goes there from its row,
    // or back.
    private void MoveRows(
        Action<Action<double>> run,
        GroupFolding before,
        double[] heights,
        Dictionary<Element, double> tops,
        (IReadOnlySet<Element> Clips, double Opacity)? reached
    )
    {
        GroupFolding after = _folding;
        bool folds = before.Hidden.Count < after.Hidden.Count;
        (GroupFolding hiding, GroupFolding showing) = folds ? (after, before) : (before, after);
        HashSet<Element> clips =
        [
            .. hiding.Hidden.Where(clip => !showing.Hides(clip) && !hiding.Tails.ContainsKey(clip)),
        ];
        double from =
            reached is { } motion && motion.Clips.SetEquals(clips) ? motion.Opacity
            : folds ? 1
            : 0;
        double to = folds ? 0 : 1;
        SetHeights(0, from);
        (ElementViewModel Clip, double Distance)[] moves =
        [
            .. tops.Where(item =>
                    !Equals(before.Tails.GetValueOrDefault(item.Key), after.Tails.GetValueOrDefault(item.Key))
                )
                .Select(item => (Clip: FindViewModelFor(item.Key), Top: item.Value))
                .Where(item => item.Clip is not null)
                .Select(item => (item.Clip!, item.Top - item.Clip!.GetTop())),
        ];
        _moveRows = Move;
        Move(0);
        run(Move);

        void Move(double progress)
        {
            if (_moveRows != Move)
                return;

            double opacity = from + ((to - from) * progress);
            if (progress >= 1)
                _moveRows = null;
            FoldMotion = progress < 1 ? (clips, opacity) : null;
            foreach ((ElementViewModel clip, double distance) in moves)
                clip.FoldOffset.Value = distance * (1 - progress);
            SetHeights(progress, opacity);
        }

        void SetHeights(double progress, double opacity) =>
            UpdateLayerHeights(header =>
            {
                int row = header.Number;
                double height = header.GetHeight(LayerRowHeight.Value);
                header.Height.Value =
                    row < heights.Length ? heights[row] + ((height - heights[row]) * progress) : height;
                header.Opacity.Value = progress < 1 && before.HidesRow(row) != after.HidesRow(row) ? opacity : 1;
            });
    }

    // Leaves everything where the motion under way would have brought it.
    internal void EndFoldMotion() => _moveRows?.Invoke(1);

    // The elements that show beside the bars of the groups, which move with the bars.
    internal ElementViewModel[] FindTailsOf(IReadOnlyCollection<Element> groups) =>
        [
            .. _folding
                .Tails.Where(item => groups.Contains(item.Value.Group))
                .Select(item => FindViewModelFor(item.Key))
                .OfType<ElementViewModel>(),
        ];

    // A copy of a folded group starts folded too, and so does the part that is cut off one.
    private void FoldCopy(Element element)
    {
        if (ObjectRegenerator.TakeSourceId(element) is { } source && FoldedGroups.Contains(source))
            FoldedGroups.Add(element.Id.Value);
    }

    // What is dropped on the bar of a folded group goes in it. This is the group on whose bar the elements are, if it can
    // take them.
    internal Element? FindFoldedTarget(int layer, TimeRange range, IReadOnlyCollection<Element> elements) =>
        FindFoldedTarget(
            layer,
            group => group.Range.Intersects(range) && !elements.Contains(group) && !elements.All(_folding.IsIn(group)),
            group => GroupRoom.CanMake(Scene, group, GroupRoom.GetRows(Scene, elements).Length, elements.ToHashSet())
        );

    // The same for something new, with the time where the pointer is.
    internal Element? FindFoldedTarget(int layer, MediaTime time) =>
        FindFoldedTarget(layer, group => group.Range.Contains(time), group => GroupRoom.CanMake(Scene, group));

    private Element? FindFoldedTarget(int layer, Func<Element, bool> isThere, Func<GroupElement, bool> hasRoom) =>
        _folding.Groups.Keys.FirstOrDefault(group =>
            group.ZIndex.Value == layer && isThere(group) && GroupElement.Of(group) is { } target && hasRoom(target)
        );

    private double GetFoldedHeight(int row) =>
        _folding.GetLines(row) is > 0 and int lines ? (lines * FoldedLineHeight) - 2 : 0;

    // The elements of the previous and the new folding are told by the caller, with their groups.
    private void UpdateFolding()
    {
        GroupFolding previous = _folding;
        _folding = FoldedGroups.Count == 0 ? GroupFolding.None : GroupFolding.Create(Scene, IsFolded);
        if (_folding == previous)
            return;

        bool changed = false;
        foreach (LayerHeaderViewModel header in LayerHeaders)
        {
            changed |=
                header.IsHidden.Value != _folding.HidesRow(header.Number)
                || header.FoldedHeight.Value != GetFoldedHeight(header.Number);
        }

        if (changed)
            UpdateLayerHeights(header =>
                header.SetFolding(_folding.HidesRow(header.Number), GetFoldedHeight(header.Number))
            );
    }
}
