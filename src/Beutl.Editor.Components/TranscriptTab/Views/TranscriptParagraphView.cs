using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using Beutl.Editor.Components.TranscriptTab.ViewModels;
using Beutl.Speech;
using Beutl.Speech.Editing;

namespace Beutl.Editor.Components.TranscriptTab.Views;

// One paragraph with the time of its first word. It draws its words itself, as a long recording has thousands of them.
internal sealed class TranscriptParagraphView : Control
{
    private const double TimeWidth = 44;
    private const double LineHeight = 28;
    private const double Below = 10;
    private const double TextSize = 14;
    private const double SmallSize = 12;
    // On each side of the text of a silence, the space to the next word and the space in its fill.
    private const string SilenceBefore = "\u2005\u2002";
    private const string SilenceAfter = "\u2002\u2005";
    // A line may end before a silence, but not in it.
    private const string BreakBefore = "\u200B";
    private const char NoBreak = '\u2060';
    // What of the characters above lies outside of the fill, and what outside of the letters.
    private const int SilenceStart = 3;
    private const int SilenceEnd = 2;
    private const int SilenceTextStart = 5;
    private const int SilenceTextEnd = 4;
    private TextLayout? _layout;
    private (int Start, int Length)[] _places = [];
    private double _layoutWidth;

    static TranscriptParagraphView()
    {
        AffectsRender<TranscriptParagraphView>(TextElement.ForegroundProperty);
    }

    public required TranscriptTabViewModel ViewModel { get; init; }

    // The list puts another paragraph into a view it has already made.
    public TranscriptParagraph Paragraph { get; private set; } = TranscriptParagraph.Empty;

    // The word below a point, or the nearest one in its line.
    public TranscriptItem? Find(Point point, bool nearest)
    {
        if (_layout is not { } layout || Paragraph.Items.Count == 0)
            return null;
        var inText = new Point(point.X - TimeWidth, point.Y);
        if (!nearest && (inText.X < 0 || inText.Y < 0 || inText.Y > layout.Height))
            return null;
        TextHitTestResult hit = layout.HitTestPoint(inText);
        if (!nearest && !hit.IsInside)
            return null;
        int at = hit.TextPosition;
        int index = Array.FindIndex(_places, place => at >= place.Start && at < place.Start + place.Length);
        return Paragraph.Items[index < 0 ? Paragraph.Items.Count - 1 : index];
    }

    public bool IsOnTime(Point point) => point.X < TimeWidth && point.Y < LineHeight;

    // Where a word is, for the box in which it is corrected.
    public Rect? GetBounds(TranscriptItem first, TranscriptItem last)
    {
        int from = IndexOf(first);
        int to = IndexOf(last);
        if (_layout == null || from < 0 || to < from)
            return null;
        Rect? bounds = null;
        foreach (Rect rect in _layout.HitTestTextRange(_places[from].Start, _places[to].Start + _places[to].Length - _places[from].Start))
        {
            // Of a word in two lines the first part.
            if (rect.Width > 0)
                bounds ??= rect;
        }

        return bounds?.Translate(new Vector(TimeWidth, 0));
    }

