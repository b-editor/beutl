using System.Collections.Concurrent;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.Logging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.Services.StartupTasks;

public sealed class CheckForPackageUpdatesTask : StartupTask
{
    // Longer than the check takes against a store that answers, even with many packages installed.
    private static readonly TimeSpan s_mismatchDeadline = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan s_checkInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan s_firstRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan s_readyNotificationDuration = TimeSpan.FromSeconds(30);

    private readonly ILogger<CheckForPackageUpdatesTask> _logger = Log.CreateLogger<CheckForPackageUpdatesTask>();
    // Extensions whose update took their place after they had failed to load.
    private readonly ConcurrentDictionary<string, bool> _replaced = new(StringComparer.OrdinalIgnoreCase);
    // Updates the user was already offered a restart for.
    private readonly HashSet<PackageIdentity> _announced = [];
    private bool _failedTransiently;

    public CheckForPackageUpdatesTask(Startup startup, PackageManager packageManager, BeutlApiApplication beutlApiApplication)
        : this(
            startup.WaitLoadingExtensions,
            () => startup.GetTask<LoadInstalledExtensionTask>().Failures,
            null,
            () => beutlApiApplication.IsDisposed,
            startup.Notifications, s_mismatchDeadline,
            startup.OpenExtensionsLibrary)
    {
        _start.SetResult(token => CheckAndPrepareAsync(startup, packageManager, beutlApiApplication, token, first: true));
        _ = WatchAutomaticUpdatesAsync(startup, packageManager, beutlApiApplication);
    }

    // After a failure that may pass, the next check comes sooner, and each further failure doubles the wait.
    internal static TimeSpan GetNextCheckDelay(int failures)
    {
        if (failures <= 0) return s_checkInterval;
        TimeSpan delay = s_firstRetry * Math.Pow(2, Math.Min(failures - 1, 8));
        return delay < s_checkInterval ? delay : s_checkInterval;
    }

    // Sign-ins after the saved one was restored, which the first check already sees.
    internal static IObservable<bool> SignInsAfter(Task restored, IObservable<bool> signedIn)
        => signedIn.DistinctUntilChanged().Skip(1).Where(value => value && restored.IsCompleted);

    private async Task<IReadOnlyList<PackageUpdate>> CheckAndPrepareAsync(
        Startup startup, PackageManager manager, BeutlApiApplication app, CancellationToken token, bool first = false)
    {
        _failedTransiently = false;
        // The session that follows a Beutl upgrade finishes what that upgrade could not prepare.
        bool appUpdate = startup.IsAppUpgrade;
        if (!startup.Configuration.UpdateConfig.ShouldUpdateExtensions(appUpdate)
            || startup.GetTask<CrashRecoveryPromptTask>().IsRestrictedMode)
            return await manager.CheckUpdate(token);

        NuGetVersion host = NuGetVersion.Parse(BeutlApplication.Version);
        LoadInstalledExtensionTask loading = startup.GetTask<LoadInstalledExtensionTask>();
        IReadOnlyList<PackageUpdate> remaining;
        ExtensionUpdateRound round;
        try
        {
            if (first && loading.EarlyCheck is { } early)
            {
                round = early.Round;
                remaining = (await early.Check).Remaining;
            }
            else
            {
                round = new ExtensionUpdateRound();
                await startup.GetTask<AuthenticationTask>().Task;
                remaining = (await manager.StageExtensionUpdatesAsync(host, appUpdate, token, round: round)).Remaining;
            }
        }
        catch (Exception ex)
        {
            var failed = new ExtensionUpdateRound();
            failed.Report(ex);
            _failedTransiently = failed.FailedTransiently;
            throw;
        }
        _failedTransiently = round.FailedTransiently;

        try
        {
            await ReplaceFailedAsync(startup, app, loading, host);
            OfferRestart(startup, app, host);
        }
        catch (Exception ex) when (!app.IsDisposed && !token.IsCancellationRequested)
        {
            // What is ready still applies on the next launch.
            _logger.LogWarning(ex, "Could not follow up the prepared extension updates.");
        }
        return remaining;
    }

