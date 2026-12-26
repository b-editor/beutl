using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Beutl.Utilities;

namespace Beutl.Editor.Components.AgentTab.Views;

// A TextBox presenter that shows the prompt's Markdown formatted while the TextBox keeps editing the raw
// Markdown, so the caret, selection, undo, IME and what the agent receives all stay plain text. Hidden
// syntax is laid out as inline objects that the caret steps over whole, and the syntax at the caret shows
// again so it can be edited. The layout is rebuilt only when the syntax that shows changes, and that set
// is held still while the mouse drags a selection or an IME composition is open, so nothing moves under
// the pointer or the candidate window.
internal sealed class AgentComposerTextPresenter : TextPresenter
{
    public static readonly StyledProperty<bool> IsRevealActiveProperty = AvaloniaProperty.Register<
        AgentComposerTextPresenter,
        bool
    >(nameof(IsRevealActive));

    // The runs shaped for the display, by paragraph. TextPresenter makes a new layout on every measure and on
    // each caret or selection change, four times for one typed character, and the layouts share these runs
    // as TextPresenter's own cache does for plain text. A new display keeps the paragraphs before its first
    // change, so typing reshapes only the paragraph typed in and those after it.
    private readonly TextRunCache _runCache = new();

    private Size _constraint;
    private AgentComposerMarkdownDocument _document = AgentComposerMarkdownDocument.Empty;
    private AgentComposerMarkdownDocument? _layoutDocument;
    private bool[] _layoutReveal = [];
    private bool _holdReveal;
    private DisplayInputs? _displayInputs;
    private SettledIndents? _hanging;

    // Whether the syntax at the caret shows. The composer turns this on while the prompt has focus.
    public bool IsRevealActive
    {
        get => GetValue(IsRevealActiveProperty);
        set => SetValue(IsRevealActiveProperty, value);
    }

    // What the current TextLayout shows, or null while the prompt is empty.
    internal AgentComposerDisplay? Display { get; private set; }

    // Keeps the syntax that shows as it is until ReleaseReveal, for a mouse selection in progress.
    internal void HoldReveal() => _holdReveal = true;

    internal void ReleaseReveal()
    {
        if (!_holdReveal)
            return;

        _holdReveal = false;
        InvalidateIfRevealChanged();
    }

    // Where the hidden syntax that ends at the given source position starts, or -1. The layout shapes it
    // as one object, so the caret steps over it whole.
    internal int HiddenSyntaxStartBefore(int sourcePosition)
    {
        // Laying out first makes the display the one for the text and caret now, even after an edit or a
        // caret move that has not been laid out yet.
        _ = TextLayout;
        if (Display is not { } display)
            return -1;

        int position = display.ToDisplay(sourcePosition);
        foreach (AgentComposerHiddenSyntax hidden in display.Hidden)
        {
            if (hidden.Start + hidden.Run.Length == position)
                return display.ToSource(hidden.Start);
        }

        return -1;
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
                position =
                    hidden.Run is AgentComposerTableRun table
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
        // constraint is private, so the same width is tracked here for CreateTextLayout. Beutl's
        // MathUtilities.AreClose is Avalonia's, which TextPresenter uses to compare the same widths.
        if (!MathUtilities.AreClose(_constraint.Width, finalSize.Width))
            _constraint = new Size(Math.Ceiling(finalSize.Width), double.PositiveInfinity);

        return base.ArrangeOverride(finalSize);
    }

    protected override TextLayout CreateTextLayout()
    {
        string text = Text ?? string.Empty;
        string? preedit = PreeditText;
        if ((text.Length == 0 && string.IsNullOrEmpty(preedit)) || PasswordChar != default)
        {
            ForgetDisplay();
            UpdateDisplay(null, null, []);
            return base.CreateTextLayout();
        }

        AgentComposerMarkdownDocument document = GetDocument();
        bool hold = (_holdReveal || !string.IsNullOrEmpty(preedit)) && ReferenceEquals(document, _layoutDocument);
        bool[] reveal = hold ? _layoutReveal : ComputeReveal(document);

        // The same fonts and brushes keep the same typography, so the same styles keep the same run
        // properties and the runs shaped with them stay usable.
        AgentComposerTypography typography = CreateTypography();
        DisplayInputs? previous = _displayInputs;
        if (previous is not null && previous.Typography.LooksLike(typography))
            typography = previous.Typography;

        double maxWidth =
            Math.Abs(_constraint.Width) < 10 * double.Epsilon ? double.PositiveInfinity : _constraint.Width;
        var inputs = new DisplayInputs(
            document,
            reveal,
            preedit,
            CaretIndex,
            maxWidth,
            ActualThemeVariant,
            LetterSpacing,
            FlowDirection,
            typography
        );
        int selectionStart = ShowSelectionHighlight ? SelectionStart : 0;
        int selectionEnd = ShowSelectionHighlight ? SelectionEnd : 0;

        // The runs shaped before the first change stay in the cache. A caret or selection move keeps the
        // display and changes at most the selection's color; an edit makes a new display that usually
        // differs only from the edited line on.
        AgentComposerDisplay display;
        int changed;
        if (Display is { } shown && previous is not null && previous.Matches(inputs))
        {
            display = shown;
            changed = display.Select(selectionStart, selectionEnd);
        }
        else
        {
            int[]? tokens = AgentComposerCodeHighlighter.Highlight(
                document,
                AgentComposerCodeHighlighter.ThemeFor(ActualThemeVariant),
                typography
            );
            display = AgentComposerDisplay.Create(document, reveal, typography, tokens, preedit, CaretIndex, maxWidth);
            display.Select(selectionStart, selectionEnd);
            changed =
                Display is { } earlier && previous is not null && previous.ShapesLike(inputs)
                    ? display.FirstDifference(earlier)
                    : 0;
        }

        if (changed >= 0)
            _runCache.InvalidateFrom(display.ParagraphStart(changed));
        _displayInputs = inputs;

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
        ForgetDisplay();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) => InvalidateTextLayout();

