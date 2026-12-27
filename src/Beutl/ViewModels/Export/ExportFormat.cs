using Beutl.Editor.Components.OutputTab;
using Beutl.Media;
using Beutl.Media.Encoding;

namespace Beutl.ViewModels.Export;

// How the export panel writes times, sizes and rates.
internal static class ExportFormat
{
    // Between the facts of a line.
    public static string Separator => $" {ExportStrings.Separator} ";

    public static string About(string text) => string.Format(ExportStrings.About, text);

    public static string Percent(double ratio)
        => (Math.Floor(Math.Clamp(ratio, 0, 1) * 100) / 100).ToString("P0", CultureInfo.CurrentCulture);

    public static string Progress(OutputProgress progress) => progress switch
    {
        { Stage: OutputStage.Publishing or OutputStage.Published } => ExportStrings.Finishing,
        { Ratio: { } ratio, Remaining: { } remaining } => string.Format(ExportStrings.PercentAndRemaining, Percent(ratio), Time(remaining)),
        { Ratio: { } ratio } => Percent(ratio),
        _ => Percent(0),
    };

    // A time that something takes.
    public static string Time(TimeSpan time)
    {
        int seconds = (int)Math.Max(1, Math.Ceiling(time.TotalSeconds));
        return seconds < 60 ? string.Format(ExportStrings.Seconds, seconds)
            : seconds < 600 && seconds % 60 != 0 ? string.Format(ExportStrings.MinutesAndSeconds, seconds / 60, seconds % 60)
            : string.Format(ExportStrings.Minutes, (int)Math.Round(seconds / 60.0));
    }

    // When something ended.
    public static string Moment(DateTimeOffset at)
    {
        DateTime local = at.LocalDateTime;
        string time = local.ToString("t", CultureInfo.CurrentCulture);
        return local.Date == DateTime.Today ? string.Format(ExportStrings.Today, time)
            : local.Date == DateTime.Today.AddDays(-1) ? string.Format(ExportStrings.Yesterday, time)
            : local.ToString("g", CultureInfo.CurrentCulture);
    }

    // The length of a video, or a place in it. With tenths for a short one.
    public static string Length(MediaTime time, bool tenths = false)
    {
        TimeSpan span = TimeSpan.FromSeconds(Math.Round(time.ToSeconds(), tenths ? 1 : 0));
        return span.ToString(span.TotalHours >= 1 ? @"h\:mm\:ss" : tenths ? @"m\:ss\.f" : @"m\:ss", CultureInfo.InvariantCulture);
    }

    // Each step ends where its figure would round up to the next one.
    public static string Size(double bytes) => bytes switch
    {
        < 999_500 => $"{Math.Max(1, bytes / 1e3):0} KB",
        < 9.95e6 => $"{bytes / 1e6:0.#} MB",
        < 9.95e7 => $"{bytes / 1e6:0} MB",
        < 9.95e8 => $"{Math.Round(bytes / 1e7) * 10:0} MB",
        _ => $"{bytes / 1e9:0.#} GB",
    };

    public static string BitRate(double bitsPerSecond) => bitsPerSecond switch
    {
        < 999_500 => $"{bitsPerSecond / 1e3:0} kbps",
        < 9.95e6 => $"{bitsPerSecond / 1e6:0.#} Mbps",
        _ => $"{bitsPerSecond / 1e6:0} Mbps",
    };

    public static string FrameSize(PixelSize size) => $"{size.Width} × {size.Height}";

    public static string FrameRate(Rational rate) => $"{rate.ToDouble():0.##} fps";

    public static string SampleRate(int rate) => $"{rate / 1000d:0.###} kHz";

    public static string Color(VideoDynamicRange range) => range switch
    {
        VideoDynamicRange.Hdr10 => "HDR10 (PQ)",
        VideoDynamicRange.Hlg => "HLG",
        _ => "SDR",
    };

    public static string Channels(int count) => count switch
    {
        1 => ExportStrings.Mono,
        2 => ExportStrings.Stereo,
        6 => string.Format(ExportStrings.Surround, "5.1"),
        8 => string.Format(ExportStrings.Surround, "7.1"),
        _ => string.Format(ExportStrings.Channels, count),
    };
}
