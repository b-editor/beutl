using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Graphics.Transformation;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

// Puts the transforms of a placement section in another order. Those with fields show a grip to drag them by while the pointer
// is over one of their fields, which also has a menu. It lies over the edge to the left of them, so nothing moves when it comes.
// Those with a row have its heading for that.
internal sealed class TransformReorder
{
    private const double GripWidth = 19;
    private const double GripSize = 14;
    // Of the margin beside the fields, which the grip stands in.
    private const double Edge = 8;
    private const double DragThreshold = 3;
    private const double MarkThickness = 2;

    private readonly PlacementSection _section;
    private readonly ItemsControl _items;
    private readonly Canvas _overlay;
    private readonly Border _grip;
    private readonly Border _mark;
    private Transform? _hovered;
    private Drag? _drag;

    public TransformReorder(PlacementSection section, ItemsControl items, Canvas overlay)
    {
        _section = section;
        _items = items;
        _overlay = overlay;
        var icon = new FluentIcon
        {
            Icon = Icon.ReOrderDotsVertical,
            FontSize = GripSize,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness((Edge - GripSize) / 2, 0, 0, 0),
        };
        _grip = new Border
        {
            Name = "transformGrip",
            Background = Avalonia.Media.Brushes.Transparent,
            Width = GripWidth,
            Child = icon,
            IsVisible = false,
            Opacity = 0,
            Transitions = [new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(100) }],
        };
        _grip[!Layoutable.HeightProperty] = new DynamicResourceExtension("PropertyFieldHeight");
        icon[!FluentIcon.ForegroundProperty] = _grip.GetObservable(InputElement.IsPointerOverProperty)
            .Select(isOver => _section.GetResourceObservable(isOver ? "TextPrimaryBrush" : "TextFaintBrush"))
            .Switch()
            .ToBinding();
        _mark = new Border { IsHitTestVisible = false, IsVisible = false, CornerRadius = new CornerRadius(1) };
        _mark[!Border.BackgroundProperty] = new DynamicResourceExtension("AccentBrush");
        overlay.Children.AddRange([_grip, _mark]);

