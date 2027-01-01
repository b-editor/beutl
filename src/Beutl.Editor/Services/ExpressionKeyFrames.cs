using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio.Effects;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// Makes the keyframes that move a property as its expression does, so that they can take its place.
internal static class ExpressionKeyFrames
{
    // A time controller can play far more of a clip's clock than the clip is long. This much of it gets keyframes.
    private const int MostLengths = 20;

    // Whether property has an expression of its own that keyframes can stand for. A link has its value from elsewhere, which it
    // is there to follow, and an object cannot be the value of several keyframes.
    public static bool CanMake(IProperty property)
        => property is IExpressionProperty { IsAnimatable: true, IsReference: false, HasExpression: true }
           && !property.ValueType.IsAssignableTo(typeof(ICoreObject))
           && !IsPlaybackSpeed(property)
           && !PropertyLinks.IsLinked(property)
           && SceneInputOperations.FindFollowed([property]) is null;

    // Keyframes of these are added up from the start on, while an expression gives the speed of all the time before it. Neither
    // plays what the other does.
    private static bool IsPlaybackSpeed(IProperty property) => property.GetOwnerObject() switch
    {
        ITimeMappedSource source => ReferenceEquals(source.Speed, property),
        DrawableTimeController controller => ReferenceEquals(controller.Speed, property),
        TimeStretchEffect effect => ReferenceEquals(effect.Speed, property),
        _ => false
    };

    // The keyframes of each of properties over range, a time on the scene's clock. They have the same times and easings, so
    // that a row can stand for the properties. Null when the expression makes no value at some time of it, which error then
    // says. This can run on any thread, as the expression does while a frame is rendered.
    public static KeyFrameAnimation<T>[]? Make<T>(
        IReadOnlyList<AnimatableProperty<T>> properties, TimeRange range, Rational frameRate, EngineObject? fallbackOwner,
        out string? error)
    {
        int last = (int)Math.Clamp(range.Duration.ToFrame(frameRate, MidpointRounding.ToEven), 0, int.MaxValue / 4);
        // Between two frames too: motion blur shows what is there, and it tells a jump from a quick movement.
        var halves = new Rational(frameRate.Numerator * 2, frameRate.Denominator);
        var times = new MediaTime[(Math.Max(last, 1) * 2) + 1];
        for (int i = 0; i < times.Length; i++)
            times[i] = range.Start + MediaTime.FromFrames(i, halves);

        var values = new T[properties.Count][];
        for (int i = 0; i < values.Length; i++)
        {
            if (properties[i].EvaluateExpression(times[..^1], out error) is not { } made) return null;
            // The end itself is not shown, so an expression that has no value there, as one that divides by what is left of the
            // element, goes on as it was.
            values[i] = [.. made, properties[i].EvaluateExpression(times[^1..], out _) is [var end] ? end : made[^1]];
        }

        if (!TryPlace(properties, values, range, frameRate, out List<KeyFrameFit.Key>? keys, out error)) return null;

        return [.. properties.Select((property, i) => Create(property, values[i], keys, range, frameRate, fallbackOwner))];
    }

    private static KeyFrameAnimation<T> Create<T>(
        AnimatableProperty<T> property, T[] values, List<KeyFrameFit.Key> keys, TimeRange range, Rational frameRate,
        EngineObject? fallbackOwner)
    {
        var animation = new KeyFrameAnimation<T>();
        // Keyframes that ran on the scene's clock keep to it, as an element that moves away from them expects.
        animation.UseGlobalClock.Value = property.GetKeyFrameAnimation()?.UseGlobalClock.Value == true;
        MediaTime origin = animation.UseGlobalClock.Value
            ? MediaTime.Zero
            : (property.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<EngineObject>(includeSelf: true)?.Start
                ?? fallbackOwner?.Start ?? MediaTime.Zero;
        foreach (KeyFrameFit.Key key in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<T>
            {
                Value = { Value = values[key.Frame * 2] },
                Easing = { Value = key.Easing.Copy() },
                KeyTime =
                {
                    Value = (range.Start + MediaTime.FromFrames(key.Frame, frameRate) - origin)
                        .RoundToFrame(frameRate, MidpointRounding.AwayFromZero)
                }
            });
        }

        return animation;
    }

