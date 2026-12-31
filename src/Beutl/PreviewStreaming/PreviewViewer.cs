using System.Diagnostics;
using System.Threading.Channels;
using Beutl.Api;
using Beutl.Extensions.FFmpeg;
using Beutl.Media;

namespace Beutl.PreviewStreaming;

// Decodes what a PreviewViewer has received. Each call waits for the one before it.
internal interface IPreviewDecoder : IDisposable
{
    // Before the first packet. Fails when nothing can be decoded.
    Task PrepareAsync(CancellationToken cancellationToken);

    Task<Bitmap?> DecodePictureAsync(byte[] packet, CancellationToken cancellationToken);

    Task<float[]> DecodeSoundAsync(byte[] packet, CancellationToken cancellationToken);
}

// Receives one connection of a stream, and gives out its pictures and its sound when they are due. A picture that comes while nothing plays
// shows at once.
internal sealed class PreviewViewer : IAsyncDisposable
{
    internal const int MaxPictures = 60;
    // How long before it is due a picture is decoded.
    private static readonly TimeSpan s_lead = TimeSpan.FromMilliseconds(60);
    // A computer that is too slow for all of the pictures shows one of them at least that often.
    private static readonly TimeSpan s_longestGap = TimeSpan.FromMilliseconds(100);
    // How often those that are missing are looked for while nothing comes.
    private static readonly TimeSpan s_checkInterval = TimeSpan.FromMilliseconds(20);
    // The sender takes more than a few in ten seconds for a slow connection, which it is then.
    private static readonly TimeSpan s_keyFrameInterval = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _closing = new();
    // What this computer does not get to in time is left out: two seconds of the pictures and the sound, and some more of the packets. Far
    // less than that waits as long as it keeps up.
    private readonly Channel<(bool IsVideo, byte[] Packet, TimeSpan At)> _packets = CreateChannel<(bool, byte[], TimeSpan)>(4096);
    private readonly Channel<(byte[] Data, long Time)> _pictures = CreateChannel<(byte[], long)>(MaxPictures);
    private readonly Channel<(byte[] Data, long Time)> _sounds = CreateChannel<(byte[], long)>(100);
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
    private volatile bool _isHeld;
    // The time of the last picture and of the last sound that have come, and of the last ones that are not shown and heard any more.
    private long _received = -1;
    private long _skipped = -1;
    private long _receivedSound = -1;
    private long _skippedSound = -1;

    // told gets what the connection tells (PreviewConnection), show the pictures, which it owns, and fail why there are none any more. All
    // of them are called on other threads. A test sets another delay (StreamClock).
    public PreviewViewer(
        IEnumerable<PreviewIceServer> servers, bool relayOnly, Action<PreviewTransportEventKind, string, string> told, Action<Bitmap> show,
        Action<Exception> fail, Func<PreviewSoundDevice>? openSound = null, Func<bool, IPreviewDecoder>? createDecoder = null, TimeSpan? delay = null)
    {
        var clock = new StreamClock { Delay = delay ?? StreamClock.UsualDelay };
        _pictureClock = new RtpClock(90000, clock);
        _soundClock = new RtpClock(48000, clock);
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
            Hurry();
        }
    }

    // No picture shows until this is over, so that the last one stays.
    public bool IsHeld
    {
        get => _isHeld;
        set => _isHeld = value;
    }

    // What has come up to now is neither shown nor heard any more, as when the playhead jumps.
    public void Skip()
    {
        Volatile.Write(ref _skipped, Volatile.Read(ref _received));
        Volatile.Write(ref _skippedSound, Volatile.Read(ref _receivedSound));
        _sound.Stop();
        Hurry();
    }

    private bool IsSkipped(long time) => time <= Volatile.Read(ref _skipped);

    private void Hurry() => Interlocked.Exchange(ref _playingChanged, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public bool Answer(string sdp) => _connection.Answer(sdp);

    public bool AddCandidate(string candidate, string mid) => _connection.AddCandidate(candidate, mid);

    private static Channel<T> CreateChannel<T>(int capacity) => Channel.CreateBounded<T>(new BoundedChannelOptions(capacity) { SingleReader = true });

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
            if (pictures.IsMissing || sounds.IsMissing || frames.NeedsKeyFrame) await Task.WhenAny(news, Task.Delay(s_checkInterval, token)).ConfigureAwait(false);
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
                if (!isVideo)
                {
                    long time = _soundClock.Add(packet.Timestamp, at);
                    Volatile.Write(ref _receivedSound, time);
                    _sounds.Writer.TryWrite((packet.Payload.ToArray(), time));
                }
                else if (frames.Add(packet) is { } frame)
                {
                    long time = _pictureClock.Add(frame.Timestamp, at);
                    Volatile.Write(ref _received, time);
                    if (!_pictures.Writer.TryWrite((frame.Data, time))) frames.Drop();
                }
            }

            ready.Clear();
        }
    }

    private async Task ShowAsync(CancellationToken token)
    {
        using IPreviewDecoder decoder = _createDecoder(false);
        await decoder.PrepareAsync(token).ConfigureAwait(false);
        TimeSpan shown = Now;
        await foreach ((byte[] data, long time) in _pictures.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            await WaitUntilAsync(time, s_lead, token).ConfigureAwait(false);
            if (await decoder.DecodePictureAsync(data, token).ConfigureAwait(false) is not { } picture) continue;

            try
            {
                await WaitUntilAsync(time, TimeSpan.Zero, token).ConfigureAwait(false);
            }
            catch
            {
                picture.Dispose();
                throw;
            }

            // It is late when the next one is due as well. The next one needs it all the same.
            TimeSpan now = Now;
            bool isLate = IsPlaying && now - shown < s_longestGap && _pictures.Reader.TryPeek(out (byte[] Data, long Time) next) && _pictureClock.GetDue(next.Time) <= now;
            if (isLate || IsHeld || IsSkipped(time))
            {
                picture.Dispose();
                continue;
            }

            shown = now;
            _show(picture);
        }
    }

    // Until the picture of that time is due, but for a lead. Nobody waits for one that shows at once or not at all.
    private async Task WaitUntilAsync(long time, TimeSpan lead, CancellationToken token)
    {
        while (IsPlaying && !IsSkipped(time) && _pictureClock.GetDue(time) - lead - Now is { Ticks: > 0 } rest)
        {
            Task changed = Volatile.Read(ref _playingChanged).Task;
            if (IsPlaying && !IsSkipped(time)) await Task.WhenAny(Task.Delay(rest, token), changed).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }

    private async Task PlayAsync(CancellationToken token)
    {
        using IPreviewDecoder decoder = _createDecoder(true);
        await decoder.PrepareAsync(token).ConfigureAwait(false);
        await foreach ((byte[] data, long time) in _sounds.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            float[] samples = await decoder.DecodeSoundAsync(data, token).ConfigureAwait(false);
            if (IsPlaying && time > Volatile.Read(ref _skippedSound)) _sound.Add(time, samples);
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

        public Task PrepareAsync(CancellationToken cancellationToken) => _decoder.PrepareAsync(cancellationToken);

        public Task<Bitmap?> DecodePictureAsync(byte[] packet, CancellationToken cancellationToken) => _decoder.DecodePictureAsync(packet, cancellationToken);

        public Task<float[]> DecodeSoundAsync(byte[] packet, CancellationToken cancellationToken) => _decoder.DecodeSoundAsync(packet, cancellationToken);

        public void Dispose() => _decoder.Dispose();
    }
}
