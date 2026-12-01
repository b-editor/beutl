using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;

namespace Beutl.Editor.Components.AgentTab.Views;

// A TextBox presenter that shows the prompt's Markdown formatted while the TextBox keeps editing the raw
// Markdown, so the caret, selection, undo, IME and what the agent receives all stay plain text. Hidden
// syntax is laid out as inline objects that the caret steps over whole, and the syntax at the caret shows
// again so it can be edited. The layout is rebuilt only when the syntax that shows changes, and that set
// is held still while the mouse drags a selection or an IME composition is open, so nothing moves under
// the pointer or the candidate window.
internal sealed class AgentComposerTextPresenter : TextPresenter
{
    public static readonly StyledProperty<bool> IsRevealActiveProperty =
        AvaloniaProperty.Register<AgentComposerTextPresenter, bool>(nameof(IsRevealActive));

    private Size _constraint;
    private AgentComposerMarkdownDocument _document = AgentComposerMarkdownDocument.Empty;
    private AgentComposerMarkdownDocument? _layoutDocument;
    private bool[] _layoutReveal = [];
    private bool _holdReveal;

    // Whether the syntax at the caret shows. The composer turns this on while the prompt has focus.
    public bool IsRevealActive
    {
        get => GetValue(IsRevealActiveProperty);
        set => SetValue(IsRevealActiveProperty, value);
    }

    // What the current TextLayout shows, or null while the prompt is empty.
    internal AgentComposerDisplay? Display { get; private set; }

    internal event EventHandler? DisplayChanged;

    // Keeps the syntax that shows as it is until ReleaseReveal, for a mouse selection in progress.
    internal void HoldReveal() => _holdReveal = true;

    internal void ReleaseReveal()
    {
        if (!_holdReveal)
            return;

        _holdReveal = false;
        InvalidateIfRevealChanged();
    }

    internal bool TryHitWidget(Point point, out AgentComposerMarker? marker, out int position)
    {
        marker = null;
        position = -1;
        // The layout first: after a text change, making it replaces the display, and the markers must be
        // those of the layout they are hit in.
        TextLayout layout = TextLayout;
        if (Display is not { } display)
            return false;
        foreach (AgentComposerHiddenSyntax hidden in display.Hidden)
        {
            if (hidden.Run is not (AgentComposerTaskRun or AgentComposerTableRun))
                continue;

            foreach (Rect bounds in layout.HitTestTextRange(hidden.Start, hidden.Run.Length))
            {
                Rect area = hidden.Run is AgentComposerTableRun ? new Rect(bounds.Position, hidden.Run.Size) : bounds;
                if (!area.Contains(point))
                    continue;

                marker = hidden.Marker;
                position = hidden.Run is AgentComposerTableRun table
                    && table.Table.TryHitCell(point - bounds.Position, out int cell)
                        ? cell
                        : hidden.Marker.Start;
                return true;
            }
        }

        return false;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _constraint = availableSize;
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // TextPresenter lays out again at the arranged width when it differs from the measured one. Its
        // constraint is private, so the same width is tracked here for CreateTextLayout.
        if (!AreClose(_constraint.Width, finalSize.Width))
            _constraint = new Size(Math.Ceiling(finalSize.Width), double.PositiveInfinity);

        return base.ArrangeOverride(finalSize);
    }

    protected override TextLayout CreateTextLayout()
    {
        string text = Text ?? string.Empty;
        string? preedit = PreeditText;
        if ((text.Length == 0 && string.IsNullOrEmpty(preedit)) || PasswordChar != default)
        {
            UpdateDisplay(null, null, []);
            return base.CreateTextLayout();
        }

        AgentComposerMarkdownDocument document = GetDocument();
        bool hold = (_holdReveal || !string.IsNullOrEmpty(preedit)) && ReferenceEquals(document, _layoutDocument);
        bool[] reveal = hold ? _layoutReveal : ComputeReveal(document);

        AgentComposerTypography typography = CreateTypography();
        int[]? tokens = AgentComposerCodeHighlighter.Highlight(
            document, AgentComposerCodeHighlighter.ThemeFor(ActualThemeVariant), typography);
        double maxWidth = Math.Abs(_constraint.Width) < 10 * double.Epsilon ? double.PositiveInfinity : _constraint.Width;
        int selectionStart = ShowSelectionHighlight ? SelectionStart : 0;
        int selectionEnd = ShowSelectionHighlight ? SelectionEnd : 0;
        AgentComposerDisplay display = AgentComposerDisplay.Create(
            document, reveal, typography, tokens, preedit, CaretIndex, selectionStart, selectionEnd, maxWidth);

        TextLayout layout = CreateLayout(display, typography, maxWidth);
        UpdateDisplay(display, document, reveal);
        return layout;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        // A caret move can show or hide syntax around the caret; the layout must change before
        // TextPresenter places the caret on it.
        if (change.Property == CaretIndexProperty || change.Property == IsRevealActiveProperty)
            InvalidateIfRevealChanged();

        base.OnPropertyChanged(change);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        InvalidateTextLayout();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) => InvalidateTextLayout();