    private static bool TryPlace<T>(
        IReadOnlyList<AnimatableProperty<T>> properties, T[][] values, TimeRange range, Rational frameRate,
        [NotNullWhen(true)] out List<KeyFrameFit.Key>? keys, out string? error)
    {
        error = null;
        int last = values[0].Length / 2;
        if (!AnimatorRegistry.HasAnimator(typeof(T)))
        {
            keys = PlaceBeforeChanges(values, last);
            return true;
        }

        if (ReadNumbers(properties[0], values, 0) is null)
        {
            keys = PlaceAtChanges(values, last);
            return true;
        }

        (int[] kept, Easing[] easings) = FindLoop(properties, range, frameRate);
        keys = [];
        // Values in two units have nothing between them, so each stretch in one unit is a movement of its own.
        for (int from = 0; from <= last;)
        {
            if (ReadNumbers(properties[0], values, from) is not { } numbers)
            {
                // Nothing leads to or from a value that is not there.
                keys = PlaceAtChanges(values, last);
                return true;
            }

            int to = from + (numbers[0].Length / 2);
            foreach (double[] number in numbers)
            {
                if (Array.FindIndex(number, value => !double.IsFinite(value)) is >= 0 and var at)
                {
                    keys = null;
                    error = $"The expression returned {values[0][(from * 2) + at]}, which is not a finite number.";
                    return false;
                }
            }

            foreach (KeyFrameFit.Key key in KeyFrameFit.Fit(
                         CreateCurves(properties[0], numbers), [.. kept.Select(frame => frame - from)], easings, isLastShown: to < last))
            {
                bool startsStretch = key.Frame == 0 && from > 0;
                keys.Add(new KeyFrameFit.Key(from + key.Frame, startsStretch ? new HoldEasing() : key.Easing));
            }

            from = to + 1;
        }

        return true;
    }

    // Without anything between two values, the one of the next keyframe rules all the way to it.
    private static List<KeyFrameFit.Key> PlaceBeforeChanges<T>(T[][] values, int last)
    {
        List<int> changes = FindChanges(values, last);
        List<KeyFrameFit.Key> keys = [.. changes.Select(frame => new KeyFrameFit.Key(frame - 1, new SplineEasing()))];
        // Nothing is shown at the end of the element, so what the value changes to there needs no keyframe.
        if (changes is not [.., var end] || end < last || keys.Count == 0)
            keys.Add(new KeyFrameFit.Key(changes.LastOrDefault(), new SplineEasing()));
        return keys;
    }

    private static List<KeyFrameFit.Key> PlaceAtChanges<T>(T[][] values, int last)
        =>
        [
            new KeyFrameFit.Key(0, new SplineEasing()),
            .. FindChanges(values, last).Where(frame => frame < last).Select(frame => new KeyFrameFit.Key(frame, new HoldEasing()))
        ];

    // The frames whose value is another one than that of the frame before.
    private static List<int> FindChanges<T>(T[][] values, int last)
        =>
        [
            .. Enumerable.Range(1, last)
                .Where(frame => values.Any(own => !EqualityComparer<T>.Default.Equals(own[frame * 2], own[(frame - 1) * 2])))
        ];

    // The numbers of the values from a frame on, one array for each number of each property, for as long as they are all in
    // one unit. Null for a type without numbers.
    private static double[][]? ReadNumbers<T>(AnimatableProperty<T> property, T[][] values, int from)
    {
        int first = from * 2;
        // Colors need to be counted from black; a value in a unit of its own is counted from the first of them.
        object origin = default(T) is { } zero && FindNumbers(property, zero, values[0][first]!) is not null ? zero : values[0][first]!;
        var made = new List<double>[values.Length][];
        int end = values[0].Length;
        for (int i = 0; i < values.Length; i++)
        {
            for (int sample = first; sample < end; sample++)
            {
                double[]? numbers = values[i][sample] is { } value ? FindNumbers(property, origin, value) : null;
                if (sample == first)
                {
                    if (numbers is null) return null;
                    made[i] = [.. numbers.Select(_ => new List<double>())];
                }
                else if (numbers?.Length != made[i].Length)
                {
                    end = sample;
                    break;
                }

                for (int number = 0; number < made[i].Length; number++)
                    made[i][number].Add(numbers![number]);
            }
        }

        // From a frame to a frame, with what lies between them.
        int count = end - first;
        if (count % 2 == 0) count--;
        return [.. made.SelectMany(numbers => numbers).Select(number => number.Take(count).ToArray())];
    }

