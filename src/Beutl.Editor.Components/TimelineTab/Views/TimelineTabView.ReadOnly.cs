using Avalonia.Input;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Media;
using Brushes = Avalonia.Media.Brushes;
using MouseFlags = Beutl.Editor.Components.Helpers.TimelineHelper.MouseFlags;

namespace Beutl.Editor.Components.TimelineTab.Views;

// A timeline that is only looked at (IReadOnlyEditorContext): it scrolls and zooms, and its ruler moves the playhead. Nothing on it can be
// picked or changed.
public sealed partial class TimelineTabView
{
    // Wide enough for the names of the layers, and never for the buttons beside them.
    private const double ReadOnlyHeaderWidth = 96;

    private bool _isReadOnly;
    // The first view of it needs no way there, which a playhead that moves would stop.
    private bool _fitsAtOnce;

    private void MakeReadOnly(TimelineTabViewModel vm)
    {
        _isReadOnly = true;
        LeftPanel.IsHitTestVisible = false;
        TimelinePanel.IsHitTestVisible = false;
        TimelinePanel.ContextFlyout = null;
        Scale.ContextFlyout = null;
        DragDrop.SetAllowDrop(TimelinePanel, false);
        // What is over the elements goes to the scroll viewer, which has no ground of its own.
        ContentScroll.Background = Brushes.Transparent;
        gridSplitter.IsVisible = false;
        vm.HeaderWidth.Value = ReadOnlyHeaderWidth;
        // There is no handle to take a layer by.
        LeftPanel.Classes.Add("read-only");
        _fitsAtOnce = true;
        vm.FitAll.Execute();
    }

    private void PressReadOnlyRuler(TimelineTabViewModel viewModel, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(RulerBar).Properties.IsLeftButtonPressed) return;

        _mouseFlag = MouseFlags.SeekBarPressed;
        SeekReadOnly(viewModel, e);
    }

    private void SeekReadOnly(TimelineTabViewModel viewModel, PointerEventArgs e)
    {
        MediaTime time = e.GetPosition(TimelinePanel).X.PixelToTime(viewModel.Options.Value.Scale)
            .RoundToFrame(viewModel.Scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        viewModel.Seek(time < MediaTime.Zero ? MediaTime.Zero : time);
    }
}
