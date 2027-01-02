using Beutl.Media;

namespace Beutl.Audio.Graph.Nodes;

// タイムライン上の時間空間をローカル時間空間に変換
public class ClipNode : AudioNode
{
    // Flush from the clip-local end of the last processed window, including parent-trimmed clips.
    private MediaTime? _lastProcessedLocalEnd;

    internal bool InlineDrainAttempted { get; private set; }

    internal int InlinePaddingSamples { get; private set; }

    // Stateful inputs can reduce their drain report as soon as Flush consumes part of the tail.
    internal int? InlineDrainLatencySamples { get; private set; }

    public MediaTime Start { get; set; } = MediaTime.Zero;

    public MediaTime Duration { get; set; } = MediaTime.Zero;

    // How much of the input is let through before and after the clip, at times before zero and past Duration.
    internal MediaTime Before { get; set; }

    internal MediaTime After { get; set; }

    // Whether it lets through whatever it is asked for from its start on. What is around it ends it then: a group that plays it faster asks for
    // more of it than the clip lasts.
    internal bool IsOpen { get; set; }

    private static readonly MediaTime s_never = new(long.MaxValue / 2);

    private MediaTime InputEnd => Duration + After;

    internal override double? GetFiniteSourceEndSample(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        double start = Start.ToSeconds() * sampleRate;
        if (IsOpen)
            return start + base.GetFiniteSourceEndSample(sampleRate);

        double end = start + InputEnd.ToSeconds() * sampleRate;
        int latency = GetMaxInputLatency(sampleRate, drain: false);
        if (latency == int.MaxValue)
            return null;
        end += latency;
        return base.GetFiniteSourceEndSample(sampleRate) is { } inputEnd
            ? Math.Min(end, start + inputEnd)
            : end;
    }

    public override AudioBuffer Process(AudioProcessContext context)
    {
        InlineDrainAttempted = false;
        InlinePaddingSamples = 0;
        InlineDrainLatencySamples = null;

        MediaTime from = Start - Before;
        if (IsOpen && Before > MediaTime.Zero && context.TimeRange.Start < from)
            from = context.TimeRange.Start;
        var range = new TimeRange(from, (IsOpen ? s_never : Start + InputEnd) - from);
        TimeRange newRange;
        if (context.TimeRange.Intersects(range))
        {
            newRange = context.TimeRange.Intersect(range);
        }
        else
        {
            // 本来なら時間範囲外のノードは処理されないはずだが...
            return RecordProcessedOutput(CreateSilentFlush(context));
        }

        MediaTime padBefore = newRange.Start - context.TimeRange.Start;
        MediaTime? processEnd = IsOpen ? context.ProcessEndTime - Start
            : context.ProcessEndTime is { } parentEnd && parentEnd - Start < InputEnd ? parentEnd - Start : InputEnd;

        var clippedContext = new AudioProcessContext(
            newRange.SubtractStart(Start),
            context.SampleRate,
            context.AnimationSampler,
            context.OriginalTimeRange)
        {
            ProcessEndTime = processEnd,
            // A clip that an enclosing one cuts short, as a sound group does, still fades out at its own end.
            ClipEndTime = IsOpen ? context.ClipEndTime - Start : processEnd != Duration ? Duration : null
        };
        _lastProcessedLocalEnd = newRange.End - Start;
        using var buffer = Inputs[0].Process(clippedContext);
        var newBuffer = new AudioBuffer(
            context.SampleRate,
            buffer.ChannelCount,
            context.GetSampleCount());
        try
        {
            // padBefore (truncated) and buffer.SampleCount (from Math.Ceiling) can each drift by ±1,
            // so clamp the copy to newBuffer's capacity; the overflow is out-of-range padding.
            // padBefore is clip-relative and bounded by the clip duration, so it cannot overflow int.
            int offset = (int)padBefore.ToSamples(context.SampleRate, MidpointRounding.ToZero);
            int copyCount = Math.Min(buffer.SampleCount, newBuffer.SampleCount - offset);
            if (copyCount > 0)
            {
                buffer.CopyTo(newBuffer, offset, copyCount);
            }

            // Drain held latency into the trailing pad while keeping the effect chain contiguous.
            if (newRange.End == range.End)
            {
                InlineDrainAttempted = true;
                InlinePaddingSamples = Math.Max(0, newBuffer.SampleCount - (offset + copyCount));
                AppendFlushedTail(context, newBuffer, offset + copyCount);
            }

            return RecordProcessedOutput(newBuffer);
        }
        catch
        {
            // Dispose the output the caller never received rather than leak it.
            newBuffer.Dispose();
            throw;
        }
    }

    // Rebuild the drain context in clip-local time so nested cached effects remain contiguous.
    public override AudioBuffer Flush(AudioProcessContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var drainContext = new AudioProcessContext(
            new TimeRange(_lastProcessedLocalEnd ?? InputEnd, context.TimeRange.Duration),
            context.SampleRate,
            context.AnimationSampler,
            context.OriginalTimeRange);

        var result = Inputs[0].Flush(drainContext);

        // Advance the local end so a later partial drain continues from this block.
        _lastProcessedLocalEnd = drainContext.TimeRange.End;
        return result;
    }

    // Drain residual latency into the remaining capacity from the clip-local terminal position.
    private void AppendFlushedTail(AudioProcessContext context, AudioBuffer newBuffer, int writeOffset)
    {
        // A full terminal window has no capacity for tail data; recovery then requires a later window.
        int capacity = newBuffer.SampleCount - writeOffset;
        if (capacity <= 0)
            return;

        int latency = Inputs[0].GetDrainLatencySamples(context.SampleRate);
        InlineDrainLatencySamples = latency;
        int drainCount = Math.Min(latency, capacity);
        if (drainCount <= 0)
            return;

        var drainContext = new AudioProcessContext(
            new TimeRange(
                InputEnd,
                AudioProcessContext.GetDurationForSampleCount(drainCount, context.SampleRate)),
            context.SampleRate,
            context.AnimationSampler,
            context.OriginalTimeRange);

        using var tail = Inputs[0].Flush(drainContext);
        int copyCount = Math.Min(tail.SampleCount, drainCount);
        if (copyCount > 0)
        {
            tail.CopyTo(newBuffer, writeOffset, copyCount);
        }

        // Preserve the advanced position so a later partial drain continues contiguously.
        _lastProcessedLocalEnd = drainContext.TimeRange.End;
    }
}
