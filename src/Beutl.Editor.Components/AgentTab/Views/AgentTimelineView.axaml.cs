using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Logging;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentTimelineView : UserControl
{
    public static readonly StyledProperty<double> BottomInsetProperty = AvaloniaProperty.Register<
        AgentTimelineView,
        double
    >(nameof(BottomInset));

    private static readonly ILogger s_logger = Log.CreateLogger<AgentTimelineView>();

    // How long what a click opens takes to open, and a little more.
    private static readonly TimeSpan s_openingTime = TimeSpan.FromMilliseconds(350);

    private AgentTabViewModel? _model;

    // Whether something that the user opened is still opening. See OnTimelineClick.
    private bool _opening;

    // How far the timeline still has to go to its end while it glides there. See GlideToEnd.
    private MotionSpring _toEnd;
    private bool _gliding;
    private double _glideOffset;

    /// <summary>The rows that have gone from a list of the timeline and may turn up in another: see <see cref="AgentRows"/>.</summary>
    internal Dictionary<object, AgentRows> LeavingRows { get; } = new(ReferenceEqualityComparer.Instance);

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
        // Another thread fades in as a whole.
        TimelineRows.Replaced += () => UiMotion.FadeIn(TimelineContentColumn, UiMotion.Normal);
        AgentViewModelTracker.Track<AgentTabViewModel>(this, model =>
        {
            _model?.MessageSent -= GlideToEnd;
            _model = model;
            _model?.MessageSent += GlideToEnd;
        });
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

    internal Task OpenLinkAsync(AgentMarkdownLink link) =>
        (DataContext as AgentTabViewModel)?.OpenMarkdownLinkAsync(link) ?? Task.CompletedTask;

    private async void OnCopyMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AgentMessageItem item } button)
            return;
        string text = item is AgentUserItem user ? user.CopiedText : item.Text;
        if (
            !await AgentClipboardHelper.TryCopyTextAsync(
                this,
                text,
                s_logger,
                "Could not copy the agent message to the clipboard."
            )
        )
            return;

        if (button.Content is FluentIcon icon)
            await AgentClipboardHelper.ShowCopiedAsync(icon);
    }

    private async void OnEditMessage(object? sender, RoutedEventArgs e)
    {
        if (
            sender is not Button { DataContext: AgentUserItem item } button
            || DataContext is not AgentTabViewModel model
        )
            return;
        if (
            await GoBackAsync(button, PlacementMode.BottomEdgeAlignedRight, model.AskToEditFrom(item), () =>
                model.EditFromMessageAsync(item)
            )
        )
            this.FindAncestorOfType<AgentTabView>()?.FocusComposer();
    }

    // Runs an action that takes turns out of the conversation, at once or as the menu's choice says. Returns false when the
    // user closed the menu without one.
    private static async Task<bool> GoBackAsync(
        Button button,
        PlacementMode placement,
        AgentGoBackMenu? menu,
        Func<Task> go
    )
    {
        if (menu is not null)
        {
            if (await ChooseAsync(button, placement, menu) is not { } choice)
                return false;
            go = choice;
        }
        await go();
        return true;
    }

    private static async Task<Func<Task>?> ChooseAsync(Button button, PlacementMode placement, AgentGoBackMenu menu)
    {
        var choice = new TaskCompletionSource<Func<Task>?>();
        var flyout = new MenuFlyout { Placement = placement };
        flyout.Items.Add(
            CreateChoice(Icon.ArrowUndo, menu.RevertLabel, menu.RevertDetail, menu.CanRevert, () =>
                choice.TrySetResult(menu.RevertAsync)
            )
        );
        flyout.Items.Add(
            CreateChoice(menu.KeepIcon, menu.KeepLabel, null, true, () => choice.TrySetResult(menu.KeepAsync))
        );
        flyout.Closed += (_, _) => choice.TrySetResult(null);

        // The message's actions stay while the pointer is over the menu, and Esc finds it as it does the tab's other popups.
        var footer = button
            .GetVisualAncestors()
            .OfType<StackPanel>()
            .FirstOrDefault(panel => panel.Classes.Contains("agent-message-footer"));
        footer?.Classes.Add("menu-open");
        FlyoutBase.SetAttachedFlyout(button, flyout);
        flyout.ShowAt(button);
        try
        {
            return await choice.Task;
        }
        finally
        {
            footer?.Classes.Remove("menu-open");
            button.ClearValue(FlyoutBase.AttachedFlyoutProperty);
        }
    }

    private static MenuItem CreateChoice(Icon icon, string label, string? detail, bool isEnabled, Action choose)
    {
        var text = new StackPanel { MaxWidth = 320 };
        text.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        if (detail is not null)
            text.Children.Add(
                new TextBlock
                {
                    Classes = { "agent-caption" },
                    Text = detail,
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        var item = new MenuItem
        {
            Header = text,
            Icon = new FluentIcon { Icon = icon, FontSize = 16 },
            IsEnabled = isEnabled,
        };
        AutomationProperties.SetName(item, label);
        AutomationProperties.SetHelpText(item, detail);
        item.Click += (_, _) => choose();
        return item;
    }

    private async void OnForkMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentMessageItem item } && DataContext is AgentTabViewModel model)
            await model.ForkFromMessageAsync(item);
    }

    private async void OnRetryMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentAssistantItem item } button && DataContext is AgentTabViewModel model)
            await GoBackAsync(button, PlacementMode.BottomEdgeAlignedLeft, model.AskToRetry(item), () =>
                model.RetryMessageAsync(item)
            );
    }

    private static async void OnOpenSentImage(object? sender, RoutedEventArgs e)
    {
        if (
            sender is Button { DataContext: AgentMessageAttachmentItem { Preview: { } preview } attachment } button
            && !await AgentImageLightbox.OpenAsync(button, preview)
        )
            attachment.RemoveUnavailablePreview();
    }

    private async void OnGoToSentNote(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AgentTabViewModel viewModel && sender is Button { DataContext: AgentReviewNoteItem item })
            await viewModel.OpenNoteAsync(item.Note);
    }

    private static async void OnOpenAssistantImage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentImagePreview preview } button)
            await AgentImageLightbox.OpenAsync(button, preview);
    }

    // Opening a row at the end leaves the offset where it is, so the row stays under the pointer while the rows below it move
    // down out of view, instead of the timeline following its end up. Every row opens and closes with a toggle: another
    // button, as copy, leaves the timeline following a reply that streams in.
    private void OnTimelineClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not ToggleButton { IsChecked: true })
            return;

        // Materialize the finite scroll offset before the toggle expands Extent: ScrollViewer.ScrollToEnd()
        // stores (NegativeInfinity, PositiveInfinity) as the uncoerced base value of OffsetProperty, which
        // Avalonia re-coerces to the new bottom on any Extent increase even when OnTimelineScrollChanged skips it.
        TimelineScroll.SetCurrentValue(ScrollViewer.OffsetProperty, TimelineScroll.Offset);
        _opening = true;
        UiMotion.Run(TimelineBottomInset, s_openingTime, static _ => { }, () => _opening = false);
    }

    private double EndOffset => Math.Max(TimelineScroll.Extent.Height - TimelineScroll.Viewport.Height, 0);

    private double DistanceToEnd => EndOffset - TimelineScroll.Offset.Y;

    private void OnTimelineScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, TimelineScroll))
            return;

        bool resized = e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0;
        if (!resized)
            StopGlideIfScrolled();

        if (_gliding)
        {
            // The end may have moved in this frame.
            SetGlideOffset();
        }
        else if ((e.ExtentDelta.Y > 0 && !_opening) || e.ViewportDelta.Y < 0)
        {
            double previousOffset = TimelineScroll.Offset.Y - e.OffsetDelta.Y;
            double previousBottom =
                TimelineScroll.Extent.Height - e.ExtentDelta.Y - (TimelineScroll.Viewport.Height - e.ViewportDelta.Y);
            // ScrollToEnd asks for an infinite offset, which would also go along with the next row that opens.
            if (previousBottom - previousOffset <= 24)
                TimelineScroll.Offset = TimelineScroll.Offset.WithY(EndOffset);
        }

        RevealMotion.SetIsShown(ScrollToBottomButton, !_gliding && DistanceToEnd > 48);
    }

    private void OnScrollToBottom(object? sender, RoutedEventArgs e) => GlideToEnd();

    // Scrolls to the end in a moment, wherever the end goes meanwhile, and stops where the user scrolls. Where motion is
    // reduced it is there at once.
    private void GlideToEnd()
    {
        if (DistanceToEnd <= 0 || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        if (UiMotion.IsReduced(this))
        {
            _gliding = false;
            TimelineScroll.Offset = TimelineScroll.Offset.WithY(EndOffset);
            return;
        }

        bool starts = !_gliding;
        _gliding = true;
        // From far off it comes in over the last screen.
        _toEnd.Set(Math.Min(DistanceToEnd, TimelineScroll.Viewport.Height));
        SetGlideOffset();
        RevealMotion.SetIsShown(ScrollToBottomButton, false);
        if (!starts)
            return;

        TimeSpan? last = null;
        topLevel.RequestAnimationFrame(OnFrame);

        void OnFrame(TimeSpan now)
        {
            // Ahead of the layout that would tell of it.
            StopGlideIfScrolled();
            if (!_gliding)
                return;

            if (last is { } previous && _toEnd.Step(0, now - previous))
                _gliding = false;
            last = now;
            SetGlideOffset();
            if (_gliding)
                topLevel.RequestAnimationFrame(OnFrame);
        }
    }

    private void StopGlideIfScrolled()
    {
        if (_gliding && Math.Abs(TimelineScroll.Offset.Y - _glideOffset) > 1)
            _gliding = false;
    }

    private void SetGlideOffset()
    {
        _glideOffset = Math.Max(EndOffset - Math.Round(_toEnd.Value), 0);
        TimelineScroll.Offset = TimelineScroll.Offset.WithY(_glideOffset);
    }
}
