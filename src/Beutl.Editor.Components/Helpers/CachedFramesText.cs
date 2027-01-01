using Beutl.Configuration;
using Beutl.Editor.Models;

namespace Beutl.Editor.Components.Helpers;

// What the ruler says of the frames that are kept.
internal static class CachedFramesText
{
    public static string Describe(CacheBlock frames, long bytes, Rational frameRate, TimeDisplayFormat format)
        => string.Format(CultureInfo.CurrentCulture, Strings.CachedFrames_Range,
            FormatTime(frames.Start, frameRate, format), FormatTime(frames.Start + frames.Length, frameRate, format))
            + "\n" + FormatSize(bytes);

    // As short as on the ruler: 0:03, or 0:03:12 between two seconds.
    private static string FormatTime(MediaTime time, Rational frameRate, TimeDisplayFormat format)
    {
        string text = TimeDisplayFormatter.Format(time, frameRate, format);
        if (format == TimeDisplayFormat.Frames) return text;

        int part = text.LastIndexOfAny([':', ';', '.']);
        if (text.AsSpan(part + 1).Trim('0').IsEmpty) text = text[..part];
        if (text.StartsWith("00:", StringComparison.Ordinal)) text = text[3..];
        return text.StartsWith('0') ? text[1..] : text;
    }

    private static string FormatSize(long bytes)
    {
        double megabytes = bytes / (1024d * 1024d);
        return megabytes < 1000
            ? string.Format(CultureInfo.CurrentCulture, "{0:N0} MB", Math.Max(megabytes, 1))
            : string.Format(CultureInfo.CurrentCulture, "{0:N1} GB", megabytes / 1024);
    }
}
