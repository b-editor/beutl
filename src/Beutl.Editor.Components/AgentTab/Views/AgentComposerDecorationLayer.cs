using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;

namespace Beutl.Editor.Components.AgentTab.Views;

// Paints what spans more than a run behind the composer's text, from the presenter's own layout so it
// wraps and scrolls with the text: code block cards, quote bars, inline code chips and thematic breaks.
// It sits behind the presenter in the composer's template, so the selection and the text draw over it.
internal sealed class AgentComposerDecorationLayer : Control
{
    public static readonly StyledProperty<AgentComposerTextPresenter?> PresenterProperty = AvaloniaProperty.Register<
        AgentComposerDecorationLayer,
        AgentComposerTextPresenter?
    >(nameof(Presenter));

    // How far a code card reaches past its text on the left and right, into the prompt's padding.
    private const double CodeCardBleed = 6;
    private const double QuoteBarWidth = 3;

    private AgentComposerTextPresenter? _attached;

    static AgentComposerDecorationLayer()
    {
        AffectsRender<AgentComposerDecorationLayer>(PresenterProperty);
    }

    public AgentComposerTextPresenter? Presenter
    {
        get => GetValue(PresenterProperty);
        set => SetValue(PresenterProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (
            Presenter is not { Display: { } display } presenter
            || presenter.TranslatePoint(default, this) is not { } origin
        )
            return;

        TextLayout layout = presenter.TextLayout;
        IReadOnlyList<TextLine> lines = layout.TextLines;
        if (lines.Count == 0)
            return;

        var tops = new double[lines.Count + 1];
        for (int i = 0; i < lines.Count; i++)
            tops[i + 1] = tops[i] + lines[i].Height;

        double right = origin.X + Math.Max(Bounds.Width - origin.X, presenter.Bounds.Width);
        IBrush cardFill = ResolveBrush("ControlAltFillColorSecondaryBrush", Color.FromArgb(20, 128, 128, 128));
        IBrush divider = ResolveBrush("DividerStrokeColorDefaultBrush", Color.FromArgb(48, 128, 128, 128));
        IBrush quoteFill = ResolveBrush("ControlFillColorDefaultBrush", Color.FromArgb(16, 128, 128, 128));
        IBrush quoteBar = ResolveBrush("ControlStrokeColorDefaultBrush", Color.FromArgb(64, 128, 128, 128));
        IBrush chip = ResolveBrush("SubtleFillColorSecondaryBrush", Color.FromArgb(24, 128, 128, 128));
        var dividerPen = new Pen(divider, 1);

        foreach (AgentComposerBlock block in display.Blocks)
        {
            if (block.End <= block.Start)
                continue;

            switch (block.Kind)
            {
                case AgentComposerBlockKind.Code:
                    DrawCodeCard(context, display, layout, tops, origin, right, block, cardFill, dividerPen);
                    break;
                case AgentComposerBlockKind.InlineCode:
                    foreach (Rect rect in layout.HitTestTextRange(block.Start, block.End - block.Start))
                    {
                        if (rect.Width > 0)
                            context.DrawRectangle(chip, null, rect.Translate(origin), 4, 4);
                    }

                    break;
            }
        }

        DrawQuotes(context, display, layout, tops, origin, right, quoteFill, quoteBar);

        foreach (AgentComposerHiddenSyntax hidden in display.Hidden)
        {
            if (hidden.Marker.Kind != AgentComposerMarkerKind.ThematicBreak)
                continue;

            int line = LineIndex(layout, hidden.Start);
            double y = Math.Round(origin.Y + (tops[line] + tops[line + 1]) / 2) + 0.5;
            double x = origin.X + layout.HitTestTextPosition(hidden.Start).X;
            context.DrawLine(dividerPen, new Point(x, y), new Point(right, y));
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PresenterProperty)
            Attach(change.GetNewValue<AgentComposerTextPresenter?>());
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Attach(Presenter);
        ActualThemeVariantChanged += OnInvalidated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnInvalidated;
        Attach(null);
        base.OnDetachedFromVisualTree(e);
    }

    private static void DrawCodeCard(
        DrawingContext context,
        AgentComposerDisplay display,
        TextLayout layout,
        double[] tops,
        Point origin,
        double right,
        AgentComposerBlock block,
        IBrush fill,
        IPen divider
    )
    {
        int first = LineIndex(layout, block.Start);
        int last = LineIndex(layout, Math.Max(block.Start, block.End - 1));
        double top = origin.Y + tops[first];
        double bottom = origin.Y + tops[last + 1];
        double left = origin.X + layout.HitTestTextPosition(block.Start).X - CodeCardBleed;
        var card = new Rect(left, top, Math.Max(0, right + CodeCardBleed - left), bottom - top);
        context.DrawRectangle(fill, divider, card.Deflate(0.5), 7, 7);

        // While the opening fence is hidden, its line holds the language and closes like the
        // timeline's code header.
        bool headerHidden = display.Hidden.Any(hidden =>
            hidden.Marker.Kind == AgentComposerMarkerKind.FenceOpen && hidden.Start == block.Start
        );
        if (headerHidden && last > first)
        {
            double y = Math.Round(origin.Y + tops[first + 1]) + 0.5;
            context.DrawLine(divider, new Point(card.Left + 1, y), new Point(card.Right - 1, y));
        }
    }

    // Each quoted line gets the quote's tint and a bar where its '>' is. Lazy continuation lines have
    // no '>' and are left plain, as is a line while its '>' shows.
    private static void DrawQuotes(
        DrawingContext context,
        AgentComposerDisplay display,
        TextLayout layout,
        double[] tops,
        Point origin,
        double right,
        IBrush fill,
        IBrush bar
    )
    {
        var levels = new SortedDictionary<int, List<Rect>>();
        foreach (AgentComposerHiddenSyntax hidden in display.Hidden)
        {
            if (hidden.Marker.Kind != AgentComposerMarkerKind.Quote)
                continue;

            int first = LineIndex(layout, hidden.Start);
            int lineEnd = display.Text.IndexOf('\n', hidden.Start);
            int last = LineIndex(layout, lineEnd < 0 ? display.Text.Length : Math.Max(hidden.Start, lineEnd));
            double x = Math.Round(origin.X + layout.HitTestTextPosition(hidden.Start).X);
            var rect = new Rect(x, origin.Y + tops[first], Math.Max(0, right - x), tops[last + 1] - tops[first]);

            if (!levels.TryGetValue(hidden.Marker.Level, out List<Rect>? rects))
                levels[hidden.Marker.Level] = rects = [];

            // Consecutive quoted lines at the same column join into one block.
            if (rects.Count > 0 && Math.Abs(rects[^1].X - rect.X) < 0.5 && Math.Abs(rects[^1].Bottom - rect.Top) < 0.5)
                rects[^1] = rects[^1].Union(rect);
            else
                rects.Add(rect);
        }

        foreach (List<Rect> rects in levels.Values)
        {
            foreach (Rect rect in rects)
                DrawQuote(context, rect, fill, bar);
        }
    }

    private static void DrawQuote(DrawingContext context, Rect rect, IBrush fill, IBrush bar)
    {
        context.DrawRectangle(fill, null, rect, 4, 4);
        context.DrawRectangle(bar, null, new Rect(rect.X, rect.Y, QuoteBarWidth, rect.Height), 1.5, 1.5);
    }

    private static int LineIndex(TextLayout layout, int index)
    {
        TextLine last = layout.TextLines[^1];
        int length = last.FirstTextSourceIndex + last.Length;
        int line = layout.GetLineIndexFromCharacterIndex(Math.Clamp(index, 0, Math.Max(0, length)), false);
        return Math.Clamp(line, 0, layout.TextLines.Count - 1);
    }

    private IBrush ResolveBrush(string key, Color fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush brush
            ? brush
            : new ImmutableSolidColorBrush(fallback);

    private void Attach(AgentComposerTextPresenter? presenter)
    {
        if (ReferenceEquals(_attached, presenter))
            return;

        if (_attached is not null)
        {
            _attached.LayoutUpdated -= OnInvalidated;
        }

        _attached = presenter;
        if (_attached is not null)
        {
            _attached.LayoutUpdated += OnInvalidated;
        }

        InvalidateVisual();
    }

    private void OnInvalidated(object? sender, EventArgs e) => InvalidateVisual();
}
