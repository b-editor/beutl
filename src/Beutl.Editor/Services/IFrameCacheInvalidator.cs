using Beutl.Media;

namespace Beutl.Editor.Services;

// For edits the preview has to show before the history records them, such as a value being dragged.
public interface IFrameCacheInvalidator
{
    // Also drops the frames of boundary transitions at the range, which draw its elements outside it.
    void Invalidate(TimeRange range);
}
