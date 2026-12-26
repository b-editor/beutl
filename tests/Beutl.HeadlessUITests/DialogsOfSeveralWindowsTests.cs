using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Api.Clients;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dialogs;
using Beutl.Views;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// Dialogs and notifications that belong to no window, with several main windows open. The one that shows them can close while
// the others go on (#5303).
[TestFixture, NonParallelizable]
public sealed class DialogsOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [AvaloniaTest]
    public async Task A_dialog_ends_with_the_window_that_shows_it()
    {
        var window = new Window();
        window.Show();
        Task<FAContentDialogResult> answer = new FAContentDialog { CloseButtonText = "Close" }.ShowForAsync(window);
        HeadlessTestHelpers.Render(2);
        Assert.That(answer.IsCompleted, Is.False);

        window.Close();

        Assert.That(await answer.WaitAsync(s_timeout), Is.EqualTo(FAContentDialogResult.None));
    }

    // The settings, say, are a window over the main one, which takes no clicks meanwhile.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_dialog_shows_in_the_window_over_the_main_one(bool isOver)
    {
        // Every window that was activated once stays active in the headless platform.
        var main = new Window { ShowActivated = false };
        var over = new Window { ShowActivated = isOver };
        main.Show();
        over.Show(main);
        HeadlessTestHelpers.Settle();
        var dialog = new FAContentDialog { CloseButtonText = "Close" };
        try
        {
            Task<FAContentDialogResult> answer = dialog.ShowForAsync(main);
            HeadlessTestHelpers.Render(2);

            Assert.That(TopLevel.GetTopLevel(dialog), Is.SameAs(isOver ? over : main));

            dialog.Hide(FAContentDialogResult.Primary);
            Assert.That(await answer.WaitAsync(s_timeout), Is.EqualTo(FAContentDialogResult.Primary));
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_update_dialog_opens_again_after_the_window_that_showed_it_has_closed()
    {
        var update = new UpdateDialogViewModel(
            new AppUpdateResponse
            {
                LatestVersion = "2.0.0",
                Url = null,
                DownloadUrl = null,
                IsLatest = false,
                MustLatest = false,
            },
            new UpdateConfig(),
            isFlatpak: false,
            loadMetadata: static () => Task.FromResult<Beutl.Api.AssetMetadataJson?>(null)
        );
        var controller = new AppUpdateController(_ => update, TestShell.Notifications);
        Window first = new(),
            second = new();
        TopLevel? before = AppHelper.OverrideTopLevel;
        try
        {
            first.Show();
            second.Show();
            AppHelper.OverrideTopLevel = first;
            controller.StartInBackground(update.Update);
            await update.UpdateTask!.WaitAsync(s_timeout);
            AppUpdatePhase phase = update.Phase.Value;
            controller.ShowDialog();
            HeadlessTestHelpers.Render(2);
            Assert.That(ShowsUpdate(first), Is.True);

            first.Close();
            AppHelper.OverrideTopLevel = second;
            HeadlessTestHelpers.Settle();
            controller.ShowDialog();
            HeadlessTestHelpers.Render(2);

            Assert.That(ShowsUpdate(second), Is.True);
            Assert.That(update.Phase.Value, Is.EqualTo(phase), "Closing a window does not end the update.");
        }
        finally
        {
            AppHelper.OverrideTopLevel = before;
            second.Close();
        }

        static bool ShowsUpdate(Window window) => window.GetVisualDescendants().OfType<UpdateDialog>().Any();
    }

    // The dialog of a window that has just closed ends only a moment later, which must not keep the next one
    // from opening.
    [AvaloniaTest]
    public async Task The_update_dialog_opens_in_another_window_at_once_after_its_window_closes()
    {
        var update = new UpdateDialogViewModel(
            new AppUpdateResponse
            {
                LatestVersion = "2.0.0",
                Url = null,
                DownloadUrl = null,
                IsLatest = false,
                MustLatest = false,
            },
            new UpdateConfig(),
            isFlatpak: false,
            loadMetadata: static () => Task.FromResult<Beutl.Api.AssetMetadataJson?>(null)
        );
        var controller = new AppUpdateController(_ => update, TestShell.Notifications);
        Window first = new(),
            second = new();
        TopLevel? before = AppHelper.OverrideTopLevel;
        try
        {
            first.Show();
            second.Show();
            AppHelper.OverrideTopLevel = first;
            controller.StartInBackground(update.Update);
            await update.UpdateTask!.WaitAsync(s_timeout);
            controller.ShowDialog();
            Task firstEnded = controller.LastDialog;
            HeadlessTestHelpers.Render(2);
            Assert.That(UpdateDialogsIn(first), Is.EqualTo(1));

            first.Close();
            AppHelper.OverrideTopLevel = second;
            controller.ShowDialog();
            HeadlessTestHelpers.Render(2);
            Assert.That(UpdateDialogsIn(second), Is.EqualTo(1));

            // Once the first dialog has ended, asking again brings back the one that is open rather than a second.
            await firstEnded.WaitAsync(s_timeout);
            HeadlessTestHelpers.Settle();
            controller.ShowDialog();
            HeadlessTestHelpers.Render(2);
            Assert.That(UpdateDialogsIn(second), Is.EqualTo(1));
        }
        finally
        {
            AppHelper.OverrideTopLevel = before;
            second.Close();
        }

        static int UpdateDialogsIn(Window window) => window.GetVisualDescendants().OfType<UpdateDialog>().Count();
    }

    // The user can be in another window by the time a notification goes from the corner of its window to the list there.
    [AvaloniaTest]
    public async Task A_notification_stays_in_the_window_that_shows_it()
    {
        MainView first = new(),
            second = new(),
            current = first;
        Window[] windows = [new() { Content = first }, new() { Content = second }];
        var handler = new NotificationServiceHandler(() => current);
        try
        {
            foreach (Window window in windows)
                window.Show();
            using var ended = new CancellationTokenSource();
            Task expiring = handler.ShowCoreAsync(
                new Notification("Title", "Message", Expiration: TimeSpan.FromMilliseconds(200))
            );
            Task lasting = handler.ShowCoreAsync(
                new Notification("Title", "Message", Expiration: Timeout.InfiniteTimeSpan)
                {
                    CancellationToken = ended.Token,
                }
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => first.NotificationPanel.Children.Count == 2, s_timeout);

            current = second;
            await expiring.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(first.NotificationPanel.Children, Has.Count.EqualTo(1));
                Assert.That(first.HiddenNotificationPanel.Children, Has.Count.EqualTo(1));
                Assert.That(
                    second.NotificationPanel.Children.Concat(second.HiddenNotificationPanel.Children),
                    Is.Empty
                );
                Assert.That(lasting.IsCompleted, Is.False);
            });

            // One that would last goes with its window, so that nothing holds that window.
            windows[0].Close();
            await lasting.WaitAsync(s_timeout);
        }
        finally
        {
            foreach (Window window in windows)
                window.Close();
        }
    }
}
