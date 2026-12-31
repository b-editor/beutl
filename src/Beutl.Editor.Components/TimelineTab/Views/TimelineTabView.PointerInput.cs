using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using MouseFlags = Beutl.Editor.Components.Helpers.TimelineHelper.MouseFlags;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    // How near the playhead's line a press on the timeline still takes the bar.
    private const double SeekBarGrabDistance = 4;

    // The selection an additive range started with. Null while a range replaces the selection.
    private HashSet<Element>? _rangeSelectionBase;
    private IPointer? _rangeSelectionPointer;

    private void TimelinePanel_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (ViewModel == null) return;
        TimelineTabViewModel viewModel = ViewModel;
        if (_isReadOnly)
        {
            if (_mouseFlag == MouseFlags.SeekBarPressed) SeekReadOnly(viewModel, e);
            return;
        }

        PointerPoint pointerPt = e.GetCurrentPoint(TimelinePanel);
        Rational rate = viewModel.Scene.GetFrameRate();
        _pointerFrame = pointerPt.Position.X.PixelToTime(viewModel.Options.Value.Scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);

        if (_pointerFrame < MediaTime.Zero)
        {
            _pointerFrame = MediaTime.Zero;
        }

        if (_mouseFlag == MouseFlags.SeekBarPressed)
        {
            viewModel.Seek(_pointerFrame);
            DragNoteRange(viewModel, pointerPt.Position.X);
        }
        else if (_mouseFlag == MouseFlags.RangeSelectionPressed)
        {
            Rect rect = overlay.SelectionRange;
            overlay.SelectionRange = new(rect.Position, pointerPt.Position);
            UpdateRangeSelection();
        }
        else if (_mouseFlag == MouseFlags.MarkerPressed && _pressedMarker is { } draggingMarker)
        {
            // 閾値を超えるまではドラッグとみなさず、クリックでのフライアウト表示の余地を残す
            if (_markerDrag is null
                && Math.Abs(pointerPt.Position.X - _markerPressPosition.X) < MarkerDragThreshold
                && Math.Abs(pointerPt.Position.Y - _markerPressPosition.Y) < MarkerDragThreshold)
            {
                return;
            }

            _markerDrag ??= DragSession.Begin(
                viewModel.EditorContext, RulerBar, CommandNames.MoveMarker, EndMarkerDrag, EndMarkerDrag);
            if (_markerDrag is null)
            {
                // Another gesture holds history.
                EndMarkerDrag();
                return;
            }

            // It keeps its distance from the pointer, which can hold it by its name.
            MediaTime time = (pointerPt.Position.X - _markerGrabOffset)
                .PixelToTime(viewModel.Options.Value.Scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);
            using (_markerDrag.Enter())
            {
                draggingMarker.Time.Value = time < MediaTime.Zero ? MediaTime.Zero : time;
            }
        }
        else if (!_rulerDrag.Move(_mouseFlag, viewModel.EditorContext, RulerBar, viewModel.Scene, _pointerFrame))
        {
            UpdateScaleHover(viewModel, e, pointerPt);
            // Razor mode keeps its own cursor.
            if (!viewModel.IsRazorMode.Value)
            {
                TimelinePanel.Cursor = IsOnSeekBar(viewModel, e, pointerPt) ? Cursors.SizeWestEast : Cursors.Arrow;
            }
        }
    }

    private void UpdateScaleHover(TimelineTabViewModel viewModel, PointerEventArgs e, PointerPoint pointerPt)
    {
        Point posScale = e.GetPosition(Scale);
        double startingBarX = viewModel.StartingBarMargin.Value.Left;
        double endingBarX = viewModel.EndingBarMargin.Value.Left;

        if (TimelineHelper.IsPointInTimelineScaleMarker(pointerPt.Position.X, posScale.Y, startingBarX, endingBarX)
            || (Scale.IsPointerOver && Scale.HitTestMarker(pointerPt.Position.X, posScale.Y) != null))
        {
            Scale.Cursor = Cursors.SizeWestEast;
        }
        else
        {
            Scale.Cursor = ReviewSession(viewModel)?.IsMarking.Value == true ? Cursors.Cross : Cursors.Arrow;
        }

        TellClipping(viewModel, Scale.IsPointerOver ? Scale.HitTestClipping(pointerPt.Position.X, posScale.Y) : null);
        if (Scale.IsPointerOver && posScale.Y > Scale.Bounds.Height - 8)
        {
            CacheBlock[] cacheBlocks = viewModel.BufferStatus.CacheBlocks.Value;

            viewModel.HoveredCacheBlock.Value = Array.Find(cacheBlocks,
                v => new TimeRange(v.Start, v.Length).Contains(_pointerFrame));
        }
        else
        {
            viewModel.HoveredCacheBlock.Value = null;
        }
    }

    private void TimelinePanel_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (ViewModel == null) return;
        PointerPoint pointerPt = e.GetCurrentPoint(TimelinePanel);
        if (_isReadOnly)
        {
            if (pointerPt.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased) _mouseFlag = MouseFlags.Free;
            return;
        }

        if (pointerPt.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased)
        {
            if (_mouseFlag == MouseFlags.RangeSelectionPressed)
            {
                Rect range = overlay.SelectionRange;
                overlay.SelectionRange = new(range.Position, pointerPt.Position);
                UpdateRangeSelection();
                // An additive range only grows the clip selection; it leaves the loop range as it was.
                if (_rangeSelectionBase is null)
                {
                    CommitFrameSelection(ViewModel, overlay.SelectionRange.X, pointerPt.Position.X);
                }

                EndRangeSelection();
            }
            else if (_mouseFlag == MouseFlags.MarkerPressed && _pressedMarker is { } releasedMarker)
            {
                ReleaseMarker(releasedMarker);
            }
            else
            {
                _rulerDrag.Release();
                EndNoteRange(ViewModel);
            }

            if (Scale.IsPointerOver && ViewModel.HoveredCacheBlock.Value is { } cache)
            {
                ShowCacheTip(ViewModel, cache);
            }

            _mouseFlag = MouseFlags.Free;
        }
        else if (pointerPt.Properties.PointerUpdateKind == PointerUpdateKind.RightButtonReleased)
        {
            _rightButtonPressed = false;
        }
    }

    private void ReleaseMarker(SceneMarker releasedMarker)
    {
        if (_markerDrag is { } drag)
        {
            drag.Confirm();
            return;
        }

        // 移動が閾値未満ならクリック扱いで編集フライアウトを開く
        ShowMarkerEditFlyout(releasedMarker);
        _pressedMarker = null;
    }

    // Release, capture loss and playback start keep the marker where it reached; Escape and Undo revert it.
    private void EndMarkerDrag()
    {
        _markerDrag = null;
        _pressedMarker = null;
        _mouseFlag = MouseFlags.Free;
    }

    private void ShowCacheTip(TimelineTabViewModel viewModel, CacheBlock cache)
    {
        long size = viewModel.BufferStatus.CalculateCacheByteCount(cache.StartFrame, cache.StartFrame + cache.LengthFrame);

        CacheTip.Content = $"""
                            {Strings.MemoryUsage}: {Utilities.StringFormats.ToHumanReadableSize(size)}
                            {Strings.StartTime}: {cache.Start}
                            {Strings.DurationTime}: {cache.Length}
                            {(cache.IsLocked ? Strings.Locked : Strings.Unlocked)}
                            """;
        CacheTip.IsOpen = true;
    }

    private void UpdateRangeSelection()
    {
        if (ViewModel == null) return;
        TimelineTabViewModel viewModel = ViewModel;

        // Hit-test only existing rows inside the visible scroll viewport.
        var bounds = new Rect(0, 0, TimelinePanel.Bounds.Width, viewModel.CalculateLayersBottom());
        var viewport = new Rect(new Point(ContentScroll.Offset.X, ContentScroll.Offset.Y), ContentScroll.Viewport);
        Rect rect = overlay.SelectionRange.Normalize().Intersect(bounds).Intersect(viewport);
        if (rect == default)
        {
            // An additive range that holds nothing still keeps the clips it started with.
            if (_rangeSelectionBase is { } keep)
                viewModel.SelectOnly(keep);
            else
                viewModel.ClearSelectedElements();
            return;
        }

        var startTime = rect.Left.PixelToTime(viewModel.Options.Value.Scale);
        var endTime = rect.Right.PixelToTime(viewModel.Options.Value.Scale);
        var timeRange = TimeRange.FromRange(startTime, endTime);

        // Layer lookup includes a row's bottom edge; start strictly inside the selection.
        int startLayer = viewModel.ToLayerNumber(Math.BitIncrement(rect.Top));
        int endLayer = viewModel.ToLayerNumber(rect.Bottom);

        viewModel.SelectRange(timeRange, startLayer, endLayer, _rangeSelectionBase, (rect.Top, rect.Bottom));
    }

    // Ends a range drag wherever its pointer was released, including over another control.
    private void EndRangeSelection()
    {
        IPointer? pointer = _rangeSelectionPointer;
        _rangeSelectionPointer = null;
        _rangeSelectionBase = null;
        overlay.SelectionRange = default;
        _mouseFlag = MouseFlags.Free;
        pointer?.Capture(null);
        ViewModel?.SettleSelection();
    }

    private void RangeSelectionCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_mouseFlag == MouseFlags.RangeSelectionPressed)
            EndRangeSelection();
    }

    private static void CommitFrameSelection(TimelineTabViewModel viewModel, double anchor, double end)
    {
        float scale = viewModel.Options.Value.Scale;
        Rational rate = viewModel.Scene.GetFrameRate();
        MediaTime first = Math.Min(anchor, end).PixelToTime(scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime last = Math.Max(anchor, end).PixelToTime(scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime sceneStart = viewModel.Scene.Start.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime sceneEnd = (viewModel.Scene.Start.Value + viewModel.Scene.Duration.Value)
            .RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (first < sceneStart) first = sceneStart;
        if (last > sceneEnd) last = sceneEnd;
        viewModel.FrameSelection.Value = first < last ? new FrameSelectionRange(first, last) : null;
    }

    private void TimelinePanel_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel == null || TimelineHelper.IsTouchOrPen(e)) return;
        TimelineTabViewModel viewModel = ViewModel;
        if (_isReadOnly)
        {
            PressReadOnly(viewModel, e);
            return;
        }

        PointerPoint pointerPt = e.GetCurrentPoint(TimelinePanel);
        SetClickedPosition(viewModel, pointerPt.Position);

        TimelinePanel.Focus();

        if (pointerPt.Properties.IsLeftButtonPressed)
        {
            if (viewModel.IsRazorMode.Value)
            {
                viewModel.RazorSplitAt(viewModel.ClickedFrame);
                e.Handled = true;
                _rightButtonPressed = false;
                return;
            }

            // With seeking on a click turned off, only the ruler and a drag of the bar itself move the playhead,
            // which leaves the rest free to select.
            bool onRuler = IsOnRuler(e);
            bool seeks = viewModel.EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.SeekOnTimelineClick.Value || onRuler;
            KeyModifiers commandModifier = KeyGestureHelper.GetCommandModifier();
            bool command = (e.KeyModifiers & commandModifier) == commandModifier;
            bool additive = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            bool onClip = IsOnClip(e);
            if (!onRuler && !onClip) viewModel.ClearEditPoint();
            // The ruler keeps seeking unless the range modifier asks for a selection; empty content adds a
            // range with Shift too, which is the selection modifier a click uses.
            bool rangeGesture = onRuler ? command : command || additive || !seeks;
            if (!command && IsOnSeekBar(viewModel, e, pointerPt))
            {
                // Nothing moves until the pointer does, so a click here leaves the playhead where it is.
                _mouseFlag = MouseFlags.SeekBarPressed;
            }
            else if (!onClip && rangeGesture)
            {
                // Shift keeps what was selected, as it does for a marquee in the graph editor; without it the
                // rectangle replaces the selection once its gesture starts.
                _mouseFlag = MouseFlags.RangeSelectionPressed;
                _rangeSelectionBase = additive
                    ? viewModel.SelectedElements.Select(item => item.Model).ToHashSet()
                    : null;
                if (!additive)
                    viewModel.ClearSelectedElements();

                overlay.SelectionRange = new(pointerPt.Position, default(Size));
                // Keep the gesture's moves and release even when the pointer leaves the timeline.
                _rangeSelectionPointer = e.Pointer;
                e.Pointer.Capture(TimelinePanel);
            }
            else if (!onClip && seeks && BeginScalePress(viewModel, e, pointerPt))
            {
                return;
            }
        }

        _rightButtonPressed = pointerPt.Properties.IsRightButtonPressed;
    }

    // A clip that takes no drag, such as a locked one, was selected on the way and leaves its press to the timeline.
    private static bool IsOnClip(PointerEventArgs e)
        => (e.Source as Visual)?.FindAncestorOfType<ElementView>(includeSelf: true) is not null;

    private bool IsOnRuler(PointerEventArgs e) => new Rect(RulerBar.Bounds.Size).Contains(e.GetPosition(RulerBar));

    // With seeking on a click turned off, the playhead's line takes a drag wherever a clip or a keyframe does not.
    private bool IsOnSeekBar(TimelineTabViewModel viewModel, PointerEventArgs e, PointerPoint pointerPt)
        => !viewModel.EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.SeekOnTimelineClick.Value
           && Math.Abs(pointerPt.Position.X - viewModel.SeekBarMargin.Value.Left) <= SeekBarGrabDistance
           && !IsOnRuler(e)
           && !IsOnClip(e);

    // Returns true when a point marker was pressed; that press is then fully handled.
    private bool BeginScalePress(TimelineTabViewModel viewModel, PointerPressedEventArgs e, PointerPoint pointerPt)
    {
        double endingBarX = viewModel.EndingBarMargin.Value.Left;
        double startingBarX = viewModel.StartingBarMargin.Value.Left;
        Point scalePoint = e.GetPosition(Scale);

        // ポイントマーカーの当たり判定（Scale 下段の札）
        if (Scale.IsPointerOver
            && Scale.HitTestMarker(pointerPt.Position.X, scalePoint.Y) is { } hitMarker)
        {
            _mouseFlag = MouseFlags.MarkerPressed;
            _pressedMarker = hitMarker;
            _markerPressPosition = pointerPt.Position;
            _markerGrabOffset = pointerPt.Position.X - hitMarker.Time.Value.TimeToPixel(viewModel.Options.Value.Scale);
            e.Handled = true;
            return true;
        }

        _mouseFlag = _rulerDrag.Press(viewModel.Scene, pointerPt.Position.X, scalePoint.Y, startingBarX, endingBarX);
        if (_mouseFlag == MouseFlags.SeekBarPressed)
        {
            viewModel.Seek(viewModel.ClickedFrame);
            if (IsOnRuler(e))
                BeginNoteRange(viewModel, pointerPt.Position.X);
        }

        return false;
    }

    private static void SetClickedPosition(TimelineTabViewModel viewModel, Point position)
    {
        viewModel.ClickedFrame = position.X.PixelToTime(viewModel.Options.Value.Scale)
            .RoundToFrame(viewModel.Scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        viewModel.ClickedPosition = position;
    }

    private void TimelinePanel_PointerExited(object? sender, PointerEventArgs e)
    {
        if (ViewModel == null) return;

        if (!_rightButtonPressed)
        {
            ViewModel.HoveredCacheBlock.Value = null;
        }
    }
}
