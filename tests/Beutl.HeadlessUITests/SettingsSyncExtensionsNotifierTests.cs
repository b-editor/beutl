using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services.SettingsSync;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.HeadlessUITests;

// What the app shows when settings sync finds extensions that other environments use (#5195), over the real service.
[TestFixture, NonParallelizable]
public sealed class SettingsSyncExtensionsNotifierTests
{
    [AvaloniaTest]
    public async Task Extensions_other_environments_use_are_announced_once_per_new_set_with_a_way_to_the_library()
    {
        var server = new FakeSettingsSyncServer();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        HashSet<string> library = ["Sync.One", "Sync.Two", "Sync.Three"];
        var elsewhere = new FakeSettingsSyncPackages(library);
        elsewhere.Install("Sync.One");
        elsewhere.Install("Sync.Two");
        using SettingsSyncTestEnvironment first = new(server, time, "PC-1", packages: elsewhere);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        using SettingsSyncTestEnvironment second = new(
            server,
            time,
            "PC-2",
            packages: new FakeSettingsSyncPackages(library)
        );
        using var notifications = new NotificationCapture();
        int opened = 0;
        using var notifier = new SettingsSyncExtensionsNotifier(second.Service, notifications, () => opened++);

        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty);

        Notification shown = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(shown.Title, Is.EqualTo(SettingsStrings.SettingsSync));
            Assert.That(
                shown.Message,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_ExtensionsOnOtherEnvironments, 2))
            );
            Assert.That(shown.Type, Is.EqualTo(NotificationType.Information));
            Assert.That(shown.Actions?.Select(action => action.Text), Is.EqualTo(new[] { Strings.Open }));
        }

        shown.Actions![0].Callback();
        Assert.That(opened, Is.EqualTo(1));
        await CaptureAsync(shown, "two-extensions");

        // The cycle has looked by the time it ends: the same extensions are not announced again.
        await second.Service.SyncNowAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(notifications.All, Has.Count.EqualTo(1));

        // One more on the other environment is a new set, of that one.
        elsewhere.Install("Sync.Three");
        await first.Service.SyncNowAsync();
        await second.Service.SyncNowAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => notifications.All.Count == 2);
        Assert.That(
            notifications.All.Last().Message,
            Is.EqualTo(string.Format(SettingsStrings.SettingsSync_ExtensionsOnOtherEnvironments, 1))
        );
    }

    // The notification as the main window shows it, saved when a capture is asked for.
    private static async Task CaptureAsync(Notification notification, string name)
    {
        if (!HeadlessCapture.IsRequested)
            return;

        var mainView = new MainView();
        var window = new Window
        {
            Content = mainView,
            Width = 900,
            Height = 320,
        };
        using var cancellation = new CancellationTokenSource();
        var handler = new NotificationServiceHandler(() => mainView);
        Task showing = Task.CompletedTask;
        try
        {
            window.Show();
            showing = handler.ShowCoreAsync(
                notification with
                {
                    Expiration = Timeout.InfiniteTimeSpan,
                    CancellationToken = cancellation.Token,
                }
            );
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return mainView.NotificationPanel.Children.OfType<FAInfoBar>().FirstOrDefault()
                        is { Opacity: > 0.99 };
                },
                message: "The notification did not appear."
            );
            HeadlessCapture.SaveIfRequested(window, nameof(SettingsSyncExtensionsNotifierTests), name);
        }
        finally
        {
            cancellation.Cancel();
            window.Close();
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
