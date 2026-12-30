namespace Beutl.PreviewStreaming;

// Tells when what a track sent at some time is due here. The two computers have clocks of their own, so the packets that took the least time
// say how those relate. Whatever comes up to a delay later than they did is still in time. Thread-safe.
internal sealed class RtpClock(int rate)
{
    // For the sound device, which takes its sound a tenth of a second ahead, and for what takes longer than usual on its way.
    public static readonly TimeSpan UsualDelay = TimeSpan.FromMilliseconds(250);
    // The clocks drift apart by a few milliseconds a minute, so what is older than this says nothing any more.
    private static readonly TimeSpan s_window = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private uint _last;
    private long _time = -1;
    private TimeSpan? _offset;
    private TimeSpan _nextOffset;
    private TimeSpan _windowEnd;

    // How much later than the packet that took the least time something may come.
    public TimeSpan Delay { get; init; } = UsualDelay;

    public int Rate => rate;

    // The time of the track beyond 32 bits, for what has come now.
    public long Add(uint timestamp, TimeSpan now)
    {
        lock (_gate)
        {
            // Never below zero, wherever the first one is.
            _time = _time < 0 ? timestamp + (1L << 32) : _time + (int)(timestamp - _last);
            _last = timestamp;
            TimeSpan offset = now - ToTimeSpan(_time);
            if (_offset is not { } current)
            {
                _offset = _nextOffset = offset;
                _windowEnd = now + s_window;
            }
            else
            {
                _nextOffset = offset < _nextOffset ? offset : _nextOffset;
                if (offset < current) _offset = offset;
                if (now >= _windowEnd)
                {
                    _offset = _nextOffset;
                    _nextOffset = offset;
                    _windowEnd = now + s_window;
                }
            }

            return _time;
        }
    }

    // When it is due on the clock that now was read from.
    public TimeSpan GetDue(long time)
    {
        lock (_gate) return ToTimeSpan(time) + _offset.GetValueOrDefault() + Delay;
    }

    // The other way around.
    public long GetTime(TimeSpan due)
    {
        lock (_gate) return (long)Math.Round((due - Delay - _offset.GetValueOrDefault()).TotalSeconds * rate);
    }

    private TimeSpan ToTimeSpan(long time) => TimeSpan.FromSeconds((double)time / rate);
}
