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

    [Test]
    public void Rounded_splines_and_lines_keep_their_values_on_repeated_insertion()
    {
        foreach (Easing easing in new Easing[] { new SplineEasing(), new LinearEasing() })
        {
            var animation = CreateAnimation(0, 2, easing);
            animation.KeyFrames[^1].KeyTime.Value = Frame(10);
            int[] before = Sample();
            foreach (int frame in new[] { 3, 7 })
            {
                Assert.That(AnimationOperations.InsertKeyFrame(animation, null, Frame(frame), NullLogger.Instance), Is.Not.Null);
                Assert.That(Sample(), Is.EqualTo(before), easing.GetType().Name);
            }
            int[] Sample() => [.. Enumerable.Range(0, 11).Select(i => animation.Interpolate(Frame(i)))];
        }
    }

    [Test]
    public void Smooth_rounded_tracks_stay_editable_after_insertion()
    {
        using var scope = Assert.EnterMultipleScope();
        Check(0, 1000);
        Check(Colors.Black, Colors.White);
        static void Check<T>(T from, T to)
        {
            var animation = CreateAnimation(from, to, new SineEaseInOut());
            animation.KeyFrames[^1].KeyTime.Value = Frame(300);
            T?[] before = Sample();
            KeyFrameInsertion.Insert(animation, null, Frame(150));
            Assert.That(Sample(), Is.EqualTo(before));
            Assert.That(animation.KeyFrames.Count, Is.LessThanOrEqualTo(12), typeof(T).Name);
            T?[] Sample() => [.. Enumerable.Range(0, 301).Select(i => animation.Interpolate(Frame(i)))];
        }
    }

    [Test]
    public void Fitting_preserves_the_values_of_discrete_and_rounded_tracks()
    {
        Check(0, 2, new BounceEaseOut(), 11, 4);
        Check(new PixelPoint(0, 0), new PixelPoint(2, 3), new BounceEaseOut(), 11, 4);
        foreach (int last in new[] { 240, 241, 242, 600 })
            Check(0, 100, new BounceEaseOut(), last, 1);
        Check(0, 1000, new SineEaseInOut(), 3000, 1000);
        Check(false, true, new SpringEasing(), 60, 1);
        Check(Color.FromArgb(0, 0, 0, 0), Colors.White, new SpringEasing(), 60, 1);

        static void Check<T>(T from, T to, Easing easing, int last, int insert)
        {
            var animation = CreateAnimation(from, to, easing);
            animation.KeyFrames[^1].KeyTime.Value = Frame(last);
            T?[] before = Sample();

            KeyFrameInsertion.Insert(animation, null, Frame(insert));

            Assert.That(Sample(), Is.EqualTo(before), $"{typeof(T).Name} at {last} frames");
            Assert.That(animation.KeyFrames.Select(k => k.KeyTime.Value), Is.Ordered.And.Unique);
            T?[] Sample() => [.. Enumerable.Range(0, last + 1).Select(i => animation.Interpolate(Frame(i)))];
        }
    }

    [Test]
    public void A_key_inserted_one_frame_from_the_start_of_a_bounce_has_handles()
    {
        var animation = CreateAnimation(0f, 100f, new BounceEaseIn());
        animation.KeyFrames[^1].KeyTime.Value = Frame(2);
        float before = animation.Interpolate(Frame(1));

        KeyFrame<float> inserted = KeyFrameInsertion.Insert(animation, null, Frame(1));

        Assert.That(inserted.Value.Value, Is.EqualTo(before));
        Assert.That(inserted.Easing.Value, Is.TypeOf<SplineEasing>());
    }

    [TestCase(11, 4)]
    [TestCase(60, 45)]
    [TestCase(600, 1)]
    public void Inserting_into_a_bounce_keeps_the_motion_on_both_sides(int last, int frame)
    {
        var bounce = new BounceEaseOut();
        KeyFrameAnimation<float> animation = CreateAnimation(0f, 100f, bounce);
        animation.KeyFrames[^1].KeyTime.Value = Frame(last);
        float[] before = Sample();
        var added = new AddedKeyFrames();
        KeyFrame<float> key = added.Add(animation, Frame(frame));

        Assert.That(key.KeyTime.Value, Is.EqualTo(Frame(frame)));
        Assert.That(animation.KeyFrames.Select(k => k.KeyTime.Value), Is.Ordered.And.Unique);
        Assert.That(Sample(), Is.EqualTo(before).Within(1));
        added.RemoveUnchanged();
        Assert.That(animation.KeyFrames.Count, Is.EqualTo(2));
        Assert.That(animation.KeyFrames[1].Easing.Value, Is.SameAs(bounce));

        float[] Sample() => [.. Enumerable.Range(0, last + 1).Select(i => animation.Interpolate(Frame(i)))];
    }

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

    // A later edit of the keyframes fits nothing again, and its rise multiplies what a control point lies outside 0 to 1.
    [Test]
    public void AnEdit_PutsNoControlPointFurtherOutside0To1ThanTheSplitDid()
    {
        foreach (Combination combination in Combinations())
        {
            foreach ((string kind, float value) in Values(combination).Concat(ValuesBesideTheKeyFrame(combination)))
            {
                Split split = combination.Begin();
                Write(split.Animation, value, combination.Time, split.Added);
                for (int i = 0; i < split.Parts.Length; i++)
                {
                    SplineEasing was = split.Parts[i].Easing, now = split.Parts[i].EasingNow;
                    // float rounds a share to within a few ten-millionths of itself.
                    if (Outside(now.Y1) > Outside(was.Y1) + (1e-6 * Math.Abs(was.Y1))
                        || Outside(now.Y2) > Outside(was.Y2) + (1e-6 * Math.Abs(was.Y2)))
                    {
                        Assert.Fail($"{combination}, part {i}, {kind} {value}: {Format(now)}, and {Format(was)} at the split.");
                    }
                }
            }
        }
    }

    // #6685: whatever a later edit of the keyframe writes, no part with control points far outside 0 to 1 goes further
    // beyond its two keyframes than they reached before that edit, and every other easing stays the object it was.
    [Test]
    public void ALaterEdit_TakesNoFarPartFurtherBeyondItsKeyframesAndLeavesEveryOtherEasing()
    {
        int far = 0, others = 0;
        foreach (LaterEdit later in LaterEdits())
        {
            foreach (float second in later.SecondValues)
            {
                if (later.Begin() is not { } split) continue;

                SplineEasing[] easings = [.. split.Parts.Select(part => part.EasingNow)];
                double[] reach =
                    [.. split.Parts.Select(part => Reach(part.EasingNow, part.Start.Value.Value, part.End.Value.Value))];

                Write(split.Animation, second, later.Combination.Time, split.Added);

                for (int i = 0; i < split.Parts.Length; i++)
                {
                    Part part = split.Parts[i];
                    if (!IsFarOutside(easings[i]))
                    {
                        others++;
                        if (!ReferenceEquals(part.EasingNow, easings[i]))
                            Assert.Fail($"{later}, then {second}, part {i}: {Format(part.EasingNow)} instead of {Format(easings[i])}.");
                        continue;
                    }

                    far++;
                    double beyond = Beyond(split.Animation, part);
                    // float keeps a value to within a hundred-thousandth of itself.
                    if (beyond > reach[i] + Tolerance + (reach[i] * 1e-5))
                    {
                        Assert.Fail($"{later}, then {second}, part {i}: goes {beyond} beyond its keyframes, and its control points "
                            + $"reached {reach[i]}. Easing {Format(part.EasingNow)}, {Format(easings[i])} before.");
                    }
                }
            }
        }

        // The rule above holds for nothing without parts of both kinds.
        Assert.Multiple(() =>
        {
            Assert.That(far, Is.GreaterThan(1000));
            Assert.That(others, Is.GreaterThan(1000));
        });
    }

    // A drag over a keyframe that is there: only its last value counts, and back where it began every easing is the one it was.
    [Test]
    public void ALaterDrag_EndsWithTheEasingsOfItsLastValueAndGoesBackToTheOnesItFound()
    {
        int refitted = 0;
        foreach (LaterEdit later in LaterEdits())
        {
            float[] values = later.SecondValues;
            if (later.Begin() is not { } stepped) continue;

            Split direct = later.Begin()!;
            SplineEasing[] easings = [.. stepped.Parts.Select(part => part.EasingNow)];
            float start = stepped.Parts[0].End.Value.Value;

            foreach (float value in values)
            {
                Write(stepped.Animation, value, later.Combination.Time, stepped.Added);
                refitted += stepped.Parts.Where((part, i) => !ReferenceEquals(part.EasingNow, easings[i])).Count();
            }

            Write(direct.Animation, values[^1], later.Combination.Time, direct.Added);

            for (int i = 0; i < stepped.Parts.Length; i++)
            {
                if (!stepped.Parts[i].EasingNow.ValuesEqual(direct.Parts[i].EasingNow))
                {
                    Assert.Fail($"{later}, part {i}: {Format(stepped.Parts[i].EasingNow)} after other values, "
                        + $"{Format(direct.Parts[i].EasingNow)} alone.");
                }
            }

            Write(stepped.Animation, start, later.Combination.Time, stepped.Added);
            for (int i = 0; i < stepped.Parts.Length; i++)
            {
                if (!ReferenceEquals(stepped.Parts[i].EasingNow, easings[i]))
                    Assert.Fail($"{later}, part {i}: {Format(stepped.Parts[i].EasingNow)} instead of {Format(easings[i])}.");
            }
        }

        Assert.That(refitted, Is.GreaterThan(1000));
    }

    // A drag holds what is beside the keyframes it moves, wherever the playhead is: before the first keyframe, on one, between
    // two or after the last. No control point there reaches further past its keyframes than it did, and a part whose two
    // keyframes move together, or neither of them, keeps its easing.
    [Test]
    public void ADrag_HoldsWhatIsBesideThePairWhereverThePlayheadIs()
    {
        SplineEasing[] splines = [new(0.3f, 85, 0.6f, 1), new(0.3f, -84, 0.6f, 1), new(0.2f, 1, 0.7f, -50)];
        foreach (SplineEasing spline in splines)
        {
            foreach (float delta in new[] { 25f, -25f })
            {
                // Keyframes on frames 30, 60, 90 and 120: the playhead before them, on each, between each two and after them.
                foreach (int frame in new[] { 0, 30, 45, 60, 75, 90, 105, 120, 150 })
                {
                    CheckDrag($"{Format(spline)}, delta {delta}, frame {frame}", spline, delta, frame);
                }
            }
        }
    }

    private static void CheckDrag(string combination, SplineEasing spline, float delta, int frame)
    {
        var animation = new KeyFrameAnimation<float>();
        for (int i = 0; i < 4; i++)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = Frame(30 * (i + 1)) },
                Value = { Value = 10 * i },
                Easing = { Value = (SplineEasing)spline.Copy() },
            });
        }

        KeyFrame<float>[] keys = [.. animation.KeyFrames.Cast<KeyFrame<float>>()];
        Part[] parts = [.. Enumerable.Range(1, 3).Select(i => new Part(keys[i - 1], keys[i]))];
        double[] reaches = [.. parts.Select(part => Reach(part.Easing, part.From, part.To))];

        // One drag holds what it moves in all of its animations, among them one whose keyframes were all removed.
        var added = new AddedKeyFrames();
        var empty = new KeyFrameAnimation<float>();
        (KeyFrame<float>? previous, KeyFrame<float>? next) = AnimationOperations.FindKeyFramePair(empty, Frame(frame), s_rate);
        added.HoldForDelta(empty, previous, next);
        (previous, next) = AnimationOperations.FindKeyFramePair(animation, Frame(frame), s_rate);
        added.HoldForDelta(animation, previous, next);

        (float startPrevious, float startNext) = KeyFrameDeltaHelper.CaptureStartValues(previous, next, 0f);
        Assert.That(KeyFrameDeltaHelper.ApplyDelta(previous, next, startPrevious, startNext, delta), Is.True, combination);
        added.FitEasings();

        Assert.Multiple(() =>
        {
            Assert.That(empty.KeyFrames, Is.Empty, combination);
            for (int i = 0; i < parts.Length; i++)
            {
                Part part = parts[i];
                string name = $"{combination}, part {i}: {Format(part.EasingNow)}";
                bool startMoved = ReferenceEquals(part.Start, previous) || ReferenceEquals(part.Start, next);
                bool endMoved = ReferenceEquals(part.End, previous) || ReferenceEquals(part.End, next);
                Assert.That(ReferenceEquals(part.EasingNow, part.Easing), Is.EqualTo(startMoved == endMoved), name);
                Assert.That(Reach(part.EasingNow, part.Start.Value.Value, part.End.Value.Value),
                    Is.LessThanOrEqualTo(reaches[i] + Tolerance), name);
            }
        });
    }

    // A second edit goes by the shares that the first one left, fitted again where they are far outside 0 to 1.
    [Test]
    public void ASecondEditOfTheKeyFrame_GoesNoFurtherBeyondItsKeyframesThanTheSplitsSharesAllow()
    {
        int seconds = 0;
        foreach (Combination combination in Combinations())
        {
            foreach ((string kind, float first) in Values(combination).Concat(ValuesBesideTheKeyFrame(combination)))
            {
                Split split = combination.Begin();
                double[] shares = [.. split.Parts.Select(part => Shares(part.Easing))];
                Commit(split, first, combination.Time);
                // Back at the value it was added with, the keyframe is taken out again.
                if (split.Animation.KeyFrames.Count == 2) continue;

                float[] values = [combination.From, combination.To, split.Shown, split.Shown - 30, split.Shown + 300];
                foreach (float second in values)
                {
                    Write(split.Animation, second, combination.Time, new AddedKeyFrames());
                    seconds++;
                    for (int i = 0; i < split.Parts.Length; i++)
                    {
                        AssertGoesNoFurtherThanTheShares(
                            split.Animation, split.Parts[i], shares[i], $"{combination}, part {i}, {kind} {first} then {second}");
                    }
                }
            }
        }

        // The rule above holds for nothing if no keyframe is left for a second edit.
        Assert.That(seconds, Is.GreaterThan(10000));
    }

    // The pairs of #6485's audit: a value that leaves a part rising by much less than at the split, then one far from it.
    [TestCase(0.34f, 1.56f, 0.64f, 1f, 10, 95f, 50f)]
    [TestCase(0.34f, 1.56f, 0.64f, 1f, 10, 99f, 70f)]
    [TestCase(0.34f, 1.56f, 0.64f, 1f, 10, 99.5f, 60f)]
    [TestCase(0.34f, 1.56f, 0.64f, 1f, 10, 99.9f, 110f)]
    [TestCase(0.34f, 1.56f, 0.64f, 1f, 8, 98f, 60f)]
    [TestCase(0.68f, -0.6f, 0.32f, 1.6f, 45, 5f, 60f)]
    public void TypingASecondValueOnTheKeyFrame_DoesNotSwing(
        float x1, float y1, float x2, float y2, int frame, float first, float second)
    {
        var combination = new Combination(new SplineEasing(x1, y1, x2, y2), "audit", 0f, 100f, frame);
        Split split = combination.Begin();
        double[] shares = [.. split.Parts.Select(part => Shares(part.Easing))];
        Commit(split, first, combination.Time);

        Write(split.Animation, second, combination.Time, new AddedKeyFrames());

        (float Minimum, float Maximum) range = MeasureRange(split.Animation);
        TestContext.Out.WriteLine($"{range.Minimum:F2} to {range.Maximum:F2}");
        for (int i = 0; i < split.Parts.Length; i++)
            AssertGoesNoFurtherThanTheShares(split.Animation, split.Parts[i], shares[i], $"part {i}");
    }

    // The numbers of a value share their easing, whether they are those of one value or of the properties of a joined row.
    // Editing one of them must not make the others reach further beyond their keyframes.
    [Test]
    public void AnEditOfOneNumber_LeavesTheOthersReachingNoFurtherThanRightAfterTheSplit()
    {
        // What the numbers move by: far apart in size, as in a slide in from the side, alike, and against each other.
        (float From, float To)[][] moves =
        [
            [(-960, 0), (0, 20), (500, 495)],
            [(0, 400), (300, 320), (0, -400)],
            [(0, 100), (0, 100), (0, 100)],
            [(100, 0), (0, 400), (-20, -25)],
        ];
        (float From, float To)[][] colors = [[(200, 20), (100, 110), (60, 50)], [(0, 255), (128, 138), (255, 0)]];

        foreach ((SplineEasing spline, string name) in Splines())
        {
            for (int frame = 1; frame < 60; frame++)
            {
                foreach ((float From, float To)[] move in moves)
                {
                    string combination = $"{name}, frame {frame}, moves of {string.Join(", ", move)}";
                    CheckJoinedRow(combination, spline, frame, move);
                    CheckOneNumber(
                        $"Point, {combination}", spline, frame, move[..2], numbers => new Point(numbers[0], numbers[1]),
                        point => [point.X, point.Y], point => [point.X, point.Y]);
                    CheckOneNumber(
                        $"Vector3, {combination}", spline, frame, move, numbers => new Vector3(numbers[0], numbers[1], numbers[2]),
                        vector => [vector.X, vector.Y, vector.Z], vector => [vector.X, vector.Y, vector.Z]);
                }

                foreach ((float From, float To)[] move in colors)
                {
                    CheckOneNumber(
                        $"Color, {name}, frame {frame}, moves of {string.Join(", ", move)}", spline, frame, move,
                        numbers => Color.FromRgb(ToByte(numbers[0]), ToByte(numbers[1]), ToByte(numbers[2])),
                        color => [color.R, color.G, color.B],
                        // Color blends in linear light, where its rises are.
                        color => [color.ToLinear().X, color.ToLinear().Y, color.ToLinear().Z]);
                }
            }
        }

        static byte ToByte(float number) => (byte)Math.Clamp(MathF.Round(number), 0, 255);
    }

    // A later edit of the channel of a separated color reaches no further in linear light, where its parts rise, than the
    // control points did before it.
    [Test]
    public void ALaterEditOfASeparatedColorChannel_ReachesNoFurtherInLightThanBeforeIt()
    {
        (byte From, byte To)[] moves = [(200, 20), (255, 40), (20, 200), (40, 255), (60, 220)];
        int far = 0;
        for (int channel = 0; channel < 3; channel++)
        {
            foreach ((byte from, byte to) in moves)
            {
                for (int frame = 15; frame <= 30; frame++)
                {
                    foreach (byte first in new[] { to, (byte)Math.Clamp(to + 3, 0, 255), (byte)Math.Clamp(to - 3, 0, 255), from })
                    {
                        // Typed into the field of the channel, and picked as a whole color.
                        foreach ((byte second, bool throughTrack) in new (byte, bool)[]
                                     { (0, true), (128, true), (255, true), (from, true), (0, false), (255, false), (from, false) })
                        {
                            string combination = $"channel {channel}, {from} to {to}, frame {frame}, {first} then {second} "
                                + (throughTrack ? "into the channel" : "into the color");
                            var brush = new SolidColorBrush();
                            var grey = Color.FromRgb(100, 100, 100);
                            brush.Color.SetKeyFrameAnimation(CreateAnimation(
                                WithChannel(grey, channel, from), WithChannel(grey, channel, to), EaseOutBack()));
                            var color = (IComponentAnimation<Color>)ComponentAnimations.Separate(brush.Color);
                            var track = (KeyFrameAnimation<byte>)color.Components[channel].GetKeyFrameAnimation()!;
                            var added = new AddedKeyFrames();
                            added.Add(track, Frame(frame), NullLogger.Instance, scene: null);
                            Write(track, first, Frame(frame), added);
                            added.RemoveUnchanged();
                            added.Clear();
                            if (track.KeyFrames.Count == 2) continue;

                            SplineEasing[] easings = [.. track.KeyFrames.Skip(1).Select(key => (SplineEasing)key.Easing.Value)];
                            double[][] before = Reaches(track, value => [Light(value)]);

                            if (throughTrack)
                            {
                                Write(track, second, Frame(frame), added);
                            }
                            else
                            {
                                Color shown = AnimationOperations.GetEditingValue<Color>(color, Frame(frame), scene: null);
                                AnimationOperations.SetEditingValue(
                                    color, WithChannel(shown, channel, second), Frame(frame), added, NullLogger.Instance,
                                    scene: null);
                            }

                            double[][] now = Reaches(track, value => [Light(value)]);
                            for (int part = 0; part < 2; part++)
                            {
                                var easing = (SplineEasing)track.KeyFrames[part + 1].Easing.Value;
                                if (!IsFarOutside(easings[part]))
                                {
                                    Assert.That(easing, Is.SameAs(easings[part]), $"{combination}, part {part}");
                                    continue;
                                }

                                far++;
                                if (now[part][0] > before[part][0] + 1e-6 + (before[part][0] * 1e-6))
                                {
                                    Assert.Fail($"{combination}, part {part}: reaches {now[part][0]} in light, against "
                                        + $"{before[part][0]} before.");
                                }
                            }
                        }
                    }
                }
            }
        }

        Assert.That(far, Is.GreaterThan(100));

        static Color WithChannel(Color color, int channel, byte value)
            => Color.FromArgb(
                color.A, channel == 0 ? value : color.R, channel == 1 ? value : color.G, channel == 2 ? value : color.B);

        static double Light(byte value) => Color.FromRgb(value, value, value).ToLinear().X;
    }

    // The tracks of a separated color's channels are bytes, which its animator blends in linear light: that is where a part
    // rises, and where its control points reach.
    [Test]
    public void ASeparatedColorChannel_ReachesNoFurtherInLightThanRightAfterTheSplit()
    {
        (byte From, byte To)[] moves = [(200, 20), (255, 40), (220, 60), (20, 200), (40, 255), (60, 220)];
        for (int channel = 0; channel < 3; channel++)
        {
            foreach ((byte from, byte to) in moves)
            {
                // The frames around where the spline passes its end.
                for (int frame = 15; frame <= 30; frame++)
                {
                    foreach (byte typed in new byte[] { 200, 0, 128, 255, from, to })
                    {
                        // Typed into the field of the channel, and picked as a whole color.
                        foreach (bool throughTrack in new[] { true, false })
                        {
                            string combination = $"channel {channel}, {from} to {to}, frame {frame}, {typed} "
                                + (throughTrack ? "into the channel" : "into the color");
                            var brush = new SolidColorBrush();
                            brush.Color.SetKeyFrameAnimation(
                                CreateAnimation(WithChannel(channel, from), WithChannel(channel, to), EaseOutBack()));
                            var color = (IComponentAnimation<Color>)ComponentAnimations.Separate(brush.Color);
                            var track = (KeyFrameAnimation<byte>)color.Components[channel].GetKeyFrameAnimation()!;
                            var added = new AddedKeyFrames();
                            added.Add(track, Frame(frame), NullLogger.Instance, scene: null);
                            double[][] atSplit = Reaches(track, value => [Light(value)]);

                            if (throughTrack)
                            {
                                Write(track, typed, Frame(frame), added);
                            }
                            else
                            {
                                Color shown = AnimationOperations.GetEditingValue<Color>(color, Frame(frame), scene: null);
                                AnimationOperations.SetEditingValue(
                                    color, Replace(shown, channel, typed), Frame(frame), added, NullLogger.Instance, scene: null);
                            }

                            double[][] now = Reaches(track, value => [Light(value)]);
                            for (int part = 0; part < 2; part++)
                            {
                                if (now[part][0] > atSplit[part][0] + 1e-6)
                                    Assert.Fail($"{combination}, part {part}: reaches {now[part][0]} in light, against {atSplit[part][0]}.");
                            }
                        }
                    }
                }
            }
        }

        // A byte of any other property is blended as the number it is, which its part's reach goes by.
        KeyFrameAnimation<byte> plain = CreateAnimation<byte>(200, 20, EaseOutBack());
        var keyed = new AddedKeyFrames();
        keyed.Add(plain, Frame(19), NullLogger.Instance, scene: null);
        double before = Reaches(plain, value => [value])[1][0];

        Write(plain, (byte)200, Frame(19), keyed);

        Assert.That(before, Is.GreaterThan(1));
        Assert.That(Reaches(plain, value => [value])[1][0], Is.EqualTo(before).Within(before * 1e-5));

        static Color WithChannel(int channel, byte value) => Replace(Color.FromRgb(100, 100, 100), channel, value);

        static Color Replace(Color color, int channel, byte value)
            => channel switch
            {
                0 => Color.FromArgb(color.A, value, color.G, color.B),
                1 => Color.FromArgb(color.A, color.R, value, color.B),
                _ => Color.FromArgb(color.A, color.R, color.G, value),
            };

        static double Light(byte value) => Color.FromRgb(value, value, value).ToLinear().X;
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

    // However small the new rise, no control point ends up further outside 0 to 1 than the split left it.
    [Test]
    public void ASmallNewRise_MakesNoControlPointLargerThanTheSplitDid()
    {
        var split = new SplineEasing(0.3f, 85f, 0.6f, 1f);

        // No easing moves a part that does not rise.
        Assert.That(SplitEasingFit.Fit(split, [0.3], [0]), Is.SameAs(split));
        // A part that rises by less than at the split keeps its easing.
        Assert.That(SplitEasingFit.Fit(split, [0.3], [0.1]), Is.SameAs(split));
        Assert.That(SplitEasingFit.Fit(split, [0.3], [1e-30]), Is.SameAs(split));
        // One that falls by less than it rose turns over what lies outside 0 to 1.
        SplineEasing turned = SplitEasingFit.Fit(split, [0.3], [-1e-30]);
        Assert.That((turned.Y1, turned.Y2), Is.EqualTo((-83f, 1f)));
        // A value typed as 1e39 is infinite, and tells of no rise.
        Assert.That(SplitEasingFit.Fit(split, [0.3], [double.PositiveInfinity]), Is.SameAs(split));
    }

    // The numbers of a value share one easing, so none of them may reach further beyond its keyframes than the one that
    // rose most did at the split, however few of them an edit changed: as with a point of a mesh that is dragged among
    // many points that move as before.
    [Test]
    public void ForManyNumbers_NoneReachesFurtherThanTheOneThatRoseMostDidAtTheSplit()
    {
        var split = new SplineEasing(0.3f, 85f, 0.6f, -20f);
        var random = new Random(6486);
        for (int trial = 0; trial < 5000; trial++)
        {
            // Some with as many numbers as the largest mesh, rising each its own way or all alike.
            int count = random.Next(2, trial % 100 == 0 ? 2179 : 51);
            bool alike = random.Next(2) == 0;
            double one = random.NextDouble() - 0.5;
            double[] oldRise = [.. Enumerable.Range(0, count).Select(_ => alike ? one : random.NextDouble() - 0.5)];
            // The edit changes one of them, two or all, by a little or by a lot.
            double[] newRise = [.. oldRise];
            double size = Math.Pow(10, random.Next(-4, 3));
            for (int changes = random.Next(3) switch { 0 => 1, 1 => 2, _ => count }; changes > 0; changes--)
                newRise[random.Next(count)] += (random.NextDouble() - 0.5) * size;

            SplineEasing fitted = SplitEasingFit.Fit(split, oldRise, newRise);

            AssertNoFurther(
                Shares(fitted) * newRise.Max(Math.Abs), Shares(split) * oldRise.Max(Math.Abs),
                $"trial {trial}, {count} numbers");
        }

        double[] rises = [0.1, -0.2, 0.3];
        // At exactly 1 nothing changes, and at -1 what lies outside 0 to 1 is turned over.
        Assert.That(SplitEasingFit.Fit(split, rises, [.. rises]), Is.SameAs(split));
        SplineEasing turned = SplitEasingFit.Fit(split, rises, [.. rises.Select(rise => -rise)]);
        Assert.That((turned.Y1, turned.Y2), Is.EqualTo((-83f, 20f)));
        // No easing moves a part that does not rise, and nothing of one that did not rise at the split goes on.
        Assert.That(SplitEasingFit.Fit(split, rises, [0, 0, 0]), Is.SameAs(split));
        SplineEasing flat = SplitEasingFit.Fit(split, [0, 0, 0], rises);
        Assert.That((flat.Y1, flat.Y2), Is.EqualTo((1f, 0f)));
        // Infinite and huge rises.
        Assert.That(SplitEasingFit.Fit(split, rises, [0.1, double.PositiveInfinity, 0.3]), Is.SameAs(split));
        Assert.That(SplitEasingFit.Fit(split, [0.1, double.PositiveInfinity, 0.3], [0.1, 0.2, 0.3]), Is.SameAs(split));
        Assert.That(SplitEasingFit.Fit(split, [1e200, 1e200, 1e200], [1e200, 1e200, 1e200]), Is.SameAs(split));
        SplineEasing far = SplitEasingFit.Fit(split, rises, [1e200, -0.2, 0.3]);
        Assert.That((far.Y1, far.Y2), Is.EqualTo((1f, 0f)));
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

    // More than the whole rise of the part beyond one of its keyframes, which is where an edit fits an easing again.
    private static bool IsFarOutside(SplineEasing easing) => easing.Y1 is < -1 or > 2 || easing.Y2 is < -1 or > 2;

    // A first edit of each kind, of splines that overshoot and one that does not, rising and falling, on every frame.
    private static IEnumerable<LaterEdit> LaterEdits()
    {
        (SplineEasing Easing, string Name)[] splines =
        [
            (EaseOutBack(), "easeOutBack"),
            (new SplineEasing(0.68f, -0.6f, 0.32f, 1.6f), "easeInOutBack"),
            (new SplineEasing(0.2f, 2.5f, 0.4f, 1f), "steep"),
            (new SplineEasing(0.42f, 0f, 0.58f, 1f), "easeInOut"),
        ];

        foreach ((SplineEasing spline, string name) in splines)
        {
            foreach ((float from, float to) in new[] { (0f, 100f), (100f, 0f) })
            {
                float rise = to - from;
                float[] seconds = [to + (rise * 0.1f), to - (rise * 0.1f), to, from, to + (rise * 3), from - (rise / 2)];
                for (int frame = 1; frame < 60; frame++)
                {
                    var combination = new Combination(spline, name, from, to, frame);
                    // The next value itself, close to it on both sides, far from it either way, and a keyframe added as it is.
                    float?[] firsts = [to, to - (rise * 0.005f), to + (rise * 0.005f), to + (rise * 2), from, null];
                    foreach (float? first in firsts)
                        yield return new LaterEdit(combination, first, seconds);
                }
            }
        }
    }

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

    // Values that leave a part rising by much less than it did at the split, or the other way.
    private static IEnumerable<(string Kind, float Value)> ValuesBesideTheKeyFrame(Combination combination)
    {
        float shown = combination.Begin().Shown;
        return
        [
            ("halfway to the previous value", (shown + combination.From) / 2),
            ("halfway to the next value", (shown + combination.To) / 2),
            ("just short of the next value", combination.To - ((combination.To - shown) * 0.01f)),
            ("past the next value", combination.To + ((combination.To - shown) / 2)),
        ];
    }

    // The end of an edit that keeps the keyframe it added.
    private static void Commit(Split split, float value, MediaTime time)
    {
        Write(split.Animation, value, time, split.Added);
        split.Added.RemoveUnchanged();
        split.Added.Clear();
    }

    // The part goes beyond its two keyframes by no more than the split's control points lay outside 0 to 1, times what it
    // rises by now.
    private static void AssertGoesNoFurtherThanTheShares(
        KeyFrameAnimation<float> animation, Part part, double shares, string combination)
    {
        double bound = shares * Math.Abs((double)part.End.Value.Value - part.Start.Value.Value);
        double beyond = Beyond(animation, part);
        // float keeps a value to within a hundred-thousandth of itself.
        if (beyond > bound + Tolerance + (bound * 1e-5))
            Assert.Fail($"{combination}: goes {beyond} beyond its keyframes, against {bound}.");
    }

    // X and Y of a joined row, as its editor writes them: each gets a keyframe, one is written, and both are fitted together.
    private static void CheckJoinedRow(string combination, SplineEasing spline, int frame, (float From, float To)[] move)
    {
        for (int edited = 0; edited < 2; edited++)
        {
            float shown = CreateAnimation(move[edited].From, move[edited].To, spline).Interpolate(Frame(frame));
            foreach (float value in ValuesNearTheEnd(shown, move[edited].From, move[edited].To))
            {
                KeyFrameAnimation<float>[] row =
                    [.. move[..2].Select(numbers => CreateAnimation(numbers.From, numbers.To, spline))];
                AddedKeyFrames[] added = [new(), new()];
                for (int i = 0; i < row.Length; i++)
                    added[i].Add(row[i], Frame(frame), NullLogger.Instance, scene: null);
                double[][][] atSplit = [.. row.Select(animation => Reaches(animation, number => [number]))];

                Write(row[edited], value, Frame(frame), added[edited]);
                AddedKeyFrames.FitEasingsTogether(added);

                int other = 1 - edited;
                double[][] now = Reaches(row[other], number => [number]);
                for (int part = 0; part < 2; part++)
                {
                    Assert.That(
                        row[other].KeyFrames[part + 1].Easing.Value.ValuesEqual(row[edited].KeyFrames[part + 1].Easing.Value),
                        Is.True, $"One row shares its easings: {combination}, {value} typed into number {edited}, part {part}.");
                    AssertNoFurther(
                        now[part][0], atSplit[other][part][0],
                        $"Joined row, {combination}, {value} typed into number {edited}, part {part}, number {other}");
                }
            }
        }
    }

    // One value with several numbers, which share its easing. Each of them in turn is typed near the end of its move.
    private static void CheckOneNumber<T>(
        string combination, SplineEasing spline, int frame, (float From, float To)[] move,
        Func<float[], T> make, Func<T, float[]> numbers, Func<T, double[]> blended)
    {
        T from = make([.. move.Select(number => number.From)]), to = make([.. move.Select(number => number.To)]);
        float[] shown = numbers(CreateAnimation(from, to, spline).Interpolate(Frame(frame))!);
        for (int edited = 0; edited < move.Length; edited++)
        {
            foreach (float value in ValuesNearTheEnd(shown[edited], move[edited].From, move[edited].To))
            {
                KeyFrameAnimation<T> animation = CreateAnimation(from, to, spline);
                var added = new AddedKeyFrames();
                var keyFrame = (KeyFrame<T>)added.Add(animation, Frame(frame), NullLogger.Instance, scene: null)!;
                double[][] atSplit = Reaches(animation, blended);
                float[] typed = numbers(keyFrame.Value.Value!);
                typed[edited] = value;

                Write(animation, make(typed), Frame(frame), added);

                double[][] now = Reaches(animation, blended);
                for (int part = 0; part < 2; part++)
                {
                    for (int other = 0; other < move.Length; other++)
                    {
                        if (other == edited) continue;

                        AssertNoFurther(
                            now[part][other], atSplit[part][other],
                            $"{combination}, {value} typed into number {edited}, part {part}, number {other}");
                    }
                }
            }
        }
    }

    // Where an edit of a number near the end of its move leaves it, and back where the move began.
    private static float[] ValuesNearTheEnd(float shown, float from, float to)
        => [to, to + ((to - from) * 0.02f), to - ((to - from) * 0.02f), (shown + to) / 2, shown - ((to - from) * 0.3f), from];

    // How far the control points of each part reach beyond its two keyframes, for each number of the value, in the space
    // that the value is blended in.
    private static double[][] Reaches<T>(KeyFrameAnimation<T> animation, Func<T, double[]> blended)
    {
        KeyFrame<T>[] keys = [.. animation.KeyFrames.Cast<KeyFrame<T>>()];
        return
        [
            .. keys.Skip(1).Select((end, i) =>
            {
                double shares = Shares((SplineEasing)end.Easing.Value);
                return blended(keys[i].Value.Value!).Zip(blended(end.Value.Value!), (a, b) => shares * Math.Abs(b - a)).ToArray();
            })
        ];
    }

    private static void AssertNoFurther(double now, double atSplit, string combination)
    {
        if (now > atSplit + 1e-6 + (atSplit * 1e-6))
            Assert.Fail($"{combination}: reaches {now} beyond its keyframes, against {atSplit} right after the split.");
    }

    // How far the control points lie outside 0 to 1, as shares of the rise of the part.
    private static double Shares(SplineEasing easing) => Math.Max(Outside(easing.Y1), Outside(easing.Y2));

    private static double Outside(float share) => Math.Abs(share - (double)Math.Clamp(share, 0, 1));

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

    // A first edit that leaves a keyframe, and what later edits write to it.
    private sealed record LaterEdit(Combination Combination, float? First, float[] SecondValues)
    {
        // The state the first edit leaves, or null when it ends with the keyframe taken out again.
        public Split? Begin()
        {
            Split split = Combination.Begin();
            if (First is { } first) Commit(split, first, Combination.Time);
            else split.Added.Clear();

            return split.Animation.KeyFrames.Count == 3 ? split : null;
        }

        public override string ToString() => $"{Combination}, {(First is { } first ? first.ToString() : "added as it is")}";
    }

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
