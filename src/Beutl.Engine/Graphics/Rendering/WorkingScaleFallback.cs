namespace Beutl.Graphics.Rendering;

/// <summary>
/// Chooses at which of several working scales, from the finest to the coarsest, a frame is drawn first, from the memory the
/// frames before it took.
/// </summary>
/// <remarks>
/// Frames next to each other need about the same memory. Without this, each of a run of frames that do not fit would fail at
/// every finer scale again before it is drawn.
/// </remarks>
internal sealed class WorkingScaleFallback(int count, long maximumBytes)
{
    // The bytes the last frame to fail at each scale needed at least, as the frames drawn since have grown or shrunk.
    private readonly double[] _neededBytes = new double[count];
    private int _lastStep;
    private long _lastPeakBytes;

    /// <summary>The finest scale the next frame can be expected to fit at, or the coarsest one.</summary>
    public int First
    {
        get
        {
            int step = 0;
            while (step < count - 1 && _neededBytes[step] > maximumBytes)
                step++;
            return step;
        }
    }

    /// <param name="neededBytes">The bytes the refused target would have brought the frame to.</param>
    public void Failed(int step, double neededBytes) => _neededBytes[step] = neededBytes;

    /// <param name="first">The scale the frame was tried at first.</param>
    /// <param name="step">The scale the frame was drawn at.</param>
    /// <param name="peakBytes">The most bytes the frame held at once.</param>
    public void Succeeded(int first, int step, long peakBytes)
    {
        // The finer scales this frame did not try need more or less than they did by as much as this one does.
        if (step == _lastStep && _lastPeakBytes > 0)
        {
            for (int finer = 0; finer < first; finer++)
                _neededBytes[finer] *= (double)peakBytes / _lastPeakBytes;
        }

        Array.Clear(_neededBytes, step, count - step);
        _lastStep = step;
        _lastPeakBytes = peakBytes;
    }
}
