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
    // ポインターがマーカー上にあるときは Scale の ContextFlyout を抑制する
    private void Scale_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(Scale, out Point position) && Scale.HitTestMarker(position.X, position.Y) != null)
        {
            e.Handled = true;
        }
    }

    private void ShowMarkerEditFlyout(SceneMarker marker)
    {
        if (ViewModel == null)
            return;

        Scene scene = ViewModel.Scene;
        HistoryManager history = ViewModel.EditorContext.GetRequiredService<HistoryManager>();
        double markerX = marker.Time.Value.TimeToPixel(Scale.Scale) - Scale.Offset.X;
        MarkerEditing.ShowEditFlyout(
            marker,
            Scale,
            new Rect(markerX, 0, 1, Scale.Bounds.Height),
            history,
            () =>
            {
                scene.Markers.Remove(marker);
                history.Commit(CommandNames.RemoveMarker);
            },
            AgentReviewSession.SenderOf(ViewModel.EditorContext, marker)
        );
    }
}
