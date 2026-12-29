using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class NotificationLayoutTests
{
    [AvaloniaTest]
    public async Task A_button_with_a_long_text_has_several_lines()
    {
        var mainView = new MainView();
        var window = new Window { Content = mainView, Width = 500, Height = 520 };
        using var cancellation = new CancellationTokenSource();
        Task shown = Task.CompletedTask;
        try
        {
            window.Show();
            shown = new NotificationServiceHandler(() => mainView).ShowCoreAsync(new Notification(
                "Title", "Message", Expiration: Timeout.InfiniteTimeSpan, Actions: [new("Use the version on the computer in the editing room", () => { })])
            {
                CancellationToken = cancellation.Token,
            });
            HeadlessTestHelpers.Render(3);

            FAInfoBar bar = mainView.NotificationPanel.Children.OfType<FAInfoBar>().Single();
            Button button = ((WrapPanel)bar.ActionButton!).Children.OfType<Button>().Single();
            TextBlock text = button.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.That(text.TextLayout.TextLines, Has.Count.GreaterThan(1));
            Assert.That(RelativeBounds(button, bar).Right, Is.LessThan(bar.Bounds.Width));
        }
        finally
        {
            cancellation.Cancel();
            await shown;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Close_button_stays_at_top_right_on_tall_notifications()
    {
        var mainView = new MainView();
        var window = new Window { Content = mainView, Width = 500, Height = 520 };
        using var cancellation = new CancellationTokenSource();
        var handler = new NotificationServiceHandler(() => mainView);

        var shortNotice = new Notification("Short title", "Short message", Expiration: Timeout.InfiniteTimeSpan)
        {
            CancellationToken = cancellation.Token,
        };
        var longNotice = new Notification(
            "Long notification title",
            "This is a much longer notification message that wraps across multiple lines inside the notification card.",
            Expiration: Timeout.InfiniteTimeSpan)
        {
            CancellationToken = cancellation.Token,
        };
        var actionNotice = new Notification(
            "With actions",
            "A notification with an action button and a longer message that wraps onto multiple lines.",
            Expiration: Timeout.InfiniteTimeSpan,
            Actions: [new("Action", () => { }), new("Second Action", () => { })])
        {
            CancellationToken = cancellation.Token,
        };

        Task t1 = Task.CompletedTask;
        Task t2 = Task.CompletedTask;
        Task t3 = Task.CompletedTask;
        try
        {
            window.Show();
            t1 = handler.ShowCoreAsync(shortNotice);
            t2 = handler.ShowCoreAsync(longNotice);
            t3 = handler.ShowCoreAsync(actionNotice);

            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return mainView.NotificationPanel.Children.Count == 3
                    && mainView.NotificationPanel.Children.OfType<FAInfoBar>().All(b => b.Opacity > 0.99);
            }, message: "Notifications did not appear.");

            HeadlessTestHelpers.Render();

            FAInfoBar shortBar = FindBar(mainView.NotificationPanel, shortNotice);
            FAInfoBar longBar = FindBar(mainView.NotificationPanel, longNotice);
            FAInfoBar actionBar = FindBar(mainView.NotificationPanel, actionNotice);

            Assert.That(longBar.Bounds.Height, Is.GreaterThan(shortBar.Bounds.Height));
            Assert.That(actionBar.Bounds.Height, Is.GreaterThan(longBar.Bounds.Height));

            Rect shortCloseRect = RelativeBounds(FindCloseButton(shortBar), shortBar);
            foreach (FAInfoBar bar in new[] { shortBar, longBar, actionBar })
            {
                Button closeButton = FindCloseButton(bar);
                Ellipse icon = bar.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "IconBackground");
                Rect closeRect = RelativeBounds(closeButton, bar);
                Rect iconRect = RelativeBounds(icon, bar);

                Assert.Multiple(() =>
                {
                    Assert.That(closeButton.VerticalAlignment, Is.EqualTo(VerticalAlignment.Top));
                    Assert.That(closeButton.HorizontalAlignment, Is.EqualTo(HorizontalAlignment.Right));
                    Assert.That(closeRect.Y, Is.EqualTo(shortCloseRect.Y).Within(1.0));
                    Assert.That(closeRect.Center.Y, Is.EqualTo(iconRect.Center.Y).Within(1.0));
                    Assert.That(bar.Bounds.Width - closeRect.Right, Is.LessThan(12.0));
                });
            }
        }
        finally
        {
            cancellation.Cancel();
            window.Close();
            await Task.WhenAll(t1, t2, t3).WaitAsync(TestLimits.Hang);
        }
    }

    [AvaloniaTest]
    public async Task Close_button_stays_at_top_right_in_hidden_notification_flyout()
    {
        var mainView = new MainView();
        var window = new Window { Content = mainView, Width = 900, Height = 520 };
        using var cancellation = new CancellationTokenSource();
        var handler = new NotificationServiceHandler(() => mainView);

        var longNotice = new Notification(
            "Archived notification",
            "This notification expires immediately into the hidden notification flyout and wraps across multiple lines.",
            Expiration: TimeSpan.Zero)
        {
            CancellationToken = cancellation.Token,
        };

        Task showing = Task.CompletedTask;
        PopupFlyoutBase? flyout = null;
        try
        {
            window.Show();
            showing = handler.ShowCoreAsync(longNotice);

            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return mainView.HiddenNotificationPanel.Children.Count == 1;
            }, message: "Notification did not move to HiddenNotificationPanel.");

            Button bell = mainView.FindControl<Button>("OpenNotificationsButton")!;
            flyout = (PopupFlyoutBase)bell.Flyout!;
            flyout.ShowAt(bell);

            FAInfoBar bar = FindBar(mainView.HiddenNotificationPanel, longNotice);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return bar.Bounds.Height > 60
                    && bar.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "CloseButton" && b.Bounds.Height > 0);
            }, message: "Hidden notification did not lay out inside the flyout.");

            Button closeButton = FindCloseButton(bar);
            Ellipse icon = bar.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "IconBackground");
            Rect closeRect = RelativeBounds(closeButton, bar);
            Rect iconRect = RelativeBounds(icon, bar);

            Assert.Multiple(() =>
            {
                Assert.That(closeButton.VerticalAlignment, Is.EqualTo(VerticalAlignment.Top));
                Assert.That(closeButton.HorizontalAlignment, Is.EqualTo(HorizontalAlignment.Right));
                Assert.That(closeRect.Center.Y, Is.EqualTo(iconRect.Center.Y).Within(1.0));
                Assert.That(bar.Bounds.Width - closeRect.Right, Is.LessThan(12.0));
            });
        }
        finally
        {
            flyout?.Hide();
            cancellation.Cancel();
            window.Close();
            await showing.WaitAsync(TestLimits.Hang);
        }
    }

    private static FAInfoBar FindBar(StackPanel panel, Notification notification)
        => panel.Children.OfType<FAInfoBar>().Single(b => ReferenceEquals(b.DataContext, notification));

    private static Button FindCloseButton(FAInfoBar bar)
        => bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CloseButton");

    private static Rect RelativeBounds(Visual control, Visual relativeTo)
    {
        Point topLeft = control.TranslatePoint(default, relativeTo)
            ?? throw new InvalidOperationException($"Could not translate {control.GetType().Name} to {relativeTo.GetType().Name}.");
        return new Rect(topLeft, control.Bounds.Size);
    }
}
