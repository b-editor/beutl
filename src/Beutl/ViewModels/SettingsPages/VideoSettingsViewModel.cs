using System.Globalization;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Graphics.Backend;
using Beutl.RuntimeComponents;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

// How FFmpeg reads and writes video on this PC. It has no settings to show until its libraries are installed.
public sealed class VideoSettingsViewModel : IDisposable
{
    private const string FFmpegComponentId = "ffmpeg";

    private readonly CompositeDisposable _disposables = [];
    private readonly ExtensionProvider _extensions;
    private readonly RuntimeComponentManager? _components;
    private readonly string[] _accelerations = [.. FindAccelerations(GraphicsContextFactory.GetAvailableDevices())];
    private readonly ReactivePropertySlim<bool> _hasFFmpeg = new();
    private readonly ReactivePropertySlim<CodecSettingsViewModel?> _decoding = new();
    private readonly ReactivePropertySlim<CodecSettingsViewModel?> _encoding = new();
    private bool _isDisposed;

    internal VideoSettingsViewModel(ExtensionProvider extensions, RuntimeComponentManager? components)
    {
        _extensions = extensions;
        _components = components;
        ShowsDecoding = _hasFFmpeg.CombineLatest(_decoding, (has, decoding) => has && decoding is not null)
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        ShowsEncoding = _hasFFmpeg.CombineLatest(_encoding, (has, encoding) => has && encoding is not null)
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        // While Beutl starts, its own extensions can come after the page.
        extensions.ExtensionsChanged += OnExtensionsChanged;
        FindSettings();
        if (components is null) return;

        components.StatusChanged += OnStatusChanged;
        components.InstallersChanged += LookForFFmpeg;
        LookForFFmpeg();
    }

    public IReadOnlyReactiveProperty<CodecSettingsViewModel?> Decoding => _decoding;

    public IReadOnlyReactiveProperty<CodecSettingsViewModel?> Encoding => _encoding;

    public ReadOnlyReactivePropertySlim<bool> ShowsDecoding { get; }

    public ReadOnlyReactivePropertySlim<bool> ShowsEncoding { get; }

    // Whether the extension's settings are on the performance page, and so not among those of the extensions that people add.
    internal static bool HasSettingsOf(Extension extension) => extension is FFmpegDecodingExtension or FFmpegControlledEncodingExtension;

    public void Dispose()
    {
        _isDisposed = true;
        _extensions.ExtensionsChanged -= OnExtensionsChanged;
        if (_components is not null)
        {
            _components.StatusChanged -= OnStatusChanged;
            _components.InstallersChanged -= LookForFFmpeg;
        }

        _disposables.Dispose();
        _hasFFmpeg.Dispose();
        _decoding.Dispose();
        _encoding.Dispose();
    }

    // What can decode or encode on this PC: what its system has, without what needs a graphics card of another maker.
    internal static IEnumerable<string> FindAccelerations(GraphicsDeviceInfo[] devices)
    {
        if (OperatingSystem.IsMacOS()) return [nameof(FFmpegDecodingSettings.AccelerationOptions.VideoToolbox)];

        bool Has(string maker) => devices.Length == 0 || devices.Any(device => device.Name.Contains(maker, StringComparison.OrdinalIgnoreCase));
        string[] system = OperatingSystem.IsWindows()
            ? [nameof(FFmpegDecodingSettings.AccelerationOptions.D3D11VA), nameof(FFmpegDecodingSettings.AccelerationOptions.DXVA2)]
            :
            [
                nameof(FFmpegDecodingSettings.AccelerationOptions.VAAPI), nameof(FFmpegDecodingSettings.AccelerationOptions.VDPAU),
                nameof(FFmpegDecodingSettings.AccelerationOptions.DRM),
            ];
        return
        [
            .. system,
            .. Has("NVIDIA") ? [nameof(FFmpegDecodingSettings.AccelerationOptions.CUDA)] : Array.Empty<string>(),
            .. Has("Intel") ? [nameof(FFmpegDecodingSettings.AccelerationOptions.QSV)] : Array.Empty<string>(),
            nameof(FFmpegDecodingSettings.AccelerationOptions.Vulkan),
        ];
    }

