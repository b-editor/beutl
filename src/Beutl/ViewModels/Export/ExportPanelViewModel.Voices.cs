using Avalonia.Threading;
using Beutl.Audio.Effects;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Matting;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Speech.VoiceIsolation;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.ViewModels.Export;

// The model that isolates voices, which an export downloads first while it is not there: it is told above the settings, and does not keep
// the export from starting.
internal sealed partial class ExportPanelViewModel
{
    private VoiceIsolationService? _voices;

    // Looks again once the model has come.
    private void ObserveVoices()
    {
        _voices = _editor.GetService<VoiceIsolationService>();
        if (_voices is not { } voices) return;

        void OnReady() => Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed) return;

            // What was measured until now had the noise in it.
            StopMeasuring();
            _measured = null;
            Check(atOnce: true);
        });
        voices.Ready += OnReady;
        _disposables.Add(Disposable.Create(() => voices.Ready -= OnReady));
    }

    // Called with the other checks, which walk the scene.
    private ExportNoticeViewModel? FindVoiceNotice(OutputViewModel draft, TimeRange range)
    {
        // Another computer has a model of its own.
        if (!IsExportedHere || draft.Controller.Value is not { IsAudioEnabled: true } || _voices is not { } voices
            || voices.GetModelStatus().State == ModelState.Ready)
        {
            return null;
        }

        Element[] elements = [.. VoiceIsolationPreparation.FindElements(Scene, range)];
        if (elements.Length == 0) return null;

        if (!voices.IsAvailable)
        {
            string choice = TypeDisplayHelpers.GetLocalizedName(typeof(NoiseReductionKeep).GetField(nameof(NoiseReductionKeep.VoiceOnly))!);
            return new ExportNoticeViewModel(string.Format(CultureInfo.CurrentCulture, AudioStrings.NoiseReduction_VoiceUnavailable, choice));
        }

        string name = elements[0].Name.Value is { Length: > 0 } given ? given : AudioStrings.NoiseReductionEffect;
        return new ExportNoticeViewModel(
            string.Format(
                CultureInfo.CurrentCulture, elements.Length == 1 ? ExportStrings.VoiceModelPending : ExportStrings.VoiceModelPendingMany, name),
            isWarning: false);
    }
}
