using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Engine;

public interface IThumbnailCacheService
{
    /// <summary>Acquires a lease on a read-only thumbnail. The caller disposes the lease.</summary>
    Ref<Bitmap>? AcquireVideo(string cacheKey, MediaTime time);

    /// <summary>Caches a read-only thumbnail. The caller retains ownership of its lease.</summary>
    void SaveVideo(string cacheKey, MediaTime time, Ref<Bitmap> bitmap);

    bool TryGetWaveform(string cacheKey, MediaTime time, MediaTime threshold, out float minValue, out float maxValue);

    void SaveWaveform(string cacheKey, MediaTime time, float minValue, float maxValue);

    void Invalidate(string cacheKey);
}
