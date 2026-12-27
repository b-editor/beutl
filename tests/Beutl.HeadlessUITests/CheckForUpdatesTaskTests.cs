using System.Net.Http;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.ViewModels.ExtensionsPages;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Refit;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class CheckForUpdatesTaskTests
{
    [Test]
    public void VersionBelowTheMinimum_RequiresAnUpgrade()
    {
        // The update server sends mustLatest only together with isLatest = false (v1 and v3 responses).
        Assert.That(
            CheckForUpdatesTask.Classify(isLatest: false, mustLatest: true),
            Is.EqualTo(CheckForUpdatesTask.UpdateCheckResult.UpgradeRequired));
    }

    [Test]
    public void OlderVersion_GetsTheUpdateNotification()
    {
        Assert.That(
            CheckForUpdatesTask.Classify(isLatest: false, mustLatest: false),
            Is.EqualTo(CheckForUpdatesTask.UpdateCheckResult.UpdateAvailable));
    }

    [Test]
    public void LatestVersion_IsUpToDate()
    {
        Assert.That(
            CheckForUpdatesTask.Classify(isLatest: true, mustLatest: false),
            Is.EqualTo(CheckForUpdatesTask.UpdateCheckResult.UpToDate));
    }

    // Running instances share the update folders. While one holds them, no other can claim them and start an update
    // there unasked, until the first lets go.
    [Test]
    public void OnlyOneHolderAtATimeClaimsTheUpdateFolders()
    {
        string directory = Directory.CreateTempSubdirectory("beutl-update-claim").FullName;
        string path = Path.Combine(directory, "update.lock");
        try
        {
            using (FileStream? first = UpdateFolders.TryClaim(path))
            {
                Assert.That(first, Is.Not.Null);
                using FileStream? second = UpdateFolders.TryClaim(path);
                Assert.That(second, Is.Null);
            }

            using FileStream? afterRelease = UpdateFolders.TryClaim(path);
            Assert.That(afterRelease, Is.Not.Null);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void UpgradeRequired_No_KeepsBeutlRunningWithoutOpeningTheBrowser()
    {
        bool opened = false;
        bool closed = false;

        // The dialog's "No" is its close button, which returns None.
        CheckForUpdatesTask.HandleUpgradeRequiredAnswer(
            FAContentDialogResult.None,
            () => opened = true,
            () => closed = true);

        Assert.Multiple(() =>
        {
            Assert.That(opened, Is.False);
            Assert.That(closed, Is.False);
        });
    }

    [Test]
    public void UpgradeRequired_Yes_OpensTheReleasePageAndClosesBeutl()
    {
        bool opened = false;
        bool closed = false;

        CheckForUpdatesTask.HandleUpgradeRequiredAnswer(
            FAContentDialogResult.Primary,
            () => opened = true,
            () => closed = true);

        Assert.Multiple(() =>
        {
            Assert.That(opened, Is.True);
            Assert.That(closed, Is.True);
        });
    }

    [Test]
    public void UpgradeRequired_Yes_KeepsBeutlRunningWhenTheReleasePageDoesNotOpen()
    {
        bool closed = false;

        CheckForUpdatesTask.HandleUpgradeRequiredAnswer(
            FAContentDialogResult.Primary,
            () => false,
            () => closed = true);

        Assert.That(closed, Is.False);
    }

    [Test]
    public async Task DefaultExceptionHandler_ApiRequestException_LogsWarningShowsTimeoutAndIgnoresCancellation()
    {
        using var notifications = new NotificationCapture();
        var entries = new List<(LogLevel Level, string Message)>();
        var logger = new CapturingLogger(entries);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid");

        ApiRequestException networkError = new(
            request,
            HttpMethod.Get,
            new RefitSettings(),
            new HttpRequestException("Host unreachable"));
        await networkError.HandleCore(notifications, logger);

        ApiRequestException timeoutError = new(
            request,
            HttpMethod.Get,
            new RefitSettings(),
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException("Request timed out")));
        await timeoutError.HandleCore(notifications, logger);

        ApiRequestException canceled = new(
            request,
            HttpMethod.Get,
            new RefitSettings(),
            new OperationCanceledException());
        await canceled.HandleCore(notifications, logger);

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Title, n.Message)),
                Is.EqualTo(new[]
                {
                    (NotificationType.Error, Strings.APIError, "Host unreachable"),
                    (NotificationType.Error, Strings.APIError, "Request timed out"),
                }));
            Assert.That(entries.Count(e => e.Level == LogLevel.Warning), Is.EqualTo(2));
            Assert.That(entries.Count(e => e.Level >= LogLevel.Error), Is.EqualTo(0));
        });
    }

    [Test]
    public async Task DefaultExceptionHandler_EndedSignIn_AsksToSignInAgainAndLogsNoError()
    {
        using var notifications = new NotificationCapture();
        var entries = new List<(LogLevel Level, string Message)>();
        var logger = new CapturingLogger(entries);

        await new AuthenticationRequiredException().HandleCore(notifications, logger);

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Title, n.Message)),
                Is.EqualTo(new[]
                {
                    (NotificationType.Error, SettingsStrings.Account, MessageStrings.SigninInvalid),
                }));
            Assert.That(entries.Select(e => e.Level), Is.EqualTo(new[] { LogLevel.Warning }));
        });
    }

    [Test]
    public async Task EndedSignIn_IsReportedOnceAndNotLoggedAsAnErrorByTheCallers()
    {
        using var notifications = new NotificationCapture();
        var entries = new List<(LogLevel Level, string Message)>();
        var logger = new CapturingLogger(entries);
        using var isBusy = new ReactivePropertySlim<bool>();

        await StorePageCommand.RunAsync(notifications, isBusy, null, CancellationToken.None, logger,
            _ => throw new AuthenticationRequiredException());
        await AuthenticationTask.HandleAuthErrorAsync(
            new AuthenticationRequiredException(), isDisposed: false, notifications, logger);

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.All.Select(n => n.Message),
                Is.EqualTo(new[] { MessageStrings.SigninInvalid, MessageStrings.SigninInvalid }));
            Assert.That(entries.Count(e => e.Level >= LogLevel.Error), Is.EqualTo(0));
            Assert.That(isBusy.Value, Is.False);
        });
    }

    [Test]
    public async Task StartupTasks_LogApiAndNetworkFailuresAsWarningWithoutSurfacingErrorToast()
    {
        using var notifications = new NotificationCapture();
        var entries = new List<(LogLevel Level, string Message)>();
        var logger = new CapturingLogger(entries);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid");
        ApiRequestException networkError = new(
            request,
            HttpMethod.Get,
            new RefitSettings(),
            new HttpRequestException("Offline"));

        await CheckForUpdatesTask.HandleCheckErrorAsync(networkError, isDisposed: false, notifications, logger);
        await AuthenticationTask.HandleAuthErrorAsync(networkError, isDisposed: false, notifications, logger);
        await AuthenticationTask.HandleAuthErrorAsync(new HttpRequestException("OAuth refresh offline"), isDisposed: false, notifications, logger);
        await AuthenticationTask.HandleAuthErrorAsync(new TaskCanceledException("OAuth refresh timed out"), isDisposed: false, notifications, logger);

        Assert.Multiple(() =>
        {
            Assert.That(notifications.All, Is.Empty);
            Assert.That(entries.Count(e => e.Level >= LogLevel.Error), Is.EqualTo(0));
            Assert.That(entries.Count(e => e.Level == LogLevel.Warning), Is.EqualTo(4));
        });
    }

    [Test]
    public async Task StartupTasks_IgnoreWrappedCancellationDuringShutdown()
    {
        using var notifications = new NotificationCapture();
        var entries = new List<(LogLevel Level, string Message)>();
        var logger = new CapturingLogger(entries);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid");
        ApiRequestException shutdownCancel = new(
            request,
            HttpMethod.Get,
            new RefitSettings(),
            new OperationCanceledException());

        await CheckForUpdatesTask.HandleCheckErrorAsync(shutdownCancel, isDisposed: true, notifications, logger);
        await AuthenticationTask.HandleAuthErrorAsync(shutdownCancel, isDisposed: true, notifications, logger);

        Assert.Multiple(() =>
        {
            Assert.That(notifications.All, Is.Empty);
            Assert.That(entries, Is.Empty);
        });
    }

    private sealed class CapturingLogger(List<(LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
