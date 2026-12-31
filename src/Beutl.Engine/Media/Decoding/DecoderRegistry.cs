using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Media.Proxy;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Media.Decoding;

public sealed class DecoderRegistry
{
    private static readonly ILogger s_logger = Log.CreateLogger("DecoderRegistry");
    private static long s_nextId;
    private readonly List<IDecoderInfo> _registered = [];
    private readonly List<IDecoderInfo> _ordered = [];
    private readonly object _lock = new();
    private readonly ExtensionConfig _configuration;
    private long _version;

    internal Lock RegistrationLock { get; } = new();
    internal long CacheId { get; } = Interlocked.Increment(ref s_nextId);
    internal long Version => Volatile.Read(ref _version);

    private IProxyResolver? _proxyResolver;
    private Html.IHtmlPageProvider? _htmlPages;
    private Mattes.IBackgroundMatteProvider? _backgroundMattes;
    private Audio.VoiceIsolation.IVoiceIsolationProvider? _voiceIsolation;
    private Interpolation.IFrameInterpolationProvider? _frameInterpolation;

    // Written from the UI thread (ProxyMediaServices construction / ReinitializeStore) and read
    // unsynchronized on background decode threads. Volatile access gives the store-root swap prompt
    // cross-thread visibility so a decode thread cannot keep reading a register-cached old resolver
    // (notably on ARM64) after the swap.
    public IProxyResolver? ProxyResolver
    {
        get => Volatile.Read(ref _proxyResolver);
        set => Volatile.Write(ref _proxyResolver, value);
    }

    /// <summary>
    /// Draws the pages of HTML clips. Null where the host has no browser to draw them with; a clip then reports that
    /// and draws nothing.
    /// </summary>
    public Html.IHtmlPageProvider? HtmlPages
    {
        get => Volatile.Read(ref _htmlPages);
        set => Volatile.Write(ref _htmlPages, value);
    }

    /// <summary>
    /// Finds the subjects of pictures for the effect that removes their background. Null where the host has no model for it; the effect
    /// then leaves the pictures as they are.
    /// </summary>
    public Mattes.IBackgroundMatteProvider? BackgroundMattes
    {
        get => Volatile.Read(ref _backgroundMattes);
        set => Volatile.Write(ref _backgroundMattes, value);
    }

    // Isolates voices for the effect that reduces noise. Null where the host has no model for it; the effect then leaves the sound as it is.
    internal Audio.VoiceIsolation.IVoiceIsolationProvider? VoiceIsolation
    {
        get => Volatile.Read(ref _voiceIsolation);
        set => Volatile.Write(ref _voiceIsolation, value);
    }

    // Makes frames from the motion between those of a video. Null where the host cannot; the video then shows the nearest one.
    internal Interpolation.IFrameInterpolationProvider? FrameInterpolation
    {
        get => Volatile.Read(ref _frameInterpolation);
        set => Volatile.Write(ref _frameInterpolation, value);
    }

    /// <summary>
    /// Raised after the set or priority of registered decoders changed, or what one of them can open.
    /// </summary>
    /// <remarks>
    /// Raised outside <c>_lock</c> so a handler may call back into the registry.
    /// </remarks>
    public event EventHandler? DecodersChanged;