    private void InvalidateIfRevealChanged()
    {
        if (_holdReveal || !string.IsNullOrEmpty(PreeditText) || _layoutDocument is null)
            return;

        AgentComposerMarkdownDocument document = GetDocument();
        // A text change has already invalidated the layout.
        if (!ReferenceEquals(document, _layoutDocument))
            return;

        if (!ComputeReveal(document).AsSpan().SequenceEqual(_layoutReveal))
            InvalidateTextLayout();
    }

    private AgentComposerMarkdownDocument GetDocument()
    {
        string text = Text ?? string.Empty;
        if (!string.Equals(_document.Text, text, StringComparison.Ordinal))
            _document = AgentComposerMarkdownDocument.Parse(text);
        return _document;
    }

    private bool[] ComputeReveal(AgentComposerMarkdownDocument document)
    {
        IReadOnlyList<AgentComposerMarker> markers = document.Markers;
        var reveal = new bool[markers.Count];
        if (!IsRevealActive)
            return reveal;

        int caret = CaretIndex;
        int tableEnd = -1;
        for (int i = 0; i < markers.Count; i++)
        {
            AgentComposerMarker marker = markers[i];
            // A table being edited shows all of its source.
            if (marker.Start < tableEnd || marker.IsRevealedBy(caret))
            {
                reveal[i] = true;
                if (marker.Kind == AgentComposerMarkerKind.Table)
                    tableEnd = Math.Max(tableEnd, marker.End);
            }
        }

        return reveal;
    }

    private void UpdateDisplay(AgentComposerDisplay? display, AgentComposerMarkdownDocument? document, bool[] reveal)
    {
        Display = display;
        _layoutDocument = document;
        _layoutReveal = reveal;
        DisplayChanged?.Invoke(this, EventArgs.Empty);
    }

