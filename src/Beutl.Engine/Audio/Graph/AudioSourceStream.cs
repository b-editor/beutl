using Beutl.Media;

namespace Beutl.Audio.Graph;

// Continuous source cursor and timestamp conversion shared by independent audio processors.
internal sealed class AudioSourceStream(int sampleRate, int channels, Func<MediaTime, MediaTime> mapTime)
{
    // Allow only sample-boundary quantization, not a short seek.
    private const double SeekToleranceSamples = 2;
    private double _nextOutputStart;
    private bool _sourceCursorMatchesOutputTimeline;
    public long Position { get; private set; }
    public bool IsInitialized { get; private set; }
    public bool CanPassThroughDrain => !IsInitialized || _sourceCursorMatchesOutputTimeline;

    public bool Begin(double outputStartSeconds, double sourceStartSeconds, bool forceReanchor = false)
    {
        bool seek = !IsInitialized || forceReanchor
            || Math.Abs(outputStartSeconds - _nextOutputStart) * sampleRate > SeekToleranceSamples;
        if (seek)
        {
            Position = (long)Math.Round(sourceStartSeconds * sampleRate);
            IsInitialized = true;
        }
        return seek;
    }

    public void TrackPassthrough(AudioProcessContext context, int sampleCount)
    {
        double start = context.TimeRange.Start.ToSeconds();
        Position = (long)Math.Round(start * sampleRate) + sampleCount;
        _nextOutputStart = start + (double)sampleCount / sampleRate;
        IsInitialized = true;
        _sourceCursorMatchesOutputTimeline = true;
    }

    public void Complete(AudioProcessContext context, int sampleCount)
    {
        _nextOutputStart = context.TimeRange.Start.ToSeconds() + (double)sampleCount / sampleRate;
        _sourceCursorMatchesOutputTimeline = false;
    }

    public void Invalidate() => IsInitialized = false;

    public void MoveTo(long position) => Position = position;

    // A fractional end still contains the sample it cuts into.
    public static long ToEndSample(double value)
    {
        double rounded = Math.Round(value);
        return checked((long)(Math.Abs(value - rounded) < 1e-6 ? rounded : Math.Ceiling(value)));
    }

    // Where live input stops: the end of a finite source or this block's terminal, whichever comes first.
    public long? GetInputEnd(AudioNode input, AudioProcessContext context)
    {
        double? end = input.GetFiniteSourceEndSample(sampleRate);
        if (context.ProcessEndTime is { } terminal)
        {
            double terminalSample = mapTime(terminal).ToSeconds() * sampleRate;
            end = end is { } finite ? Math.Min(finite, terminalSample) : terminalSample;
        }

        return end is { } value && double.IsFinite(value) ? ToEndSample(value) : null;
    }

    public int Read(Span<float> buffer, AudioNode input, AudioProcessContext context, bool draining, long? end = null)
    {
        if (buffer.IsEmpty)
            return 0;
        int requestedFrames = buffer.Length / channels;
        if (end is { } terminal)
        {
            requestedFrames = (int)Math.Min(requestedFrames, Math.Max(0, terminal - Position));
            if (requestedFrames == 0)
                return 0;
        }
        var range = new TimeRange(MediaTime.FromSamples(Position, sampleRate),
            AudioProcessContext.GetDurationForSampleCount(requestedFrames, sampleRate));
        var subContext = new AudioProcessContext(range, sampleRate, context.AnimationSampler, context.OriginalTimeRange)
        {
            ProcessEndTime = context.ProcessEndTime is { } processEnd ? mapTime(processEnd) : null,
            ClipEndTime = context.ClipEndTime is { } clipEnd ? mapTime(clipEnd) : null
        };
        // This reader consumes the pooled input fully; ownership does not escape it.
        using AudioBuffer result = draining ? input.Flush(subContext) : input.Process(subContext);
        if (result.ChannelCount != channels)
            throw new InvalidOperationException("Upstream channel count does not match the audio stream.");
        int count = Math.Min(requestedFrames, result.SampleCount);
        AudioConversion.Interleave(result, count, buffer);
        Position += count;
        return count * channels;
    }

    public static bool UpstreamChangedAndCapture(AudioNode node, ref List<AudioNode>? snapshot)
    {
        // Fast path: verify a single-input linear chain (the common case) with zero allocations.
        if (snapshot is not null && TryMatchLinearChain(node, snapshot))
            return false;

        var current = new List<AudioNode>(snapshot?.Count ?? 4);
        CollectUpstream(node, current, new HashSet<AudioNode>());

        bool changed = snapshot is null || snapshot.Count != current.Count;
        if (!changed)
        {
            for (int i = 0; i < current.Count; i++)
            {
                if (!ReferenceEquals(snapshot![i], current[i]))
                {
                    changed = true;
                    break;
                }
            }
        }

        if (changed)
            snapshot = current;

        return changed;
    }

    private static bool TryMatchLinearChain(AudioNode root, List<AudioNode> snapshot)
    {
        AudioNode current = root;
        int index = 0;
        while (true)
        {
            int count = current.Inputs.Count;
            if (count == 0)
                return index == snapshot.Count;
            if (count != 1)
                return false;

            AudioNode next = current.Inputs[0];
            if (index >= snapshot.Count || !ReferenceEquals(snapshot[index], next))
                return false;

            index++;
            current = next;
        }
    }

    private static void CollectUpstream(AudioNode node, List<AudioNode> acc, HashSet<AudioNode> visited)
    {
        foreach (var input in node.Inputs)
        {
            // Dedupe so a diamond upstream cannot blow up the walk or perturb the snapshot.
            if (!visited.Add(input))
                continue;

            acc.Add(input);
            CollectUpstream(input, acc, visited);
        }
    }
}