    private static double[]? FindNumbers(IProperty property, object origin, object value)
        => (origin, value) switch
        {
            (FontWeight from, FontWeight to) => [(int)to - (int)from],
            (Matrix from, Matrix to) =>
            [
                to.M11 - from.M11, to.M12 - from.M12, to.M21 - from.M21, to.M22 - from.M22, to.M31 - from.M31, to.M32 - from.M32
            ],
            (Matrix3x2 from, Matrix3x2 to) => ReadRows(to - from),
            (Matrix4x4 from, Matrix4x4 to) => ReadRows(to - from),
            _ => ComponentAnimations.FindRise(property, origin, value)
        };

    private static double[] ReadRows(Matrix3x2 m) => [m.M11, m.M12, m.M21, m.M22, m.M31, m.M32];

    private static double[] ReadRows(Matrix4x4 m)
        => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

    private static KeyFrameFit.Curve[] CreateCurves(IProperty property, double[][] numbers)
    {
        if (FindColorNumber(property) is { } color)
        {
            // Two shades of 8 bits, which no one tells apart. Red, green and blue are blended in linear light.
            const double Shade = 2.0 / 255;
            return
            [
                .. numbers.Select((number, i) => new KeyFrameFit.Curve(
                    number, Shade, (color + i) % 4 == 3 ? null : value => Color.LinearToSrgb((float)value)))
            ];
        }

        double range = numbers.Max(number => number.Max() - number.Min());
        double tolerance = FindTolerance(property, range);
        return [.. numbers.Select(number => new KeyFrameFit.Curve(number, tolerance))];
    }

    // Which number of a color property holds: the first of all four, or its own when it is one that was separated.
    private static int? FindColorNumber(IProperty property)
        => property.ValueType == typeof(Color) ? 0
            : property.GetOwnerObject() is IComponentAnimation separated && separated.ValueType == typeof(Color)
                ? separated.Components.Index().First(component => ReferenceEquals(component.Item, property)).Index
                : null;

    // What no one sees of a movement over range: half a percent of it, but no more than this of its unit.
    private static double FindTolerance(IProperty property, double range)
    {
        double most = property.GetAttributes()?.OfType<UnitAttribute>().FirstOrDefault()?.Unit switch
        {
            PropertyUnit.Percent or PropertyUnit.Degrees => 0.5,
            PropertyUnit.Ratio or PropertyUnit.Seconds => 0.005,
            _ => 2
        };
        double tolerance = Math.Min(range * 0.005, most);
        // A whole number is off by up to a half before it is another one.
        return IsWhole(property.ValueType) ? Math.Max(tolerance, 0.5) : Math.Max(tolerance, 1e-6);
    }

