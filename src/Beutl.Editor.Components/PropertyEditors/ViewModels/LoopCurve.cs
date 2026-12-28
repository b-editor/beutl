using System.Reactive;
using System.Reflection;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Color = Avalonia.Media.Color;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// One number of a value that a loop moves, over the time that LoopCurve shows. The color is null when it is the only one.
internal sealed record LoopCurveLine(Color? Color, double[] Values);

// How a loop moves a value: before its keyframes, between them, and after them. Times go from 0 at the start of what is
// shown to 1 at its end. First and Last stay within that, where the element has been trimmed to less than its keyframes.
internal sealed record LoopCurve(
    TimeRange Range, double First, double Last, IReadOnlyList<double> Keys, IReadOnlyList<double> Repeats,
    IReadOnlyList<LoopCurveLine> Lines)
{
    // How many times the stretch between the keyframes is shown on each side of them, so that a long element does not
    // turn the curve into a comb.
    private const int ShownCycles = 4;
    private const int Samples = 600;

    private static readonly MethodInfo s_createReader =
        typeof(LoopCurve).GetMethod(nameof(CreateReaderCore), BindingFlags.Static | BindingFlags.NonPublic)!;

    // One value now and one after each change that a loop of the properties can show. Their row can get an expression that
    // repeats the keyframes of all of it at any time.
    public static IObservable<Unit> Observe(IEnumerable<IProperty> properties)
        => properties
            .SelectMany(property => FindRow(property) ?? [property])
            .Distinct()
            .Select(AnimationOperations.ObserveChanges)
            .CombineLatest(_ => Unit.Default);

    // The times on the scene's clock, in order, at which a loop of the properties finds a keyframe.
    public static MediaTime[] FindKeyTimes(IEnumerable<IProperty> properties)
        => FindOwnKeyTimes(properties.SelectMany(FindLoopedTogether).Distinct());

    // Without those of the others in the row.
    public static MediaTime[] FindOwnKeyTimes(IEnumerable<IProperty> properties)
        => [.. properties
            .SelectMany(FindAnimations)
            .SelectMany(animation => animation.KeyFrames.Select(key => AnimationOperations.GetTimeOrigin(animation) + key.KeyTime.Value))
            .Distinct()
            .Order()];

    public static LoopCurve? Create(IReadOnlyList<IProperty> properties, KeyFrameLoop? loop, TimeRange available)
    {
        MediaTime[] times = FindKeyTimes(properties);
        if (times.Length < 2) return null;

        long span = (times[^1] - times[0]).Flicks * ShownCycles;
        MediaTime start = new(Math.Max(available.Start.Flicks, times[0].Flicks - span));
        MediaTime end = new(Math.Min(available.End.Flicks, times[^1].Flicks + span));
        if (end <= start)
        {
            // The element lies further away. What is nearest to the keyframes is shown of it.
            bool isAfter = available.Start >= times[^1];
            start = isAfter ? available.Start : new MediaTime(Math.Max(available.Start.Flicks, available.End.Flicks - span));
            end = isAfter ? new MediaTime(Math.Min(available.End.Flicks, available.Start.Flicks + span)) : available.End;
            if (end <= start) return null;
        }

        var range = TimeRange.FromRange(start, end);
        return new LoopCurve(
            range,
            Math.Clamp(Position(range, times[0]), 0, 1),
            Math.Clamp(Position(range, times[^1]), 0, 1),
            [.. times.Select(time => Position(range, time))],
            [.. (loop?.Repeat(times, range) ?? []).Select(time => Position(range, time))],
            ReadLines(properties, range));
    }

    public double Position(MediaTime time) => Position(Range, time);

    public MediaTime TimeAt(double position)
        => Range.Start + new MediaTime((long)(Math.Clamp(position, 0, 1) * Range.Duration.Flicks));

    private static double Position(TimeRange range, MediaTime time)
        => (time - range.Start).Flicks / (double)range.Duration.Flicks;

    // An expression that a row shares between its properties repeats the keyframes of all of them.
    private static IEnumerable<IProperty> FindLoopedTogether(IProperty property)
        => property is IExpressionProperty { Expression: IComponentExpression } && FindRow(property) is { } row ? row : [property];

    private static IEnumerable<IProperty>? FindRow(IProperty property)
        => property.GetOwnerObject() is { } owner ? CombinedEditorAttribute.FindMembers(owner, property) : null;

    private static IEnumerable<IKeyFrameAnimation> FindAnimations(IProperty property)
        => property.GetPropertyAnimation() switch
        {
            IKeyFrameAnimation animation => [animation],
            IComponentAnimation components => components.Components.SelectMany(FindAnimations),
            _ => [],
        };

    private static LoopCurveLine[] ReadLines(IReadOnlyList<IProperty> properties, TimeRange range)
    {
        var lines = new List<LoopCurveLine>();
        foreach (IProperty property in properties)
        {
            if (FindAnimations(property).FirstOrDefault() is not { } animation
                || GraphEditorViewViewModelFactory.GetFactory(animation) is not { ChannelReaders: { } readers } factory
                || animation.ValueType != property.ValueType)
            {
                continue;
            }

            Func<MediaTime, object?> read = CreateReader(property);
            var values = new double[readers.Count][];
            for (int channel = 0; channel < values.Length; channel++)
                values[channel] = new double[Samples + 1];

            for (int i = 0; i <= Samples; i++)
            {
                object? value = read(range.Start + new MediaTime((long)(range.Duration.Flicks * (i / (double)Samples))));
                for (int channel = 0; channel < values.Length; channel++)
                    values[channel][i] = readers[channel](value);
            }

            for (int channel = 0; channel < values.Length; channel++)
            {
                string? name = properties.Count > 1 ? "XYZW".Substring(lines.Count, 1)
                    : readers.Count > 1 ? factory.ChannelNames[channel]
                    : null;
                lines.Add(new LoopCurveLine(
                    name is null ? null : GraphEditorViewViewModel.GetChannelColor(name), values[channel]));
            }
        }

        return [.. lines];
    }

    // Reads what the property's keyframes and its expression make at a time on the scene's clock.
    internal static Func<MediaTime, object?> CreateReader(IProperty property)
        => (Func<MediaTime, object?>)s_createReader.MakeGenericMethod(property.ValueType).Invoke(null, [property])!;

    private static Func<MediaTime, object?> CreateReaderCore<T>(IProperty property)
        => time => ((IExpressionProperty<T>)property).Evaluate(new EvaluationContext(time));
}
