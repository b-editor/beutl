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
    private Func<MediaTime, object?>[]? _loopReaders;
    private ReadOnlyReactivePropertySlim<bool>? _loopsBefore;

    // The property whose keyframes these are, or those that a row joins, in the order of the channels.
    private IReadOnlyList<IProperty> LoopedProperties => _loopedProperties ??= FindLoopedProperties();

    // Whether a loop goes on before the first keyframe, whose value is not held there then.
    internal IReadOnlyReactiveProperty<bool> LoopsBefore => _loopsBefore ??= ObserveLoop()
        .Select(_ => FindLoopedTimes() is not null && KeyFrameLoop.Find(LoopedProperties[0])?.Side is LoopSide.Before or LoopSide.Both)
        .ToReadOnlyReactivePropertySlim()
        .DisposeWith(_disposables);

    // One value after each change of the keyframes or of the expression over them.
    internal IObservable<Unit> ObserveLoop()
        => LoopedProperties.Count == 0
            ? Observable.ReturnThenNever(Unit.Default)
            : LoopedProperties.Select(AnimationOperations.ObserveChanges).CombineLatest(_ => Unit.Default);

    // The keyframe times on the scene's clock while a loop repeats them, or null.
    internal MediaTime[]? FindLoopedTimes()
        => LoopedProperties is [var first, ..] && KeyFrameLoop.Find(first) is not null
           && LoopCurve.FindKeyTimes(LoopedProperties) is { Length: > 1 } times
            ? times
            : null;

    // What the loop makes of a channel at a time on the scene's clock, as the channel plots it.
    internal double ReadLoop(GraphEditorViewViewModel channel, MediaTime time)
    {
        _loopReaders ??= [.. LoopedProperties.Select(LoopCurve.CreateReader)];
        if (_loopReaders.Length == 1) return channel.ConvertToDouble(_loopReaders[0](time));

        // Properties that a row joins are its channels.
        int index = Array.IndexOf(Views, channel);
        return index >= 0 && index < _loopReaders.Length
            ? Convert.ToDouble(_loopReaders[index](time), CultureInfo.InvariantCulture)
            : double.NaN;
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
