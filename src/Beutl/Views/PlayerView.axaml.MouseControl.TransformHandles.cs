using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Utilities;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;
using AvaPoint = Avalonia.Point;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;

namespace Beutl.Views;

public partial class PlayerView
{
    private sealed partial class MouseControlTransformHandles : IEditingInteraction
    {
        // Drag lifecycle: Press → (first OnMoved → Ensure) → Move* → Release.
        // _ensured == null means Press fired but no mouse movement yet — Ensure (which mutates the
        // document) is deferred to the first OnMoved so a bare click leaves the Transform alone.
        // PressTransform anchors detection of undo/redo replacing the Transform before that first move.
        private sealed record PressState(
            Drawable Drawable,
            Element? Element,
            PlayerViewportTransform Viewport,
            BtlRect LocalBounds,
            BtlMatrix StartUserMatrix,
            BtlMatrix InvStartUserMatrix,
            BtlPoint PivotLocal,
            AvaPoint PivotImage,
            AvaPoint StartImagePos,
            Transform? PressTransform,
            // Whether StartUserMatrix is the matrix the drawable was drawn with. A body drag only moves the drawable,
            // so it records no pivot.
            bool HasDrawingMatrix);

        private sealed class EnsuredState
        {
            public required TranslateTransform Translate { get; init; }
            public required ScaleTransform Scale { get; init; }
            public required RotationTransform Rotation { get; init; }
            // What a drag of the axis writes; null when its links end nowhere, then the axis stays.
            public IProperty<float>? EditedTransX { get; init; }
            public IProperty<float>? EditedTransY { get; init; }
            public IProperty<float>? EditedScaleX { get; init; }
            public IProperty<float>? EditedScaleY { get; init; }
            public IProperty<float>? EditedRotation { get; init; }
            // Identifier used to detect undo/redo replacement via reference equality with drawable.Transform.Value.
            public required TransformGroup Group { get; init; }
            // null = non-invertible (HandleTranslate will abort).
            public BtlMatrix? InvPostMatrixOfT { get; init; }
            // Takes the group's output into the frame: the pivot's offset back, the alignment and anything above
            // the drawable. null when the press-time matrix cannot be split there (a singular group). A body drag
            // records no pivot, so only the linear part holds for it, which is all a move goes through.
            public BtlMatrix? AfterGroup { get; init; }
            public required BtlMatrix RotationMatrix { get; init; }
            public required float StartTransX { get; init; }
            public required float StartTransY { get; init; }
            public required float StartScaleX { get; init; }
            public required float StartScaleY { get; init; }
            public required float StartRotation { get; init; }
            public KeyFrameState<float>? KfTransX { get; init; }
            public KeyFrameState<float>? KfTransY { get; init; }
            public KeyFrameState<float>? KfScaleX { get; init; }
            public KeyFrameState<float>? KfScaleY { get; init; }
            public KeyFrameState<float>? KfRotation { get; init; }
            public required (float prev, float next) KfStartTransX { get; init; }
            public required (float prev, float next) KfStartTransY { get; init; }
            public required (float prev, float next) KfStartScaleX { get; init; }
            public required (float prev, float next) KfStartScaleY { get; init; }
            public required (float prev, float next) KfStartRotation { get; init; }
        }

        private readonly ILogger _logger = Log.CreateLogger<MouseControlTransformHandles>();

        private PressState? _press;
        private EnsuredState? _ensured;

        // Avalonia does not auto-release pointer capture on button-up; without ResetSession releasing it
        // explicitly, framePanel would keep stealing pointer events from sibling controls after the drag.
        private IPointer? _capturedPointer;

        private bool _changed;
        private bool _shift;
        private float? _lastRotationSnap;

        // What was pressed, also by a press that starts no drag. Null for what it took out of the selection.
        public Drawable? Drawable { get; private set; }

        public bool IsDragging => _ensured is not null;

        public bool TimedOut { get; private set; }

        public required PlayerView View { get; init; }

        public required PlayerViewModel ViewModel { get; init; }

        public required IEditorClock Clock { get; init; }

        public required IEditorSelection EditorSelection { get; init; }

        public required TransformHandlesOverlay.HandleKind Kind { get; init; }

        public EditViewModel EditViewModel => ViewModel.EditViewModel;

        private MediaTime DisplayedTime => Clock.CurrentTime.Value.RoundToFrame(ViewModel.GetFrameRate(), MidpointRounding.AwayFromZero);

        private Control Image => View.image;

        private KeyFrameState<float>? FindKf(IProperty<float> property, AddedKeyFrames? drag = null)
            => FindKeyFramePair(property, Clock, EditViewModel.Scene, drag);

        private static bool ApplyDelta(KeyFrameState<float>? kf, (float prev, float next) start, float delta)
        {
            if (kf is null) return false;
            // Before the write: an undo leaves this drag running and gives the keyframes back the easings they had.
            kf.Hold();
            if (!KeyFrameDeltaHelper.ApplyDelta(kf.Previous, kf.Next, start.prev, start.next, delta)) return false;
            kf.Easings.FitEasings();
            return true;
        }

        private static (float prev, float next) CaptureStartValues(KeyFrameState<float>? kf, float fallback)
            => KeyFrameDeltaHelper.CaptureStartValues(kf?.Previous, kf?.Next, fallback);

