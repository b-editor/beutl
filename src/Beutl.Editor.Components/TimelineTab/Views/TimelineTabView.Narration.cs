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
        narrationBar.DataContext = session;
        if (session is null) return;

        // The command is that of the editor, which the timeline knows only by its extension.
        Type editor = viewModel.EditorContext.Extension.GetType();
        NarrationMenuItem.InputGesture = GetCommandGestureExtension.GetKeyGesture(editor, NarrationSession.CommandId);
        ToolTip.SetTip(narrationBar.recordButton, CreateToolTip(Strings.Narration_Start, Strings.Narration_Record_Description, NarrationSession.CommandId, editor));
        session.Track.Subscribe(_ => ShowNarrationTrack()).DisposeWith(_disposables);
        viewModel.Options.Skip(1).Subscribe(_ => ShowNarrationTrack()).DisposeWith(_disposables);
        viewModel.LayerHeightChanged.Subscribe(_ => ShowNarrationTrack()).DisposeWith(_disposables);
        session.TrackGrown += ShowNarrationTrack;
        Disposable.Create(() => session.TrackGrown -= ShowNarrationTrack).DisposeWith(_disposables);
    }

    private void ShowNarrationTrack()
    {
        if (ViewModel is not { Narration: { } session } viewModel) return;

        NarrationTrack? track = session.Track.Value;
        float scale = viewModel.Options.Value.Scale;
        narrationTrack.Show(
            track,
            track is null ? default : new Rect(track.Start.TimeToPixel(scale), viewModel.CalculateLayerTop(track.Layer), 0, viewModel.LayerRowHeight.Value),
            MediaTime.FromSeconds(1).TimeToPixel(scale),
            ContentScroll.Offset.X,
            ContentScroll.Offset.X + ContentScroll.Viewport.Width);
    }

    // From the menu it starts where it was opened.
    private void NarrationMenuClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { Narration: { State.Value: NarrationState.Off } session } viewModel) return;

        viewModel.EditorContext.GetRequiredService<Beutl.Editor.Services.IEditorClock>().Seek(viewModel.ClickedFrame);
        _ = session.OpenAsync();
    }
}
