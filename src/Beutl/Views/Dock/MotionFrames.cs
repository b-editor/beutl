using Avalonia;
using Avalonia.Controls;

namespace Beutl.Views.Dock;

// The frames of the owner's window, from when something in it sets off until all of it has arrived. Each one calls step with
// the time since the last, which returns whether everything is there.
internal sealed class MotionFrames(Visual owner, Func<TimeSpan, bool> step)
{
    private object? _run;

    public void Start()
    {
        if (_run is not null || TopLevel.GetTopLevel(owner) is not { } topLevel) return;

        object run = _run = new object();
        TimeSpan? last = null;
        topLevel.RequestAnimationFrame(OnFrame);

        void OnFrame(TimeSpan now)
        {
            if (_run != run) return;

            // The first frame comes after what may be a slow layout, and nothing has moved in that time.
            TimeSpan? before = last;
            last = now;
            if (before is { } then && step(now - then))
                _run = null;
            else
                topLevel.RequestAnimationFrame(OnFrame);
        }
    }

    // The owner has gone out of its window.
    public void Stop() => _run = null;
}
