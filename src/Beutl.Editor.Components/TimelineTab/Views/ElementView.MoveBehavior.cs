using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Immutable;
using Avalonia.Xaml.Interactivity;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.JsonConverters;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView
{
    private sealed class _MoveBehavior : Behavior<ElementView>
    {
        private readonly record struct SlipPreviewEntry(
            ElementViewModel ViewModel,
            SlippableMedia.Target? ResampleTarget
        );

        private bool _pressed;
        private bool _dragPassedThreshold;
        private bool _duplicateMode;
        private bool _isSlipDrag;
        private Element[] _slipTargets = [];
        private SlipPreviewEntry[] _slipPreviewElements = [];
        private List<SlippableMedia.Target> _slipMediaTargets = [];
        private SlippableMedia.Target? _slipReadoutTarget;
        private readonly List<Control> _ghosts = [];
        private IReadOnlyList<ElementViewModel> _relatedElements = [];
        private Point _start;
        private Point _pressViewPosition;
        private Point _lastPosition;
        private bool _lastAlt;
        private DragSession? _drag;

        protected override void OnAttached()
        {
            base.OnAttached();
            if (AssociatedObject == null)
                return;

            AssociatedObject.AddHandler(PointerMovedEvent, OnPointerMoved);
            AssociatedObject.border.AddHandler(PointerPressedEvent, OnBorderPointerPressed);
            AssociatedObject.border.AddHandler(PointerReleasedEvent, OnBorderPointerReleased);
            AssociatedObject.border.AddHandler(PointerCaptureLostEvent, OnBorderPointerCaptureLost);
        }

        protected override void OnDetaching()
        {
            base.OnDetaching();
            if (AssociatedObject == null)
                return;

            _drag?.Confirm();
            if (AssociatedObject._timeline is { } timeline)
                RemoveGhosts(timeline);
            _relatedElements = [];

            AssociatedObject.RemoveHandler(PointerMovedEvent, OnPointerMoved);
            AssociatedObject.border.RemoveHandler(PointerPressedEvent, OnBorderPointerPressed);
            AssociatedObject.border.RemoveHandler(PointerReleasedEvent, OnBorderPointerReleased);
            AssociatedObject.border.RemoveHandler(PointerCaptureLostEvent, OnBorderPointerCaptureLost);
        }

        // A drag in progress confirms through its DragSession; a press that never moved has nothing to keep.
        private void OnBorderPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (_pressed && _drag is null)
                CancelDrag();
        }

        // Escape, Undo and a press that never moved restore the clips and any slip thumbnail previews.
        private void CancelDrag()
        {
            _drag = null;
            _pressed = false;
            _dragPassedThreshold = false;
            _isSlipDrag = false;
            _duplicateMode = false;
            EndGroupDrag();
            _slipTargets = [];
            SlipPreviewEntry[] slipPreviewElements = _slipPreviewElements;
            _slipPreviewElements = [];
            _slipMediaTargets = [];
            _slipReadoutTarget = null;
            foreach (SlipPreviewEntry entry in slipPreviewElements)
            {
                entry.ViewModel.EndMediaPreview(committed: false);
            }
            IReadOnlyList<ElementViewModel> relatedElements = _relatedElements;
            _relatedElements = [];
            SetDragged(relatedElements, false);
            if (AssociatedObject?._timeline is { } timeline)
                RemoveGhosts(timeline);
            ForceRestoreVisualToModel(relatedElements);
            if (AssociatedObject is { ViewModel: { } viewModel })
            {
                // Selection modifiers can leave the pressed clip out of the participant list.
                if (!relatedElements.Contains(viewModel))
                    ForceRestoreVisualToModel([viewModel]);
            }
            AssociatedObject?.ClearDragFeedback();
        }

        // The first move opens the DragSession; null means another gesture holds history.
        private bool EnsureDrag(ElementView view, ElementViewModel viewModel)
        {
            if (_drag != null)
                return true;

            _drag = DragSession.Begin(
                viewModel.Timeline.EditorContext,
                view.border,
                CommandNames.MoveElement,
                ConfirmDrag,
                CancelDrag
            );
            if (_drag is not null)
            {
                if (_isSlipDrag)
                    PrepareSlipPreview(viewModel, _slipTargets);
                else
                    SetDragged(_relatedElements, true);
                return true;
            }

            CancelDrag();
            return false;
        }

        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            if (AssociatedObject is { ViewModel: { } viewModel, _timeline: { } timeline } view && _pressed)
            {
                Point point = e.GetPosition(view);
                if (!_dragPassedThreshold)
                {
                    // A press that moves far enough is a drag. Below that the press stays a click, so a click that was meant
                    // to select does not nudge the clip, and a click on a selected clip can collapse the selection on release.
                    if (!TimelineHelper.IsBeyondDragThreshold(_pressViewPosition, point))
                    {
                        return;
                    }

                    _dragPassedThreshold = true;
                }

                if (!EnsureDrag(view, viewModel))
                    return;

                _lastPosition = point;
                _lastAlt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
                float scale = viewModel.Timeline.Options.Value.Scale;
                MediaTime pointerFrame = point.X.PixelToTime(scale);

                if (_isSlipDrag)
                {
                    SnapResult slipSnap = view.SnapTime(pointerFrame, scale, _lastAlt);
                    MediaTime requestedDelta = view.GetSnappedDragDelta(
                        _start.X,
                        slipSnap.Time,
                        scale,
                        _lastAlt,
                        viewModel.Timeline.FrameRate.Value
                    );
                    var slipPlan = ElementSlipService.PlanSlip(_slipMediaTargets, requestedDelta);
                    MediaTime previewDelta = slipPlan?.Delta ?? MediaTime.Zero;
                    double offsetX = -previewDelta.TimeToPixel(scale);
                    foreach (SlipPreviewEntry entry in _slipPreviewElements)
                    {
                        ElementViewModel.MediaPreviewMapping? mapping = entry.ResampleTarget is { } target
                            ? new(slipPlan?.Changes.GetValueOrDefault(target.Offset) ?? MediaTime.Zero)
                            : null;
                        entry.ViewModel.UpdateMediaPreview(offsetX, mapping);
                    }

                    view.UpdateSnapFeedback(
                        slipSnap.DidSnap && previewDelta == requestedDelta ? slipSnap.Time : null,
                        scale,
                        e.Timestamp
                    );
                    string offset = _slipReadoutTarget is { } source
                        ? view.FormatDragTime(
                            source.InitialOffset
                                + (slipPlan?.Changes.GetValueOrDefault(source.Offset) ?? MediaTime.Zero)
                        )
                        : "—";
                    view.ShowDragReadout(e, previewDelta, string.Format(Strings.TimelineDrag_MediaOffset, offset));
                    e.Handled = true;
                    return;
                }

                Rational rate = viewModel.Scene.GetFrameRate();
                // Snap the clip's start after removing the grab offset and rounding to the commit frame grid.
                MediaTime newStart = (pointerFrame - _start.X.PixelToTime(scale)).RoundToFrame(
                    rate,
                    MidpointRounding.AwayFromZero
                );

                if (newStart < MediaTime.Zero)
                    newStart = MediaTime.Zero;
                // A duplicate leaves the originals where they are, so their edges still count.
                SnapResult snap = view.SnapTime(
                    newStart,
                    scale,
                    _lastAlt,
                    moving: _duplicateMode ? null : _relatedElements
                );
                newStart = snap.Time;

                var newTop = Math.Max(e.GetPosition(timeline.TimelinePanel).Y - _start.Y, 0);
                var newLeft = newStart.TimeToPixel(scale);
                var deltaTop = newTop - viewModel.Margin.Value.Top;
                var deltaLeft = newLeft - viewModel.BorderMargin.Value.Left;

                viewModel.Margin.Value = new(0, newTop, 0, 0);
                viewModel.BorderMargin.Value = new Thickness(newLeft, 0, 0, 0);

                foreach (ElementViewModel item in _relatedElements)
                {
                    if (item == viewModel)
                        continue;
                    item.Margin.Value = new(0, item.Margin.Value.Top + deltaTop, 0, 0);
                    item.BorderMargin.Value = new(item.BorderMargin.Value.Left + deltaLeft, 0, 0, 0);
                }

                view.UpdateSnapFeedback(snap.DidSnap ? snap.Time : null, scale, e.Timestamp);
                if (!_duplicateMode && _relatedElements.Count > 0)
                {
                    ShowMoveReadout(view, viewModel, e, scale, rate);
                }

                if (_duplicateMode && _ghosts.Count == 0)
                {
                    MediaTime minFrame = SceneTimeRangeService.GetFrameDuration(viewModel.Scene);
                    MediaTime modelStart = viewModel
                        .BorderMargin.Value.Left.PixelToTime(scale)
                        .RoundToFrame(rate, MidpointRounding.AwayFromZero);
                    // A start within a tick of a frame, as one written by hand can be, counts from that frame.
                    MediaTime deltaStart =
                        modelStart - MediaTimeJsonConverter.SnapToFrame(viewModel.Model.Start.Value, rate);
                    int modelIndex = viewModel.GetShownLayer();
                    int deltaIndex = modelIndex - viewModel.Model.ZIndex.Value;
                    if (Math.Abs(deltaStart.Flicks) >= minFrame.Flicks || deltaIndex != 0)
                    {
                        SpawnGhostsForRelatedElements(_relatedElements, timeline);
                    }
                }

                e.Handled = true;
            }
        }

        // What shows beside the bar of a folded group stays as it is when the bar is dragged.
        private static void SetDragged(IReadOnlyList<ElementViewModel> elements, bool dragged)
        {
            foreach (ElementViewModel element in elements)
                element.IsDragged.Value = dragged && !elements.Any(other => other.Model == element.Tail.Value?.Group);
        }

        private void EndGroupDrag() => (AssociatedObject?.DataContext as ElementViewModel)?.Timeline.EndGroupDrag();

        private void ShowMoveReadout(
            ElementView view,
            ElementViewModel viewModel,
            PointerEventArgs e,
            float scale,
            Rational rate
        )
        {
            Element anchor = _relatedElements.Contains(viewModel) ? viewModel.Model : _relatedElements[0].Model;
            ElementResizeRequest request = viewModel.GetResizeRequest(
                ripple: false,
                leftEdge: false,
                scale,
                rate,
                addHeaders: false
            );
            int deltaLayer = request.ZIndex - viewModel.Model.ZIndex.Value;
            MediaTime resultStart = anchor.Start.Value;
            int resultLayer = anchor.ZIndex.Value;
            Element[] elements = [.. _relatedElements.Select(item => item.Model)];
            Element? target =
                anchor == viewModel.Model
                    ? viewModel.Timeline.FindGroupWithRoom(elements, anchor, request.NewStart, request.ZIndex)?.Group
                    : null;
            if (target is not null)
            {
                resultStart = request.NewStart;
                resultLayer = request.ZIndex;
            }
            else if (_relatedElements.Count == 1 && anchor == viewModel.Model)
            {
                if (!IsPlaceLocked(viewModel, request, out var placement) && placement is { } place)
                {
                    resultStart = place.Range.Start;
                    resultLayer = place.Layer;
                }
            }
            else
            {
                (resultStart, resultLayer) = ElementMoveService.PreviewMove(
                    viewModel.Scene,
                    elements,
                    anchor,
                    request.NewStart - viewModel.Model.Start.Value,
                    deltaLayer
                );
            }

            viewModel.Timeline.DragGroups(
                elements,
                anchor,
                resultStart - anchor.Start.Value,
                resultLayer - anchor.ZIndex.Value,
                target,
                request.NewStart - viewModel.Model.Start.Value
            );

            string? layerName = viewModel.Timeline.LayerHeaders.ElementAtOrDefault(resultLayer)?.Name.Value;
            view.ShowDragReadout(
                e,
                resultStart - anchor.Start.Value,
                string.Format(
                    Strings.TimelineDrag_StartLayer,
                    view.FormatDragTime(resultStart),
                    string.IsNullOrWhiteSpace(layerName) ? resultLayer.ToString() : layerName
                )
            );
        }

        // Whether the one dragged element cannot go there, or not where it is fitted in beside what is in the way.
        private static bool IsPlaceLocked(
            ElementViewModel viewModel,
            ElementResizeRequest request,
            out (TimeRange Range, int Layer)? placement
        )
        {
            placement = null;
            Scene scene = viewModel.Scene;
            if (
                scene.IsPlaceLocked(request.Element, request.ZIndex, new TimeRange(request.NewStart, request.NewLength))
            )
                return true;
            if (viewModel.Timeline.EditorContext.GetService<IElementResizeService>() is not ElementResizeService resize)
                return false;

            var fitted = resize.PreviewResize(scene, [request], ripple: false, request.Element);
            placement = fitted;
            return scene.IsPlaceLocked(request.Element, fitted.Layer, fitted.Range);
        }

        private void OnBorderPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (TimelineHelper.IsTouchOrPen(e))
            {
                return;
            }

            if (AssociatedObject is { _timeline: { } timeline, border: { }, ViewModel: { } viewModel } view)
            {
                if (viewModel.Timeline.IsRazorMode.Value)
                {
                    return;
                }

                if (!viewModel.IsEditable.Value)
                {
                    return;
                }

                PointerPoint point = e.GetCurrentPoint(view.border);
                if (!point.Properties.IsLeftButtonPressed)
                {
                    return;
                }

                // Slip shifts the media window, not clip geometry, so it starts anywhere on the clip
                // — including the resize edge, where a plain resize would otherwise take over.
                // Selection-modifier clicks (Ctrl/Shift) belong to _SelectBehavior and must not
                // start a slip; Alt stays allowed as the snap-disable modifier, like other drags.
                if (viewModel.Timeline.IsSlipMode.Value)
                {
                    if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Alt))
                    {
                        return;
                    }

                    _pressed = true;
                    _dragPassedThreshold = false;
                    _isSlipDrag = true;
                    _slipTargets = CollectTrimMembers(viewModel);
                    _start = _lastPosition = e.GetPosition(view);
                    _pressViewPosition = _start;
                    _lastAlt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
                    // PointerCaptureLost routes Direct, so move the capture to the border.
                    e.Pointer.Capture(view.border);
                    e.Handled = true;
                    return;
                }

                if (view.Cursor == Cursors.Arrow || view.Cursor == null)
                {
                    if (viewModel.Timeline.IsRollMode.Value || viewModel.Timeline.IsSlideMode.Value)
                    {
                        e.Handled = true;
                        return;
                    }

                    _pressed = true;
                    _dragPassedThreshold = false;
                    _isSlipDrag = false;
                    _slipTargets = [];
                    _duplicateMode = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
                    _relatedElements = viewModel
                        .GetGroupOrSelectedElements()
                        .Where(el => el.IsEditable.Value)
                        .ToArray();
                    // Defensive: clear any ghosts orphaned by a prior Released early-return.
                    RemoveGhosts(timeline);
                    _start = point.Position;
                    _pressViewPosition = e.GetPosition(view);
                    e.Handled = true;
                }
            }
        }

        private void PrepareSlipPreview(ElementViewModel viewModel, Element[] targets)
        {
            Scene scene = viewModel.Scene;
            DecoderRegistry decoders = viewModel.Timeline.EditorContext.GetRequiredService<DecoderRegistry>();
            var seen = new HashSet<Element>();
            var mediaTargets = new List<SlippableMedia.Target>();
            var previewElements = new List<SlipPreviewEntry>();
            foreach (Element element in targets)
            {
                if (!seen.Add(element))
                    continue;
                if (!scene.Children.Contains(element))
                    continue;
                if (scene.IsElementLocked(element))
                    continue;

                List<SlippableMedia.Target> collected = SlippableMedia.Collect(element, decoders);
                if (collected.Count == 0)
                    continue;

                mediaTargets.AddRange(collected);
                if (element == viewModel.Model)
                    _slipReadoutTarget = collected[0];
                if (viewModel.Timeline.GetViewModelFor(element) is { } vm)
                {
                    previewElements.Add(
                        new SlipPreviewEntry(vm, vm.FindResampledThumbnailTarget(collected, trim: false))
                    );
                }
            }

            _slipMediaTargets = mediaTargets;
            _slipReadoutTarget ??= mediaTargets.FirstOrDefault();
            _slipPreviewElements = [.. previewElements];
        }

        private void CommitSlipDrag(ElementView view, ElementViewModel viewModel)
        {
            Element[] targets = _slipTargets;
            SlipPreviewEntry[] previewElements = _slipPreviewElements;
            List<SlippableMedia.Target> mediaTargets = _slipMediaTargets;
            _slipTargets = [];
            _slipPreviewElements = [];
            _slipMediaTargets = [];
            _slipReadoutTarget = null;

            float scale = viewModel.Timeline.Options.Value.Scale;
            Rational rate = viewModel.Scene.GetFrameRate();
            MediaTime snapTime = view.SnapTime(_lastPosition.X.PixelToTime(scale), scale, _lastAlt).Time;
            MediaTime delta = view.GetSnappedDragDelta(_start.X, snapTime, scale, _lastAlt, rate);
            MediaTime effectiveDelta = ElementSlipService.PlanSlip(mediaTargets, delta)?.Delta ?? MediaTime.Zero;
            bool applied = false;
            if (delta != MediaTime.Zero && targets.Length > 0)
            {
                applied = viewModel
                    .Timeline.EditorContext.GetRequiredService<IElementSlipService>()
                    .Slip(viewModel.Scene, targets, delta);
            }

            double? translatedOffsetX = applied ? -effectiveDelta.TimeToPixel(scale) : null;
            foreach (SlipPreviewEntry entry in previewElements)
            {
                ElementViewModel.MediaPreviewMapping? mapping = entry.ResampleTarget is { } target
                    ? new(target.Offset.Value - target.InitialOffset)
                    : null;
                entry.ViewModel.EndMediaPreview(applied, translatedOffsetX, mapping);
            }
        }

        private void OnBorderPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (!_pressed)
                return;

            e.Handled = true;
            if (AssociatedObject is { } view)
            {
                _lastPosition = e.GetPosition(view);
                _lastAlt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            }

            // The selection behavior handles a click on this release; it is not an edit. CancelDrag also
            // clears a slip press that never moved, so the next drag does not slip by mistake.
            if (!_dragPassedThreshold)
            {
                CancelDrag();
                return;
            }

            if (_drag is { } drag)
                drag.Confirm();
            else
                ConfirmDrag();
        }

        // Release, capture loss, playback start and detach all keep the drag where it reached.
        private async void ConfirmDrag()
        {
            AssociatedObject?.ClearDragFeedback();
            EndGroupDrag();
            _drag = null;
            _pressed = false;
            _dragPassedThreshold = false;
            bool duplicate = _duplicateMode;
            bool ghostShown = _ghosts.Count > 0;
            _duplicateMode = false;
            IReadOnlyList<ElementViewModel> relatedElements = _relatedElements;
            _relatedElements = [];
            SetDragged(relatedElements, false);

            if (AssociatedObject is not { ViewModel: { } viewModel, _timeline: { } timeline } view)
                return;

            RemoveGhosts(timeline);

            if (_isSlipDrag)
            {
                _isSlipDrag = false;
                CommitSlipDrag(view, viewModel);
                return;
            }

            var elems = relatedElements.Select(x => x.Model).ToArray();

            float scale = viewModel.Timeline.Options.Value.Scale;
            Rational rate = viewModel.Scene.GetFrameRate();
            MediaTime newStart = viewModel
                .BorderMargin.Value.Left.PixelToTime(scale)
                .RoundToFrame(rate, MidpointRounding.AwayFromZero);
            MediaTime deltaStart = newStart - viewModel.Model.Start.Value;
            int newIndex = viewModel.GetShownLayer();
            int deltaIndex = newIndex - viewModel.Model.ZIndex.Value;
            // Selection modifiers can leave the pressed clip out of the participant list; it stays where it was.
            bool pressedMoves = relatedElements.Contains(viewModel);
            if (!pressedMoves)
                ForceRestoreVisualToModel([viewModel]);

            if (duplicate && !ghostShown)
            {
                // PointerMoved may have shifted the visual already; snap it back.
                s_logger.LogDebug(
                    "Alt+drag duplicate cancelled below threshold (deltaStart={DeltaStart}, deltaIndex={DeltaIndex}).",
                    deltaStart,
                    deltaIndex
                );
                ForceRestoreVisualToModel(relatedElements);
                return;
            }

            if (
                !duplicate
                && pressedMoves
                && viewModel.Timeline.FindGroupWithRoom(elems, viewModel.Model, newStart, newIndex) is { } place
            )
            {
                await PutIntoGroupAsync(viewModel, relatedElements, elems, place.Group, place.Row, deltaStart);
                return;
            }

            if (!duplicate && elems.Length == 1 && pressedMoves)
            {
                // IElementResizeService.Resize does not check the locks of the destination, so check them here.
                if (
                    IsPlaceLocked(
                        viewModel,
                        viewModel.GetResizeRequest(ripple: false, leftEdge: false, scale, rate, addHeaders: true),
                        out _
                    )
                )
                {
                    ForceRestoreVisualToModel(relatedElements);
                    return;
                }

                await viewModel.SubmitViewModelChanges();
                return;
            }

            if (elems.Length == 0)
                return;

            await CommitGroupMoveAsync(viewModel, relatedElements, elems, duplicate, deltaStart, deltaIndex);
        }

        // What is dropped on the bar of a folded group, or on a row of a group that is taken at that time.
        private static async Task PutIntoGroupAsync(
            ElementViewModel viewModel,
            IReadOnlyList<ElementViewModel> relatedElements,
            Element[] elements,
            Element group,
            int? row,
            MediaTime deltaStart
        )
        {
            var animations = relatedElements.Select(x => (ViewModel: x, Context: x.PrepareAnimation())).ToArray();
            if (
                !viewModel
                    .Timeline.EditorContext.GetRequiredService<IElementGroupService>()
                    .PutInto(viewModel.Scene, group, elements, deltaStart, row)
            )
            {
                ForceRestoreVisualToModel(relatedElements);
                return;
            }

            await AnimateToModelAsync(animations, ex =>
                s_logger.LogWarning(
                    ex,
                    "Animation failed after an element went into a group; snapping visuals to model."
                )
            );
        }

        private static async Task CommitGroupMoveAsync(
            ElementViewModel viewModel,
            IReadOnlyList<ElementViewModel> relatedElements,
            Element[] elems,
            bool duplicate,
            MediaTime deltaStart,
            int deltaIndex
        )
        {
            var animations = relatedElements.Select(x => (ViewModel: x, Context: x.PrepareAnimation())).ToArray();

            IElementMoveService moveService =
                viewModel.Timeline.EditorContext.GetRequiredService<IElementMoveService>();
            ElementMoveOutcome outcome;
            try
            {
                outcome = duplicate
                    ? moveService.DuplicateOrMove(viewModel.Scene, elems, deltaStart, deltaIndex)
                    : moveService.Move(viewModel.Scene, elems, deltaStart, deltaIndex);
            }
            catch (Exception ex)
            {
                ForceRestoreVisualToModel(relatedElements);
                s_logger.LogError(ex, "Element move/duplicate failed.");
                viewModel
                    .Timeline.EditorContext.GetRequiredService<INotificationService>()
                    .ShowError(Strings.Duplicate_Failed, Strings.Duplicate_FallbackFailed);
                return;
            }

            switch (outcome)
            {
                case ElementMoveOutcome.DuplicateOverlapsSource:
                    ForceRestoreVisualToModel(relatedElements);
                    return;
                case ElementMoveOutcome.FellBackToMove:
                    viewModel
                        .Timeline.EditorContext.GetRequiredService<INotificationService>()
                        .ShowWarning(Strings.Duplicate_Failed, Strings.Duplicate_FallbackToMove);
                    break;
                case ElementMoveOutcome.None:
                    // Zero net delta (sub-frame drag), but OnPointerMoved already shifted
                    // Margin/BorderMargin; snap visuals back so clips aren't left offset.
                    ForceRestoreVisualToModel(relatedElements);
                    return;
            }

            await AnimateToModelAsync(animations, ex =>
                s_logger.LogWarning(ex, "Animation failed after duplicate/move; snapping visuals to model.")
            );
        }

        private void SpawnGhostsForRelatedElements(IReadOnlyList<ElementViewModel> related, TimelineTabView timeline)
        {
            foreach (ElementViewModel vm in related.Where(vm => !vm.IsFoldedAway.Value))
            {
                float scale = vm.Timeline.Options.Value.Scale;
                double left = vm.Model.Start.Value.TimeToPixel(scale);
                double width = vm.Model.Length.Value.TimeToPixel(scale);
                foreach ((double start, double end) in vm.Tail.Value?.Parts ?? [(0, 1)])
                {
                    var ghost = new Border
                    {
                        Background = new ImmutableSolidColorBrush(vm.Color.Value),
                        Opacity = 0.4,
                        Width = (end - start) * width,
                        Height = vm.GetHeight(),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(left + (start * width), vm.GetTop(), 0, 0),
                        IsHitTestVisible = false,
                    };
                    timeline.TimelinePanel.Children.Add(ghost);
                    _ghosts.Add(ghost);
                }
            }
        }

        private void RemoveGhosts(TimelineTabView timeline)
        {
            if (_ghosts.Count == 0)
                return;
            foreach (Control ghost in _ghosts)
            {
                timeline.TimelinePanel.Children.Remove(ghost);
            }
            _ghosts.Clear();
        }
    }
}