        // Writes to surrounding keyframes when present, otherwise to Value. The two write paths
        // are intentionally mutually exclusive so a single drag does not double-write the same axis.
        private void WriteScalar(
            IProperty<float>? property,
            KeyFrameState<float>? kf,
            (float prev, float next) kfStart,
            float delta,
            float newValue)
        {
            // An expression would hide the edit.
            if (property is null or IExpressionProperty { HasExpression: true }) return;
            if (View.RefusesEdit(property.GetOwnerObject() as IHierarchical)) return;
            if (!ApplyDelta(kf, kfStart, delta))
                property.Value = newValue;
        }

        // Axes that follow the same property change it once, by the larger change: the other axis would take it back.
        private void WriteAxes(
            (IProperty<float>? Property, KeyFrameState<float>? Kf, (float prev, float next) KfStart) x, float deltaX, float newX,
            (IProperty<float>? Property, KeyFrameState<float>? Kf, (float prev, float next) KfStart) y, float deltaY, float newY)
        {
            bool shared = ReferenceEquals(x.Property, y.Property);
            bool prefersX = MathF.Abs(deltaX) >= MathF.Abs(deltaY);
            if (!shared || prefersX) WriteScalar(x.Property, x.Kf, x.KfStart, deltaX, newX);
            if (!shared || !prefersX) WriteScalar(y.Property, y.Kf, y.KfStart, deltaY, newY);
        }

        private void WriteTranslate(EnsuredState ensured, float deltaX, float newX, float deltaY, float newY)
            => WriteAxes(
                (ensured.EditedTransX, ensured.KfTransX, ensured.KfStartTransX), deltaX, newX,
                (ensured.EditedTransY, ensured.KfTransY, ensured.KfStartTransY), deltaY, newY);

        public void OnPressed(PointerPressedEventArgs e)
        {
            if (StopForPlayback())
            {
                e.Handled = true;
                return;
            }

            PointerPoint pp = e.GetCurrentPoint(Image);
            if (!pp.Properties.IsLeftButtonPressed) return;

            // If Shift+click happens before framePanel has focus, no KeyDown fires, so initialize
            // _shift from the modifier state on the pointer event.
            _shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

            // A double click is for what is under the mark in the middle.
            if (Kind == TransformHandlesOverlay.HandleKind.None || (Kind == TransformHandlesOverlay.HandleKind.Center && e.ClickCount == 2))
            {
                OnPressedHitTest(e, pp);
                return;
            }

            // The mark is on the object, as far as its selection goes.
            if (Kind == TransformHandlesOverlay.HandleKind.Center && _shift && View.transformHandlesOverlay.Element is { } marked)
            {
                ToggleSelection(marked, View.transformHandlesOverlay.Drawable!);
                e.Handled = true;
                return;
            }

            _press = CreatePressOnHandles(pp.Position);
            Drawable = _press.Drawable;
            _ensured = null;

            Element? element = _press.Element;
            ViewModel.SelectHere(() => EditorSelection.Select(element));
            View.framePanel.Cursor = TransformHandlesOverlay.GetCursorForHandle(Kind);

            // Capture the pointer so handle drags receive Released even when the cursor leaves
            // framePanel. Without this, releasing outside the control would leave _press dangling
            // and subsequent re-entries would mutate the Transform without a held button.
            e.Pointer.Capture(View.framePanel);
            _capturedPointer = e.Pointer;

            e.Handled = true;
        }

        private void ToggleSelection(Element element, Drawable drawable)
        {
            ViewModel.SelectHere(() => EditorSelection.Toggle(element));
            Drawable = EditorSelection.SelectedElements.Contains(element) ? drawable : null;
        }

        // The object is moved through the matrix that it is drawn with, a transition above it included.
        private static PressState CreatePressOnBody(
            Drawable drawable, Element? element, PlayerViewportTransform viewport, AvaPoint position, BtlMatrix? drawingMatrix)
        {
            BtlMatrix invDrawingMatrix = BtlMatrix.Identity;
            bool hasDrawing = drawingMatrix is { } matrix && matrix.TryInvert(out invDrawingMatrix);
            return new PressState(
                Drawable: drawable,
                Element: element,
                Viewport: viewport,
                LocalBounds: default,
                StartUserMatrix: hasDrawing ? drawingMatrix!.Value : BtlMatrix.Identity,
                InvStartUserMatrix: invDrawingMatrix,
                PivotLocal: default,
                PivotImage: default,
                StartImagePos: position,
                PressTransform: drawable.Transform.Value,
                HasDrawingMatrix: hasDrawing);
        }

        // HitTest returns a handle only while the overlay has a shape, so its state is valid here.
        private PressState CreatePressOnHandles(AvaPoint position)
        {
            TransformHandlesOverlay overlay = View.transformHandlesOverlay;
            Drawable drawable = overlay.Drawable!;
            BtlMatrix startUserMatrix = overlay.UserMatrix;
            startUserMatrix.TryInvert(out BtlMatrix invStartUserMatrix);
            return new PressState(
                Drawable: drawable,
                Element: overlay.Element,
                Viewport: overlay.Viewport!,
                LocalBounds: overlay.LocalBounds,
                StartUserMatrix: startUserMatrix,
                InvStartUserMatrix: invStartUserMatrix,
                PivotLocal: overlay.PivotLocal,
                PivotImage: overlay.PivotImage,
                StartImagePos: position,
                PressTransform: drawable.Transform.Value,
                HasDrawingMatrix: true);
        }

