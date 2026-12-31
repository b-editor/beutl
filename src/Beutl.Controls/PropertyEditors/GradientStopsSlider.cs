using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Language;
using Beutl.Reactive;
using Beutl.Utilities;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings.Extensions;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Controls.PropertyEditors;

public partial class GradientStopsSlider : TemplatedControl
{
    // A gradient keeps at least this many stops.
    internal const int MinimumStopCount = 2;
    // How wide the circle of a stop is.
    private const double StopSize = 20;

    private readonly CompositeDisposable _disposables = [];
    private Rectangle? _backgroundElement;
    private ItemsControl? _itemsControl;
    private readonly GradientStops _backgroundStops = [];
    private readonly GradientStops _unorderedStops = [];
    private IDisposable? _stopsSubscription;
    private FAMenuFlyout? _menuFlyout;
    private FAMenuFlyoutItem? _deleteMenuItem;
    private double _oldOffset;
    private bool _dragging;
    private bool _dragStopped;
    private int _oldIndex;

    [GeneratedStyledProperty]
    public partial GradientStops? Stops { get; set; }

    [GeneratedStyledProperty]
    public partial GradientStop? SelectedStop { get; set; }

    /// <summary>What the bar shows in place of <see cref="Stops"/>, for a gradient that Avalonia would not mix alike.</summary>
    [GeneratedStyledProperty]
    public partial GradientStops? BackgroundStops { get; set; }

    // ドラッグ操作中
    public event EventHandler<(int OldIndex, int NewIndex, GradientStop Object)>? Changed;

    // ドラッグ操作完了
    public event EventHandler<(int OldIndex, int NewIndex, GradientStop Object, ImmutableGradientStop OldObject)>? Confirmed;

    public event EventHandler<(int Index, GradientStop Object)>? Deleted;

    public event EventHandler<(int Index, GradientStop Object)>? Added;

    private double DragWidth => _itemsControl!.Bounds.Width - StopSize;

    // Whether a stop is being dragged; a drag a host stopped no longer counts.
    public bool IsDragging => _dragging && !_dragStopped;

    // Ignores the rest of the thumb drag in progress, for a host that ended the gesture itself.
    public void StopDrag() => _dragStopped = true;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _disposables.Clear();
        base.OnApplyTemplate(e);

        _backgroundElement = e.NameScope.Find<Rectangle>("BackgroundElement");
        _itemsControl = e.NameScope.Find<ItemsControl>("ItemsControl");

        if (_itemsControl != null)
        {
            _itemsControl.ItemsSource = _unorderedStops;
            _itemsControl.ContainerPrepared += OnItemsControlContainerPrepared;
            _itemsControl.ContainerClearing += OnItemsControlContainerClearing;
            _disposables.Add(Disposable.Create(_itemsControl, c =>
            {
                c.ContainerPrepared -= OnItemsControlContainerPrepared;
                c.ContainerClearing -= OnItemsControlContainerClearing;
            }));
        }

        if (_itemsControl != null)
        {
            _itemsControl.AddDisposableHandler(SizeChangedEvent, OnItemsControlSizeChanged)
                .DisposeWith(_disposables);
            _itemsControl.AddDisposableHandler(PointerPressedEvent, OnItemsControlPointerPressed)
                .DisposeWith(_disposables);
            _itemsControl.AddDisposableHandler(PointerReleasedEvent, OnItemsControlPointerReleased, handledEventsToo: true)
                .DisposeWith(_disposables);
        }

