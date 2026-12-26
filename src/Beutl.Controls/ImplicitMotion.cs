using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.VisualTree;

namespace Beutl.Controls;

// Moves a visual from where it was drawn to where layout now puts it, instead of letting it jump: the rows below an
// expander that opens, the notifications that close up a gap. The compositor moves it, so layout has the new position at
// once and the drawing follows. Hit testing reads back what was drawn, so a click on the way lands where the visual is
// seen.
//
// Only the position is animated. Opacity and RenderTransform belong to UiMotion, which writes them on every frame, and
// the composition size would only crop content that is already laid out at its new size.
//
// Where motion is reduced (see UiMotion.IsReduced) every move is a jump. The setting is read at each move, so a change
// to it shows from the next one.
public static partial class ImplicitMotion
{
    private const string OffsetKey = "Offset";

    private static readonly AttachedProperty<Tracker?> TrackerProperty = AvaloniaProperty.RegisterAttached<
        Visual,
        Tracker?
    >("Tracker", typeof(ImplicitMotion));

    private static readonly AttachedProperty<ClampTracker?> ClampTrackerProperty = AvaloniaProperty.RegisterAttached<
        ScrollViewer,
        ClampTracker?
    >("ClampTracker", typeof(ImplicitMotion));

    // One collection per compositor and duration, shared by every visual that moves with it.
    private static readonly ConditionalWeakTable<
        Compositor,
        Dictionary<TimeSpan, ImplicitAnimationCollection>
    > s_collections = new();

    // The latest one-off move of each composition visual that the compositor has not taken yet.
    private static readonly ConditionalWeakTable<CompositionVisual, object> s_onceMoves = new();

    static ImplicitMotion()
    {
        AnimatesOffsetProperty.Changed.AddClassHandler<Visual>(
            (visual, e) =>
            {
                visual.GetValue(TrackerProperty)?.Dispose();
                visual.SetValue(TrackerProperty, e.GetNewValue<bool>() ? new Tracker(visual) : null);
            }
        );
        DurationProperty.Changed.AddClassHandler<Visual>((visual, _) => visual.GetValue(TrackerProperty)?.Refresh());
        AnimatesClampsProperty.Changed.AddClassHandler<ScrollViewer>(
            (scrollViewer, e) =>
            {
                scrollViewer.GetValue(ClampTrackerProperty)?.Dispose();
                scrollViewer.SetValue(
                    ClampTrackerProperty,
                    e.GetNewValue<bool>() ? new ClampTracker(scrollViewer) : null
                );
            }
        );
    }

    // Whether the visual moves to a new layout position rather than jumping there. A move that comes with a new width
    // from a resize of the window or of the scroll viewer it is in still jumps.
    [GeneratedAttachedProperty]
    public static partial bool GetAnimatesOffset(Visual visual);

    // How long a move takes; zero, the default, means UiMotion.Normal.
    [GeneratedAttachedProperty]
    public static partial TimeSpan GetDuration(Visual visual);

    // Lets what moves in this scroll viewer's content draw past the controls between it and the viewport. A parent
    // that shrinks takes its new size at once, while the rows that move up inside it are still on their way: every
    // templated control clips to its bounds, so they would be cut off at the parent's new bottom. The viewport still
    // clips.
    [GeneratedAttachedProperty]
    public static partial bool GetUnclipsMoves(ScrollViewer scrollViewer);

    // Moves this scroll viewer's content to the offset a shrinking extent clamps it to, instead of letting it jump
    // there, while rows in it move with AnimatesOffset. When an expander near the end closes, the content comes down
    // as far as the rows below the expander move up, on the same curve and the scroll viewer's Duration, which should
    // be theirs: those rows stay where they are on screen, and the rows above come down. Scrolling, a resize and
    // content that is replaced still move the content at once.
    [GeneratedAttachedProperty]
    public static partial bool GetAnimatesClamps(ScrollViewer scrollViewer);

    // Stops moving the visual until the result is disposed: while a drag writes its position, which must stay under
    // the pointer. Suspensions nest. A visual that was moving before moves again from the moment the last one ends, so
    // the position a drop settles on is animated from where the drag left it.
    public static IDisposable Suspend(Visual visual)
    {
        return visual.GetValue(TrackerProperty)?.Suspend() ?? Disposable.Empty;
    }