    // An extension that did not load has nothing in use, so its update need not wait for the next launch.
    private async Task ReplaceFailedAsync(
        Startup startup, BeutlApiApplication app, LoadInstalledExtensionTask loading, NuGetVersion host)
    {
        UpdateConfig policy = startup.Configuration.UpdateConfig;
        bool anyUpdated = false;
        foreach (PackageIdentity package in loading.ReplaceableFailures)
        {
            if (PackageInstaller.FindStagedExtensionUpdate(package, host, policy.ShouldUpdateExtensions(false)) is null)
                continue;
            // Tried once. A later check leaves it to the next launch.
            loading.ForgetReplaceable(package);
            if (await PackageOperationHandler.TryApplyStagedExtensionUpdateAsync(app, policy, startup.Notifications,
                    package, host, static () => Task.CompletedTask, onlyIfNotLoaded: true))
            {
                _replaced[package.Id] = true;
                anyUpdated = true;
            }
        }

        if (anyUpdated)
            startup.Notifications.ShowSuccess(ExtensionsStrings.AutomaticExtensionUpdateCompleted, string.Empty);
    }

    // Loaded extensions change on the next launch. The user can bring that forward, and is asked once per update.
    private void OfferRestart(Startup startup, BeutlApiApplication app, NuGetVersion host)
    {
        UpdateConfig policy = startup.Configuration.UpdateConfig;
        if (!policy.ShouldUpdateExtensions(true)) return;
        var queue = app.GetResource<PackageChangesQueue>();
        PackageIdentity[] waiting =
        [
            .. app.GetResource<InstalledPackageRepository>().GetLocalPackages()
                .Select(installed => (Installed: installed,
                    Update: PackageInstaller.FindStagedExtensionUpdate(installed, host, policy.ShouldUpdateExtensions(false))))
                .Where(item => item.Update is not null && queue.AllowsUpdate(item.Installed, item.Update.Package.Version))
                .Select(item => item.Update!.Package)
        ];
        bool anyNew = false;
        foreach (PackageIdentity update in waiting)
            anyNew |= _announced.Add(update);
        if (anyNew)
            ShowReady(startup.Notifications, waiting.Length, startup.Relaunch);
    }

    internal static void ShowReady(INotificationService notifications, int count, Action restart)
        => notifications.ShowInformation(
            ExtensionsStrings.AutomaticExtensionUpdateReady,
            string.Format(ExtensionsStrings.AutomaticExtensionUpdateReadyMessage, count),
            s_readyNotificationDuration,
            actions: [new(MessageStrings.UpdateAction_RestartAndUpdate, restart) { IsPrimary = true }]);

