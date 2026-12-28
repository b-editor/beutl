using System.Numerics;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class KeyFrameLoopTests
{
    [Test]
    public void AnExpressionIsReadAsTheLoopItWasWrittenFor(
        [Values] LoopMode mode, [Values("Before", "After", "Both")] string side, [Values(0, 2, 12)] int count)
    {
        var loop = new KeyFrameLoop(mode, Side(side), count);

        Assert.That(KeyFrameLoop.Parse(loop.ToExpression()), Is.EqualTo(loop));
    }

    [TestCase("LoopOut()", LoopMode.Cycle, "After", 0)]
    [TestCase(" LoopIn ( LoopMode . PingPong ) ;", LoopMode.PingPong, "Before", 0)]
    [TestCase("LoopOut(mode: LoopMode.Offset, keyframes: 2)", LoopMode.Offset, "After", 2)]
    [TestCase("LoopOut(keyframes: 3)", LoopMode.Cycle, "After", 3)]
    public void OtherWaysToWriteALoopAreRead(string expression, LoopMode mode, string side, int count)
        => Assert.That(KeyFrameLoop.Parse(expression), Is.EqualTo(new KeyFrameLoop(mode, Side(side), count)));

    [TestCase(null)]
    [TestCase("")]
    [TestCase("Value")]
    [TestCase("LoopOut() * 2")]
    [TestCase("Value + LoopOut()")]
    [TestCase("LoopIn() + LoopOut()")]
    [TestCase("LoopOut(LoopMode.Unknown)")]
    [TestCase("LoopOut(LoopMode.Cycle, 1)")]
    [TestCase("LoopOut(LoopMode.Cycle, Count)")]
    [TestCase("Value.Equals(LoopIn(LoopMode.Cycle)) ? LoopOut(LoopMode.Cycle) : LoopIn(LoopMode.PingPong)")]
    public void AnExpressionThatDoesMoreIsNoLoop(string? expression)
        => Assert.That(KeyFrameLoop.Parse(expression), Is.Null);

    [Test]
    public void BothSidesDoWhatEachOfThemDoes([Values] LoopMode mode)
    {
        AssertBoth(mode, 4f, 8f, 24f);
        AssertBoth(mode, new Vector2(4, 0), new Vector2(8, -3), new Vector2(24, 9));
        AssertBoth(mode, Color.FromRgb(10, 20, 30), Color.FromRgb(200, 20, 90), Color.FromRgb(40, 220, 30));
    }

    private static void AssertBoth<T>(LoopMode mode, params T[] values)
        where T : struct
    {
        var both = Make(new KeyFrameLoop(mode, LoopSide.Both), values);
        var before = Make(new KeyFrameLoop(mode, LoopSide.Before), values);
        var after = Make(new KeyFrameLoop(mode, LoopSide.After), values);
        for (double time = 0; time < 9; time += 0.24)
        {
            T expected = Evaluate(time < 3 ? before : after, time);
            Assert.That(Evaluate(both, time), Is.EqualTo(expected), $"{mode} {typeof(T).Name} at {time}");
        }
    }

    // The keyframes are at 3, 4 and 4.5 seconds.
    [TestCase(LoopMode.Cycle, "After", 0, new[] { 5.5, 6, 7 })]
    [TestCase(LoopMode.Offset, "After", 0, new[] { 5.5, 6, 7 })]
    [TestCase(LoopMode.PingPong, "After", 0, new[] { 5.0, 6, 7 })]
    [TestCase(LoopMode.PingPong, "Before", 0, new[] { 0, 1, 1.5, 2 })]
    [TestCase(LoopMode.Cycle, "Before", 0, new[] { 0, 1, 1.5, 2.5 })]
    [TestCase(LoopMode.Cycle, "After", 2, new[] { 5, 5.5, 6, 6.5, 7 })]
    [TestCase(LoopMode.Cycle, "Before", 2, new[] { 0, 1, 2.0 })]
    [TestCase(LoopMode.PingPong, "Both", 0, new[] { 0, 1, 1.5, 2, 5, 6, 7 })]
    [TestCase(LoopMode.Continue, "Both", 0, new double[0])]
    public void AKeyframeIsRepeatedWhereTheValueComesBackToIt(LoopMode mode, string side, int count, double[] expected)
    {
        MediaTime[] times = [Seconds(3), Seconds(4), Seconds(4.5)];

        Assert.That(
            new KeyFrameLoop(mode, Side(side), count).Repeat(times, TimeRange.FromSeconds(0, 7)),
            Is.EqualTo(expected.Select(Seconds)));
    }

    // One cycle after the other would take billions of them to get there.
    [TestCase("After", 1)]
    [TestCase("Before", -1)]
    public void ARangeFarFromTheKeyframesIsReachedAtOnce(string side, int direction)
    {
        const long duration = 1000;
        long start = direction * duration * 3_000_000_000;
        var range = new TimeRange(new MediaTime(start), new MediaTime(3 * duration));

        Assert.That(
            new KeyFrameLoop(LoopMode.PingPong, Side(side)).Repeat([MediaTime.Zero, new MediaTime(duration)], range),
            Is.EqualTo(new[] { 0, 1, 2, 3 }.Select(cycle => new MediaTime(start + (cycle * duration)))));
    }

    [Test]
    public void OneKeyframeTimeRepeatsNothing()
        => Assert.That(
            new KeyFrameLoop(LoopMode.Cycle, LoopSide.Both).Repeat([Seconds(1), Seconds(1)], TimeRange.FromSeconds(0, 7)),
            Is.Empty);

    // The keyframes are at 3, 4 and 4.5 seconds.
    private static IExpressionProperty<T> Make<T>(KeyFrameLoop loop, T[] values)
        where T : struct
    {
        var animation = new KeyFrameAnimation<T>();
        foreach ((double time, T value) in new[] { 3, 4, 4.5 }.Zip(values))
            animation.KeyFrames.Add(new KeyFrame<T> { KeyTime = { Value = Seconds(time) }, Value = { Value = value } });

        var property = new AnimatableProperty<T>(default);
        property.SetKeyFrameAnimation(animation);
        property.Expression = Expression.Create<T>(loop.ToExpression());
        return property;
    }

    private static T Evaluate<T>(IExpressionProperty<T> property, double time)
        => property.Evaluate(new EvaluationContext(Seconds(time)));

    // The side by its name, as the methods of a test take no internal type.
    private static LoopSide Side(string name) => Enum.Parse<LoopSide>(name);

    private static MediaTime Seconds(double seconds) => MediaTime.FromSeconds(seconds);
}
