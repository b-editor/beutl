using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Media.Decoding;
using Beutl.Media.Source;

namespace Beutl.Media.Proxy;

internal sealed class ProxyMediaReader(
    MediaReader inner,
    IDisposable pin,
    ProxyResolution resolution) : MediaReader
{
    public override VideoStreamInfo VideoInfo => field ??= inner.VideoInfo with
    {
        DetectedFieldOrder = resolution.DetectedFieldOrder,
        DeinterlaceStatus = resolution.DeinterlaceStatus,
        // A constant-rate proxy quantizes its final timestamp to the output frame grid.
        Duration = resolution.OriginalDuration ?? inner.VideoInfo.Duration,
    };

    public override AudioStreamInfo AudioInfo => inner.AudioInfo;

    public override bool HasVideo => inner.HasVideo;

    public override bool HasAudio => inner.HasAudio;

    internal override bool HasAudioStream => inner.HasAudioStream;

    public override ProxyResolution? ProxyResolution => resolution;

    public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        return inner.ReadVideo(frame, out image);
    }

    public override bool ReadVideoThumbnail(int frame, bool allowKeyframe, [NotNullWhen(true)] out Ref<Bitmap>? image)
        => inner.ReadVideoThumbnail(frame, allowKeyframe, out image);

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        return inner.ReadAudio(start, length, out sound);
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            try
            {
                if (disposing)
                    inner.Dispose();
            }
            finally
            {
                // Released on the finalizer path too, or an abandoned reader pins the proxy against
                // eviction forever. The pin comes from whatever IProxyResolver is installed, so on the
                // finalizer thread the release is best-effort: an escaping exception would kill the process.
                if (disposing)
                {
                    pin.Dispose();
                }
                else
                {
                    try
                    {
                        pin.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }
}
