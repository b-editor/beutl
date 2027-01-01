using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    // A marker has a menu of its own, in place of the ruler's.
    private void Scale_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(Scale, out Point position)
            && Scale.HitTestMarker(position.X, position.Y) is { } marker)
        {
            e.Handled = true;
            if (!_isReadOnly && ViewModel is not null)
                MarkerEditing.ShowMenu(Scale, () => ShowMarkerEditFlyout(marker), () => RemoveMarker(marker));
            return;
        }

        ShowRulerMenu(e);
    }

    private void RemoveMarker(SceneMarker marker)
    {
        if (ViewModel is not { } viewModel || !viewModel.Scene.Markers.Remove(marker)) return;
        viewModel.EditorContext.GetRequiredService<HistoryManager>().Commit(CommandNames.RemoveMarker);
    }

    private void ShowMarkerEditFlyout(SceneMarker marker)
    {
        if (ViewModel == null || !ViewModel.Scene.Markers.Contains(marker)) return;

        HistoryManager history = ViewModel.EditorContext.GetRequiredService<HistoryManager>();
        double markerX = marker.Time.Value.TimeToPixel(Scale.Scale) - Scale.Offset.X;
        MarkerEditing.ShowEditFlyout(marker, Scale, new Rect(markerX, 0, 1, Scale.Bounds.Height), history, () => RemoveMarker(marker), AgentReviewSession.SenderOf(ViewModel.EditorContext, marker));
    }
}
