using Beutl.Animation;
using Beutl.Audio.Effects.Equalizer;
using Beutl.Composition;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.EqualizerProperties.ViewModels;

public sealed class EqualizerBandItemViewModel : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<EqualizerBandItemViewModel>();
    private readonly CompositeDisposable _disposables = [];

    // The keyframes the edit on the curve has added.
    private readonly AddedKeyFrames _addedKeyFrames = new();
    private readonly Element? _element;
    private readonly IServiceProvider? _services;

    public EqualizerBandItemViewModel(
        EqualizerBand band,
        IPropertyEditorFactory factory,
        Element? element,
        IServiceProvider? services
    )
    {
        Band = band;
        _element = element;
        _services = services;

        FrequencyAdapter = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)band.Frequency, band);
        GainAdapter = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)band.Gain, band);
        QAdapter = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)band.Q, band);
        FilterTypeAdapter = new EnginePropertyAdapter<BiQuadFilterType>(band.FilterType, band);

        FrequencyEditor = factory.CreateEditor(FrequencyAdapter);
        GainEditor = factory.CreateEditor(GainAdapter);
        QEditor = factory.CreateEditor(QAdapter);
        FilterTypeEditor = factory.CreateEditor(FilterTypeAdapter);

        // BiQuadFilter ignores gainDb for LowPass/HighPass/BandPass/Notch, so showing the gain
        // editor for those types would just produce misleading no-op history entries.
        IsGainVisible = band
            .FilterType.SubscribeCurrentValueChange()
            .Select(IsGainUsed)
            .ToReadOnlyReactivePropertySlim(IsGainUsed(band.FilterType.Value))!
            .AddTo(_disposables);
    }

    public EqualizerBand Band { get; }

    public ReadOnlyReactivePropertySlim<bool> IsGainVisible { get; }

    public AnimatablePropertyAdapter<float> FrequencyAdapter { get; }

    public AnimatablePropertyAdapter<float> GainAdapter { get; }

    public AnimatablePropertyAdapter<float> QAdapter { get; }

    public EnginePropertyAdapter<BiQuadFilterType> FilterTypeAdapter { get; }

    public IPropertyEditorContext? FrequencyEditor { get; }

    public IPropertyEditorContext? GainEditor { get; }

    public IPropertyEditorContext? QEditor { get; }

    public IPropertyEditorContext? FilterTypeEditor { get; }

    public void Dispose()
    {
        FrequencyEditor?.Dispose();
        GainEditor?.Dispose();
        QEditor?.Dispose();
        FilterTypeEditor?.Dispose();
        _disposables.Dispose();
    }

    public void Commit()
    {
        EndEdit();
        _services?.GetService<HistoryManager>()?.Commit(CommandNames.EditProperty);
    }

    // Takes out the keyframes that an edit on the curve added without changing the value there.
    public void EndEdit()
    {
        _addedKeyFrames.RemoveUnchanged();
        _addedKeyFrames.Clear();
    }

    public float GetEffectiveValue(IProperty<float> property, MediaTime globalTime)
    {
        if (FindKeyFrames(property) is { } animation)
            return AnimationOperations.GetEditingValue<float>(animation, globalTime, FindScene());
        if (property is IExpressionProperty<float> { HasExpression: true } expressionProperty)
            return expressionProperty.Evaluate(new CompositionContext(globalTime));
        return property.Value;
    }

    public void SetPropertyValue(IProperty<float> property, MediaTime globalTime, float value)
    {
        if (FindKeyFrames(property) is { } animation)
            AnimationOperations.SetEditingValue(animation, value, globalTime, _addedKeyFrames, s_logger, FindScene());
        else
            property.Value = value;
    }

    public bool CanEditProperty(IProperty<float> property) =>
        property is not IExpressionProperty { HasExpression: true }
        && (property.GetKeyFrameAnimation() is null || FindKeyFrames(property) is not null);

    // The keyframes of property, or null while it has none or an expression covers them.
    private static KeyFrameAnimation<float>? FindKeyFrames(IProperty<float> property) =>
        property is not IExpressionProperty { HasExpression: true }
        && property.GetKeyFrameAnimation() is { KeyFrames.Count: > 0 } animation
            ? animation
            : null;

    private Scene? FindScene() => _element?.FindHierarchicalParent<Scene>() ?? _services?.GetService<Scene>();

    internal static bool IsGainUsed(BiQuadFilterType type) =>
        type is BiQuadFilterType.Peak or BiQuadFilterType.LowShelf or BiQuadFilterType.HighShelf;
}