    // Lets the visual go straight to the place the next layout gives it, then move again from there. A drop that
    // puts a dragged row where its render transform already shows it would otherwise move it from its old slot.
    public static void SkipNextMove(Visual visual)
    {
        visual.GetValue(TrackerProperty)?.SkipNextMove();
    }

    // Whether the visual's composition visual has the move animation now. For tests.
    internal static bool IsActive(Visual visual)
    {
        return ElementComposition.GetElementVisual(visual)?.ImplicitAnimations?.ContainsKey(OffsetKey) == true;
    }

    private static TimeSpan DurationOf(Visual visual)
    {
        TimeSpan duration = GetDuration(visual);
        return duration > TimeSpan.Zero ? duration : UiMotion.Normal;
    }

    // Moves the visual once from where it is drawn to the place the compositor takes next, for a visual whose other
    // moves follow at once. Only a move the compositor takes within the duration is animated.
    private static void MoveOnce(Visual visual, TimeSpan duration)
    {
        if (
            TopLevel.GetTopLevel(visual) is not { } topLevel
            || ElementComposition.GetElementVisual(visual) is not { } composition
        )
            return;

        Vector3D from = composition.Offset;
        var move = new object();
        s_onceMoves.AddOrUpdate(composition, move);
        composition.ImplicitAnimations = GetCollection(composition.Compositor, duration);
        TimeSpan? start = null;
        // A frame begins with these callbacks, so the move shows in the offset at the start of the frame after the
        // one that lays it out.
        topLevel.RequestAnimationFrame(Check);

        void Check(TimeSpan now)
        {
            if (!s_onceMoves.TryGetValue(composition, out object? current) || current != move)
                return;

            start ??= now;
            if (composition.Offset == from && now - start.Value < duration)
            {
                topLevel.RequestAnimationFrame(Check);
                return;
            }

            // The move has started and goes on without the collection, which would also take the next one.
            s_onceMoves.Remove(composition);
            composition.ImplicitAnimations = null;
        }
    }

    // Drops a one-off move that the compositor has not taken yet, so that the next move follows at once.
    private static void CancelMoveOnce(Visual visual)
    {
        if (
            ElementComposition.GetElementVisual(visual) is { } composition
            && s_onceMoves.TryGetValue(composition, out _)
        )
        {
            s_onceMoves.Remove(composition);
            composition.ImplicitAnimations = null;
        }
    }

    private static ImplicitAnimationCollection GetCollection(Compositor compositor, TimeSpan duration)
    {
        Dictionary<TimeSpan, ImplicitAnimationCollection> byDuration = s_collections.GetOrCreateValue(compositor);
        if (!byDuration.TryGetValue(duration, out ImplicitAnimationCollection? collection))
        {
            Vector3DKeyFrameAnimation offset = compositor.CreateVector3DKeyFrameAnimation();
            offset.Target = OffsetKey;
            offset.InsertExpressionKeyFrame(1f, "this.FinalValue", UiMotion.Decelerate);
            offset.Duration = duration;

            collection = compositor.CreateImplicitAnimationCollection();
            collection[OffsetKey] = offset;
            byDuration.Add(duration, collection);
        }

        return collection;
    }

    private sealed class Tracker : IDisposable
    {
        private readonly Visual _owner;

        // The composition visual that has the animation, while it has it.
        private CompositionVisual? _active;
        private int _suspensions;

        // Whether the visual was moving when the first suspension began, and has stayed in its window since.
        private bool _resumeAtOnce;
        private bool _scheduled;

        // Whether the next check is at the start of the frame that lays out what armed it, and so has to wait one more.
        private bool _awaitingLayout;

        // The scroll viewer it is laid out in, and its viewport's width before a layout pass that gave it a new width.
        private (ScrollContentPresenter Presenter, double Width)? _viewport;
        private bool _disposed;

        public Tracker(Visual owner)
        {
            _owner = owner;
            _owner.AttachedToVisualTree += OnAttached;
            _owner.DetachedFromVisualTree += OnDetached;
            _owner.PropertyChanged += OnPropertyChanged;
            Arm();
        }

        public void Dispose()
        {
            _disposed = true;
            Deactivate();
            if (_viewport != null && _owner is Layoutable layoutable)
                layoutable.LayoutUpdated -= OnLayoutUpdated;
            _owner.AttachedToVisualTree -= OnAttached;
            _owner.DetachedFromVisualTree -= OnDetached;
            _owner.PropertyChanged -= OnPropertyChanged;
        }

