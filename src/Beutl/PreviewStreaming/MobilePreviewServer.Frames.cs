using System.Runtime.InteropServices;
using System.Threading.Channels;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using Bitmap = Beutl.Media.Bitmap;
using BitmapInterpolationMode = Avalonia.Media.Imaging.BitmapInterpolationMode;

namespace Beutl.PreviewStreaming;

internal interface IPreviewEncoder : IDisposable
{
    bool Relayed { get; }

    bool Background { get; }

    Task<Task<byte[]>> BeginEncodeAsync(ReadOnlyMemory<byte> pixels, bool keyFrame, CancellationToken cancellationToken);
}

internal sealed partial class MobilePreviewServer
{
    private readonly Channel<bool> _updates = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Stopwatch _mediaClock = Stopwatch.StartNew();
    private PendingFrame? _latest;
    // Counts published frames, so coding a paused frame again can be told apart from coding a new one.
    private long _published;
    private bool _hdrUnavailable;
    private int _keyFrame = 1;
    private Func<int, int, bool, StreamSettings, IPreviewEncoder> _createEncoder = static (width, height, hdr, settings) => new Encoder(width, height, hdr, settings);

    private void RequestKeyFrame()
    {
        Interlocked.Exchange(ref _keyFrame, 1);
        _updates.Writer.TryWrite(true);
    }

    // Called with _gate held. Every viewer shares one encoder per dynamic range, so while any viewer can be reached
    // only through a TURN relay, or keeps losing packets on a direct path, all of them get the relayed stream.
    private bool UsesRelayedSettings()
    {
        var now = _mediaClock.Elapsed;
        return _peers.Any(peer => peer.Value.Relayed
            || (_congestion.TryGetValue(peer.Key, out var backoff) && backoff.IsCongested(now)));
    }

    // Called with _gate held. The best quality that any viewer asks for goes to all of them, so a viewer that asks for
    // less never lowers what another viewer gets. The reduced one is the relayed stream on any path.
    private StreamSettings CurrentSettings()
    {
        var quality = _peers.Keys.Select(id => _qualities.GetValueOrDefault(id, RemotePreviewQuality.Full))
            .DefaultIfEmpty(RemotePreviewQuality.Full).Min();
        return new(quality == RemotePreviewQuality.Reduced || UsesRelayedSettings(), quality == RemotePreviewQuality.Background);
    }

    // Called with _gate held; null removes the viewer.
    private void SetViewer(string id, Viewer? viewer)
    {
        var before = CurrentSettings();
        if (viewer is { } value) _peers[id] = value;
        else
        {
            _peers.Remove(id);
            _congestion.Remove(id);
        }
        // A paused frame is sent again at the better settings once the last viewer that held the stream back has gone.
        if (before != CurrentSettings()) _updates.Writer.TryWrite(true);
    }

