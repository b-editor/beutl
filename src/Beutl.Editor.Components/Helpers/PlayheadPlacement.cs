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

    // When no unlocked layer is left, the locked one goes on to whoever adds or pastes, who refuses it and says why.
    private static int SkipLockedLayers(Scene scene, int layer, TimeRange range)
        => ElementPlacementHelper.SkipLockedLayers(scene, layer, range) ?? layer;

    private static int FindLayerAbove(IEnumerable<Element> elements)
        => elements.Select(e => e.ZIndex.Value + 1).DefaultIfEmpty(0).Max();

    // The length of what is added is often known only once it is made, so locks are checked again then.
    public static ElementDescription SkipLockedLayers(ElementDescription description)
        => description with { SkipsLockedLayers = true };
}