    private async Task WatchAutomaticUpdatesAsync(Startup startup, PackageManager manager, BeutlApiApplication app)
    {
        using var lifetime = app.CreateLifetimeLinkedTokenSource(default);
        CancellationToken token = lifetime.Token;
        using var changed = new SemaphoreSlim(0);
        UpdateConfig policy = startup.Configuration.UpdateConfig;
        bool appUpdate = startup.IsAppUpgrade;
        using var subscription = policy.ExtensionUpdates.GetObservable().Skip(1)
            .Where(_ => policy.ShouldUpdateExtensions(appUpdate)).Subscribe(_ => changed.Release());
        // An account can have access to updates that were refused before it signed in. A sign-in during the first
        // check stays queued.
        using var signIn = SignInsAfter(startup.GetTask<AuthenticationTask>().Task, app.AuthenticatedUser.Select(user => user is not null))
            .Subscribe(_ => changed.Release());
        try
        {
            await Task.WaitAsync(token);
            if (startup.GetTask<CrashRecoveryPromptTask>().IsRestrictedMode) return;
            int failures = _failedTransiently ? 1 : 0;
            while (true)
            {
                bool asked = await changed.WaitAsync(GetNextCheckDelay(failures), token);
                if (!policy.ShouldUpdateExtensions(appUpdate))
                {
                    failures = 0;
                    continue;
                }
                // With Beutl updates, only what failed or was just asked for is checked again.
                if (!asked && failures == 0 && !policy.ShouldUpdateExtensions(false)) continue;
                try
                {
                    await CheckAndPrepareAsync(startup, manager, app, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not check for automatic extension updates.");
                }
                failures = _failedTransiently ? failures + 1 : 0;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The application is shutting down.
        }
    }

    // The check of the application needs this instance, so it is given after construction.
    private readonly TaskCompletionSource<Func<CancellationToken, Task<IReadOnlyList<PackageUpdate>>>> _start =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal CheckForPackageUpdatesTask(
        Func<Task> waitLoadingExtensions,
        Func<IEnumerable<(LocalPackage, Exception)>> getLoadFailures,
        Func<CancellationToken, Task<IReadOnlyList<PackageUpdate>>>? checkUpdate,
        Func<bool> isShuttingDown,
        INotificationService notifications, TimeSpan mismatchDeadline,
        Action? openLibrary = null)
    {
        if (checkUpdate is not null) _start.SetResult(checkUpdate);
        NotificationAction[] actions = [new(Strings.Open, openLibrary ?? (static () => { }))];
        PackageApiMismatchException[] GetMismatches()
            => [.. getLoadFailures().Select(failure => failure.Item2).OfType<PackageApiMismatchException>()
                .Where(mismatch => !_replaced.ContainsKey(mismatch.Package.Name))];

        Task = Task.Run(async () =>
        {
            using (Activity? activity = Telemetry.StartActivity("CheckForPackageUpdatesTask"))
            {
                IReadOnlyList<PackageUpdate> updates = [];
                bool mismatchesShown = false;
                try
                {
                    await waitLoadingExtensions();

                    activity?.AddEvent(new("Checking for package updates"));

                    Task<IReadOnlyList<PackageUpdate>> check = (await _start.Task)(CancellationToken.None);
                    if (await Task.WhenAny(check, Task.Delay(mismatchDeadline)) != check)
                    {
                        // A store that does not answer must not hold back which packages did not load.
                        ShowResult(notifications, actions, [], GetMismatches());
                        mismatchesShown = true;
                    }

                    updates = await check;
                    activity?.SetTag("UpdateCount", updates.Count);

                    if (updates.Count > 0)
                    {
                        _logger.LogInformation("{Count} package update(s) available.", updates.Count);
                    }
                    else
                    {
                        _logger.LogInformation("All packages are up to date.");
                    }
                }
                catch (Exception ex) when (isShuttingDown()
                    && ex is OperationCanceledException or ObjectDisposedException)
                {
                    // Shutdown cancellation is a normal exit, not a failed update check:
                    // skip the error telemetry and the error log.
                    return;
                }
                catch (Exception ex)
                {
                    activity?.SetStatus(ActivityStatusCode.Error);
                    _logger.LogError(ex, "An error occurred while checking for package updates.");
                }

                ShowResult(notifications, actions, updates, mismatchesShown ? [] : GetMismatches());
            }
        });
    }

    public override Task Task { get; }

    // Packages that failed the API check and have an update share one short warning, since updating is
    // the way out. The others keep their full report, as they do when the update check itself failed.
    private static void ShowResult(
        INotificationService notifications, NotificationAction[] actions,
        IReadOnlyList<PackageUpdate> updates, IReadOnlyList<PackageApiMismatchException> mismatches)
    {
        HashSet<string> updatable = new(updates.Select(update => update.Package.Name), StringComparer.OrdinalIgnoreCase);
        PackageApiMismatchException[] outdated = [.. mismatches.Where(mismatch => updatable.Contains(mismatch.Package.Name))];

        foreach (PackageApiMismatchException mismatch in mismatches.Except(outdated))
        {
            AfterLoadingExtensionsTask.ShowMismatch(notifications, ExtensionsStrings.PackageNotLoaded, mismatch);
        }

        if (outdated.Length > 0)
        {
            notifications.ShowWarning(
                MessageStrings.PackageUpdatesRequired,
                string.Format(MessageStrings.PackagesNotLoadedOnThisVersion, outdated.Length),
                actions: actions);
        }

        int others = updates.Count - outdated.Length;
        if (others > 0)
        {
            notifications.ShowInformation(
                MessageStrings.PackageUpdatesAvailable,
                string.Format(MessageStrings.PackagesCanBeUpdated, others),
                actions: actions);
        }
    }
}