    // The quality a viewer asks for. It may be set before the viewer's first offer, and holds until the viewer leaves.
    // A change starts the stream again from a key frame at the new settings.
    internal void SetQuality(string id, RemotePreviewQuality quality)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            var before = CurrentSettings();
            _qualities[id] = quality;
            if (before != CurrentSettings()) RequestKeyFrame();
        }
    }

    // The settings the shared encoders use now, for tests.
    internal StreamSettings Settings
    {
        get { lock (_gate) return CurrentSettings(); }
    }

    internal void Publish(Ref<Bitmap>? image, UIToneMappingOperator toneMapping, float exposure, bool playing, double time = 0, long playbackId = 0)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || _relayClients.Length == 0) return;
            if (image?.TryClone() is not { } reference) return;
            // Republishing a frame (for a new viewer or tone mapping) must not rewind audio.
            double clock = _latest is { } previous && previous.Time == time
                && previous.PlaybackId == playbackId && previous.Playing == playing
                ? previous.Clock : _mediaClock.Elapsed.TotalSeconds;
            _latest?.Dispose();
            _latest = new(reference, toneMapping, exposure, playing, time, playbackId, clock);
            _published++;
            _updates.Writer.TryWrite(true);
        }
    }

    // How long before its turn a frame may be encoded. A playback with a clock of its own renders its frames at the rate of the stream, but as
    // evenly as timers are, which would drop some of them here.
    private TimeSpan EarlyBy()
    {
        lock (_gate) return _latest is { Playing: true } && PlaybackClockOf(_latest) is not null ? TimeSpan.FromSeconds(0.5 / CurrentSettings().FrameRate) : TimeSpan.Zero;
    }

    private async Task EncodeFramesAsync()
    {
        var encoders = new Dictionary<bool, (FrameConverter Converter, IPreviewEncoder Encoder, Task Sending)>();
        var still = new StillRefinement();
        var settings = new StreamSettings(Relayed: true, Background: false);
        // When the next frame may be encoded, on the media clock, and the timestamp of the last one.
        TimeSpan next = TimeSpan.Zero;
        long sent = -1;
        try
        {
            while (await _updates.Reader.WaitToReadAsync(_stop.Token))
            {
                var remaining = next - _mediaClock.Elapsed - EarlyBy();
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, _stop.Token);
                PendingFrame? frame;
                (double Time, double Clock)? playback;
                long published;
                bool[] profiles;
                lock (_gate)
                {
                    _updates.Reader.TryRead(out _);
                    frame = _latest?.Snapshot();
                    playback = PlaybackClockOf(frame);
                    published = _published;
                    profiles = _peers.Values.Select(viewer => viewer.Hdr).Distinct().Where(hdr => !hdr || !_hdrUnavailable).ToArray();
                    settings = CurrentSettings();
                }
                if (encoders.TryGetValue(false, out var sdr) && sdr.Sending.IsCompleted && !sdr.Sending.IsCompletedSuccessfully)
                {
                    frame?.Dispose();
                    await sdr.Sending;
                }
                if (!_stop.IsCancellationRequested && encoders.TryGetValue(true, out var tenBit) && tenBit.Sending.Exception is { InnerException: { } error })
                {
                    await StopHdrAsync(error);
                    profiles = [.. profiles.Where(hdr => !hdr)];
                }
                if (frame is null) continue;
                // Pace from when this one was due, so that neither a timer that is late nor the time spent converting and
                // encoding lowers the rate.
                var interval = TimeSpan.FromSeconds(1d / settings.FrameRate);
                var now = _mediaClock.Elapsed;
                next = (next > now - interval ? next : now) + interval;
                using (frame)
                {
                    sent = GetTimestamp(frame, playback, now.TotalSeconds, sent);
                    uint timestamp = (uint)sent;
                    bool keyFrame = Interlocked.Exchange(ref _keyFrame, 0) != 0;
                    bool keyFrameCoded = false;
                    var (width, height) = FrameSize(frame.Image.Value, settings.Relayed, settings.Background);
                    foreach (bool hdr in profiles)
                    {
                        try
                        {
                            bool reset = !encoders.TryGetValue(hdr, out var entry) || entry.Encoder.Relayed != settings.Relayed
                                || entry.Encoder.Background != settings.Background
                                || entry.Converter.Width != width || entry.Converter.Height != height;
                            if (reset)
                            {
                                if (entry.Sending is { } last) await last.ConfigureAwait(false);
                                entry.Encoder?.Dispose();
                                entry.Converter?.Dispose();
                                var converter = new FrameConverter(width, height, hdr);
                                try
                                {
                                    entry = (converter, _createEncoder(width, height, hdr, settings), Task.CompletedTask);
                                }
                                catch
                                {
                                    converter.Dispose();
                                    throw;
                                }
                                encoders[hdr] = entry;
                            }
                            byte[] pixels = entry.Converter.Convert(frame.Image.Value, frame.ToneMapping, frame.Exposure);
                            await entry.Sending.ConfigureAwait(false);
                            var packet = await entry.Encoder.BeginEncodeAsync(pixels, keyFrame || reset, _stop.Token).ConfigureAwait(false);
                            var sending = SendFrameAsync(packet, timestamp, hdr);
                            _ = sending.ContinueWith(_ => _updates.Writer.TryWrite(true), CancellationToken.None,
                                TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default);
                            encoders[hdr] = entry with { Sending = sending };
                            if (!frame.Playing) keyFrameCoded |= await sending.ConfigureAwait(false);
                        }
                        catch (Exception ex) when (hdr && !_stop.IsCancellationRequested)
                        {
                            await StopHdrAsync(ex);
                        }
                    }
                    if (profiles.Length != 0 && still.Coded(published, frame.Playing, keyFrameCoded))
                        _updates.Writer.TryWrite(true);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_gate) _videoEncoderNeedsRestart = true;
            Log.CreateLogger<MobilePreviewServer>().LogError(ex, "Could not encode mobile preview.");
            OnEncodingFailed(ex);
        }
        finally
        {
            foreach (var entry in encoders.Values)
            {
                entry.Encoder.Dispose();
                await entry.Sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                entry.Converter.Dispose();
            }
        }

        async Task StopHdrAsync(Exception ex)
        {
            // A build without 10-bit VP9 can still provide the normal SDR preview.
            Log.CreateLogger<MobilePreviewServer>().LogWarning(ex, "HDR preview encoding is unavailable.");
            if (encoders.Remove(true, out var failed))
            {
                failed.Encoder.Dispose();
                await failed.Sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                failed.Converter.Dispose();
            }
            lock (_gate)
            {
                _hdrUnavailable = true;
                foreach (string id in _peers.Where(p => p.Value.Hdr).Select(p => p.Key))
                    SendToViewer(id, new { type = "error", message = "hdr-unavailable" });
            }
            if (UpdateHdrDemand()) HdrDemandChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<bool> SendFrameAsync(Task<byte[]> packet, uint timestamp, bool hdr)
    {
        byte[] data = await packet.ConfigureAwait(false);
        if (data.Length != 0 && _transport is { } transport)
            transport.SendMedia(data, timestamp, video: true, hdr);
        return IsKeyFrame(data, hdr);
    }

    // While a playback goes on, the moment at which its playhead is at the picture, as for the sound: a viewer shows the two
    // together, and the pictures as evenly as they are in the scene. Always later than the last one, as a keyframe requested
    // while paused is a new RTP frame, even with unchanged pixels.
    internal static long GetTimestamp(PendingFrame frame, (double Time, double Clock)? playback, double now, long last)
    {
        double clock = frame.Playing && playback is { } anchor ? anchor.Clock + frame.Time - anchor.Time : now;
        return Math.Max((long)Math.Round(clock * 90000), last + 1);
    }

    internal static (int Width, int Height) FrameSize(Bitmap bitmap, bool relayed, bool background = false)
    {
        float scale = Math.Min(1f, (float)PreviewEncodingFormat.MaxDimension(relayed, background) / Math.Max(bitmap.Width, bitmap.Height));
        return (Math.Max(2, (int)(bitmap.Width * scale) / 2 * 2), Math.Max(2, (int)(bitmap.Height * scale) / 2 * 2));
    }

    // One profile's conversion buffers, reused until the frame size changes. The encoder copies the
    // pixels into shared memory before it returns, so the next frame can overwrite them.
    internal sealed class FrameConverter : IDisposable
    {
        // Skia rasterizes on the calling thread, so the SDR frame is drawn as horizontal bands on several.
        private static readonly int s_bands = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        private readonly byte[] _pixels;
        private readonly SKSurface[] _bands = [];
        private readonly Bitmap? _resized;

        // bands overrides the per-machine band count, so tests cover band edges on any processor count.
        internal FrameConverter(int width, int height, bool hdr, int bands = 0)
        {
            Width = width;
            Height = height;
            _pixels = GC.AllocateArray<byte>(PreviewEncodingFormat.BufferBytes(width, height, hdr, audio: false), pinned: true);
            if (hdr)
            {
                _resized = new Bitmap(width, height, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
            }
            else
            {
                nint address = Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0);
                int rowBytes = width * PreviewEncodingFormat.BytesPerPixel(hdr: false);
                // At least 16 rows per band keeps every band non-empty after rounding its top down to 8 rows.
                int count = Math.Clamp(bands > 0 ? bands : s_bands, 1, Math.Max(1, height / 16));
                _bands = new SKSurface[count];
                for (int band = 0; band < count; band++)
                {
                    // Bands start on a multiple of 8 rows, where Skia's dither pattern repeats, so the
                    // pixels match a frame drawn in one piece.
                    int top = band * height / count / 8 * 8;
                    int bottom = band == count - 1 ? height : (band + 1) * height / count / 8 * 8;
                    var info = new SKImageInfo(width, bottom - top, SKColorType.Bgra8888, SKAlphaType.Premul);
                    _bands[band] = SKSurface.Create(info, address + top * rowBytes, rowBytes);
                    _bands[band].Canvas.Translate(0, -top);
                }
            }
        }

        internal int Width { get; }

        internal int Height { get; }

        internal byte[] Convert(Bitmap bitmap, UIToneMappingOperator toneMapping, float exposure)
        {
            using var image = bitmap.CreateImageWithoutCopy();
            if (_resized is { } resized)
            {
                // Resize in floating-point linear light. Converting to PQ only after resizing preserves
                // values above SDR white; Skia’s PQ transfer already uses 203 nit reference white.
                using (var canvas = new SKCanvas(resized.SKBitmap))
                {
                    canvas.Clear(SKColors.Black);
                    canvas.DrawImage(image, SKRect.Create(Width, Height), new SKSamplingOptions(SKFilterMode.Linear));
                }
                var pq = BitmapColorSpaceMapping.BuildTargetColorSpace(BitmapColorTransfer.Pq, BitmapColorPrimaries.Rec2020);
                using var converted = resized.Convert(BitmapColorType.Rgba16161616, BitmapAlphaType.Unpremul, pq);
                converted.GetPixelSpan().CopyTo(_pixels);
                return _pixels;
            }
            // A frame already at the encoded size needs no resampling, which would only soften it.
            var interpolation = bitmap.Width == Width && bitmap.Height == Height
                ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
            Parallel.ForEach(_bands, surface =>
            {
                surface.Canvas.Clear(SKColors.Black);
                PreviewFrameRenderer.Draw(surface.Canvas, image, SKRect.Create(bitmap.Width, bitmap.Height),
                    SKRect.Create(Width, Height), interpolation, toneMapping, exposure);
            });
            return _pixels;
        }

        public void Dispose()
        {
            foreach (var band in _bands) band.Dispose();
            _resized?.Dispose();
        }
    }

    private sealed class Encoder(int width, int height, bool hdr, StreamSettings settings) : IPreviewEncoder
    {
        private readonly PreviewEncoder _encoder = new(width, height, hdr, relayed: settings.Relayed, background: settings.Background);

        public bool Relayed => _encoder.Relayed;

        public bool Background => _encoder.Background;

        public Task<Task<byte[]>> BeginEncodeAsync(ReadOnlyMemory<byte> pixels, bool keyFrame, CancellationToken cancellationToken)
            => _encoder.BeginEncodeAsync(pixels, keyFrame, cancellationToken);

        public void Dispose() => _encoder.Dispose();
    }

    // VP8 clears the frame tag's lowest bit on a key frame (RFC 6386). In VP9 profile 2's first byte,
    // a key frame sets neither show_existing_frame nor frame_type, as the packetizer also reads.
    internal static bool IsKeyFrame(ReadOnlySpan<byte> data, bool hdr)
        => data.Length != 0 && (data[0] & (hdr ? 0x0c : 0x01)) == 0;

    // libvpx adds detail to an unchanged picture with every frame it codes, while a key frame starts again
    // from one frame's budget. So a paused frame is coded until it has been coded Count times since its last
    // key frame, that key frame included. Key frames that keep arriving while it is refined, as from a lossy
    // connection, stop it after three times as many; a key frame asked for once it has stopped is refined again.
    internal sealed class StillRefinement
    {
        // Where natural footage stopped improving at both qualities: 36.6 to 43.3 dB at 1080p and 8 Mbps,
        // and 35.5 to 43.4 dB at 720p and 2 Mbps, after about 0.9 MB and 0.4 MB. The encoder's key frame
        // interval is at least twice this, so one paused frame meets at most one scheduled key frame.
        internal const int Count = 30;
        private long _frame = -1;
        private int _sinceKeyFrame;
        private int _coded;
        private bool _refining;

        // Called after a frame is coded; returns whether to code the same paused frame again.
        internal bool Coded(long frame, bool playing, bool keyFrame)
        {
            if (playing || frame != _frame) _sinceKeyFrame = _coded = 0;
            _frame = frame;
            if (playing) return _refining = false;
            if (keyFrame && !_refining) _coded = 0;
            _coded++;
            _sinceKeyFrame = keyFrame ? 1 : _sinceKeyFrame + 1;
            return _refining = _sinceKeyFrame < Count && _coded < Count * 3;
        }
    }

    // What the shared encoders code: the relayed settings for a TURN viewer or while no viewer asks for more, and a
    // background stream while every viewer shows the picture only as a blurred backdrop.
    internal readonly record struct StreamSettings(bool Relayed, bool Background)
    {
        internal int FrameRate => PreviewEncodingFormat.FrameRate(Relayed, Background);

        internal int VideoBitRate(bool hdr) => PreviewEncodingFormat.VideoBitRate(hdr, Relayed, Background);
    }

    internal sealed record PendingFrame(Ref<Bitmap> Image, UIToneMappingOperator ToneMapping, float Exposure,
        bool Playing, double Time, long PlaybackId, double Clock) : IDisposable
    {
        internal PendingFrame Snapshot() => this with { Image = Image.Clone() };
        public void Dispose() => Image.Dispose();
    }
}
