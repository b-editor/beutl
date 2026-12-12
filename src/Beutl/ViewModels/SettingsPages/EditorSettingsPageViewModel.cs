using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class EditorSettingsPageViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];

    public EditorSettingsPageViewModel(GlobalConfiguration configuration)
    {
        EditorConfig config = configuration.EditorConfig;
        AutoAdjustSceneDuration = SettingBinding.Bind(config.AutoAdjustSceneDuration, _disposables);
        SwapTimelineScrollDirection = SettingBinding.Bind(config.SwapTimelineScrollDirection, _disposables);
        SeekOnTimelineClick = SettingBinding.Bind(config.SeekOnTimelineClick, _disposables);
        ClampResizeToOriginalLength = SettingBinding.Bind(config.ClampResizeToOriginalLength, _disposables);
        ShowTimelineThumbnailsByDefault = SettingBinding.Bind(config.ShowTimelineThumbnailsByDefault, _disposables);
        EnablePointerLockInProperty = SettingBinding.Bind(config.EnablePointerLockInProperty, _disposables);
        AutoUnloadIdleProject = SettingBinding.Bind(config.AutoUnloadIdleProject, _disposables);
        IdleUnloadTimeoutMinutes = SettingBinding.Bind(
            config.IdleUnloadTimeoutMinutes, v => v, v => Math.Max(1, v), _disposables, showHeld: true);

        TimelineLayerSize = SettingBinding.Bind(
            config.TimelineLayerSize.GetObservable().Select(EditorConfig.GetTimelineLayerSizeIndex),
            config.SetTimelineLayerSizeFromIndex,
            _disposables);

        TimelineAutoScrollMode = SettingBinding.Bind(
            config.TimelineAutoScrollMode, v => (int)v, index => (TimelineAutoScrollMode)index, _disposables);

        TimeDisplayFormat = SettingBinding.Bind(
            config.TimeDisplayFormat.GetObservable().Select(v => (int)v),
            index =>
            {
                // The -1 of a transient no-selection is no format.
                if (Enum.IsDefined((TimeDisplayFormat)index))
                    config.TimeDisplayFormat.Value = (TimeDisplayFormat)index;
            },
            _disposables);
    }

    public ReactiveProperty<bool> AutoAdjustSceneDuration { get; }

    public ReactiveProperty<bool> SwapTimelineScrollDirection { get; }

    public ReactiveProperty<bool> SeekOnTimelineClick { get; }

    public ReactiveProperty<int> TimelineAutoScrollMode { get; }

    public ReactiveProperty<int> TimeDisplayFormat { get; }

    public ReactiveProperty<bool> ClampResizeToOriginalLength { get; }

    public ReactiveProperty<bool> ShowTimelineThumbnailsByDefault { get; }

    public ReactiveProperty<int> TimelineLayerSize { get; }

    public ReactiveProperty<bool> EnablePointerLockInProperty { get; }

    public ReactiveProperty<bool> AutoUnloadIdleProject { get; }

    public ReactiveProperty<int> IdleUnloadTimeoutMinutes { get; }

    public void Dispose() => _disposables.Dispose();
}
