using Beutl.Configuration;
using Beutl.Controls.Navigation;
using Beutl.Editor.Components.Helpers;
using Beutl.Graphics.Backend;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class PerformanceSettingsPageViewModel : PageContext, IDisposable
{
    private readonly CompositeDisposable _disposables = [];

    private readonly GlobalConfiguration _configuration;
    private readonly DecoderRegistry? _decoders;
    private DecoderPriorityPageViewModel? _decoderPriority;

    // video and decoders are null for another environment's settings, as both are about this PC.
    public PerformanceSettingsPageViewModel(
        GlobalConfiguration configuration, INotificationService? notifications = null,
        VideoSettingsViewModel? video = null, DecoderRegistry? decoders = null)
    {
        _configuration = configuration;
        _decoders = decoders;
        Video = video?.DisposeWith(_disposables);
        NavigateToDecoderPriority = new AsyncReactiveCommand()
            .WithSubscribe(async () =>
            {
                INavigationProvider nav = await GetNavigation();
                await nav.NavigateAsync(x => x is not null, () => DecoderPriority);
            })
            .DisposeWith(_disposables);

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

    public VideoSettingsViewModel? Video { get; }

    public DecoderPriorityPageViewModel DecoderPriority => _decoderPriority ??= new(_configuration.ExtensionConfig, _decoders!);

    public AsyncReactiveCommand NavigateToDecoderPriority { get; }

    public ReactiveProperty<bool> RendersSkippedParts { get; }

    public ReactiveProperty<bool> IsFrameCacheEnabled { get; }

    public ReactiveProperty<double> FrameCacheMaxSize { get; }

    public ReactiveProperty<double> FrameStorageMaxSize { get; }

    public ReactiveProperty<string> FrameStoragePath { get; }

    public ReactiveProperty<int> FrameCacheScale { get; }

    public ReactiveProperty<int> FrameCacheColorType { get; }

    public ReactiveProperty<bool> IsNodeCacheEnabled { get; }

    public ReactiveProperty<string> ProxyStoreRootPath { get; }

    public ReactiveProperty<double> ProxyStoreMaxTotalGiB { get; }

    public ReactiveProperty<ProxyPreset> ProxyDefaultPreset { get; }

    public IReadOnlyList<ProxyPreset> ProxyPresetOptions { get; } = Enum.GetValues<ProxyPreset>();

    public IReadOnlyList<GpuItem> AvailableGpus { get; }

    public ReactiveProperty<int> SelectedGpuIndex { get; }

    public GivenCloudFilesViewModel GivenCloudFiles { get; }

    public void Dispose()
    {
        _decoderPriority?.Dispose();
        _disposables.Dispose();
    }
}

public record GpuItem(string? Name, string DisplayName);
