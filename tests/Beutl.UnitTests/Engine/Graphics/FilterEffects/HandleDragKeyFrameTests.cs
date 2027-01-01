using System.Globalization;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// #6486: a handle of a corner pin, a mesh warp or a puppet pin that adds a keyframe keeps the movement, as the property
// panel does.
[TestFixture]
public sealed class HandleDragKeyFrameTests
{
    // The pair that the keyframe is added between, 60 frames apart.
    private const int First = 30;
    private const int Next = 90;
    private const int Last = 120;

    private static readonly Rect s_bounds = new(10, 20, 100, 80);
    private static readonly Rational s_rate = new(30, 1);

    // One keyframe before the pair and one after it. The value is what the handle moves, relative to the bounds.
    private static readonly (int Frame, Point Value)[] s_keys =
        [(0, new(0, 0)), (First, new(0.1f, 0.2f)), (Next, new(0.5f, 0.4f)), (Last, new(0.3f, 0.7f))];

    public enum Target
    {
        CornerRelative,
        CornerAbsolute,
        MeshPoint,
        // A mesh of 2 by 3 cells, with keyframes of 1 by 2 and 2 by 1 on the pair.
        MeshPointOtherSizes,
        PuppetPin,
        // Meshes of the default 4 by 4 cells and of more, whose points all move between the keyframes, alike or each its
        // own way. The handle is on the point in the middle.
        MovingMesh,
        ScatteringMesh,
        LargeMovingMesh,
        LargeScatteringMesh,
    }

    [Test]
    public void SecondDragBesideOvershoot_StaysWithinTheOriginalOvershoot()
    {
        const int Frame = First + 22;
        using var scope = Assert.EnterMultipleScope();
        foreach ((Target target, bool separate) in Handles())
        {
            var rig = new Rig(target, separate, EaseOutBack(), s_rate);
            Point home = rig.Handle(Frame);
            Action<Point> first = rig.BeginDrag(Frame);
            first(home + new Point(12, -9));
            first(home);
            float[][] before = rig.SamplePair();

            Point moved = home + new Point(10, 5);
            rig.BeginDrag(Frame)(moved);
            string combination = $"{target}, separate={separate}";
            AssertAt(rig.Handle(Frame), moved, combination);
            double excess = Excess(before, rig.Read(rig.At(Frame)), rig.SamplePair());
            TestContext.Out.WriteLine($"{combination}: {excess}");
            Assert.That(excess, Is.LessThanOrEqualTo(Overshoot(before) + rig.Tolerance), combination);
        }
    }

