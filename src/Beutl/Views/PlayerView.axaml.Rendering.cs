using System.Globalization;
using Avalonia;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.ViewModels;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

// While a range is rendered before it is played, a card at the lower edge says how far that is.
public partial class PlayerView
{
    private void SubscribeRendering(PlayerViewModel viewModel)
    {
        viewModel.Rendering
            .ObserveOnUIDispatcher()
            .Subscribe(status => ShowRendering(viewModel, status))
            .DisposeWith(_disposables);
        Disposable.Create(() => RevealMotion.SetIsShown(renderingCard, false)).DisposeWith(_disposables);
    }

    private void ShowRendering(PlayerViewModel viewModel, PlayerViewModel.RenderingStatus? status)
    {
        // While the card leaves, it keeps the words it had.
        if (status is not null)
        {
            CultureInfo culture = CultureInfo.CurrentCulture;
            bool isLimit = status.Limit is not null;
            renderingText.Text = status.Limit is { } limit
                ? string.Format(culture, Strings.RenderAndPlay_PlaysUntil, viewModel.FormatTime(limit))
                : string.Format(culture, Strings.RenderAndPlay_Progress, status.Done, status.Total);
            renderingDetail.Text = isLimit ? Strings.RenderAndPlay_MemoryLimit : FormatRemaining(status.Remaining);
            renderingDetail.IsVisible = renderingDetail.Text is not null;
            renderingCancelButton.IsVisible = !isLimit;
            renderingCard.Padding = new Thickness(12, 0, isLimit ? 12 : 5, 0);
        }

        RevealMotion.SetIsShown(renderingCard, status is not null);
    }

    private static string? FormatRemaining(TimeSpan? remaining)
        => remaining is not { } time ? null
            : time < TimeSpan.FromMinutes(1)
                ? string.Format(CultureInfo.CurrentCulture, Strings.RenderAndPlay_SecondsLeft, Math.Max(1, (int)Math.Ceiling(time.TotalSeconds)))
                : string.Format(CultureInfo.CurrentCulture, Strings.RenderAndPlay_MinutesLeft, (int)Math.Ceiling(time.TotalMinutes));

    private void OnRenderingCancelClick(object? sender, RoutedEventArgs e)
        => (DataContext as PlayerViewModel)?.TryCancelRendering();
}
