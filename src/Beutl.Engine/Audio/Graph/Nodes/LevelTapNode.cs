using Beutl.Media;

namespace Beutl.Audio.Graph.Nodes;

// A pass-through that remembers what its branch played. A SoundGroup places one on each child branch so the
// composer can detect ducking even when the child is mixed by the group instead of being a top-level entry.
internal sealed class LevelTapNode : AudioNode
{
    // A lookahead effect can pull the same output block in many small reads, and a later block needs the reads
    // that reached past the previous block's end. Reads that follow one another share a segment of up to a second,
    // so the cap on segments keeps a pathological block from growing without bound and no ordinary one reaches it.
    private const int MaxSegments = 64;
    private const int MinimumRunCapacity = 4096;

    private readonly List<PeakSegment> _segments = [];
    private readonly List<AudioBuffer> _pool = [];
    private TimeRange _lastBlock;
    private bool _hasBlock;
    // Whether the last segment began in this block. One from an earlier block is left to expire whole.
    private bool _canExtend;

    // The row of the sound this tap reads; the composer maps it to the layer the sound belongs to.
    public required int ZIndex { get; init; }

    // The context this tap sees is local to the clip above it; adding this gives scene time. It is the group's
    // start on the mixer path, and the pass-through clip's start on a branch outside the group's range.
    public required MediaTime TimeOffset { get; init; }

    public IReadOnlyList<PeakSegment> Segments => _segments;

    internal readonly record struct PeakSegment(MediaTime Start, int SampleRate, AudioBuffer Buffer, int Count);

    // Called by the composer before the owning entry is processed for a new output block.
    internal void BeginBlock(TimeRange block)
    {
        // Segments are valid only for forward progress. A replay of the same block (or any move backwards) starts
        // a new pass, so data recorded for those times must not be max-merged with the old pass.
        bool discontinuity = _hasBlock
            && (block.Start <= _lastBlock.Start
                || block.Start > _lastBlock.End + AudioProcessContext.TimestampQuantizationTolerance);
        if (discontinuity)
        {
            ClearSegments();
        }
        else
        {
            // A segment that ends before this block cannot contribute to it. Later segments may still hold the
            // read-ahead that covers the start of this block.
            for (int i = _segments.Count - 1; i >= 0; i--)
            {
                PeakSegment segment = _segments[i];
                MediaTime end = segment.Start + MediaTime.FromSamples(segment.Count, segment.SampleRate);
                if (end <= block.Start)
                {
                    _segments.RemoveAt(i);
                    Return(segment.Buffer);
                }
            }
        }

        _lastBlock = block;
        _hasBlock = true;
        _canExtend = false;
    }

    public override AudioBuffer Process(AudioProcessContext context)
        => PassThrough(Inputs[0].Process(context), context);

    public override AudioBuffer Flush(AudioProcessContext context)
        => PassThrough(Inputs[0].Flush(context), context);

    private AudioBuffer PassThrough(AudioBuffer input, AudioProcessContext context)
    {
        try
        {
            Record(input, context);
            return RecordProcessedOutput(input);
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    private void Record(AudioBuffer input, AudioProcessContext context)
    {
        int count = input.SampleCount;
        if (count == 0) return;

        int sampleRate = context.SampleRate;
        MediaTime start = context.TimeRange.Start + TimeOffset;
        // A read that re-covers time from this pass replaces the older data instead of max-merging with it.
        for (int i = _segments.Count - 1; i >= 0; i--)
        {
            PeakSegment segment = _segments[i];
            if (segment.Start >= start)
            {
                Return(segment.Buffer);
                _segments.RemoveAt(i);
            }
            else
            {
                long offset = (start - segment.Start).ToSamples(segment.SampleRate, MidpointRounding.AwayFromZero);
                if (offset < segment.Count)
                    _segments[i] = segment with { Count = (int)offset };
            }
        }

        if (_canExtend && _segments.Count > 0 && _segments[^1] is { } last && last.SampleRate == sampleRate
            && last.Count + count <= sampleRate
            && (start - last.Start).ToSamples(sampleRate, MidpointRounding.AwayFromZero) == last.Count)
        {
            AudioBuffer run = last.Buffer;
            if (run.SampleCount < last.Count + count)
            {
                run = Rent(sampleRate, Math.Max(last.Count + count, Math.Max(MinimumRunCapacity, Math.Min(run.SampleCount * 2, sampleRate))));
                last.Buffer.GetChannelData(0)[..last.Count].CopyTo(run.GetChannelData(0));
                Return(last.Buffer);
            }

            Record(input, run.GetChannelData(0).Slice(last.Count, count));
            _segments[^1] = last with { Buffer = run, Count = last.Count + count };
            return;
        }

        AudioBuffer peaks = Rent(sampleRate, count);
        Record(input, peaks.GetChannelData(0)[..count]);

        _segments.Add(new PeakSegment(start, sampleRate, peaks, count));
        _canExtend = true;
        if (_segments.Count > MaxSegments)
        {
            PeakSegment oldest = _segments[0];
            _segments.RemoveAt(0);
            Return(oldest.Buffer);
        }
    }

    private static void Record(AudioBuffer input, Span<float> values)
    {
        values.Clear();
        AudioMath.MaxAbsAcrossChannels(input, values);
    }

    private AudioBuffer Rent(int sampleRate, int count)
    {
        for (int i = 0; i < _pool.Count; i++)
        {
            AudioBuffer buffer = _pool[i];
            if (buffer.SampleRate == sampleRate && buffer.SampleCount >= count)
            {
                _pool.RemoveAt(i);
                return buffer;
            }
        }

        return new AudioBuffer(sampleRate, 1, count);
    }

    private void Return(AudioBuffer buffer)
    {
        if (_pool.Count < MaxSegments)
            _pool.Add(buffer);
        else
            buffer.Dispose();
    }

    private void ClearSegments()
    {
        foreach (PeakSegment segment in _segments)
            Return(segment.Buffer);
        _segments.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (PeakSegment segment in _segments)
                segment.Buffer.Dispose();
            _segments.Clear();
            foreach (AudioBuffer buffer in _pool)
                buffer.Dispose();
            _pool.Clear();
        }

        base.Dispose(disposing);
    }
}
