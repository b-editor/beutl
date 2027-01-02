using Beutl.Animation.Easings;

namespace Beutl.Animation;

// The keyframes one edit has added at one time, from its first value to its end. An edit that ends with the value the
// animation made there before takes them out again, so that it leaves nothing behind. Beside them it holds the parts next
// to the keyframes it found there and writes to, where their control points lie far outside 0 to 1.
internal sealed class AddedKeyFrames
{
    // A share of a spline more than this outside 0 to 1 puts a control point further past one of the two keyframes than the
    // whole rise between them. A split leaves such shares on a part that hardly rises, and a later value multiplies them by
    // its new rise. Smaller ones are of easings that somebody chose, such as easeOutBack, which an edit leaves as they are.
    private const float FarOutside = 1;

    private readonly List<Entry> _entries = [];
    private readonly List<Part> _held = [];

    // Whether each of them has the value the animation made there before.
    public bool AreUnchanged => _entries.TrueForAll(entry => entry.IsUnchanged);

    // Adds a keyframe to animation at keyTime, which is on its clock and has none on that frame.
    public KeyFrame<T> Add<T>(KeyFrameAnimation<T> animation, MediaTime keyTime)
        => (KeyFrame<T>)Add(animation, keyTime, () => KeyFrameInsertion.Insert(animation, null, keyTime, forEdit: true))!;

    // The same for an edit that puts the keyframe in itself: insert adds it to animation at keyTime, or gives null where it
    // adds none.
    public IKeyFrame? Add(IKeyFrameAnimation animation, MediaTime keyTime, Func<IKeyFrame?> insert)
    {
        (IKeyFrame? previous, IKeyFrame? next) = animation.GetPreviousAndNextKeyFrame(keyTime);
        Easing? easing = next?.Easing.Value;
        int count = animation.KeyFrames.Count;
        if (insert() is not { } keyFrame)
            return null;

        // A fitted movement can need further keys between the same neighbours. Its handles are
        // already bounded by KeyFrameFit, so only a two-way split needs fitting on subsequent edits.
        var entry = new Entry(animation, keyFrame, keyFrame.Value);
        if (previous != null && next != null && !ReferenceEquals(next.Easing.Value, easing))
        {
            entry.Next = next;
            entry.Original = easing;
            entry.Replacement = next.Easing.Value;
            if (animation.KeyFrames.Count > count + 1)
            {
                entry.Further = [.. animation.KeyFrames.Skip(animation.KeyFrames.IndexOf(previous) + 1)
                    .TakeWhile(key => key != next).Where(key => key != keyFrame)];
            }
            else if (keyFrame.Easing.Value is SplineEasing && next.Easing.Value is SplineEasing)
            {
                entry.Before = new Part(animation, previous, keyFrame);
                entry.After = new Part(animation, keyFrame, next);
            }
        }
        _entries.Add(entry);
        return keyFrame;
    }

    // Call before an edit writes to keyFrame, which it found in animation. Holds the parts beside it as they are, so that
    // they are fitted like those of a split. Only the first call of an edit for a part counts, and a part next to a keyframe
    // that this edit added is the split's to hold.
    public void Hold(IKeyFrameAnimation animation, IKeyFrame keyFrame)
        => HoldForDelta(animation, keyFrame, null);

    // The same delta moves both keys, so the part between them keeps its rise, even if rounding
    // the new values would make it look slightly different.
    public void HoldForDelta(IKeyFrameAnimation animation, IKeyFrame? previous, IKeyFrame? next)
    {
        if ((previous ?? next) is not { } first) return;
        int index = animation.KeyFrames.IndexOf(first);
        if (index < 0) return;

        if (index > 0) HoldPart(animation, animation.KeyFrames[index - 1], first);
        if (previous != null && next != null) index++;
        if (index + 1 < animation.KeyFrames.Count) HoldPart(animation, next ?? first, animation.KeyFrames[index + 1]);
    }

    // Fits the easing of each part that adding a keyframe split off, or that is held, to the values its two keyframes have
    // now. An edit calls this after every value it writes, and each call starts from what the split left or the edit found.
    public void FitEasings()
    {
        foreach (Part part in FindParts()) Fit([part]);
    }

    // The same for the properties of one joined row, whose keyframes lie at the same times and share their easings. What
    // all of them rise by fits each easing, as it would for one value made of them.
    public static void FitEasingsTogether(IReadOnlyList<AddedKeyFrames> row)
    {
        foreach (var parts in row.SelectMany(added => added.FindParts())
                     .GroupBy(part => (part.Start.KeyTime.Value, part.End.KeyTime.Value,
                         part.Split.X1, part.Split.Y1, part.Split.X2, part.Split.Y2)))
        {
            Fit([.. parts]);
        }
    }

    // Takes out those that are unchanged and gives the keyframe after each the easing it had, which adding one splits.
    public void RemoveUnchanged()
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            Entry entry = _entries[i];
            if (!entry.IsUnchanged || !entry.Animation.KeyFrames.Contains(entry.KeyFrame)) continue;

