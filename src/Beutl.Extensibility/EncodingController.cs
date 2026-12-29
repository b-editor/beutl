using Beutl.Media;
using Beutl.Media.Encoding;

namespace Beutl.Extensibility;

public abstract class EncodingController(string outputFile)
{
    public string OutputFile { get; } = outputFile;

    /// <summary>
    /// Gets the files <see cref="Encode"/> wrote, which Beutl publishes together after it returns.
    /// By default this is only <see cref="OutputFile"/>.
    /// </summary>
    /// <remarks>
    /// To write several files, such as an image sequence, write them next to <see cref="OutputFile"/> and return
    /// their paths here. That folder may be a temporary one: each file reaches the folder the user chose under
    /// its own name. A failed or cancelled export puts back, as far as it can, the files it replaced there; the
    /// export's error names any file it could not put back and, when publishing failed, the folder that keeps the
    /// new files. Files in other folders are refused. When another computer exports, several files only come back
    /// under the name of <see cref="OutputFile"/> with a number before the ending, such as clip_0001.png.
    /// This is read after <see cref="Encode"/> returns, on any thread.
    /// </remarks>
    public virtual IReadOnlyList<string> OutputFiles => [OutputFile];

    public abstract VideoEncoderSettings VideoSettings { get; }

    public abstract AudioEncoderSettings AudioSettings { get; }

    /// <summary>Whether the selected settings and container use the graphics pass.</summary>
    public virtual bool IsVideoEnabled => true;

    /// <summary>Whether the selected settings and container use the audio pass.</summary>
    public virtual bool IsAudioEnabled => true;

    /// <summary>
    /// Optional target SDR color space when the encoder consumes premultiplied 8-bit BGRA frames directly.
    /// When non-null, the host may convert linear F16 frames to Bgra8888/Premul in this color space on the GPU
    /// prior to readback. Returning null keeps linear RgbaF16 frames.
    /// </summary>
    public virtual BitmapColorSpace? PreferredSdrFrameColorSpace => null;

    /// <summary>
    /// Encodes the frames and samples produced by the given providers to <see cref="OutputFile"/>.
    /// </summary>
    /// <remarks>
    /// The caller retains ownership of <paramref name="frameProvider"/> and <paramref name="sampleProvider"/>
    /// and is responsible for disposing them after this method returns or throws. Implementations are
    /// consumers, not owners: they must <b>not</b> call <see cref="IDisposable.Dispose"/> on either argument.
    /// Disposing a provider tears down resources the caller still owns (e.g. it cancels a background producer
    /// task feeding the provider), so the usual "the last user disposes" heuristic does not apply here.
    /// </remarks>
    public abstract ValueTask Encode(
        IFrameProvider frameProvider, ISampleProvider sampleProvider, CancellationToken cancellationToken);
}
