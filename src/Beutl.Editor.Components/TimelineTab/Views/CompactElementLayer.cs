using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

// A narrow clip as a surface paints and hits it, with or without a view model.
internal interface ICompactClip
{
    Rect Bounds { get; }

    bool IsSelected { get; }

    double Opacity { get; }

    // Whether it is an element with pictures or a waveform, whose fill is only a tint.
    bool ShowsMedia { get; }

    IBrush FillBrush { get; }

    IPen RestBorderPen { get; }

    bool HasFlowInputWarning { get; }

    ElementAgentMark? AgentMark { get; }
}

// One drawing surface for a run of narrow clips. Selected clips use a separate surface at the same
// ZIndex as selected ElementViews, preserving paint and hit-test order when detail levels are mixed.
internal sealed class CompactElementLayer : Control, ICustomHitTest
{
    private readonly bool _selected;
    private readonly Func<ICompactClip, ElementView?> _realize;
    // Filled again on every pass, which runs for every frame of a scroll, so the list is kept rather than replaced.
    private readonly List<ICompactClip> _elements = [];
    private Vector _offset;
    private Pen? _selectionPen;

    public CompactElementLayer(bool selected, Func<ICompactClip, ElementView?> realize)
    {
        _selected = selected;
        _realize = realize;
        ZIndex = selected ? 5 : 0;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        ClipToBounds = true;
        UseLayoutRounding = false;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    internal int ElementCount => _elements.Count(entry => entry.IsSelected == _selected);

    public void Update(IReadOnlyList<ICompactClip> elements, Rect viewport)
    {
        _elements.Clear();
        _elements.AddRange(elements);
        _offset = new Vector(viewport.X, viewport.Y);
        Margin = new Thickness(viewport.X, viewport.Y, 0, 0);
        Width = viewport.Width;
        Height = viewport.Height;
        InvalidateVisual();
    }

    // The opacity of a clip that is not rendered, cannot be edited or is disabled, which is what the veil of an ElementView
    // leaves of it.
    internal static double ClipOpacity(bool editable, bool enabled, bool leftOut)
        => leftOut ? 0.38 : !editable ? 0.6 : !enabled ? 0.5 : 1;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        IPen? selectionPen = _selected ? GetSelectionPen() : null;
        IBrush? warningBrush = null;
        IBrush? groundBrush = null;
        foreach (ICompactClip entry in _elements)
        {
            if (entry.IsSelected != _selected) continue;
            Rect bounds = entry.Bounds.Translate(-_offset);
            if (bounds.Width <= 0 || bounds.Height <= 2 || !bounds.Intersects(new Rect(Bounds.Size))) continue;
            double opacity = entry.Opacity;
            using var state = opacity == 1 ? default : context.PushOpacity(opacity);
            IPen pen = selectionPen ?? entry.RestBorderPen;
            if (bounds.Width <= 2)
                context.FillRectangle(pen.Brush!, new Rect(bounds.X, bounds.Y + 1, bounds.Width, bounds.Height - 2));
            else
            {
                Rect outline = bounds.Deflate(new Thickness(pen.Thickness / 2, 1 + (pen.Thickness / 2)));
                // The ground of the timeline hides an element below on the same row.
                if (entry.ShowsMedia)
                    context.DrawRectangle(groundBrush ??= FindBrush("SolidBackgroundFillColorBaseBrush", Brushes.Black), null, outline, 3, 3);
                context.DrawRectangle(entry.FillBrush, pen, outline, 3, 3);
            }

            if (entry.AgentMark is { } mark) DrawAgentMark(context, mark, bounds, _selected);
            if (entry.HasFlowInputWarning && bounds.Height >= 6)
            {
                warningBrush ??= FindBrush("SystemFillColorCautionBrush", Brushes.Orange);
                IBrush outline = entry.FillBrush is ISolidColorBrush fill && ColorGenerator.GetTextColor(fill.Color) == Colors.White
                    ? Brushes.White : Brushes.Black;
                double width = Math.Min(9, bounds.Width);
                var marker = new Rect(bounds.Center.X - width / 2, bounds.Y + 2, width, 4);
                context.FillRectangle(outline, marker);
                if (width > 2) context.FillRectangle(warningBrush, new Rect(marker.X + 1, marker.Y + 1, width - 2, 2));
            }
        }
    }

