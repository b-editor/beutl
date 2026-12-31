using Beutl.Graphics.Effects;

namespace Beutl.Editor.Components.DelayAnimationProperties.ViewModels;

// One part, what the delay is multiplied by before it starts, and when that is, in seconds after the movement that is
// delayed.
internal readonly record struct DelayChartRow(string Name, double Rank, double Start);

// When each part of a delayed animation moves. First is when the movement starts on the scene's clock, and Length how long
// it takes, both in seconds; the length is zero for one without keyframes.
internal sealed record DelayChart(IReadOnlyList<DelayChartRow> Rows, double First, double Length, string Count, string LastStart)
{
    // From the first part that starts to the last.
    public (double Low, double High) Starts { get; } = (Rows.Min(row => row.Start), Rows.Max(row => row.Start));

    // Null while there is nothing to compare.
    public static DelayChart? Create(DelayAnimationParts? shown, float delay, (MediaTime First, MediaTime Last)? movement)
    {
        if (shown is not { Parts: { Count: > 1 } parts } || !float.IsFinite(delay)) return null;

        DelayChartRow[] rows =
        [
            .. parts.Select((part, index) => new DelayChartRow(
                part.Text ?? (index + 1).ToString(CultureInfo.CurrentCulture), part.Rank, part.Rank * (double)delay / 1000)),
        ];
        string count = shown.TextUnit switch
        {
            null => GraphicsStrings.DelayAnimationEffect_Chart_Parts,
            TextAnimationUnit.Words => GraphicsStrings.DelayAnimationEffect_Chart_Words,
            TextAnimationUnit.Lines => GraphicsStrings.DelayAnimationEffect_Chart_Lines,
            _ => GraphicsStrings.DelayAnimationEffect_Chart_Characters,
        };
        double last = rows.Max(row => row.Start) - rows.Min(row => row.Start);
        return new DelayChart(
            rows,
            movement?.First.ToSeconds() ?? 0,
            movement is { } span ? (span.Last - span.First).ToSeconds() : 0,
            string.Format(CultureInfo.CurrentCulture, count, rows.Length),
            string.Format(CultureInfo.CurrentCulture, GraphicsStrings.DelayAnimationEffect_Chart_LastStart,
                last.ToString("0.00", CultureInfo.CurrentCulture)));
    }
}
