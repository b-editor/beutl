using Beutl.Media;

namespace Beutl.Models;

// Which parts of a scene playback could not render in time, in pieces of half a second. Used from any thread.
internal sealed class SkippedFrames
{
    // Of the frames of a piece, in one playback. A single one says little, such as while the media of an element opens.
    private const double SkippedShare = 0.12;
    private const int PiecesPerSecond = 2;

    private readonly Lock _lock = new();
    private readonly SortedSet<int> _pieces = [];
    private readonly Dictionary<int, int> _skipped = [];
    private Rational _rate;
    private int _pieceLength = 1;

    public bool IsEmpty
    {
        get
        {
            lock (_lock)
                return _pieces.Count == 0;
        }
    }

    // The parts are kept from one playback to the next, unless the frames have other numbers now.
    public void BeginPlayback(Rational rate)
    {
        lock (_lock)
        {
            _skipped.Clear();
            SetRateUnderLock(rate);
        }
    }

    public void Add(int frame)
    {
        lock (_lock)
        {
            int piece = Math.DivRem(frame, _pieceLength).Quotient;
            int count = _skipped.GetValueOrDefault(piece) + 1;
            _skipped[piece] = count;
            if (count >= Math.Min(_pieceLength, Math.Max(2, _pieceLength * SkippedShare)))
                _pieces.Add(piece);
        }
    }

    // Half-open and in order, with the parts next to each other joined.
    public (int Start, int End)[] GetRanges()
    {
        lock (_lock)
        {
            var ranges = new List<(int Start, int End)>();
            foreach (int piece in _pieces)
            {
                (int start, int end) = (piece * _pieceLength, (piece + 1) * _pieceLength);
                if (ranges.Count > 0 && ranges[^1].End == start)
                    ranges[^1] = (ranges[^1].Start, end);
                else
                    ranges.Add((start, end));
            }

            return [.. ranges];
        }
    }

    public (int Start, int End) GetPiece(int frame)
    {
        lock (_lock)
        {
            int piece = Math.DivRem(frame, _pieceLength).Quotient;
            return (piece * _pieceLength, (piece + 1) * _pieceLength);
        }
    }

    // For a part that has become light, such as after an edit.
    public void Forget(int frame) => Forget(frame, frame + 1);

    // Every part that has a frame of the range.
    public void Forget(int start, int end)
    {
        lock (_lock)
            _pieces.RemoveWhere(piece => (long)piece * _pieceLength < end && start < ((long)piece + 1) * _pieceLength);
    }

    // The parts that an earlier session had found.
    public void Restore(Rational rate, IEnumerable<(int Start, int End)> ranges)
    {
        lock (_lock)
        {
            SetRateUnderLock(rate);
            foreach ((int start, int end) in ranges)
            {
                for (int piece = Math.Max(0, start / _pieceLength); piece * _pieceLength < end; piece++)
                    _pieces.Add(piece);
            }
        }
    }

    private void SetRateUnderLock(Rational rate)
    {
        if (_rate == rate) return;

        _rate = rate;
        _pieceLength = Math.Max(1, (int)Math.Round(rate.ToDouble() / PiecesPerSecond));
        _pieces.Clear();
        _skipped.Clear();
    }
}
