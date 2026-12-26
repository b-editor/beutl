using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Controls.Navigation;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using FluentAvalonia.Styling;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class ViewSettingsPageViewModel : PageContext, IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ViewSettingsPageViewModel>();
    private readonly ViewConfig _config;
    private readonly Func<Task<bool>>? _restartApp;
    private readonly bool _promptsRestartOnLanguageChange;
    private readonly CompositeDisposable _disposables = [];
    private bool _isRestarting;
    private bool _disposed;

    public ViewSettingsPageViewModel(
        ViewConfig configuration,
        Func<Task<bool>>? restartApp = null,
        bool promptsRestartOnLanguageChange = false,
        CultureInfo? runningCulture = null
    )
    {
        _config = configuration;
        _restartApp = restartApp;
        _promptsRestartOnLanguageChange = promptsRestartOnLanguageChange;
        RunningCulture = runningCulture ?? CultureInfo.CurrentUICulture;

        // Created before the first refresh: RefreshAvailableThemes restores the selection through it.
        SelectedThemeDescriptor = new ReactiveProperty<ThemeDescriptor?>(
            ThemeRegistry.Resolve(_config.Theme.Value)
        ).DisposeWith(_disposables);

        RefreshAvailableThemes();
        ThemeRegistry.Changed += OnThemeRegistryChanged;

        SelectedThemeDescriptor
            .Subscribe(d =>
            {
                if (d is { } descriptor && _config.Theme.Value != descriptor.Id)
                {
                    _config.Theme.Value = descriptor.Id;
                }
            })
            .DisposeWith(_disposables);

        _config
            .Theme.GetObservable()
            .Subscribe(id =>
            {
                if (ThemeRegistry.Resolve(id) is { } descriptor && SelectedThemeDescriptor.Value?.Id != descriptor.Id)
                {
                    SelectedThemeDescriptor.Value = descriptor;
                }
            })
            .DisposeWith(_disposables);

        AppIcon = SettingBinding.BindIndex(_config.AppIcon, _disposables);

        // The combo box matches items by CultureInfo equality, so a stored es-MX has to be mapped
        // onto the neutral "es" entry or the box renders with nothing selected. Only an edit writes the
        // setting, so that display-only mapping is not written back as if the user had chosen it.
        SelectedLanguage = SettingBinding.Bind(_config.UICulture, ResolveSupportedCulture, x => x, _disposables);

        IsLanguageRestartPromptVisible = new ReactiveProperty<bool>(false).DisposeWith(_disposables);
        LanguageRestartMessage = new ReactiveProperty<string>(string.Empty).DisposeWith(_disposables);
        LanguageRestartButtonText = new ReactiveProperty<string>(string.Empty).DisposeWith(_disposables);

        _config.UICulture.GetObservable().Subscribe(UpdateLanguageRestartPrompt).DisposeWith(_disposables);

        UseNativeContextMenus = SettingBinding.Bind(_config.UseNativeContextMenus, _disposables);
        ReduceMotion = SettingBinding.Bind(_config.ReduceMotion, _disposables);

        bool result = Color.TryParse(_config.CustomAccentColor.Value, out Color customColor);

        UseCustomAccent = new ReactiveProperty<bool>(_config.UseCustomAccentColor.Value);
        ListBoxColor = new ReactiveProperty<Color?>(result ? customColor : null);
        CustomAccentColor = new ReactiveProperty<Color>(customColor);

        UseCustomAccent
            .Skip(1)
            .Subscribe(value =>
            {
                if (value)
                {
                    FluentAvaloniaTheme? faTheme = App.GetFATheme();
                    if (faTheme?.TryGetResource("SystemAccentColor", null, out object? curColor) == true)
                    {
                        CustomAccentColor.Value = (Color)curColor;
                    }
                    else
                    {
                        Debug.Fail("Unable to retreive SystemAccentColor");
                    }
                }
                else
                {
                    // Restore system color
                    CustomAccentColor.Value = default;
                    ListBoxColor.Value = default;
                    UpdateAppAccentColor(null);
                }
            })
            .DisposeWith(_disposables);

        ListBoxColor
            .Skip(1)
            .Subscribe(value =>
            {
                if (value != null)
                {
                    CustomAccentColor.Value = value.Value;
                    UpdateAppAccentColor(value.Value);
                }
            })
            .DisposeWith(_disposables);

        CustomAccentColor
            .Skip(1)
            .Subscribe(value =>
            {
                ListBoxColor.Value = value;
                UpdateAppAccentColor(value);
            })
            .DisposeWith(_disposables);
    }

    public ObservableCollection<ThemeDescriptor> AvailableThemes { get; } = new();

    public ReactiveProperty<ThemeDescriptor?> SelectedThemeDescriptor { get; }

    // The index of the setting's AppIconMode in the combo box.
    public ReactiveProperty<int> AppIcon { get; }

    public ReactiveProperty<CultureInfo> SelectedLanguage { get; }

    public IEnumerable<CultureInfo> Cultures { get; } = LocalizeService.Instance.SupportedCultures();

    public ReactiveProperty<bool> IsLanguageRestartPromptVisible { get; }

    public ReactiveProperty<string> LanguageRestartMessage { get; }

    public ReactiveProperty<string> LanguageRestartButtonText { get; }

    internal CultureInfo RunningCulture { get; }

    // Called right before restarting so the settings window can close first.
    internal Action? BeforeRestart { get; set; }

    public ReactiveProperty<bool> UseNativeContextMenus { get; }

    public ReactiveProperty<bool> ReduceMotion { get; }

    // macOS only: elsewhere context menus have no native form here.
    public bool IsNativeContextMenuSupported { get; internal init; } = OperatingSystem.IsMacOS();

    public ReactiveProperty<bool> UseCustomAccent { get; }

    public ReactiveProperty<Color?> ListBoxColor { get; }

    public ReactiveProperty<Color> CustomAccentColor { get; }

    public IReadOnlyList<Color> PredefinedColors { get; } = GetPredefColors();

    // https://github.com/amwx/FluentAvalonia/blob/master/samples/FAControlsGallery/ViewModels/SettingsPageViewModel.cs
    private static Color[] GetPredefColors()
    {
        return
        [
            Color.FromRgb(255, 185, 0),
            Color.FromRgb(255, 140, 0),
            Color.FromRgb(247, 99, 12),
            Color.FromRgb(202, 80, 16),
            Color.FromRgb(218, 59, 1),
            Color.FromRgb(239, 105, 80),
            Color.FromRgb(209, 52, 56),
            Color.FromRgb(255, 67, 67),
            Color.FromRgb(231, 72, 86),
            Color.FromRgb(232, 17, 35),
            Color.FromRgb(234, 0, 94),
            Color.FromRgb(195, 0, 82),
            Color.FromRgb(227, 0, 140),
            Color.FromRgb(191, 0, 119),
            Color.FromRgb(194, 57, 179),
            Color.FromRgb(154, 0, 137),
            Color.FromRgb(0, 120, 212),
            Color.FromRgb(0, 99, 177),
            Color.FromRgb(142, 140, 216),
            Color.FromRgb(107, 105, 214),
            Color.FromRgb(135, 100, 184),
            Color.FromRgb(116, 77, 169),
            Color.FromRgb(177, 70, 194),
            Color.FromRgb(136, 23, 152),
            Color.FromRgb(0, 153, 188),
            Color.FromRgb(45, 125, 154),
            Color.FromRgb(0, 183, 195),
            Color.FromRgb(3, 131, 135),
            Color.FromRgb(0, 178, 148),
            Color.FromRgb(1, 133, 116),
            Color.FromRgb(0, 204, 106),
            Color.FromRgb(16, 137, 62),
            Color.FromRgb(122, 117, 116),
            Color.FromRgb(93, 90, 88),
            Color.FromRgb(104, 118, 138),
            Color.FromRgb(81, 92, 107),
            Color.FromRgb(86, 124, 115),
            Color.FromRgb(72, 104, 96),
            Color.FromRgb(73, 130, 5),
            Color.FromRgb(16, 124, 16),
            Color.FromRgb(118, 118, 118),
            Color.FromRgb(76, 74, 72),
            Color.FromRgb(105, 121, 126),
            Color.FromRgb(74, 84, 89),
            Color.FromRgb(100, 124, 100),
            Color.FromRgb(82, 94, 84),
            Color.FromRgb(132, 117, 69),
            Color.FromRgb(126, 115, 95),
        ];
    }

    private void RefreshAvailableThemes()
    {
        AvailableThemes.Clear();
        foreach (ThemeDescriptor descriptor in ThemeRegistry.Enumerate())
        {
            AvailableThemes.Add(descriptor);
        }

        // Clearing the collection makes the bound ComboBox push null into the selection, and a theme
        // registered after this page was constructed never resolved in the first place. Re-resolve
        // from the config so the picker keeps showing the configured theme.
        SelectedThemeDescriptor.Value = ThemeRegistry.Resolve(_config.Theme.Value);
    }

    // ThemeRegistry.Changed fires synchronously on whichever thread registered the theme, and
    // extensions load on background threads (Task.Run / Parallel.ForEach), so mutating the bound
    // collection has to be marshalled to the UI thread.
    private void OnThemeRegistryChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                RefreshAvailableThemes();
            }
        });

    // Config-only: ThemeService subscribes to these and is the sole writer of
    // FluentAvaloniaTheme.CustomAccentColor.
    private void UpdateAppAccentColor(Color? color)
    {
        ViewConfig viewConfig = _config;
        viewConfig.UseCustomAccentColor.Value = color.HasValue;
        viewConfig.CustomAccentColor.Value = color?.ToString();
    }

    public async Task RestartForLanguageAsync()
    {
        if (_disposed || _isRestarting || _restartApp is not { } restart)
            return;

        _isRestarting = true;
        try
        {
            BeforeRestart?.Invoke();
            await restart();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restart Beutl after language change.");
        }
        finally
        {
            _isRestarting = false;
        }
    }

    private void UpdateLanguageRestartPrompt(CultureInfo? culture)
    {
        if (!_promptsRestartOnLanguageChange || _restartApp is null || culture is null)
        {
            IsLanguageRestartPromptVisible.Value = false;
            return;
        }

        CultureInfo resolved = ResolveSupportedCulture(culture);
        if (resolved.Equals(ResolveSupportedCulture(RunningCulture)))
        {
            IsLanguageRestartPromptVisible.Value = false;
            return;
        }

        (string messageFormat, string restartText) = ReadInCulture(resolved, static () =>
            (SettingsStrings.Language_RestartMessage, Strings.Restart)
        );

        LanguageRestartMessage.Value = string.Format(resolved, messageFormat, resolved.NativeName);
        LanguageRestartButtonText.Value = restartText;
        IsLanguageRestartPromptVisible.Value = true;
    }

    private static T ReadInCulture<T>(CultureInfo culture, Func<T> read)
    {
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = culture;
            return read();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    private static CultureInfo ResolveSupportedCulture(CultureInfo culture) =>
        LocalizeService.Instance.ResolveSupportedCulture(culture) ?? culture;

    public void Dispose()
    {
        // Unsubscribing does not cancel a refresh already queued on the dispatcher.
        _disposed = true;
        ThemeRegistry.Changed -= OnThemeRegistryChanged;
        _disposables.Dispose();
    }
}
