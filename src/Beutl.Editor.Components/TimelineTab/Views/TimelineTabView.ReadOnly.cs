using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Media;
using Beutl.ProjectSystem;
using Brushes = Avalonia.Media.Brushes;
using MouseFlags = Beutl.Editor.Components.Helpers.TimelineHelper.MouseFlags;

namespace Beutl.Editor.Components.TimelineTab.Views;

// A timeline that is only looked at (IReadOnlyEditorContext): it scrolls and zooms, and a press anywhere on it moves the playhead, as nothing
// on it can be picked or changed.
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
        ContentScroll.AddDisposableHandler(PointerPressedEvent, TimelinePanel_PointerPressed).DisposeWith(_disposables);
        ContentScroll.AddDisposableHandler(PointerMovedEvent, TimelinePanel_PointerMoved).DisposeWith(_disposables);
        ContentScroll.AddDisposableHandler(PointerReleasedEvent, TimelinePanel_PointerReleased).DisposeWith(_disposables);
        gridSplitter.IsVisible = false;
        vm.HeaderWidth.Value = ReadOnlyHeaderWidth;
        // There is no handle to take a layer by.
        LeftPanel.Classes.Add("read-only");
        KeepFitted(vm);
    }

    // The whole scene shows until somebody zooms or scrolls, also when the window or the scene gets another size.
    private void KeepFitted(TimelineTabViewModel viewModel)
    {
        TimelineOptions? fitted = null;
        ContentScroll.GetObservable(ScrollViewer.ViewportProperty).Select(static viewport => viewport.Width)
            .CombineLatest(viewModel.Scene.Duration.GetObservable(), static (width, length) => (Width: width, Length: length))
            .Where(static size => size.Width > 0 && size.Length > MediaTime.Zero)
            .DistinctUntilChanged()
            .TakeWhile(_ => fitted is not { } last || (viewModel.Options.Value.Scale == last.Scale && viewModel.Options.Value.Offset.X == last.Offset.X))
            .Subscribe(size =>
            {
                (float scale, double offset) = TimelineHelper.FitRange(new TimeRange(MediaTime.Zero, size.Length), size.Width, FitMargin);
                ShowView(viewModel, scale, new Avalonia.Vector(offset, ContentScroll.Offset.Y));
                fitted = viewModel.Options.Value;
            })
            .DisposeWith(_disposables);
    }

    private void PressReadOnly(TimelineTabViewModel viewModel, PointerPressedEventArgs e)
    {
        if (!e.Properties.IsLeftButtonPressed) return;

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
