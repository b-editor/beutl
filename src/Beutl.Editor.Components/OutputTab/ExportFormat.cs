using Beutl.Media;
using Beutl.Media.Encoding;

namespace Beutl.Editor.Components.OutputTab;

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
        { Elsewhere: { } step } => Step(step, progress.Remaining),
        { Stage: OutputStage.Waiting } => ExportStrings.Waiting,
        { Stage: OutputStage.Analyzing } => Analyzing(ExportStrings.AnalyzingBackgrounds, progress),
        { Stage: OutputStage.AnalyzingMotion } => Analyzing(ExportStrings.AnalyzingMotion, progress),
        { Stage: OutputStage.Downloading } => $"{GraphicsStrings.BackgroundRemoval_Downloading} {Percent(progress.Ratio ?? 0)}",
        { Stage: OutputStage.Measuring } => string.Format(ExportStrings.MeasuringSound, Percent(progress.Ratio ?? 0)),
        { Stage: OutputStage.Publishing or OutputStage.Published } => ExportStrings.Finishing,
        _ => PercentAndRemaining(progress.Ratio ?? 0, progress.Remaining),
    };

    private static string Analyzing(string format, OutputProgress progress)
    {
        string done = string.Format(format, Percent(progress.Ratio ?? 0));
        return progress.Remaining is { } left ? string.Format(ExportStrings.PercentAndRemaining, done, Time(left)) : done;
    }

    private static string PercentAndRemaining(double ratio, TimeSpan? remaining)
        => remaining is { } time ? string.Format(ExportStrings.PercentAndRemaining, Percent(ratio), Time(time)) : Percent(ratio);

    // What another computer is at.
    private static string Step(OutputStepProgress step, TimeSpan? remaining)
    {
        string text = step switch
        {
            { IsCutOff: true } => ExportStrings.Reconnecting,
            { Step: OutputStep.Preparing } => ExportStrings.Preparing,
            { Step: OutputStep.Sending } => string.Format(ExportStrings.Sending, Part(step.Done, step.Total)),
            { Step: OutputStep.Waiting } => ExportStrings.Waiting,
            { Step: OutputStep.Receiving } => string.Format(ExportStrings.Receiving, Percent(step.Ratio ?? 0)),
            _ => PercentAndRemaining(step.Ratio ?? 0, remaining),
        };
        return step.WasMadeMeanwhile ? ExportStrings.Completed + Separator + text : text;
    }

    // Both in the unit of the whole.
    public static string Part(double done, double total) => total switch
    {
        < 999_500 => $"{done / 1e3:0} / {total / 1e3:0} KB",
        < 9.995e8 => $"{done / 1e6:0} / {total / 1e6:0} MB",
        _ => $"{done / 1e9:0.0} / {total / 1e9:0.0} GB",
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

    // The same where the time does not matter any more after a day or two.
    public static string Day(DateTimeOffset at)
    {
        DateTime local = at.LocalDateTime;
        return local.Date >= DateTime.Today.AddDays(-1) ? Moment(at) : local.ToString(local.Year == DateTime.Today.Year ? "M" : "d", CultureInfo.CurrentCulture);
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

    // One that is typed, as a loudness or a limit.
    public static string Number(double value) => value.ToString("0.#", CultureInfo.CurrentCulture);

    public static string Loudness(double lufs) => $"{lufs:0.0} LUFS";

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