        // Kind == None path: resolve the drawable via renderer hit-test instead of consuming a handle.
        private void OnPressedHitTest(PointerPressedEventArgs e, PointerPoint pp)
        {
            Scene scene = EditViewModel.Scene;
            AvaPoint imagePos = pp.Position;
            if (View.ViewportTransform is not { } viewport)
            {
                // Click arrived before framePanel laid out the image (layout race) — swallow it.
                _logger.LogDebug(
                    "OnPressedHitTest: invalid viewport (imageBounds={ImageBounds}, frameSize={FrameSize}), swallowing click.",
                    Image.Bounds.Size, scene.FrameSize.Value);
                _press = null;
                e.Handled = true;
                return;
            }

            AvaPoint scaledStartPosition = viewport.ToFrame(imagePos);
            MediaTime displayedTime = DisplayedTime;

            Drawable? drawable;
            BtlMatrix? drawingMatrix;
            try
            {
                (drawable, drawingMatrix) = RenderThread.Dispatcher.Invoke(() =>
                {
                    SceneRenderer renderer = EditViewModel.Renderer.Value;
                    var compositionFrame = renderer.Compositor.EvaluateGraphics(displayedTime);
                    Drawable? hit = renderer.HitTest(compositionFrame,
                        new((float)scaledStartPosition.X, (float)scaledStartPosition.Y));
                    // The hit-test has just put the renderer on this frame, so it draws the drawable as shown.
                    return (hit, hit is null ? null : renderer.GetLocalBoundary(hit)?.Transform);
                }, RenderThreadWait);
            }
            catch (TimeoutException ex)
            {
                // Unlike an empty hit, a press the render thread did not answer must not select or deselect anything.
                _logger.LogWarning(ex, "Skipped a press: the render thread did not answer in time.");
                _press = null;
                TimedOut = true;
                e.Handled = true;
                return;
            }
            catch (Exception ex) when (
                ex is not OutOfMemoryException
                and not StackOverflowException
                and not System.Runtime.InteropServices.SEHException  // propagate GPU driver crashes
                and not AccessViolationException)                    // CSE defense-in-depth
            {
                // Avoid crashing the editor via the pointer-event pipeline, also when shutdown cancels the hit-test.
                _logger.LogError(
                    ex,
                    "OnPressedHitTest: renderer hit-test threw at scaledPos={ScaledPos}.",
                    scaledStartPosition);
                _press = null;
                e.Handled = true;
                return;
            }

            // A click beside everything selects nothing.
            if (drawable == null)
            {
                _press = null;
                ViewModel.SelectHere(() => EditorSelection.SelectOnly([]));
                return;
            }

            Element? element = FindElementOf(scene, drawable, displayedTime);

            // Shift adds the element to those that are selected, or takes it out of them.
            if (element != null && _shift)
            {
                ToggleSelection(element, drawable);
                _press = null;
                e.Handled = true;
                return;
            }

            if (element != null)
            {
                ViewModel.SelectHere(() =>
                {
                    if (EditorSelection.SelectedElements.Count > 1) EditorSelection.SelectOnly([element]);
                    else EditorSelection.Select(element);
                });
            }

            // The drag moves the drawable whether or not the press is what selects it.
            _press = CreatePressOnBody(drawable, element, viewport, imagePos, drawingMatrix);
            Drawable = drawable;
            _ensured = null;

            // Capture the pointer for the same reason as OnPressed.
            e.Pointer.Capture(View.framePanel);
            _capturedPointer = e.Pointer;

            e.Handled = true;

            var pressedPoint = new BtlPoint((float)scaledStartPosition.X, (float)scaledStartPosition.Y);
            if (e.ClickCount == 2 && View.FindText(ViewModel, element, drawable, pressedPoint) is var (textElement, text))
            {
                ResetSession();
                View.BeginTextEdit(ViewModel, textElement, text, pressedPoint);
                return;
            }

            if (e.ClickCount == 2 && PlacedScene.CanOpen(EditViewModel, drawable))
            {
                ResetSession();
                PlacedScene.Open(EditViewModel, drawable);
                return;
            }

            // Double-click on shape → path editor
            if (e.ClickCount == 2 && drawable is Graphics.Shapes.Shape shape)
            {
                ElementPropertyTabViewModel? tab = EditViewModel.FindToolTab<ElementPropertyTabViewModel>(
                    t => t.Element.Value == element);
                if (tab != null)
                {
                    foreach (EngineObjectPropertyViewModel item in tab.Items)
                    {
                        IPropertyEditorContext? prop = item.Properties.FirstOrDefault(v => v is GeometryEditorViewModel);
                        if (prop is GeometryEditorViewModel geometryEditorViewModel)
                        {
                            EditViewModel.Player.PathEditor.StartEdit(shape, geometryEditorViewModel, scaledStartPosition);
                            break;
                        }
                    }
                }
            }
        }

