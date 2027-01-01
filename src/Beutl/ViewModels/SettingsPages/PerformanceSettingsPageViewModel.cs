using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Graphics.Backend;
using Beutl.Media.Proxy;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class PerformanceSettingsPageViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];

    public PerformanceSettingsPageViewModel(GlobalConfiguration configuration, INotificationService? notifications = null)
    {
        GivenCloudFiles = new GivenCloudFilesViewModel(notifications).DisposeWith(_disposables);
        EditorConfig editorConfig = configuration.EditorConfig;
        ProxyStoreConfig proxyStore = configuration.ProxyStoreConfig;

        RendersSkippedParts = SettingBinding.Bind(editorConfig.RenderSkippedParts, _disposables);
        IsFrameCacheEnabled = SettingBinding.Bind(editorConfig.IsFrameCacheEnabled, _disposables);
        FrameCacheMaxSize = SettingBinding.Bind(editorConfig.FrameCacheMaxSize, _disposables);
        FrameStorageMaxSize = SettingBinding.Bind(editorConfig.FrameStorageMaxSize, _disposables);
        FrameStoragePath = SettingBinding.Bind(editorConfig.FrameStoragePath, _disposables);
        FrameCacheScale = SettingBinding.BindIndex(editorConfig.FrameCacheScale, _disposables);
        FrameCacheColorType = SettingBinding.BindIndex(editorConfig.FrameCacheColorType, _disposables);

        IsNodeCacheEnabled = SettingBinding.Bind(editorConfig.IsNodeCacheEnabled, _disposables);
        NodeCacheMaxPixels = SettingBinding.Bind(editorConfig.NodeCacheMaxPixels, _disposables);
        NodeCacheMinPixels = SettingBinding.Bind(editorConfig.NodeCacheMinPixels, _disposables);

        // A blank path is the default store.
        ProxyStoreRootPath = SettingBinding.Bind(
            proxyStore.StoreRootPath,
            static path => path ?? string.Empty,
            static path => string.IsNullOrWhiteSpace(path) ? ProxyStoreConfig.DefaultStoreRootPath : path,
            _disposables);

        // A size over the cap, typed while the setting is already at the cap, changes nothing. showHeld sets the box
        // back to the cap.
        ProxyStoreMaxTotalGiB = SettingBinding.Bind(
            proxyStore.MaxTotalBytes,
            static bytes => bytes / 1024d / 1024d / 1024d,
            static gib => ProxyStoreConfig.ClampTotalBytesFromGiB(gib),
            _disposables,
            showHeld: true);

        ProxyDefaultPreset = SettingBinding.Bind(
            proxyStore.DefaultPreset,
            static value => ProxyPresetDefinitions.FromConfigValue(value),
            static preset => (int)preset,
            _disposables);

        GraphicsConfig graphicsConfig = configuration.GraphicsConfig;
        var availableGpus = GraphicsContextFactory.GetAvailableDevices();

        var gpuItems = new List<GpuItem> { new(null, SettingsStrings.SelectedGpu_Auto) };
        gpuItems.AddRange(availableGpus.Select(g => new GpuItem(g.Name, g.Name)));
        AvailableGpus = gpuItems;

        string? savedGpuName = graphicsConfig.SelectedGpuName.Value;
        int selectedIndex = 0;
        if (!string.IsNullOrEmpty(savedGpuName))
        {
            int index = gpuItems.FindIndex(g => g.Name == savedGpuName);
            if (index >= 0)
            {
                selectedIndex = index;
            }
        }

        SelectedGpuIndex = new ReactiveProperty<int>(selectedIndex).DisposeWith(_disposables);
        SelectedGpuIndex.Subscribe(index =>
        {
            if (index >= 0 && index < AvailableGpus.Count)
            {
                graphicsConfig.SelectedGpuName.Value = AvailableGpus[index].Name;
            }
        }).DisposeWith(_disposables);
    }

    public ReactiveProperty<bool> RendersSkippedParts { get; }

    public ReactiveProperty<bool> IsFrameCacheEnabled { get; }

    public ReactiveProperty<double> FrameCacheMaxSize { get; }

    public ReactiveProperty<double> FrameStorageMaxSize { get; }

    public ReactiveProperty<string> FrameStoragePath { get; }

    public ReactiveProperty<int> FrameCacheScale { get; }

    public ReactiveProperty<int> FrameCacheColorType { get; }

    public ReactiveProperty<bool> IsNodeCacheEnabled { get; }

    public ReactiveProperty<int> NodeCacheMaxPixels { get; }

    public ReactiveProperty<int> NodeCacheMinPixels { get; }

    public ReactiveProperty<string> ProxyStoreRootPath { get; }

    public ReactiveProperty<double> ProxyStoreMaxTotalGiB { get; }

    public ReactiveProperty<ProxyPreset> ProxyDefaultPreset { get; }

    public IReadOnlyList<ProxyPreset> ProxyPresetOptions { get; } = Enum.GetValues<ProxyPreset>();

    public IReadOnlyList<GpuItem> AvailableGpus { get; }

    public ReactiveProperty<int> SelectedGpuIndex { get; }

    public GivenCloudFilesViewModel GivenCloudFiles { get; }

    public void Dispose() => _disposables.Dispose();
}

public record GpuItem(string? Name, string DisplayName);
