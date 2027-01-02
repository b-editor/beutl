using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// Where an element goes when there is no timeline click to place it: at the playhead, on
// the first unlocked layer above everything showing there.
internal static class PlayheadPlacement
{
    public static (MediaTime Start, int Layer) Find(IEditorContext editorContext, Scene scene)
    {
        MediaTime time = editorContext.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero;
        MediaTime start = time.RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        var frame = new TimeRange(start, SceneTimeRangeService.GetFrameDuration(scene));
        return (start, SkipLockedLayers(scene, FindLayer(scene, start), frame));
    }

    // For a drop on the player, which is refused on a locked layer as a drop on the timeline is.
    public static int FindLayer(Scene scene, MediaTime start)
        => FindLayerAbove(scene.Children.Where(e => e.Start.Value <= start && start < e.Range.End));

    // The first unlocked layer above everything that shows at any time of range, where an element has room for all of it.
    public static int FindLayer(Scene scene, TimeRange range)
        => SkipLockedLayers(scene, FindLayerAbove(scene.Children.Where(e => e.Range.Intersects(range))), range);

    private static int FindLayerAbove(IEnumerable<Element> elements)
        => elements.Select(e => e.ZIndex.Value + 1).DefaultIfEmpty(0).Max();

    // Nobody chose the layer, so a lock there is no reason to refuse.
    private static int SkipLockedLayers(Scene scene, int layer, TimeRange range)
    {
        while (true)
        {
            if (scene.IsLayerLocked(layer))
            {
                layer++;
            }
            else if (scene.IsInLockedGroup(layer, range))
            {
                // A locked group can have any number of rows.
                long last = scene.GroupElements
                    .Where(group => layer > group.Layer && layer <= group.LastLayer && group.Element.Range.Intersects(range))
                    .Max(group => group.LastLayer);
                if (last >= int.MaxValue) return layer;
                layer = (int)last + 1;
            }
            else
            {
                return layer;
            }
        }
    }
}
