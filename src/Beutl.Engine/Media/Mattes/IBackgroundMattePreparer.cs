using Beutl.Media.Decoding;

namespace Beutl.Media.Mattes;

/// <summary>Whose mattes are meant: those of one video or image, as one accuracy finds them, kept with one project.</summary>
/// <param name="Path">The full path of the file.</param>
/// <param name="Deinterlace">How the video is deinterlaced.</param>
/// <param name="IsStill">Whether it is an image, whose one picture is the frame 0.</param>
/// <param name="Folder">The folder of the project that the mattes are kept with, or <see langword="null"/> where there is none.</param>
/// <param name="Accuracy">Which model finds the subjects.</param>
/// <param name="Picks">
/// The clicks that pick the subjects to keep, or <see langword="null"/> to keep every one that the model finds.
/// </param>
/// <param name="Strokes">The strokes of the brush that correct the mattes, or <see langword="null"/> without any.</param>
public readonly record struct BackgroundMatteSubject(
    string Path,
    VideoDeinterlaceOptions Deinterlace,
    bool IsStill,
    string? Folder,
    BackgroundRemovalAccuracy Accuracy,
    BackgroundRemovalPicks? Picks = null,
    BackgroundRemovalStrokes? Strokes = null);

/// <summary>The frames of a video or an image whose mattes are wanted.</summary>
public readonly record struct BackgroundMatteWanted(BackgroundMatteSubject Subject, MatteFrameSet Frames);

/// <summary>How far the preparation for a render has got.</summary>
/// <param name="MadeFrames">The wanted frames that have their matte.</param>
/// <param name="WantedFrames">The frames that are wanted.</param>
/// <param name="Remaining">How long the others take, or <see langword="null"/> before that can be told.</param>
/// <param name="DownloadedBytes">What has arrived of the model that is downloaded first.</param>
/// <param name="DownloadSize">The size of that download, or <see langword="null"/> while nothing is downloaded.</param>
public readonly record struct BackgroundMattePreparationProgress(
    int MadeFrames, int WantedFrames, TimeSpan? Remaining = null, long DownloadedBytes = 0, long? DownloadSize = null)
{
    // Whether the motion in slow videos is meant, which is prepared before a render as well, and not mattes.
    internal bool IsMotion { get; init; }
}

/// <summary>
/// A <see cref="IBackgroundMatteProvider"/> that can make the mattes of a render that writes its output before the render draws, so that
/// neither the render thread nor the preview waits for them, and the wait can be shown and canceled.
/// </summary>
public interface IBackgroundMattePreparer
{
    /// <summary>Makes the mattes of the wanted frames that have none.</summary>
    /// <returns>
    /// What keeps the frames counted as wanted, which the caller disposes when the render is done. Without it, what the render makes of
    /// a file in which no subject is found anywhere would not show the picture as it is.
    /// </returns>
    /// <exception cref="BackgroundMatteException">The subjects cannot be looked for.</exception>
    Task<IDisposable> PrepareAsync(
        IReadOnlyList<BackgroundMatteWanted> wanted,
        IProgress<BackgroundMattePreparationProgress>? progress,
        CancellationToken cancellationToken);
}
