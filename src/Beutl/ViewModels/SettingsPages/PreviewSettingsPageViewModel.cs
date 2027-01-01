using System.Globalization;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Graphics.Backend.Vulkan;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class PreviewSettingsPageViewModel : IDisposable
{
    // The order the page lists the modes in: Auto first, then the others as they were listed before Auto existed. It
    // differs from the modes' numbers, which settings files hold.
    private static readonly UIToneMappingOperator[] s_toneMappingModeOrder =
    [
        UIToneMappingOperator.Auto,
        UIToneMappingOperator.None,
        UIToneMappingOperator.Reinhard,
        UIToneMappingOperator.ACES,
        UIToneMappingOperator.Hable,
        UIToneMappingOperator.FitToDisplay
    ];

    private readonly CompositeDisposable _disposables = [];
    private readonly IProperty<float> _peakLuminance;

    public PreviewSettingsPageViewModel(EditorConfig config)
    {
        ToneMappingMode = SettingBinding.BindIndex(config.ToneMappingMode, s_toneMappingModeOrder, _disposables);

        ToneMappingExposure = SettingBinding.Bind(
            config.ToneMappingExposure, v => (double)v, v => (float)v, _disposables);

        UseHdrPreview = SettingBinding.Bind(config.UseHdrPreview, _disposables);

        _peakLuminance = config.DisplayPeakLuminance;
        DisplayPeakLuminance = SettingBinding.Bind(
            _peakLuminance, FormatPeakLuminance, text => ParsePeakLuminance(text) ?? _peakLuminance.Value, _disposables);

        DisplayPeakLuminanceDescription = new ReactiveProperty<string>(DescribeDisplayPeakLuminance(null))
            .DisposeWith(_disposables);

        PreviewSourceMode = SettingBinding.Bind(
            config.PreviewSourceMode.GetObservable().Select(v => (int)v),
            config.SetPreviewSourceModeFromIndex,
            _disposables);
        ShowsPreviewBar = SettingBinding.Bind(config.ShowPreviewBar, _disposables);
        ShowsMotionPath = SettingBinding.Bind(config.ShowMotionPath, _disposables);
        PreviewGuides = new PreviewGuideSettingsViewModel(config).DisposeWith(_disposables);
    }

    public ReactiveProperty<int> ToneMappingMode { get; }

    public ReactiveProperty<double> ToneMappingExposure { get; }

    public ReactiveProperty<bool> UseHdrPreview { get; }

    // As text, since it is chosen or typed.
    public ReactiveProperty<string> DisplayPeakLuminance { get; }

    public IReadOnlyList<string> DisplayPeakLuminances { get; } =
        [Strings.Automatic, .. new[] { 400f, 600f, 1000f, 1500f, 2000f, 4000f }.Select(FormatPeakLuminance)];

    public ReactiveProperty<string> DisplayPeakLuminanceDescription { get; }

    public ReactiveProperty<int> PreviewSourceMode { get; }

    public ReactiveProperty<bool> ShowsPreviewBar { get; }

    public ReactiveProperty<bool> ShowsMotionPath { get; }

    public PreviewGuideSettingsViewModel PreviewGuides { get; }

    // Windows only: Core Animation fits macOS's preview to the display itself, and elsewhere its white is not known.
    public bool IsDisplayPeakLuminanceSupported { get; internal init; } = OperatingSystem.IsWindows();

    // Whether the page says what the display the settings are on reports. Not for the settings of another environment
    // (#5192): the display this dialog is on is not that environment's, so it is neither read nor described.
    public bool ShowsReportedDisplay
    {
        get;
        internal init
        {
            field = value;
            DisplayPeakLuminanceDescription.Value = DescribeDisplayPeakLuminance(null);
        }
    } = true;

    // Puts the number back in place of a text that is none.
    public void ShowDisplayPeakLuminance() => DisplayPeakLuminance.Value = FormatPeakLuminance(_peakLuminance.Value);

    private static string FormatPeakLuminance(float nits) => nits == 0 ? Strings.Automatic : nits.ToString(CultureInfo.CurrentCulture);

    private static float? ParsePeakLuminance(string? text)
        => string.Equals(text?.Trim(), Strings.Automatic, StringComparison.CurrentCultureIgnoreCase) ? 0
            : float.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out float nits) && float.IsFinite(nits) ? nits
            : null;

    // Shows what the display the settings are on reports, for judging whether its peak needs overriding.
    internal void ShowReportedDisplay(HdrDisplayReport? report)
    {
        DisplayPeakLuminanceDescription.Value = DescribeDisplayPeakLuminance(report);
    }

    private string DescribeDisplayPeakLuminance(HdrDisplayReport? report)
    {
        if (!ShowsReportedDisplay)
            return SettingsStrings.DisplayPeakLuminance_Description;

        string reported = report is { } r
            ? string.Format(SettingsStrings.DisplayPeakLuminance_Reported, r.PeakNits, r.SdrWhiteNits)
            : SettingsStrings.DisplayPeakLuminance_NotHdr;
        return $"{SettingsStrings.DisplayPeakLuminance_Description}\n{reported}";
    }

    public void Dispose() => _disposables.Dispose();
}
