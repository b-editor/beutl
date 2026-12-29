using Beutl.Logging;
using Beutl.Media.Decoding;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ComputerExports;

internal static class MediaCheck
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(MediaCheck));

    // Whether a decoder of this computer reads all of the streams.
    public static bool CanOpen(DecoderRegistry decoders, string file, MediaMode streams)
    {
        try
        {
            using MediaReader? reader = decoders.OpenMediaFile(file, new MediaOptions(streams));
            return reader is not null
                   && (!streams.HasFlag(MediaMode.Video) || reader.HasVideo)
                   && (!streams.HasFlag(MediaMode.Audio) || reader.HasAudio);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "A media file of an export could not be opened.");
            return false;
        }
    }
}
