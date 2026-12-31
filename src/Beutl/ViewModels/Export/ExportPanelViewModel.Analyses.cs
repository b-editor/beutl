using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Matting;
using Beutl.Matting.Interpolation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels.Export;

// The analyses that an export does first where something is missing, of removed backgrounds and of the motion in slow videos: they are told
// above the settings, and their time is added to what the export takes. They do not keep the export from starting.
internal sealed partial class ExportPanelViewModel
{
    // The analyses go on while the panel is open, which this is how often they are looked at again.
    private static readonly TimeSpan s_analysisInterval = TimeSpan.FromSeconds(1);

    private IReadOnlyList<AnalysisNeed> _needs = [];
    private IReadOnlyList<AnalysisPending> _pending = [];
    // The check that these two are from.
    private int _analysisVersion;
    private DispatcherTimer? _analysisTimer;

    // What one kind of analysis is told with, for one element and for several.
    private sealed record AnalysisKind(Func<string> Pending, Func<string> PendingMany);

    // A file that the export needs analyzed, the name of what shows it, and how much of that is missing and how long it takes, where that can
    // be told.
    private sealed record AnalysisNeed(AnalysisKind Kind, string Name, Func<Task<(int Missing, TimeSpan? Time)>> EstimateAsync);

    // What the export has to analyze first of one kind.
    private sealed record AnalysisPending(AnalysisKind Kind, string[] Names, TimeSpan? Time);

    private static readonly AnalysisKind s_backgrounds
        = new(static () => ExportStrings.BackgroundRemovalPending, static () => ExportStrings.BackgroundRemovalPendingMany);

    private static readonly AnalysisKind s_slowVideos
        = new(static () => ExportStrings.FrameInterpolationPending, static () => ExportStrings.FrameInterpolationPendingMany);

    // Called with the other checks, which walk the scene. Empty as well when a newer check has started meanwhile.
    private async Task<IReadOnlyList<ExportNoticeViewModel>> FindAnalysisNoticesAsync(OutputViewModel draft, TimeRange range, int version)
    {
        var needs = new List<AnalysisNeed>();
        ExportNoticeViewModel? unavailable = null;
        if (IsExportedHere && draft.Controller.Value is { IsVideoEnabled: true } controller
            && _editor.GetService<DecoderRegistry>() is { } decoders)
        {
            Rational rate = controller.VideoSettings.FrameRate.Value;
            var services = new SceneRenderServices(_editor.GetRequiredService<Beutl.Media.FontManager>(), decoders);
            if (decoders.BackgroundMattes is IBackgroundMatteAnalyzer analyzer)
            {
                foreach (BackgroundRemovalNeed need in await BackgroundRemovalPreparation.CollectAsync(Scene, range, rate, services, default))
                {
                    needs.Add(new AnalysisNeed(s_backgrounds, GetName(need.Element, need.Wanted.Subject.Path), async () =>
                    {
                        BackgroundMatteEstimate estimate = await analyzer.EstimateAsync([need.Wanted], CancellationToken.None);
                        return (estimate.MissingFrames, estimate.Time);
                    }));
                }
            }

            if (decoders.FrameInterpolation is FrameInterpolationService interpolation && (interpolation.NeedsAnalysis || !interpolation.IsAvailable))
            {
                IReadOnlyList<FrameInterpolationNeed> slow = await FrameInterpolationPreparation.CollectAsync(Scene, range, rate, services, default);
                if (interpolation.NeedsAnalysis)
                {
                    needs.AddRange(slow.Select(need => new AnalysisNeed(s_slowVideos, GetName(need.Element, need.Wanted.Video.Path), async () =>
                    {
                        FrameInterpolationEstimate estimate = await interpolation.EstimateAsync(need.Wanted, CancellationToken.None);
                        return (estimate.Missing, estimate.Time);
                    })));
                }
                else if (slow.Count > 0)
                {
                    // It exports the video as the preview shows it, which is no reason to stop.
                    unavailable = new ExportNoticeViewModel(string.Format(
                        CultureInfo.CurrentCulture, AudioStrings.NoiseReduction_VoiceUnavailable, GraphicsStrings.FrameInterpolation_OpticalFlow));
                }
            }
        }

        IReadOnlyList<AnalysisPending> pending = await FindPendingAsync(needs);
        if (version != _checkVersion || _isDisposed)
            return [];

        SetAnalysis(needs, pending, version);
        return [.. pending.Select(CreateAnalysisNotice), .. unavailable is null ? [] : new[] { unavailable }];
    }

