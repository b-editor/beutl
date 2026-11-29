using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;

namespace Beutl.Editor.Components.AgentTab.Views;

// A TextBox presenter that paints Markdown inline as the prompt is typed. The TextBox still owns the
// raw text, caret, selection, undo and IME, so the composer keeps its normal editing behaviour; only
// the TextLayout handed to the presenter is decorated. Syntax characters are shaped at a near-zero
// size on inactive lines so they take no room, and the caret's line shows them dimmed so they can be
// edited. TextPresenter builds its layout from a single run; everything here mirrors its layout
// construction with per-range TextRunProperties.
internal sealed class AgentMarkdownTextPresenter : TextPresenter
{
    private const double HiddenMarkerFontSize = 0.02;
    private const AgentMarkdownStyle InlineContentMask =
        AgentMarkdownStyle.Bold | AgentMarkdownStyle.Italic | AgentMarkdownStyle.Strikethrough |
        AgentMarkdownStyle.Code | AgentMarkdownStyle.Link;

    public static readonly StyledProperty<bool> IsEditingActiveProperty =
        AvaloniaProperty.Register<AgentMarkdownTextPresenter, bool>(nameof(IsEditingActive), defaultValue: true);

    private static readonly FontFamily s_codeFontFamily =
        new("Cascadia Mono,Consolas,Menlo,Monaco");

    private Size _constraint;
    private TextRunCache? _runCache;
    private int _activeLineStart = -1;
    private int _activeLineEnd = -1;

    public bool IsEditingActive
    {
        get => GetValue(IsEditingActiveProperty);
        set => SetValue(IsEditingActiveProperty, value);
    }

    internal IReadOnlyList<AgentMarkdownBlock> Blocks { get; private set; } = Array.Empty<AgentMarkdownBlock>();

    internal bool IsCharacterOnActiveLine(int index) => index >= _activeLineStart && index < _activeLineEnd;

    protected override Size MeasureOverride(Size availableSize)
    {
        _constraint = availableSize;
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // TextPresenter rebuilds its layout at the arranged width when that differs from the measure
        // constraint. Its field is private, so track the same constraint here.
        double textWidth = Math.Ceiling(TextLayout.WidthIncludingTrailingWhitespace);
        _constraint = new Size(Math.Ceiling(Math.Max(finalSize.Width, textWidth)), double.PositiveInfinity);
        return base.ArrangeOverride(finalSize);
    }

    protected override void InvalidateTextLayout()
    {
        // The run cache is keyed by text index only, so it cannot tell our per-range properties
        // apart. Clear it whenever the text or the active line invalidates the layout.
        _runCache?.Invalidate();
        base.InvalidateTextLayout();
    }

    protected override TextLayout CreateTextLayout()
    {
        if (Text is not { Length: > 0 } text)
        {
            Blocks = Array.Empty<AgentMarkdownBlock>();
            return base.CreateTextLayout();
        }

        AgentMarkdownDocument document = AgentMarkdownSyntax.ParseDocument(text);
        if (string.IsNullOrEmpty(PreeditText))
            return CreateStyledLayout(text, document, CaretIndex);

        // Insert the composition text at the caret the way TextPresenter does, and carry the
        // Markdown ranges over to the combined text so the rest of the prompt does not flash raw
        // syntax while an IME candidate is open.
        int caret = Math.Clamp(CaretIndex, 0, text.Length);
        string preedit = PreeditText;
        string combined = string.Concat(text.AsSpan(0, caret), preedit, text.AsSpan(caret));
        var styles = new AgentMarkdownStyle[combined.Length];
        Array.Copy(document.Styles, 0, styles, 0, caret);
        Array.Copy(document.Styles, caret, styles, caret + preedit.Length, text.Length - caret);
        Array.Fill(styles, AgentMarkdownStyle.Preedit, caret, preedit.Length);

        var blocks = MapBlocks(document.Blocks, caret, preedit.Length);
        return CreateStyledLayout(combined, new AgentMarkdownDocument(styles, blocks), caret + preedit.Length);
    }

    private TextLayout CreateStyledLayout(string text, AgentMarkdownDocument document, int caret)
    {
        Blocks = document.Blocks;
        (_activeLineStart, _activeLineEnd) = GetLineRange(text, caret);

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch, FontVariations);
        List<ValueSpan<TextRunProperties>>? overrides = BuildOverrides(text, document.Styles, typeface);

        double maxWidth = _constraint.Width is > 0 and < double.PositiveInfinity
            ? _constraint.Width
            : double.PositiveInfinity;

