using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Editor.Html;

/// <summary>What a composition needs to know of the files its media clips name, and of the HTML files that can be compositions.</summary>
internal static class HtmlCompositionFiles
{
    /// <summary>Whether the file name is one of an HTML page.</summary>
    public static bool IsHtml(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the picture of an image file has more than one frame, such as an animated GIF or WebP: an image of Beutl's shows the
    /// first and does not play the others.
    /// </summary>
    public static bool IsAnimatedImage(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            using SKCodec? codec = SKCodec.Create(path);
            return codec?.FrameCount > 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The size in pixels of the picture of an image or a video file, as Beutl draws it, or null when it cannot be read.
    /// </summary>
    public static (double Width, double Height)? GetMediaSize(DecoderRegistry decoders, string path, HtmlClipKind kind)
    {
        ArgumentNullException.ThrowIfNull(decoders);
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var context = new CompositionContext(MediaTime.Zero) { Decoders = decoders };
            PixelSize size;
            if (kind == HtmlClipKind.Image)
            {
                using ImageSource.Resource image = ImageSource.Open(path).ToResource(context);
                size = image.IsOffline ? default : image.FrameSize;
            }
            else if (kind == HtmlClipKind.Video)
            {
                using VideoSource.Resource video = VideoSource.Open(path).ToResource(context);
                size = video.IsOffline ? default : video.FrameSize;
            }
            else
            {
                return null;
            }

            return size.Width > 0 && size.Height > 0 ? (size.Width, size.Height) : null;
        }
        catch (Exception ex)
            when (ex is IOException or UnsupportedMediaException or InvalidOperationException or NotSupportedException)
        {
            // A file that cannot be read has no size to lay it out by; the browser's own is used, or none is.
            return null;
        }
    }

    /// <summary>
    /// The length in seconds of a video or sound file, as the decoders read it, or null when it cannot be read or has none.
    /// </summary>
    public static double? GetMediaLength(DecoderRegistry decoders, string path)
    {
        ArgumentNullException.ThrowIfNull(decoders);
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var context = new CompositionContext(MediaTime.Zero) { Decoders = decoders };
            bool video = MediaFileMatcher.Matches(path, decoders.FileExtensions.RegisteredVideo);
            bool audio = MediaFileMatcher.Matches(path, decoders.FileExtensions.RegisteredAudio);
            if (video || !audio)
            {
                using VideoSource.Resource resource = VideoSource.Open(path).ToResource(context);
                if (!resource.IsOffline && resource.Duration > MediaTime.Zero)
                {
                    return resource.Duration.ToSeconds();
                }
            }

            if (audio)
            {
                using SoundSource.Resource resource = SoundSource.Open(path).ToResource(context);
                if (resource.Duration > MediaTime.Zero)
                {
                    return resource.Duration.ToSeconds();
                }
            }
        }
        catch (Exception ex)
            when (ex is IOException or UnsupportedMediaException or InvalidOperationException or NotSupportedException)
        {
            // A file that cannot be read has no length that the composition could use; the planner says so and picks one.
        }

        return null;
    }
}
