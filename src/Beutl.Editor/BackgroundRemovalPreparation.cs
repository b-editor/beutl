using Beutl.Editor.Services;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

// The mattes that a render wants of one file, and the element that shows the file first.
internal readonly record struct BackgroundRemovalNeed(BackgroundMatteWanted Wanted, Element Element);

/// <summary>
/// What a render that writes its output does before it draws, when backgrounds are removed: it has the mattes of the frames that it is
/// going to draw made, off the render thread. The render would make them one by one while it draws, and hold the preview up for as long.
/// </summary>
internal static class BackgroundRemovalPreparation
{
    // The frames that are looked at in one go on the render thread, so that the preview is drawn in between.
    private const int BatchSize = 120;

    /// <summary>Makes the mattes of what is rendered, if the host can make them ahead.</summary>
    /// <param name="scene">The scene that is rendered.</param>
    /// <param name="range">The part of the scene that is rendered, in the scene's time; empty for the frame at its start.</param>
    /// <param name="frameRate">The frame rate of the render; null for the scene's own.</param>
    /// <returns>What keeps the mattes counted as wanted, which is disposed when the render is done, or null where there is nothing.</returns>
    /// <exception cref="BackgroundMatteException">The subjects cannot be looked for.</exception>
    public static async Task<IDisposable?> PrepareAsync(
        Scene scene,
        TimeRange range,
        Rational? frameRate,
        SceneRenderServices services,
        IProgress<BackgroundMattePreparationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (services.Decoders?.BackgroundMattes is not IBackgroundMattePreparer preparer)
            return null;

        IReadOnlyList<BackgroundRemovalNeed> needs = await CollectAsync(scene, range, frameRate, services, cancellationToken)
            .ConfigureAwait(false);
        return needs.Count == 0
            ? null
            : await preparer.PrepareAsync([.. needs.Select(need => need.Wanted)], progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The frames of videos and images whose mattes the render of <paramref name="range"/> draws with.</summary>
    public static async Task<IReadOnlyList<BackgroundRemovalNeed>> CollectAsync(
        Scene scene, TimeRange range, Rational? frameRate, SceneRenderServices services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(services);

        // The scene is walked on the thread that owns it, as the checks of what an export reads are.
        var mayShow = new Dictionary<Element, bool>(ReferenceEqualityComparer.Instance);
        bool isAny = await RenderThread.Dispatcher.InvokeAsync(
            () =>
            {
                foreach (Element element in scene.Children)
                    mayShow[element] = BackgroundRemovalFinder.MayShow(element);
                return mayShow.ContainsValue(true);
            },
            ct: cancellationToken).ConfigureAwait(false);
        if (!isAny)
            return [];

        Rational rate = frameRate ?? scene.GetFrameRate();
        var frames = new ExportFrames(scene, range.Start, rate);
        long count = range.Duration > MediaTime.Zero ? Math.Max(1, ExportRange.FrameCount(scene, range, rate)) : 1;
        var wanted = new Dictionary<BackgroundMatteSubject, (HashSet<int> Frames, Element Element)>();
        var finder = new BackgroundRemovalFinder(scene, services);
        try
        {
            var elements = new List<Element>();
            var shots = new List<BackgroundRemovalShot>();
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
                            foreach (Element element in elements)
                            {
                                if (!mayShow.GetValueOrDefault(element))
                                    continue;

                                shots.Clear();
                                finder.Find(element, time, shots, cancellationToken);
                                foreach (BackgroundRemovalShot shot in shots)
                                {
                                    if (!wanted.TryGetValue(shot.Subject, out (HashSet<int> Frames, Element Element) set))
                                        wanted[shot.Subject] = set = ([], element);
                                    shot.AddWanted(set.Frames);
                                }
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

        return
        [
            .. wanted.Select(item => new BackgroundRemovalNeed(
                new BackgroundMatteWanted(item.Key, MatteFrameSet.Of(item.Value.Frames)), item.Value.Element)),
        ];
    }
}