    // A handle that is dragged away and back changes nothing at any frame: the parts on both sides of the keyframe that the
    // drag adds move as the whole did.
    [Test]
    public void DraggingAwayAndBack_LeavesTheValueAtEveryFrameAsItWas()
    {
        Easing[] easings =
        [
            EaseInOut(), EaseOutBack(), new SplineEasing(0.25f, 0.25f, 0.75f, 0.75f), new LinearEasing(), new HoldEasing(),
            new CubicEaseInOut(),
        ];
        double worst = 0, worstPanel = 0;
        using (Assert.EnterMultipleScope())
        {
            foreach ((Target target, bool separate) in Handles())
            {
                foreach (Easing easing in easings)
                {
                    foreach (int frame in new[] { First + 1, First + 15, First + 30, Next - 1 })
                    {
                        foreach (Rational rate in new[] { s_rate, new Rational(24, 1) })
                        {
                            string combination = $"{target}{(separate ? ", separated" : "")}, {Describe(easing)}, "
                                + $"frame {frame - First} of 60 at {rate.Numerator} fps";
                            var rig = new Rig(target, separate, easing.Copy(), rate);
                            float[][] before = rig.Sample();
                            Point home = rig.Handle(frame);
                            Action<Point> drag = rig.BeginDrag(frame);

                            drag(home + new Point(12, -9));
                            drag(home);

                            Assert.That(rig.Tracks.Select(track => track.KeyFrames.Count), Is.All.EqualTo(s_keys.Length + 1),
                                combination);
                            double deviation = Deviation(before, rig.Sample());
                            var panel = new Rig(target, separate, easing.Copy(), rate);
                            panel.InsertAsThePanel(frame);
                            double panelDeviation = Deviation(before, panel.Sample());
                            worst = Math.Max(worst, deviation / rig.Move);
                            worstPanel = Math.Max(worstPanel, panelDeviation / rig.Move);
                            Assert.That(deviation, Is.LessThanOrEqualTo(panelDeviation + rig.Tolerance),
                                $"{combination}: off by {deviation}, and the panel's split by {panelDeviation}.");
                            // The panel's split is the same code, so it alone would let both be off together.
                            Assert.That(deviation, Is.LessThanOrEqualTo(rig.Move * 0.005),
                                $"{combination}: off by {deviation}, and the value moves {rig.Move} between the pair.");
                        }
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"Off by {worst:P4} of the pair's move at most, the panel's split by {worstPanel:P4}.");
    }

    // Replaying a whole spring after the inserted key would restart its oscillation.
    [Test]
    public void AnEasingThatIsNoSpline_GivesTheNewKeyframeOne()
    {
        using (Assert.EnterMultipleScope())
        {
            foreach ((Target target, bool separate) in Handles())
            {
                foreach (Easing easing in new Easing[] { new CubicEaseInOut(), new SpringEasing(1, 100, 12), new BounceEaseOut() })
                {
                    string combination = $"{target}{(separate ? ", separated" : "")}, {Describe(easing)}";
                    var rig = new Rig(target, separate, easing.Copy(), s_rate);
                    using var harness = new HistoryHarness(rig.Effect);
                    var original = rig.KeyFrames();
                    float[][] before = rig.Sample();
                    int frame = First + 15;
                    Point home = rig.Handle(frame);
                    Action<Point> drag = rig.BeginDrag(frame);

                    drag(home + new Point(12, -9));
                    drag(home);

                    foreach (IKeyFrameAnimation track in rig.Tracks)
                    {
                        IKeyFrame inserted = track.KeyFrames.Single(key => key.KeyTime.Value == rig.At(frame));
                        Assert.That(inserted.Easing.Value, Is.InstanceOf<SplineEasing>(), combination);
                    }

                    Assert.That(Deviation(before, rig.Sample()), Is.LessThanOrEqualTo(rig.Move * 0.01), combination);
                    var panel = new Rig(target, separate, easing.Copy(), s_rate);
                    panel.InsertAsThePanel(frame);
                    Assert.That(Deviation(panel.Sample(), rig.Sample()), Is.LessThanOrEqualTo(rig.Tolerance), combination);
                    harness.History.Commit("Drag");
                    Assert.That(harness.History.Undo(), Is.True, combination);
                    Assert.That(rig.KeyFrames(), Is.EqualTo(original), combination);
                    Assert.That(harness.History.Redo(), Is.True, combination);
                    Assert.That(Deviation(panel.Sample(), rig.Sample()), Is.LessThanOrEqualTo(rig.Tolerance), combination);
                }
            }
        }
    }

    [Test]
    public void WithHoldEasing_TheValueHoldsUpToTheNewKeyframe()
    {
        using (Assert.EnterMultipleScope())
        {
            foreach ((Target target, bool separate) in Handles())
            {
                string combination = $"{target}{(separate ? ", separated" : "")}";
                var rig = new Rig(target, separate, new HoldEasing(), s_rate);
                float[][] before = rig.Sample();
                int frame = First + 15;
                Point moved = rig.Handle(frame) + new Point(10, 0);

                rig.BeginDrag(frame)(moved);

                AssertAt(rig.Handle(frame), moved, combination);
                float[] held = rig.Read(rig.At(frame));
                for (int i = First; i < Next; i++)
                {
                    Assert.That(rig.Read(rig.At(i)), Is.EqualTo(i < frame ? before[Index(First)] : held),
                        $"{combination}, frame {i}");
                }

                Assert.That(rig.Read(rig.At(Next)), Is.EqualTo(before[Index(Next)]), combination);
            }
        }
    }

    // The reset button of a mesh writes through the same path as a handle.
    [Test]
    public void ResettingAMesh_AddsItsKeyframeAsAHandleDoes()
    {
        var rig = new Rig(Target.MeshPoint, false, new HoldEasing(), s_rate);
        float[][] before = rig.Sample();
        int frame = First + 15;
        int edited = 0;
        rig.Effect.Edited += (_, _) => edited++;

        ((MeshWarp)rig.Effect).ResetMesh(rig.At(frame));

        float[] rest = [.. MeshWarpGrid.CreateIdentity(1, 1).Points.SelectMany(point => new[] { point.X, point.Y })];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(edited, Is.Positive);
            for (int i = First; i < Next; i++)
                Assert.That(rig.Read(rig.At(i)), Is.EqualTo(i < frame ? before[Index(First)] : rest), $"frame {i}");
        }
    }

    // The preview renders again on Edited, so the first move has to raise it once the value can be read.
    [Test]
    public void TheFirstMoveThatAddsAKeyframe_RaisesEditedWithTheNewValue()
    {
        using (Assert.EnterMultipleScope())
        {
            foreach ((Target target, bool separate) in Handles())
            {
                foreach (Easing easing in new Easing[] { new LinearEasing(), EaseInOut() })
                {
                    string combination = $"{target}{(separate ? ", separated" : "")}, {Describe(easing)}";
                    var rig = new Rig(target, separate, easing, s_rate);
                    int frame = First + 15;
                    Point moved = rig.Handle(frame) + new Point(10, 5);
                    var seen = new List<Point>();
                    rig.Effect.Edited += (_, _) => seen.Add(rig.Handle(frame));

                    rig.BeginDrag(frame)(moved);

                    Assert.That(seen, Is.Not.Empty, combination);
                    if (seen.Count > 0) AssertAt(seen[^1], moved, combination);
                }
            }
        }
    }

    // #6485: an overshooting spline passes the value of one of its keyframes, where a part of the split hardly rises, and its
    // shares are huge until they are fitted to the value written. The numbers of a mesh share that easing: a point that is
    // dragged must not swing where many others move between the keyframes (#6486).
    [Test]
    public void AnEditOnAnOvershootingSpline_DoesNotSwingAndMovesAsThePanelDoes()
    {
        // The first passes its end, the second its start and the last both.
        SplineEasing[] splines = [EaseOutBack(), EaseInBack(), EaseInOutBack()];
        // The frames around where they pass a keyframe.
        int[] passing = [.. Enumerable.Range(First + 20, 5), .. Enumerable.Range(First + 37, 4)];
        // A small and a large move of the handle, each way. A mesh is also dragged along X alone, which changes one of
        // its many numbers.
        Point[] moves = [new(4, 4), new(-4, -4), new(40, 40), new(-40, -40), new(4, 0), new(-4, 0), new(40, 0), new(-40, 0)];
        var failures = new List<string>();
        (double Share, string Combination) furthest = (0, "none");
        double furthestOfMove = 0;
        (Target, bool)[] meshes =
        [
            (Target.MovingMesh, false), (Target.ScatteringMesh, false),
            (Target.LargeMovingMesh, false), (Target.LargeScatteringMesh, false),
        ];
        foreach ((Target target, bool separate) in Handles().Concat(meshes))
        {
            bool isMesh = target is not (Target.CornerRelative or Target.CornerAbsolute or Target.PuppetPin);
            // Sampling every point of a mesh takes long, so one whose points all move is dragged on those frames alone.
            bool allMove = target >= Target.MovingMesh;
            foreach (SplineEasing spline in splines)
            {
                float[][] before = new Rig(target, separate, spline.Copy(), s_rate).SamplePair();
                // Beyond what it covered before and what is written, the value may go only as far as it went past its
                // keyframes before.
                double allowed = Overshoot(before);
                foreach (int frame in allMove ? passing : Enumerable.Range(First + 1, Next - First - 1))
                {
                    string combination = $"{target}{(separate ? ", separated" : "")}, {Describe(spline)}, "
                        + $"frame {frame - First} of 60";

                    foreach (Point move in moves)
                    {
                        if (move.Y == 0 && !(isMesh && passing.Contains(frame))) continue;

                        var rig = new Rig(target, separate, spline.Copy(), s_rate);
                        rig.BeginDrag(frame)(rig.Handle(frame) + move);
                        string moved = $"{combination}, moved by ({move.X}, {move.Y})";
                        float[][] after = Check(rig, before, allowed, frame, moved);

                        // The panel writes through the same code, so the small moves are enough to compare with it.
                        if (allMove || Math.Abs(move.X) > 4) continue;

                        var panel = new Rig(target, separate, spline.Copy(), s_rate);
                        panel.TypeAsThePanel(rig, frame);
                        double apart = Deviation(panel.SamplePair(), after);
                        if (apart > rig.Tolerance) failures.Add($"{moved}: {apart} off the panel");
                    }

                    // The reset button of a mesh writes its value too.
                    if (isMesh)
                    {
                        var rig = new Rig(target, separate, spline.Copy(), s_rate);
                        ((MeshWarp)rig.Effect).ResetMesh(rig.At(frame));
                        Check(rig, before, allowed, frame, $"{combination}, reset");
                    }
                }
            }
        }

        Assert.That(failures, Is.Empty,
            $"The furthest beyond: {furthest.Combination}, {furthest.Share:P1} of what is allowed.");
        TestContext.Out.WriteLine($"Beyond by {furthest.Share:P2} of what is allowed at most ({furthest.Combination}), "
            + $"{furthestOfMove:P4} of the pair's move.");

        float[][] Check(Rig rig, float[][] before, double allowed, int frame, string combination)
        {
            float[][] after = rig.SamplePair();
            double beyond = Excess(before, rig.Read(rig.At(frame)), after);
            furthestOfMove = Math.Max(furthestOfMove, beyond / rig.Move);
            if (beyond / allowed > furthest.Share) furthest = (beyond / allowed, combination);
            if (beyond > allowed + rig.Tolerance)
                failures.Add($"{combination}: beyond by {beyond}, and it passed its keyframes by {allowed} before");
            if (rig.Tracks.Any(track => track.KeyFrames.Count != s_keys.Length + 1))
                failures.Add($"{combination}: added no keyframe");
            return after;
        }
    }

    // A mesh on no warp is blended on the grid that its two keyframes share, so its rise is read on that grid.
    [Test]
    public void AMeshOnNoWarp_WithKeyframesOfOtherSizes_DoesNotSwing()
    {
        // What float leaves of the pair's move of 0.4, as for the handles.
        const double Tolerance = 0.4e-4;
        var failures = new List<string>();
        foreach (SplineEasing spline in new[] { EaseOutBack(), EaseInBack(), EaseInOutBack() })
        {
            float[][] before = SamplePair(Rig.Animate(s_rate, spline.Copy(), MeshOfOtherSizes));
            double allowed = Overshoot(before);
            for (int frame = First + 1; frame < Next; frame++)
            {
                foreach (float move in new[] { 0.04f, -0.04f, 0.4f, -0.4f })
                {
                    KeyFrameAnimation<MeshWarpGrid> animation = Rig.Animate(s_rate, spline.Copy(), MeshOfOtherSizes);
                    var added = new AddedKeyFrames();
                    KeyFrame<MeshWarpGrid> key = added.Add(animation, MediaTime.FromFrames(frame, s_rate));
                    MeshWarpGrid shown = key.Value.Value!;

                    key.Value.Value = shown.WithPoint(0, shown.Points[0] + new Point(move, move));
                    added.FitEasings();

                    double beyond = Excess(before, Numbers(key.Value.Value!), SamplePair(animation));
                    if (beyond > allowed + Tolerance)
                        failures.Add($"{Describe(spline)}, frame {frame - First} of 60, moved by {move}: {beyond}");
                }
            }
        }

        Assert.That(failures, Is.Empty);

        static float[][] SamplePair(KeyFrameAnimation<MeshWarpGrid> animation)
            => [.. Enumerable.Range(First, Next - First + 1)
                .Select(frame => Numbers(animation.Interpolate(MediaTime.FromFrames(frame, s_rate))!))];

        // On 2 by 2, the grid that 1 by 2 and 2 by 1 share.
        static float[] Numbers(MeshWarpGrid grid)
            => [.. grid.Resample(2, 2).Points.SelectMany(point => new[] { point.X, point.Y })];
    }

    // A value of another size is compared on another grid than the split was, whose numbers are not of the same points.
    [Test]
    public void AMeshValueOfAnotherSize_KeepsTheSplitEasing()
    {
        KeyFrameAnimation<MeshWarpGrid> animation = Rig.Animate(
            s_rate, EaseInOut(), (_, value) => MeshWarpGrid.CreateIdentity(1, 1).WithPoint(0, value));
        var added = new AddedKeyFrames();
        KeyFrame<MeshWarpGrid> key = added.Add(animation, MediaTime.FromFrames(First + 15, s_rate));
        Easing[] split = [.. animation.KeyFrames.Select(item => item.Easing.Value)];

        key.Value.Value = MeshWarpGrid.CreateIdentity(2, 2);
        added.FitEasings();

        Assert.That(animation.KeyFrames.Select(item => item.Easing.Value), Is.EqualTo(split));
    }

    [Test]
    public void SeveralMoves_LeaveTheSameEasingsAsOneMoveToTheEnd()
    {
        using (Assert.EnterMultipleScope())
        {
            foreach ((Target target, bool separate) in Handles())
            {
                foreach ((Easing easing, int offset) in new (Easing, int)[] { (EaseInOut(), 15), (EaseOutBack(), 22) })
                {
                    string combination = $"{target}{(separate ? ", separated" : "")}, {Describe(easing)}";
                    var stepped = new Rig(target, separate, easing.Copy(), s_rate);
                    var direct = new Rig(target, separate, easing.Copy(), s_rate);
                    Easing[] own = [.. stepped.Tracks.Select(track => track.KeyFrames[2].Easing.Value)];
                    int frame = First + offset;
                    Point home = stepped.Handle(frame);
                    Action<Point> drag = stepped.BeginDrag(frame);

                    foreach (Point step in new Point[] { new(14, 10), new(-6, 3), new(4, -5) })
                        drag(home + step);
                    direct.BeginDrag(frame)(home + new Point(4, -5));

                    // The spline was split: the keyframe after the new one has an easing of another part.
                    for (int i = 0; i < stepped.Tracks.Count; i++)
                        Assert.That(stepped.Tracks[i].KeyFrames[3].Easing.Value, Is.Not.SameAs(own[i]), combination);
                    Assert.That(stepped.Easings(), Has.Length.EqualTo(direct.Easings().Length), combination);
                    foreach ((Easing one, Easing other) in stepped.Easings().Zip(direct.Easings()))
                        Assert.That(one.ValuesEqual(other), Is.True, $"{combination}: {Describe(one)}, {Describe(other)}");
                    Assert.That(Deviation(stepped.Sample(), direct.Sample()), Is.Zero, combination);
                }
            }
        }
    }

    [Test]
    public void UndoAndRedo_GiveBackTheKeyframesAndTheEasings()
    {
        using (Assert.EnterMultipleScope())
        {
            foreach ((Target target, bool separate) in Handles())
            {
                foreach (Easing easing in new Easing[] { EaseInOut(), new HoldEasing(), new CubicEaseInOut() })
                {
                    string combination = $"{target}{(separate ? ", separated" : "")}, {Describe(easing)}";
                    var rig = new Rig(target, separate, easing, s_rate);
                    using var harness = new HistoryHarness(rig.Effect);
                    (IKeyFrame, Easing, object?)[] keys = rig.KeyFrames();
                    Easing[] own = [.. rig.Tracks.Select(track => track.KeyFrames[2].Easing.Value)];
                    float[][] before = rig.Sample();
                    int frame = First + 15;
                    Point home = rig.Handle(frame);
                    Action<Point> drag = rig.BeginDrag(frame);

                    drag(home + new Point(12, -9));
                    drag(home + new Point(5, 5));
                    harness.History.Commit("Drag");
                    (IKeyFrame, Easing, object?)[] editedKeys = rig.KeyFrames();
                    float[][] edited = rig.Sample();

                    // Something of the easings to give back, except for what goes on to hold.
                    for (int i = 0; i < rig.Tracks.Count; i++)
                    {
                        Easing added = rig.Tracks[i].KeyFrames[2].Easing.Value;
                        Easing next = rig.Tracks[i].KeyFrames[3].Easing.Value;
                        Assert.That(added, easing is HoldEasing ? Is.InstanceOf<HoldEasing>() : Is.InstanceOf<SplineEasing>(), combination);
                        Assert.That(next, easing is HoldEasing ? Is.SameAs(own[i]) : Is.Not.SameAs(own[i]), combination);
                    }

                    Assert.That(harness.History.Undo(), Is.True, combination);
                    Assert.That(rig.KeyFrames(), Is.EqualTo(keys), combination);
                    Assert.That(Deviation(before, rig.Sample()), Is.Zero, combination);

                    Assert.That(harness.History.Redo(), Is.True, combination);
                    Assert.That(rig.KeyFrames(), Is.EqualTo(editedKeys), combination);
                    Assert.That(Deviation(edited, rig.Sample()), Is.Zero, combination);
                    Assert.That(editedKeys, Has.Length.EqualTo(keys.Length + rig.Tracks.Count), combination);
                }
            }
        }
    }

    // Each handle whose keyframes move one of its points.
    private static IEnumerable<(Target Target, bool Separate)> Handles()
    {
        foreach (Target target in Enum.GetValues<Target>().Where(target => target <= Target.PuppetPin))
        {
            yield return (target, false);
            // A mesh has no X and Y to separate.
            if (target is not (Target.MeshPoint or Target.MeshPointOtherSizes)) yield return (target, true);
        }
    }

    private static SplineEasing EaseInOut() => new(0.42f, 0, 0.58f, 1);

    private static SplineEasing EaseOutBack() => new(0.34f, 1.56f, 0.64f, 1);

    private static SplineEasing EaseInBack() => new(0.36f, 0, 0.66f, -0.56f);

    private static SplineEasing EaseInOutBack() => new(0.68f, -0.6f, 0.32f, 1.6f);

    // A mesh of cells by cells, each of whose points moves by its share of value.
    private static MeshWarpGrid MovedMesh(int cells, Point[] shares, Point value)
        => new(cells, cells, MeshWarpGrid.CreateIdentity(cells, cells).Points
            .Select((point, i) => point + new Point(value.X * shares[i].X, value.Y * shares[i].Y)));

    // The two keyframes of the pair have sizes of their own, 1 by 2 and 2 by 1.
    private static MeshWarpGrid MeshOfOtherSizes(int frame, Point value)
    {
        (int rows, int columns) = frame switch { First => (1, 2), Next => (2, 1), _ => (1, 1) };
        return MeshWarpGrid.CreateIdentity(rows, columns).WithPoint(0, value);
    }

    // How far the samples go beyond the first and the last of them, the keyframes, in the number where they go furthest.
    private static double Overshoot(float[][] samples)
        => Enumerable.Range(0, samples[0].Length).Max(i => Math.Max(
            samples.Max(value => value[i]) - Math.Max(samples[0][i], samples[^1][i]),
            Math.Min(samples[0][i], samples[^1][i]) - samples.Min(value => value[i])));

    // How far the value goes beyond both what it covered before and the value written, in the number where it goes furthest.
    private static double Excess(float[][] before, float[] written, float[][] after)
        => Enumerable.Range(0, written.Length).Max(i =>
        {
            double lowest = Math.Min(before.Min(value => value[i]), written[i]);
            double highest = Math.Max(before.Max(value => value[i]), written[i]);
            return Math.Max(lowest - after.Min(value => value[i]), after.Max(value => value[i]) - highest);
        });

    private static string Describe(Easing easing)
        => easing is SplineEasing spline
            ? $"({spline.X1}, {spline.Y1}, {spline.X2}, {spline.Y2})"
            : easing.GetType().Name;

    // The sample of a frame, which starts five before the first keyframe.
    private static int Index(int frame) => frame + 5;

    private static double Deviation(float[][] expected, float[][] actual)
        => expected.Zip(actual, (a, b) => a.Zip(b, (x, y) => Math.Abs((double)x - y)).Max()).Max();

    private static void AssertAt(Point actual, Point expected, string message)
    {
        Assert.That(actual.X, Is.EqualTo(expected.X).Within(1e-3f), message);
        Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(1e-3f), message);
    }

    // One handle of an effect of its own, with the keyframes of s_keys on what it moves and easing on the one at Next.
    private sealed class Rig
    {
        private readonly string _id;
        private readonly Rational _rate;
        private readonly Func<MediaTime, float[]> _read;

        public Rig(Target target, bool separate, Easing easing, Rational rate)
        {
            _rate = rate;
            switch (target)
            {
                case Target.CornerRelative:
                case Target.CornerAbsolute:
                    var corner = new CornerPin();
                    corner.TopLeft.SetKeyFrameAnimation(Animate(rate, easing, (_, value) => target == Target.CornerRelative
                        ? new RelativePoint(value, RelativeUnit.Relative)
                        : new RelativePoint(
                            new Point(value.X * s_bounds.Width, value.Y * s_bounds.Height), RelativeUnit.Absolute)));
                    (Effect, _id, Property) = (corner, "top-left", corner.TopLeft);
                    _read = time =>
                    {
                        Point value = corner.TopLeft.Evaluate(new EvaluationContext(time)).Point;
                        return [value.X, value.Y];
                    };
                    // The bounds that a relative value goes by, or one unit of an absolute one.
                    Move = target == Target.CornerRelative ? 0.4 : 0.4 * s_bounds.Width;
                    break;
                case Target.MeshPoint:
                case Target.MeshPointOtherSizes:
                    bool otherSizes = target == Target.MeshPointOtherSizes;
                    (int rows, int columns) = otherSizes ? (2, 3) : (1, 1);
                    var mesh = new MeshWarp { Rows = { Value = rows }, Columns = { Value = columns } };
                    // Added after the effect's size is set, a keyframe keeps a size of its own.
                    mesh.Mesh.SetKeyFrameAnimation(Animate(rate, easing, (frame, value) => otherSizes
                        ? MeshOfOtherSizes(frame, value)
                        : MeshWarpGrid.CreateIdentity(rows, columns).WithPoint(0, value)));
                    (Effect, _id, Property) = (mesh, "0", mesh.Mesh);
                    _read = MeshReader(mesh, rows, columns);
                    Move = 0.4;
                    break;
                case Target.MovingMesh:
                case Target.ScatteringMesh:
                case Target.LargeMovingMesh:
                case Target.LargeScatteringMesh:
                    int cells = target is Target.MovingMesh or Target.ScatteringMesh ? 4 : 8;
                    bool scatters = target is Target.ScatteringMesh or Target.LargeScatteringMesh;
                    var random = new Random(6486);
                    Point[] shares = [.. Enumerable.Range(0, (cells + 1) * (cells + 1)).Select(_ => scatters
                        ? new Point((random.NextSingle() * 2) - 1, (random.NextSingle() * 2) - 1)
                        : new Point(1, 1))];
                    var whole = new MeshWarp { Rows = { Value = cells }, Columns = { Value = cells } };
                    whole.Mesh.SetKeyFrameAnimation(Animate(rate, easing, (_, value) => MovedMesh(cells, shares, value)));
                    int middle = (cells / 2 * (cells + 1)) + (cells / 2);
                    (Effect, _id, Property) = (whole, middle.ToString(CultureInfo.InvariantCulture), whole.Mesh);
                    _read = MeshReader(whole, cells, cells);
                    Move = 0.4;
                    break;
                default:
                    var pin = new PuppetPin();
                    pin.Position.SetKeyFrameAnimation(Animate(rate, easing, (_, value) => value));
                    (Effect, _id, Property) = (new Puppet { Pins = { pin } }, pin.Id.Value.ToString(), pin.Position);
                    _read = time =>
                    {
                        Point value = pin.Position.Evaluate(new EvaluationContext(time));
                        return [value.X, value.Y];
                    };
                    Move = 0.4;
                    break;
            }

            if (separate) ComponentAnimations.Separate(Property);
            ((IModifiableHierarchical)new FrameRateRoot(rate)).AddChild(Effect);
        }

        public FilterEffect Effect { get; }

        public IProperty Property { get; }

        // How far the value moves between the pair, at most in one of its numbers.
        public double Move { get; }

        // What float leaves of a value that was turned into a position and back.
        public double Tolerance => Move * 1e-4;

        public IReadOnlyList<IKeyFrameAnimation> Tracks
            => Property.GetPropertyAnimation() is IComponentAnimation components
                ? [.. components.Components.Select(component => component.GetKeyFrameAnimation()!)]
                : [(IKeyFrameAnimation)Property.GetPropertyAnimation()!];

        public MediaTime At(int frame) => MediaTime.FromFrames(frame, _rate);

        public float[] Read(MediaTime time) => _read(time);

        // The value at every frame, from before the first keyframe to after the last one.
        public float[][] Sample()
            => [.. Enumerable.Range(-5, Last + 11).Select(frame => Read(At(frame)))];

        // The same from the keyframe at First to the one at Next, which are all that a drag between them changes.
        public float[][] SamplePair()
            => [.. Enumerable.Range(First, Next - First + 1).Select(frame => Read(At(frame)))];

        public Point Handle(int frame)
            => ((IEditingHandleProvider)Effect).GetEditingHandles(Query(frame)).Single(handle => handle.Id == _id).Position;

        public Action<Point> BeginDrag(int frame)
            => ((IEditingHandleProvider)Effect).BeginEditingHandleDrag(_id, Query(frame));

        public (IKeyFrame, Easing, object?)[] KeyFrames()
            => [.. Tracks.SelectMany(track => track.KeyFrames).Select(key => (key, key.Easing.Value, key.Value))];

        public Easing[] Easings() => [.. Tracks.SelectMany(track => track.KeyFrames).Select(key => key.Easing.Value)];

        // Adds a keyframe at frame as the property panel does.
        public void InsertAsThePanel(int frame)
        {
            foreach (IKeyFrameAnimation track in Tracks)
                AnimationOperations.InsertKeyFrame(track, null, At(frame), NullLogger.Instance, fallbackScene: NewScene());
        }

        // Writes the value that source has at frame as the property panel does.
        public void TypeAsThePanel(Rig source, int frame)
        {
            var context = new EvaluationContext(At(frame));
            switch (Property, source.Property)
            {
                case (IExpressionProperty<RelativePoint> own, IExpressionProperty<RelativePoint> other):
                    SetAsThePanel(own, other.Evaluate(context), frame);
                    break;
                case (IExpressionProperty<Point> own, IExpressionProperty<Point> other):
                    SetAsThePanel(own, other.Evaluate(context), frame);
                    break;
                case (IExpressionProperty<MeshWarpGrid> own, IExpressionProperty<MeshWarpGrid> other):
                    SetAsThePanel(own, other.Evaluate(context)!, frame);
                    break;
                default:
                    throw new InvalidOperationException("The rigs are of different effects.");
            }
        }

        private void SetAsThePanel<T>(IExpressionProperty<T> property, T value, int frame)
            => AnimationOperations.SetEditingValue(
                property.GetPropertyAnimation()!, value, At(frame), new AddedKeyFrames(), NullLogger.Instance, NewScene());

        // In the effect's size: before the first keyframe the property makes that keyframe's own.
        private static Func<MediaTime, float[]> MeshReader(MeshWarp mesh, int rows, int columns)
            => time => [.. mesh.Mesh.Evaluate(new EvaluationContext(time))!
                .Resample(rows, columns, mesh.Interpolation.Value).Points
                .SelectMany(point => new[] { point.X, point.Y })];

        // A scene gives the panel the frame rate.
        private Scene NewScene() => new(100, 100, string.Empty) { FrameRate = { Value = _rate } };

        private EditingHandleQuery Query(int frame) => new(At(frame)) { FallbackBounds = s_bounds };

        public static KeyFrameAnimation<T> Animate<T>(Rational rate, Easing easing, Func<int, Point, T> convert)
        {
            var animation = new KeyFrameAnimation<T>();
            foreach ((int frame, Point value) in s_keys)
            {
                var key = new KeyFrame<T>
                {
                    KeyTime = { Value = MediaTime.FromFrames(frame, rate) },
                    Value = { Value = convert(frame, value) },
                };
                // The other keyframes move by easings of their own, which no drag touches.
                key.Easing.Value = frame switch
                {
                    Next => easing,
                    First => new SplineEasing(0.25f, 0.1f, 0.75f, 0.9f),
                    _ => new CubicEaseOut(),
                };
                animation.KeyFrames.Add(key, out _);
            }

            return animation;
        }
    }

    private sealed class FrameRateRoot(Rational rate) : Hierarchical, IHierarchicalRoot, IFrameRateSource
    {
        public event EventHandler<IHierarchical>? DescendantAttached;

        public event EventHandler<IHierarchical>? DescendantDetached;

        public Rational GetFrameRate() => rate;

        public void OnDescendantAttached(IHierarchical descendant) => DescendantAttached?.Invoke(this, descendant);

        public void OnDescendantDetached(IHierarchical descendant) => DescendantDetached?.Invoke(this, descendant);
    }
}
