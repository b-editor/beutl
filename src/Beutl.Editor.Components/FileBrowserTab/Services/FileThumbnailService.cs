using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Media.Imaging;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

public sealed class FileThumbnailService : IDisposable
{
    private readonly record struct CachedThumbnail(WeakReference<Bitmap> Bitmap, DateTime LastWriteUtc);

    private const int MaxThumbnailCacheEntries = 1000;
    private const int MaxMediaInfoCacheEntries = 500;
    private const int MaxPeaksCacheEntries = 2000;
    private static readonly TimeSpan s_pruneInterval = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<(string Path, int Size), CachedThumbnail> _cache = new();
    // As a sound a file has other details than as a video, whose picture they leave out.
    private readonly ConcurrentDictionary<
        (string Path, MediaFileKind Kind),
        (MediaFileInfo Info, long LastAccessTicks, (long Length, DateTime LastWriteUtc) File)> _mediaInfoCache = new();
    private readonly ConcurrentDictionary<string, (float[] Peaks, (long Length, DateTime LastWriteUtc) File)> _peaksCache = new();
    private readonly SemaphoreSlim _semaphore = new(4); // 同時生成数を制限
    private readonly ILogger _logger = Log.CreateLogger<FileThumbnailService>();
    // Held so the timer is not collected; the service lives for the whole session.
    private readonly Timer _pruneTimer;

    public FileThumbnailService(DecoderRegistry decoders, ObjectTemplateService templates)
    {
        Decoders = decoders;
        Templates = templates;
        _pruneTimer = new Timer(_ => PruneCaches(), null, s_pruneInterval, s_pruneInterval);
        decoders.DecodersChanged += OnDecodersChanged;
    }

    internal DecoderRegistry Decoders { get; }

    internal ObjectTemplateService Templates { get; }

    public void Dispose()
    {
        Decoders.DecodersChanged -= OnDecodersChanged;
        _pruneTimer.Dispose();
    }

    // A file that nothing could read was cached with its size on the disk alone.
    private void OnDecodersChanged(object? sender, EventArgs e) => _mediaInfoCache.Clear();

    public int ThumbnailSize { get; } = 64;

    public Task<Bitmap?> GetThumbnailAsync(string filePath, CancellationToken cancellationToken = default)
        => GetThumbnailAsync(filePath, ThumbnailSize, cancellationToken);

    // A thumbnail that fits in a square of size pixels. kind is for a caller that knows what the file is, which its extension
    // does not always tell: ".ts" is also the one of source code.
    internal async Task<Bitmap?> GetThumbnailAsync(
        string filePath, int size, CancellationToken cancellationToken = default, MediaFileKind? kind = null)
    {
        DateTime lastWriteUtc = GetLastWriteTimeOrDefault(filePath);

        // キャッシュを確認
        if (TryGetCached(filePath, size, lastWriteUtc, out Bitmap? cached))
        {
            return cached;
        }

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            // 再度キャッシュを確認（競合回避）
            if (TryGetCached(filePath, size, lastWriteUtc, out cached))
            {
                return cached;
            }

            Bitmap? thumbnail = (kind ?? Decoders.FileExtensions.Classify(filePath)) switch
            {
                MediaFileKind.Image => await GenerateImageThumbnailAsync(filePath, size, cancellationToken),
                MediaFileKind.Video => await GenerateVideoThumbnailAsync(filePath, size, cancellationToken),
                _ when IsObjectTemplateFile(filePath) =>
                    await GenerateTemplateThumbnailAsync(filePath, size, cancellationToken),
                _ => null
            };

            if (thumbnail != null)
            {
                PruneThumbnailCacheIfNeeded();
                _cache[(filePath, size)] = new CachedThumbnail(new WeakReference<Bitmap>(thumbnail), lastWriteUtc);
            }

            return thumbnail;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to generate thumbnail for {FilePath}", filePath);
            return null;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public Task<MediaFileInfo?> GetMediaInfoAsync(string filePath, CancellationToken cancellationToken = default)
        => GetMediaInfoAsync(filePath, Decoders.FileExtensions.Classify(filePath), cancellationToken);

    internal async Task<MediaFileInfo?> GetMediaInfoAsync(string filePath, MediaFileKind kind, CancellationToken cancellationToken)
    {
        // A file listed while it was still being copied was probed partway, so a cached result holds
        // only while the file is unchanged.
        (long Length, DateTime LastWriteUtc) file = GetFileStampOrDefault(filePath);
        if (TryGetCachedMediaInfo(filePath, kind, file, out MediaFileInfo? cached))
            return cached;

        if (kind is not (MediaFileKind.Video or MediaFileKind.Audio))
            return null;

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            if (TryGetCachedMediaInfo(filePath, kind, file, out cached))
                return cached;

            var info = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ProbeMediaInfo(filePath, kind);
            }, cancellationToken);