    // The next layout makes a new display, and the runs shaped for the old one are released.
    private void ForgetDisplay()
    {
        _runCache.Invalidate();
        _displayInputs = null;
        _hanging = null;
    }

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

    private IBrush ResolveBrush(string key, Color fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush brush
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
        TextRunCache cache = _runCache;
        TextLayout Build(double[]? indents) =>
            new(
                display.Source,
                new ParagraphProperties(
                    typography.Default,
                    TextAlignment,
                    TextWrapping,
                    FlowDirection,
                    LineHeight,
                    LetterSpacing,
                    indents
                ),
                null,
                maxWidth,
                double.PositiveInfinity,
                0,
                cache
            );

        // The same display in the same paragraph settles on the same indents, so a layout made again for it,
        // as on each measure and each caret or selection change, takes them without settling them again.
        var paragraph = new HangingParagraph(
            display,
            maxWidth,
            TextWrapping,
            TextAlignment,
            FlowDirection,
            LetterSpacing
        );
        if (_hanging is { } settled && settled.Paragraph == paragraph)
            return Build(settled.Indents);

        TextLayout layout = SettleIndents(Build, display, maxWidth, out double[]? indents);
        _hanging = new SettledIndents(paragraph, indents);
        return layout;
    }

    private TextLayout SettleIndents(
        Func<double[]?, TextLayout> build,
        AgentComposerDisplay display,
        double maxWidth,
        out double[]? settled
    )
    {
        settled = null;
        TextLayout flush = build(null);
        if (
            TextWrapping == TextWrapping.NoWrap
            || !double.IsFinite(maxWidth)
            || FlowDirection != FlowDirection.LeftToRight
            || TextAlignment is not (TextAlignment.Left or TextAlignment.Start)
            || display.Document.HangingContentStarts.Count == 0
        )
        {
            return flush;
        }

        double[] indents = HangingIndents(flush, display, maxWidth);
        if (Array.TrueForAll(indents, indent => indent == 0))
            return flush;

        for (int pass = 0; pass < 3; pass++)
        {
            TextLayout candidate = build(indents);
            double[] wanted = HangingIndents(candidate, display, maxWidth);
            if (HasIndents(candidate, wanted))
            {
                flush.Dispose();
                settled = indents;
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
            int lineStart = AgentComposerListText.LineStart(
                display.Text,
                Math.Clamp(line.FirstTextSourceIndex, 0, display.Text.Length)
            );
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

    private sealed class ParagraphProperties(
        TextRunProperties defaultProperties,
        TextAlignment textAlignment,
        TextWrapping textWrapping,
        FlowDirection flowDirection,
        double lineHeight,
        double letterSpacing,
        double[]? indents
    ) : TextParagraphProperties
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

    // A display laid out in a paragraph of the given width and settings.
    private readonly record struct HangingParagraph(
        AgentComposerDisplay Display,
        double MaxWidth,
        TextWrapping Wrapping,
        TextAlignment Alignment,
        FlowDirection FlowDirection,
        double LetterSpacing
    );

    // The indents a paragraph's layout settled on; null for none.
    private sealed record SettledIndents(HangingParagraph Paragraph, double[]? Indents);

    // What a display was made from, apart from the selection, which a display can change on its own. A
    // layout for the same inputs shows the same display.
    private sealed record DisplayInputs(
        AgentComposerMarkdownDocument Document,
        bool[] Reveal,
        string? Preedit,
        int Caret,
        double MaxWidth,
        ThemeVariant Theme,
        double LetterSpacing,
        FlowDirection FlowDirection,
        AgentComposerTypography Typography
    )
    {
        // The caret counts through the syntax it shows, and for an IME composition, which sits at it.
        public bool Matches(DisplayInputs other) =>
            ReferenceEquals(Document, other.Document)
            && Reveal.AsSpan().SequenceEqual(other.Reveal)
            && string.Equals(Preedit, other.Preedit, StringComparison.Ordinal)
            && (string.IsNullOrEmpty(Preedit) || Caret == other.Caret)
            && MaxWidth.Equals(other.MaxWidth)
            && Equals(Theme, other.Theme)
            && ShapesLike(other);

        // Whether runs shaped for a display made from these inputs fit one made from the other's wherever
        // the two show the same: the same run properties, letter spacing and flow direction.
        public bool ShapesLike(DisplayInputs other) =>
            ReferenceEquals(Typography, other.Typography)
            && LetterSpacing.Equals(other.LetterSpacing)
            && FlowDirection == other.FlowDirection;
    }
}
