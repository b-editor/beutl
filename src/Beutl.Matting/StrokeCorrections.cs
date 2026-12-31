using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Beutl.Media.Mattes;

namespace Beutl.Matting;

// What was painted in one place on one frame, from which it is followed to the frames around it. What the clicks of the model make of the
// painted cells is followed rather than the cells themselves, as a hand paints past the edge and leaves gaps.
internal sealed class PaintedAnchor : TrackAnchor
{
    private const int Side = ITrackerModel.MaskSide;
    // The model is told what was painted as a mask that is as sure as one gets.
    private const float Sure = 10;
    private const int ClickCount = 3;
    // A candidate that shares less than this with what was painted is about something else.
    private const float LeastShared = 0.5f;

    private readonly bool[] _cells;

    // Cells of the tracker's masks, over the whole picture.
    public PaintedAnchor(int frame, bool[] cells)
        : base(frame)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(cells.Length, ITrackerModel.MaskLength);
        _cells = cells;
        Hash = CreateHash("painted", frame, cells);
    }

    public override string Hash { get; }

    public ReadOnlySpan<bool> Cells => _cells;

    public override TrackEntry Start(ITrackerModel model, IEncodedFrame frame)
    {
        float[] painted = [.. _cells.Select(static cell => cell ? Sure : -Sure)];
        TrackedCandidates candidates = model.Click(frame, FindClicks(_cells), painted);
        TrackedMask? best = null;
        float most = -1;
        foreach (TrackedMask candidate in candidates.Masks)
        {
            float shared = Compare(candidate.Logits, _cells);
            if (shared > most)
                (best, most) = (candidate, shared);
        }

        // It is there, whatever the model makes of it, as somebody painted it.
        return TrackEntry.Of(new TrackedMask(
            most >= LeastShared ? best!.Logits : painted, best!.Pointer, Math.Max(best.Presence, 1)));
    }

    internal static string CreateHash(string kind, int frame, bool[] cells)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Encoding.ASCII.GetBytes(kind));
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(number, frame);
        hash.AppendData(number);
        var bits = new byte[(cells.Length + 7) / 8];
        for (int i = 0; i < cells.Length; i++)
        {
            if (cells[i])
                bits[i / 8] |= (byte)(1 << (i % 8));
        }

        hash.AppendData(bits);
        return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 16));
    }

    // What two masks share, as a part of all that is in either.
    private static float Compare(float[] logits, bool[] cells)
    {
        int both = 0, either = 0;
        for (int i = 0; i < cells.Length; i++)
        {
            bool isIn = logits[i] > 0;
            both += isIn && cells[i] ? 1 : 0;
            either += isIn || cells[i] ? 1 : 0;
        }

        return either == 0 ? 0 : (float)both / either;
    }

    // The deepest cell of what was painted, and then cells that are both deep and far from the ones before.
    internal static SubjectClick[] FindClicks(bool[] cells)
    {
        int[] depth = FindDepth(cells);
        int deepest = Array.IndexOf(depth, depth.Max());
        int enough = Math.Max(2, depth[deepest] * 2 / 5);
        var chosen = new List<int> { deepest };
        while (chosen.Count < ClickCount)
        {
            int next = -1;
            float best = 0;
            for (int i = 0; i < depth.Length; i++)
            {
                if (depth[i] == 0)
                    continue;

                float away = chosen.Min(other => Distance(i, other));
                float score = away * Math.Min(depth[i], enough);
                if (score > best)
                    (next, best) = (i, score);
            }

            if (next < 0)
                break;
            chosen.Add(next);
        }

        return [.. chosen.Select(cell => new SubjectClick(((cell % Side) + 0.5f) / Side, ((cell / Side) + 0.5f) / Side, true))];

        static float Distance(int a, int b)
        {
            int x = (a % Side) - (b % Side), y = (a / Side) - (b / Side);
            return MathF.Sqrt((x * x) + (y * y));
        }
    }

    // How many steps each cell is from one that was not painted, by two sweeps. Past the edge of the picture nothing is.
    private static int[] FindDepth(bool[] cells)
    {
        var depth = new int[cells.Length];
        for (int y = 0; y < Side; y++)
        {
            for (int x = 0; x < Side; x++)
            {
                int i = (y * Side) + x;
                depth[i] = cells[i] ? 1 + Math.Min(x > 0 ? depth[i - 1] : 0, y > 0 ? depth[i - Side] : 0) : 0;
            }
        }

        for (int y = Side - 1; y >= 0; y--)
        {
            for (int x = Side - 1; x >= 0; x--)
            {
                int i = (y * Side) + x;
                if (depth[i] > 0)
                    depth[i] = Math.Min(depth[i], 1 + Math.Min(x < Side - 1 ? depth[i + 1] : 0, y < Side - 1 ? depth[i + Side] : 0));
            }
        }

        return depth;
    }
}