        private void EnsureOnFirstMove()
        {
            if (_ensured != null || _press == null) return;

            var ctx = new CompositionContext(DisplayedTime);

            // Snapshot before Ensure mutates the document — a non-finite value here aborts the drag so
            // we don't leave a structural mutation that the user can't fix via undo. Fallbacks must match
            // the property defaults of the R/S/T inserted by Ensure (T=0, S=100, R=0).
            var (probeR, probeS, probeT) = CanonicalTransformLayout.FindCanonicalTransforms(_press.Drawable.Transform.Evaluate(ctx));
            float startTransX = probeT?.X.Evaluate(ctx) ?? 0f;
            float startTransY = probeT?.Y.Evaluate(ctx) ?? 0f;
            float startScaleX = probeS?.ScaleX.Evaluate(ctx) ?? 100f;
            float startScaleY = probeS?.ScaleY.Evaluate(ctx) ?? 100f;
            float startRotation = probeR?.Rotation.Evaluate(ctx) ?? 0f;

            if (!float.IsFinite(startTransX) || !float.IsFinite(startTransY)
                || !float.IsFinite(startScaleX) || !float.IsFinite(startScaleY)
                || !float.IsFinite(startRotation))
            {
                AbortDrag(
                    "EnsureOnFirstMove: non-finite snapshot (T=({Tx},{Ty}), S=({Sx},{Sy}), R={Rot}); aborting drag before structural mutation.",
                    startTransX, startTransY, startScaleX, startScaleY, startRotation);
                return;
            }

            // A pending nudge commits now, so the Rollback that cancels this drag cannot revert it.
            EditViewModel.HistoryManager.FlushPendingMutations();
            CanonicalTransformLayoutResult ensured =
                CanonicalTransformLayout.Ensure(_press.Drawable, ctx);

            IProperty<float>? editedTransX = PropertyLinks.FindEdited(ensured.Translate.X) as IProperty<float>;
            IProperty<float>? editedTransY = PropertyLinks.FindEdited(ensured.Translate.Y) as IProperty<float>;
            IProperty<float>? editedScaleX = PropertyLinks.FindEdited(ensured.Scale.ScaleX) as IProperty<float>;
            IProperty<float>? editedScaleY = PropertyLinks.FindEdited(ensured.Scale.ScaleY) as IProperty<float>;
            IProperty<float>? editedRotation = PropertyLinks.FindEdited(ensured.Rotation.Rotation) as IProperty<float>;

            // One for the drag: axes that follow one property write it by turns, and it must be held once.
            var easings = new AddedKeyFrames();
            KeyFrameState<float>? kfTransX = editedTransX is null ? null : FindKf(editedTransX, easings);
            KeyFrameState<float>? kfTransY = editedTransY is null ? null : FindKf(editedTransY, easings);
            KeyFrameState<float>? kfScaleX = editedScaleX is null ? null : FindKf(editedScaleX, easings);
            KeyFrameState<float>? kfScaleY = editedScaleY is null ? null : FindKf(editedScaleY, easings);
            KeyFrameState<float>? kfRotation = editedRotation is null ? null : FindKf(editedRotation, easings);

            BtlMatrix rotationMatrix = ensured.Rotation.CreateMatrix(ctx);
            // The press-time box was drawn through (-pivot) · group · AfterGroup.
            BtlMatrix intoGroup = BtlMatrix.CreateTranslation(-_press.PivotLocal.X, -_press.PivotLocal.Y)
                * ensured.Group.CreateMatrix(ctx);
            BtlMatrix? afterGroup = _press.HasDrawingMatrix && intoGroup.TryInvert(out BtlMatrix outOfGroup)
                ? outOfGroup * _press.StartUserMatrix
                : null;
            // A translate moves the drawable through everything applied after it, a transition's zoom included.
            BtlMatrix afterTranslate = afterGroup is { } groupToFrame
                && !(ensured.PostMatrixOfT * groupToFrame).ContainsPerspective()
                    ? ensured.PostMatrixOfT * groupToFrame
                    : ensured.PostMatrixOfT;
            BtlMatrix? invPostMatrixOfT = afterTranslate.TryInvert(out BtlMatrix invPostT) ? invPostT : null;

            _ensured = new EnsuredState
            {
                Translate = ensured.Translate,
                Scale = ensured.Scale,
                Rotation = ensured.Rotation,
                EditedTransX = editedTransX,
                EditedTransY = editedTransY,
                EditedScaleX = editedScaleX,
                EditedScaleY = editedScaleY,
                EditedRotation = editedRotation,
                Group = ensured.Group,
                InvPostMatrixOfT = invPostMatrixOfT,
                AfterGroup = afterGroup,
                RotationMatrix = rotationMatrix,
                StartTransX = startTransX,
                StartTransY = startTransY,
                StartScaleX = startScaleX,
                StartScaleY = startScaleY,
                StartRotation = startRotation,
                KfTransX = kfTransX,
                KfTransY = kfTransY,
                KfScaleX = kfScaleX,
                KfScaleY = kfScaleY,
                KfRotation = kfRotation,
                KfStartTransX = CaptureStartValues(kfTransX, startTransX),
                KfStartTransY = CaptureStartValues(kfTransY, startTransY),
                KfStartScaleX = CaptureStartValues(kfScaleX, startScaleX),
                KfStartScaleY = CaptureStartValues(kfScaleY, startScaleY),
                KfStartRotation = CaptureStartValues(kfRotation, startRotation),
            };
            _lastRotationSnap = startRotation;
            _textBox = FindTextBox(_press.Drawable, ctx);
            _snap = Kind is TransformHandlesOverlay.HandleKind.None or TransformHandlesOverlay.HandleKind.Center
                ? View.FindSnap(EditViewModel, _press.Drawable, DisplayedTime)
                : null;

            // Commit even on a zero-delta drag so the structural change is undoable on its own.
            if (ensured.StructureChanged)
            {
                _changed = true;
            }
        }

