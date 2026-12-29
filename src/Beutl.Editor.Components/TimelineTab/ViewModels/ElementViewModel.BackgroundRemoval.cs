using Beutl.Editor.Components.BackgroundMattes;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // The parts of the element whose removed backgrounds are analyzed, as fractions of its length, and null while nothing is missing.
    internal ReactivePropertySlim<IReadOnlyList<(double Start, double End)>?> AnalyzedParts { get; } = new();

    // Where the frames that have clicks which pick subjects are, as fractions of the element's length.
    internal ReactivePropertySlim<IReadOnlyList<double>?> PickedAt { get; } = new();

    private void InitializeBackgroundRemovalLine()
    {
        AnalyzedParts.AddTo(_disposables);
        PickedAt.AddTo(_disposables);
        if (Timeline.EditorContext.GetService<BackgroundRemovalSession>() is not { } session)
            return;

        EventHandler changed = (_, _) => Show();
        session.Changed += changed;
        Disposable.Create(() => session.Changed -= changed).AddTo(_disposables);
        Show();

        void Show()
        {
            AnalyzedParts.Value = session.GetElementProgress(Model);
            // The same marks in another list are no change, so they are not drawn again.
            IReadOnlyList<double>? picks = session.GetElementPicks(Model);
            if (picks is null || PickedAt.Value is not { } shown || !shown.SequenceEqual(picks))
                PickedAt.Value = picks;
        }
    }
}
