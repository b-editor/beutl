using Avalonia.Input;
using Avalonia.Media;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.Views;

namespace Beutl.Editor.Components.TimelineTab.Views;

// A timeline that is only looked at (IReadOnlyEditorContext): it scrolls and zooms, and nothing on it can be picked or changed.
public sealed partial class TimelineTabView
{
    // Wide enough for the names of the layers, and never for the buttons beside them.
    private const double ReadOnlyHeaderWidth = 96;

    private bool _isReadOnly;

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
        // Nothing plays here. This takes the place of the binding to the resource, which would come back when it is only cleared.
        Scale.Bind(TimelineBarsControl.SeekBarBrushProperty, Observable.Return<IBrush?>(null));
        overlay.Bind(TimelineBarsControl.SeekBarBrushProperty, Observable.Return<IBrush?>(null));
        vm.HeaderWidth.Value = ReadOnlyHeaderWidth;
        // There is no handle to take a layer by.
        LeftPanel.Classes.Add("read-only");
        vm.FitAll.Execute();
    }
}
