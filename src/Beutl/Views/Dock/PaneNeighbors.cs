using Avalonia;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.Views.Dock;

// Knows what is beside what in the dock, with the panes that have gone and are still closing: where a new pane opens and where
// one that has gone closes.
//
// It keeps the splits as a tree. What has gone stays in it where it was until it has closed, and so does the split around it:
// one that is taken away, as only one pane is left in it, holds that pane and what closes beside it until then. Dock turns a
// split only when a single pane is left in it, so one that lies the other way now is another split around that pane.
internal sealed class PaneNeighbors(List<DockPanesControl> splits, Dictionary<IDockable, PanePlace> places)
{
    // The dock itself, which holds the outermost split.
    private readonly Node _dock = new(null);

    public void Clear() => _dock.Hold([]);

    // Takes over what the splits hold at the end of a layout pass.
    public void Update()
    {
        foreach (Node node in AllIn(_dock))
            node.IsFormer |= node.IsSplit && !IsThere(node);

        // A split that was put around a pane stands where that pane was.
        foreach (DockPanesControl split in splits.OrderByDescending(split => split.Depth))
        {
            if (
                split.Model is { } model
                && Find(model) is null
                && split.Panes.Select(pane => Find(pane.Model)).FirstOrDefault(node => node is not null) is { } inner
            )
            {
                new Node(model).PutAround(inner);
            }
        }

        // Once nothing closes in a former split any more, what is left of it stands for itself again.
        foreach (Node former in AllIn(_dock).Where(node => node.IsFormer && !HasGone(node)).ToArray())
            former.GiveWay();

        // From the outermost split inwards, so that none can end up in one that it holds.
        _dock.Hold(splits.Find(split => split.Pane is null)?.Model is { } outermost ? [StandIn(outermost, null)] : []);
        foreach (DockPanesControl split in splits.OrderBy(split => split.Depth))
        {
            if (Find(split.Model) is { } node)
                node.Hold(ItemsOf(split, node));
        }
    }

    // Where a new pane opens: on the edge of what is before it in its split. The first in its split opens at the start of it,
    // and a split that is new itself on such an edge of the one it is in. Null when all of the layout is new.
    public PaneEdges? FindStart(DockPane pane, Rect goal)
    {
        for (DockPane? inner = pane; inner is not null; inner = inner.Split.Pane)
        {
            DockPanesControl split = inner.Split;
            DockPane[] panes = [.. split.Panes];
            int index = Array.IndexOf(panes, inner);
            PaneEdges? edge = null;
            for (int i = index - 1; i >= 0 && edge is null; i--)
            {
                if (EdgesOf(StandIn(panes[i].Model!, split.Model)) is { } before)
                    edge = PaneEdges.On(before, isAfter: true, split.IsSideways);
            }

            if (edge is null && Find(split.Model) is { } last && IsThere(last) && EdgesOf(last) is { } all)
                edge = PaneEdges.On(all, isAfter: false, split.IsSideways);
            for (int i = index + 1; i < panes.Length && edge is null; i++)
            {
                if (EdgesOf(StandIn(panes[i].Model!, split.Model)) is { } after)
                    edge = PaneEdges.On(after, isAfter: false, split.IsSideways);
            }

            if (edge is { } found)
                return inner == pane ? found : found.Across(goal, inner.Goal, split.IsSideways);
        }

        return null;
    }

    // Where a place closes: on the edge where what is beside it now meets, as high or as wide as that. The last one in a split
    // closes where the split does. Null when nothing around it is left.
    public Rect? FindEnd(PanePlace place)
    {
        Node? closing = Find(place.Model);
        for (Node? item = closing; item?.Outer is { } split; item = split)
        {
            int index = split.Items.IndexOf(item);
            Rect? before = split.Items.Take(index).Reverse().Select(GoalOf).FirstOrDefault(goal => goal is not null);
            Rect? after = split.Items.Skip(index + 1).Select(GoalOf).FirstOrDefault(goal => goal is not null);
            if ((before ?? after) is not { } beside)
                continue;

            Rect across = beside;
            if (item != closing)
            {
                // It keeps its share of a split that closes as a whole.
                Rect share = place.Share ??= ShareOf(place.Edges.Rect, EdgesOf(item)?.Rect ?? default);
                across = new Rect(
                    beside.X + (share.X * beside.Width),
                    beside.Y + (share.Y * beside.Height),
                    share.Width * beside.Width,
                    share.Height * beside.Height
                );
            }

            return split.IsSideways
                ? new Rect(before is null ? beside.Left : beside.Right, across.Y, 0, across.Height)
                : new Rect(across.X, before is null ? beside.Top : beside.Bottom, across.Width, 0);
        }

        return null;
    }