    private static bool IsWhole(Type type)
        => type == typeof(PixelPoint) || type == typeof(PixelSize) || type == typeof(PixelRect) || type == typeof(FontWeight)
           || type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IBinaryInteger<>));

    // The frames that a loop has a keyframe on and the easings it repeats, so that its keyframes come out as they were set.
    private static (int[] Frames, Easing[] Easings) FindLoop(IReadOnlyList<IProperty> properties, TimeRange range, Rational frameRate)
    {
        if (KeyFrameLoop.Find(properties[0]) is not { } loop) return ([], []);

        // An expression that a row shares between its properties repeats the keyframes of all of them.
        IEnumerable<IProperty> looped = properties[0] is IExpressionProperty { Expression: IComponentExpression }
            && properties[0].GetOwnerObject() is { } owner
            && CombinedEditorAttribute.FindMembers(owner, properties[0]) is { } row
                ? row
                : properties;
        IKeyFrameAnimation[] animations = [.. looped.SelectMany(FindAnimations)];
        MediaTime[] times =
        [
            .. animations
                .SelectMany(animation => animation.KeyFrames.Select(key => animation.ToScene(key.KeyTime.Value)))
                .Distinct()
                .Order()
        ];
        if (times.Length < 2) return ([], []);

        var easings = new List<Easing>();
        foreach (Easing easing in animations.SelectMany(animation => animation.KeyFrames).Select(key => key.Easing.Value))
        {
            Add(easing);
            // On the way back a movement starts as it ended.
            if (loop.Mode == LoopMode.PingPong && easing is SplineEasing spline)
                Add(new SplineEasing(1 - spline.X2, 1 - spline.Y2, 1 - spline.X1, 1 - spline.Y1));
        }

        return (
            [
                .. times.Concat(loop.Repeat(times, range))
                    .Where(range.Contains)
                    .Select(time => (int)(time - range.Start).ToFrame(frameRate, MidpointRounding.AwayFromZero))
            ],
            [.. easings]);

        void Add(Easing easing)
        {
            if (!easings.Exists(easing.ValuesEqual)) easings.Add(easing);
        }
    }

    private static IEnumerable<IKeyFrameAnimation> FindAnimations(IProperty property)
        => property.GetPropertyAnimation() switch
        {
            IKeyFrameAnimation animation => [animation],
            IComponentAnimation components => components.Components.SelectMany(FindAnimations),
            _ => []
        };

    // The time on the clock of property's object that is played while element lasts: longer than range under a time
    // controller that speeds it up, and before it under one that begins earlier.
    public static TimeRange FindPlayedRange(IProperty property, Element? element, TimeRange range, Rational frameRate)
    {
        if (element is null || FindControllers(property, element) is not { Count: > 0 } links) return range;

        var mapping = new MediaTimeMapping(element, links[^1].Target, Property.CreateExpression(100f), links, 60);
        MediaTime first = MediaTime.Zero, end = range.Duration;
        long frames = range.Duration.ToFrame(frameRate, MidpointRounding.ToEven);
        for (long frame = 0; frame <= frames; frame++)
        {
            MediaTime local = MediaTime.FromFrames(frame, frameRate);
            MediaTime time = (mapping.AtMoment(local) ?? mapping).MapControllerTime(local)
                .RoundToFrame(frameRate, MidpointRounding.AwayFromZero);
            if (time < first) first = time;
            if (time > end) end = time;
        }

        long most = range.Duration.Flicks * MostLengths;
        first = new MediaTime(Math.Max(first.Flicks, -most));
        end = new MediaTime(Math.Min(end.Flicks, most));
        return TimeRange.FromRange(range.Start + first, range.Start + end);
    }

    // The time controllers that play the object of element that property belongs to, from the outermost one on.
    private static List<MediaTimeMapping.ControllerLink> FindControllers(IProperty property, Element element)
    {
        var links = new List<MediaTimeMapping.ControllerLink>();
        var above = new List<IHierarchical>();
        for (IHierarchical? parent = property.GetOwnerObject() as IHierarchical; parent is not null and not Element; parent = parent.HierarchicalParent)
        {
            if (parent is DrawableTimeController controller && above.LastOrDefault() is Drawable held)
                links.Insert(0, new MediaTimeMapping.ControllerLink(controller, held));
            above.Add(parent);
        }

        // Each object of the element works on what the ones before it put out, so ours can be within what a controller takes.
        var flow = new List<(EngineObject Object, bool HasOurs)>();
        foreach (EngineObject obj in element.Objects)
        {
            if (!obj.IsEnabled.Value) continue;

            bool hasOurs = above.Contains(obj);
            if (obj is DrawableTimeController controller)
            {
                int index = flow.FindIndex(item => item.Object is Drawable);
                if (index >= 0)
                {
                    if (flow[index].HasOurs)
                    {
                        links.Insert(0, new MediaTimeMapping.ControllerLink(controller, (Drawable)flow[index].Object));
                        hasOurs = true;
                    }

                    flow.RemoveAt(index);
                }
            }
            else if (obj is IFlowInputOperator)
            {
                hasOurs |= flow.Exists(item => item.HasOurs);
                flow.Clear();
            }

            flow.Add((obj, hasOurs));
        }

        return links;
    }
}
