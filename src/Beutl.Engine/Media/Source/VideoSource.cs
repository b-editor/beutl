using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.Media.Proxy;
using Microsoft.Extensions.Logging;

namespace Beutl.Media.Source;

[JsonConverter(typeof(VideoSourceJsonConverter))]
[SuppressResourceClassGeneration]
public sealed class VideoSource : MediaSource
{
    private static readonly ILogger s_logger = Log.CreateLogger<VideoSource>();
    public override void ReadFrom(Uri uri)
    {
        if (!uri.IsFile) throw new NotSupportedException("Only file URIs are supported.");
        // A relink can switch back to a file that was replaced since other sources opened it, so read the
        // file switched to afresh instead of joining their readers.
        if (HasUri && Uri != uri) SharedMediaReaders.Shared.Invalidate(uri);
        Uri = uri;
    }

    public override Resource ToResource(CompositionContext context)
        => ToResource(context, VideoDeinterlaceOptions.Default);

    internal Resource ToResource(CompositionContext context, VideoDeinterlaceOptions deinterlace)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, deinterlace, ref versionBumped);
        return resource;
    }

    internal override void InvalidateResourceCache()
    {
        // The file may have changed on disk, so reloading resources must not join readers opened before.
        if (HasUri) SharedMediaReaders.Shared.Invalidate(Uri);
        base.InvalidateResourceCache();
    }

    public new sealed class Resource : MediaSource.Resource
    {
        private MediaReader? _reader;
        private Resource? _traceOriginal;
        private Ref<Bitmap>? _offlineBitmap;
        private Uri? _loadedUri;
        private DecoderRegistry? _loadedDecoders;
        private long _loadedDecodersVersion;
        private bool _loadedPreferProxy;
        private ProxyPreset _loadedPreferredProxyPreset;
        private VideoDeinterlaceOptions _loadedDeinterlace;
        private long _loadedProxyResolverVersion;
        // Normalized source key (ProxyFingerprint.AbsolutePath) used to observe proxy-version bumps for
        // this source. Kept as the path key, not a live fingerprint, so a missing original still tracks
        // versions and reopens when a proxy is registered for its path.
        private string? _proxyVersionSource;
        private long _observedProxyStoreVersion;
        // The frames around the moment that is drawn, once a video has something to interpolate.
        private VideoFramePair? _pair;
        private CancellationToken _cancellationToken;

        public MediaTime Duration { get; private set; }

        public Rational FrameRate { get; private set; }

        public PixelSize FrameSize { get; private set; }

        public PixelSize LogicalFrameSize { get; private set; }

        public ProxyResolution? ProxyResolution { get; private set; }

        public VideoColorTags OriginalColorTags => ProxyResolution?.OriginalColorTags ?? _reader?.VideoInfo.ColorTags ?? default;

        internal BitmapColorSpace GetOriginalColorSpace(BitmapColorSpace frameColorSpace)
        {
            if (ProxyResolution is null && _reader?.VideoInfo.HasIccProfile == true)
                return frameColorSpace;

            VideoColorTags tags = OriginalColorTags;
            return ProxyResolution?.OriginalColorSpace
                ?? BitmapColorSpaceMapping.BuildTargetColorSpace(tags.Transfer, tags.Primaries);
        }

        public DeinterlaceApplicationStatus DeinterlaceStatus => _reader?.VideoInfo.DeinterlaceStatus ?? DeinterlaceApplicationStatus.Off;

        public float SupplyDensity => ProxyResolution?.SupplyDensity ?? 1f;

        public MediaReader? MediaReader => _reader;

        internal long ThumbnailProxyVersion => _loadedProxyResolverVersion;

        public bool IsOffline => _offlineBitmap != null;

        internal VideoDeinterlaceOptions LoadedDeinterlace => _loadedDeinterlace;

        // Keep the original reader across traced frames. The regular preview continues using its proxy,
        // including when the file is unavailable and the proxy is the only picture left.
        internal Resource ForAlphaTrace()
        {
            if (ProxyResolution is null || GetOriginal() is not VideoSource source || source.Uri != _loadedUri)
                return this;

            _traceOriginal ??= source.ToResource(new CompositionContext(MediaTime.Zero)
            {
                Decoders = _loadedDecoders,
                PreferProxy = false,
            }, _loadedDeinterlace);
            return _traceOriginal.IsOffline ? this : _traceOriginal;
        }

        private long GetFrameCount()
        {
            long frameCount = MediaReader?.VideoInfo.NumFrames ?? 0;
            // Duration metadata can be rounded slightly above a frame boundary without adding another frame.
            return frameCount > 0 ? frameCount : Duration.ToFrame(FrameRate, MidpointRounding.AwayFromZero);
        }

        // The moment that position is at, which is a frame itself at one, before the first and from the last one on.
        internal FrameMoment GetMoment(MediaTime position)
        {
            int nearest = Math.Max(0, GetFrameIndex(position));
            if (IsOffline || position <= MediaTime.Zero || FrameRate.Numerator <= 0 || FrameRate.Denominator <= 0
                || FrameRate.Numerator > int.MaxValue)
            {
                return new FrameMoment(nearest, 0);
            }

            var rate = new Rational(FrameRate.Numerator * FrameMoment.Phases, FrameRate.Denominator);
            (long frame, long phase) = Math.DivRem(position.ToFrame(rate, MidpointRounding.AwayFromZero), FrameMoment.Phases);
            return frame > FrameMoment.MaxFrame || (GetFrameCount() is > 0 and long count && frame >= count - 1)
                ? new FrameMoment(nearest, 0)
                : new FrameMoment((int)frame, (int)phase);
        }

        public int GetFrameIndex(MediaTime position)
        {
            // A reader that reports no frame rate has one frame to show.
            if (FrameRate.Numerator <= 0 || FrameRate.Denominator <= 0)
                return 0;

            long frame = position.ToFrame(FrameRate, MidpointRounding.AwayFromZero);
            long frameCount = GetFrameCount();

            // Keep nearest-frame sampling, but the last frame remains visible for its whole interval.
            // At higher output rates, rounding alone would request EOF half a source frame too early.
            if (frameCount > 0 && frame == frameCount
                && (position < MediaTime.FromFrames(frameCount, FrameRate)
                    || DeinterlaceStatus == DeinterlaceApplicationStatus.Applied && position < Duration))
                frame--;

            return (int)frame;
        }

        public bool Read(int frame, [NotNullWhen(true)] out Ref<Bitmap>? bitmap)
        {
            if (!IsDisposed && _offlineBitmap is { } offline)
            {
                bitmap = offline.Clone();
                return true;
            }
            if (IsDisposed || _reader == null)
            {
                bitmap = null;
                return false;
            }

            return _reader.ReadVideo(frame, out bitmap);
        }

        // Reads what is shown at the moment of interpolation, or frame, the nearest one, where that is not there yet or nothing moves.
        internal bool Read(int frame, in VideoInterpolation interpolation, bool waits, [NotNullWhen(true)] out Ref<Bitmap>? bitmap)
        {
            if (TryInterpolate(interpolation, waits, out VideoFramePair? pair))
            {
                pair.TryGetMade(interpolation.Kind, interpolation.Moment.Phase, out Ref<Bitmap>? made);
                bitmap = made!.Clone();
                return true;
            }

            // From the pair, as the reader is past the first of the two by now.
            return pair != null && pair.TryRead(frame, out bitmap) || Read(frame, out bitmap);
        }

        // The matte of what is shown there, from the mattes of the two frames around it, or null where that is one of the two frames.
        internal BackgroundMatte? InterpolateMatte(
            in VideoInterpolation interpolation, bool waits, BackgroundMatte before, BackgroundMatte after)
        {
            if (!TryInterpolate(interpolation, waits, out VideoFramePair? pair))
                return null;
            return interpolation.Kind == FrameInterpolation.Blend
                ? FrameMixer.Mix(before, after, interpolation.Moment.Phase)
                : _loadedDecoders?.FrameInterpolation?.FindMatte(CreateRequest(interpolation, waits), pair, before, after);
        }

        // Has pair keep the picture at the moment of interpolation. False where there is none, as the moment is a frame, or as what is to
        // make the picture is not there yet.
        private bool TryInterpolate(in VideoInterpolation interpolation, bool waits, out VideoFramePair pair)
        {
            pair = null!;
            if (IsDisposed || _reader == null || interpolation.Kind == FrameInterpolation.None)
                return false;

            pair = _pair ??= new VideoFramePair(number => Read(number, out Ref<Bitmap>? read) ? read : null);
            (int frame, int phase) = interpolation.Moment;
            pair.MoveTo(frame);
            if (phase == 0)
                return false;
            if (pair.TryGetMade(interpolation.Kind, phase, out Ref<Bitmap>? kept))
            {
                if (!waits && interpolation.Kind != FrameInterpolation.Blend)
                    _loadedDecoders?.FrameInterpolation?.Reused(new PixelSize(kept.Value.Width, kept.Value.Height));
                return true;
            }

            if (interpolation.Kind == FrameInterpolation.Blend)
            {
                if (pair.Change != FrameChange.Motion)
                    return false;
                pair.Keep(interpolation.Kind, phase, Ref<Bitmap>.Create(FrameMixer.Mix(pair.Before!, pair.After!, phase)));
                return true;
            }

            if (_loadedUri is not { IsFile: true }
                || _loadedDecoders?.FrameInterpolation?.FindFrames(CreateRequest(interpolation, waits), pair) is not { } made)
            {
                return false;
            }

            foreach (InterpolatedFrame item in made)
                pair.Keep(interpolation.Kind, item.Phase, item.Picture);
            return pair.TryGetMade(interpolation.Kind, phase, out _);
        }

        private FrameInterpolationRequest CreateRequest(in VideoInterpolation interpolation, bool waits)
            => new(
                new MediaFrame(_loadedUri!.LocalPath, interpolation.Moment.Frame, _loadedDeinterlace), interpolation.Moment.Phase,
                interpolation.Step, interpolation.Folder, waits, _cancellationToken);

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
            => Reconcile((VideoSource)obj, context, VideoDeinterlaceOptions.Default, ref versionBumped);

        internal void Reconcile(VideoSource videoSource, CompositionContext context, VideoDeinterlaceOptions deinterlace, ref bool versionBumped)
        {
            base.Reconcile(videoSource, context, ref versionBumped);
            _cancellationToken = context.CancellationToken;
            deinterlace = deinterlace.Normalize();
            IProxyResolver? proxyResolver = context.PreferProxy ? context.Decoders?.ProxyResolver : null;
            RefreshProxyVersionSource(videoSource, proxyResolver);
            // Compare only THIS source's proxy version so a proxy change to another
            // source does not force this reader to reopen.
            long proxyResolverVersion = GetSourceVersion(proxyResolver, _proxyVersionSource);

            // Load media reader if URI or proxy preference changed.
            if (NeedsReload(videoSource, context, proxyResolverVersion, deinterlace))
            {
                var decoders = context.Decoders ?? throw new InvalidOperationException("Opening video requires a decoder registry.");
                _loadedDecodersVersion = decoders.Version;
                _traceOriginal?.Dispose();
                _traceOriginal = null;
                _pair?.Clear();
                _reader?.Dispose();
                _reader = null;
                ProxyResolution = null;
                _offlineBitmap?.Dispose();
                _offlineBitmap = null;

                // Refresh the per-source key for the current URI, then re-read this source's version so
                // the reload baseline matches the new source. A missing original cannot be fingerprinted,
                // but ResolveComparableKey still yields the path key the store bumps, so an offline reader
                // observes a proxy that is registered for its path after it opened.
                _proxyVersionSource = ResolveProxyVersionSource(videoSource, context);
                proxyResolverVersion = GetSourceVersion(proxyResolver, _proxyVersionSource);

                if (!TryOpenReader(videoSource, context, proxyResolverVersion, decoders, deinterlace))
                {
                    versionBumped = true;
                    return;
                }

                var reader = _reader;
                // Audio-only containers can open successfully without exposing VideoInfo. Reject
                // the reader before reading metadata.
                if (!reader.HasVideo)
                {
                    SetOffline(videoSource, context, proxyResolverVersion, deinterlace);
                    versionBumped = true;
                    return;
                }

                ProxyResolution = reader.ProxyResolution;

                Duration = MediaTime.FromSeconds(reader.VideoInfo.Duration.ToDouble());
                FrameRate = reader.VideoInfo.FrameRate;
                FrameSize = reader.VideoInfo.FrameSize;
                LogicalFrameSize = ProxyResolution?.OriginalLogicalFrameSize ?? FrameSize;
                RecordLoadedState(videoSource, context, proxyResolverVersion, deinterlace);

                if (!versionBumped)
                {
                    Version++;
                    versionBumped = true;
                }
            }
        }

        // A symlink that cannot be followed is keyed by its own path, but the store bumps its target's once the target
        // is back. Reading the key touches the file system, so it waits until the store has something new to report.
        private void RefreshProxyVersionSource(VideoSource videoSource, IProxyResolver? proxyResolver)
        {
            if (proxyResolver is null || proxyResolver.StoreVersion == _observedProxyStoreVersion) return;

            _observedProxyStoreVersion = proxyResolver.StoreVersion;
            // A target that cannot be read says nothing about the key, and its proxies stay indexed under the known one.
            if (_proxyVersionSource != null && videoSource.HasUri && videoSource.Uri.IsFile
                && ProxyFingerprint.TryFromFile(videoSource.Uri.LocalPath, out ProxyFingerprint fingerprint))
            {
                _proxyVersionSource = fingerprint.AbsolutePath;
            }
        }

        private static long GetSourceVersion(IProxyResolver? proxyResolver, string? proxyVersionSource)
        {
            return proxyResolver is not null && proxyVersionSource is { } source
                ? proxyResolver.GetSourceVersion(source)
                : 0;
        }

        private bool NeedsReload(VideoSource videoSource, CompositionContext context, long proxyResolverVersion, VideoDeinterlaceOptions deinterlace)
        {
            return videoSource.HasUri && (_loadedUri != videoSource.Uri
                    || _loadedDecoders != context.Decoders
                    // Another decoder may be able to open what none could before.
                    || (IsOffline && _loadedDecodersVersion != context.Decoders?.Version)
                    || ReloadRequested
                    || _loadedPreferProxy != context.PreferProxy
                    || _loadedPreferredProxyPreset != context.PreferredProxyPreset
                    || _loadedDeinterlace != deinterlace
                    || _loadedProxyResolverVersion != proxyResolverVersion);
        }

        private static string? ResolveProxyVersionSource(VideoSource videoSource, CompositionContext context)
        {
            return context.PreferProxy && videoSource.Uri.IsFile
                ? ProxyFingerprint.TryFromFile(videoSource.Uri.LocalPath, out ProxyFingerprint sourceFingerprint)
                    ? sourceFingerprint.AbsolutePath
                    : ProxyFingerprint.ResolveComparableKey(videoSource.Uri.LocalPath)
                : null;
        }

        // A failed open still records the inputs it was attempted with, so an unchanged source is not
        // reopened on every update.
        [MemberNotNullWhen(true, nameof(_reader))]
        private bool TryOpenReader(VideoSource videoSource, CompositionContext context, long proxyResolverVersion,
            DecoderRegistry decoders, VideoDeinterlaceOptions deinterlace)
        {
            try
            {
                var options = new MediaOptions(MediaMode.Video)
                {
                    PreferProxy = context.PreferProxy,
                    PreferredProxyPreset = context.PreferredProxyPreset,
                    Deinterlace = deinterlace,
                    IsBackground = context.IsThumbnail,
                    VideoThumbnailHeight = context.VideoThumbnailHeight,
                };
                string path = videoSource.Uri.LocalPath;
                // Encoding keeps its own reader; other resources share the file's readers. The key includes this
                // source's proxy version, so an original opened because no proxy resolved is shared only until a
                // proxy is registered. A reader without video never serves others.
                _reader = context.DisableResourceShare || context.IsThumbnail
                    ? MediaReader.Open(path, options, decoders)
                    : SharedMediaReaders.Shared.Open(
                        SharedMediaReaders.Key.ForFile(decoders, path, MediaMode.Video, context.PreferProxy,
                            context.PreferProxy ? context.PreferredProxyPreset : default, proxyResolverVersion, deinterlace),
                        () => MediaReader.Open(path, options, decoders),
                        opened => opened.HasVideo);
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Failed to open video source '{File}'.", videoSource.Uri?.LocalPath);
                SetOffline(videoSource, context, proxyResolverVersion, deinterlace);
                return false;
            }

            return true;
        }

        private void SetOffline(VideoSource videoSource, CompositionContext context, long proxyResolverVersion, VideoDeinterlaceOptions deinterlace)
        {
            _reader?.Dispose();
            _reader = null;
            _offlineBitmap = Ref<Bitmap>.Create(OfflineMediaPlaceholder.CreateBitmap(videoSource.Uri));
            FrameSize = LogicalFrameSize = OfflineMediaPlaceholder.Size;
            Duration = MediaTime.Zero;
            FrameRate = new Rational(30, 1);
            Version++;
            RecordLoadedState(videoSource, context, proxyResolverVersion, deinterlace);
        }

        private void RecordLoadedState(VideoSource videoSource, CompositionContext context, long proxyResolverVersion, VideoDeinterlaceOptions deinterlace)
        {
            _loadedUri = videoSource.Uri;
            _loadedDecoders = context.Decoders;
            _loadedPreferProxy = context.PreferProxy;
            _loadedPreferredProxyPreset = context.PreferredProxyPreset;
            _loadedDeinterlace = deinterlace;
            _loadedProxyResolverVersion = proxyResolverVersion;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            _traceOriginal?.Dispose();
            _traceOriginal = null;
            _pair?.Dispose();
            _pair = null;
            _reader?.Dispose();
            _reader = null;
            _offlineBitmap?.Dispose();
            _offlineBitmap = null;
        }
    }
}
