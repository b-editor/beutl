using Beutl.Media.Decoding;

namespace Beutl.Media.Mattes;

/// <summary>
/// Finds the subjects of pictures for <see cref="Graphics.Effects.BackgroundRemoval"/>. A host that has a model for it registers one in the
/// <see cref="DecoderRegistry"/>; the engine only asks it for mattes.
/// </summary>
/// <remarks>
/// Finding the subjects of one picture can take seconds, so a preview never waits: it gets what is there, draws the picture as it is
/// where nothing is, and is told by <see cref="MatteAdded"/> when a matte that it asked for has come. All members are called from the
/// render thread, and from others.
/// </remarks>
public interface IBackgroundMatteProvider
{
    /// <summary>Raised on any thread when a matte that was asked for, and was not there, has come.</summary>
    event EventHandler? MatteAdded;

    /// <summary>Gets the matte of a frame of a file.</summary>
    /// <returns>
    /// The matte, or <see langword="null"/> while there is none, which never happens to a request that waits. It is also
    /// <see langword="null"/> where no subject is found anywhere in the file, so that its pictures are drawn as they are.
    /// </returns>
    /// <exception cref="BackgroundMatteException">The request waits, and the subjects cannot be looked for.</exception>
    BackgroundMatte? FindForFile(MediaFrame frame, in BackgroundMatteRequest request);

    /// <summary>Gets the matte of a picture that is no frame of a file, such as a group or a scene, by what it shows.</summary>
    /// <param name="picture">The picture. It stays the caller's, and is not read after the call.</param>
    /// <param name="request">How the matte is wanted.</param>
    /// <returns>The matte, or <see langword="null"/> while there is none, which never happens to a request that waits.</returns>
    /// <exception cref="BackgroundMatteException">The request waits, and the subjects cannot be looked for.</exception>
    BackgroundMatte? FindForPicture(Bitmap picture, in BackgroundMatteRequest request);
}

/// <summary>A frame of a video file, or an image file.</summary>
/// <param name="Path">The full path of the file.</param>
/// <param name="Index">The frame of a video, counted at the video's own frame rate, and <see langword="null"/> for an image.</param>
/// <param name="Deinterlace">How the video is deinterlaced, which decides what its frames are.</param>
public readonly record struct MediaFrame(string Path, int? Index, VideoDeinterlaceOptions Deinterlace = default);

/// <summary>How a matte is wanted.</summary>
/// <param name="Folder">The folder of the project that the mattes are kept with, or <see langword="null"/> where there is none.</param>
/// <param name="Accuracy">Which model finds the subjects.</param>
/// <param name="ReducesFlicker">Whether the frames around a frame of a video have a say in its matte.</param>
/// <param name="Waits">Whether a matte that is not there is made before the call returns, as for a render that writes what it draws.</param>
/// <param name="CancellationToken">Cancels the wait.</param>
/// <param name="Picks">
/// The clicks that pick the subjects to keep, or <see langword="null"/> to keep every one that the model finds. They are about frames of
/// a file, so a picture that is no frame of one keeps every subject.
/// </param>
/// <param name="Strokes">
/// The strokes of the brush that correct the mattes, or <see langword="null"/> without any. They are about frames of a file as well.
/// </param>
public readonly record struct BackgroundMatteRequest(
    string? Folder,
    BackgroundRemovalAccuracy Accuracy,
    bool ReducesFlicker,
    bool Waits,
    CancellationToken CancellationToken,
    BackgroundRemovalPicks? Picks = null,
    BackgroundRemovalStrokes? Strokes = null);

/// <summary>The subjects of a picture could not be looked for, for want of the model or of memory for example.</summary>
public sealed class BackgroundMatteException(string message, Exception? innerException = null) : Exception(message, innerException);
