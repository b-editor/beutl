using Avalonia;
using Avalonia.Interactivity;
using Avalonia.Media;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView
{
    // A part beside a folded group stays wide enough to take the pointer.
    private const double MinTailWidth = 3;

    // More than a row is high.
    private const double TailClipHeight = 100;

    // Beside a folded group, the view is cut to the parts of the element that are there.
    private void InitializeFolding()
    {
        this.GetObservable(DataContextProperty)
            .Select(context =>
                context is ElementViewModel viewModel
                    ? viewModel.ShownTail.CombineLatest(viewModel.Width, CreateTailClip)
                    : Observable.ReturnThenNever<Geometry?>(null)
            )
            .Switch()
            .Subscribe(clip => border.Clip = clip);
    }

    private static Geometry? CreateTailClip(FoldedTail? tail, double width)
    {
        if (tail is null)
            return null;

        var geometry = new GeometryGroup();
        foreach ((double start, double end) in tail.Parts)
        {
            double from = start * width;
            double to = end * width;
            // A short one grows into the bar, away from the time the element does not have.
            if (to - from < MinTailWidth && start == 0)
                to = from + MinTailWidth;
            else if (to - from < MinTailWidth)
                from = to - MinTailWidth;
            geometry.Children.Add(new RectangleGeometry(new Rect(from, 0, to - from, TailClipHeight)));
        }

        return geometry;
    }

    private void FoldClick(object? sender, RoutedEventArgs e) => ViewModel.ToggleFold();
}
