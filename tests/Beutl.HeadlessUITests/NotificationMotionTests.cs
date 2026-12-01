using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Beutl.Controls;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class NotificationMotionTests
{
    // A notification that expires plays its exit animation in place, and only then is it removed. The one below it
    // stays put meanwhile, and then slides up into the gap instead of jumping.
    [AvaloniaTest]
    public async Task The_notification_below_one_that_expires_slides_up_after_the_exit_animation()
    {
        var mainView = new MainView();
        var window = new Window { Content = mainView, Width = 900, Height = 520 };
        using var cancellation = new CancellationTokenSource();
        var handler = new NotificationServiceHandler(() => mainView);
        var expiring = new Notification("Expiring", "Message", Expiration: TimeSpan.FromSeconds(1));
        var staying = new Notification("Staying", "Message", Expiration: Timeout.InfiniteTimeSpan)
        {
            CancellationToken = cancellation.Token,
        };
        Task first = Task.CompletedTask;
        Task second = Task.CompletedTask;
        try
        {
            window.Show();
            first = handler.ShowCoreAsync(expiring);
            second = handler.ShowCoreAsync(staying);
            FAInfoBar above = await Bar(expiring);
            FAInfoBar below = await Bar(staying);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return ImplicitMotion.IsActive(below) && below.Opacity > 0.99;
            }, message: "The lower notification did not finish appearing or does not move with its layout.");
            // Slow and marked red, so a frame right after the move shows where it is drawn.
            ImplicitMotion.SetDuration(below, TimeSpan.FromSeconds(10));
            var marker = new Border { Height = 8, Background = Brushes.Red };
            below.Content = marker;
            HeadlessTestHelpers.Render();
            double top = below.Bounds.Y;
            int drawnTop = DrawnTop(window, marker);
            Assert.That(drawnTop, Is.GreaterThanOrEqualTo(0), "The lower notification is not drawn.");

            await HeadlessTestHelpers.WaitUntilAsync(() => !above.IsOpen, message: "The upper notification did not expire.");
            HeadlessTestHelpers.Render();
            Assert.That(mainView.NotificationPanel.Children, Does.Contain(above), "It was removed before its exit animation.");
            Assert.That(below.Bounds.Y, Is.EqualTo(top), "The lower notification moved during the exit animation.");

            await HeadlessTestHelpers.WaitUntilAsync(() => !mainView.NotificationPanel.Children.Contains(above),
                message: "The upper notification was not removed.");
            HeadlessTestHelpers.Render();
            double newTop = below.Bounds.Y;
            Assert.That(newTop, Is.LessThan(top));
            int drawn = DrawnTop(window, marker);
            Assert.That(drawn, Is.GreaterThan(drawnTop - (top - newTop) / 2),
                $"The lower notification jumped up: drawn at {drawn}, from {drawnTop}, laid out {top - newTop} higher.");
        }
        finally
        {
            cancellation.Cancel();
            window.Close();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        }

        async Task<FAInfoBar> Bar(Notification notification)
        {
            FAInfoBar? bar = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                bar = mainView.NotificationPanel.Children.OfType<FAInfoBar>()
                    .FirstOrDefault(b => ReferenceEquals(b.DataContext, notification));
                return bar != null;
            }, message: $"{notification.Title} was not shown.");
            return bar!;
        }
    }

    // The top row of the red marker in a new frame, down its middle.
    private static int DrawnTop(Window window, Border marker)
    {
        HeadlessTestHelpers.Render();
        using WriteableBitmap frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("The window has not rendered a frame.");
        Point center = HeadlessTestHelpers.Center(marker, window);
        for (int y = 0; y < frame.PixelSize.Height; y++)
        {
            (int r, int g, int b) = HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)center.X, y));
            if (r > 200 && g < 60 && b < 60) return y;
        }

        return -1;
    }
}
