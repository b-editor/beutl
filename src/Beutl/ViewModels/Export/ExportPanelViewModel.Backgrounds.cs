using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels.Export;

// The analysis of removed backgrounds that an export does first where mattes are missing: it is told above the settings, and its
// time is added to what the export takes. It does not keep the export from starting.
internal sealed partial class ExportPanelViewModel
{
    // The analyses go on while the panel is open, which this is how often they are looked at again.
    private static readonly TimeSpan s_analysisInterval = TimeSpan.FromSeconds(1);

    private IReadOnlyList<BackgroundRemovalNeed> _needs = [];
    private BackgroundRemovalPending? _pending;
    private DispatcherTimer? _analysisTimer;

    // What the export has to analyze first: the elements, and how long that takes where it can be told.
    private sealed record BackgroundRemovalPending(string[] Names, TimeSpan? Time);

    private IBackgroundMatteAnalyzer? Analyzer
        => _editor.GetService<DecoderRegistry>()?.BackgroundMattes as IBackgroundMatteAnalyzer;

    // Called with the other checks, which walk the scene.
    private async Task FindAnalysisAsync(OutputViewModel draft, TimeRange range)
    {
        _needs = [];
        _pending = null;
        if (_computer is null && draft.Controller.Value is { IsVideoEnabled: true } controller && Analyzer is not null)
        {
            _needs = await BackgroundRemovalPreparation.CollectAsync(
                Scene, range, controller.VideoSettings.FrameRate.Value,
                new SceneRenderServices(
                    _editor.GetRequiredService<Beutl.Media.FontManager>(), _editor.GetRequiredService<DecoderRegistry>()),
                CancellationToken.None);
            _pending = await FindPendingAsync();
        }

        UpdateAnalysisTimer();
    }

    private async Task<BackgroundRemovalPending?> FindPendingAsync()
    {
        if (Analyzer is not { } analyzer)
            return null;

        var names = new List<string>();
        var total = TimeSpan.Zero;
        bool isTimed = true;
        foreach (BackgroundRemovalNeed need in _needs)
        {
            BackgroundMatteEstimate estimate = await analyzer.EstimateAsync([need.Wanted], CancellationToken.None);
            if (estimate.MissingFrames == 0)
                continue;

            names.Add(need.Element.Name.Value is { Length: > 0 } name ? name : Path.GetFileNameWithoutExtension(need.Wanted.Subject.Path));
            if (estimate.Time is { } time)
                total += time;
            else
                isTimed = false;
        }

        return names.Count == 0 ? null : new BackgroundRemovalPending([.. names.Distinct()], isTimed ? total : null);
    }

    private static ExportNoticeViewModel CreateAnalysisNotice(BackgroundRemovalPending pending)
        => new(
            string.Format(
                CultureInfo.CurrentCulture,
                pending.Names.Length == 1 ? ExportStrings.BackgroundRemovalPending : ExportStrings.BackgroundRemovalPendingMany,
                pending.Names[0]),
            isWarning: false)
        {
            IsPending = true,
        };

    private void UpdateAnalysisTimer()
    {
        if (_needs.Count > 0 && IsOpen.Value && !_isDisposed)
        {
            if (_analysisTimer is null)
            {
                _analysisTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = s_analysisInterval };
                _analysisTimer.Tick += async (_, _) => await RefreshAnalysisAsync();
            }

            _analysisTimer.Start();
        }
        else
        {
            _analysisTimer?.Stop();
        }
    }

    // Keeps the notice and the time up as the analyses go on, without the other checks, which would take the export button away
    // for a moment each time.
    internal async Task RefreshAnalysisAsync()
    {
        try
        {
            int version = _checkVersion;
            BackgroundRemovalPending? pending = await FindPendingAsync();
            if (version != _checkVersion || _isDisposed)
                return;

            _pending = pending;
            ExportNoticeViewModel? shown = Notices.FirstOrDefault(notice => notice.IsPending);
            if (pending is null)
            {
                if (shown is not null) Notices.Remove(shown);
            }
            else
            {
                ExportNoticeViewModel notice = CreateAnalysisNotice(pending);
                if (shown is null) Notices.Add(notice);
                else if (shown.Text != notice.Text) Notices[Notices.IndexOf(shown)] = notice;
            }

            if (Draft.Value is { } draft) ShowTime(draft);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not look at the analysis of removed backgrounds.");
        }
    }

    // The time that the export takes, with the analysis that it does first.
    private void ShowTime(OutputViewModel draft)
    {
        // Another computer says itself what it takes.
        if (_computer is not null) return;

        TimeSpan? export = Estimate(draft);
        if (_pending?.Time is { } analysis)
        {
            string time = ExportFormat.About(ExportFormat.Time(analysis));
            TimeText.Value = export is { } render
                ? string.Format(ExportStrings.TimeWithAnalysis, ExportFormat.About(ExportFormat.Time(render + analysis)), time)
                : string.Format(ExportStrings.AnalysisTime, time);
            return;
        }

        TimeText.Value = export is { } only ? string.Format(ExportStrings.EstimatedTime, ExportFormat.About(ExportFormat.Time(only))) : "";
    }
}
