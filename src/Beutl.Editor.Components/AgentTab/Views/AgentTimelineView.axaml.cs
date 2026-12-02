using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentTimelineView : UserControl
{
    public static readonly StyledProperty<double> BottomInsetProperty =
        AvaloniaProperty.Register<AgentTimelineView, double>(nameof(BottomInset));

    private static readonly ILogger s_logger = Log.CreateLogger<AgentTimelineView>();

    // Whether the next layout is the one a click in the timeline asked for. See OnTimelineClick.
    private bool _clickLayout;

    /// <summary>
    /// Height of the composer deck that overlays the bottom of this view. The scrollable
    /// content and the scroll-to-bottom button reserve this much space so neither is hidden
    /// behind the fixed composer.
    /// </summary>
    public double BottomInset
    {
        get => GetValue(BottomInsetProperty);
        set => SetValue(BottomInsetProperty, value);
    }

    public AgentTimelineView()
    {
        InitializeComponent();
        AddHandler(Button.ClickEvent, OnTimelineClick, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BottomInsetProperty)
            return;

        double inset = BottomInset;
        if (TimelineBottomInset is not null)
            TimelineBottomInset.Height = inset;
        if (ScrollToBottomInset is not null)
            ScrollToBottomInset.Height = inset;
    }

    internal Task OpenLinkAsync(AgentMarkdownLink link)
        => (DataContext as AgentTabViewModel)?.OpenMarkdownLinkAsync(link) ?? Task.CompletedTask;

    private async void OnCopyMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentMessageItem item })
            await AgentClipboardHelper.TryCopyTextAsync(this, item.Text, s_logger, "Could not copy the agent message to the clipboard.");
    }

    private async void OnEditMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentUserItem item } && DataContext is AgentTabViewModel model)
        {
            await model.EditFromMessageAsync(item);
            this.FindAncestorOfType<AgentTabView>()?.FocusComposer();
        }
    }

    private async void OnForkMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentMessageItem item } && DataContext is AgentTabViewModel model)
            await model.ForkFromMessageAsync(item);
    }

    private async void OnRetryMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentAssistantItem item } && DataContext is AgentTabViewModel model)
            await model.RetryMessageAsync(item);
    }

    private static async void OnOpenSentImage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentMessageAttachmentItem { Preview: { } preview } attachment } button
            && !await AgentImageLightbox.OpenAsync(button, preview))
            attachment.RemoveUnavailablePreview();
    }

    private static async void OnOpenAssistantImage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentImagePreview preview } button)
            await AgentImageLightbox.OpenAsync(button, preview);
    }

    // A row the user opens or closes is the only change the timeline moves for; what the agent adds, folds or streams
    // shows at once. Opening a row at the end leaves the offset where it is, so the row stays under the pointer while the
    // rows below it move down out of view instead of the whole timeline jumping up. Closing one there brings the content
    // down as far as the rows below it move up, so they stay on screen (AnimatesClamps), where a clamp that something
    // else causes, as a composer that shrinks, jumps. Both hold until the frame after the one that lays the click out. Every
    // row opens and closes with a toggle: another button, as copy, leaves the timeline following a reply that streams in.
    private void OnTimelineClick(object? sender, RoutedEventArgs e)
    {
        if (_clickLayout || e.Source is not ToggleButton || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        // Materialize the finite scroll offset before the toggle expands Extent: ScrollViewer.ScrollToEnd()
        // stores (NegativeInfinity, PositiveInfinity) as the uncoerced base value of OffsetProperty, which
        // Avalonia re-coerces to the new bottom on any Extent increase even when OnTimelineScrollChanged skips it.
        TimelineScroll.SetCurrentValue(ScrollViewer.OffsetProperty, TimelineScroll.Offset);
        _clickLayout = true;
        ImplicitMotion.SetAnimatesClamps(TimelineScroll, true);
        topLevel.RequestAnimationFrame(_ => topLevel.RequestAnimationFrame(_ =>
        {
            _clickLayout = false;
            ImplicitMotion.SetAnimatesClamps(TimelineScroll, false);
        }));
    }

    private void OnTimelineScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, TimelineScroll))
            return;

        if ((e.ExtentDelta.Y > 0 && !_clickLayout) || e.ViewportDelta.Y < 0)
        {
            double previousOffset = TimelineScroll.Offset.Y - e.OffsetDelta.Y;
            double previousBottom = TimelineScroll.Extent.Height - e.ExtentDelta.Y
                - (TimelineScroll.Viewport.Height - e.ViewportDelta.Y);
            if (previousBottom - previousOffset <= 24)
                ScrollToEnd();
        }
        ScrollToBottomButton.IsVisible = TimelineScroll.Extent.Height - TimelineScroll.Viewport.Height - TimelineScroll.Offset.Y > 48;
    }

    private void OnScrollToBottom(object? sender, RoutedEventArgs e)
    {
        if (ScrollToBottomButton.IsVisible)
        {
            ScrollToEnd();
            ScrollToBottomButton.IsVisible = false;
        }
    }

    // Writes a finite bottom offset instead of calling ScrollViewer.ScrollToEnd(), whose uncoerced
    // PositiveInfinity value would silently pull Offset down whenever Extent later grows (e.g. expanding a turn).
    private void ScrollToEnd()
    {
        double bottom = Math.Max(TimelineScroll.Extent.Height - TimelineScroll.Viewport.Height, 0);
        TimelineScroll.Offset = new Vector(TimelineScroll.Offset.X, bottom);
    }
}