// What is left of a track on a frame where the opposite was painted over it, from which it is followed on.
internal sealed class TrimmedAnchor(TrackAnchor before, int frame, bool[] opposite, TrackEntry left) : TrackAnchor(frame)
{
    public override string Hash { get; } = PaintedAnchor.CreateHash(before.Hash, frame, opposite);

    public override TrackEntry Start(ITrackerModel model, IEncodedFrame frame) => left;
}

// One place that was painted, and how far it is followed. On its own frame the model cuts it out as well, as a hand paints past the edge.
internal sealed record PaintedPatch(PaintedAnchor Anchor, bool Keeps, int Reach)
{
    public int Frame => Anchor.Frame;

    public bool Covers(int frame) => Math.Abs((long)frame - Frame) <= Reach;
}

// The strokes of the brush on the frames of one file.
internal sealed class StrokeCorrections
{
    private const int Side = ITrackerModel.MaskSide;
    // Smaller than the smallest brush makes, as what is left where strokes lie over each other. The model has nothing to go by there.
    private const int LeastCells = 8;
    // Each is followed by itself, so more would take a day. Those after them hold as they were painted.
    private const int MaxPatches = 256;
    // Where a stroke only brushes against what was followed, that is left as it is.
    private const int LeastTrimmed = 4;
    private const byte Half = 127;

    private static readonly ConditionalWeakTable<BackgroundRemovalStrokes, StrokeCorrections> s_videos = [];
    private static readonly ConditionalWeakTable<BackgroundRemovalStrokes, StrokeCorrections> s_stills = [];

    private readonly Dictionary<int, PaintedFrame> _frames;

    // The strokes come with their place among all.
    private sealed class PaintedFrame(ImmutableArray<(int Order, BackgroundRemovalStroke Stroke)> strokes)
    {
        private StrokeRaster? _all;
        private StrokeRaster? _exact;

        public bool[] Kept { get; } = new bool[ITrackerModel.MaskLength];

        public bool[] Removed { get; } = new bool[ITrackerModel.MaskLength];

        public ImmutableArray<(int Order, BackgroundRemovalStroke Stroke)> Strokes => strokes;

        // Which of the strokes made something that is followed.
        public bool[] IsFollowed { get; } = new bool[strokes.Length];

        // Every stroke as it was painted, which is what is known until the model has looked at them.
        public StrokeRaster GetAll(int width, int height)
            => Get(ref _all, width, height, static (raster, stroke, _) => raster.Paint(stroke.Points.AsSpan(), stroke.RadiusX, stroke.RadiusY, stroke.Keeps));

        // Those that hold as they were painted. What is followed was cut out by the model, and takes back what was painted there before.
        public StrokeRaster GetExact(int width, int height)
            => Get(ref _exact, width, height, static (raster, stroke, isFollowed)
                => raster.Paint(stroke.Points.AsSpan(), stroke.RadiusX, stroke.RadiusY, isFollowed ? null : stroke.Keeps));

        // It is only read once it is there, so another thread may make it as well.
        private StrokeRaster Get(
            ref StrokeRaster? kept, int width, int height, Action<StrokeRaster, BackgroundRemovalStroke, bool> paint)
        {
            StrokeRaster? raster = Volatile.Read(ref kept);
            if (raster != null && raster.Width == width && raster.Height == height)
                return raster;

            raster = new StrokeRaster(width, height);
            for (int i = 0; i < strokes.Length; i++)
                paint(raster, strokes[i].Stroke, IsFollowed[i]);
            Volatile.Write(ref kept, raster);
            return raster;
        }
    }

