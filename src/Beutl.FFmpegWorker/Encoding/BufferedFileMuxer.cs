using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;

namespace Beutl.FFmpegWorker.Encoding;

/// <summary>
/// A muxer that writes a file it opens by path through a buffer, and keeps the path as the URL of its format context.
/// </summary>
/// <remarks>
/// <see cref="MediaMuxer.Create(string, OutputFormat, string, MediaDictionary)"/> opens the file with
/// <c>AVIO_FLAG_DIRECT</c>, which hands each packet to FFmpeg's file protocol in one write. The protocol takes at most
/// 256 KiB in a write and fails a larger one with EIO. Opened without that flag, as the ffmpeg tool does, a packet goes
/// through the buffer of the <c>AVIOContext</c> in writes the protocol takes. A muxer over a <see cref="Stream"/> is
/// buffered too, but its format context has no URL, and <c>movflags=+faststart</c> reopens the output by its URL.
/// </remarks>
internal sealed unsafe class BufferedFileMuxer : MediaMuxer
{
    private BufferedFileMuxer(AVFormatContext* context)
        : base(context)
    {
    }

    public static BufferedFileMuxer Create(string path, OutputFormat format)
    {
        AVFormatContext* context = null;
        ffmpeg.avformat_alloc_output_context2(&context, format, null, path).ThrowIfError();

        MediaIOContext? io = null;
        // A format such as image2 opens its files itself and takes no AVIOContext.
        if ((context->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
        {
            try
            {
                io = MediaIOContext.Open(path, ffmpeg.AVIO_FLAG_WRITE);
            }
            catch
            {
                ffmpeg.avformat_free_context(context);
                throw;
            }

            context->pb = io;
        }

        // The muxer owns the AVIOContext from here and closes it once, when it is disposed.
        return new BufferedFileMuxer(context) { _ioContext = io };
    }
}
