using System.Diagnostics;
using System.Threading.Channels;
using Beutl.Api;
using Beutl.Extensions.FFmpeg;
using Beutl.Media;

namespace Beutl.PreviewStreaming;

// Decodes what a PreviewViewer has received. Each call waits for the one before it.
internal interface IPreviewDecoder : IDisposable
{
    Task<Bitmap?> DecodePictureAsync(byte[] packet, CancellationToken cancellationToken);

    Task<float[]> DecodeSoundAsync(byte[] packet, CancellationToken cancellationToken);
}

// Receives one connection of a stream, and gives out its pictures and its sound when they are due. A picture that comes while nothing plays
// shows at once.
internal sealed class PreviewViewer : IAsyncDisposable
{
    // How long before it is due a picture is decoded.
    private static readonly TimeSpan s_lead = TimeSpan.FromMilliseconds(60);
    // How often those that are missing are looked for while nothing comes.
    private static readonly TimeSpan s_checkInterval = TimeSpan.FromMilliseconds(20);
    // The sender takes more than a few in ten seconds for a slow connection, which it is then.
    private static readonly TimeSpan s_keyFrameInterval = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _closing = new();
    private readonly Channel<(bool IsVideo, byte[] Packet, TimeSpan At)> _packets = CreateChannel<(bool, byte[], TimeSpan)>();
    private readonly Channel<(byte[] Data, long Time)> _pictures = CreateChannel<(byte[], long)>();
    private readonly Channel<(byte[] Data, long Time)> _sounds = CreateChannel<(byte[], long)>();
    private readonly RtpClock _pictureClock;
    private readonly RtpClock _soundClock;
    private readonly PreviewConnection _connection;
    private readonly PreviewSound _sound;
    private readonly Action<Bitmap> _show;
    private readonly Action<Exception> _fail;
    private readonly Func<bool, IPreviewDecoder> _createDecoder;
    private readonly Task _loops;
    private TaskCompletionSource _playingChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _isPlaying;

    // told gets what the connection tells (PreviewConnection), show the pictures, which it owns, and fail why there are none any more. All
    // of them are called on other threads. A test sets another delay (RtpClock).
    public PreviewViewer(
        IEnumerable<PreviewIceServer> servers, bool relayOnly, Action<PreviewTransportEventKind, string, string> told, Action<Bitmap> show,
        Action<Exception> fail, Func<PreviewSoundDevice>? openSound = null, Func<bool, IPreviewDecoder>? createDecoder = null, TimeSpan? delay = null)
    {
        _pictureClock = new RtpClock(90000) { Delay = delay ?? RtpClock.UsualDelay };
        _soundClock = new RtpClock(48000) { Delay = delay ?? RtpClock.UsualDelay };
        _show = show;
        _fail = fail;
        _createDecoder = createDecoder ?? (static audio => new Decoder(audio));
        _sound = new PreviewSound(_soundClock, () => Now, openSound);
        _connection = new PreviewConnection(servers, relayOnly, told, (isVideo, packet) => _packets.Writer.TryWrite((isVideo, packet, Now)));
        _loops = Task.WhenAll(Run(ReceiveAsync), Run(ShowAsync), Run(PlayAsync));
    }

    private static TimeSpan Now => Stopwatch.GetElapsedTime(0);