    private AgentComposerTypography CreateTypography()
    {
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch, FontVariations);
        return new AgentComposerTypography(typeface, FontSize, FontFeatures)
        {
            Foreground = Foreground,
            Muted = ResolveBrush("TextFillColorSecondaryBrush", Color.FromRgb(140, 140, 140)),
            Link = ResolveBrush("AccentTextFillColorPrimaryBrush", Color.FromRgb(0, 120, 212)),
            SelectionForeground = ShowSelectionHighlight ? SelectionForegroundBrush : null,
            TaskBorder = ResolveBrush("DividerStrokeColorDefaultBrush", Color.FromArgb(48, 128, 128, 128)),
            // The timeline's task boxes keep LiveMarkdown's colors: a DodgerBlue box with a check in the text color.
            TaskCheckedFill = Brushes.DodgerBlue,
            TaskCheckMark = ResolveBrush("TextFillColorPrimaryBrush", Colors.White),
            TableBackground = ResolveBrush("ControlFillColorDefaultBrush", Color.FromArgb(16, 128, 128, 128)),
            TableBorder = ResolveBrush("DividerStrokeColorDefaultBrush", Color.FromArgb(48, 128, 128, 128)),
            CodeChip = ResolveBrush("SubtleFillColorSecondaryBrush", Color.FromArgb(24, 128, 128, 128)),
        };
    }

    private IBrush ResolveBrush(string key, Color fallback)
        => this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush brush
            ? brush
            : new ImmutableSolidColorBrush(fallback);

    // Lays the display out, hanging the wrapped lines of list items, quotes and code under their content.
    // A TextLayout has one paragraph indent for all of its lines, so each line's indent comes from a
    // paragraph property that TextFormatter reads once as it starts the line. Whether a line wraps
    // depends on its indent, so the indents are computed from a flush layout and refined until the lines
    // they produce ask for the same indents. If they never settle, or the lines did not take the indents,
    // the flush layout is kept, so a wrong indent is never shown.
    private TextLayout CreateLayout(AgentComposerDisplay display, AgentComposerTypography typography, double maxWidth)
    {
        var cache = new TextRunCache();
        TextLayout Build(double[]? indents) => new(
            display.Source,
            new ParagraphProperties(typography.Default, TextAlignment, TextWrapping, FlowDirection, LineHeight, LetterSpacing, indents),
            null,
            maxWidth,
            double.PositiveInfinity,
            0,
            cache);

        TextLayout flush = Build(null);
        if (TextWrapping == TextWrapping.NoWrap
            || !double.IsFinite(maxWidth)
            || FlowDirection != FlowDirection.LeftToRight
            || TextAlignment is not (TextAlignment.Left or TextAlignment.Start)
            || display.Document.HangingContentStarts.Count == 0)
        {
            return flush;
        }

        double[] indents = HangingIndents(flush, display, maxWidth);
        if (Array.TrueForAll(indents, indent => indent == 0))
            return flush;

        for (int pass = 0; pass < 3; pass++)
        {
            TextLayout candidate = Build(indents);
            double[] wanted = HangingIndents(candidate, display, maxWidth);
            if (HasIndents(candidate, wanted))
            {
                flush.Dispose();
                return candidate;
            }

            candidate.Dispose();
            indents = wanted;
        }

        return flush;
    }

    private static double[] HangingIndents(TextLayout layout, AgentComposerDisplay display, double maxWidth)
    {
        IReadOnlyList<TextLine> lines = layout.TextLines;
        var indents = new double[lines.Count];
        int sourceLine = -1;
        int contentStart = -1;
        TextLine? first = null;
        for (int i = 0; i < lines.Count; i++)
        {
            TextLine line = lines[i];
            int lineStart = LineStart(display.Text, line.FirstTextSourceIndex);
            if (lineStart != sourceLine)
            {
                sourceLine = lineStart;
                first = line;
                contentStart = display.HangingContentStart(lineStart);
                continue;
            }

            if (first is null || contentStart <= lineStart)
                continue;

            int hit = Math.Clamp(contentStart, first.FirstTextSourceIndex, first.FirstTextSourceIndex + first.Length);
            double x = first.GetDistanceFromCharacterHit(new CharacterHit(hit)) - first.Start;
            indents[i] = Math.Clamp(Math.Round(x), 0, Math.Floor(maxWidth / 2));
        }

        return indents;
    }

    private static bool HasIndents(TextLayout layout, double[] indents)
    {
        IReadOnlyList<TextLine> lines = layout.TextLines;
        if (lines.Count != indents.Length)
            return false;

        for (int i = 0; i < lines.Count; i++)
        {
            if (Math.Abs(lines[i].Start - indents[i]) > 0.5)
                return false;
        }

        return true;
    }

    // Avalonia's MathUtilities.AreClose, which TextPresenter uses to compare the same widths.
    private static bool AreClose(double value1, double value2)
    {
        if (value1 == value2)
            return true;

        double epsilon = (Math.Abs(value1) + Math.Abs(value2) + 10.0) * 2.2204460492503131E-016;
        double delta = value1 - value2;
        return -epsilon < delta && epsilon > delta;
    }

    private static int LineStart(string text, int index)
    {
        int position = Math.Clamp(index, 0, text.Length);
        return position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;
    }

    private sealed class ParagraphProperties(
        TextRunProperties defaultProperties,
        TextAlignment textAlignment,
        TextWrapping textWrapping,
        FlowDirection flowDirection,
        double lineHeight,
        double letterSpacing,
        double[]? indents) : TextParagraphProperties
    {
        private int _line;

        public override FlowDirection FlowDirection => flowDirection;

        public override TextAlignment TextAlignment => textAlignment;

        public override double LineHeight => lineHeight;

        public override bool FirstLineInParagraph => false;

        public override TextRunProperties DefaultTextRunProperties => defaultProperties;

        public override TextWrapping TextWrapping => textWrapping;

        public override double Indent => 0;

        public override double LetterSpacing => letterSpacing;

        public override double ParagraphIndent
        {
            get
            {
                int line = _line++;
                return indents is not null && line < indents.Length ? indents[line] : 0;
            }
        }
    }
}