    private StrokeCorrections(BackgroundRemovalStrokes strokes, bool isStill)
    {
        // An image has the one frame 0.
        _frames = strokes
            .Select(static (stroke, order) => (Order: order, Stroke: stroke))
            .Where(item => !isStill || item.Stroke.Frame == 0)
            .GroupBy(static item => item.Stroke.Frame)
            .ToDictionary(static frame => frame.Key, static frame => new PaintedFrame([.. frame]));
        var patches = new List<(int Order, PaintedPatch Patch)>();
        foreach ((int number, PaintedFrame frame) in _frames)
            AddPatches(patches, number, frame);
        Patches = [.. patches.OrderBy(static item => item.Order).Select(static item => item.Patch)];
    }

    // Those of a video or an image, or null without any.
    public static StrokeCorrections? Of(BackgroundRemovalStrokes? strokes, bool isStill)
        => strokes is not { Count: > 0 } ? null
            : isStill ? s_stills.GetValue(strokes, static painted => new StrokeCorrections(painted, isStill: true))
            : s_videos.GetValue(strokes, static painted => new StrokeCorrections(painted, isStill: false));

    // What is looked for and followed, in the order it was painted.
    public ImmutableArray<PaintedPatch> Patches { get; }

    // Whether the strokes that hold on a frame keep something, or only remove, and null where none does.
    public bool? KeepsOn(int frame)
    {
        bool? keeps = null;
        foreach ((int _, BackgroundRemovalStroke stroke) in _frames.Values.SelectMany(static painted => painted.Strokes))
        {
            if (stroke.Covers(frame))
                keeps = stroke.Keeps || keeps == true;
        }

        return keeps;
    }

    public IEnumerable<PaintedPatch> On(int frame) => Patches.Where(patch => patch.Covers(frame));

    // The frames between a patch and another frame on which the opposite was painted, from the patch on. The strokes hold on the other
    // frame itself, whatever is followed to it.
    public IEnumerable<int> FindOpposed(PaintedPatch patch, int target)
    {
        int direction = Math.Sign(target - patch.Frame);
        return _frames
            .Where(frame => (frame.Key - patch.Frame) * direction > 0 && (target - frame.Key) * direction > 0
                && (patch.Keeps ? frame.Value.Removed : frame.Value.Kept).AsSpan().Contains(true))
            .Select(static frame => frame.Key)
            .Order(Comparer<int>.Create((a, b) => a.CompareTo(b) * direction));
    }