    public override void Render(DrawingContext context)
    {
        if (_layout is not { } layout)
            return;
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        // Above their fills the letters of selected words are white.
        layout = CreateLayout(_layoutWidth);
        _layout?.Dispose();
        _layout = layout;
        IBrush secondary = GetBrush("TextSecondaryBrush");
        string time = Paragraph.SceneStart is { } start ? Format(start) : "–";
        using (var label = new TextLayout(time, GetTypeface(), SmallSize, secondary))
            label.Draw(context, new Point(3, (LineHeight - label.Height) / 2));

        for (int i = 0; i < Paragraph.Items.Count; i++)
        {
            TranscriptItem item = Paragraph.Items[i];
            bool isSelected = ViewModel.Selection.Contains(item);
            bool isFound = ViewModel.IsFound(item);
            if (!isSelected && !isFound && !item.IsSilence)
                continue;
            (int from, int to) = (_places[i].Start, _places[i].Start + _places[i].Length);
            if (isSelected && i + 1 < Paragraph.Items.Count && ViewModel.Selection.Contains(Paragraph.Items[i + 1]))
            {
                // Selected words that follow each other have one fill.
                while (i + 1 < Paragraph.Items.Count && ViewModel.Selection.Contains(Paragraph.Items[i + 1]))
                    i++;
                to = _places[i].Start + _places[i].Length;
                Fill(from, to, GetBrush("AccentBrush"), null, 3, 3);
            }
            else if (item.IsSilence)
            {
                Fill(from + SilenceStart, to - SilenceEnd, GetBrush(isSelected ? "AccentBrush" : "BlockFillBrush"), null, 6, 4, isOne: true);
            }
            else
            {
                Fill(from, to, GetBrush(isSelected ? "AccentBrush" : "FillOffBrush"), isSelected ? null : new Pen(GetBrush("LineStrongBrush")), 3, 3);
            }
        }

        void Fill(int from, int to, IBrush brush, IPen? pen, double radius, double inset, bool isOne = false)
        {
            IEnumerable<Rect> rects = layout.HitTestTextRange(from, to - from);
            // In a text from the right to the left the number and the spaces around it are parts of their own.
            if (isOne)
                rects = [rects.Where(static rect => rect.Width > 0).Aggregate(default(Rect), static (all, rect) => all == default ? rect : all.Union(rect))];
            foreach (Rect rect in rects)
            {
                // The text ends a line with spaces that are not seen.
                if (rect.Width <= 0)
                    continue;
                var area = new Rect(TimeWidth + rect.X, Math.Floor(rect.Y / LineHeight) * LineHeight + inset, rect.Width, LineHeight - 2 * inset);
                context.DrawRectangle(brush, pen, area, radius, radius);
            }
        }

        layout.Draw(context, new Point(TimeWidth, 0));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width;
        if (_layout == null || _layoutWidth != width)
        {
            _layout?.Dispose();
            _layoutWidth = width;
            _layout = CreateLayout(width);
        }

        return new Size(width, _layout.Height + Below);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Paragraph = DataContext as TranscriptParagraph ?? TranscriptParagraph.Empty;
        _layout?.Dispose();
        _layout = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ViewModel.MarksChanged += InvalidateVisual;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ViewModel.MarksChanged -= InvalidateVisual;
        base.OnDetachedFromVisualTree(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ParagraphPeer(this);

    private int IndexOf(TranscriptItem item)
    {
        for (int i = 0; i < Paragraph.Items.Count; i++)
        {
            if (Paragraph.Items[i] == item)
                return i;
        }

        return -1;
    }

    private TextLayout CreateLayout(double width)
    {
        var text = new System.Text.StringBuilder();
        var places = new (int, int)[Paragraph.Items.Count];
        var styles = new List<ValueSpan<TextRunProperties>>();
        IBrush primary = GetBrush("TextPrimaryBrush");
        IBrush faint = GetBrush("TextFaintBrush");
        Typeface typeface = GetTypeface();
        for (int i = 0; i < Paragraph.Items.Count; i++)
        {
            TranscriptItem item = Paragraph.Items[i];
            int start = text.Length;
            text.Append(item.IsSilence ? BreakBefore + string.Join(NoBreak, $"{SilenceBefore}{item.Text}{SilenceAfter}".ToCharArray()) : item.Text);
            places[i] = (start, text.Length - start);
            bool isSelected = ViewModel.Selection.Contains(item);
            IBrush brush = isSelected ? GetBrush("OnAccentBrush")
                : item.IsCut || item.Clip.IsLocked ? faint
                : item == ViewModel.Playing ? GetBrush("AccentTextBrush")
                : item.IsSilence ? GetBrush("TextSecondaryBrush") : primary;
            TextDecorationCollection? decorations = item.IsCut
                ? [new TextDecoration { Location = TextDecorationLocation.Strikethrough }]
                : item.IsFiller && !isSelected
                    ?
                    [
                        new TextDecoration
                        {
                            Location = TextDecorationLocation.Underline, Stroke = GetBrush("LineStrongBrush"), StrokeOffset = 4,
                            StrokeThickness = 1.5, StrokeThicknessUnit = TextDecorationUnit.Pixel, StrokeOffsetUnit = TextDecorationUnit.Pixel,
                            StrokeDashArray = [1, 1.6],
                        },
                    ]
                    : null;
            if (item.IsSilence)
            {
                // The line through a silence is as long as its letters.
                var plain = new GenericTextRunProperties(typeface, SmallSize, null, brush);
                styles.Add(new ValueSpan<TextRunProperties>(start, SilenceTextStart, plain));
                styles.Add(new ValueSpan<TextRunProperties>(
                    start + SilenceTextStart, text.Length - start - SilenceTextStart - SilenceTextEnd,
                    new GenericTextRunProperties(typeface, SmallSize, decorations, brush)));
                styles.Add(new ValueSpan<TextRunProperties>(text.Length - SilenceTextEnd, SilenceTextEnd, plain));
            }
            else
            {
                styles.Add(new ValueSpan<TextRunProperties>(
                    start, text.Length - start, new GenericTextRunProperties(typeface, TextSize, decorations, brush)));
            }
        }

        _places = places;
        bool isRightToLeft = SpeechText.IsRightToLeft(string.Concat(Paragraph.Items.Select(static item => item.Word?.Text)));
        return new TextLayout(
            text.ToString(), typeface, TextSize, primary, textAlignment: isRightToLeft ? TextAlignment.Right : TextAlignment.Left,
            textWrapping: TextWrapping.Wrap, flowDirection: isRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            maxWidth: Math.Max(40, width - TimeWidth), lineHeight: LineHeight, textStyleOverrides: styles);
    }

    private Typeface GetTypeface() => new(TextElement.GetFontFamily(this));

    private IBrush GetBrush(string key) => this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush brush ? brush : Brushes.Gray;

    internal static string Format(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes}:{time.Seconds:00}";
    }

    // The words are drawn and not controls, so this is all that a screen reader has of them.
    private sealed class ParagraphPeer(TranscriptParagraphView owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override string GetNameCore()
        {
            string text = string.Concat(owner.Paragraph.Items.Where(static item => item is { IsCut: false, IsSilence: false }).Select(static item => item.Text));
            return owner.Paragraph.SceneStart is { } start ? $"{Format(start)} {text}" : text;
        }

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }
}