        public void OnMoved(PointerEventArgs e)
        {
            if (StopForPlayback()) return;

            if (_press == null) return;

            if (View.RefusesEdit(_press.Element))
            {
                e.Handled = true;
                return;
            }

            // If undo/redo replaced the Transform between OnPressed and the first OnMoved, run Ensure
            // against the wrong instance — abort the drag instead. After Ensure, PressTransform may
            // legitimately differ, so the post-Ensure guard below watches _ensured.Group instead.
            if (_ensured == null
                && !ReferenceEquals(_press.Drawable.Transform.Value, _press.PressTransform))
            {
                AbortDrag(
                    "OnMoved: drawable Transform replaced before first move (Drawable={DrawableType}, Kind={Kind}, oldGroup={OldGroupType}, newGroup={NewGroupType}); aborting drag.",
                    _press.Drawable.GetType().Name,
                    Kind,
                    _press.PressTransform?.GetType().Name ?? "null",
                    _press.Drawable.Transform.Value?.GetType().Name ?? "null");
                return;
            }

            PointerPoint pp = e.GetCurrentPoint(Image);
            AvaPoint currentImg = pp.Position;
            if (!IsMoveStarted(_press, currentImg))
            {
                e.Handled = true;
                return;
            }

            EnsureOnFirstMove();
            if (_ensured == null) return;

            // If undo/redo replaces the TransformGroup mid-drag, _ensured.Group is now detached and
            // writes would be silently dropped. Undoing a child keyframe value keeps the group ref,
            // so this only catches whole-Transform replacements.
            if (!ReferenceEquals(_press.Drawable.Transform.Value, _ensured.Group))
            {
                AbortDrag(
                    "OnMoved: drawable Transform replaced mid-drag (Drawable={DrawableType}, Kind={Kind}, ensuredGroup={EnsuredGroupType}, current={CurrentType}); aborting drag.",
                    _press.Drawable.GetType().Name,
                    Kind,
                    _ensured.Group.GetType().Name,
                    _press.Drawable.Transform.Value?.GetType().Name ?? "null");
                return;
            }

            // KeyDown/KeyUp only fire while framePanel has focus, so losing focus causes OnKeyUp to be
            // missed and _shift to get stuck. During a drag, treat the pointer-event KeyModifiers as
            // authoritative.
            _shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

            switch (Kind)
            {
                case TransformHandlesOverlay.HandleKind.None:
                case TransformHandlesOverlay.HandleKind.Center:
                    HandleTranslate(_press, _ensured, currentImg, e);
                    break;
                case TransformHandlesOverlay.HandleKind.TopLeft:
                case TransformHandlesOverlay.HandleKind.TopRight:
                case TransformHandlesOverlay.HandleKind.BottomRight:
                case TransformHandlesOverlay.HandleKind.BottomLeft:
                    HandleCorner(_press, _ensured, currentImg);
                    break;
                case TransformHandlesOverlay.HandleKind.Top:
                case TransformHandlesOverlay.HandleKind.Bottom:
                case TransformHandlesOverlay.HandleKind.Left:
                case TransformHandlesOverlay.HandleKind.Right:
                    if (_textBox is { } box)
                        HandleTextBoxEdge(_press, _ensured, box, currentImg);
                    else
                        HandleEdge(_press, _ensured, currentImg);
                    break;
                case TransformHandlesOverlay.HandleKind.Rotate:
                    HandleRotate(_press, _ensured, currentImg, e.Timestamp);
                    break;
                default:
                    throw new System.ArgumentOutOfRangeException(nameof(Kind), Kind, "Unhandled HandleKind in OnMoved switch.");
            }

            // AbortDrag in any branch nulls _press; in that case the pointer event should bubble up
            // to the parent routing rather than be marked as handled.
            if (_press == null) return;

            _changed = true;
            InvalidateFrameCache();
            e.Handled = true;
        }

        private void HandleTranslate(PressState press, EnsuredState ensured, AvaPoint currentImg, PointerEventArgs e)
        {
            AvaPoint moved = press.Viewport.ToFrame(currentImg) - press.Viewport.ToFrame(press.StartImagePos);
            MoveBy(press, ensured, Snap(press, new Vector((float)moved.X, (float)moved.Y), e));
        }

        private void MoveBy(PressState press, EnsuredState ensured, PlacementSnapResult moved)
        {
            if (ensured.InvPostMatrixOfT is not BtlMatrix inv)
            {
                AbortDrag(
                    "MoveBy: PostMatrixOfT non-invertible (Drawable={DrawableType}); aborting drag.",
                    press.Drawable.GetType().Name);
                return;
            }

            // Going back through the matrices and rounding a snapped axis can leave a small edit at the start.
            if (moved.Movement == default)
            {
                WriteTranslate(ensured, 0, ensured.StartTransX, 0, ensured.StartTransY);
                return;
            }

            BtlPoint start = press.Viewport.ToFrame(press.StartImagePos).ToBtlPoint();
            BtlPoint pCurrent = inv.Transform(start + moved.Movement);
            BtlPoint pStart = inv.Transform(start);
            float newX = ensured.StartTransX + pCurrent.X - pStart.X;
            float newY = ensured.StartTransY + pCurrent.Y - pStart.Y;
            if (moved is { X: not null } or { Y: not null })
            {
                // In the middle its position is 0, not what the calculation leaves of it.
                newX = MathF.Round(newX, 3) + 0f;
                newY = MathF.Round(newY, 3) + 0f;
            }

            if (!float.IsFinite(newX) || !float.IsFinite(newY))
            {
                AbortDrag(
                    "MoveBy: non-finite translate (newX={NewX}, newY={NewY}); aborting drag.",
                    newX, newY);
                return;
            }
            WriteTranslate(ensured, newX - ensured.StartTransX, newX, newY - ensured.StartTransY, newY);
        }