    // As on an ElementView: a ring on what an agent changed last, within that of a selection, and a dot on what it changed before.
    private static void DrawAgentMark(DrawingContext context, ElementAgentMark mark, Rect bounds, bool isSelected)
    {
        if (!mark.IsLatest)
        {
            double size = Math.Min(5, Math.Min(bounds.Width, bounds.Height));
            double top = Math.Min(bounds.Y + 7, bounds.Center.Y - (size / 2));
            context.FillRectangle(mark.Brush, new Rect(bounds.Center.X - (size / 2), top, size, size), (float)(size / 2));
        }
        else if (bounds.Width <= 4)
            context.FillRectangle(mark.Brush, bounds.Deflate(new Thickness(0, 1)));
        else
        {
            double inset = isSelected && bounds.Width > 8 ? 3 : 1;
            context.DrawRectangle(null, new ImmutablePen(mark.Brush.ToImmutable(), 2), bounds.Deflate(new Thickness(inset, 1 + inset)), 3, 3);
        }
    }

    // The brush is looked up on every paint, as a theme can replace it, and the pen is made again only then.
    private Pen GetSelectionPen()
    {
        IBrush brush = FindBrush("TextControlForeground", Brushes.White);
        if (_selectionPen is null || !ReferenceEquals(_selectionPen.Brush, brush))
            _selectionPen = new Pen(brush, 2);
        return _selectionPen;
    }

    private IBrush FindBrush(string key, IBrush fallback)
        => this.TryFindResource(key, ActualThemeVariant, out object? resource) && resource is IBrush brush ? brush : fallback;

    private ICompactClip? FindElement(Point localPoint)
    {
        Point point = localPoint + _offset;
        for (int i = _elements.Count - 1; i >= 0; i--)
        {
            ICompactClip entry = _elements[i];
            if (entry.IsSelected == _selected && entry.Bounds.Contains(point)) return entry;
        }
        return null;
    }

    // CompositionDrawListVisual passes a point transformed into this control's coordinates.
    public bool HitTest(Point point) => FindElement(point) is not null;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (TopLevel.GetTopLevel(this) is { } root && FindElement(e.GetPosition(this)) is { } entry
            && _realize(entry) is { } view)
        {
            ForwardMove(view, root, e);
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (TopLevel.GetTopLevel(this) is not { } root || FindElement(e.GetPosition(this)) is not { } entry) return;
        Point position = e.GetPosition(root);
        PointerPointProperties properties = e.GetCurrentPoint(root).Properties;
        bool transferCapture = ReferenceEquals(e.Pointer.Captured, this);
        if (_realize(entry) is not { } view) return;

        // The mouse device captured this surface before routing the press. The normal move behavior
        // starts its drag on the next move, so that implicit capture must follow the promoted border.
        if (transferCapture) e.Pointer.Capture(view.border);

        // Touch and clicks without a preceding move still need the normal resize/slip cursor state.
        ForwardMove(view, root, e);
        view.border.RaiseEvent(new PointerPressedEventArgs(view.border, e.Pointer, root, position,
            e.Timestamp, properties, e.KeyModifiers, e.ClickCount));
        e.Handled = true;
    }

    private static void ForwardMove(ElementView view, Visual root, PointerEventArgs e)
        => view.border.RaiseEvent(new PointerEventArgs(PointerMovedEvent, view.border, e.Pointer, root,
            e.GetPosition(root), e.Timestamp, e.GetCurrentPoint(root).Properties, e.KeyModifiers));
}