        section.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        section.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        section.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        section.PointerExited += (_, _) =>
        {
            if (_drag is null) Hover(null);
        };
        section.DetachedFromVisualTree += (_, _) => Cancel();
    }

    // The transform whose grip is under the pointer, as when a menu opens.
    public Transform? Pointed => _grip.IsPointerOver ? _hovered : null;

    private PlacementSectionViewModel? ViewModel => _section.DataContext as PlacementSectionViewModel;

    // Leaves everything where it is.
    public void Cancel()
    {
        EndDrag();
        Hover(null);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_drag is not null || ViewModel is not { CanEditTransforms: true } viewModel
            || !e.GetCurrentPoint(_section).Properties.IsLeftButtonPressed || e.Source is not Visual source)
        {
            return;
        }

        if (_hovered is { } hovered && (source == _grip || _grip.IsVisualAncestorOf(source)))
        {
            // A transform alone has no other place to go to.
            if (viewModel.CanReorder)
            {
                _drag = new Drag(hovered, e.GetPosition(_items), [.. viewModel.Units]);
                e.Pointer.Capture(_grip);
            }

            e.Handled = true;
        }
        else if (viewModel.CanReorder && viewModel.Units.FirstOrDefault(unit => !unit.HasFields && IsHandleOf(unit, source)) is { Transform: { } transform })
        {
            // The heading also opens the row, so the press stays with it until the pointer moves.
            _drag = new Drag(transform, e.GetPosition(_items), [.. viewModel.Units]);
        }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        Point position = e.GetPosition(_items);
        if (_drag is null)
        {
            if (!e.Properties.IsLeftButtonPressed) Hover(FindUnit(position));
            return;
        }

        if (!e.Properties.IsLeftButtonPressed)
        {
            EndDrag();
            return;
        }

        if (!_drag.IsMoving)
        {
            if (Math.Abs(position.Y - _drag.Start.Y) <= DragThreshold && Math.Abs(position.X - _drag.Start.X) <= DragThreshold) return;

            StartMoving(_drag, e.Pointer);
        }

        MoveTo(_drag, position);
        e.Handled = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag is not { } drag || e.InitialPressMouseButton != MouseButton.Left) return;

        EndDrag();
        // A heading that was not moved takes the click.
        if (!drag.IsMoving) return;

        e.Handled = true;
        Hover(null);
        e.Pointer.Capture(null);
        if (drag.Target is { } target && ViewModel is { } viewModel && drag.IsStillIn(viewModel))
            viewModel.Move(drag.Transform, target);
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Cancel();

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        e.Handled = true;
        Cancel();
    }

    private void StartMoving(Drag drag, IPointer pointer)
    {
        drag.IsMoving = true;
        drag.Places = [.. drag.Units.Select(PlaceOf)];
        drag.Slots = FindSlots(drag);
        drag.Captured = pointer.Captured as InputElement;
        drag.Captured?.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
        drag.TopLevel = TopLevel.GetTopLevel(_section);
        drag.TopLevel?.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        foreach (ContentPresenter container in ContainersOf(drag.Unit))
        {
            drag.Lifted.Add(container);
            container.ZIndex = 1;
            // The fills are faint, so what lies below a field would show through it.
            container[!ContentPresenter.BackgroundProperty] = new DynamicResourceExtension("SurfacePopupBrush");
            container[!ContentPresenter.CornerRadiusProperty] = new DynamicResourceExtension("ControlCornerRadius");
        }
    }

    private void MoveTo(Drag drag, Point position)
    {
        Vector by = position - drag.Start;
        // Only one of two in a row also moves to the side.
        var transform = new Avalonia.Media.TranslateTransform(drag.SharesRow ? by.X : 0, by.Y);
        foreach (ContentPresenter container in drag.Lifted)
            container.RenderTransform = transform;
        if (drag.Unit.HasFields) _grip.RenderTransform = transform;

        (int index, Rect line) = drag.Slots.MinBy(slot => DistanceTo(slot.Line, position));
        bool stays = index == drag.Index || index == drag.Index + 1;
        drag.Target = stays ? null : index;
        _mark.IsVisible = !stays;
        Canvas.SetLeft(_mark, line.X);
        Canvas.SetTop(_mark, line.Y);
        _mark.Width = line.Width;
        _mark.Height = line.Height;
    }

    private void EndDrag()
    {
        if (_drag is not { } drag) return;

        _drag = null;
        _mark.IsVisible = false;
        _grip.RenderTransform = null;
        drag.Captured?.RemoveHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
        drag.TopLevel?.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        foreach (ContentPresenter container in drag.Lifted)
        {
            container.RenderTransform = null;
            container.ZIndex = 0;
            container.ClearValue(ContentPresenter.BackgroundProperty);
            container.ClearValue(ContentPresenter.CornerRadiusProperty);
        }
    }

    // The lines that the dragged one can go to: between two rows, and between the two that share one.
    private List<(int Index, Rect Line)> FindSlots(Drag drag)
    {
        double width = _items.Bounds.Width;
        double gap = PropertyFieldsPanel.GapIn(_items);
        var slots = new List<(int, Rect)>();
        int last = -1;
        for (int i = 0; i < drag.Places.Count; i++)
        {
            if (drag.Places[i] is not { } place) continue;

            slots.Add((i, last >= 0 && drag.Places[last]!.Value.Top == place.Top
                ? new Rect(place.Left - (gap + MarkThickness) / 2, place.Top, MarkThickness, place.Height)
                : new Rect(0, place.Top - (gap + MarkThickness) / 2, width, MarkThickness)));
            last = i;
        }

        if (last >= 0)
            slots.Add((last + 1, new Rect(0, drag.Places[last]!.Value.Bottom + (gap - MarkThickness) / 2, width, MarkThickness)));
        return slots;
    }

    private static double DistanceTo(Rect line, Point position)
        => new Vector(
            Math.Max(Math.Max(line.Left - position.X, position.X - line.Right), 0),
            Math.Max(Math.Max(line.Top - position.Y, position.Y - line.Bottom), 0)).Length;

    private void Hover(PlacementUnit? unit)
    {
        // Between two fields of a transform it stays.
        bool isShown = unit is { HasFields: true, Transform: not null } && ViewModel?.CanEditTransforms == true;
        _hovered = isShown ? unit!.Transform : null;
        _grip.IsVisible = isShown;
        _grip.Opacity = isShown ? 1 : 0;
        if (!isShown || ContainersOf(unit!).FirstOrDefault() is not { } first) return;

        // The letters of a table stand above its first row.
        double letters = first.Child is { } field && VectorFieldPanel.GetTableRow(field) is { JoinsAbove: false } ? VectorLetters.LineHeight : 0;
        Canvas.SetLeft(_grip, first.Bounds.X - Edge);
        Canvas.SetTop(_grip, first.Bounds.Y + letters);
    }

    private PlacementUnit? FindUnit(Point position)
        => ViewModel?.Units.FirstOrDefault(unit => unit.HasFields && PlaceOf(unit) is { } place && place.Inflate(new Thickness(Edge, 0, 0, 0)).Contains(position));

    private bool IsHandleOf(PlacementUnit unit, Visual source)
        => ContainersOf(unit).FirstOrDefault()?.Child is ObjectRow { ReorderHandle: { } handle }
           && (source == handle || handle.IsVisualAncestorOf(source));

    // Where the fields or the row of a transform are, or null while none of them shows.
    private Rect? PlaceOf(PlacementUnit unit)
    {
        Rect? place = null;
        foreach (ContentPresenter container in ContainersOf(unit))
            place = place?.Union(container.Bounds) ?? container.Bounds;
        return place;
    }

    private IEnumerable<ContentPresenter> ContainersOf(PlacementUnit unit)
        => unit.Items.Select(_items.ContainerFromItem).OfType<ContentPresenter>().Where(container => container.Child is { IsVisible: true });

    private sealed class Drag(Transform transform, Point start, PlacementUnit[] units)
    {
        public Transform Transform { get; } = transform;

        public Point Start { get; } = start;

        public PlacementUnit[] Units { get; } = units;

        public int Index { get; } = Array.FindIndex(units, unit => ReferenceEquals(unit.Transform, transform));

        public PlacementUnit Unit => Units[Index];

        public bool IsMoving { get; set; }

        public IReadOnlyList<Rect?> Places { get; set; } = [];

        public IReadOnlyList<(int Index, Rect Line)> Slots { get; set; } = [];

        public List<ContentPresenter> Lifted { get; } = [];

        public InputElement? Captured { get; set; }

        public TopLevel? TopLevel { get; set; }

        // Before which unit a release puts it, or null where it already is.
        public int? Target { get; set; }

        public bool SharesRow => Places.Where((place, i) => i != Index && place?.Top == Places[Index]?.Top).Any();

        // An edit from elsewhere, such as one of an agent, can have changed what there is meanwhile.
        public bool IsStillIn(PlacementSectionViewModel viewModel)
            => viewModel.Units.Select(unit => unit.Transform).SequenceEqual(Units.Select(unit => unit.Transform));
    }
}
