using System.Reactive;
using Beutl.Animation;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.GraphEditorTab.ViewModels;

// What a loop makes of the keyframes before and after them.
public sealed partial class GraphEditorViewModel
{
    private IReadOnlyList<IProperty>? _loopedProperties;
    private readonly Dictionary<IProperty, Func<MediaTime, object?>> _loopReaders = new(ReferenceEqualityComparer.Instance);
    private ReadOnlyReactivePropertySlim<bool>? _loopsBefore;

    // The property whose keyframes these are, or those that a row joins, in the order of the channels.
    private IReadOnlyList<IProperty> LoopedProperties => _loopedProperties ??= FindLoopedProperties();

    // What has the expression that repeats the keyframes: for a separated component without one, the value that it is part of.
    private IReadOnlyList<IProperty> RepeatedProperties
        => LoopedProperties is [IExpressionProperty { HasExpression: false } component]
           && ComponentAnimations.GetSeparatedProperty(component) is { } whole
            ? [whole]
            : LoopedProperties;

    // Whether a loop goes on before the first keyframe, whose value is not held there then.
    internal IReadOnlyReactiveProperty<bool> LoopsBefore => _loopsBefore ??= ObserveLoop()
        .Select(_ => FindLoopedTimes() is not null && KeyFrameLoop.Find(RepeatedProperties[0])?.Side is LoopSide.Before or LoopSide.Both)
        .ToReadOnlyReactivePropertySlim()
        .DisposeWith(_disposables);

    // One value after each change of the keyframes or of the expression over them.
    internal IObservable<Unit> ObserveLoop()
        => LoopedProperties.Count == 0
            ? Observable.ReturnThenNever(Unit.Default)
            : LoopCurve.Observe(
                [.. LoopedProperties, .. LoopedProperties.Select(ComponentAnimations.GetSeparatedProperty).OfType<IProperty>()]);

    // The keyframe times on the scene's clock while a loop repeats them, or null. A loop over more than these keyframes
    // holds the first and the last of them until it goes on.
    internal MediaTime[]? FindLoopedTimes()
        => RepeatedProperties is [var first, ..] repeated && KeyFrameLoop.Find(first) is not null
           && LoopCurve.FindKeyTimes(repeated).Length > 1
           && LoopCurve.FindOwnKeyTimes(LoopedProperties) is { Length: > 0 } times
            ? times
            : null;

    // What the loop makes of a channel at a time on the scene's clock, as the channel plots it.
    internal double ReadLoop(GraphEditorViewViewModel channel, MediaTime time)
    {
        IReadOnlyList<IProperty> repeated = RepeatedProperties;
        if (repeated.Count == 1)
        {
            object? value = Read(repeated[0], time);
            return channel.ConvertToDouble(
                ReferenceEquals(repeated[0], LoopedProperties[0]) ? value : ComponentAnimations.GetComponentValue(LoopedProperties[0], value));
        }

        // Properties that a row joins are its channels.
        int index = Array.IndexOf(Views, channel);
        return index >= 0 && index < repeated.Count
            ? Convert.ToDouble(Read(repeated[index], time), CultureInfo.InvariantCulture)
            : double.NaN;
    }

    private object? Read(IProperty property, MediaTime time)
    {
        if (!_loopReaders.TryGetValue(property, out Func<MediaTime, object?>? read))
            _loopReaders.Add(property, read = LoopCurve.CreateReader(property));
        return read(time);
    }

    private IReadOnlyList<IProperty> FindLoopedProperties()
    {
        IReadOnlyList<IProperty> properties = Animation.HierarchicalParent switch
        {
            // A separated component has an expression of its own.
            IComponentAnimation separated => separated.Components,
            EngineObject owner => owner.Properties,
            _ => [],
        };
        if (properties.FirstOrDefault(property => ReferenceEquals(property.GetKeyFrameAnimation(), Animation)) is { } own)
            return [own];

        return properties
            .Select(PropertyPair.Find)
            .FirstOrDefault(pair => pair is not null && ReferenceEquals(pair.Animation, Animation))
            ?.Properties ?? [];
    }
}