        // Whether the visual has the move animation now.
        public bool IsMoving => _active != null;

        // The duration changed: a visual that is moving takes the new one at once.
        public void Refresh()
        {
            if (_active is { } visual)
                visual.ImplicitAnimations = GetCollection(visual.Compositor, Duration());
        }

        public void SkipNextMove()
        {
            if (_suspensions == 0)
                Arm();
        }

        public IDisposable Suspend()
        {
            if (_suspensions++ == 0)
            {
                _resumeAtOnce = _active != null;
                Deactivate();
            }

            bool resumed = false;
            return Disposable.Create(() =>
            {
                if (resumed || _disposed)
                    return;
                resumed = true;
                if (--_suspensions > 0)
                    return;

                if (
                    _resumeAtOnce
                    && !UiMotion.IsReduced(_owner)
                    && ElementComposition.GetElementVisual(_owner) is { } visual
                )
                {
                    Activate(visual);
                }
                else
                    Arm();
            });
        }

        private TimeSpan Duration() => DurationOf(_owner);

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => Arm();

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            // The composition visual goes with the window; the next one starts over.
            Deactivate();
            _resumeAtOnce = false;
        }

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.IsVisibleProperty)
            {
                // A visual shown again is drawn where it is now, not where it was when it was hidden.
                if (e.GetNewValue<bool>())
                    Arm();
            }
            else if (e.Property == StyledElement.DataContextProperty)
            {
                // A container that now shows another item (a virtualizing list recycles them) goes straight to its
                // new place rather than moving from the old item's.
                Arm();
            }
            else if (e.Property == Visual.BoundsProperty)
            {
                // Motion was reduced since the animation went on. The compositor takes the new place after this, so
                // this move is a jump already.
                if (_active != null && UiMotion.IsReduced(_owner))
                    Deactivate();

                if (_active == null)
                {
                    // Waiting for a first arrange it had not had yet, such as inside a panel that was hidden.
                    Schedule();
                }
                else if (e.GetOldValue<Rect>().Width != e.GetNewValue<Rect>().Width)
                {
                    JumpIfResized();
                }
            }
        }

        // Lets a new width from a resize, as a window or a pane brings, take the visual straight to its place: text above
        // it that wraps anew moves it in the same pass, and the contents that wrapped jump there too. A width of its own,
        // as a tab whose label shows has, or one that widened content gives the rows of a list, still moves. The scroll
        // viewer takes its new viewport after it has arranged its content, so its check waits for the end of the pass;
        // a window has its new client size before the pass and its new bounds after it.
        private void JumpIfResized()
        {
            if (_owner.FindAncestorOfType<ScrollContentPresenter>() is { } presenter)
            {
                if (_viewport == null && _owner is Layoutable layoutable)
                {
                    _viewport = (presenter, presenter.Viewport.Width);
                    layoutable.LayoutUpdated += OnLayoutUpdated;
                }
            }
            else if (TopLevel.GetTopLevel(_owner) is { } topLevel && topLevel.ClientSize.Width != topLevel.Bounds.Width)
            {
                Arm();
            }
        }

        private void OnLayoutUpdated(object? sender, EventArgs e)
        {
            ((Layoutable)_owner).LayoutUpdated -= OnLayoutUpdated;
            (ScrollContentPresenter presenter, double width) = _viewport!.Value;
            _viewport = null;
            if (_active != null && presenter.Viewport.Width != width)
                Arm();
        }

        // Turns the animation off now and on again once the visual has been drawn where layout puts it, so that its
        // first position (or the first after a recycle, a re-show) is not animated from the origin or a stale place.
        private void Arm()
        {
            // Its old place no longer counts, so the end of a suspension waits for the new one too.
            _resumeAtOnce = false;
            Deactivate();
            _awaitingLayout = true;
            Schedule();
        }

        private void Schedule()
        {
            if (_scheduled || _disposed || _suspensions > 0 || TopLevel.GetTopLevel(_owner) is not { } topLevel)
                return;

            // The next change of its bounds asks again, by when the setting may be off.
            if (UiMotion.IsReduced(_owner))
                return;

            _scheduled = true;
            // A frame begins with these callbacks, before its layout and before the compositor takes the positions:
            // a visual drawn in the last frame has the position it was arranged at, but a move made since is still
            // to come in this one.
            topLevel.RequestAnimationFrame(_ => Check());
        }

        private void Check()
        {
            _scheduled = false;
            if (_disposed || _suspensions > 0 || _active != null || TopLevel.GetTopLevel(_owner) is null)
                return;

            // What armed it (a new item, a re-show) is usually laid out in this frame, often with a move: turned on
            // now, the animation would take that move from the stale place.
            if (_awaitingLayout)
            {
                _awaitingLayout = false;
                Schedule();
                return;
            }

            // Hidden: its bounds change, or IsVisible does, when it is shown, and that checks again.
            if (!_owner.IsEffectivelyVisible)
                return;

            // Not arranged yet, or not in the compositor yet: this frame's layout and commit see to both.
            if (
                _owner is Layoutable { IsArrangeValid: false }
                || ElementComposition.GetElementVisual(_owner) is not { } visual
            )
            {
                Schedule();
                return;
            }

            // The compositor has not taken this position yet (it was arranged outside a frame, or it moved in this
            // one); check again after it has.
            Rect bounds = _owner.Bounds;
            if (visual.Offset != new Vector3D(bounds.X, bounds.Y, 0))
            {
                Schedule();
                return;
            }

            Activate(visual);
        }

        private void Activate(CompositionVisual visual)
        {
            visual.ImplicitAnimations = GetCollection(visual.Compositor, Duration());
            _active = visual;
            Unclip();
        }

        // Turns off the clipping between the visual and the viewport of a scroll viewer that asks for it. Another
        // scroll viewer on the way keeps its own viewport, and the controls in it keep clipping.
        private void Unclip()
        {
            Visual? parent = _owner.GetVisualParent();
            Visual? visual = parent;
            while (visual is not null and not ScrollContentPresenter)
                visual = visual.GetVisualParent();

            if (
                visual is not ScrollContentPresenter { TemplatedParent: ScrollViewer scrollViewer }
                || !GetUnclipsMoves(scrollViewer)
            )
                return;

            for (Visual? ancestor = parent; ancestor != visual; ancestor = ancestor.GetVisualParent())
            {
                if (ancestor!.ClipToBounds)
                    ancestor.ClipToBounds = false;
            }
        }

        private void Deactivate()
        {
            if (_active is { } visual)
            {
                visual.ImplicitAnimations = null;
                _active = null;
            }
        }
    }

    // Moves a scroll viewer's content to the offset that a shrinking extent clamps it to. See GetAnimatesClamps.
    private sealed class ClampTracker : IDisposable
    {
        private readonly ScrollViewer _owner;

        // The viewport as of the last layout pass: a clamp in a pass that changes it comes from a resize.
        private Size _viewport;

        public ClampTracker(ScrollViewer owner)
        {
            _owner = owner;
            _viewport = owner.Viewport;
            _owner.PropertyChanged += OnPropertyChanged;
            _owner.LayoutUpdated += OnLayoutUpdated;
        }

        public void Dispose()
        {
            _owner.PropertyChanged -= OnPropertyChanged;
            _owner.LayoutUpdated -= OnLayoutUpdated;
        }

        private void OnLayoutUpdated(object? sender, EventArgs e) => _viewport = _owner.Viewport;

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != ScrollViewer.OffsetProperty || _owner.Presenter?.Child is not { } content)
                return;

            // A clamp brings the offset down to the new end from a place past it, which scrolling never starts from.
            // Content that was replaced has no rows moving yet, and goes straight to its place like its rows.
            double end = Math.Max(_owner.Extent.Height - _owner.Viewport.Height, 0);
            if (
                e.GetNewValue<Vector>().Y == end
                && e.GetOldValue<Vector>().Y > end
                && _owner.Viewport == _viewport
                && !UiMotion.IsReduced(_owner)
                && content.GetValue(TrackerProperty) is null
                && content.GetVisualDescendants().Any(v => v.GetValue(TrackerProperty)?.IsMoving == true)
            )
            {
                MoveOnce(content, DurationOf(_owner));
            }
            else
            {
                // Scrolling or a resize before the compositor has taken a clamp's move must not join that move.
                CancelMoveOnce(content);
            }
        }
    }
}