        return new TextLayout(
            text,
            typeface,
            FontSize,
            Foreground,
            TextAlignment,
            TextWrapping,
            null,
            null,
            FlowDirection,
            maxWidth,
            double.PositiveInfinity,
            LineHeight,
            LetterSpacing,
            0,
            FontFeatures,
            overrides,
            _runCache ??= new TextRunCache());
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == CaretIndexProperty && Text is { } text)
        {
            (int start, int end) = GetLineRange(text, CaretIndex);
            // Inline markers appear and disappear as the caret moves inside their content, so a
            // caret move can change the layout even when it stays on the same line. Plain prompts
            // keep the cheaper line comparison.
            bool inlineMarkers = text.AsSpan().IndexOfAny("*_`[~") >= 0;
            if (inlineMarkers || start != _activeLineStart || end != _activeLineEnd)
            {
                _activeLineStart = start;
                _activeLineEnd = end;
                InvalidateTextLayout();
            }
        }
        else if (change.Property == IsEditingActiveProperty)
        {
            InvalidateTextLayout();
        }

        base.OnPropertyChanged(change);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        // The first layout can be built before the window's theme reaches the control.
        InvalidateTextLayout();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        // The brush instances the runs hold were resolved from the old theme.
        InvalidateTextLayout();
    }

    private static IReadOnlyList<AgentMarkdownBlock> MapBlocks(
        IReadOnlyList<AgentMarkdownBlock> blocks, int caret, int preeditLength)
    {
        if (blocks.Count == 0)
            return Array.Empty<AgentMarkdownBlock>();

        var mapped = new AgentMarkdownBlock[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            AgentMarkdownBlock block = blocks[i];
            int ShiftStart(int position) => position >= caret ? position + preeditLength : position;
            int ShiftEnd(int position) => position > caret ? position + preeditLength : position;

            int markerStart = block.MarkerStart;
            int markerEnd = block.MarkerEnd;
            if (markerStart < caret && caret < markerEnd)
            {
                // The composition is inside the marker: the raw syntax is not readable anyway.
                markerEnd = markerStart;
            }
            else
            {
                markerStart = ShiftStart(markerStart);
                markerEnd = ShiftEnd(markerEnd);
            }

            mapped[i] = block with
            {
                Start = ShiftStart(block.Start),
                End = ShiftEnd(block.End),
                MarkerStart = markerStart,
                MarkerEnd = markerEnd,
            };
        }
        return mapped;
    }

    private List<ValueSpan<TextRunProperties>>? BuildOverrides(
        string text, AgentMarkdownStyle[] styles, Typeface typeface)
    {
        int selectionStart = Math.Clamp(Math.Min(SelectionStart, SelectionEnd), 0, text.Length);
        int selectionEnd = Math.Clamp(Math.Max(SelectionStart, SelectionEnd), 0, text.Length);
        IBrush? selectionForeground = SelectionForegroundBrush;
        bool hasSelection = selectionEnd > selectionStart && selectionForeground != null;

        IBrush secondary = ResolveBrush("TextFillColorSecondaryBrush", Color.FromRgb(115, 115, 115));
        IBrush accent = ResolveBrush("AccentTextFillColorPrimaryBrush", Color.FromRgb(0, 95, 184));
        IBrush codeBackground = ResolveBrush("SubtleFillColorSecondaryBrush", Color.FromArgb(24, 128, 128, 128));
        IBrush? foreground = Foreground;

        var properties = new Dictionary<(AgentMarkdownStyle, bool, bool, bool), TextRunProperties>();
        var spans = new List<ValueSpan<TextRunProperties>>();

        int i = 0;
        while (i < text.Length)
        {
            AgentMarkdownStyle style = styles[i];
            bool marker = (style & AgentMarkdownStyle.Marker) != 0;
            bool reserved = (style & AgentMarkdownStyle.InvisibleMarker) != 0;
            bool inline = (style & AgentMarkdownStyle.InlineMarker) != 0;
            bool onActiveLine = i >= _activeLineStart && i < _activeLineEnd;
            bool lineOnlyMarkers = marker && !reserved && (style & AgentMarkdownStyle.FenceLine) == 0
                && IsLineOnlyMarkers(text, styles, i);
            bool selected = hasSelection && i >= selectionStart && i < selectionEnd;

            int j = i + 1;
            while (j < text.Length)
            {
                if (styles[j] != style)
                    break;
                bool sameActive = (j >= _activeLineStart && j < _activeLineEnd) == onActiveLine;
                bool sameSelected = !hasSelection || ((j >= selectionStart && j < selectionEnd) == selected);
                if (!sameActive || !sameSelected)
                    break;
                j++;
            }

            bool shown = marker && (inline
                ? IsEditingActive && (lineOnlyMarkers || IsInlineMarkerRevealed(text, styles, i, j, CaretIndex))
                : !IsEditingActive || !onActiveLine ? lineOnlyMarkers : true);
            bool hide = marker && !shown && !reserved;
            bool invisible = reserved && !shown;
            if (style == AgentMarkdownStyle.None && !selected)
            {
                i = j;
                continue;
            }

            var key = (style, hide, invisible, selected);
            if (!properties.TryGetValue(key, out TextRunProperties? runProperties))
            {
                runProperties = CreateRunProperties(
                    style, hide, invisible, selected, typeface, foreground, secondary, accent, codeBackground, selectionForeground);
                properties[key] = runProperties;
            }

            spans.Add(new ValueSpan<TextRunProperties>(i, j - i, runProperties));
            i = j;
        }

        return spans.Count == 0 ? null : spans;
    }

    private TextRunProperties CreateRunProperties(
        AgentMarkdownStyle style,
        bool hide,
        bool invisible,
        bool selected,
        Typeface typeface,
        IBrush? foreground,
        IBrush secondary,
        IBrush accent,
        IBrush codeBackground,
        IBrush? selectionForeground)
    {
        bool marker = (style & AgentMarkdownStyle.Marker) != 0;
        bool inlineCode = (style & AgentMarkdownStyle.Code) != 0;
        bool code = inlineCode || (style & AgentMarkdownStyle.Fence) != 0;
        bool link = (style & AgentMarkdownStyle.Link) != 0;
        bool quote = (style & AgentMarkdownStyle.Quote) != 0;
        bool rule = (style & (AgentMarkdownStyle.Rule | AgentMarkdownStyle.ListMarker)) != 0;
        bool preedit = (style & AgentMarkdownStyle.Preedit) != 0;

        FontFamily family = code ? s_codeFontFamily : typeface.FontFamily;
        FontStyle fontStyle = (style & AgentMarkdownStyle.Italic) != 0 ? FontStyle.Italic : typeface.Style;
        FontWeight weight = typeface.Weight;
        if ((style & AgentMarkdownStyle.Bold) != 0)
            weight = FontWeight.Bold;
        if ((style & (AgentMarkdownStyle.Heading1 | AgentMarkdownStyle.Heading2 | AgentMarkdownStyle.Heading3)) != 0)
            weight = FontWeight.SemiBold;

        double size = FontSize;
        if ((style & AgentMarkdownStyle.Heading1) != 0) size *= 1.45;
        else if ((style & AgentMarkdownStyle.Heading2) != 0) size *= 1.3;
        else if ((style & AgentMarkdownStyle.Heading3) != 0) size *= 1.15;
        else if ((style & AgentMarkdownStyle.Heading4) != 0) size *= 1.05;
        else if ((style & AgentMarkdownStyle.Heading5) != 0) size *= 1;

        if (code)
            size *= 0.94;

        if (hide)
            size = HiddenMarkerFontSize;

        IBrush? brush = foreground;
        IBrush? background = null;
        TextDecorationCollection? decorations = null;

        if (marker && !hide)
            brush = secondary;
        else if (link)
            brush = accent;
        else if (quote || rule)
            brush = secondary;

        if (inlineCode && !hide)
            background = codeBackground;
        if (link || preedit)
            decorations = TextDecorations.Underline;
        else if ((style & AgentMarkdownStyle.Strikethrough) != 0)
            decorations = TextDecorations.Strikethrough;

        if (invisible)
        {
            // Keep the syntax's width so block decorations can use the gutter, but draw nothing.
            size = FontSize;
            brush = Brushes.Transparent;
            background = null;
            decorations = null;
        }
        else if (selected && selectionForeground != null)
        {
            brush = selectionForeground;
        }

        return new GenericTextRunProperties(
            new Typeface(family, fontStyle, weight, typeface.Stretch, typeface.FontVariations),
            size,
            decorations,
            brush,
            background,
            fontFeatures: FontFeatures);
    }

    private IBrush ResolveBrush(string key, Color fallback)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush brush)
            return brush;
        return new ImmutableSolidColorBrush(fallback);
    }

    private static bool IsInlineMarkerRevealed(
        string text, AgentMarkdownStyle[] styles, int start, int end, int caret)
    {
        if (caret >= start && caret < end)
            return true;

        AgentMarkdownStyle after = end < text.Length ? styles[end] & InlineContentMask : AgentMarkdownStyle.None;
        if (after != AgentMarkdownStyle.None)
        {
            int contentEnd = end;
            while (contentEnd < text.Length && (styles[contentEnd] & after) != 0)
                contentEnd++;
            if (caret >= end && caret <= contentEnd)
                return true;
        }

        AgentMarkdownStyle before = start > 0 ? styles[start - 1] & InlineContentMask : AgentMarkdownStyle.None;
        if (before != AgentMarkdownStyle.None)
        {
            int contentStart = start;
            while (contentStart > 0 && (styles[contentStart - 1] & before) != 0)
                contentStart--;
            if (caret >= contentStart && caret <= start)
                return true;
        }

        return false;
    }

    private static bool IsLineOnlyMarkers(string text, AgentMarkdownStyle[] styles, int index)
    {
        (int start, int end) = GetLineRange(text, index);
        for (int i = start; i < end; i++)
        {
            if (text[i] is '\n' or '\r' or ' ' or '\t')
                continue;
            if ((styles[i] & AgentMarkdownStyle.Marker) == 0)
                return false;
        }
        return true;
    }

    private static (int Start, int End) GetLineRange(string text, int caret)
    {
        int position = Math.Clamp(caret, 0, text.Length);
        int start = position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;
        int end = text.IndexOf('\n', position);
        if (end < 0)
            end = text.Length;
        return (start, end);
    }
}
