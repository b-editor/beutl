using System.Globalization;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services.SettingsSync;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.HeadlessUITests;

// What the app shows when settings sync changes the UI language (#5088), over the real service.
[TestFixture, NonParallelizable]
public sealed class SettingsSyncLanguageNotifierTests
{
    // The app listens for as long as it runs: the cycle at startup can bring a language while no page is open.
    [AvaloniaTest]
    public async Task A_language_brought_by_sync_is_announced_unless_the_app_already_runs_in_it()
    {
        var server = new FakeSettingsSyncServer();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        CultureInfo running = CultureInfo.CurrentUICulture;
        CultureInfo other = CultureInfo.GetCultureInfo(running.TwoLetterISOLanguageName == "ko" ? "ja-JP" : "ko-KR");
        using SettingsSyncTestEnvironment first = new(server, time, "PC-1");
        first.Configuration.ViewConfig.UICulture.Value = other;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        using SettingsSyncTestEnvironment second = new(server, time, "PC-2");
        second.Configuration.ViewConfig.UICulture.Value = running;
        using var notifications = new NotificationCapture();
        using var notifier = new SettingsSyncLanguageNotifier(second.Service, notifications);

        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty);

        Notification shown = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Configuration.ViewConfig.UICulture.Value, Is.EqualTo(other));
            Assert.That(shown.Title, Is.EqualTo(SettingsStrings.SettingsSync));
            Assert.That(shown.Message, Is.EqualTo(SettingsStrings.SettingsSync_LanguageChanged));
            Assert.That(shown.Type, Is.EqualTo(NotificationType.Information));
        }

        // Back to the language the app runs in: there is nothing to restart for.
        first.Configuration.ViewConfig.UICulture.Value = running;
        await first.Service.SyncNowAsync();
        await second.Service.SyncNowAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            Equals(second.Configuration.ViewConfig.UICulture.Value, running)
        );
        HeadlessTestHelpers.Settle();
        Assert.That(notifications.All, Has.Count.EqualTo(1));
    }
}
