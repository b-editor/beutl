namespace Beutl.PreviewStreaming;

// Tells when what a stream sent at some time is due here. The two computers have clocks of their own, so the packets that took the least time
// say how those relate. Whatever comes up to a delay later than they did is still in time. Thread-safe.
internal sealed class StreamClock
{
    // For the sound device, which takes its sound a tenth of a second ahead, and for what takes longer than usual on its way.
    public static readonly TimeSpan UsualDelay = TimeSpan.FromMilliseconds(250);
    // The clocks drift apart by a few milliseconds a minute, so what is older than this says nothing any more.
    private static readonly TimeSpan s_window = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private TimeSpan? _offset;
    private TimeSpan _nextOffset;
    private TimeSpan _windowEnd;

    // How much later than the packet that took the least time something may come.
    public TimeSpan Delay { get; init; } = UsualDelay;

    // From the time over there to the one here, without any delay. Null before anything has come.
    public TimeSpan? Offset { get { lock (_gate) return _offset; } }

    // For what was sent then, and has come now.
    public void Add(TimeSpan sent, TimeSpan now)
    {
        lock (_gate)
        {
            TimeSpan offset = now - sent;
            if (_offset is not { } current)
            {
                _offset = _nextOffset = offset;
                _windowEnd = now + s_window;
                return;
            }

            _nextOffset = offset < _nextOffset ? offset : _nextOffset;
            if (offset < current) _offset = offset;
            if (now >= _windowEnd)
            {
                _offset = _nextOffset;
                _nextOffset = offset;
                _windowEnd = now + s_window;
            }
        }
    }
}

// The timestamps of one track of a stream. The tracks of one sender count from the same moment, so that a picture and its sound are due
// together, though the picture takes longer to be made. Thread-safe.
internal sealed class RtpClock(int rate, StreamClock stream)
{
    // Tracks that are further apart have nothing to do with each other. That is also how it seems when a connection begins hours after the
    // other computer began to send, as the timestamps of the video have started again from zero then.
    private static readonly TimeSpan s_related = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private StreamClock _stream = stream;
    private uint _last;
    private TimeSpan _lastAt;
    private long? _time;

    public int Rate => rate;

    public TimeSpan Delay { get; } = stream.Delay;

    // The time of the track beyond 32 bits, for what has come now.
    public long Add(uint timestamp, TimeSpan now)
    {
        lock (_gate)
        {
            long time = _time is { } before ? before + GetStep(timestamp, now) : Begin(timestamp, now);
            _time = time;
            _last = timestamp;
            _lastAt = now;
            _stream.Add(ToTimeSpan(time), now);
            return time;
        }
    }

    // The timestamps start again from zero after some hours, for as long as which nothing may have come.
    private long GetStep(uint timestamp, TimeSpan now)
    {
        const long all = 1L << 32;
        long step = (int)(timestamp - _last);
        return step + (long)Math.Round(((now - _lastAt).TotalSeconds * rate - step) / all) * all;
    }

    private long Begin(uint timestamp, TimeSpan now)
    {
        if (_stream.Offset is { } offset && (now - offset - ToTimeSpan(timestamp)).Duration() > s_related) _stream = new StreamClock { Delay = Delay };
        return timestamp;
    }

    // When it is due on the clock that now was read from.
    public TimeSpan GetDue(long time)
    {
        lock (_gate) return ToTimeSpan(time) + _stream.Offset.GetValueOrDefault() + Delay;
    }

    // The other way around.
    public long GetTime(TimeSpan due)
    {
        lock (_gate) return (long)Math.Round((due - Delay - _stream.Offset.GetValueOrDefault()).TotalSeconds * rate);
    }

    private TimeSpan ToTimeSpan(long time) => TimeSpan.FromSeconds((double)time / rate);
}