            if (info != null)
            {
                _mediaInfoCache[(filePath, kind)] = (info, Environment.TickCount64, file);
                EvictMediaInfoCacheIfNeeded();
            }

            return info;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    // How loud a sound is along its length, or null for a file without one.
    internal async Task<float[]?> GetSoundPeaksAsync(string filePath, CancellationToken cancellationToken)
    {
        (long Length, DateTime LastWriteUtc) file = GetFileStampOrDefault(filePath);
        if (_peaksCache.TryGetValue(filePath, out var cached) && cached.File == file)
            return cached.Peaks;

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            float[]? peaks = await Task.Run(() => SoundPeaks.Read(Decoders, filePath, cancellationToken), cancellationToken);
            if (peaks != null)
            {
                if (_peaksCache.Count >= MaxPeaksCacheEntries)
                    _peaksCache.Clear();
                _peaksCache[filePath] = (peaks, file);
            }

            return peaks;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to read how loud {FilePath} is", filePath);
            return null;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private bool TryGetCachedMediaInfo(
        string filePath,
        MediaFileKind kind,
        (long Length, DateTime LastWriteUtc) file,
        [NotNullWhen(true)] out MediaFileInfo? info)
    {
        if (_mediaInfoCache.TryGetValue((filePath, kind), out var entry) && entry.File == file)
        {
            // LRU: 最終アクセス時刻を更新
            _mediaInfoCache.TryUpdate((filePath, kind), (entry.Info, Environment.TickCount64, entry.File), entry);
            info = entry.Info;
            return true;
        }

        info = null;
        return false;
    }

    private MediaFileInfo? ProbeMediaInfo(string filePath, MediaFileKind kind)
    {
        try
        {
            long fileSize = new FileInfo(filePath).Length;
            using MediaReader? reader = OpenForProbe(filePath, kind);
            if (reader == null)
                return new MediaFileInfo(null, null, null, null, null, null, null, null, fileSize);

            int? width = null, height = null;
            double? frameRate = null;
            string? videoCodec = null;
            TimeSpan? duration = null;

            if (reader.HasVideo)
            {
                var vi = reader.VideoInfo;
                width = vi.FrameSize.Width;
                height = vi.FrameSize.Height;
                frameRate = vi.FrameRate.ToDouble();
                videoCodec = vi.CodecName;
                duration = TimeSpan.FromSeconds(vi.Duration.ToDouble());
            }

            string? audioCodec = null;
            int? sampleRate = null;
            int? numChannels = null;

            if (reader.HasAudio)
            {
                var ai = reader.AudioInfo;
                audioCodec = ai.CodecName;
                sampleRate = ai.SampleRate;
                numChannels = ai.NumChannels;
                duration ??= TimeSpan.FromSeconds(ai.Duration.ToDouble());
            }

            return new MediaFileInfo(width, height, duration, frameRate, videoCodec, audioCodec, sampleRate, numChannels, fileSize);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get media info for {FilePath}", filePath);
            return null;
        }
    }

    // AVFoundation and Media Foundation both claim '.adts' as video and as audio, so the
    // classification can be wrong, and AVFReader throws outright when the one requested stream is absent.
    private MediaReader? OpenForProbe(string filePath, MediaFileKind kind)
    {
        MediaMode first = kind == MediaFileKind.Audio ? MediaMode.Audio : MediaMode.Video;
        MediaMode second = first == MediaMode.Video ? MediaMode.Audio : MediaMode.Video;

        return TryOpen(filePath, first) ?? TryOpen(filePath, second);

        MediaReader? TryOpen(string filePath, MediaMode mode)
        {
            try
            {
                return Decoders.OpenMediaFile(filePath, new MediaOptions(mode) { IsBackground = true });
            }
            catch
            {
                return null;
            }
        }
    }

    public bool CanGetMediaInfo(string filePath)
    {
        return Decoders.FileExtensions.Classify(filePath) is MediaFileKind.Video or MediaFileKind.Audio;
    }

    public bool IsMediaFile(string filePath)
    {
        return Decoders.FileExtensions.IsMedia(filePath);
    }

    /// <summary>
    /// Whether <paramref name="filePath"/> is an object template, whose thumbnail is the preview
    /// embedded when it was saved.
    /// </summary>
    /// <remarks>
    /// Scoped to the templates directory so browsing an unrelated folder of JSON does not parse
    /// every file looking for a template.
    /// </remarks>
    public bool IsObjectTemplateFile(string filePath)
        => IsObjectTemplateFile(filePath, Templates.DirectoryPath);

    internal bool IsObjectTemplateFile(string filePath, string templatesDirectoryPath)
    {
        if (!string.Equals(Path.GetExtension(filePath), ".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string canonicalDirectory;
        string canonicalTemplatesDirectory;
        try
        {
            string fullPath = Path.GetFullPath(filePath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            canonicalDirectory = FilePathComparison.ResolveCanonicalPath(directory);
            canonicalTemplatesDirectory = FilePathComparison.ResolveCanonicalPath(
                templatesDirectoryPath);
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            return false;
        }

        return FilePathComparison.IsSameOrDescendantCanonicalPath(
            canonicalTemplatesDirectory,
            canonicalDirectory);
    }

    private async Task<Bitmap?> GenerateImageThumbnailAsync(string filePath, int size, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (LoadedImage.IsSvg(UriHelper.CreateFromPath(filePath)))
                return DrawThumbnail(filePath, size, cancellationToken);

            using var stream = File.OpenRead(filePath);
            using var original = SKBitmap.Decode(stream);
            if (original == null)
                return null;

            cancellationToken.ThrowIfCancellationRequested();
            return ToThumbnail(original, size, cancellationToken);
        }, cancellationToken);
    }

    // An SVG has no pixels, so it is drawn at the size it gets here.
    private static Bitmap? DrawThumbnail(string filePath, int size, CancellationToken cancellationToken)
    {
        using LoadedImage drawing = LoadedImage.Open(UriHelper.CreateFromPath(filePath));
        float scale = Math.Min((float)size / drawing.Size.Width, (float)size / drawing.Size.Height);
        var fitted = new PixelSize(
            Math.Max(1, (int)(drawing.Size.Width * scale)), Math.Max(1, (int)(drawing.Size.Height * scale)));
        using Media.Bitmap? drawn = drawing.RasterizePicture(
            fitted, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        return drawn is null ? null : ToThumbnail(drawn.SKBitmap, size, cancellationToken);
    }

    // Every path funnels through here so nothing keeps a full-resolution bitmap alive: a directory
    // enumeration starts a load per file and each item holds its result strongly, so the size the
    // browser draws at is the size it retains.
    internal static Bitmap? ToThumbnail(SKBitmap source, int size, CancellationToken cancellationToken)
    {
        float scale = Math.Min((float)size / source.Width, (float)size / source.Height);
        int newWidth = Math.Max(1, (int)(source.Width * scale));
        int newHeight = Math.Max(1, (int)(source.Height * scale));

        // The color space makes this convert a frame that is in another one, such as that of an HDR video.
        using var resized = source.Resize(
            new SKImageInfo(newWidth, newHeight, SKImageInfo.PlatformColorType, SKAlphaType.Premul, SKColorSpace.CreateSrgb()),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        if (resized == null)
            return null;

        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);

        cancellationToken.ThrowIfCancellationRequested();

        using var memStream = new MemoryStream();
        data.SaveTo(memStream);
        memStream.Position = 0;

        return new Bitmap(memStream);
    }

    private async Task<Bitmap?> GenerateVideoThumbnailAsync(string filePath, int size, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var options = new MediaOptions(MediaMode.Video) { IsBackground = true };
                using var reader = Decoders.OpenMediaFile(filePath, options);
                if (reader == null || !reader.HasVideo)
                    return null;

                // 最初のフレームを読み取る
                if (!reader.ReadVideo(0, out var bmpRef) || bmpRef == null)
                    return null;

                using (bmpRef)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return ToThumbnail(bmpRef.Value.SKBitmap, size, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to generate video thumbnail for {FilePath}", filePath);
                return null;
            }
        }, cancellationToken);
    }

    private async Task<Bitmap?> GenerateTemplateThumbnailAsync(string filePath, int size, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (Templates.TryLoadFromFile(filePath)?.Preview is not { Length: > 0 } preview)
                    return null;

                using var decoded = SKBitmap.Decode(preview);
                if (decoded == null)
                    return null;

                cancellationToken.ThrowIfCancellationRequested();
                return ToThumbnail(decoded, size, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read the template preview of {FilePath}", filePath);
                return null;
            }
        }, cancellationToken);
    }

    private void PruneCaches()
    {
        PruneThumbnailCacheIfNeeded();
        EvictMediaInfoCacheIfNeeded();
    }

    // Rewriting a file keeps its path, so the timestamp is what separates a hit from a stale entry;
    // without it an overwritten template or image serves its old thumbnail for the whole session.
    private bool TryGetCached(string filePath, int size, DateTime lastWriteUtc, out Bitmap? thumbnail)
    {
        if (_cache.TryGetValue((filePath, size), out CachedThumbnail entry)
            && entry.LastWriteUtc == lastWriteUtc
            && entry.Bitmap.TryGetTarget(out Bitmap? cached))
        {
            thumbnail = cached;
            return true;
        }

        thumbnail = null;
        return false;
    }

    private static DateTime GetLastWriteTimeOrDefault(string filePath)
    {
        try
        {
            return File.GetLastWriteTimeUtc(filePath);
        }
        catch
        {
            return default;
        }
    }

    private static (long Length, DateTime LastWriteUtc) GetFileStampOrDefault(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : default;
        }
        catch
        {
            return default;
        }
    }

    private void PruneThumbnailCacheIfNeeded()
    {
        // 死んだ WeakReference エントリを除去
        foreach (var kvp in _cache)
        {
            if (!kvp.Value.Bitmap.TryGetTarget(out _))
            {
                _cache.TryRemove(kvp.Key, out _);
            }
        }

        // プルーニング後もサイズ上限を超えている場合、キャッシュをクリア
        if (_cache.Count > MaxThumbnailCacheEntries)
        {
            _cache.Clear();
        }
    }

    private void EvictMediaInfoCacheIfNeeded()
    {
        if (_mediaInfoCache.Count <= MaxMediaInfoCacheEntries)
            return;

        // LRU: 最終アクセスが古いエントリから削除して容量の75%まで減らす
        int targetCount = MaxMediaInfoCacheEntries * 3 / 4;
        var entriesToRemove = _mediaInfoCache
            .OrderBy(kvp => kvp.Value.LastAccessTicks)
            .Take(_mediaInfoCache.Count - targetCount)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in entriesToRemove)
        {
            _mediaInfoCache.TryRemove(key, out _);
        }
    }

    public bool CanGenerateThumbnail(string filePath)
        => Decoders.FileExtensions.Classify(filePath) is MediaFileKind.Image or MediaFileKind.Video
           || IsObjectTemplateFile(filePath);

    public void ClearCache()
    {
        _cache.Clear();
        _mediaInfoCache.Clear();
        _peaksCache.Clear();
    }
}
