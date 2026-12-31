using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// How loud the export is to be. How loud the scene is now shows below the choice, and is measured while the panel is open. The export
// measures its own copy of the scene again, as the scene can change until then.
internal sealed partial class ExportPanelViewModel
{
    private const string LoudnessChoice = "Loudness";
    private const string LoudnessKey = "Export.Loudness.";
    // As the European broadcasters have it, whose value is the best known one besides those of the options.
    private const double StandardCustomLoudness = -23;

    private static readonly double[] s_loudness = [-14, -16];

    private readonly Dictionary<ExportPurpose, double> _customLoudness = [];
    private readonly ExportLoudnessViewModel _loudness = new();
    private CancellationTokenSource? _measuring;
    private (int Scene, TimeRange Range, AudioChannelLayout Layout, int SampleRate)? _measured;
    private MixLoudness? _mix;
    private bool _lacksMedia;

    // The measurement that was started last. It does not fail.
    internal Task Measuring { get; private set; } = Task.CompletedTask;

    private double CustomLoudness
    {
        get => _customLoudness.GetValueOrDefault(Purpose.Value, StandardCustomLoudness);
        set => _customLoudness[Purpose.Value] = value;
    }

    private double? ChosenLoudness => Option(LoudnessChoice) switch
    {
        0 => null,
        var option when option <= s_loudness.Length => s_loudness[option - 1],
        _ => CustomLoudness,
    };

    private ExportTextFieldViewModel CustomLoudnessField => field ??= new ExportTextFieldViewModel(
        ExportStrings.CustomLoudness, null, "LUFS", () => ExportFormat.Number(CustomLoudness),
        text =>
        {
            // No loudness is above 0, so a number without its sign can only mean the one below.
            if (!ExportFieldText.TryReadNumber(text, out double lufs) || !LoudnessTarget.IsLoudness(-Math.Abs(lufs))) return;

            CustomLoudness = -Math.Abs(lufs);
            RememberLoudness();
            ApplyChoices();
        });

    // Each purpose starts as it was set last, and a preset as it was saved.
    private int FindLoudnessOption()
    {
        double? loudness = Purpose.Value == ExportPurpose.Preset ? Draft.Value.Loudness.Value
            : double.TryParse(Preferences.Default.Get(LoudnessKey + Purpose.Value, ""), CultureInfo.InvariantCulture, out double last)
              && LoudnessTarget.IsLoudness(last) ? last
            : null;
        int option = loudness is not { } lufs ? 0 : Array.IndexOf(s_loudness, lufs) + 1;
        if (loudness is { } own && option == 0)
        {
            _customLoudness.TryAdd(Purpose.Value, own);
            option = s_loudness.Length + 1;
        }

        CustomLoudnessField.Refresh();
        return option;
    }

    private void RememberLoudness()
    {
        if (Purpose.Value != ExportPurpose.Preset)
            Preferences.Default.Set(LoudnessKey + Purpose.Value, ChosenLoudness?.ToString(CultureInfo.InvariantCulture) ?? "");
    }

    // Measures what the panel would export, unless that is known. The scenes of other computers have their media there.
    private void MeasureLoudness()
    {
        if (!IsOpen.Value || _elsewhere is not null || _lacksMedia || !Choices.Any(choice => choice is { Id: LoudnessChoice, IsUsed.Value: true })
            || Draft.Value?.Controller.Value is not { AudioSettings: { } audio })
        {
            StopMeasuring();
            _loudness.Hide();
            return;
        }

        var wanted = (SceneVersion.Value, ExportRange.From(Scene, ExportedRange), audio.GetChannelLayout(), audio.SampleRate.Value);
        if (_measured == wanted)
        {
            // It was hidden while a file was missing.
            ShowLoudness();
            return;
        }

        StopMeasuring();
        // An edit rarely changes much of it, so what was measured before it stays until then.
        if (_measured is not { } before || (before with { Scene = wanted.Item1 }) != wanted) _mix = null;
        _measured = wanted;
        _measuring = new CancellationTokenSource();
        Measuring = MeasureLoudnessAsync(wanted.Item2, wanted.Item4, wanted.Item3, _measuring.Token);
    }

    private async Task MeasureLoudnessAsync(TimeRange range, int sampleRate, AudioChannelLayout layout, CancellationToken cancellationToken)
    {
        ShowLoudness(0);
        try
        {
            var progress = new Progress<double>(ratio =>
            {
                if (!cancellationToken.IsCancellationRequested && ratio < 1) ShowLoudness(ratio);
            });
            MixLoudness mix = await MixLoudnessAnalyzer.MeasureAsync(
                Scene, _editor.GetRequiredService<FontManager>(), _editor.GetRequiredService<DecoderRegistry>(), range, sampleRate, layout,
                progress, cancellationToken, DispatchPriority.Low);
            if (cancellationToken.IsCancellationRequested) return;

            _mix = mix;
            StopMeasuring(isDone: true);
            ShowLoudness();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // The export says what is wrong if it is still wrong then.
            _logger.LogWarning(ex, "The loudness of the scene could not be measured.");
            if (cancellationToken.IsCancellationRequested) return;

            StopMeasuring(isDone: true);
            _mix = null;
            _loudness.Hide();
        }
    }

    private void StopMeasuring(bool isDone = false)
    {
        if (_measuring is null) return;

        _measuring.Cancel();
        _measuring.Dispose();
        _measuring = null;
        if (!isDone) _measured = null;
    }

    // ratio is how much is measured, while that goes on.
    private void ShowLoudness(double? ratio = null)
    {
        if (_mix is not null) _loudness.Show(_mix, Draft.Value?.LoudnessTarget);
        else if (ratio is { } done) _loudness.ShowProgress(done);
    }
}

// What lies below the choice of the loudness: how loud the scene is now, and what the export changes for the target.
internal sealed class ExportLoudnessViewModel
{
    // From here on it can be heard that the peaks were held back.
    private const double AudibleLimitingDb = 6;

    public ReactivePropertySlim<bool> IsVisible { get; } = new();

    public ReactivePropertySlim<string> Current { get; } = new("");

    public ReactivePropertySlim<string> Change { get; } = new("");

    // Empty while no peak is in the way.
    public ReactivePropertySlim<string> Limiting { get; } = new("");

    public ReactivePropertySlim<bool> IsCaution { get; } = new();

    public void Hide() => IsVisible.Value = false;

    public void ShowProgress(double ratio) => Show(string.Format(ExportStrings.Loudness_Measuring, ExportFormat.Percent(ratio)));

    public void Show(MixLoudness mix, LoudnessTarget? target)
    {
        if (mix.Lufs is not { } lufs)
        {
            Show(ExportStrings.Loudness_NoSound);
            return;
        }

        LoudnessPlan? plan = target is { } wanted ? mix.Plan(wanted) : null;
        double limited = plan?.LimitedDb ?? 0;
        Show(
            string.Format(ExportStrings.Loudness_Current, ExportFormat.Loudness(lufs)),
            plan is { } change ? $"{change.Lufs - lufs:+0.0;-0.0;0.0} dB" : "",
            limited >= 0.05 ? string.Format(ExportStrings.Loudness_Limiting, $"{limited:0.0} dB") : "",
            limited >= AudibleLimitingDb);
    }

    private void Show(string current, string change = "", string limiting = "", bool isCaution = false)
    {
        Current.Value = current;
        Change.Value = change;
        Limiting.Value = limiting;
        IsCaution.Value = isCaution;
        IsVisible.Value = true;
    }
}
