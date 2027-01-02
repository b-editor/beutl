using System.Numerics;
using Avalonia;
using Avalonia.Input;

namespace Beutl.Controls.PropertyEditors;

// Drag-to-scrub state of a header text block, or of a number box that is also a slider. Editors keep it in a
// non-readonly field and call the methods on that field, so the state is updated in place rather than on a copy.
// A scrub hides the cursor until End; editors also end it when the header loses the pointer capture
// or sees a move with the button up, since the release then never reaches the header.
internal struct HeaderScrubGesture
{
    // How far an armed press travels before it is a scrub.
    private const double ClickTolerance = 3;

    private Point _dragStart;
    private bool _pointerLocked;
    private double _accumulator;
    private double _verticalAccumulator;
    // The travel of an armed press before its scrub began, which the scrub's first move adds.
    private Point _travel;

    // Scrubs begun and not yet ended across all editors; tests check that the cursor is shown again.
    internal static int ActiveCount { get; private set; }

    public bool IsActive { get; private set; }

    // Whether a press on a box has yet to travel, so that it can still be a click.
    public bool IsArmed { get; private set; }

    // Whether a press is armed or scrubbing.
    public bool IsHeld => IsArmed || IsActive;

    // Waits for the press to travel, on a box where a click edits the text. The pointer locks only once it has, so that
    // a click does not make the cursor blink.
    public void Arm(Point position)
    {
        _dragStart = position;
        IsArmed = true;
    }

    public void Disarm() => IsArmed = false;

    // Begins the scrub once the armed press has travelled, and says whether it has.
    public bool TryBegin(Visual header, Point position)
    {
        if (Math.Abs(position.X - _dragStart.X) < ClickTolerance)
            return false;

        IsArmed = false;
        Begin(header, position);
        return true;
    }

    // Begins the scrub once the armed press has travelled along either axis, and adds the travel to the first move, so
    // it still counts: for a pad that moves in two dimensions. The scrub begins where the pointer is, as a locked pointer
    // on macOS reports only the moves after the lock.
    public bool TryBeginAtPress(Visual header, Point position)
    {
        if (Math.Abs(position.X - _dragStart.X) < ClickTolerance && Math.Abs(position.Y - _dragStart.Y) < ClickTolerance)
            return false;

        Point travel = position - _dragStart;
        IsArmed = false;
        Begin(header, position);
        _travel = travel;
        return true;
    }

    public void Begin(Visual header, Point position)
    {
        _dragStart = position;
        _accumulator = 0;
        _verticalAccumulator = 0;
        _travel = default;
        _pointerLocked = PointerLockHelper.Pressed(header, _dragStart);
        IsActive = true;
        ActiveCount++;
    }

    // The pointer's move since the last one, with the pointer held where the scrub began.
    public Point NextMove(Visual header, PointerEventArgs e)
    {
        Point move = PointerLockHelper.Moved(header, e.GetPosition(header), ref _dragStart) + _travel;
        _travel = default;
        return move;
    }

    public TValue NextDelta<TValue>(Visual header, PointerEventArgs e)
        where TValue : INumber<TValue>
    {
        Point move = NextMove(header, e);
        double scaledX = NumberEditorHelper.ApplyScrubModifier(move.X, e.KeyModifiers);
        return NumberEditorHelper.ConsumeScrubAccumulator<TValue>(ref _accumulator, scaledX);
    }

    public TValue NextValue<TValue>(TValue value, TValue step, Visual header, PointerEventArgs e)
        where TValue : INumber<TValue>
    {
        Point move = NextMove(header, e);
        double scaledX = NumberEditorHelper.ApplyScrubModifier(move.X, e.KeyModifiers);
        return NumberEditorHelper.AddScrubDelta(value, ref _accumulator, scaledX, step);
    }

    // For what moves in two dimensions.
    public (TValue X, TValue Y) NextDeltas<TValue>(Visual header, PointerEventArgs e)
        where TValue : INumber<TValue>
    {
        Point move = NextMove(header, e);
        return (
            NumberEditorHelper.ConsumeScrubAccumulator<TValue>(
                ref _accumulator, NumberEditorHelper.ApplyScrubModifier(move.X, e.KeyModifiers)),
            NumberEditorHelper.ConsumeScrubAccumulator<TValue>(
                ref _verticalAccumulator, NumberEditorHelper.ApplyScrubModifier(move.Y, e.KeyModifiers)));
    }

    public void End()
    {
        PointerLockHelper.Released(_pointerLocked);
        IsActive = false;
        ActiveCount--;
    }
}
