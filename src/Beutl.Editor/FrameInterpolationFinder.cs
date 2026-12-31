using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

// A moment between two frames of a video that an element shows, by its key. See FrameMoment.
internal readonly record struct FrameInterpolationShot(InterpolatedVideo Video, SourceVideo Clip, int Moment);

// Finds the moments between the frames of videos whose motion has to be followed for a scene.
internal sealed class FrameInterpolationFinder(Scene scene, SceneRenderServices services, Rational? frameRate = null)
    : ElementShotFinder<FrameInterpolationShot>(scene, services, frameRate)
{
    // Whether anything in element, or in a scene that it shows, may need it. Only such elements are evaluated. With scenes, they are given
    // every scene that element shows, also through another one.
    public static bool MayShow(Element element, ISet<Scene>? scenes)
        => ElementContents.MayHave(
            element, static item => item is SourceVideo { IsEnabled.Value: true, FrameInterpolation.Value: FrameInterpolation.OpticalFlow }, scenes);

    protected override void Find(Drawable.Resource media, List<FrameInterpolationShot> shots)
    {
        if (media is SourceVideo.Resource { Source: { } video } clip
            && clip.GetInterpolation() is { Kind: FrameInterpolation.OpticalFlow, Moment.Phase: > 0 } interpolation
            && clip.GetOriginal() is { } original
            && video.GetOriginal() is VideoSource { HasUri: true, Uri: { IsFile: true } uri })
        {
            shots.Add(new FrameInterpolationShot(
                new InterpolatedVideo(uri.LocalPath, video.LoadedDeinterlace, interpolation.Folder), original, interpolation.Moment.Key));
        }
    }
}

// The moments that a render wants of one video, and the element that shows the video first.
internal readonly record struct FrameInterpolationNeed(InterpolatedMoments Wanted, Element Element);

/// <summary>
/// What a render that writes its output does before it draws, when a slow video is interpolated: it has the motion between the frames that
/// it is going to draw followed, off the render thread. The render would do it one by one while it draws, and hold the preview up for as long.
/// </summary>
internal static class FrameInterpolationPreparation
{
    /// <summary>Has what the render of <paramref name="range"/> needs made, if the host can make it ahead.</summary>
    /// <param name="scene">The scene that is rendered.</param>
    /// <param name="range">The part of the scene that is rendered, in the scene's time; empty for the frame at its start.</param>
    /// <param name="frameRate">The frame rate of the render; null for the scene's own.</param>
    /// <returns>What keeps it counted as wanted, which is disposed when the render is done, or null where there is nothing.</returns>
    /// <exception cref="FrameInterpolationException">The frames in between cannot be made.</exception>
    public static async Task<IDisposable?> PrepareAsync(
        Scene scene,
        TimeRange range,
        Rational? frameRate,
        SceneRenderServices services,
        IProgress<BackgroundMattePreparationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (services.Decoders?.FrameInterpolation is not IFrameInterpolationPreparer preparer)
            return null;

        IReadOnlyList<FrameInterpolationNeed> needs = await CollectAsync(scene, range, frameRate, services, cancellationToken)
            .ConfigureAwait(false);
        return needs.Count == 0
            ? null
            : await preparer.PrepareAsync([.. needs.Select(need => need.Wanted)], progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The moments of videos that the render of <paramref name="range"/> shows between their frames.</summary>
    public static async Task<IReadOnlyList<FrameInterpolationNeed>> CollectAsync(
        Scene scene, TimeRange range, Rational? frameRate, SceneRenderServices services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(services);

        Rational rate = frameRate ?? scene.GetFrameRate();
        var wanted = new Dictionary<InterpolatedVideo, (HashSet<int> Moments, Element Element)>();
        await ElementShotScan.RunAsync(
            scene, range, rate, static element => FrameInterpolationFinder.MayShow(element, null),
            () => new FrameInterpolationFinder(scene, services, rate),
            (element, shot) =>
            {
                if (!wanted.TryGetValue(shot.Video, out (HashSet<int> Moments, Element Element) set))
                    wanted[shot.Video] = set = ([], element);
                set.Moments.Add(shot.Moment);
            },
            cancellationToken).ConfigureAwait(false);

        return
        [
            .. wanted.Select(item => new FrameInterpolationNeed(
                new InterpolatedMoments(item.Key, MatteFrameSet.Of(item.Value.Moments)), item.Value.Element)),
        ];
    }
}
