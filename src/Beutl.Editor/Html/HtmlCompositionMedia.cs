using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;

namespace Beutl.Editor.Html;

/// <summary>What a composition needs to know of the files its media clips name, and of the HTML files that can be compositions.</summary>
internal static class HtmlCompositionFiles
{
    /// <summary>Whether the file name is one of an HTML page.</summary>
    public static bool IsHtml(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);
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
        catch (Exception ex) when (ex is IOException or UnsupportedMediaException or InvalidOperationException or NotSupportedException)
        {
            // A file that cannot be read has no length that the composition could use; the planner says so and picks one.
        }

        return null;
    }
}
