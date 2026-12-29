namespace Beutl.Media.Mattes;

/// <summary>Consecutive frames of a video, from <paramref name="Start"/> up to and without <paramref name="End"/>.</summary>
public readonly record struct MatteFrameRange(int Start, int End)
{
    public int Count => End - Start;
}

/// <summary>Frames of a video, as ranges of their numbers. The one picture of an image is the frame 0.</summary>
/// <remarks>It does not change, and can be read from any thread.</remarks>
public sealed class MatteFrameSet : IEquatable<MatteFrameSet>
{
    private readonly MatteFrameRange[] _ranges;

    private MatteFrameSet(MatteFrameRange[] ranges)
    {
        _ranges = ranges;
        foreach (MatteFrameRange range in ranges)
            Count += range.Count;
    }

    public static MatteFrameSet Empty { get; } = new([]);

    /// <summary>The ranges, in their order, none of which touches another.</summary>
    public IReadOnlyList<MatteFrameRange> Ranges => _ranges;

    /// <summary>How many frames there are.</summary>
    public int Count { get; }

    public bool IsEmpty => _ranges.Length == 0;

    /// <summary>Gets the set of <paramref name="frames"/>, which may be in any order and name a frame more than once.</summary>
    public static MatteFrameSet Of(IEnumerable<int> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        int[] sorted = [.. frames];
        Array.Sort(sorted);
        var ranges = new List<MatteFrameRange>();
        foreach (int frame in sorted)
        {
            if (ranges.Count > 0 && ranges[^1] is var last && frame <= last.End)
                ranges[^1] = last with { End = Math.Max(last.End, frame + 1) };
            else
                ranges.Add(new MatteFrameRange(frame, frame + 1));
        }

        return ranges.Count == 0 ? Empty : new MatteFrameSet([.. ranges]);
    }

    /// <summary>Gets the set of the frames from <paramref name="start"/> up to and without <paramref name="end"/>.</summary>
    public static MatteFrameSet Range(int start, int end) => end > start ? new([new MatteFrameRange(start, end)]) : Empty;

    public bool Contains(int frame)
    {
        int low = 0;
        int high = _ranges.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            if (frame < _ranges[middle].Start)
                high = middle - 1;
            else if (frame >= _ranges[middle].End)
                low = middle + 1;
            else
                return true;
        }

        return false;
    }

    public MatteFrameSet Union(MatteFrameSet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.IsEmpty)
            return this;
        if (IsEmpty)
            return other;

        var ranges = new List<MatteFrameRange>(_ranges.Length + other._ranges.Length);
        foreach (MatteFrameRange range in _ranges.Concat(other._ranges).OrderBy(range => range.Start))
        {
            if (ranges.Count > 0 && ranges[^1] is var last && range.Start <= last.End)
                ranges[^1] = last with { End = Math.Max(last.End, range.End) };
            else
                ranges.Add(range);
        }

        return new MatteFrameSet([.. ranges]);
    }

    /// <summary>Every frame, from the first to the last.</summary>
    public IEnumerable<int> Enumerate()
    {
        foreach (MatteFrameRange range in _ranges)
        {
            for (int frame = range.Start; frame < range.End; frame++)
                yield return frame;
        }
    }

    public bool Equals(MatteFrameSet? other) => other != null && _ranges.AsSpan().SequenceEqual(other._ranges);

    public override bool Equals(object? obj) => Equals(obj as MatteFrameSet);

    public override int GetHashCode() => HashCode.Combine(_ranges.Length, Count, _ranges.Length > 0 ? _ranges[0].Start : 0);

    public override string ToString() => string.Join(", ", _ranges.Select(range => $"{range.Start}..{range.End}"));
}