        // At the press point restore both the scale and the translation that kept the opposite corner or edge still.
        private bool RestoreScaleAtStart(PressState press, EnsuredState ensured, AvaPoint current)
        {
            if (current != press.StartImagePos) return false;
            ApplyScale(ensured, ensured.StartScaleX, ensured.StartScaleY);
            WriteTranslate(ensured, 0, ensured.StartTransX, 0, ensured.StartTransY);
            return true;
        }

        private void HandleCorner(PressState press, EnsuredState ensured, AvaPoint currentImg)
        {
            if (RestoreScaleAtStart(press, ensured, currentImg)) return;
            BtlPoint currentLocal = ImagePointToStartLocal(press, currentImg);
            (double anchorX, double anchorY) = CornerAnchorLocal(press, Kind);

            // Crossing the diagonal flips ratio sign and so flips the object — accepted by design.
            bool grabLeft = Kind is TransformHandlesOverlay.HandleKind.TopLeft or TransformHandlesOverlay.HandleKind.BottomLeft;
            bool grabTop = Kind is TransformHandlesOverlay.HandleKind.TopLeft or TransformHandlesOverlay.HandleKind.TopRight;

            double newWidth = grabLeft ? (anchorX - currentLocal.X) : (currentLocal.X - anchorX);
            double newHeight = grabTop ? (anchorY - currentLocal.Y) : (currentLocal.Y - anchorY);

            double ratioX = newWidth / press.LocalBounds.Width;
            double ratioY = newHeight / press.LocalBounds.Height;

            // Pictures and texts are rarely meant to be stretched, so only the edges and Shift change the aspect ratio.
            if (!_shift)
            {
                BtlMatrix drawn = press.StartUserMatrix;
                ratioX = ratioY = Math.Max(SmallestCornerRatio, TransformHandleMath.ProjectOnDiagonal(
                    ratioX, ratioY,
                    new Vector(drawn.M11, drawn.M12) * (grabLeft ? -press.LocalBounds.Width : press.LocalBounds.Width),
                    new Vector(drawn.M21, drawn.M22) * (grabTop ? -press.LocalBounds.Height : press.LocalBounds.Height)));
            }

            float newScaleX = (float)(ensured.StartScaleX * ratioX);
            float newScaleY = (float)(ensured.StartScaleY * ratioY);
            ApplyScaleWithPivotCorrection(press, ensured, newScaleX, newScaleY, anchorX, anchorY);
        }

        private void HandleEdge(PressState press, EnsuredState ensured, AvaPoint currentImg)
        {
            if (RestoreScaleAtStart(press, ensured, currentImg)) return;
            BtlPoint currentLocal = ImagePointToStartLocal(press, currentImg);
            (double anchorX, double anchorY) = EdgeAnchorLocal(press, Kind);

            bool horizontal = Kind is TransformHandlesOverlay.HandleKind.Left or TransformHandlesOverlay.HandleKind.Right;
            bool grabLeft = Kind is TransformHandlesOverlay.HandleKind.Left;
            bool grabTop = Kind is TransformHandlesOverlay.HandleKind.Top;

            float newScaleX = ensured.StartScaleX;
            float newScaleY = ensured.StartScaleY;

            if (horizontal)
            {
                double newWidth = grabLeft ? (anchorX - currentLocal.X) : (currentLocal.X - anchorX);
                double ratioX = newWidth / press.LocalBounds.Width;
                newScaleX = (float)(ensured.StartScaleX * ratioX);
                if (_shift)
                {
                    newScaleY = (float)(ensured.StartScaleY * ratioX);
                }
            }
            else
            {
                double newHeight = grabTop ? (anchorY - currentLocal.Y) : (currentLocal.Y - anchorY);
                double ratioY = newHeight / press.LocalBounds.Height;
                newScaleY = (float)(ensured.StartScaleY * ratioY);
                if (_shift)
                {
                    newScaleX = (float)(ensured.StartScaleX * ratioY);
                }
            }

            ApplyScaleWithPivotCorrection(press, ensured, newScaleX, newScaleY, anchorX, anchorY);
        }

        private void AbortDrag(string reasonTemplate, params object?[] args)
        {
            _logger.LogWarning(reasonTemplate, args);
            ResetSession();
            View.framePanel.Cursor = null;
        }

        private void HandleRotate(PressState press, EnsuredState ensured, AvaPoint currentImg, ulong timestamp)
        {
            double sx = press.StartImagePos.X - press.PivotImage.X;
            double sy = press.StartImagePos.Y - press.PivotImage.Y;
            double cx = currentImg.X - press.PivotImage.X;
            double cy = currentImg.Y - press.PivotImage.Y;

            double angleStart = Math.Atan2(sy, sx);
            double angleCurrent = Math.Atan2(cy, cx);
            double deltaRad = TransformHandleMath.NormalizeAngleDelta(angleCurrent - angleStart);
            if (!double.IsFinite(deltaRad))
            {
                AbortDrag(
                    "HandleRotate: non-finite delta (pivot={Pivot}, start={Start}, current={Current}); aborting drag.",
                    press.PivotImage, press.StartImagePos, currentImg);
                return;
            }
            float deltaDeg = MathUtilities.Rad2Deg((float)deltaRad);

            float newRot = ensured.StartRotation + deltaDeg;
            if (_shift)
            {
                newRot = (float)(Math.Round(newRot / 15.0) * 15.0);
            }

            // Derive delta from the post-Shift-snap value (deltaDeg is the pre-snap value).
            float effectiveDelta = newRot - ensured.StartRotation;
            WriteScalar(ensured.EditedRotation, ensured.KfRotation, ensured.KfStartRotation, effectiveDelta, newRot);

            float? snap = _shift ? newRot : null;
            if (snap.HasValue && snap != _lastRotationSnap)
                NativeHapticFeedback.PerformAlignment(View, timestamp);
            _lastRotationSnap = snap;
        }

