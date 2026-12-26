using Avalonia.Controls;
using Avalonia.Layout;

namespace Beutl.Controls;

// The height of a control on its way to a target, which the control takes as it measures itself. Heights that set off in the
// same layout pass stay in step: see MotionSpring.
internal sealed class HeightMotion(Layoutable owner, Action? arrived = null)
{
    private MotionSpring _height;
    private double _target;
    private TimeSpan? _lastFrame;
    private bool _awaitsFrame;

    public bool IsMoving { get; private set; }

    // How many times as fast as others the height goes.
    public double Pace { get; set; } = 1;

    // Where the height is, before it is rounded.
    public double Value => _height.Value;

    // Whether the owner can be seen moving, and may: where motion is reduced it takes each height at once.
    public bool CanMove => UiMotion.CanMove(owner);

    // Goes to the height from where it is. Called while measuring, so that the first frame comes after what may be a slow
    // layout, and returns the height to take now.
    public double MoveTo(double target)
    {
        _target = target;
        if (!IsMoving && _height.Value != target)
        {
            IsMoving = true;
            _lastFrame = null;
        }

        if (IsMoving)
            AwaitFrame();
        return _height.ToPixels(_target, LayoutHelper.GetLayoutScale(owner));
    }

    // Takes the height at once.
    public double SetTo(double height)
    {
        _target = height;
        Stop();
        return height;
    }

    // Stays as far on its way for content that is this many times as high now.
    public void Rescale(double factor) => _height.Set(_height.Value * factor, _height.Velocity * factor);

    // Goes to where the height is on its way at once, as when the frames stop with the window.
    public void Stop()
    {
        bool moved = IsMoving;
        IsMoving = false;
        _height.Set(_target);
        if (moved)
            arrived?.Invoke();
    }

    private void AwaitFrame()
    {
        if (_awaitsFrame || TopLevel.GetTopLevel(owner) is not { } topLevel)
            return;

        _awaitsFrame = true;
        topLevel.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan now)
    {
        _awaitsFrame = false;
        if (!IsMoving)
            return;

        bool isThere = _lastFrame is { } last && _height.Step(_target, (now - last) * Pace);
        _lastFrame = now;
        if (isThere)
        {
            IsMoving = false;
            arrived?.Invoke();
        }

        // Measuring asks for the next frame.
        owner.InvalidateMeasure();
    }
}