    public DecoderRegistry(ExtensionConfig configuration)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        FileExtensions = new DecoderFileExtensions(this);
        _configuration.DecoderPriority.CollectionChanged += OnPriorityChanged;
    }

    public DecoderFileExtensions FileExtensions { get; }

    private void OnPriorityChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Invalidate();

    // Has what depends on the decoders asked of them again, such as media that none could open. A registered one can open more once the
    // library it needs is installed.
    internal void Invalidate()
    {
        lock (_lock)
        {
            _ordered.Clear();
            _version++;
        }
        DecodersChanged?.Invoke(this, EventArgs.Empty);
    }

    public IEnumerable<IDecoderInfo> EnumerateDecoder()
    {
        lock (_lock)
        {
            if (_ordered.Count == 0)
            {
                IDecoderInfo[] preferred = _configuration.DecoderPriority.Select(v => v.Type)
                    .Where(v => v != null)
                    .Select(t => _registered.FirstOrDefault(v => v.GetType() == t))
                    .Where(v => v != null)
                    .ToArray()!;

                _ordered.AddRange(preferred);

                _ordered.AddRange(_registered.Except(preferred));
            }

            // Snapshot: callers enumerate after the lock is released, and a registration or priority change can clear
            // _ordered from another thread.
            return _ordered.ToArray();
        }
    }

    public MediaReader? OpenMediaFile(string file, MediaOptions options)
    {
        // Proxy is best-effort and must never break original playback: any proxy-side fault
        // degrades to the original-decode path below. A generated proxy has no audio, so substitute it
        // only for video-only opens; an Audio/AudioVideo request keeps reading the original audio track.
        if (options.PreferProxy && options.StreamsToLoad == MediaMode.Video && ProxyResolver is { } resolver
            && TryOpenProxy(file, options, resolver) is { } proxyReader)
        {
            return proxyReader;
        }

        // The original decode can only succeed if the file is present; when a PreferProxy open reached
        // here because the original was moved/deleted and no proxy resolved, skip it so the caller gets
        // a clean null (FileNotFound) instead of a decoder-specific open failure.
        return File.Exists(file) ? OpenOriginal(file, options) : null;
    }

    private MediaReader? OpenOriginal(string file, MediaOptions options)
    {
        var decoders = GuessDecoder(file);
        var deinterlace = options.StreamsToLoad.HasFlag(MediaMode.Video)
            ? options.Deinterlace.Normalize()
            : VideoDeinterlaceOptions.Default;
        if (deinterlace == VideoDeinterlaceOptions.Default)
        {
            if (options.Deinterlace != deinterlace)
                options = options with { Deinterlace = deinterlace };
            foreach (IDecoderInfo decoder in decoders)
            {
                if (decoder.Open(file, options) is { } reader)
                    return reader;
            }
            if (decoders.Length > 0 && options.StreamsToLoad == MediaMode.AudioVideo)
            {
                s_logger.LogWarning(
                    "Failed to open media file '{File}' with any registered decoder ({DecoderCount} tried).",
                    file,
                    decoders.Length);
            }
            return null;
        }

        // Native metadata can describe the opening frames of mixed footage. Prefer a decoder that
        // can honor the selected mode throughout the stream.
        bool force = deinterlace.Mode == DeinterlaceMode.On;
        var candidates = decoders.OrderByDescending(decoder => decoder.Capabilities.Supports(deinterlace));
        MediaReader? fallback = null;
        foreach (IDecoderInfo decoder in candidates)
        {
            bool capable = decoder.Capabilities.Supports(deinterlace);
            if (!capable && fallback is { HasVideo: true })
                continue;
            if (TryOpenDecoder(decoder, file, options) is not { } reader)
                continue;

            if (capable && reader.HasVideo)
            {
                var info = reader.VideoInfo;
                if (info.DeinterlaceStatus == DeinterlaceApplicationStatus.Applied
                    || (!force && info.DeinterlaceStatus == DeinterlaceApplicationStatus.NotNeededProgressive))
                {
                    fallback?.Dispose();
                    return reader;
                }

                // Try the next decoder when the requested processing could not be configured.
                reader.Dispose();
                continue;
            }

            if (fallback == null || (reader.HasVideo && !fallback.HasVideo))
            {
                fallback?.Dispose();
                fallback = reader;
            }
            else
            {
                reader.Dispose();
            }
        }

        if (fallback is { HasVideo: true })
            return WithFallbackStatus(fallback, deinterlace);

        // A filter can fail to initialize for a file that the same decoder can play unfiltered.
        var unfiltered = options with { Deinterlace = VideoDeinterlaceOptions.Default };
        foreach (IDecoderInfo decoder in decoders)
        {
            if (!decoder.Capabilities.Supports(deinterlace) || TryOpenDecoder(decoder, file, unfiltered) is not { } reader)
                continue;
            if (reader.HasVideo)
            {
                fallback?.Dispose();
                return WithFallbackStatus(reader, deinterlace);
            }
            if (fallback is null)
                fallback = reader;
            else
                reader.Dispose();
        }

        if (fallback is null && decoders.Length > 0 && options.StreamsToLoad == MediaMode.AudioVideo)
        {
            s_logger.LogWarning(
                "Failed to open media file '{File}' with any registered decoder ({DecoderCount} tried).",
                file,
                decoders.Length);
        }

        return fallback;
    }

    private static MediaReader? TryOpenDecoder(IDecoderInfo decoder, string file, MediaOptions options)
    {
        try
        {
            return decoder.Open(file, options);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "{Decoder} failed to open '{File}'.", decoder.Name, file);
            return null;
        }
    }

    private static MediaReader WithFallbackStatus(MediaReader reader, VideoDeinterlaceOptions options)
    {
        if (!reader.HasVideo) return reader;
        var info = reader.VideoInfo;
        var status = options.GetFallbackStatus(info.DetectedFieldOrder);
        return info.DeinterlaceStatus == status
            ? reader
            : new VideoStreamInfoReader(reader, info with { DeinterlaceStatus = status });
    }

    // Returns null, with the pin released, when no proxy resolves or opens; a proxy-side fault is logged
    // and also returns null.
    private MediaReader? TryOpenProxy(string file, MediaOptions options, IProxyResolver resolver)
    {
        IDisposable? pin = null;
        try
        {
            var sourceUri = ToFileUri(file);
            var deinterlace = options.Deinterlace.Normalize();
            if (resolver.Resolve(sourceUri, options.PreferredProxyPreset, deinterlace) is { } resolution
                && resolution.Deinterlace == deinterlace
                && (deinterlace.Mode == DeinterlaceMode.Off
                    || resolution.DeinterlaceStatus == DeinterlaceApplicationStatus.Applied
                    || deinterlace.Mode == DeinterlaceMode.Auto
                    && resolution.DeinterlaceStatus == DeinterlaceApplicationStatus.NotNeededProgressive))
            {
                pin = resolver.Pin(resolution);
                var proxyOptions = options with { PreferProxy = false, Deinterlace = VideoDeinterlaceOptions.Default };
                foreach (IDecoderInfo decoder in GuessDecoder(resolution.AbsoluteProxyFilePath))
                {
                    if (decoder.Open(resolution.AbsoluteProxyFilePath, proxyOptions) is { } reader)
                    {
                        return new ProxyMediaReader(reader, pin, resolution);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(
                ex,
                "Proxy resolution or open failed for '{File}'; falling back to the original media.",
                file);
        }

        pin?.Dispose();
        return null;
    }

    // The resolver matches the LocalPath of this URI with the path ProxyFingerprint.FromFile stored.
    internal static Uri ToFileUri(string file) => UriHelper.CreateFromPath(Path.GetFullPath(file));

    public IDecoderInfo[] GuessDecoder(string file)
    {
        return EnumerateDecoder().Where(i => i.IsSupported(file)).ToArray();
    }

    public void Register(IDecoderInfo decoder)
    {
        lock (_lock)
        {
            _ordered.Clear();
            _registered.Add(decoder);
            _version++;
        }

        DecodersChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool Unregister(IDecoderInfo decoder)
    {
        bool removed;
        lock (_lock)
        {
            removed = _registered.Remove(decoder);
            if (removed)
            {
                _ordered.Clear();
                _version++;
            }
        }

        if (removed)
        {
            DecodersChanged?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }
}