        private void ApplyScale(EnsuredState ensured, float newScaleX, float newScaleY)
        {
            if (!float.IsFinite(newScaleX) || !float.IsFinite(newScaleY))
            {
                AbortDrag(
                    "ApplyScale: non-finite scale (sx={ScaleX}, sy={ScaleY}); aborting drag.",
                    newScaleX, newScaleY);
                return;
            }
            WriteAxes(
                (ensured.EditedScaleX, ensured.KfScaleX, ensured.KfStartScaleX), newScaleX - ensured.StartScaleX, newScaleX,
                (ensured.EditedScaleY, ensured.KfScaleY, ensured.KfStartScaleY), newScaleY - ensured.StartScaleY, newScaleY);
        }

        // Keeps the anchor in place by solving the Translate from the whole group at the new scale. A group
        // that cannot be solved falls back to the [T, R, S] formula in
        // <see cref="TransformHandleMath.ComputePivotTranslationDelta"/>.
        private void ApplyScaleWithPivotCorrection(
            PressState press, EnsuredState ensured,
            float newScaleX, float newScaleY, double anchorX, double anchorY)
        {
            ApplyScale(ensured, newScaleX, newScaleY);
            if (_press == null) return;

            (float deltaTx, float deltaTy) = SolveAnchorTranslation(press, ensured, anchorX, anchorY)
                ?? TransformHandleMath.ComputePivotTranslationDelta(
                    ensured.StartScaleX, ensured.StartScaleY,
                    newScaleX, newScaleY,
                    anchorX, anchorY,
                    press.PivotLocal.X, press.PivotLocal.Y,
                    ensured.RotationMatrix);
            float newTx = ensured.StartTransX + deltaTx;
            float newTy = ensured.StartTransY + deltaTy;

            if (!float.IsFinite(newTx) || !float.IsFinite(newTy))
            {
                AbortDrag(
                    "ApplyScaleWithPivotCorrection: non-finite ΔT (deltaTx={Dx}, deltaTy={Dy}); aborting drag.",
                    deltaTx, deltaTy);
                return;
            }

            WriteTranslate(ensured, deltaTx, newTx, deltaTy, newTy);
        }

        // The operative Translate's change from its start value that draws the anchor where the press-time box did,
        // or null when the matrices do not allow solving it. A drawn point moves by delta · L when the translate
        // moves by delta, L being the linear part of everything applied after the translate.
        private (float dx, float dy)? SolveAnchorTranslation(
            PressState press, EnsuredState ensured, double anchorX, double anchorY)
        {
            if (ensured.AfterGroup is not { } afterGroup) return null;

            var anchor = new BtlPoint((float)anchorX, (float)anchorY);
            return SolveTranslation(ensured, press.StartUserMatrix.Transform(anchor), anchor, press.PivotLocal, afterGroup);
        }

        // The operative Translate's change from its start value that draws anchor at target, for a drawable that turns and
        // scales around pivot and is drawn through afterGroup then.
        private (float dx, float dy)? SolveTranslation(
            EnsuredState ensured, BtlPoint target, BtlPoint anchor, BtlPoint pivot, BtlMatrix afterGroup)
        {
            var ctx = new CompositionContext(DisplayedTime);
            BtlMatrix toFrame = BtlMatrix.CreateTranslation(-pivot.X, -pivot.Y) * ensured.Group.CreateMatrix(ctx) * afterGroup;
            BtlMatrix afterTranslate = MatrixAfter(ensured.Group, ensured.Translate, ctx) * afterGroup;
            float det = (afterTranslate.M11 * afterTranslate.M22) - (afterTranslate.M12 * afterTranslate.M21);
            if (toFrame.ContainsPerspective() || afterTranslate.ContainsPerspective()
                || !float.IsFinite(det) || MathF.Abs(det) < 1e-6f)
            {
                return null;
            }

            BtlPoint drawn = toFrame.Transform(anchor);
            float ex = target.X - drawn.X;
            float ey = target.Y - drawn.Y;
            float dx = ((ex * afterTranslate.M22) - (ey * afterTranslate.M21)) / det;
            float dy = ((ey * afterTranslate.M11) - (ex * afterTranslate.M12)) / det;

            return (ensured.Translate.X.Evaluate(ctx) + dx - ensured.StartTransX,
                ensured.Translate.Y.Evaluate(ctx) + dy - ensured.StartTransY);
        }

        // The enabled transforms the group applies after the given one, which are the ones before it in the list.
        private static BtlMatrix MatrixAfter(TransformGroup group, Transform transform, CompositionContext ctx)
        {
            BtlMatrix after = BtlMatrix.Identity;
            foreach (Transform child in group.Children)
            {
                if (ReferenceEquals(child, transform)) break;
                if (child.IsEnabled.Value) after = child.CreateMatrix(ctx) * after;
            }

            return after;
        }

        private static BtlPoint ImagePointToStartLocal(PressState press, AvaPoint img)
        {
            return press.InvStartUserMatrix.Transform(press.Viewport.ToFrame(img).ToBtlPoint());
        }

