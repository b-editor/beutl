using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Beutl.Controls;

// The part of a file that is used, in seconds. Last is the time of its last frame. Unset, it is the whole file.
internal readonly record struct PlayerSeekRange(double Start, double Last, bool IsSet);

// Handles beside the ends of a range, which are dragged to change it.
public sealed partial class PlayerSeekBar
{
    // The handles stand outside of the thumb, so that it can still be taken at either end of the range.
    private const double HandleGap = 5;
    private const double HandleWidth = 6;
    private const double HandleHeight = 14;
    private const double HandleReach = 2;
    // Room for the handles at the ends of the bar, which draws nothing outside of itself. The thumb keeps 5 px from them already.
    private const double HandleRoom = 6;

    private PlayerSeekRange? _range;
    // Whether the start or the end is dragged, and how far from the time it stands for the pointer took it.
    private (bool IsStart, double Offset)? _heldHandle;

    // The start (true) or the end of the range was dragged to a time in seconds.
    internal event Action<bool, double>? RangeDragged;

    internal PlayerSeekRange? Range
    {
        get => _range;
        set
        {
            if (_range == value) return;

            _range = value;
            if (value is null) _heldHandle = null;
            MakeRoomForHandles();
            InvalidateVisual();
        }
    }

    private void AttachRangeHandlers()
    {
        // Before the slider moves its value to the pointer.
        AddHandler(PointerPressedEvent, OnHandlePressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnHandleMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnHandleReleased, RoutingStrategies.Tunnel);
    }

    private void MakeRoomForHandles()
    {
        if (Track is { } track)
            track.Margin = _range is null ? default : new Thickness(HandleRoom, 0);
    }

    private bool TryGetHandleEdges(out double start, out double last)
    {
        start = last = 0;
        return _range is { } range && TryGetX(range.Start, out start) && TryGetX(range.Last, out last);
    }

    // Where the middle of a handle is, for tests.
    internal double GetHandleX(bool isStart)
        => TryGetHandleEdges(out double start, out double last)
            ? isStart ? start - HandleGap - (HandleWidth / 2) : last + HandleGap + (HandleWidth / 2)
            : 0;

    private void DrawRange(DrawingContext context, Rect box, Rect rail, double thumbX, PlayerSeekRange range, double start, double last)
    {
        IBrush? handle = Foreground;
        if (range.IsSet)
        {
            context.DrawRectangle(Foreground, null, new Rect(start - HandleGap, rail.Y, last - start + (HandleGap * 2), TrackThickness));
        }
        else
        {
            context.DrawRectangle(Foreground, null, new RoundedRect(rail.WithWidth(thumbX - box.X), TrackThickness / 2));
            handle = FindBrush("TextFaintBrush") ?? Background;
        }

        IBrush grip = FindBrush("OnAccentBrush") ?? Brushes.White;
        foreach (double left in new[] { start - HandleGap - HandleWidth, last + HandleGap })
        {
            // Corners this small suit a handle of 6 px.
            context.DrawRectangle(handle, null, new RoundedRect(new Rect(left, box.Center.Y - (HandleHeight / 2), HandleWidth, HandleHeight), 2));
            context.DrawRectangle(grip, null, new RoundedRect(new Rect(left + 2, box.Center.Y - 3, 2, 6), 1));
        }
    }

    private IBrush? FindBrush(string key) => this.TryFindResource(key, ActualThemeVariant, out object? found) ? found as IBrush : null;

    private void OnHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || !TryGetHandleEdges(out double start, out double last)) return;

        double x = point.Position.X;
        if (x >= start - HandleGap - HandleWidth - HandleReach && x <= start - HandleGap)
            _heldHandle = (true, x - start);
        else if (x >= last + HandleGap && x <= last + HandleGap + HandleWidth + HandleReach)
            _heldHandle = (false, x - last);
        else
            return;

        e.Pointer.Capture(this);
        e.Handled = true;
        _reopenTip = true;
    }

    private void OnHandleMoved(object? sender, PointerEventArgs e)
    {
        if (_heldHandle is not var (isStart, offset)) return;

        e.Handled = true;
        RangeDragged?.Invoke(isStart, ValueAt(e.GetPosition(this).X - offset));
    }

    private void OnHandleReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_heldHandle is null) return;

        _heldHandle = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (ReferenceEquals(e.Source, this)) _heldHandle = null;
    }
}
