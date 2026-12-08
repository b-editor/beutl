using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// What a start tells the user is for the main window that opens first, and does not come again in the others (#5305).
[TestFixture, NonParallelizable]
public sealed class StartupNoticesOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task The_notices_come_once_in_the_window_that_opens_first(bool oldestFirst)
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        using var made = new MainWindows(windows.App, lifetime: null, static () => new MacWindow(), static _ => Disposable.Empty);
        Window oldest = made.CreateWindow(windows.First), newest = made.CreateWindow(windows.Second);
        (Window first, Window second) = oldestFirst ? (oldest, newest) : (newest, oldest);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using IDisposable start = StartAfterAnUpdate(TestShell.Configuration);
        string releaseNotes = string.Format(MessageStrings.UpdatedToVersion_Title, BeutlApplication.Version);
        try
        {
            first.Show();
            FAContentDialog? version = null;
            await HeadlessTestHelpers.WaitUntilAsync(() => (version = FindVersionNotice(first)) is not null, s_timeout);
            second.Show();
            HeadlessTestHelpers.Render(2);
            Assert.That(FindVersionNotice(second), Is.Null);

            // The release notes wait until the user has read that the version is another one.
            version!.Hide();
            await HeadlessTestHelpers.WaitUntilAsync(() => Count(releaseNotes) != 0, s_timeout);
            // Long enough for what the other window would show.
            await Task.Delay(300);
            HeadlessTestHelpers.Render(2);

            Assert.Multiple(() =>
            {
                Assert.That(Count(SettingsStrings.Telemetry), Is.EqualTo(1));
                Assert.That(Count(releaseNotes), Is.EqualTo(1));
                Assert.That(FindVersionNotice(second), Is.Null);
            });
        }
        finally
        {
            foreach (Window window in new[] { first, second })
            {
                window.DataContext = null;
                window.Close();
            }

            HeadlessTestHelpers.Settle();
        }

        // Among the notifications of the application, or on the windows themselves.
        int Count(string title)
            => notifications.All.Count(notification => notification.Title == title)
               + new[] { first, second }.Select(window => window.Content).OfType<MainView>()
                   .SelectMany(view => view.NotificationPanel.Children.Concat(view.HiddenNotificationPanel.Children))
                   .OfType<FAInfoBar>().Count(bar => bar.Title == title);
    }

    private static FAContentDialog? FindVersionNotice(Window window)
    {
        HeadlessTestHelpers.Render();
        return window.GetVisualDescendants().OfType<FAContentDialog>()
            .FirstOrDefault(dialog => MessageStrings.CheckDifferentVersion_Title.Equals(dialog.Title));
    }

    // With a preview as the version used last, and no answer to the question about telemetry.
    private static IDisposable StartAfterAnUpdate(GlobalConfiguration configuration)
    {
        string version = configuration.LastStartedVersion;
        TelemetryConfig telemetry = configuration.TelemetryConfig;
        IProperty<bool?>[] consents = [telemetry.Beutl_Logging, telemetry.Beutl_Application, telemetry.Beutl_PackageManagement, telemetry.Beutl_Api_Client];
        bool?[] before = [.. consents.Select(consent => consent.Value)];
        SetLastStartedVersion(configuration, "1.0.0-preview.1");
        foreach (IProperty<bool?> consent in consents)
            consent.Value = null;

        return Disposable.Create(() =>
        {
            SetLastStartedVersion(configuration, version);
            for (int i = 0; i < consents.Length; i++)
                consents[i].Value = before[i];
        });
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_LastStartedVersion")]
    private static extern void SetLastStartedVersion(GlobalConfiguration configuration, string? version);
}
