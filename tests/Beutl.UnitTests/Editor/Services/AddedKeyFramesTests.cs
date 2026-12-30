using System.Numerics;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Services;
using Beutl.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Point = Beutl.Graphics.Point;
using RelativePoint = Beutl.Graphics.RelativePoint;
using RelativeUnit = Beutl.Graphics.RelativeUnit;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class AddedKeyFramesTests
{
    private static readonly Rational s_rate = new(30, 1);

    // The control points that a value may reach beyond its two keyframes, which rounding in float can exceed.
    private const double Tolerance = 0.01;

    // #6485: a value goes from 0 to 100 in 60 frames, and 10 is added to what is shown on one frame where the spline passes
    // its end. The movement stays within what it covered before, widened by no more than the 10 that were typed.
    [TestCase(0.34f, 1.56f, 0.64f, 1f, 22, 99.7f)]
    [TestCase(0.34f, 1.56f, 0.64f, 1f, 23, 101.5f)]
    [TestCase(0.68f, -0.6f, 0.32f, 1.6f, 22, 2.0f)]
    [TestCase(0.68f, -0.6f, 0.32f, 1.6f, 39, 100.9f)]
    public void TypingBesideWhereTheSplinePassesAnEnd_DoesNotSwing(
        float x1, float y1, float x2, float y2, int frame, float shown)
    {
        KeyFrameAnimation<float> animation = CreateAnimation(0f, 100f, new SplineEasing(x1, y1, x2, y2));
        (float Minimum, float Maximum) before = MeasureRange(animation);
        MediaTime time = Frame(frame);
        float current = AnimationOperations.GetEditingValue<float>(animation, time, scene: null);
        Assert.That(current, Is.EqualTo(shown).Within(0.05f), "the shown value");

        Write(animation, current + 10, time, new AddedKeyFrames());

        (float Minimum, float Maximum) after = MeasureRange(animation);
        string range = $"{after.Minimum:F2} to {after.Maximum:F2} after, {before.Minimum:F2} to {before.Maximum:F2} before";
        TestContext.Out.WriteLine(range);
        Assert.Multiple(() =>
        {
            Assert.That(after.Minimum, Is.GreaterThanOrEqualTo(before.Minimum - 10), range);
            Assert.That(after.Maximum, Is.LessThanOrEqualTo(before.Maximum + 10), range);
        });
    }

    // Whatever the edit writes, no part goes further beyond its two keyframes than the control points did that the split
    // gave it.
    [Test]
    public void AnEdit_MovesNoPartFurtherBeyondItsKeyframesThanTheSplitDid()
    {
        int count = 0;
        double worst = 0;
        foreach (Combination combination in Combinations())
        {
            foreach ((string kind, float value) in Values(combination))
            {
                Split split = combination.Begin();
                double[] reach = [.. split.Parts.Select(part => Reach(part.Easing, part.From, part.To))];
                Write(split.Animation, value, combination.Time, split.Added);
                count++;

                for (int i = 0; i < split.Parts.Length; i++)
                {
                    Part part = split.Parts[i];
                    SplineEasing easing = part.EasingNow;
                    double beyond = Beyond(split.Animation, part);
                    worst = Math.Max(worst, beyond - reach[i]);
                    if (beyond > reach[i] + Tolerance || !float.IsFinite(easing.Y1) || !float.IsFinite(easing.Y2))
                    {
                        Assert.Fail($"{combination}, part {i}, {kind} {value}: goes {beyond} beyond its keyframes, and the split's "
                            + $"control points reached {reach[i]}. Easing ({easing.X1}, {easing.Y1}, {easing.X2}, {easing.Y2}).");
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"{count} edits, {worst} beyond the split's reach at most.");
    }

    // A drag writes many values, and only the last one counts.
    [Test]
    public void WritingSeveralValues_EndsWithTheEasingsOfTheLastOne()
    {
        int refitted = 0;
        foreach (Combination combination in Combinations())
        {
            float[] values = [.. Values(combination).Select(item => item.Value)];
            // One after another, so that each value is the last of one sequence.
            for (int last = 0; last < values.Length; last++)
            {
                Split stepped = combination.Begin();
                for (int i = 1; i <= values.Length; i++)
                    Write(stepped.Animation, values[(last + i) % values.Length], combination.Time, stepped.Added);
                Split direct = combination.Begin();
                Write(direct.Animation, values[last], combination.Time, direct.Added);

                for (int i = 0; i < direct.Parts.Length; i++)
                {
                    if (!ReferenceEquals(direct.Parts[i].EasingNow, direct.Parts[i].Easing)) refitted++;
                    if (!stepped.Parts[i].EasingNow.ValuesEqual(direct.Parts[i].EasingNow))
                    {
                        Assert.Fail($"{combination}, part {i}, ending at {values[last]}: {Format(stepped.Parts[i].EasingNow)} "
                            + $"after other values, {Format(direct.Parts[i].EasingNow)} alone.");
                    }
                }
            }

            // Back at the value it was added with, the parts have the very easings of the split, which lets the edit take
            // the keyframe out again.
            Split back = combination.Begin();
            foreach (float value in values) Write(back.Animation, value, combination.Time, back.Added);
            Write(back.Animation, back.Shown, combination.Time, back.Added);
            for (int i = 0; i < back.Parts.Length; i++)
            {
                if (!ReferenceEquals(back.Parts[i].EasingNow, back.Parts[i].Easing))
                    Assert.Fail($"{combination}, part {i}: {Format(back.Parts[i].EasingNow)} instead of the split's easing.");
            }

            back.Added.RemoveUnchanged();
            if (back.Animation.KeyFrames.Count != 2 || !ReferenceEquals(back.Animation.KeyFrames[1].Easing.Value, combination.Spline))
                Assert.Fail($"{combination}: something of the edit is left behind.");
        }

        // The rule above holds for nothing if no value changes an easing.
        Assert.That(refitted, Is.GreaterThan(1000));
    }

    [Test]
    public void APartWhoseControlPointsLieWithin0To1_KeepsTheEasingThatTheSplitGaveIt()
    {
        int checkedParts = 0;
        foreach (Combination combination in Combinations())
        {
            foreach ((string kind, float value) in Values(combination))
            {
                Split split = combination.Begin();
                Write(split.Animation, value, combination.Time, split.Added);
                for (int i = 0; i < split.Parts.Length; i++)
                {
                    SplineEasing easing = split.Parts[i].Easing;
                    if (easing.Y1 is < 0 or > 1 || easing.Y2 is < 0 or > 1) continue;

                    checkedParts++;
                    if (!ReferenceEquals(split.Parts[i].EasingNow, easing))
                        Assert.Fail($"{combination}, part {i}, {kind} {value}: {Format(split.Parts[i].EasingNow)}.");
                }
            }
        }

        Assert.That(checkedParts, Is.GreaterThan(1000));
    }

    // The two keyframes of one edit share the part between them, which is split off the last one of them.
    [Test]
    public void TwoKeyFramesInOneGap_StayWithinWhatTheSplitsGaveAndLeaveNothingBehind()
    {
        int[] frames = [5, 22, 23, 30, 39, 55];
        foreach ((SplineEasing spline, string name) in Splines())
        {
            foreach (int first in frames)
            {
                foreach (int second in frames.Where(frame => frame != first))
                {
                    foreach ((float a, float b) in new[] { (10f, -30f), (-30f, 10f), (300f, 300f), (0.01f, -0.01f) })
                    {
                        string combination = $"{name}, keyframes at {first} and {second}, {a:+0.##;-0.##} and {b:+0.##;-0.##}";
                        KeyFrameAnimation<float> animation = CreateAnimation(0f, 100f, spline);
                        var added = new AddedKeyFrames();
                        var one = (KeyFrame<float>)added.Add(animation, Frame(first), NullLogger.Instance, scene: null)!;
                        var two = (KeyFrame<float>)added.Add(animation, Frame(second), NullLogger.Instance, scene: null)!;
                        KeyFrame<float>[] keys = [.. animation.KeyFrames.Cast<KeyFrame<float>>()];
                        Part[] parts = [.. keys.Skip(1).Select((end, i) => new Part(keys[i], end))];
                        double[] reach = [.. parts.Select(part => Reach(part.Easing, part.From, part.To))];
                        (float shownOne, float shownTwo) = (one.Value.Value, two.Value.Value);

                        Write(animation, shownOne + a, Frame(first), added);
                        Write(animation, shownTwo + b, Frame(second), added);

                        for (int i = 0; i < parts.Length; i++)
                        {
                            double beyond = Beyond(animation, parts[i]);
                            if (beyond > reach[i] + Tolerance)
                                Assert.Fail($"{combination}, part {i}: goes {beyond} beyond its keyframes, against {reach[i]}.");
                        }

                        Write(animation, shownOne, Frame(first), added);
                        Write(animation, shownTwo, Frame(second), added);
                        added.RemoveUnchanged();
                        if (animation.KeyFrames.Count != 2 || !ReferenceEquals(animation.KeyFrames[1].Easing.Value, spline))
                            Assert.Fail($"{combination}: something of the edit is left behind.");
                    }
                }
            }
        }
    }

    // A vector has one easing for its components, which is fitted to their rises together.
    [TestCase(10f, 0f, 0f)]
    [TestCase(10f, 10f, -10f)]
    [TestCase(-10f, 25f, 0f)]
    public void Vector3_StaysWithinWhatTheSplitReached(float dx, float dy, float dz)
    {
        CheckVector(
            new Vector3(0, 0, 0), new Vector3(100, 50, 25), new Vector3(dx, dy, dz), frame: 22,
            a => [a.X, a.Y, a.Z], (value, offset) => value + offset);
    }

    [Test]
    public void Point_StaysWithinWhatTheSplitReached()
    {
        CheckVector(
            new Point(0, 0), new Point(100, 50), new Point(10, -5), frame: 22,
            point => [point.X, point.Y], (value, offset) => new Point(value.X + offset.X, value.Y + offset.Y));
    }

    // The new rise is at a right angle to the old one, so that nothing of the old one goes on: the control points come in.
    [Test]
    public void Point_WithARiseAtARightAngleToTheOldOne_GoesBeyondNeitherKeyframe()
    {
        KeyFrameAnimation<Point> animation = CreateAnimation(new Point(0, 0), new Point(100, 50), EaseOutBack());
        var added = new AddedKeyFrames();
        var keyFrame = (KeyFrame<Point>)added.Add(animation, Frame(22), NullLogger.Instance, scene: null)!;
        var next = (KeyFrame<Point>)animation.KeyFrames[2];
        Point rise = new(next.Value.Value.X - keyFrame.Value.Value.X, next.Value.Value.Y - keyFrame.Value.Value.Y);
        // A keyframe that leaves (-20, 40) times as much as the old rise is long to the next one.
        var turned = new Point(-rise.Y * 30, rise.X * 30);

        Write(animation, new Point(next.Value.Value.X - turned.X, next.Value.Value.Y - turned.Y), Frame(22), added);

        var easing = (SplineEasing)next.Easing.Value;
        Assert.Multiple(() =>
        {
            Assert.That(easing.Y1, Is.InRange(-0.001f, 1.001f));
            Assert.That(easing.Y2, Is.InRange(-0.001f, 1.001f));
        });
    }

    // Color blends in linear light, where its rises are. Where only red rises, a new green is at a right angle to the old
    // rise.
    [TestCase(false, 60, 60, 60)]
    [TestCase(true, 20, 60, 20)]
    public void Color_StaysWithinWhatTheSplitReached(bool onlyRedRises, byte r, byte g, byte b)
    {
        KeyFrameAnimation<Color> animation = CreateAnimation(
            onlyRedRises ? Color.FromRgb(200, 20, 20) : Color.FromRgb(200, 200, 200), Color.FromRgb(20, 20, 20), EaseOutBack());
        var added = new AddedKeyFrames();
        var keyFrame = (KeyFrame<Color>)added.Add(animation, Frame(22), NullLogger.Instance, scene: null)!;
        var next = (KeyFrame<Color>)animation.KeyFrames[2];
        var split = (SplineEasing)next.Easing.Value;
        Assert.That(keyFrame.Value.Value, Is.Not.EqualTo(next.Value.Value), "The spline passes its end without reaching it.");
        double reach = Math.Max(Excess(split.Y1), Excess(split.Y2)) * Length(keyFrame.Value.Value, next.Value.Value);

        Write(animation, Color.FromRgb(r, g, b), Frame(22), added);

        double length = Length(keyFrame.Value.Value, next.Value.Value);
        var easing = next.Easing.Value;
        for (int i = 0; i <= 200; i++)
        {
            float ease = easing.Ease(i / 200f);
            double beyond = Math.Max(0, Math.Max(ease - 1, -ease)) * length;
            if (beyond > reach + 1e-5)
                Assert.Fail($"At {i / 200f} it goes {beyond} in linear light beyond its keyframes, against {reach}.");
        }

        static double Length(Color from, Color to) => (to.ToLinear() - from.ToLinear()).Length();

        static double Excess(float share) => Math.Abs(share - Math.Clamp(share, 0, 1));
    }

    // Rises in two units cannot be compared, whether the keyframes hold the whole value or, as those of separated
    // components, the numbers alone.
    [Test]
    public void AValueInAnotherUnit_LeavesTheSplitAsItIs([Values] bool separated)
    {
        var from = new RelativePoint(0, 0, RelativeUnit.Relative);
        var to = new RelativePoint(1, 0.5f, RelativeUnit.Relative);
        var brush = new LinearGradientBrush();
        brush.StartPoint.SetKeyFrameAnimation(CreateAnimation(from, to, EaseOutBack()));
        IPropertyAnimation animation = separated
            ? ComponentAnimations.Separate(brush.StartPoint)
            : (KeyFrameAnimation<RelativePoint>)brush.StartPoint.GetKeyFrameAnimation()!;
        IKeyFrameAnimation[] tracks = animation is IComponentAnimation components
            ? [.. components.Components.Select(component => (IKeyFrameAnimation)component.GetKeyFrameAnimation()!)]
            : [(IKeyFrameAnimation)animation];
        var added = new AddedKeyFrames();
        foreach (IKeyFrameAnimation track in tracks) added.Add(track, Frame(22), NullLogger.Instance, scene: null);
        Easing[] split = [.. tracks.SelectMany(track => track.KeyFrames).Select(keyFrame => keyFrame.Easing.Value)];

        AnimationOperations.SetEditingValue(
            animation, new RelativePoint(50, 10, RelativeUnit.Absolute), Frame(22), added, NullLogger.Instance, scene: null);

        Assert.That(tracks.SelectMany(track => track.KeyFrames).Select(keyFrame => keyFrame.Easing.Value), Is.EqualTo(split));
    }

    [Test]
    public void AControlPointThatCannotBeKept_LeavesTheSplitAsItIs()
    {
        var split = new SplineEasing(0.3f, 85f, 0.6f, 1f);

        // No easing moves a part that does not rise.
        Assert.That(SplitEasingFit.Fit(split, [0.3], [0]), Is.SameAs(split));
        // A tiny rise makes a huge control point, which is kept as long as float holds it.
        SplineEasing tiny = SplitEasingFit.Fit(split, [0.3], [1e-30]);
        Assert.That(tiny.Y1, Is.EqualTo(2.52e31f).Within(1e28f));
        Assert.That(tiny.Y2, Is.EqualTo(1f));
        Assert.That(SplitEasingFit.Fit(split, [1e30], [1e-30]), Is.SameAs(split));
        Assert.That(SplitEasingFit.Fit(new SplineEasing(0.3f, 0.2f, 0.6f, 1f), [1e30], [1e-30]).Y1, Is.EqualTo(0.2f));
    }

    private static void CheckVector<T>(
        T from, T to, T offset, int frame, Func<T, float[]> components, Func<T, T, T> add)
        where T : struct
    {
        KeyFrameAnimation<T> animation = CreateAnimation(from, to, EaseOutBack());
        var added = new AddedKeyFrames();
        var keyFrame = (KeyFrame<T>)added.Add(animation, Frame(frame), NullLogger.Instance, scene: null)!;
        KeyFrame<T>[] keys = [.. animation.KeyFrames.Cast<KeyFrame<T>>()];
        SplineEasing[] splits = [.. keys.Skip(1).Select(key => (SplineEasing)key.Easing.Value)];
        double[] reach = [.. splits.Select((split, i) => Math.Max(Excess(split.Y1), Excess(split.Y2)) * Length(keys[i], keys[i + 1]))];

        Write(animation, add(keyFrame.Value.Value, offset), Frame(frame), added);

        for (int part = 0; part < 2; part++)
        {
            float[] start = components(keys[part].Value.Value), end = components(keys[part + 1].Value.Value);
            double length = Length(keys[part], keys[part + 1]);
            MediaTime begin = keys[part].KeyTime.Value, finish = keys[part + 1].KeyTime.Value;
            for (int i = 0; i <= 200; i++)
            {
                MediaTime time = MediaTime.FromSeconds(begin.ToSeconds() + (finish - begin).ToSeconds() * i / 200);
                float[] value = components(animation.Interpolate(time));
                // All components move by the same easing, so the value stays on the line through the two keyframes.
                double along = Dot(value, start, end) / (length * length);
                double beyond = Math.Max(0, Math.Max(along - 1, -along)) * length;
                if (beyond > reach[part] + Tolerance)
                    Assert.Fail($"Part {part}, sample {i}: {beyond} beyond its keyframes, and the split reached {reach[part]}.");
            }
        }

        double Length(KeyFrame<T> a, KeyFrame<T> b)
        {
            float[] x = components(a.Value.Value), y = components(b.Value.Value);
            return Math.Sqrt(x.Zip(y, (p, q) => (double)(q - p) * (q - p)).Sum());
        }

        static double Dot(float[] value, float[] start, float[] end)
            => value.Select((v, i) => (double)(v - start[i]) * (end[i] - start[i])).Sum();

        static double Excess(float share) => Math.Abs(share - Math.Clamp(share, 0, 1));
    }

    private static SplineEasing EaseOutBack() => new(0.34f, 1.56f, 0.64f, 1f);

    private static IEnumerable<(SplineEasing Easing, string Name)> Splines()
    {
        yield return (new SplineEasing(0.42f, 0f, 0.58f, 1f), "easeInOut");
        yield return (EaseOutBack(), "easeOutBack");
        yield return (new SplineEasing(0.68f, -0.6f, 0.32f, 1.6f), "easeInOutBack");
        yield return (new SplineEasing(0.36f, 0f, 0.66f, -0.56f), "easeInBack");
        yield return (new SplineEasing(0.87f, 0f, 0.13f, 1f), "(0.87, 0, 0.13, 1)");
        var random = new Random(6485);
        for (int i = 0; i < 3; i++)
        {
            (float x1, float y1, float x2, float y2) =
                (random.NextSingle(), (random.NextSingle() * 3) - 1, random.NextSingle(), (random.NextSingle() * 3) - 1);
            yield return (new SplineEasing(x1, y1, x2, y2), $"({x1}, {y1}, {x2}, {y2})");
        }
    }

    // Every spline, rising, falling and between two keyframes of one value, split on every frame between them.
    private static IEnumerable<Combination> Combinations()
    {
        foreach ((SplineEasing spline, string name) in Splines())
        {
            foreach ((float from, float to) in new[] { (0f, 100f), (100f, 0f), (50f, 50f) })
            {
                for (int frame = 1; frame < 60; frame++)
                    yield return new Combination(spline, name, from, to, frame);
            }
        }
    }

    private static IEnumerable<(string Kind, float Value)> Values(Combination combination)
    {
        float shown = combination.Begin().Shown;
        return
        [
            ("below", shown - 30), ("just below", shown - 0.01f), ("unchanged", shown), ("just above", shown + 0.01f),
            ("above", shown + 30), ("the previous value", combination.From), ("the next value", combination.To),
            ("far off", shown + 300),
        ];
    }

    private sealed record Combination(SplineEasing Spline, string Name, float From, float To, int FrameNumber)
    {
        public MediaTime Time => Frame(FrameNumber);

        // Adds the keyframe as an edit does, with the value it was shown with, which splits the spline.
        public Split Begin()
        {
            KeyFrameAnimation<float> animation = CreateAnimation(From, To, Spline);
            var added = new AddedKeyFrames();
            var keyFrame = (KeyFrame<float>)added.Add(animation, Time, NullLogger.Instance, scene: null)!;
            KeyFrame<float>[] keys = [.. animation.KeyFrames.Cast<KeyFrame<float>>()];
            return new Split(animation, added, keyFrame.Value.Value, [new Part(keys[0], keys[1]), new Part(keys[1], keys[2])]);
        }

        public override string ToString() => $"{Name}, {From} to {To}, frame {FrameNumber}";
    }

    private sealed record Split(KeyFrameAnimation<float> Animation, AddedKeyFrames Added, float Shown, Part[] Parts);

    // One part of the animation as a split left it: the easing it gave its end, and the values of its two keyframes then.
    private sealed class Part(KeyFrame<float> start, KeyFrame<float> end)
    {
        public SplineEasing Easing { get; } = (SplineEasing)end.Easing.Value;

        public float From { get; } = start.Value.Value;

        public float To { get; } = end.Value.Value;

        public KeyFrame<float> Start => start;

        public KeyFrame<float> End => end;

        public SplineEasing EasingNow => (SplineEasing)end.Easing.Value;
    }

    // How far the control points of the part reach beyond the values of its two keyframes.
    private static double Reach(SplineEasing easing, float from, float to)
        => new[] { easing.Y1, easing.Y2 }.Max(share =>
        {
            double at = from + ((double)share * ((double)to - from));
            return Math.Max(0, Math.Max(at - Math.Max(from, to), Math.Min(from, to) - at));
        });

    // How far the part goes beyond the values of its two keyframes, sampled densely.
    private static double Beyond(KeyFrameAnimation<float> animation, Part part)
    {
        float low = Math.Min(part.Start.Value.Value, part.End.Value.Value);
        float high = Math.Max(part.Start.Value.Value, part.End.Value.Value);
        double begin = part.Start.KeyTime.Value.ToSeconds();
        double length = part.End.KeyTime.Value.ToSeconds() - begin;
        double beyond = 0;
        for (int i = 0; i <= 64; i++)
        {
            float value = animation.Interpolate(MediaTime.FromSeconds(begin + (length * i / 64)));
            beyond = Math.Max(beyond, Math.Max(value - high, low - value));
        }

        return beyond;
    }

    private static string Format(SplineEasing easing) => $"({easing.X1}, {easing.Y1}, {easing.X2}, {easing.Y2})";

    private static KeyFrameAnimation<T> CreateAnimation<T>(T from, T to, Easing easing)
    {
        var animation = new KeyFrameAnimation<T>();
        animation.KeyFrames.Add(new KeyFrame<T> { KeyTime = { Value = Frame(0) }, Value = { Value = from } });
        animation.KeyFrames.Add(new KeyFrame<T>
        {
            KeyTime = { Value = Frame(60) },
            Value = { Value = to },
            Easing = { Value = easing },
        });
        return animation;
    }

    private static MediaTime Frame(int frame) => MediaTime.FromFrames(frame, s_rate);

    private static void Write<T>(KeyFrameAnimation<T> animation, T value, MediaTime time, AddedKeyFrames added)
        => AnimationOperations.SetEditingValue(animation, value, time, added, NullLogger.Instance, scene: null);

    private static (float Minimum, float Maximum) MeasureRange(KeyFrameAnimation<float> animation)
    {
        float minimum = float.MaxValue, maximum = float.MinValue;
        for (int i = 0; i <= 6000; i++)
        {
            float value = animation.Interpolate(MediaTime.FromSeconds(i / 3000.0));
            minimum = Math.Min(minimum, value);
            maximum = Math.Max(maximum, value);
        }

        return (minimum, maximum);
    }
}
