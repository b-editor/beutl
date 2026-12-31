using System.Numerics;
using Avalonia;
using Avalonia.Interactivity;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    // What showing the whole timeline took the place of.
    private (float Scale, double OffsetX)? _viewBeforeWhole;

    private void InitializeOverview()
    {
        // It lies over the timeline, which scrolls and zooms there as well.
        Overview.AddHandler(PointerWheelChangedEvent, (sender, e) =>
        {
            Overview.StayShut();
            ContentScroll_PointerWheelChanged(sender, e);
        }, RoutingStrategies.Tunnel);
        Overview.AddHandler(PointerTouchPadGestureMagnifyEvent, OnTimelineMagnify);

        Thickness margin = selectionBar.Margin;
        Overview.GetObservable(TimelineOverview.OpennessProperty)
            .Subscribe(openness => selectionBar.Margin = noticeCard.Margin = new Thickness(
                margin.Left, margin.Top, margin.Right, margin.Bottom + (openness * (TimelineOverview.OpenHeight - TimelineOverview.LineReach))));
    }

    private void AttachOverview(TimelineTabViewModel viewModel)
    {
        _viewBeforeWhole = null;
        Overview.Attach(viewModel, (scale, offsetX) => ShowFromOverview(viewModel, scale, offsetX), shown => ToggleWholeTimeline(viewModel, shown));
    }

    private void ShowFromOverview(TimelineTabViewModel viewModel, float scale, double offsetX)
    {
        // It takes over from a scroll or a zoom that is under way.
        _zoomMotion = null;
        _scrollCts?.Cancel();
        TimelineOptions options = viewModel.Options.Value;
        viewModel.Options.Value = options with { Scale = scale, Offset = new Vector2((float)offsetX, options.Offset.Y) };
    }

    // Shows all of the timeline, and what was shown before when it already does.
    private void ToggleWholeTimeline(TimelineTabViewModel viewModel, TimelineOptions shown)
    {
        (float scale, double offsetX) = TimelineHelper.FitRange(
            new TimeRange(MediaTime.Zero, viewModel.GetContentEnd()), ContentScroll.Viewport.Width, FitMargin);
        if (Math.Abs(shown.Scale - scale) > scale * 1e-3 || Math.Abs(shown.Offset.X - offsetX) > 1)
            _viewBeforeWhole = (shown.Scale, shown.Offset.X);
        else if (_viewBeforeWhole is { } before)
            (scale, offsetX) = before;

        _scrollTask = ZoomTimelineTo(viewModel, scale, new Avalonia.Vector(offsetX, ContentScroll.Offset.Y));
    }
}
