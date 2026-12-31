using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Xaml.Interactivity;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TimeRange = Beutl.Media.TimeRange;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView
{
    internal static double CalculateRightResizeX(
        double pointerX,
        double? afterStartX,
        double leftX,
        double? originalDurationWidth,
        bool ripple)
    {
        double x = ripple || afterStartX is null ? pointerX : Math.Min(afterStartX.Value, pointerX);

        if (originalDurationWidth is { } maxWidth)
        {
            x = Math.Min(x, leftX + maxWidth);
        }

        return x;
    }

    internal static double CalculateLeftResizeX(
        double pointerX,
        double? beforeEndX,
        double? rippleFloorX,
        bool ripple)
    {
        if (beforeEndX is null) return pointerX;

        double floor = ripple && rippleFloorX is { } f ? f : beforeEndX.Value;
        return Math.Max(floor, pointerX);
    }

    // Smallest Start among same-layer elements that end at or before the target's start —
    // the set ripple pushes left. Its Start hitting 0 bounds how far the left edge can grow.
    private static MediaTime? GetLeftmostUpstreamStart(Scene scene, Element element)
    {
        MediaTime? leftmost = null;
        foreach (Element other in scene.Children)
        {
            if (other != element && other.ZIndex.Value == element.ZIndex.Value && other.Range.End <= element.Start.Value)
            {
                if (leftmost is not { } cur || other.Start.Value < cur)
                {
                    leftmost = other.Start.Value;
                }
            }
        }

        return leftmost;
    }

    // Restore previews when a drag is cancelled or its completion animation fails.
    private static void ForceRestoreVisualToModel(IEnumerable<ElementViewModel> targets)
    {
        foreach (ElementViewModel vm in targets)
        {
            // Restoration must not let one element's failure escape an event handler.
            try
            {
                float scale = vm.Timeline.Options.Value.Scale;
                vm.BorderMargin.Value = new Thickness(vm.Model.Start.Value.TimeToPixel(scale), 0, 0, 0);
                vm.Margin.Value = new Thickness(0, vm.GetTop(), 0, 0);
                vm.Width.Value = vm.Model.Length.Value.TimeToPixel(scale);
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Failed to restore visual state to model for element {Id}.", vm.Model.Id.Value);
            }
        }
    }

    // Must await: a fire-and-forget AnimationRequest swallows exceptions
    // and leaves the visual stuck where the drag took it.
    private static async Task AnimateToModelAsync(
        (ElementViewModel ViewModel, ElementViewModel.PrepareAnimationContext Context)[] animations,
        Action<Exception> logFailure)
    {
        try
        {
            await Task.WhenAll(animations.Select(a => a.ViewModel.AnimationRequest(a.Context)));
        }
        catch (Exception ex)
        {
            logFailure(ex);
            ForceRestoreVisualToModel(animations.Select(a => a.ViewModel));
        }
    }

    private sealed class _ResizeBehavior : Behavior<ElementView>
    {
        private record struct ElementResizeContext(
            ElementViewModel ViewModel,
            Element? Before,
            Element? After,
            MediaTime RecordedStartTime,
            MediaTime RecordedEndTime,
            MediaTime? LeftmostUpstreamStart,
            MediaTime? OriginalDuration,
            SlippableMedia.ResizeConstraints? MediaConstraints,
            bool ResampleRange);

        private enum TrimDragKind { None, Roll, Slide, Start }

        private record struct TrimSegment(
            ElementViewModel ViewModel,
            double InitialLeft,
            double InitialWidth,
            TimeRange InitialRange,
            SlippableMedia.Target? ResampleTarget = null,
            bool ResampleRange = false);

        private record struct TrimDragContext(
            TrimDragKind Kind,
            TrimSegment[] Fronts,
            TrimSegment[] Middles,
            TrimSegment[] Backs,
            ElementTrimPair[] RollPairs,
            ElementSlideLane[] SlideLanes,
            double InitialPointerX,
            Func<MediaTime, MediaTime> ClampDelta);

        // How far from the edge of an element a drag trims it, and how near to a cut it moves both sides of the cut.
        private const double HandleWidth = 10;
        private const double CutWidth = 4;

        private bool _pressed;
        private Point _pressPosition;
        // What the press takes hold of, unless several elements are selected, which trim together.
        private EditPoint? _pressedPoint;
        private bool _isOnCut;
        private bool _isOnEditPoint;
        private AlignmentX _resizeType;
        private ElementResizeContext[] _resizeContexts = [];
        private IReadOnlyDictionary<Element, SlippableMedia.ResizeConstraints>? _resizeMediaConstraints;
        private TrimDragContext _trimDrag;
        private Point _lastPosition;
        private bool _lastAlt;
        private DragSession? _drag;

        public void OnLeftCtrlPressed(KeyEventArgs e)
        {
            if (AssociatedObject is { } view && !_pressed)
            {
                view.Cursor = null;
                _resizeType = AlignmentX.Center;
                e.Handled = true;
            }
        }

        protected override void OnAttached()
        {
            base.OnAttached();
            if (AssociatedObject == null) return;

            AssociatedObject.AddHandler(PointerMovedEvent, OnPointerMoved);
            AssociatedObject.border.AddHandler(PointerPressedEvent, OnBorderPointerPressed);
            AssociatedObject.border.AddHandler(PointerReleasedEvent, OnBorderPointerReleased);
            AssociatedObject.border.AddHandler(PointerMovedEvent, OnBorderPointerMoved);
            AssociatedObject.border.AddHandler(PointerCaptureLostEvent, OnBorderPointerCaptureLost);
            AssociatedObject.border.AddHandler(PointerExitedEvent, OnBorderPointerExited);
        }

        protected override void OnDetaching()
        {
            base.OnDetaching();
            _drag?.Confirm();
            if (AssociatedObject != null)
            {
                AssociatedObject.RemoveHandler(PointerMovedEvent, OnPointerMoved);
                AssociatedObject.border.RemoveHandler(PointerPressedEvent, OnBorderPointerPressed);
                AssociatedObject.border.RemoveHandler(PointerReleasedEvent, OnBorderPointerReleased);
                AssociatedObject.border.RemoveHandler(PointerMovedEvent, OnBorderPointerMoved);
                AssociatedObject.border.RemoveHandler(PointerCaptureLostEvent, OnBorderPointerCaptureLost);
                AssociatedObject.border.RemoveHandler(PointerExitedEvent, OnBorderPointerExited);
            }
        }

        // A drag in progress confirms through its DragSession; a press that never moved has nothing to keep.
        private void OnBorderPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (_pressed && _drag is null)
                CancelResize();
        }

        // Escape and Undo restore both ordinary resizing and Roll/Slide previews.
        private void CancelResize()
        {
            AssociatedObject?.ClearDragFeedback();
            _drag = null;
            _pressed = false;
            TrimDragContext ctx = _trimDrag;
            _trimDrag = default;
            ElementResizeContext[] resizeContexts = _resizeContexts;
            _resizeContexts = [];
            _resizeMediaConstraints = null;
            if (ctx.Kind is not TrimDragKind.None)
            {
                RestoreTrimDragVisuals(ctx);
                EndTrimMediaPreviews(ctx, committed: false, scale: 0);
            }
            else
            {
                ForceRestoreVisualToModel(resizeContexts.Select(context => context.ViewModel));
                foreach (ElementResizeContext resizeCtx in resizeContexts)
                {
                    resizeCtx.ViewModel.EndMediaPreview(committed: false);
                }
            }
        }

        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            if (AssociatedObject is not { ViewModel: { } viewModel } view) return;

            Point point = e.GetPosition(view);
            float scale = viewModel.Timeline.Options.Value.Scale;
            MediaTime pointerFrame = point.X.PixelToTime(scale);

            if (view._timeline is null || !_pressed) return;

            if (_drag is null)
            {
                // Below that the press stays a click, which chooses the edit point.
                if (!TimelineHelper.IsBeyondDragThreshold(_pressPosition, point)) return;

                _drag = DragSession.Begin(
                    viewModel.Timeline.EditorContext, view.border, CommandNames.MoveElement, ConfirmResize, CancelResize);
                if (_drag is null)
                {
                    // Another gesture holds history.
                    CancelResize();
                    return;
                }

                // The point stays chosen after the drag, for the keys to go on.
                if (_pressedPoint is { } dragged) viewModel.Timeline.ChooseEditPoint(dragged, viewModel.Model);
            }

            bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            _lastPosition = point;
            _lastAlt = alt;
            Rational rate = viewModel.Scene.GetFrameRate();

            if (_trimDrag.Kind is not TrimDragKind.None)
            {
                PreviewTrimDrag(view, pointerFrame, scale, alt, rate, e);
                e.Handled = true;
                return;
            }

            if (_pressedPoint is { Side: EditPointSide.Both } blocked && blocked.Resolve(viewModel.Scene) is { } parts)
            {
                // A locked side keeps the cut where it is.
                EditPointStop stop = ElementResizeService.FindStop(
                    viewModel.Scene, blocked, parts, pointerFrame, MediaTime.Zero, ripple: false, isApplied: false);
                viewModel.Timeline.SetEditPointStopped(true);
                view.ShowDragReadout(e, MediaTime.Zero, viewModel.Timeline.DescribeEditPoint(blocked, MediaTime.Zero, stop), isStopped: true);
                e.Handled = true;
                return;
            }

            SnapResult snap = view.SnapTime(pointerFrame, scale, alt);
            pointerFrame = snap.Time;
            point = point.WithX(pointerFrame.TimeToPixel(scale));
            double minWidth = SceneTimeRangeService.GetFrameDuration(viewModel.Scene).TimeToPixel(scale);

            if (view.Cursor != Cursors.Arrow && view.Cursor is { })
            {
                bool leftEdge = _resizeType == AlignmentX.Left;
                bool ripple = Ripples(viewModel);
                foreach (ElementResizeContext ctx in _resizeContexts)
                {
                    ctx.ViewModel.BeginMediaPreview();
                    if (_resizeType == AlignmentX.Right)
                    {
                        PreviewRightEdge(ctx, point.X, scale, minWidth, ripple);
                    }
                    else if (leftEdge && pointerFrame >= MediaTime.Zero)
                    {
                        PreviewLeftEdge(ctx, point.X, scale, minWidth, ripple);
                    }
                }
                AlignSharedResizeEdges(viewModel.Scene, scale);
                PreviewResizeMedia(_resizeContexts, ripple, leftEdge, scale, rate);

                double edge = viewModel.BorderMargin.Value.Left
                    + (_resizeType == AlignmentX.Right ? viewModel.Width.Value : 0);
                bool reachedSnap = snap.DidSnap && Math.Abs(edge - point.X) < 0.01;
                view.UpdateSnapFeedback(reachedSnap ? snap.Time : null, scale, e.Timestamp);
                ShowResizeReadout(view, viewModel, ripple, leftEdge, scale, rate, e);

                e.Handled = true;
            }
        }

        private void ShowResizeReadout(ElementView view, ElementViewModel viewModel, bool ripple, bool leftEdge,
            float scale, Rational rate, PointerEventArgs e)
        {
            if (_resizeContexts.Length == 0
                || viewModel.Timeline.EditorContext.GetService<IElementResizeService>() is not ElementResizeService resize)
                return;

            Element anchor = _resizeContexts.Any(ctx => ctx.ViewModel == viewModel)
                ? viewModel.Model
                : _resizeContexts[0].ViewModel.Model;
            ElementResizeRequest[] requests = GetResizeRequests(_resizeContexts, ripple, leftEdge, scale, rate, addHeaders: false);
            TimeRange result = resize.PreviewResize(viewModel.Scene, requests, ripple, anchor, _resizeMediaConstraints).Range;
            MediaTime previousEdge = leftEdge ? anchor.Start.Value : anchor.Range.End;
            MediaTime resultingEdge = leftEdge ? result.Start : result.End;
            string details = string.Format(leftEdge ? Strings.TimelineDrag_StartLength : Strings.TimelineDrag_EndLength,
                view.FormatDragTime(resultingEdge), view.FormatDragTime(result.Duration));
            view.ShowDragReadout(e, resultingEdge - previousEdge, details);
        }

        private static void PreviewResizeMedia(ElementResizeContext[] contexts, bool ripple, bool leftEdge, float scale, Rational rate)
        {
            MediaTime? sharedEdge = contexts.Length > 1 ? GetSharedResizeEdge(contexts, leftEdge, scale, rate) : null;
            foreach (ElementResizeContext ctx in contexts)
            {
                if (!ctx.ResampleRange) continue;

                TimeRange range = contexts.Length == 1
                    ? ctx.ViewModel.GetResizeRange(ripple, leftEdge, scale, rate)
                    : GetGroupResizeRange(ctx, leftEdge, scale, rate, sharedEdge);
                ctx.ViewModel.UpdateMediaPreview(0, new ElementViewModel.MediaPreviewMapping(MediaTime.Zero,
                    range.Start - ctx.RecordedStartTime, range.Duration - (ctx.RecordedEndTime - ctx.RecordedStartTime)));
            }
        }

        // Mirror the release commit exactly: snap both endpoints with the same
        // function, round to the frame rate, clamp to the bounds captured at drag
        // start. Only the pointer's final, reachable target produces alignment feedback.
        private void PreviewTrimDrag(ElementView view, MediaTime pointerFrame, float scale, bool alt, Rational rate, PointerEventArgs e)
        {
            SnapResult snap = view.SnapTime(pointerFrame, scale, alt);
            MediaTime requestedDelta = view.GetSnappedDragDelta(_trimDrag.InitialPointerX, snap.Time, scale, alt, rate);
            MediaTime previewDelta = _trimDrag.ClampDelta(requestedDelta);
            ApplyTrimDragPreview(previewDelta, scale);
            view.UpdateSnapFeedback(snap.DidSnap && previewDelta == requestedDelta ? snap.Time : null, scale, e.Timestamp);

            Element anchor = view.ViewModel.Model;
            string details;
            if (_pressedPoint is { } point && point.Resolve(view.ViewModel.Scene) is { } parts)
            {
                TimelineTabViewModel timeline = view.ViewModel.Timeline;
                EditPointStop stop = ElementResizeService.FindStop(
                    timeline.Scene, point, parts, requestedDelta, previewDelta, ripple: false, isApplied: false);
                timeline.SetEditPointStopped(stop != EditPointStop.None);
                view.ShowDragReadout(e, previewDelta, timeline.DescribeEditPoint(point, previewDelta, stop), stop != EditPointStop.None);
                return;
            }

            if (_trimDrag.Kind == TrimDragKind.Roll)
            {
                ElementTrimPair pair = _trimDrag.RollPairs.First(pair => pair.Front == anchor || pair.Back == anchor);
                details = string.Format(Strings.TimelineDrag_RollLengths,
                    view.FormatDragTime(pair.Front.Length.Value + previewDelta),
                    view.FormatDragTime(pair.Back.Length.Value - previewDelta));
            }
            else
            {
                details = string.Format(Strings.TimelineDrag_StartEnd,
                    view.FormatDragTime(anchor.Start.Value + previewDelta),
                    view.FormatDragTime(anchor.Range.End + previewDelta));
            }
            view.ShowDragReadout(e, previewDelta, details);
        }

        private static void PreviewRightEdge(ElementResizeContext ctx, double pointerX, float scale, double minWidth, bool ripple)
        {
            double left = ctx.ViewModel.BorderMargin.Value.Left;
            double x = CalculateRightResizeX(
                pointerX,
                ctx.After?.Start.Value.TimeToPixel(scale),
                left,
                ctx.OriginalDuration?.TimeToPixel(scale),
                ripple);

            double width = Math.Max(x - left, minWidth);
            if (ctx.MediaConstraints is { } constraints)
                width = Math.Max(constraints.ClampLength(width.PixelToTime(scale)).TimeToPixel(scale), minWidth);
            ctx.ViewModel.Width.Value = width;
        }

        private static void PreviewLeftEdge(ElementResizeContext ctx, double pointerX, float scale, double minWidth, bool ripple)
        {
            double? rippleFloorX = ctx.LeftmostUpstreamStart is { } upstreamStart
                ? (ctx.RecordedStartTime - upstreamStart).TimeToPixel(scale)
                : null;
            double x = CalculateLeftResizeX(
                pointerX,
                ctx.Before?.Range.End.TimeToPixel(scale),
                rippleFloorX,
                ripple);
            if (ctx.MediaConstraints is { } constraints)
            {
                x = constraints.ClampStart(x.PixelToTime(scale)).TimeToPixel(scale);
            }

            double endPos = ctx.RecordedEndTime.TimeToPixel(scale);

            double newWidth = endPos - x;
            if (minWidth < newWidth)
            {
                ctx.ViewModel.Width.Value = newWidth;
                ctx.ViewModel.BorderMargin.Value = new Thickness(x, 0, 0, 0);
            }
            else
            {
                ctx.ViewModel.Width.Value = minWidth;
                ctx.ViewModel.BorderMargin.Value = new Thickness(endPos - minWidth, 0, 0, 0);
            }
        }

        private void ApplyTrimDragPreview(MediaTime delta, float scale)
        {
            TrimDragContext ctx = _trimDrag;
            double deltaPixels = delta.TimeToPixel(scale);

            foreach (TrimSegment front in ctx.Fronts)
            {
                ElementViewModel.MediaPreviewMapping? mapping = front.ResampleRange
                    ? new(MediaTime.Zero, DurationDelta: delta)
                    : null;
                front.ViewModel.UpdateMediaPreview(0, mapping);
                front.ViewModel.Width.Value = front.InitialWidth + deltaPixels;
            }

            foreach (TrimSegment middle in ctx.Middles)
            {
                if (middle.ResampleRange)
                    middle.ViewModel.UpdateMediaPreview(0, new ElementViewModel.MediaPreviewMapping(MediaTime.Zero, delta));
                middle.ViewModel.BorderMargin.Value = new Thickness(middle.InitialLeft + deltaPixels, 0, 0, 0);
            }

            foreach (TrimSegment back in ctx.Backs)
            {
                ElementViewModel.MediaPreviewMapping? mapping = back.ResampleTarget is { } target
                    ? new(target.SourceDelta(delta, trim: true), delta, -delta)
                    : null;
                back.ViewModel.UpdateMediaPreview(-deltaPixels, mapping);
                back.ViewModel.BorderMargin.Value = new Thickness(back.InitialLeft + deltaPixels, 0, 0, 0);
                back.ViewModel.Width.Value = back.InitialWidth - deltaPixels;
            }
        }

        private void OnBorderPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (TimelineHelper.IsTouchOrPen(e))
            {
                return;
            }

            if (AssociatedObject is not { _timeline: not null, ViewModel: { } viewModel } view) return;

            if (viewModel.Timeline.IsRazorMode.Value)
            {
                return;
            }

            if (!viewModel.IsEditable.Value)
            {
                return;
            }

            PointerPoint point = e.GetCurrentPoint(view.border);
            bool leftButton = point.Properties.IsLeftButtonPressed
                              && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Alt;
            _pressedPoint = null;
            _pressPosition = e.GetPosition(view);

            // Slide is a body-drag gesture (SlideTool_Description: "Drag a clip"), so it must
            // start on the clip body where the cursor is Arrow, not only on the resize edge.
            if (leftButton && viewModel.Timeline.IsSlideMode.Value)
            {
                if (TryStartSlideDrag(viewModel, e.GetPosition(view)))
                {
                    _pressed = true;
                    // PointerCaptureLost routes Direct, so move the capture to the border.
                    e.Pointer.Capture(view.border);
                }

                e.Handled = true;
                return;
            }

            if (leftButton && view.Cursor != Cursors.Arrow && view.Cursor is not null)
            {
                // In Slip mode an edge press is a slip, handled by _MoveBehavior; leave the
                // event unconsumed so a plain edge resize does not run in its place.
                if (viewModel.Timeline.IsSlipMode.Value)
                {
                    return;
                }

                Point timelinePosition = _pressPosition;
                TimelineTabViewModel timeline = viewModel.Timeline;
                timeline.HoveredEditPoint.Value = null;
                bool atStart = _resizeType == AlignmentX.Left;
                _pressedPoint = IsAmongSeveralSelected(viewModel) ? null : timeline.FindDraggedEditPoint(viewModel.Model, atStart, _isOnCut);
                if (_isOnCut)
                {
                    // A locked side keeps the cut where it is, and the click still chooses it.
                    _pressed = TryStartRollDrag(viewModel, timelinePosition) || _pressedPoint is not null;
                    if (_pressed) e.Pointer.Capture(view.border);
                    e.Handled = true;
                    return;
                }

                if (timeline.IsRollMode.Value)
                {
                    // Nothing touches this edge.
                    _pressedPoint = null;
                    e.Handled = true;
                    return;
                }

                if (_pressedPoint is { } pressed && ElementResizeService.IsStartTrimInPlace(pressed))
                    StartTrimInPlace(viewModel, timelinePosition);
                else
                    BeginEdgeResize(viewModel);

                _pressed = true;
                e.Handled = true;
            }
        }

        // A point without what is linked with it does not move what follows it, which would no longer fit the linked elements.
        private bool Ripples(ElementViewModel viewModel)
            => viewModel.Timeline.IsRippleEnabled.Value && _pressedPoint?.IsAlone != true;

        // Whether a click at the pointer chooses an edit point. On an element with little room it takes less of it than a drag
        // does, so that the element itself can still be clicked.
        internal bool IsOnEditPoint(PointerPressedEventArgs e)
        {
            if (_pressed || AssociatedObject is not { ViewModel.Timeline: { IsSlipMode.Value: false, IsSlideMode.Value: false } }) return false;

            LocateEdge(e);
            return _isOnEditPoint;
        }

        private void OnBorderPointerExited(object? sender, PointerEventArgs e)
        {
            if (AssociatedObject?.DataContext is ElementViewModel viewModel) viewModel.Timeline.HoveredEditPoint.Value = null;
        }

        private void UpdateHoveredPoint(ElementViewModel viewModel)
        {
            TimelineTabViewModel timeline = viewModel.Timeline;
            bool shows = _isOnEditPoint && !timeline.IsSlipMode.Value && !timeline.IsSlideMode.Value;
            EditPoint? point = shows
                ? timeline.FindDraggedEditPoint(viewModel.Model, _resizeType == AlignmentX.Left, _isOnCut)
                : null;
            timeline.HoveredEditPoint.Value = point is null || timeline.IsChosen(point) ? null : point;
        }

        private void StartTrimInPlace(ElementViewModel viewModel, Point position)
        {
            var constraints = ElementResizeService.CreateStartTrimConstraints(viewModel.Scene, viewModel.Model,
                viewModel.Timeline.EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig,
                viewModel.Timeline.EditorContext.GetRequiredService<DecoderRegistry>());
            var segment = new TrimSegment(viewModel, viewModel.BorderMargin.Value.Left, viewModel.Width.Value, viewModel.Model.Range,
                viewModel.FindResampledThumbnailTarget(constraints.BackTargets, trim: true));
            _trimDrag = new TrimDragContext(
                Kind: TrimDragKind.Start,
                Fronts: [],
                Middles: [],
                Backs: [segment],
                RollPairs: [],
                SlideLanes: [],
                InitialPointerX: position.X,
                ClampDelta: constraints.Clamp);
        }

        private void BeginEdgeResize(ElementViewModel viewModel)
        {
            ElementViewModel[] participants = _resizeType is AlignmentX.Left or AlignmentX.Right && _pressedPoint?.IsAlone != true
                ? TrimGroupCollector.CollectResizeMembers(CollectTrimMembers(viewModel), viewModel.Model,
                        _resizeType == AlignmentX.Left)
                    .Select(viewModel.Timeline.GetViewModelFor)
                    .OfType<ElementViewModel>()
                    .Where(elem => elem.IsEditable.Value)
                    .ToArray()
                : [viewModel];

            bool clampToOriginal = viewModel.Timeline.EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.ClampResizeToOriginalLength.Value;
            var timingPeers = participants.Select(elem => elem.Model).ToHashSet();

            _resizeContexts = participants.Select(elem =>
            {
                var constraints = clampToOriginal ? SlippableMedia.CreateResizeConstraints(elem.Model, elem.Timeline.EditorContext.GetRequiredService<DecoderRegistry>(), timingPeers) : null;
                MediaTime? originalDuration = _resizeType == AlignmentX.Right && constraints?.HasMonotonicDuration == true
                    ? constraints.GetMaximumDuration()
                    : null;

                return new ElementResizeContext(
                    ViewModel: elem,
                    Before: elem.Model.GetBefore(elem.Model.ZIndex.Value, elem.Model.Start.Value),
                    After: elem.Model.GetAfter(elem.Model.ZIndex.Value, elem.Model.Range.End),
                    RecordedStartTime: elem.Model.Start.Value,
                    RecordedEndTime: elem.Model.Range.End,
                    LeftmostUpstreamStart: GetLeftmostUpstreamStart(viewModel.Scene, elem.Model),
                    OriginalDuration: originalDuration,
                    MediaConstraints: constraints,
                    ResampleRange: elem.RequiresResampledRangePreview(startChanges: _resizeType == AlignmentX.Left));
            }).ToArray();
            _resizeMediaConstraints = clampToOriginal
                ? _resizeContexts.ToDictionary(ctx => ctx.ViewModel.Model, ctx => ctx.MediaConstraints!)
                : null;
        }

        private void AlignSharedResizeEdges(Scene scene, float scale)
        {
            if (_resizeContexts.Length < 2) return;

            bool sharesClock = _resizeContexts.Any(ctx => ctx.MediaConstraints?.HasSharedClock == true);
            foreach (HashSet<Element> joined in TrimGroupCollector.CollectJoined(
                         scene, [.. _resizeContexts.Select(ctx => ctx.ViewModel.Model)], sharesClock))
            {
                AlignResizeEdges([.. _resizeContexts.Where(ctx => joined.Contains(ctx.ViewModel.Model))], scale);
            }
        }

        private void AlignResizeEdges(ElementResizeContext[] contexts, float scale)
        {
            SlippableMedia.ResizeConstraints[] limits = [.. contexts.Select(ctx => ctx.MediaConstraints).OfType<SlippableMedia.ResizeConstraints>()];
            bool leftEdge = _resizeType == AlignmentX.Left;
            MediaTime delta = contexts.Select(ctx => leftEdge
                    ? ctx.ViewModel.BorderMargin.Value.Left.PixelToTime(scale) - ctx.RecordedStartTime
                    : ctx.ViewModel.Width.Value.PixelToTime(scale) - (ctx.RecordedEndTime - ctx.RecordedStartTime))
                .MinBy(value => Math.Abs(value.Flicks));
            delta = SlippableMedia.ClampSharedResizeDelta(limits, delta, leftEdge);
            foreach (ElementResizeContext ctx in contexts)
            {
                MediaTime start = ctx.RecordedStartTime + (leftEdge ? delta : MediaTime.Zero);
                MediaTime end = ctx.RecordedEndTime + (leftEdge ? MediaTime.Zero : delta);
                ctx.ViewModel.BorderMargin.Value = new Thickness(start.TimeToPixel(scale), 0, 0, 0);
                ctx.ViewModel.Width.Value = (end - start).TimeToPixel(scale);
            }
        }

        private bool TryStartRollDrag(ElementViewModel viewModel, Point position)
        {
            if (_resizeType is not (AlignmentX.Left or AlignmentX.Right)) return false;

            IReadOnlyList<ElementTrimPair>? pairs = _pressedPoint is { } point
                ? point.Resolve(viewModel.Scene) is { Locked: null } parts ? parts.Pairs : null
                : TrimGroupCollector.CollectRollPairs(
                    viewModel.Scene, CollectTrimMembers(viewModel), viewModel.Model, _resizeType == AlignmentX.Left, out _);
            if (pairs is null) return false;

            var constraints = ElementResizeService.CreateTrimConstraints(viewModel.Scene, pairs, viewModel.Timeline.EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig, viewModel.Timeline.EditorContext.GetRequiredService<DecoderRegistry>());
            var fronts = new TrimSegment[pairs.Count];
            var backs = new TrimSegment[pairs.Count];
            for (int i = 0; i < pairs.Count; i++)
            {
                ElementViewModel? frontVm = viewModel.Timeline.GetViewModelFor(pairs[i].Front);
                ElementViewModel? backVm = viewModel.Timeline.GetViewModelFor(pairs[i].Back);
                if (frontVm is null || backVm is null) return false;
                fronts[i] = new TrimSegment(frontVm, frontVm.BorderMargin.Value.Left, frontVm.Width.Value, frontVm.Model.Range,
                    ResampleRange: frontVm.RequiresResampledRangePreview(startChanges: false));
                backs[i] = new TrimSegment(backVm, backVm.BorderMargin.Value.Left, backVm.Width.Value, backVm.Model.Range,
                    backVm.FindResampledThumbnailTarget(constraints.BackTargets, trim: true));
            }

            _trimDrag = new TrimDragContext(
                Kind: TrimDragKind.Roll,
                Fronts: fronts,
                Middles: [],
                Backs: backs,
                RollPairs: pairs.ToArray(),
                SlideLanes: [],
                InitialPointerX: position.X,
                ClampDelta: constraints.Clamp);
            return true;
        }

        private bool TryStartSlideDrag(ElementViewModel viewModel, Point position)
        {
            IReadOnlyList<ElementSlideLane>? lanes = TrimGroupCollector.CollectSlideLanes(
                viewModel.Scene, CollectTrimMembers(viewModel));
            if (lanes is null) return false;

            var constraints = ElementResizeService.CreateTrimConstraints(viewModel.Scene,
                lanes.Select(l => new ElementTrimPair(l.Front, l.Back)).ToArray(), viewModel.Timeline.EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig,
                viewModel.Timeline.EditorContext.GetRequiredService<DecoderRegistry>(), lanes.SelectMany(l => l.Middles));
            var fronts = new TrimSegment[lanes.Count];
            var backs = new TrimSegment[lanes.Count];
            var middles = new List<TrimSegment>();
            for (int i = 0; i < lanes.Count; i++)
            {
                ElementViewModel? frontVm = viewModel.Timeline.GetViewModelFor(lanes[i].Front);
                ElementViewModel? backVm = viewModel.Timeline.GetViewModelFor(lanes[i].Back);
                if (frontVm is null || backVm is null) return false;
                fronts[i] = new TrimSegment(frontVm, frontVm.BorderMargin.Value.Left, frontVm.Width.Value, frontVm.Model.Range,
                    ResampleRange: frontVm.RequiresResampledRangePreview(startChanges: false));
                backs[i] = new TrimSegment(backVm, backVm.BorderMargin.Value.Left, backVm.Width.Value, backVm.Model.Range,
                    backVm.FindResampledThumbnailTarget(constraints.BackTargets, trim: true));

                foreach (Element middle in lanes[i].Middles)
                {
                    ElementViewModel? middleVm = viewModel.Timeline.GetViewModelFor(middle);
                    if (middleVm is null) return false;
                    middles.Add(new TrimSegment(middleVm, middleVm.BorderMargin.Value.Left, middleVm.Width.Value, middleVm.Model.Range,
                        ResampleRange: middleVm.RequiresResampledRangePreview(startChanges: true)));
                }
            }

            _trimDrag = new TrimDragContext(
                Kind: TrimDragKind.Slide,
                Fronts: fronts,
                Middles: middles.ToArray(),
                Backs: backs,
                RollPairs: [],
                SlideLanes: lanes.ToArray(),
                InitialPointerX: position.X,
                ClampDelta: constraints.Clamp);
            return true;
        }

        private void OnBorderPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (!_pressed) return;

            e.Handled = true;
            if (AssociatedObject is { } view)
            {
                _lastPosition = e.GetPosition(view);
                _lastAlt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            }

            if (_drag is { } drag)
            {
                drag.Confirm();
                return;
            }

            // Nothing was dragged. The press is what the element's selection makes of it, or a click on the edit point.
            bool isClick = _pressedPoint is not null && _isOnEditPoint && AssociatedObject?._isDoubleClickTaken != true;
            CancelResize();
            if (isClick && AssociatedObject is { ViewModel: { } viewModel }
                && viewModel.Timeline.FindClickedEditPoint(viewModel.Model, _resizeType == AlignmentX.Left, _isOnCut) is { } point)
            {
                viewModel.Timeline.ChooseEditPoint(point, viewModel.Model);
            }
        }

        // Release, capture loss, playback start and detach all keep the resize where it reached.
        private async void ConfirmResize()
        {
            AssociatedObject?.ClearDragFeedback();
            _drag = null;
            _pressed = false;
            ElementResizeContext[] contexts = _resizeContexts;
            _resizeContexts = [];
            _resizeMediaConstraints = null;

            if (AssociatedObject is { ViewModel: { } viewModel } view)
            {
                if (_trimDrag.Kind is not TrimDragKind.None)
                {
                    CommitTrimDrag(view, viewModel);
                    return;
                }

                bool ripple = Ripples(viewModel) && _resizeType is AlignmentX.Right or AlignmentX.Left;
                bool leftEdge = _resizeType == AlignmentX.Left;

                if (contexts.Length == 1)
                {
                    await viewModel.SubmitViewModelChanges(ripple, leftEdge);
                }
                else if (contexts.Length > 1)
                {
                    CommitGroupResize(viewModel, contexts, ripple, leftEdge);
                }
            }
        }

        private void CommitTrimDrag(ElementView view, ElementViewModel viewModel)
        {
            TrimDragContext ctx = _trimDrag;
            _trimDrag = default;

            float scale = viewModel.Timeline.Options.Value.Scale;
            Rational rate = viewModel.Scene.GetFrameRate();
            bool alt = _lastAlt;
            MediaTime delta = view.GetSnappedDragDelta(
                ctx.InitialPointerX, view.SnapTime(_lastPosition.X.PixelToTime(scale), scale, alt).Time, scale, alt, rate);

            RestoreTrimDragVisuals(ctx);

            bool applied = false;
            if (delta != MediaTime.Zero)
            {
                IElementResizeService resizeService = viewModel.Timeline.EditorContext
                    .GetRequiredService<IElementResizeService>();
                applied = ctx.Kind switch
                {
                    TrimDragKind.Roll => resizeService.Roll(viewModel.Scene, ctx.RollPairs, delta),
                    TrimDragKind.Start => resizeService is ElementResizeService service
                                          && service.TrimStart(viewModel.Scene, viewModel.Model, delta),
                    _ => resizeService.Slide(viewModel.Scene, ctx.SlideLanes, delta)
                };
            }

            EndTrimMediaPreviews(ctx, applied, scale);
        }

        private static void EndTrimMediaPreviews(TrimDragContext ctx, bool committed, float scale)
        {
            foreach (TrimSegment front in ctx.Fronts)
            {
                front.ViewModel.EndResizeMediaPreview(front.InitialRange.Start, front.InitialRange.End);
            }

            foreach (TrimSegment middle in ctx.Middles)
            {
                if (!middle.ResampleRange) continue;
                MediaTime startDelta = middle.ViewModel.Model.Start.Value - middle.InitialRange.Start;
                middle.ViewModel.EndMediaPreview(committed,
                    appliedMapping: new ElementViewModel.MediaPreviewMapping(MediaTime.Zero, startDelta));
            }

            foreach (TrimSegment back in ctx.Backs)
            {
                MediaTime startDelta = back.ViewModel.Model.Start.Value - back.InitialRange.Start;
                double? finalOffsetX = committed ? -startDelta.TimeToPixel(scale) : null;
                ElementViewModel.MediaPreviewMapping? mapping = back.ResampleTarget is { } target
                    ? new(target.Offset.Value - target.InitialOffset, startDelta, -startDelta)
                    : null;
                back.ViewModel.EndMediaPreview(committed, finalOffsetX, mapping);
            }
        }

        private static MediaTime RoundResizeEdge(ElementResizeContext ctx, bool leftEdge, float scale, Rational rate)
        {
            double edge = ctx.ViewModel.BorderMargin.Value.Left + (leftEdge ? 0 : ctx.ViewModel.Width.Value);
            return edge.PixelToTime(scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        }

        private static MediaTime? GetSharedResizeEdge(ElementResizeContext[] contexts, bool leftEdge, float scale, Rational rate)
            => contexts.Any(ctx => ctx.MediaConstraints?.HasSharedClock == true)
                ? RoundResizeEdge(contexts[0], leftEdge, scale, rate)
                : null;

        private static TimeRange GetGroupResizeRange(ElementResizeContext ctx, bool leftEdge, float scale, Rational rate, MediaTime? sharedEdge)
        {
            // Round the moving edge once so clips with sub-frame starts keep their shared edge.
            MediaTime edge = sharedEdge ?? RoundResizeEdge(ctx, leftEdge, scale, rate);
            return TrimGroupCollector.GetResizeRange(ctx.RecordedStartTime, ctx.RecordedEndTime, edge, leftEdge);
        }

        private static ElementResizeRequest[] GetResizeRequests(ElementResizeContext[] contexts, bool ripple, bool leftEdge,
            float scale, Rational rate, bool addHeaders)
        {
            if (contexts.Length == 1)
                return [contexts[0].ViewModel.GetResizeRequest(ripple, leftEdge, scale, rate, addHeaders)];

            MediaTime? sharedEdge = GetSharedResizeEdge(contexts, leftEdge, scale, rate);
            var requests = new ElementResizeRequest[contexts.Length];
            for (int i = 0; i < contexts.Length; i++)
            {
                ElementResizeContext ctx = contexts[i];
                TimeRange range = GetGroupResizeRange(ctx, leftEdge, scale, rate, sharedEdge);
                int zindex = ctx.ViewModel.GetShownLayer(addHeaders);
                requests[i] = new ElementResizeRequest(ctx.ViewModel.Model, range.Start, range.Duration, zindex);
            }
            return requests;
        }

        private static void CommitGroupResize(ElementViewModel viewModel, ElementResizeContext[] contexts, bool ripple, bool leftEdge)
        {
            var animations = contexts
                .Select(x => (ViewModel: x.ViewModel, Context: x.ViewModel.PrepareAnimation()))
                .ToArray();

            float scale = viewModel.Timeline.Options.Value.Scale;
            Rational rate = viewModel.Scene.GetFrameRate();

            ElementResizeRequest[] requests = GetResizeRequests(contexts, ripple, leftEdge, scale, rate, addHeaders: true);

            viewModel.Timeline.EditorContext
                .GetRequiredService<IElementResizeService>()
                .Resize(viewModel.Scene, requests, ripple);

            foreach (ElementResizeContext ctx in contexts)
            {
                ctx.ViewModel.EndResizeMediaPreview(ctx.RecordedStartTime, ctx.RecordedEndTime);
            }

            _ = AnimateToModelAsync(
                animations,
                ex => s_logger.LogWarning(ex, "Animation failed after a group resize; snapping visuals to model."));
        }

        private static void RestoreTrimDragVisuals(TrimDragContext ctx)
        {
            foreach (TrimSegment front in ctx.Fronts)
            {
                front.ViewModel.Width.Value = front.InitialWidth;
            }

            foreach (TrimSegment middle in ctx.Middles)
            {
                middle.ViewModel.BorderMargin.Value = new Thickness(middle.InitialLeft, 0, 0, 0);
                middle.ViewModel.Width.Value = middle.InitialWidth;
            }

            foreach (TrimSegment back in ctx.Backs)
            {
                back.ViewModel.BorderMargin.Value = new Thickness(back.InitialLeft, 0, 0, 0);
                back.ViewModel.Width.Value = back.InitialWidth;
            }
        }

        private void OnBorderPointerMoved(object? sender, PointerEventArgs e) => LocateEdge(e);

        // Also at a press, since a key can have moved the edge away from a pointer that stayed.
        private void LocateEdge(PointerEventArgs e)
        {
            if (AssociatedObject is { border: { } border, ViewModel: { } viewModel } view)
            {
                if (viewModel.Timeline.IsRazorMode.Value)
                {
                    view.Cursor = Cursors.Cross;
                    LeaveEdge(viewModel);
                    return;
                }

                if (!viewModel.IsEditable.Value)
                {
                    view.Cursor = null;
                    LeaveEdge(viewModel);
                    return;
                }

                if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Alt))
                {
                    view.Cursor = null;
                    LeaveEdge(viewModel);
                }
                else if (!_pressed)
                {
                    float scale = viewModel.Timeline.Options.Value.Scale;
                    double minWidth = SceneTimeRangeService.GetFrameDuration(viewModel.Scene).TimeToPixel(scale);

                    Point point = e.GetPosition(border);
                    double horizon = point.X;

                    double handleWidth = HandleWidth;
                    if (border.Width <= minWidth)
                    {
                        handleWidth = minWidth / 2;
                    }

                    // On a narrow element the nearer edge takes the pointer.
                    handleWidth = Math.Min(handleWidth, border.Bounds.Width / 2);
                    if (horizon < handleWidth)
                    {
                        view.Cursor = Cursors.SizeWestEast;
                        _resizeType = AlignmentX.Left;
                    }
                    else if (horizon > border.Bounds.Width - handleWidth)
                    {
                        view.Cursor = Cursors.SizeWestEast;
                        _resizeType = AlignmentX.Right;
                    }
                    else
                    {
                        view.Cursor = null;
                        _resizeType = AlignmentX.Center;
                    }

                    double fromEdge = _resizeType == AlignmentX.Left ? horizon : border.Bounds.Width - horizon;
                    double quarter = border.Bounds.Width / 4;
                    _isOnEditPoint = _resizeType != AlignmentX.Center && fromEdge < Math.Min(handleWidth, quarter);
                    _isOnCut = _resizeType != AlignmentX.Center
                        && (viewModel.Timeline.IsRollMode.Value || fromEdge < Math.Min(CutWidth, quarter))
                        && !viewModel.Timeline.IsSlipMode.Value
                        && EditPoint.Find(viewModel.Scene, viewModel.Model, _resizeType == AlignmentX.Left, isCut: true) is not null;
                    // The Roll tool takes only cuts.
                    if (viewModel.Timeline.IsRollMode.Value) _isOnEditPoint &= _isOnCut;
                    UpdateHoveredPoint(viewModel);
                }
            }
        }

        private void LeaveEdge(ElementViewModel viewModel)
        {
            _resizeType = AlignmentX.Center;
            _isOnEditPoint = _isOnCut = false;
            viewModel.Timeline.HoveredEditPoint.Value = null;
        }
    }
}
