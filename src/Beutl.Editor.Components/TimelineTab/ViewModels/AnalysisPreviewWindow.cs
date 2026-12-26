using Beutl.Editor.Services;
using Beutl.Media;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// The bins of a clip-long analysis that its preview shows, zoomed and panned in whole bins, for the cut detection and
// the silence split. Coordinates are clip-local.
internal sealed class AnalysisPreviewWindow(MediaTime duration)
{
    private double _zoomCount;
    private double _offset;

    public int Total { get; private set; }

    public int Start { get; private set; }

    public int Count { get; private set; }

    public bool CanZoomIn => Count > Math.Min(50, Total);

    public bool CanZoomOut => Count < Total;

    public TimeRange Range =>
        Total == 0 ? new(MediaTime.Zero, duration) : TimeRange.FromRange(Position(Start), Position(Start + Count));

    public void Reset(int total)
    {
        Total = total;
        Start = 0;
        Count = total;
        _zoomCount = Count;
        _offset = 0;
    }

    // Each of these returns whether the window moved.
    public bool Zoom(double factor, double anchor)
    {
        if (Total == 0 || !double.IsFinite(factor) || factor <= 0 || !double.IsFinite(anchor))
            return false;
        // Preserve fractional input so small touchpad deltas accumulate across samples.
        _zoomCount = Math.Clamp(_zoomCount / factor, Math.Min(50, Total), Total);
        int count = (int)Math.Ceiling(_zoomCount);
        if (count == Count)
            return false;
        Start = Math.Clamp(Start + (int)Math.Round((Count - count) * Math.Clamp(anchor, 0, 1)), 0, Total - count);
        Count = count;
        _offset = Position(Start).ToSeconds();
        return true;
    }

    public bool Scroll(double seconds) => Pan(_offset + seconds);

    public bool Pan(double seconds)
    {
        if (Total == 0 || !double.IsFinite(seconds))
            return false;
        _offset = Math.Clamp(seconds, 0, Position(Total - Count).ToSeconds());
        int start = (int)Math.Clamp(Math.Round(_offset / duration.ToSeconds() * Total), 0, Total - Count);
        if (start == Start)
            return false;
        Start = start;
        return true;
    }

    private MediaTime Position(int index) =>
        Total == 0 ? MediaTime.Zero : SilenceDetector.BinStart(duration, index, Total);
}
