using Avalonia;
using Avalonia.Threading;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    // The readout of a key stays until it is read, as there is no release that ends it.
    private readonly DispatcherTimer _editPointReadout = new() { Interval = TimeSpan.FromSeconds(2.2) };
    private object? _shownEditPointMove;

    private void ShowEditPointMoves(TimelineTabViewModel vm)
    {
        vm.EditPointMoved += OnEditPointMoved;
        Disposable.Create(() => vm.EditPointMoved -= OnEditPointMoved).DisposeWith(_disposables);
        vm.EditPoint.Subscribe(_ => EndEditPointReadout()).DisposeWith(_disposables);

        async void OnEditPointMoved(EditPointMove move)
        {
            object shown = _shownEditPointMove = new object();
            double x = move.Point.Time.TimeToPixel(vm.Options.Value.Scale);
            int layer = LowestLayer(vm, move.Point);
            bool isInView = x >= ContentScroll.Offset.X && x <= ContentScroll.Offset.X + ContentScroll.Viewport.Width;
            if (!isInView) _scrollTask = ScrollTimelinePosition(new TimeRange(move.Point.Time, new MediaTime(1)), layer);
            Show(move, x, layer);
            if (isInView) return;

            await _scrollTask;
            if (ViewModel == vm && _shownEditPointMove == shown) Show(move, x, layer);
        }

        void Show(EditPointMove move, double x, int layer)
        {
            double y = vm.CalculateLayerTop(layer) + vm.LayerRowHeight.Value;
            x = Math.Clamp(x, ContentScroll.Offset.X, ContentScroll.Offset.X + ContentScroll.Viewport.Width);
            string change = vm.FormatTime(move.Change < MediaTime.Zero ? -move.Change : move.Change);
            string sign = move.Change < MediaTime.Zero ? "-" : move.Change > MediaTime.Zero ? "+" : "";
            _dragReadoutOwner = null;
            overlay.SetDragReadout((new Point(x, y) - ContentScroll.Offset, sign + change, move.Details), move.IsStopped);
            _editPointReadout.Stop();
            _editPointReadout.Start();
        }
    }

    private static int LowestLayer(TimelineTabViewModel vm, EditPoint point)
    {
        int layer = point.Element.ZIndex.Value;
        if (point.Resolve(vm.Scene) is not { } parts) return layer;

        foreach (Element element in parts.Edges.Concat(parts.Pairs.Select(pair => pair.Front)))
            layer = Math.Max(layer, element.ZIndex.Value);
        return layer;
    }

    private void EndEditPointReadout()
    {
        _editPointReadout.Stop();
        _shownEditPointMove = null;
        if (_dragReadoutOwner is not null) return;

        overlay.SetDragReadout(null);
        ViewModel?.SetEditPointStopped(false);
    }
}
