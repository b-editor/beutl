using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

// Finds the shots that a render draws, off the render thread but for the looking itself.
internal static class ElementShotScan
{
    // The frames that are looked at in one go on the render thread, so that the preview is drawn in between.
    private const int BatchSize = 120;

    // Gives found, on the render thread, every shot of the frames of range, in the scene's time; an empty range is the frame at its start.
    // Only the elements that mayShow one are looked at.
    public static async Task RunAsync<TShot>(
        Scene scene, TimeRange range, Rational rate, Func<Element, bool> mayShow, Func<ElementShotFinder<TShot>> createFinder,
        Action<Element, TShot> found, CancellationToken cancellationToken)
    {
        // The scene is walked on the thread that owns it, as the checks of what an export reads are.
        var looksAt = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        await RenderThread.Dispatcher.InvokeAsync(
            () => looksAt.UnionWith(scene.Children.Where(mayShow)), ct: cancellationToken).ConfigureAwait(false);
        if (looksAt.Count == 0)
            return;

        var frames = new ExportFrames(scene, range.Start, rate);
        long count = range.Duration > MediaTime.Zero ? Math.Max(1, ExportRange.FrameCount(scene, range, rate)) : 1;
        ElementShotFinder<TShot> finder = createFinder();
        try
        {
            var elements = new List<Element>();
            var shots = new List<TShot>();
            for (long batch = 0; batch < count; batch += BatchSize)
            {
                long from = batch;
                long to = Math.Min(count, batch + BatchSize);
                await RenderThread.Dispatcher.InvokeAsync(
                    () =>
                    {
                        for (long i = from; i < to; i++)
                        {
                            // A single frame is at the time that it was asked for.
                            MediaTime time = range.Duration > MediaTime.Zero ? frames.TimeOf(i) : range.Start;
                            elements.Clear();
                            finder.GetDrawnElements(time, elements);
                            foreach (Element element in elements.Where(looksAt.Contains))
                            {
                                shots.Clear();
                                finder.Find(element, time, shots, cancellationToken);
                                foreach (TShot shot in shots)
                                    found(element, shot);
                            }
                        }
                    },
                    ct: cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            RenderThread.Dispatcher.Dispatch(finder.Dispose);
        }
    }
}
