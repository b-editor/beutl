using Avalonia;
using Beutl.Composition;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

// The media at the present time that are still on their way from another computer.
public partial class PlayerView
{
    private const double ArrivalInset = 10;
    private const double AgentChipStep = 34;

    private void SubscribeArrivals(PlayerViewModel viewModel)
    {
        MediaArrivals arrivals = viewModel.EditViewModel.GetRequiredService<MediaArrivals>();
        IEditorClock clock = viewModel.EditViewModel.GetRequiredService<IEditorClock>();
        arrivals.Elements.Select(_ => 0)
            .Merge(clock.CurrentTime.Select(_ => 0))
            .Merge(viewModel.IsFrameOnlyView.Select(_ => 0))
            // Also when an element is moved away or switched off.
            .Merge(viewModel.AfterRendered.Select(_ => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => ShowArrival(viewModel.IsFrameOnlyView.Value ? null : FindArrival(viewModel.EditViewModel.Scene, arrivals.Elements.Value, clock.CurrentTime.Value)))
            .DisposeWith(_disposables);
        Disposable.Create(() => ShowArrival(null)).DisposeWith(_disposables);
    }

    private static MediaArrival? FindArrival(Scene scene, IReadOnlyDictionary<Element, MediaArrival> elements, MediaTime time)
    {
        if (elements.Count == 0) return null;

        SceneLayerSnapshot layers = SceneLayerSnapshot.Build(scene);
        return elements.Where(element => element.Key.IsEnabled.Value && element.Key.Range.Contains(time) && !layers.ShouldSkip(element.Key.ZIndex.Value, CompositionTarget.Graphics))
            .OrderBy(element => element.Key.ZIndex.Value).Select(element => element.Value).FirstOrDefault();
    }

    private void ShowArrival(MediaArrival? arrival)
    {
        arrivalTag.IsVisible = arrival is not null;
        if (arrival is null) return;

        arrivalText.Text = arrival.Text;
        PlaceArrival();
    }

    // What agents have changed stands in the same corner.
    private void PlaceArrival()
        => arrivalTag.Margin = new Thickness(ArrivalInset, ArrivalInset, ArrivalInset, ArrivalInset + (agentMarkOverlay.Chips.Count * AgentChipStep));
}
