using Beutl.Media;
using Beutl.Media.Decoding;

namespace Beutl.Engine;

public interface IThumbnailsProvider
{
    ThumbnailsKind ThumbnailsKind { get; }

    event EventHandler? ThumbnailsInvalidated;

    /// <summary>
    /// サムネイルに影響するプロパティをシリアライズしたJSONのSHA256ハッシュを返す。
    /// キャッシュ不要の場合はnullを返す。
    /// </summary>
    string? GetThumbnailsCacheKey() => null;

    IAsyncEnumerable<(int Index, int Count, Bitmap Thumbnail)> GetThumbnailStripAsync(
        FontManager fonts,
        DecoderRegistry decoders,
        int maxWidth,
        int maxHeight,
        IThumbnailCacheService? cacheService = null,
        CancellationToken cancellationToken = default,
        int startIndex = 0,
        int endIndex = -1
    );

    IAsyncEnumerable<WaveformChunk> GetWaveformChunksAsync(
        DecoderRegistry decoders,
        int chunkCount,
        int samplesPerChunk,
        IThumbnailCacheService? cacheService,
        CancellationToken cancellationToken = default
    );
}

public readonly record struct WaveformChunk(int Index, float MinValue, float MaxValue);

public enum ThumbnailsKind
{
    None = 0,
    Video = 2,
    Audio = 3,
}
