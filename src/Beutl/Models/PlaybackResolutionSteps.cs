namespace Beutl.Models;

// Decides at which resolution playback draws while drawing does not keep up, from how long the frames take. It has neither a clock
// nor a renderer: whoever draws tells it the time, how long a frame took and how many are ready.
internal sealed class PlaybackResolutionSteps
{
    // Scale is that of the output. MaxTimeSamples is the limit of the samples of a motion blur, or null.
    internal readonly record struct Step(float Scale, int? MaxTimeSamples = null);

    internal const int FewTimeSamples = 4;

    // With so few frames ready the preview is about to skip some.
    private const int LateFrames = 2;
    private const int MinMeasuredFrames = 3;
    private const int MaxMeasuredFrames = 5;
    // A step has to bring at least this much to be worth its look.
    private const double WorthwhileCost = 0.87;
    // How much of the time of a frame the step above may take, by what is known about it, before it is tried.
    private const double Room = 0.8;
    // Below this part of what a frame took when a step was compared with the one above, the content is taken for another.
    private const double OtherContent = 0.7;

    private static readonly TimeSpan s_roomTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_maxRoomTime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan s_otherContentTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_retryTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_maxRetryTime = TimeSpan.FromMinutes(5);

    private readonly Step[] _steps;
    private readonly double _frameTime;
    private readonly Queue<double> _recent = [];
    // The steps that were tried one after the other since frames came in time, with what one took at each.
    private readonly List<(int Index, double Cost)> _tried = [];
    // What a frame took at each step and at the one above it when it last went from one of them to the other.
    private readonly (double Cost, double Above)?[] _compared;
    private int _current;
    // Where it came from, until the step it came to is measured.
    private (int Index, double Cost)? _before;
    // The first frame of a step is not measured, as it compiles shaders and makes its targets.
    private bool _isFirstFrame = true;
    private TimeSpan? _roomSince;
    private TimeSpan _roomTime = s_roomTime;
    private TimeSpan? _raisedAt;
    // After no step helped, until then or until the frames take much longer than they did.
    private (TimeSpan Until, double Cost)? _givenUp;
    private TimeSpan _retryTime = s_retryTime;

    // fittedScale is the scale of the preview while nothing is lowered.
    public PlaybackResolutionSteps(float fittedScale, TimeSpan frameTime)
    {
        _frameTime = frameTime.TotalMilliseconds;
        List<Step> steps = [new(fittedScale)];
        foreach (float scale in (ReadOnlySpan<float>)[0.5f, 0.25f])
        {
            if (scale < fittedScale * 0.9f) steps.Add(new Step(scale));
        }

        steps.Add(new Step(steps[^1].Scale, FewTimeSamples));
        _steps = [.. steps];
        _compared = new (double, double)?[_steps.Length];
    }

    public Step Current => _steps[_current];

    public bool IsLowered => _current > 0;

    // The step that comes next if this goes on, told while there are still enough frames ready to prepare its renderer.
    public Step? Upcoming { get; private set; }

    // A frame was drawn at the current step, with readyFrames waiting to be shown when it was done. Returns whether the step changes
    // with the next frame.
    public bool Report(TimeSpan now, TimeSpan drawn, int readyFrames)
    {
        if (_isFirstFrame)
        {
            _isFirstFrame = false;
            return false;
        }

        _recent.Enqueue(drawn.TotalMilliseconds);
        if (_recent.Count > MaxMeasuredFrames) _recent.Dequeue();
        if (_recent.Count < MinMeasuredFrames) return false;

        // Without the longest one, which can be the start of a clip.
        double cost = (_recent.Sum() - _recent.Max()) / (_recent.Count - 1);
        Compare(cost);
        if (cost <= _frameTime)
        {
            _tried.Clear();
            Upcoming = null;
            if (_raisedAt is { } held && now - held >= s_otherContentTime)
            {
                _raisedAt = null;
                _roomTime = s_roomTime;
            }

            return HasRoomAbove(now, cost) && Raise(now, cost);
        }

        _roomSince = null;
        if (_raisedAt is not null)
        {
            // The frames that are ready would hide for a while that the step above does not hold.
            _raisedAt = null;
            _roomTime = Min(_roomTime * 2, s_maxRoomTime);
            return Go(_current + 1, cost);
        }

        bool canLower = _givenUp is not { } given || now >= given.Until || cost > given.Cost * 1.5;
        Upcoming = canLower && readyFrames > LateFrames && _current + 1 < _steps.Length ? _steps[_current + 1] : null;
        return canLower && readyFrames <= LateFrames && Lower(now, cost);
    }

    private bool Lower(TimeSpan now, double cost)
    {
        _tried.Add((_current, cost));
        int last = _steps.Length - 1;
        if (_current < last)
        {
            // After a step that brought next to nothing, only the last one can still tell whether any does.
            bool helped = _tried.Count < 2 || cost <= _tried[^2].Cost * WorthwhileCost;
            return Go(helped ? _current + 1 : last, cost);
        }

        // Nothing keeps up. It goes to the first step that is about as fast as the fastest, which is the one at the top when the time
        // goes into something else than drawing, such as decoding.
        double fastest = _tried.Min(static tried => tried.Cost);
        (int best, double bestCost) = _tried.First(tried => tried.Cost * WorthwhileCost <= fastest);
        _tried.Clear();
        if (best == _current) return false;

        _givenUp = (now + _retryTime, bestCost);
        _retryTime = Min(_retryTime * 2, s_maxRetryTime);
        return Go(best, cost);
    }

    private bool HasRoomAbove(TimeSpan now, double cost)
    {
        TimeSpan? needed = null;
        if (_current > 0 && cost < _frameTime * Room)
        {
            if (_compared[_current] is not { } compared || cost * compared.Above / compared.Cost < _frameTime * Room)
                needed = s_roomTime;
            else if (cost < compared.Cost * OtherContent)
                needed = s_otherContentTime;
        }

        if (needed is not { } time)
        {
            _roomSince = null;
            return false;
        }

        _roomSince ??= now;
        return now - _roomSince >= (time > _roomTime ? time : _roomTime);
    }

    private bool Raise(TimeSpan now, double cost)
    {
        _raisedAt = now;
        return Go(_current - 1, cost);
    }

    private bool Go(int index, double cost)
    {
        _before = (_current, cost);
        _current = index;
        _recent.Clear();
        _roomSince = null;
        _isFirstFrame = true;
        Upcoming = null;
        return true;
    }

    private void Compare(double cost)
    {
        if (_before is { } before)
        {
            if (before.Index == _current - 1) _compared[_current] = (cost, before.Cost);
            else if (before.Index == _current + 1) _compared[before.Index] = (before.Cost, cost);
        }

        _before = null;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