        if (_backgroundElement != null)
        {
            _backgroundElement.Fill = new LinearGradientBrush { GradientStops = BackgroundStops ?? _backgroundStops };
            PlaceColors();
        }
    }

    // Each stop is on its own color: they run from the middle of a stop at the start to that of one at the end.
    private void PlaceColors()
    {
        if (_itemsControl is null || _backgroundElement?.Fill is not LinearGradientBrush brush) return;

        double start = _itemsControl.Bounds.X + (StopSize / 2);
        brush.StartPoint = new RelativePoint(start, 0, RelativeUnit.Absolute);
        brush.EndPoint = new RelativePoint(start + Math.Max(DragWidth, 0), 0, RelativeUnit.Absolute);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StopsProperty)
        {
            _stopsSubscription?.Dispose();
            _backgroundStops.Clear();
            _unorderedStops.Clear();
            if (change.NewValue is GradientStops stops)
            {
                _stopsSubscription = SubscribeStops(stops);
            }
        }
        else if (change.Property == BackgroundStopsProperty)
        {
            if (_backgroundElement?.Fill is LinearGradientBrush brush)
                brush.GradientStops = BackgroundStops ?? _backgroundStops;
        }
        else if (change.Property == SelectedStopProperty)
        {
            if (change.OldValue is GradientStop oldValue)
            {
                GetThumbFromGradientStop(oldValue)?.Classes.Set("selected", false);
            }

            if (change.NewValue is GradientStop newValue)
            {
                GetThumbFromGradientStop(newValue)?.Classes.Set("selected", true);
            }
        }
    }

    private CompositeDisposable SubscribeStops(GradientStops stops)
    {
        var d = new CompositeDisposable();
        stops.ForEachItem(
            _backgroundStops.Insert,
            (i, o) =>
            {
                _backgroundStops.RemoveAt(i);
                KeepSelectionIn(stops, i);
            },
            () =>
            {
                _backgroundStops.Clear();
                KeepSelectionIn(stops, 0);
            })
            .DisposeWith(d);

        _unorderedStops.AddRange(stops);

        stops.ObserveAddChangedItems<GradientStop>()
            .Subscribe(_unorderedStops.AddRange)
            .DisposeWith(d);

        stops.ObserveRemoveChangedItems<GradientStop>()
            .Subscribe(_unorderedStops.RemoveAll)
            .DisposeWith(d);

        stops.ObserveReplaceChangedItems<GradientStop>()
            .Subscribe(p =>
            {
                _unorderedStops.RemoveAll(p.OldItem);
                _unorderedStops.AddRange(p.NewItem);
            })
            .DisposeWith(d);

        stops.ObserveResetChanged<GradientStop>()
            .Subscribe(_ => _unorderedStops.Clear())
            .DisposeWith(d);

        return d;
    }

    // The selected stop can go by the slider's own delete, an Undo or an edit made elsewhere; the one now at its place
    // is selected instead. A moved stop is still in the list.
    private void KeepSelectionIn(GradientStops stops, int index)
    {
        if (SelectedStop is { } selected && !stops.Contains(selected))
            SelectedStop = stops.Count > 0 ? stops[Math.Clamp(index, 0, stops.Count - 1)] : null;
    }

    private void OnItemsControlContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is ContentPresenter presenter)
        {
            if (presenter.Child is Thumb thumb)
            {
                RemoveHandlers(thumb);
            }
            if (presenter.Content is GradientStop stop)
            {
                stop.PropertyChanged -= OnGradientStopPropertyChanged;
            }

            presenter.PropertyChanged -= OnContentPresenterPropertyChanged;
        }
    }

    private void OnItemsControlContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is ContentPresenter presenter)
        {
            if (presenter.Child is Thumb thumb)
            {
                AddHandlers(thumb);

                if (presenter.Content is GradientStop stop)
                {
                    UpdateThumb(thumb, stop, presenter);
                }
            }

            if (presenter.Content is GradientStop stop1)
            {
                stop1.PropertyChanged += OnGradientStopPropertyChanged;
            }

            presenter.PropertyChanged += OnContentPresenterPropertyChanged;
        }
    }

    private void OnContentPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ContentPresenter.ChildProperty)
        {
            if (e.OldValue is Thumb oldThumb)
            {
                RemoveHandlers(oldThumb);
            }

            if (e.NewValue is Thumb newThumb)
            {
                AddHandlers(newThumb);

                if (sender is ContentPresenter { Content: GradientStop stop } presenter)
                {
                    UpdateThumb(newThumb, stop, presenter);
                }
            }
        }
        else if (e.Property == ContentPresenter.ContentProperty)
        {
            if (e.OldValue is GradientStop oldStop)
            {
                oldStop.PropertyChanged -= OnGradientStopPropertyChanged;
            }

            if (e.NewValue is GradientStop newStop)
            {
                newStop.PropertyChanged += OnGradientStopPropertyChanged;

                if (sender is ContentPresenter { Child: Thumb thumb } presenter)
                {
                    UpdateThumb(thumb, newStop, presenter);
                }
            }
        }
    }

    private Thumb? GetThumbFromGradientStop(GradientStop item)
    {
        return (_itemsControl?.ContainerFromItem(item) as ContentPresenter)?.Child as Thumb;
    }

    private void UpdateThumb(Thumb thumb, GradientStop item, ContentPresenter? presenter = null)
    {
        presenter ??= thumb.Parent as ContentPresenter;
        if (_itemsControl != null
            && presenter != null)
        {
            double relativeLeft = DragWidth * Math.Clamp(item.Offset, 0, 1);
            Canvas.SetLeft(presenter, relativeLeft);
        }

        thumb.Classes.Set("selected", ReferenceEquals(item, SelectedStop));

        thumb.Background = new ImmutableSolidColorBrush(item.Color);
    }

    private void OnGradientStopPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is GradientStop item)
        {
            if (GetThumbFromGradientStop(item) is Thumb thumb)
            {
                if (e.Property == GradientStop.OffsetProperty || e.Property == GradientStop.ColorProperty)
                {
                    UpdateThumb(thumb, item);
                }
            }
        }
    }

    private void RemoveHandlers(Thumb thumb)
    {
        thumb.DragCompleted -= ThumbDragCompleted;
        thumb.DragDelta -= ThumbDragDelta;
        thumb.DragStarted -= ThumbDragStarted;
    }

    private void AddHandlers(Thumb thumb)
    {
        thumb.DragCompleted += ThumbDragCompleted;
        thumb.DragDelta += ThumbDragDelta;
        thumb.DragStarted += ThumbDragStarted;
    }

    private void ThumbDragStarted(object? sender, VectorEventArgs e)
    {
        _dragging = true;
        _dragStopped = false;
        if (sender is Thumb { DataContext: GradientStop stop } && Stops != null)
        {
            SelectedStop = stop;
            _oldOffset = stop.Offset;
            _oldIndex = Stops.IndexOf(stop);
        }
    }

    private void ThumbDragDelta(object? sender, VectorEventArgs e)
    {
        if (_dragStopped) return;
        if (sender is not Thumb { Parent: ContentPresenter presenter, DataContext: GradientStop stop } || _itemsControl == null) return;
        if (Stops == null) return;

        double old = Canvas.GetLeft(presenter);
        if (!double.IsFinite(old)) old = 0;

        double x = Math.Clamp(old + e.Vector.X, 0, DragWidth);
        Canvas.SetLeft(presenter, x);

        stop.Offset = x / DragWidth;

        int oldIndex = Stops.IndexOf(stop);
        if (oldIndex < 0) return;

        int newIndex = oldIndex;
        if (oldIndex > 0 && Stops[oldIndex - 1].Offset > stop.Offset)
        {
            newIndex--;
        }
        else if (oldIndex + 1 < Stops.Count && Stops[oldIndex + 1].Offset < stop.Offset)
        {
            newIndex++;
        }

        Changed?.Invoke(this, (oldIndex, newIndex, stop));
    }

    private void ThumbDragCompleted(object? sender, VectorEventArgs e)
    {
        _dragging = false;
        if (_dragStopped) return;
        if (sender is Thumb { DataContext: GradientStop stop }
            && Stops != null
            && _itemsControl != null)
        {
            int index = Stops.IndexOf(stop);
            if (index < 0 || _oldIndex < 0 || _oldIndex >= Stops.Count) return;

            Confirmed?.Invoke(this, (_oldIndex, index, stop, new(_oldOffset, stop.Color)));
        }
    }

    private void OnItemsControlPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Right
            && _itemsControl != null
            && Stops != null)
        {
            GradientStop? hovered = Stops.FirstOrDefault(i => _itemsControl.ContainerFromItem(i)?.IsPointerOver == true);

            if (_menuFlyout == null || _deleteMenuItem == null)
            {
                _menuFlyout = new FAMenuFlyout();
                _deleteMenuItem = new FAMenuFlyoutItem
                {
                    Text = Strings.Delete,
                    IconSource = new FluentIconSource
                    {
                        Icon = Icon.Delete
                    }
                };
                _deleteMenuItem.Click += (s, e) =>
                {
                    if (s is FAMenuFlyoutItem { Tag: GradientStop obj } menu)
                    {
                        DeleteStop(obj);
                        menu.Tag = null;
                    }
                };
                _menuFlyout.ItemsSource = new[] { _deleteMenuItem };
            }

            if (hovered != null && Stops.Count > MinimumStopCount)
            {
                _deleteMenuItem.Tag = hovered;
                _menuFlyout.ShowAt(this, true);
            }
        }
    }

    // What the delete menu does, also for a host's own delete button.
    internal void DeleteStop(GradientStop stop)
    {
        if (Stops is { Count: > MinimumStopCount } stops && stops.IndexOf(stop) is >= 0 and var index)
            Deleted?.Invoke(this, (index, stop));
    }

    private void OnItemsControlPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(_itemsControl);
        if (point.Properties.IsLeftButtonPressed
            && _itemsControl != null && Stops != null)
        {
            // The middle of the new stop is where the pointer is.
            double offset = Math.Clamp((point.Position.X - (StopSize / 2)) / DragWidth, 0, 1);
            (Color color, int index) = ResolveInsertedStop(Stops, offset);
            // Keep the color the bar shows there, or the new stop would change the gradient.
            if (BackgroundStops != null)
                color = ResolveInsertedStop(BackgroundStops, offset).Color;

            var stop = new GradientStop(color, offset);
            int count = Stops.Count;
            Added?.Invoke(this, (index, stop));

            // The host refuses the stop for an element it cannot edit, and then nothing is selected in its place.
            if (Stops.Count > count)
                SelectedStop = Stops[index];
        }
    }

    internal static (Color Color, int Index) ResolveInsertedStop(GradientStops stops, double offset)
    {
        Color? color = null;

        GradientStop? next = null;
        int index = 0;

        for (int i = 0; i < stops.Count; i++)
        {
            GradientStop cur = stops[i];
            if (MathUtilities.LessThanOrClose(cur.Offset, offset))
            {
                color = cur.Color;
                index = i + 1;
                if (i < stops.Count - 1)
                {
                    next = stops[i + 1];
                    if (MathUtilities.LessThanOrClose(offset, next.Offset))
                    {
                        color = Interpolate(cur, next, offset);
                        break;
                    }
                }
            }
            else
            {
                color = cur.Color;
                index = i;
                break;
            }
        }

        if (!color.HasValue)
        {
            color = next?.Color ?? Colors.White;
        }

        return (color.Value, index);
    }

    //https://github.com/AvaloniaUI/Avalonia/blob/master/src/Avalonia.Base/Animation/Animators/ColorAnimator.cs
    private static double OECF_sRGB(double linear)
    {
        return linear <= 0.0031308d ? linear * 12.92d : (double)(Math.Pow(linear, 1.0d / 2.4d) * 1.055d - 0.055d);
    }

    private static double EOCF_sRGB(double srgb)
    {
        return srgb <= 0.04045d ? srgb / 12.92d : (double)Math.Pow((srgb + 0.055d) / 1.055d, 2.4d);
    }

    private static Color InterpolateCore(double progress, Color oldValue, Color newValue)
    {
        double oldA = oldValue.A / 255d;
        double oldR = oldValue.R / 255d;
        double oldG = oldValue.G / 255d;
        double oldB = oldValue.B / 255d;

        double newA = newValue.A / 255d;
        double newR = newValue.R / 255d;
        double newG = newValue.G / 255d;
        double newB = newValue.B / 255d;

        // convert from sRGB to linear
        oldR = EOCF_sRGB(oldR);
        oldG = EOCF_sRGB(oldG);
        oldB = EOCF_sRGB(oldB);

        newR = EOCF_sRGB(newR);
        newG = EOCF_sRGB(newG);
        newB = EOCF_sRGB(newB);

        // compute the interpolated color in linear space
        double a = oldA + progress * (newA - oldA);
        double r = oldR + progress * (newR - oldR);
        double g = oldG + progress * (newG - oldG);
        double b = oldB + progress * (newB - oldB);

        // convert back to sRGB in the [0..255] range
        a *= 255d;
        r = OECF_sRGB(r) * 255d;
        g = OECF_sRGB(g) * 255d;
        b = OECF_sRGB(b) * 255d;

        return new Color((byte)Math.Round(a), (byte)Math.Round(r), (byte)Math.Round(g), (byte)Math.Round(b));
    }

    private static Color Interpolate(GradientStop prev, GradientStop next, double offset)
    {
        // Two stops at the same offset leave no span to interpolate across; take the earlier stop's color.
        double span = next.Offset - prev.Offset;
        double progress = span > 0 ? (offset - prev.Offset) / span : 0;
        return InterpolateCore(progress, prev.Color, next.Color);
    }

    private void OnItemsControlSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        PlaceColors();
        if (_itemsControl is { } && Stops != null)
        {
            foreach (GradientStop item in Stops)
            {
                if (GetThumbFromGradientStop(item) is { } thumb)
                {
                    UpdateThumb(thumb, item);
                }
            }
        }
    }
}