    private static string GetName(Element element, string path)
        => element.Name.Value is { Length: > 0 } name ? name : Path.GetFileNameWithoutExtension(path);

    private void SetAnalysis(IReadOnlyList<AnalysisNeed> needs, IReadOnlyList<AnalysisPending> pending, int version)
    {
        _needs = needs;
        _pending = pending;
        _analysisVersion = version;
        UpdateAnalysisTimer();
    }

    private static async Task<IReadOnlyList<AnalysisPending>> FindPendingAsync(IReadOnlyList<AnalysisNeed> needs)
    {
        var pending = new List<AnalysisPending>();
        foreach (IGrouping<AnalysisKind, AnalysisNeed> kind in needs.GroupBy(static need => need.Kind))
        {
            var names = new List<string>();
            var total = TimeSpan.Zero;
            bool isTimed = true;
            foreach (AnalysisNeed need in kind)
            {
                (int missing, TimeSpan? time) = await need.EstimateAsync();
                if (missing == 0)
                    continue;

                names.Add(need.Name);
                if (time is { } known)
                    total += known;
                else
                    isTimed = false;
            }

            if (names.Count > 0)
                pending.Add(new AnalysisPending(kind.Key, [.. names.Distinct()], isTimed ? total : null));
        }

        return pending;
    }

    private static ExportNoticeViewModel CreateAnalysisNotice(AnalysisPending pending)
        => new(
            string.Format(
                CultureInfo.CurrentCulture, pending.Names.Length == 1 ? pending.Kind.Pending() : pending.Kind.PendingMany(), pending.Names[0]),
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
            IReadOnlyList<AnalysisNeed> needs = _needs;
            IReadOnlyList<AnalysisPending> pending = await FindPendingAsync(needs);
            if (version != _checkVersion || _isDisposed || !ReferenceEquals(needs, _needs) || needs.Count == 0)
                return;

            _pending = pending;
            ExportNoticeViewModel[] shown = [.. Notices.Where(notice => notice.IsPending)];
            ExportNoticeViewModel[] wanted = [.. pending.Select(CreateAnalysisNotice)];
            if (!shown.Select(notice => notice.Text).SequenceEqual(wanted.Select(notice => notice.Text)))
            {
                int at = shown.Length > 0 ? Notices.IndexOf(shown[0]) : Notices.Count;
                foreach (ExportNoticeViewModel notice in shown) Notices.Remove(notice);
                foreach (ExportNoticeViewModel notice in wanted) Notices.Insert(at++, notice);
            }

            if (Draft.Value is { } draft) ShowTime(draft);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not look at the analyses that an export needs.");
        }
    }

    // The time that the export takes, with the analysis that it does first.
    private void ShowTime(OutputViewModel draft)
    {
        // Another computer says itself what it takes.
        if (!IsExportedHere) return;

        TimeSpan? export = Estimate(draft);
        if (_pending.Count > 0 && _pending.All(static pending => pending.Time != null))
        {
            var analysis = TimeSpan.FromSeconds(_pending.Sum(static pending => pending.Time!.Value.TotalSeconds));
            string time = ExportFormat.About(ExportFormat.Time(analysis));
            TimeText.Value = export is { } render
                ? string.Format(ExportStrings.TimeWithAnalysis, ExportFormat.About(ExportFormat.Time(render + analysis)), time)
                : string.Format(ExportStrings.AnalysisTime, time);
            return;
        }

        TimeText.Value = export is { } only ? string.Format(ExportStrings.EstimatedTime, ExportFormat.About(ExportFormat.Time(only))) : "";
    }
}