            if (entry.Next is { } next && (entry.After?.IsInPlace ?? ReferenceEquals(next.Easing.Value, entry.Replacement)))
                next.Easing.Value = entry.Original!;
            foreach (IKeyFrame key in entry.Further) entry.Animation.KeyFrames.Remove(key);
            entry.Animation.KeyFrames.Remove(entry.KeyFrame);
            _entries.RemoveAt(i);
        }
    }

    public void Clear()
    {
        _entries.Clear();
        _held.Clear();
    }

    // The parts that still have their easings from here: a later split or edit can have given a keyframe another.
    private IEnumerable<Part> FindParts()
        => _entries.Where(entry => entry.Animation.KeyFrames.Contains(entry.KeyFrame))
            .SelectMany(entry => new[] { entry.Before, entry.After })
            .OfType<Part>()
            .Concat(_held)
            .Where(part => part.IsInPlace);

    private void HoldPart(IKeyFrameAnimation animation, IKeyFrame start, IKeyFrame end)
    {
        // Held already, unless something else has given end another easing, as an undo does.
        if (IsAdded(start) || IsAdded(end) || _held.Exists(part => ReferenceEquals(part.End, end) && part.IsInPlace)) return;

        if (NeedsFit(end.Easing.Value)) _held.Add(new Part(animation, start, end));
    }

    internal static bool NeedsFit(Easing easing)
    {
        return easing is SplineEasing spline && spline.GetType() == typeof(SplineEasing)
            && (IsFarOutside(spline.Y1) || IsFarOutside(spline.Y2));

        static bool IsFarOutside(float share) => share is < -FarOutside or > 1 + FarOutside;
    }

    private bool IsAdded(IKeyFrame keyFrame) => _entries.Exists(entry => ReferenceEquals(entry.KeyFrame, keyFrame));

    // One fit for the parts that move as one.
    private static void Fit(IReadOnlyList<Part> parts)
    {
        List<double> oldRise = [], newRise = [];
        SplineEasing split = parts[0].Split;
        SplineEasing fitted = parts.All(part => part.TryReadRises(oldRise, newRise))
            ? SplitEasingFit.Fit(split, oldRise, newRise)
            : split;

        for (int i = 0; i < parts.Count; i++)
        {
            // Each keyframe has an easing of its own.
            parts[i].Use(ReferenceEquals(fitted, split) ? parts[i].Split
                : i == 0 ? fitted : (SplineEasing)fitted.Copy());
        }
    }

    // One insertion and what it changed between its two neighbours.
    private sealed record Entry(IKeyFrameAnimation Animation, IKeyFrame KeyFrame, object? Value)
    {
        public IKeyFrame? Next { get; set; }
        public Easing? Original { get; set; }
        public Easing? Replacement { get; set; }
        public IKeyFrame[] Further { get; set; } = [];
        public Part? Before { get; set; }
        public Part? After { get; set; }
        public bool IsUnchanged => Equals(KeyFrame.Value, Value);
    }

    // What a split left between Start and End of an animation, or what an edit found there: End's easing, and the values the
    // two keyframes had then.
    private sealed class Part(IKeyFrameAnimation animation, IKeyFrame start, IKeyFrame end)
    {
        private readonly object? _startValue = start.Value;
        private readonly object? _endValue = end.Value;
        private Easing _easing = end.Easing.Value;

        public SplineEasing Split { get; } = (SplineEasing)end.Easing.Value;

        public IKeyFrame Start => start;

        public IKeyFrame End => end;

        // Whether End still has the easing that this gave it.
        public bool IsInPlace => ReferenceEquals(end.Easing.Value, _easing);

        // Adds what the part rose by at the split, and what it rises by now. False when the two cannot be compared.
        public bool TryReadRises(List<double> oldRise, List<double> newRise)
        {
            if (_startValue is not { } oldStart || _endValue is not { } oldEnd
                || start.Value is not { } newStart || end.Value is not { } newEnd
                // A keyframe in another unit than it had.
                || ComponentAnimations.FindRise(oldStart, newStart) is null
                || ComponentAnimations.FindRise(oldEnd, newEnd) is null
                || ComponentAnimations.FindRise(animation, oldStart, oldEnd, end.KeyTime.Value) is not { } before
                || ComponentAnimations.FindRise(animation, newStart, newEnd, end.KeyTime.Value) is not { } now
                // Meshes of other sizes than these had: their numbers are not of the same points.
                || before.Length != now.Length)
            {
                return false;
            }

            oldRise.AddRange(before);
            newRise.AddRange(now);
            return true;
        }

        // A new object, as an edit of the control points of one in place raises no change of its keyframe.
        public void Use(SplineEasing easing)
        {
            if (!easing.ValuesEqual(_easing)) end.Easing.Value = _easing = easing;
        }
    }
}
