using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Narration;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    private void SubscribeNarration(TimelineTabViewModel viewModel)
    {
        NarrationSession? session = viewModel.Narration;
        NarrationMenuItem.IsVisible = session is not null;
        ShowOptionalButtons();
        narrationBar.DataContext = session;
        if (session is null) return;

        session.State.Subscribe(state => NarrationButton.IsChecked = state != NarrationState.Off).DisposeWith(_disposables);
        session.State.Subscribe(state => NarrationButton.Classes.Set("live", state is NarrationState.Counting or NarrationState.Recording)).DisposeWith(_disposables);
        session.Track.Subscribe(_ => ShowNarrationTrack()).DisposeWith(_disposables);
        viewModel.Options.Skip(1).Subscribe(_ => ShowNarrationTrack()).DisposeWith(_disposables);
        viewModel.LayerHeightChanged.Subscribe(_ => ShowNarrationTrack()).DisposeWith(_disposables);
        session.TrackGrown += ShowNarrationTrack;
        Disposable.Create(() => session.TrackGrown -= ShowNarrationTrack).DisposeWith(_disposables);
    }

    // Those that a narrow header has no room for.
    private void ShowOptionalButtons()
    {
        double width = PaneScroll.Bounds.Width;
        bool hasNarration = ViewModel?.Narration is not null;
        NarrationButton.IsVisible = hasNarration && width >= SearchMarkersMinHeaderWidth;
        SearchMarkersButton.IsVisible = width >= SearchMarkersMinHeaderWidth + (hasNarration ? ToolBarButtonWidth : 0);
    }

    private void ShowNarrationTrack()
    {
        if (ViewModel is not { Narration: { } session } viewModel) return;

        NarrationTrack? track = session.Track.Value;
        float scale = viewModel.Options.Value.Scale;
        narrationTrack.Show(
            track,
            track is null ? default : new Rect(track.Start.TimeToPixel(scale), viewModel.CalculateLayerTop(track.Layer), 0, viewModel.LayerRowHeight.Value),
            MediaTime.FromSeconds(1).TimeToPixel(scale));
    }

    // The session says what the button shows.
    private void NarrationClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ToggleNarration();
        NarrationButton.IsChecked = ViewModel?.Narration?.State.Value is not (null or NarrationState.Off);
    }

    // From the menu it starts where it was opened.
    private void NarrationMenuClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { Narration: { State.Value: NarrationState.Off } session } viewModel) return;

        viewModel.EditorContext.GetRequiredService<Beutl.Editor.Services.IEditorClock>().Seek(viewModel.ClickedFrame);
        _ = session.OpenAsync();
    }
}