        // The anchor is the corner or edge opposite the grabbed handle, in the drawable's own space, on a box
        // that does not have to start at the origin.
        private static (double X, double Y) CornerAnchorLocal(PressState press, TransformHandlesOverlay.HandleKind kind)
        {
            BtlRect bounds = press.LocalBounds;
            return kind switch
            {
                TransformHandlesOverlay.HandleKind.TopLeft => (bounds.Right, bounds.Bottom),
                TransformHandlesOverlay.HandleKind.TopRight => (bounds.Left, bounds.Bottom),
                TransformHandlesOverlay.HandleKind.BottomRight => (bounds.Left, bounds.Top),
                TransformHandlesOverlay.HandleKind.BottomLeft => (bounds.Right, bounds.Top),
                _ => throw new System.ArgumentOutOfRangeException(nameof(kind), kind, "Corner anchor requested for non-corner HandleKind."),
            };
        }

        // Edge anchors are at the OPPOSITE edge's center, not a corner — using a corner would make
        // Shift-dragging an edge introduce sideways drift on the orthogonal axis.
        private static (double X, double Y) EdgeAnchorLocal(PressState press, TransformHandlesOverlay.HandleKind kind)
        {
            BtlRect bounds = press.LocalBounds;
            BtlPoint center = bounds.Center;
            return kind switch
            {
                TransformHandlesOverlay.HandleKind.Top => (center.X, bounds.Bottom),
                TransformHandlesOverlay.HandleKind.Bottom => (center.X, bounds.Top),
                TransformHandlesOverlay.HandleKind.Left => (bounds.Right, center.Y),
                TransformHandlesOverlay.HandleKind.Right => (bounds.Left, center.Y),
                _ => throw new System.ArgumentOutOfRangeException(nameof(kind), kind, "Edge anchor requested for non-edge HandleKind."),
            };
        }

        public void OnReleased(PointerReleasedEventArgs e)
        {
            if (_press == null) return;
            EndInteraction();
            e.Handled = true;
        }

        public void EndInteraction()
        {
            if (_press == null) return;

            // If undo/redo replaced the Transform mid-drag (after the post-Ensure guard already ran),
            // _ensured.Group is detached — discard the pending commit. Click-only sessions skip this
            // since Ensure never ran.
            if (_ensured != null
                && !ReferenceEquals(_press.Drawable.Transform.Value, _ensured.Group))
            {
                _logger.LogWarning(
                    "OnReleased: drawable Transform replaced before release (Drawable={DrawableType}, Kind={Kind}); discarding pending commit.",
                    _press.Drawable.GetType().Name, Kind);
                View.framePanel.Cursor = null;
                ResetSession();
                _shift = false;
                return;
            }

            if (_changed)
            {
                EditViewModel.HistoryManager.Commit(CommandNames.TransformElement);
            }

            View.framePanel.Cursor = null;
            ResetSession();
            _shift = false;
        }

        private bool StopForPlayback()
        {
            if (!ViewModel.IsPlaybackActive) return false;
            EndInteraction();
            return true;
        }

        // Rollback is a no-op after Commit (Commit clears the current transaction), but on abort/discard
        // paths it must run so pending Ensure-driven structural changes and handle deltas don't leak into
        // an unrelated next Commit.
        private void ResetSession()
        {
            if (_changed || _ensured != null)
            {
                EditViewModel.HistoryManager.Rollback();
            }
            if (_capturedPointer != null)
            {
                // PointerCaptureLost may have already released for us; guard against double-clearing.
                if (ReferenceEquals(_capturedPointer.Captured, View.framePanel))
                {
                    _capturedPointer.Capture(null);
                }
                _capturedPointer = null;
            }
            _press = null;
            _ensured = null;
            _textBox = null;
            _changed = false;
            _lastRotationSnap = null;
            EndSnap();
        }

        public void OnKeyDown(KeyEventArgs e) => SyncShift(e.KeyModifiers);

        public void OnKeyUp(KeyEventArgs e) => SyncShift(e.KeyModifiers);

        public void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            // OnReleased clears _press on the normal path, so this only fires when capture was taken
            // away externally (focus stolen, system event, etc.).
            if (_press == null) return;
            _logger.LogDebug(
                "OnPointerCaptureLost: capture lost mid-drag (Drawable={DrawableType}, Kind={Kind}); discarding pending changes.",
                _press.Drawable.GetType().Name, Kind);
            View.framePanel.Cursor = null;
            ResetSession();
            _shift = false;
        }

        private void SyncShift(KeyModifiers modifiers) => _shift = modifiers.HasFlag(KeyModifiers.Shift);

        private void InvalidateFrameCache()
        {
            Element? pressedElement = _press?.Element;
            if (pressedElement is null) return;
            var elements = new HashSet<Element>(ReferenceEqualityComparer.Instance) { pressedElement };
            if (_ensured is { } ensured)
            {
                AddElement(ensured.EditedTransX);
                AddElement(ensured.EditedTransY);
                AddElement(ensured.EditedScaleX);
                AddElement(ensured.EditedScaleY);
                AddElement(ensured.EditedRotation);
                AddElement(_textBox?.Edited);
            }

            foreach (Element element in elements)
                ((IFrameCacheInvalidator)EditViewModel).Invalidate(element.Range);

            void AddElement(IProperty<float>? property)
            {
                if (property?.GetOwnerObject() is not { } owner) return;
                if ((owner as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true) is { } element)
                    elements.Add(element);
            }
        }
    }
}
