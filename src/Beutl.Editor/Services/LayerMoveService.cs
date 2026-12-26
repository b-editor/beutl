using Beutl.Language;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class LayerMoveService : ILayerMoveService
{
    private readonly HistoryManager _historyManager;

    public LayerMoveService(HistoryManager historyManager)
    {
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    public LayerMovePlan ApplyMove(Scene scene, int oldLayer, int newLayer, IReadOnlyList<Element> directElements)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(directElements);

        // A layer with groups on it takes the layers that they hold along, so a drop on one of those moves nothing.
        var move = new Move(oldLayer, GetLastCarriedLayer(scene, oldLayer), newLayer);
        if (newLayer >= move.First && newLayer <= move.Last)
            return LayerMovePlan.Noop;

        // A layer move rewrites the ZIndex of the source layer and everything it
        // shifts past; refuse the whole move if any locked layer or clip sits there,
        // otherwise locked content moves indirectly.
        if (AnyLockedInMoveRange(scene, move))
            return LayerMovePlan.Noop;

        // Snapshot the shift-range before mutating, against the pre-write state.
        Element[] shifted =
        [
            .. scene.Children.Where(child =>
                child.ZIndex.Value != oldLayer && move.GetNewLayer(child.ZIndex.Value) != child.ZIndex.Value
            ),
        ];
        (GroupElement Group, int Layers, bool Fits)[] groups =
        [
            .. scene
                .GroupElements.Where(group => group.CanResize)
                .Select(group => (group, move.GetHeldLayers(group), group.Fits(group.GetMembers(scene)))),
        ];

        int landing = move.GetNewLayer(oldLayer);
        foreach (Element e in directElements)
        {
            e.ZIndex.Value = landing;
        }
        foreach (Element e in shifted)
        {
            e.ZIndex.Value = move.GetNewLayer(e.ZIndex.Value);
        }

        // TimelineLayer's ZIndex writes must land in the SAME transaction as the
        // Element writes, or Undo desyncs the header model and the stray writes
        // leak into the next history entry.
        foreach (TimelineLayer layer in scene.Layers.ToArray())
        {
            layer.ZIndex.Value = move.GetNewLayer(layer.ZIndex.Value);
        }

        // A layer reference follows the same permutation as the layer it names, including references
        // on clips outside the moved range. Keep these writes in the layer move's undo transaction.
        foreach (Element element in scene.Children)
        {
            if (element.MatteSourceKind.Value == MatteSourceKind.Layer && element.MatteSourceZIndex.Value is { } source)
                element.MatteSourceZIndex.Value = move.GetNewLayer(source);
        }

        // From the last layer up, so that a group comes after the groups in it.
        foreach ((GroupElement group, int layers, bool fits) in groups.OrderByDescending(item => item.Group.Layer))
        {
            if (layers != Math.Max(group.Portal.Count.Value, 0))
                group.Portal.Count.Value = layers;
            if (fits && group.GetMembers(scene) is var members && !group.Fits(members))
                group.Portal.Count.Value = (int)(group.GetContentEnd(members) - group.Layer);
        }

        _historyManager.Commit(CommandNames.MoveLayer);
        return new LayerMovePlan(oldLayer, landing, directElements, shifted);
    }

    private static int GetLastCarriedLayer(Scene scene, int layer)
    {
        int lastUsed = scene.GetFirstFreeLayer() - 1;
        int last = layer;
        for (int current = layer; current <= last; current++)
        {
            foreach (GroupElement group in scene.GroupElements)
            {
                if (group.Layer == current)
                    last = (int)Math.Max(last, Math.Min(group.LastLayer, lastUsed));
            }
        }

        return last;
    }

    private static bool AnyLockedInMoveRange(Scene scene, Move move) =>
        scene.Children.Any(child =>
            move.GetNewLayer(child.ZIndex.Value) != child.ZIndex.Value && scene.IsElementLocked(child)
        )
        || scene.Layers.Any(layer => move.GetNewLayer(layer.ZIndex.Value) != layer.ZIndex.Value && layer.IsLocked.Value)
        // A locked group keeps its layers: one more would come in between them.
        || scene.GroupElements.Any(group =>
            scene.IsElementLocked(group.Element) && move.GetHeldLayers(group) != Math.Max(group.Portal.Count.Value, 0)
        );

    // The layers First to Last go to where Target is, and the layers they pass take their place.
    private readonly record struct Move(int First, int Last, int Target)
    {
        private int Count => Last - First + 1;

        public int GetNewLayer(int layer)
        {
            if (layer >= First && layer <= Last)
                return layer + (Target < First ? Target - First : Target - Last);
            if (layer >= Target && layer < First)
                return layer + Count;
            return layer > Last && layer <= Target ? layer - Count : layer;
        }

        // How many layers the group holds afterwards: the moved ones when they stay among its layers or are dropped between
        // them, not when they are dropped above the first or below the last.
        public int GetHeldLayers(GroupElement group)
        {
            if (group.Layer >= First && group.Layer <= Last)
                return Math.Max(group.Portal.Count.Value, 0);

            bool held = First > group.Layer && Last <= group.LastLayer;
            long last = group.LastLayer;
            if (last >= First && last <= Last)
                last = First - 1;
            long newLast = last <= int.MaxValue ? GetNewLayer((int)last) : last;
            if (held && Target > group.Layer && Target <= group.LastLayer)
                newLast = Math.Max(newLast, GetNewLayer(Last));
            return (int)Math.Clamp(newLast - GetNewLayer(group.Layer), 0, int.MaxValue);
        }
    }
}
