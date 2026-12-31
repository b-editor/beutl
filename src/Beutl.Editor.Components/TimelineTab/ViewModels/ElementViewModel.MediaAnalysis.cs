using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.MediaAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // The parts of the element that are analyzed for what it shows, as fractions of its length, and null while nothing is missing.
    internal ReactivePropertySlim<IReadOnlyList<(double Start, double End)>?> AnalyzedParts { get; } = new();

    // Where subjects were picked and mattes painted over, or null where nothing was.
    internal ReactivePropertySlim<ElementMatteMarks?> MatteMarks { get; } = new();

    private void InitializeAnalysisLine()
    {
        AnalyzedParts.AddTo(_disposables);
        MatteMarks.AddTo(_disposables);
        var mattes = Timeline.EditorContext.GetService<BackgroundRemovalSession>();
        IMediaAnalysisSession?[] all = [mattes, Timeline.EditorContext.GetService<FrameInterpolationSession>()];
        IMediaAnalysisSession[] sessions = [.. all.OfType<IMediaAnalysisSession>()];
        if (sessions.Length == 0)
            return;

        EventHandler changed = (_, _) => Show();
        foreach (IMediaAnalysisSession session in sessions)
            session.Changed += changed;
        Disposable.Create(() =>
        {
            foreach (IMediaAnalysisSession session in sessions)
                session.Changed -= changed;
        }).AddTo(_disposables);
        Show();

        void Show()
        {
            // What needs both is done where both are.
            AnalyzedParts.Value = sessions
                .Select(session => session.GetElementProgress(Model))
                .OfType<IReadOnlyList<(double Start, double End)>>()
                .Aggregate((IReadOnlyList<(double Start, double End)>?)null, (all, parts) => all == null ? parts : Intersect(all, parts));
            // The same marks are no change, so they are not drawn again.
            MatteMarks.Value = mattes?.GetElementMarks(Model);
        }
    }

    // Both are in their order.
    private static List<(double Start, double End)> Intersect(
        IReadOnlyList<(double Start, double End)> first, IReadOnlyList<(double Start, double End)> second)
    {
        var both = new List<(double Start, double End)>();
        for (int i = 0, j = 0; i < first.Count && j < second.Count;)
        {
            double start = Math.Max(first[i].Start, second[j].Start);
            double end = Math.Min(first[i].End, second[j].End);
            if (end > start)
                both.Add((start, end));
            if (first[i].End < second[j].End)
                i++;
            else
                j++;
        }

        return both;
    }
}
