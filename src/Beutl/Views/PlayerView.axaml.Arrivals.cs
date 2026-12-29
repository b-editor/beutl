using Avalonia;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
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
        arrivals.Elements.CombineLatest(clock.CurrentTime, viewModel.IsFrameOnlyView, (elements, time, isFrameOnly) => isFrameOnly || elements.Count == 0
                ? null
                : elements.Where(element => element.Key.Range.Contains(time)).OrderBy(element => element.Key.ZIndex.Value).Select(element => element.Value).FirstOrDefault())
            .DistinctUntilChanged()
            .ObserveOnUIDispatcher()
            .Subscribe(ShowArrival)
            .DisposeWith(_disposables);
        Disposable.Create(() => ShowArrival(null)).DisposeWith(_disposables);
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
