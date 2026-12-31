using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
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

        Rational rate = frameRate ?? scene.GetFrameRate();
        var wanted = new Dictionary<BackgroundMatteSubject, (HashSet<int> Frames, Element Element)>();
        await ElementShotScan.RunAsync(
            scene, range, rate, BackgroundRemovalFinder.MayShow, () => new BackgroundRemovalFinder(scene, services, rate),
            (element, shot) =>
            {
                if (!wanted.TryGetValue(shot.Subject, out (HashSet<int> Frames, Element Element) set))
                    wanted[shot.Subject] = set = ([], element);
                shot.AddWanted(set.Frames);
            },
            cancellationToken).ConfigureAwait(false);

        return
        [
            .. wanted.Select(item => new BackgroundRemovalNeed(
                new BackgroundMatteWanted(item.Key, MatteFrameSet.Of(item.Value.Frames)), item.Value.Element)),
        ];
    }
}