    // Whether the pictures belong to a time that goes on, so that each has one of its own. Otherwise the last one is the one to see.
    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying == value) return;

            _isPlaying = value;
            if (!value) _sound.Stop();
            Interlocked.Exchange(ref _playingChanged, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    public bool Answer(string sdp) => _connection.Answer(sdp);

    public bool AddCandidate(string candidate, string mid) => _connection.AddCandidate(candidate, mid);

    private static Channel<T> CreateChannel<T>() => Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });

    private async Task Run(Func<CancellationToken, Task> loop)
    {
        await Task.Yield();
        try
        {
            await loop(_closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!_closing.IsCancellationRequested) _fail(ex);
        }
    }

    // Puts the packets together to pictures and sound.
    private async Task ReceiveAsync(CancellationToken token)
    {
        var pictures = new RtpReceiver(packet => _connection.Report(true, packet));
        var sounds = new RtpReceiver(packet => _connection.Report(false, packet));
        var frames = new Vp8Frames();
        var ready = new List<RtpPacket>();
        TimeSpan asked = Now;
        Task<bool>? news = null;
        while (true)
        {
            news ??= _packets.Reader.WaitToReadAsync(token).AsTask();
            if (pictures.IsMissing || sounds.IsMissing) await Task.WhenAny(news, Task.Delay(s_checkInterval, token)).ConfigureAwait(false);
            else await news.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (news.IsCompleted) news = null;

            while (_packets.Reader.TryRead(out (bool IsVideo, byte[] Packet, TimeSpan At) received))
            {
                (received.IsVideo ? pictures : sounds).Add(received.Packet, received.At, ready);
                TakeReady(received.IsVideo, received.At);
            }

            pictures.Update(Now, ready);
            TakeReady(isVideo: true, Now);
            sounds.Update(Now, ready);
            TakeReady(isVideo: false, Now);
            if (frames.NeedsKeyFrame && Now - asked >= s_keyFrameInterval)
            {
                asked = Now;
                pictures.RequestKeyFrame();
            }
        }

        void TakeReady(bool isVideo, TimeSpan at)
        {
            foreach (RtpPacket packet in ready)
            {
                if (!isVideo) _sounds.Writer.TryWrite((packet.Payload.ToArray(), _soundClock.Add(packet.Timestamp, at)));
                else if (frames.Add(packet) is { } frame) _pictures.Writer.TryWrite((frame.Data, _pictureClock.Add(frame.Timestamp, at)));
            }

            ready.Clear();
        }
    }

    private async Task ShowAsync(CancellationToken token)
    {
        using IPreviewDecoder decoder = _createDecoder(false);
        await foreach ((byte[] data, long time) in _pictures.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            await WaitUntilAsync(() => _pictureClock.GetDue(time) - s_lead, token).ConfigureAwait(false);
            if (await decoder.DecodePictureAsync(data, token).ConfigureAwait(false) is not { } picture) continue;

            try
            {
                await WaitUntilAsync(() => _pictureClock.GetDue(time), token).ConfigureAwait(false);
            }
            catch
            {
                picture.Dispose();
                throw;
            }

            // This one is late when the next one is due as well.
            if (_pictures.Reader.TryPeek(out (byte[] Data, long Time) next) && (!IsPlaying || _pictureClock.GetDue(next.Time) <= Now)) picture.Dispose();
            else _show(picture);
        }
    }

    private async Task WaitUntilAsync(Func<TimeSpan> getTime, CancellationToken token)
    {
        while (IsPlaying && getTime() - Now is { Ticks: > 0 } rest)
        {
            Task changed = Volatile.Read(ref _playingChanged).Task;
            if (IsPlaying) await Task.WhenAny(Task.Delay(rest, token), changed).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }

    private async Task PlayAsync(CancellationToken token)
    {
        using IPreviewDecoder decoder = _createDecoder(true);
        await foreach ((byte[] data, long time) in _sounds.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            float[] samples = await decoder.DecodeSoundAsync(data, token).ConfigureAwait(false);
            if (IsPlaying) _sound.Add(time, samples);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        // Nothing comes after this.
        _connection.Dispose();
        await _loops.ConfigureAwait(false);
        await _sound.DisposeAsync().ConfigureAwait(false);
        _closing.Dispose();
    }

    // In the FFmpeg worker.
    private sealed class Decoder(bool audio) : IPreviewDecoder
    {
        private readonly PreviewDecoder _decoder = new(audio);

        public Task<Bitmap?> DecodePictureAsync(byte[] packet, CancellationToken cancellationToken) => _decoder.DecodePictureAsync(packet, cancellationToken);

        public Task<float[]> DecodeSoundAsync(byte[] packet, CancellationToken cancellationToken) => _decoder.DecodeSoundAsync(packet, cancellationToken);

        public void Dispose() => _decoder.Dispose();
    }
}
