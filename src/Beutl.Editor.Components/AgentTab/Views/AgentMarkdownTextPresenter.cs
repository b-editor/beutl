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
            return base.CreateTextLayout();

        if (string.IsNullOrEmpty(PreeditText))
            return CreateStyledLayout(text, AgentMarkdownSyntax.Parse(text), CaretIndex);

        // Insert the composition text at the caret the way TextPresenter does, and carry the
        // Markdown ranges over to the combined text so the rest of the prompt does not flash raw
        // syntax while an IME candidate is open.
        int caret = Math.Clamp(CaretIndex, 0, text.Length);
        string preedit = PreeditText;
        string combined = string.Concat(text.AsSpan(0, caret), preedit, text.AsSpan(caret));
        AgentMarkdownStyle[] raw = AgentMarkdownSyntax.Parse(text);
        var styles = new AgentMarkdownStyle[combined.Length];
        Array.Copy(raw, 0, styles, 0, caret);
        Array.Copy(raw, caret, styles, caret + preedit.Length, text.Length - caret);
        Array.Fill(styles, AgentMarkdownStyle.Preedit, caret, preedit.Length);

        return CreateStyledLayout(combined, styles, caret + preedit.Length);
    }

    private TextLayout CreateStyledLayout(string text, AgentMarkdownStyle[] styles, int caret)
    {
        (_activeLineStart, _activeLineEnd) = GetLineRange(text, caret);

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch, FontVariations);
        List<ValueSpan<TextRunProperties>>? overrides = BuildOverrides(text, styles, typeface);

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
            if (start != _activeLineStart || end != _activeLineEnd)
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

        var properties = new Dictionary<(AgentMarkdownStyle, bool, bool), TextRunProperties>();
        var spans = new List<ValueSpan<TextRunProperties>>();

        int i = 0;
        while (i < text.Length)
        {
            AgentMarkdownStyle style = styles[i];
            bool marker = (style & AgentMarkdownStyle.Marker) != 0;
            bool onActiveLine = i >= _activeLineStart && i < _activeLineEnd;
            bool lineOnlyMarkers = marker && IsLineOnlyMarkers(text, styles, i);
            bool shown = marker && (!IsEditingActive || !onActiveLine ? lineOnlyMarkers : true);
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

            bool hide = marker && !shown;
            if (style == AgentMarkdownStyle.None && !selected)
            {
                i = j;
                continue;
            }

            var key = (style, hide, selected);
            if (!properties.TryGetValue(key, out TextRunProperties? runProperties))
            {
                runProperties = CreateRunProperties(
                    style, hide, selected, typeface, foreground, secondary, accent, codeBackground, selectionForeground);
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
        bool selected,
        Typeface typeface,
        IBrush? foreground,
        IBrush secondary,
        IBrush accent,
        IBrush codeBackground,
        IBrush? selectionForeground)
    {
        bool marker = (style & AgentMarkdownStyle.Marker) != 0;
        bool code = (style & (AgentMarkdownStyle.Code | AgentMarkdownStyle.Fence)) != 0;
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

        if (code && !hide)
            background = codeBackground;
        if (link || preedit)
            decorations = TextDecorations.Underline;
        else if ((style & AgentMarkdownStyle.Strikethrough) != 0)
            decorations = TextDecorations.Strikethrough;

        if (selected && selectionForeground != null)
            brush = selectionForeground;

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
        if (this.TryFindResource(key, out object? value) && value is IBrush brush)
            return brush;
        return new ImmutableSolidColorBrush(fallback);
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