    // What is in the split now. What has gone stays in front of what came after it, so a pane that comes in its place opens
    // before it.
    private List<Node> ItemsOf(DockPanesControl split, Node last)
    {
        List<Node> items =
        [
            .. split
                .Panes.Where(pane =>
                    pane.TakesRoom || places.ContainsKey(pane.Model!) || (Find(pane.Model) is { } node && HasGone(node))
                )
                .Select(pane => StandIn(pane.Model!, split.Model))
                .Distinct(),
        ];
        for (int i = last.Items.Count - 1; i >= 0; i--)
        {
            Node item = last.Items[i];
            if (items.Contains(item) || !HasGone(item))
                continue;

            int next = last.Items.FindIndex(i + 1, items.Contains);
            items.Insert(next < 0 ? items.Count : items.IndexOf(last.Items[next]), item);
        }

        return items;
    }

    // What stands for the model in the split, or in the dock itself: the split that was around it until lately, while something
    // still closes in that.
    private Node StandIn(IDockable model, IDockable? split)
    {
        if (Find(model) is not { } node)
            return new Node(model);

        Node top = node;
        while (top.Outer is { } outer && !IsThere(outer))
            top = outer;
        return top.Outer?.Model == split ? top : node;
    }

    // Whether the dock still has the split, the same way round.
    private bool IsThere(Node split) =>
        split == _dock
        || (
            !split.IsFormer
            && splits.Exists(other => other.Model == split.Model && other.IsSideways == split.IsSideways)
        );

    private Node? Find(IDockable? model) =>
        AllIn(_dock).FirstOrDefault(node => node != _dock && node.Model == model && !node.IsFormer);

    private static IEnumerable<Node> AllIn(Node node) => node.Items.SelectMany(AllIn).Prepend(node);

    private IEnumerable<PanePlace> PlacesIn(Node node) =>
        AllIn(node).Select(inner => places.GetValueOrDefault(inner.Model!)).OfType<PanePlace>();

    // Whether something in the node has gone and not been closed yet.
    private bool HasGone(Node node) => PlacesIn(node).Any(place => place.Pane is null);

    // Where what was in the dock at the end of the last layout pass is shown, a split being around what is in it.
    private PaneEdges? EdgesOf(Node node)
    {
        PaneEdges? all = null;
        foreach (PanePlace place in PlacesIn(node).Where(place => place.IsSettled))
            all = all is { } others ? PaneEdges.Around(others, place.Edges) : place.Edges;
        return all;
    }

    // Where the layout has what is in the dock now, a split being around what is in it.
    private Rect? GoalOf(Node node)
    {
        Rect? all = null;
        foreach (PanePlace place in PlacesIn(node).Where(place => place.Pane is not null))
            all = all?.Union(place.Goal) ?? place.Goal;
        return all;
    }

    private static Rect ShareOf(Rect place, Rect all) =>
        all is { Width: > 0, Height: > 0 }
            ? new Rect(
                (place.X - all.X) / all.Width,
                (place.Y - all.Y) / all.Height,
                place.Width / all.Width,
                place.Height / all.Height
            )
            : new Rect(0, 0, 1, 1);

    // A pane, a splitter or a split, known by its model.
    private sealed class Node(IDockable? model)
    {
        public IDockable? Model => model;

        public bool IsSplit => model is IProportionalDock;

        public bool IsSideways { get; } = model is IProportionalDock { Orientation: Orientation.Horizontal };

        // Whether the split was taken away. The same model can come back as another one.
        public bool IsFormer { get; set; }

        // The split that it is in. Only the dock itself is in none.
        public Node? Outer { get; private set; }

        // What is in the split, from its start to its end.
        public List<Node> Items { get; private set; } = [];

        // Takes these in, out of where they were.
        public void Hold(List<Node> items)
        {
            foreach (Node item in items.Where(item => item.Outer != this))
            {
                item.Outer?.Items.Remove(item);
                item.Outer = this;
            }

            Items = items;
        }

        // Takes the place of the node and holds it.
        public void PutAround(Node node)
        {
            Outer = node.Outer!;
            Outer.Items[Outer.Items.IndexOf(node)] = this;
            node.Outer = this;
            Items = [node];
        }

        // Leaves its place to what it holds.
        public void GiveWay()
        {
            int index = Outer!.Items.IndexOf(this);
            Outer.Items.RemoveAt(index);
            Outer.Items.InsertRange(index, Items);
            foreach (Node item in Items)
                item.Outer = Outer;
        }
    }
}
