using Beutl.Editor.Components.BackgroundMattes;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // The parts of the element whose removed backgrounds are analyzed, as fractions of its length, and null while nothing is missing.
    internal ReactivePropertySlim<IReadOnlyList<(double Start, double End)>?> AnalyzedParts { get; } = new();

    // Where subjects were picked and mattes painted over, or null where nothing was.
    internal ReactivePropertySlim<ElementMatteMarks?> MatteMarks { get; } = new();

    private void InitializeBackgroundRemovalLine()
    {
        AnalyzedParts.AddTo(_disposables);
        MatteMarks.AddTo(_disposables);
        if (Timeline.EditorContext.GetService<BackgroundRemovalSession>() is not { } session)
            return;

        EventHandler changed = (_, _) => Show();
        session.Changed += changed;
        Disposable.Create(() => session.Changed -= changed).AddTo(_disposables);
        Show();

        void Show()
        {
            AnalyzedParts.Value = session.GetElementProgress(Model);
            // The same marks are no change, so they are not drawn again.
            MatteMarks.Value = session.GetElementMarks(Model);
        }
    }
}
