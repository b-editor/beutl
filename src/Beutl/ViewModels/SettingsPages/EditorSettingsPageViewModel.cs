using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class SharedMediaFolderRowViewModel(string name, string location)
{
    public string Name { get; } = name;

    public string Location { get; } = location;

    public bool IsMissing { get; } = !Directory.Exists(location);
}

public sealed class EditorSettingsPageViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly EditorConfig _config;

    public EditorSettingsPageViewModel(GlobalConfiguration configuration)
    {
        EditorConfig config = configuration.EditorConfig;
        _config = config;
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

        TimeDisplayFormat = SettingBinding.BindIndex(config.TimeDisplayFormat, _disposables);

        config.SharedMediaFolders.CollectionChanged += OnSharedMediaFoldersChanged;
        RefreshSharedMediaFolders();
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

    public ObservableCollection<SharedMediaFolderRowViewModel> SharedMediaFolderRows { get; } = [];

    public string AddSharedMediaFolder(string folderPath)
        => SharedMediaFolderNaming.Add(_config.SharedMediaFolders, folderPath);

    public void SetSharedMediaFolderLocation(string name, string folderPath)
        => SharedMediaFolderNaming.SetLocation(_config.SharedMediaFolders, name, folderPath);

    public void RemoveSharedMediaFolder(string name)
        => _config.SharedMediaFolders.Remove(name);

    private void OnSharedMediaFoldersChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RefreshSharedMediaFolders();

    private void RefreshSharedMediaFolders()
    {
        SharedMediaFolderRows.Clear();
        foreach ((string name, string location) in _config.SharedMediaFolders)
            SharedMediaFolderRows.Add(new SharedMediaFolderRowViewModel(name, location));
    }

    public void Dispose()
    {
        _config.SharedMediaFolders.CollectionChanged -= OnSharedMediaFoldersChanged;
        _disposables.Dispose();
    }
}
