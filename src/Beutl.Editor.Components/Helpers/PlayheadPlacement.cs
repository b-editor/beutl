using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// Where an element goes when there is no timeline click to place it: at the playhead, on
// the layer above everything showing there, like a drop on the player.
internal static class PlayheadPlacement
{
    public static (MediaTime Start, int Layer) Find(IEditorContext editorContext, Scene scene)
    {
        MediaTime time = editorContext.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero;
        MediaTime start = time.RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        return (start, FindLayer(scene, start));
    }

    public static int FindLayer(Scene scene, MediaTime start)
        => FindLayerAbove(scene.Children.Where(e => e.Start.Value <= start && start < e.Range.End));

    // The layer above everything that shows at any time of range, where an element has room for all of it.
    public static int FindLayer(Scene scene, TimeRange range)
        => FindLayerAbove(scene.Children.Where(e => e.Range.Intersects(range)));

    private static int FindLayerAbove(IEnumerable<Element> elements)
        => elements.Select(e => e.ZIndex.Value + 1).DefaultIfEmpty(0).Max();
}
