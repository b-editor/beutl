using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;

using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

/// <summary>
/// The ruler of the values, beside the graph. It looks like the ruler of the times above it (<c>TimelineScale</c>).
/// </summary>
public sealed partial class GraphEditorScale : GraphEditorRulerControl
{
    private const double FontSize = 12;
    // The ticks at a value, halfway to the next, and in between.
    private const double TextTickWidth = 15;
    private const double HalfTickWidth = 9;
    private const double TickWidth = 5;
    // The room between a value and its tick, and before the value.
    private const double TextGap = 5;
    private const double TextLeft = 2;

    private static readonly Typeface s_typeface = new(FontFamily.Default);
    private ImmutablePen? _tickPen;

    static GraphEditorScale()
    {
        AffectsRender<GraphEditorScale>(TickBrushProperty);
    }

    public GraphEditorScale()
        : base("GraphEditorScaleTextBrush")
    {
        ClipToBounds = true;
    }

    /// <summary>Gets or sets the brush of the ticks.</summary>
    [GeneratedStyledProperty]
    public partial IBrush? TickBrush { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TickBrushProperty)
            _tickPen = null;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width;
        double height = Bounds.Height;
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        _tickPen ??= new ImmutablePen(TickBrush?.ToImmutable(), 1);
        ValueRulerTicks ruler = Ticks;
        (long Index, double Y)[] ticks = [.. ruler.GetTicks(Baseline, Offset.Y, Offset.Y + height)];
        TextLayout[] texts = CreateTexts(ruler, ticks, width - TextLeft - TextGap);
        // Long values take room from the ticks beside them, all of which have the same width, so that the values end in
        // one line.
        double textTick = Math.Clamp(
            width - TextLeft - TextGap - texts.Select(text => text.Width).DefaultIfEmpty().Max(), 0, TextTickWidth);
        int next = 0;
        foreach ((long index, double y) in ticks)
        {
            double line = SnapToPixel(y, Offset.Y) - Offset.Y;
            double tick = Math.Min(textTick, ruler.IsHalfway(index) ? HalfTickWidth : TickWidth);
            if (ruler.HasText(index))
            {
                using TextLayout text = texts[next++];
                // A value at an end of the ruler stays whole.
                double top = Math.Clamp(line - 0.5 - (text.Height / 2), 0, Math.Max(0, height - text.Height));
                text.Draw(context, new(width - textTick - TextGap - text.Width, top));
                tick = textTick;
            }

            // What a long value leaves can be too little for a tick to be more than a dot.
            if (tick >= 2) context.DrawLine(_tickPen, new(width - tick, line), new(width, line));
        }
    }

    // The values in full, or with powers of ten where that is shorter and the ticks have no room otherwise. What is still
    // too long ends in an ellipsis.
    private TextLayout[] CreateTexts(ValueRulerTicks ruler, (long Index, double Y)[] ticks, double maxWidth)
    {
        long[] indexes = [.. ticks.Select(tick => tick.Index).Where(ruler.HasText)];
        string[] full = [.. indexes.Select(index => ruler.GetText(index))];
        TextLayout[] texts = Create(full);
        if (texts.All(text => !text.TextLines[0].HasCollapsed && text.Width <= maxWidth - TickWidth)) return texts;

        string[] powers = [.. indexes.Select(index => ruler.GetText(index, asPower: true))];
        if (powers.Max(text => text.Length) >= full.Max(text => text.Length)) return texts;

        foreach (TextLayout text in texts)
            text.Dispose();
        return Create(powers);

        TextLayout[] Create(string[] values) => [.. values.Select(value => new TextLayout(
            value, s_typeface, FontSize, Brush, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: maxWidth))];
    }
}