    // The anchor from which a patch is followed on past a frame on which the opposite was painted: the one before where that is somewhere
    // else, and null where nothing of the patch is left.
    public TrackAnchor? Trim(TrackAnchor anchor, PaintedPatch patch, int frame, TrackEntry entry)
    {
        bool[] opposite = patch.Keeps ? _frames[frame].Removed : _frames[frame].Kept;
        int trimmed = 0, left = 0;
        var mask = (sbyte[])entry.Mask.Clone();
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] <= 0)
                continue;
            if (opposite[i])
                trimmed++;
            else
                left++;
        }

        if (!entry.IsThere || trimmed < LeastTrimmed)
            return anchor;
        if (left < LeastCells)
            return null;

        for (int i = 0; i < mask.Length; i++)
        {
            if (opposite[i])
                mask[i] = TrackEntry.SurelyNot;
        }

        return new TrimmedAnchor(anchor, frame, opposite, new TrackEntry(entry.Presence, entry.Pointer, mask));
    }

    // The matte with what was followed to its frame, in the order it was painted, and then with the strokes of the frame itself: those that
    // hold as they were painted, and all of them while something is missing.
    public BackgroundMatte Apply(BackgroundMatte matte, int frame, IReadOnlyList<(bool Keeps, TrackEntry Entry)> followed, bool isComplete)
    {
        _frames.TryGetValue(frame, out PaintedFrame? own);
        if (own == null && followed.Count == 0)
            return matte;

        byte[] values = matte.Values.ToArray();
        foreach ((bool keeps, TrackEntry entry) in followed)
            Apply(values, matte.Width, matte.Height, entry.Mask, keeps);
        if (own != null)
            (isComplete ? own.GetExact(matte.Width, matte.Height) : own.GetAll(matte.Width, matte.Height)).Apply(values);
        return new BackgroundMatte(matte.Width, matte.Height, values);
    }

    // The masks of the tracker are a third as wide as a matte, so the edge is drawn between its cells, where the model is undecided.
    private static void Apply(byte[] values, int width, int height, sbyte[] mask, bool keeps)
    {
        int left = Side, top = Side, right = -1, bottom = -1;
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] <= 0)
                continue;
            (int y, int x) = Math.DivRem(i, Side);
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x);
            bottom = Math.Max(bottom, y);
        }

        if (right < 0)
            return;

        int firstX = Math.Max(0, (left - 1) * width / Side), endX = Math.Min(width, (((right + 2) * width) / Side) + 1);
        int firstY = Math.Max(0, (top - 1) * height / Side), endY = Math.Min(height, (((bottom + 2) * height) / Side) + 1);
        for (int y = firstY; y < endY; y++)
        {
            float v = Math.Clamp(((y + 0.5f) * Side / height) - 0.5f, 0, Side - 1);
            int v0 = (int)v;
            int upper = v0 * Side, lower = Math.Min(v0 + 1, Side - 1) * Side;
            float fy = v - v0;
            for (int x = firstX; x < endX; x++)
            {
                float u = Math.Clamp(((x + 0.5f) * Side / width) - 0.5f, 0, Side - 1);
                int u0 = (int)u, u1 = Math.Min(u0 + 1, Side - 1);
                float fx = u - u0;
                float above = mask[upper + u0] + ((mask[upper + u1] - mask[upper + u0]) * fx);
                float below = mask[lower + u0] + ((mask[lower + u1] - mask[lower + u0]) * fx);
                float step = above + ((below - above) * fy);
                // Full where the model is sure by one of its logits, which is four steps of the mask. Farther out it leaves smears.
                int cover = Math.Clamp((int)((step * 32) + 128), 0, byte.MaxValue);
                if (cover == 0)
                    continue;

                int at = (y * width) + x;
                values[at] = keeps
                    ? Math.Max(values[at], (byte)cover)
                    : Math.Min(values[at], (byte)(byte.MaxValue - cover));
            }
        }
    }

    // Strokes of one kind that touch are one place, however many a hand made of it. Where strokes lie over each other, the last one holds.
    private static void AddPatches(List<(int Order, PaintedPatch Patch)> patches, int number, PaintedFrame frame)
    {
        ImmutableArray<(int Order, BackgroundRemovalStroke Stroke)> strokes = frame.Strokes;
        var last = new int[ITrackerModel.MaskLength];
        for (int index = 0; index < strokes.Length; index++)
        {
            BackgroundRemovalStroke stroke = strokes[index].Stroke;
            var raster = new StrokeRaster(Side, Side);
            raster.Paint(stroke.Points.AsSpan(), stroke.RadiusX, stroke.RadiusY, keeps: true);
            for (int i = 0; i < last.Length; i++)
            {
                if (raster.Apply(0, i) > Half)
                    last[i] = index + 1;
            }
        }

        for (int i = 0; i < last.Length; i++)
        {
            if (last[i] > 0)
                (strokes[last[i] - 1].Stroke.Keeps ? frame.Kept : frame.Removed)[i] = true;
        }

        var isSeen = new bool[last.Length];
        var open = new Stack<int>();
        for (int start = 0; start < last.Length; start++)
        {
            if (last[start] == 0 || isSeen[start] || strokes[last[start] - 1].Stroke.Reach == 0)
                continue;

            BackgroundRemovalStroke kind = strokes[last[start] - 1].Stroke;
            var cells = new bool[last.Length];
            int count = 0, first = int.MaxValue;
            isSeen[start] = true;
            open.Push(start);
            while (open.TryPop(out int cell))
            {
                cells[cell] = true;
                count++;
                first = Math.Min(first, last[cell]);
                (int y, int x) = Math.DivRem(cell, Side);
                for (int row = Math.Max(0, y - 1); row <= Math.Min(Side - 1, y + 1); row++)
                {
                    for (int column = Math.Max(0, x - 1); column <= Math.Min(Side - 1, x + 1); column++)
                    {
                        int next = (row * Side) + column;
                        if (!isSeen[next] && last[next] > 0
                            && strokes[last[next] - 1].Stroke is var other && other.Keeps == kind.Keeps && other.Reach == kind.Reach)
                        {
                            isSeen[next] = true;
                            open.Push(next);
                        }
                    }
                }
            }

            if (count < LeastCells || patches.Count >= MaxPatches)
                continue;

            for (int i = 0; i < cells.Length; i++)
            {
                if (cells[i])
                    frame.IsFollowed[last[i] - 1] = true;
            }

            patches.Add((strokes[first - 1].Order, new PaintedPatch(new PaintedAnchor(number, cells), kind.Keeps, kind.Reach)));
        }
    }
}