    private void OnExtensionsChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed) FindSettings();
        });

    private void FindSettings()
    {
        if (_decoding.Value is null && Find<FFmpegDecodingExtension>()?.Settings is { } decoding)
            _decoding.Value = CodecSettingsViewModel.Create(decoding.Acceleration, decoding.ThreadCount, _accelerations, _disposables);
        if (_encoding.Value is null && Find<FFmpegControlledEncodingExtension>()?.Settings is { } encoding)
            _encoding.Value = CodecSettingsViewModel.Create(encoding.Acceleration, encoding.ThreadCount, _accelerations, _disposables);
    }

    private T? Find<T>()
        where T : Extension
        => _extensions.AllExtensions.OfType<T>().FirstOrDefault();

    private void OnStatusChanged(RuntimeComponentInstaller installer)
    {
        if (installer.Component.Id == FFmpegComponentId && !installer.IsRunning) LookForFFmpeg();
    }

    private async void LookForFFmpeg()
    {
        RuntimeComponentInstaller? installer = _components!.Installers.FirstOrDefault(installer => installer.Component.Id == FFmpegComponentId);
        bool found = false;
        try
        {
            found = installer is not null && await installer.FindInstalledAsync().ConfigureAwait(false) is not null;
        }
        catch (OperationCanceledException)
        {
            // Beutl is closing.
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed) _hasFFmpeg.Value = found;
        });
    }
}

// The hardware and the threads that decode or encode.
public sealed class CodecSettingsViewModel
{
    private readonly IProperty<int> _threadCount;

    private CodecSettingsViewModel(
        IReadOnlyList<string> accelerations, ReactiveProperty<int> acceleration, IProperty<int> threadCount, CompositeDisposable disposables)
    {
        _threadCount = threadCount;
        Accelerations = accelerations;
        Acceleration = acceleration;
        ThreadCounts = [Strings.Automatic, .. ListThreadCounts().Select(Format)];
        ThreadCount = SettingBinding.Bind(threadCount, Format, text => Parse(text) ?? threadCount.Value, disposables);
    }

    public IReadOnlyList<string> Accelerations { get; }

    public ReactiveProperty<int> Acceleration { get; }

    public IReadOnlyList<string> ThreadCounts { get; }

    // As text, since it is chosen or typed.
    public ReactiveProperty<string> ThreadCount { get; }

    // Puts the number back in place of a text that is none.
    public void ShowThreadCount() => ThreadCount.Value = Format(_threadCount.Value);

    internal static CodecSettingsViewModel Create<TEnum>(
        IProperty<TEnum> acceleration, IProperty<int> threadCount, string[] available, CompositeDisposable disposables)
        where TEnum : struct, Enum
    {
        // One that was chosen elsewhere stays in the list, so that the box says what is set.
        string[] order =
        [
            nameof(FFmpegDecodingSettings.AccelerationOptions.Auto), nameof(FFmpegDecodingSettings.AccelerationOptions.Software), .. available,
        ];
        string current = acceleration.Value.ToString();
        if (!order.Contains(current)) order = [.. order, current];

        return new CodecSettingsViewModel(
            [Strings.Automatic, Strings.Off, .. order.Skip(2)],
            SettingBinding.BindIndex(acceleration, [.. order.Select(Enum.Parse<TEnum>)], disposables),
            threadCount, disposables);
    }

    private static IEnumerable<int> ListThreadCounts()
        => new[] { 1, 2, 4, 6, 8, 12, 16, 24, 32, 64 }.Where(count => count <= Environment.ProcessorCount);

    private static string Format(int count) => count < 0 ? Strings.Automatic : count.ToString(CultureInfo.CurrentCulture);

    private static int? Parse(string? text)
        => string.Equals(text?.Trim(), Strings.Automatic, StringComparison.CurrentCultureIgnoreCase) ? -1
            : int.TryParse(text, NumberStyles.None, CultureInfo.CurrentCulture, out int count) ? count
            : null;
}
