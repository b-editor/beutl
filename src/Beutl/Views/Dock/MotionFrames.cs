using Avalonia;
using Avalonia.Controls;

namespace Beutl.Views.Dock;

// The frames of the owner's window, from when something in it sets off until all of it has arrived. Each one calls step with
// the time that its springs go on by, which returns whether everything is there.
internal sealed class MotionFrames(Visual owner, Func<TimeSpan, bool> step)
{
    // How many times as fast as others the springs of the dock go: 2% of the way is left after 130 ms.
    public const double Pace = 1.5;

    // What the first frame counts as. It comes after what may be a slow layout, and nothing has moved in that time.
    private static readonly TimeSpan s_firstStep = TimeSpan.FromSeconds(1 / 60d);

    private object? _run;

    public void Start()
    {
        if (_run is not null || TopLevel.GetTopLevel(owner) is not { } topLevel)
            return;

        object run = _run = new object();
        TimeSpan? last = null;
        topLevel.RequestAnimationFrame(OnFrame);

        void OnFrame(TimeSpan now)
        {
            if (_run != run)
                return;

            TimeSpan elapsed = last is { } before ? now - before : s_firstStep;
            last = now;
            if (step(elapsed * Pace))
                _run = null;
            else
                topLevel.RequestAnimationFrame(OnFrame);
        }
    }

    // The owner has gone out of its window.
    public void Stop() => _run = null;
}
