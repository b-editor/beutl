using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public sealed class ExpressionKeyFramesTests
{
    private static readonly Rational s_rate = new(30, 1);

    [Test]
    public void A_bounce_gets_a_keyframe_at_each_peak_and_few_others()
    {
        var target = new ExpressionKeyFramesTarget { TimeRange = { Value = new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(5)) } };
        KeyFrameAnimation<float> made = Convert(target.Number, "(float)(Exp(-Time * 1.6) * Cos(Time * 9) * -320)", seconds: 5);

        int[] frames = Frames(made);
        Assert.Multiple(() =>
        {
            Assert.That(frames, Has.Length.LessThanOrEqualTo(11));
            Assert.That(frames[..5], Is.EqualTo(new[] { 0, 10, 20, 31, 41 }), "The start and the first four turns, from the element's start.");
            Assert.That(FindWorst(target.Number, made, 5, value => value), Is.LessThanOrEqualTo(2.01));
        });
    }

    [Test]
    public void An_uneven_shake_is_followed_closely()
    {
        var target = new ExpressionKeyFramesTarget();
        KeyFrameAnimation<float> made = Convert(target.Number, "WiggleValue(2, 60, 2, 7)", seconds: 5);

        Assert.That(FindWorst(target.Number, made, 5, value => value), Is.LessThanOrEqualTo(0.6));
        Assert.That(made.KeyFrames, Has.Count.LessThan(50));
    }

    // One number comes to rest before the other, which still moves then.
    [Test]
    public void Numbers_that_come_to_rest_at_other_times_all_end_right()
    {
        var target = new ExpressionKeyFramesTarget();
        KeyFrameAnimation<Point> made = Convert(
            target.Place, "new Point(Time < 0.03 ? 1 : Time < 0.06 ? 2 : 0, Time < 0.03 ? 0 : 200)", seconds: 1);

        Assert.That(FindWorst(target.Place, made, 1, value => value.X), Is.LessThanOrEqualTo(1.01));
    }

    [Test]
    public void An_expression_without_a_value_at_the_very_end_is_converted()
    {
        var target = new ExpressionKeyFramesTarget();
        KeyFrameAnimation<float> made = Convert(target.Number, "(float)Time * 10 + 0 / (2 - (int)Time)", seconds: 2);

        Assert.That(FindWorst(target.Number, made, 2, value => value), Is.LessThanOrEqualTo(0.2));
    }

    [Test]
    public void A_value_that_jumps_holds_until_then()
    {
        var target = new ExpressionKeyFramesTarget();
        KeyFrameAnimation<float> made = Convert(target.Number, "(float)Floor(Time * 2) * 50", seconds: 2);
        KeyFrameAnimation<int> counted = Convert(target.Count, "(int)Time", seconds: 3);

        Assert.Multiple(() =>
        {
            // The jump at the end is one that nothing is shown after.
            Assert.That(Frames(made), Is.EqualTo(new[] { 0, 15, 30, 45 }));
            Assert.That(made.KeyFrames.Skip(1).Select(key => key.Easing.Value), Is.All.TypeOf<HoldEasing>());
            Assert.That(FindWorst(target.Number, made, 2, value => value), Is.Zero);
            Assert.That(Frames(counted), Is.EqualTo(new[] { 0, 30, 60 }));
        });
    }

    [Test]
    public void A_value_that_stands_still_has_one_keyframe()
        => Assert.That(Convert(new ExpressionKeyFramesTarget().Number, "42f", seconds: 5).KeyFrames.Cast<KeyFrame<float>>().Single().Value.Value, Is.EqualTo(42));

    [Test]
    public void A_color_stays_within_two_shades()
    {
        var target = new ExpressionKeyFramesTarget();
        KeyFrameAnimation<Color> made = Convert(
            target.Color, "Color.FromArgb((byte)(200 + Sin(Time) * 50), (byte)(127 + 127 * Sin(Time * 2)), 0, (byte)(Time * 40))", seconds: 5);

        Assert.Multiple(() =>
        {
            foreach (Func<Color, double> read in new Func<Color, double>[] { c => c.A, c => c.R, c => c.G, c => c.B })
                Assert.That(FindWorst(target.Color, made, 5, read), Is.LessThanOrEqualTo(3));
            Assert.That(made.KeyFrames, Has.Count.LessThan(60));
        });
    }

    // What lies between two values depends on the type: nothing, the earlier one up to the last moment, or numbers.
    [Test]
    public void Every_kind_of_value_shows_what_the_expression_makes()
    {
        var target = new ExpressionKeyFramesTarget();
        Assert.Multiple(() =>
        {
            AssertSame(target.Flag, "Time % 2 > 1", value => value ? 1 : 0, 0);
            AssertSame(target.Mode, "Time < 1 ? BlendMode.Multiply : Time < 2 ? BlendMode.Screen : BlendMode.Plus", value => (int)value, 0);
            AssertSame(target.Weight, "(FontWeight)(int)(400 + Sin(Time * 2) * 300)", value => (int)value, 3.5);
            AssertSame(target.Place, "new Point((float)Cos(Time * 2) * 200, (float)Sin(Time * 2) * 200)", value => value.X, 2.01);
            AssertSame(target.Pixels, "new PixelPoint((int)(Sin(Time * 2) * 500), 7)", value => value.X, 3);
            AssertSame(target.Shape, "Matrix.CreateTranslation((float)Sin(Time * 2) * 100, 0)", value => value.M31, 1.01);
            AssertSame(target.Anchor,
                "Time < 1 ? new RelativePoint((float)Time, 0, RelativeUnit.Relative) : new RelativePoint((float)Time * 100, 0, RelativeUnit.Absolute)",
                value => value.Point.X + (value.Unit == RelativeUnit.Absolute ? 1000 : 0), 1.01);
            // What jumps on the last frame before another unit is still seen.
            AssertSame(target.Anchor,
                "Time < 0.95 ? new RelativePoint(0, 0, RelativeUnit.Relative) : Time < 1 ? new RelativePoint(9, 0, RelativeUnit.Relative) : new RelativePoint(0, 0, RelativeUnit.Absolute)",
                value => value.Point.X + (value.Unit == RelativeUnit.Absolute ? 1000 : 0), 0);
        });

        static void AssertSame<T>(IExpressionProperty<T> property, string expression, Func<T, double> read, double tolerance)
            => Assert.That(FindWorst(property, Convert(property, expression, seconds: 5), 5, read), Is.LessThanOrEqualTo(tolerance), property.Name);
    }

    [Test]
    public void A_loop_repeats_its_keyframes_as_they_were_set()
    {
        var target = new ExpressionKeyFramesTarget();
        var keys = new KeyFrameAnimation<float>();
        keys.KeyFrames.Add(Key(0, 10, new SplineEasing()));
        keys.KeyFrames.Add(Key(0.5, 60, new BounceEaseOut()));
        keys.KeyFrames.Add(Key(1, 10, new SplineEasing(0.4f, 0, 0.2f, 1)));
        target.Number.SetKeyFrameAnimation(keys);

        KeyFrameAnimation<float> cycle = Convert(target.Number, "LoopOut(LoopMode.Cycle)", seconds: 2);
        Assert.Multiple(() =>
        {
            Assert.That(Frames(cycle), Is.EqualTo(new[] { 0, 15, 30, 45, 60 }));
            Assert.That(cycle.KeyFrames[1].Easing.Value, Is.TypeOf<BounceEaseOut>());
            Assert.That(cycle.KeyFrames[3].Easing.Value, Is.TypeOf<BounceEaseOut>());
            Assert.That(cycle.KeyFrames[4].Easing.Value.ValuesEqual(keys.KeyFrames[2].Easing.Value), Is.True);
        });

        // There and back: the way back ends as the way there began.
        KeyFrameAnimation<float> back = Convert(target.Number, "LoopOut(LoopMode.PingPong)", seconds: 2);
        Assert.That(back.KeyFrames.First(key => key.KeyTime.Value == MediaTime.FromSeconds(1.5)).Easing.Value
            .ValuesEqual(new SplineEasing(0.8f, 0, 0.6f, 1)), Is.True);
        Assert.That(FindWorst(target.Number, back, 2, value => value), Is.LessThanOrEqualTo(0.3));
    }

    [Test]
    public void The_properties_of_one_row_keep_the_same_times_and_easings()
    {
        var move = new TranslateTransform();
        Assert.That(ComponentExpression<Point, float>.TryParse(
            "new Point((float)Time * 100, (float)Sin(Time * 4) * 50)", out IExpression<float>[]? parts, out _), Is.True);
        move.X.Expression = parts![0];
        move.Y.Expression = parts[1];

        KeyFrameAnimation<float>[] made = Make([move.X, move.Y], 2, out _)!;

        Assert.Multiple(() =>
        {
            Assert.That(Frames(made[0]), Is.EqualTo(Frames(made[1])));
            Assert.That(made[0].KeyFrames.Zip(made[1].KeyFrames, (x, y) => x.Easing.Value.ValuesEqual(y.Easing.Value)), Is.All.True);
            Assert.That(FindWorst(move.X, made[0], 2, value => value), Is.LessThanOrEqualTo(1.01));
            Assert.That(FindWorst(move.Y, made[1], 2, value => value), Is.LessThanOrEqualTo(1.01));
        });
    }

    [TestCase("1 / (1 - (int)Time)")]
    [TestCase("(float)Sqrt(1 - Time)")]
    public void An_expression_without_a_value_at_some_time_says_why(string expression)
    {
        var target = new ExpressionKeyFramesTarget();
        target.Number.Expression = new StringExpression<float>(expression);

        Assert.That(Make([target.Number], 3, out string? error), Is.Null);
        Assert.That(error, Is.Not.Empty);
    }

    // At twice the speed the controller plays ten seconds of the shape's clock in the five that the element lasts.
    [Test]
    public void All_that_a_time_controller_plays_gets_keyframes()
    {
        var shape = new RectShape();
        var controller = new DrawableTimeController { Speed = { Value = 200 } };
        var element = new Element { Start = { Value = MediaTime.FromSeconds(1) }, Length = { Value = MediaTime.FromSeconds(5) } };
        element.Objects.Add(shape);
        element.Objects.Add(controller);

        TimeRange played = ExpressionKeyFrames.FindPlayedRange(shape.Width, element, element.Range, s_rate);

        Assert.That(played, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(10))));
        (controller.Speed.Value, controller.Speed.Expression) = (100, new StringExpression<float>("200f"));
        Assert.That(ExpressionKeyFrames.FindPlayedRange(shape.Width, element, element.Range, s_rate), Is.EqualTo(played));
        // Keyframes of the speed itself would be added up, which is not what its expression plays.
        Assert.That(ExpressionKeyFrames.CanMake(controller.Speed), Is.False);
        element.Objects.Remove(controller);
        Assert.That(ExpressionKeyFrames.FindPlayedRange(shape.Width, element, element.Range, s_rate), Is.EqualTo(element.Range));
    }

    private static KeyFrame<float> Key(double seconds, float value, Easing easing)
        => new() { KeyTime = { Value = MediaTime.FromSeconds(seconds) }, Value = { Value = value }, Easing = { Value = easing } };

    private static int[] Frames(IKeyFrameAnimation animation)
        => [.. animation.KeyFrames.Select(key => (int)key.KeyTime.Value.ToFrame(s_rate, MidpointRounding.ToEven))];

    private static KeyFrameAnimation<T> Convert<T>(IExpressionProperty<T> property, string expression, double seconds)
    {
        property.Expression = new StringExpression<T>(expression);
        KeyFrameAnimation<T>[]? made = Make([property], seconds, out string? error);
        Assert.That(error, Is.Null);
        return made!.Single();
    }

    private static KeyFrameAnimation<T>[]? Make<T>(IExpressionProperty<T>[] properties, double seconds, out string? error)
    {
        MediaTime start = (properties[0].GetOwnerObject() as EngineObject)!.Start;
        return ExpressionKeyFrames.Make(
            [.. properties.Cast<AnimatableProperty<T>>()], new TimeRange(start, MediaTime.FromSeconds(seconds)), s_rate, null, out error);
    }

    // The most that the keyframes are off on a frame that is shown.
    private static double FindWorst<T>(IExpressionProperty<T> property, KeyFrameAnimation<T> made, double seconds, Func<T, double> read)
    {
        MediaTime start = (property.GetOwnerObject() as EngineObject)!.Start;
        return Enumerable.Range(0, (int)(seconds * 30)).Max(frame =>
        {
            MediaTime time = MediaTime.FromFrames(frame, s_rate);
            return Math.Abs(read(made.Interpolate(time)!) - read(property.Evaluate(new EvaluationContext(start + time))));
        });
    }
}

public sealed partial class ExpressionKeyFramesTarget : EngineObject
{
    public ExpressionKeyFramesTarget() => ScanProperties<ExpressionKeyFramesTarget>();

    public IExpressionProperty<float> Number { get; } = Property.CreateAnimatable(0f);
    public IExpressionProperty<int> Count { get; } = Property.CreateAnimatable(0);
    public IExpressionProperty<bool> Flag { get; } = Property.CreateAnimatable(false);
    public IExpressionProperty<BlendMode> Mode { get; } = Property.CreateAnimatable(BlendMode.SrcOver);
    public IExpressionProperty<FontWeight> Weight { get; } = Property.CreateAnimatable(FontWeight.Regular);
    public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable(Colors.Black);
    public IExpressionProperty<Point> Place { get; } = Property.CreateAnimatable<Point>();
    public IExpressionProperty<PixelPoint> Pixels { get; } = Property.CreateAnimatable<PixelPoint>();
    public IExpressionProperty<Matrix> Shape { get; } = Property.CreateAnimatable(Matrix.Identity);
    public IExpressionProperty<RelativePoint> Anchor { get; } = Property.CreateAnimatable(RelativePoint.Center);
}
