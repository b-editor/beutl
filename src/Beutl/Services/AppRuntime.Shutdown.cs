using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Helpers;
using Beutl.Media.Source;
using Beutl.ViewModels;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What Beutl does on its way out, once per process. The last main window takes these steps with it:
// MainViewModel.DisposeCoreAsync has them between those of its window, in an order its comments give the reasons for.
internal sealed partial class AppRuntime
{
    // The disposals of the windows that closed before the last one, and that of the last one, which waits for them.
    private readonly List<Task> _windowDisposals = [];
    private Task? _lastWindowDisposal;
    private bool _isLastWindowClosed;
    private static readonly TimeSpan s_sharing = TimeSpan.FromSeconds(5);
    private readonly Action<BeutlApiApplication> _shutdownHandoff;
    private readonly Func<TimeSpan, Task>? _waitForPackageInstallerIdle;
    private PackageInstaller? _packageInstallerForShutdown;
    private UpdateOnQuit? _updateOnQuit;
    // 1 while a restart's close is in flight or accepted, so the package hand-off carries the restart on.
    private int _restartRequested;
    // 1 when a restart should relaunch Beutl directly if no package changes wait to be applied.
    private int _relaunchDirectly;
    // 1 once an update installer has started during this shutdown, so a direct relaunch does not race it.
    private int _updateStarted;
    // Who restarts Beutl when a scheduled update could, decided once for the installer and the hand-off.
    private bool? _packageChangesAtHandoff;

    // Whether the package hand-off carries a restart on.
    public bool IsRestartRequested
    {
        get => Volatile.Read(ref _restartRequested) != 0;
        private set => Volatile.Write(ref _restartRequested, value ? 1 : 0);
    }

    // Whether a restart with no queued package changes relaunches Beutl directly.
    public bool IsDirectRelaunchRequested
    {
        get => Volatile.Read(ref _relaunchDirectly) != 0;
        private set => Volatile.Write(ref _relaunchDirectly, value ? 1 : 0);
    }

    // Every window has closed and drained, and the process can go.
    private bool IsShutdownComplete
        => _windows.Count == 0 && (!_isLastWindowClosed || _lastWindowDisposal is { IsCompleted: true });

    // The close of this window was accepted and its disposal begins, so it is no longer open. Whether it is the last one,
    // which dispose is told, is decided here and not where its close began: two windows can be closing at once, and each
    // of them began while the other was open. Once there has been a last window there is no other one, so what it takes
    // with it goes once.
    public Task BeginWindowDisposal(MainViewModel window, Func<bool, Task> dispose)
    {
        bool isLast = IsLastWindow(window);
        bool isLastUsed = ReferenceEquals(LastUsedWindow, window);
        _windows.Remove(window);
        if (isLast)
        {
            _isLastWindowClosed = true;
            return _lastWindowDisposal = dispose(true);
        }

        if (isLastUsed)
            FollowLastUsedWindow(window);

        Task disposal = dispose(false);
        // Those that failed stay for the last window to report, as nobody may have waited for them.
        _windowDisposals.RemoveAll(static finished => finished.IsCompletedSuccessfully);
        _windowDisposals.Add(disposal);
        WindowClosed?.Invoke(window, disposal);
        return disposal;
    }

    private bool IsLastWindow(MainViewModel window)
        => !_isLastWindowClosed && _windows is [MainViewModel only] && ReferenceEquals(only, window);

    // Waits for the windows that closed before the last one and still drain. With none of them it must not yield: Exit can
    // be all that is left to run the disposal of a single window, which has to get as far as it can at once.
    public async Task WaitForOtherWindowsAsync()
    {
        foreach (Task disposal in _windowDisposals.ToArray())
        {
            try
            {
                await disposal;
            }
            catch (Exception ex)
            {
                // What that window left undone must not keep the others, or the process, from going.
                _logger.LogError(ex, "The disposal of another window failed during shutdown.");
            }
        }
    }

    // What to start once the session is saved and Beutl is on its way out, or null for nothing. startInstallerAndRelaunch
    // starts the same installer so that it starts Beutl again, for when Beutl is relaunching.
    public void SetUpdateOnQuit(Action? startInstaller, Action? startInstallerAndRelaunch = null)
    {
        Volatile.Write(ref _updateOnQuit, startInstaller is null ? null : new UpdateOnQuit(startInstaller, startInstallerAndRelaunch));
    }

    private sealed record UpdateOnQuit(Action Start, Action? StartAndRelaunch);

    // Whether an installer waits for the last window: that of an update whose exit is under way, or the one to start when
    // Beutl quits.
    public bool HasInstallerToStart => _startInstaller is not null || Volatile.Read(ref _updateOnQuit) is not null;

    // Starts the installer that waits, if this window is the last one. Called once everything is saved and before the
    // window's last project is unloaded: false, when the installer of an update did not start, keeps both open.
    public bool TryStartInstaller(MainViewModel window)
    {
        if (!IsLastWindow(window))
            return true;

        if (_startInstaller is { } startInstaller)
        {
            bool started = startInstaller();
            if (started)
                Volatile.Write(ref _updateStarted, 1);
            return started;
        }

        StartUpdateOnQuit();
        return true;
    }

    // Called where the close of this window can no longer be refused. Two windows that close at once can each have found
    // the other still open in TryStartInstaller, and the one that goes last then starts the update here. An update whose
    // exit is under way has closed its windows one after the other, and its installer has started.
    public void StartUpdateOnQuitWithLastWindow(MainViewModel window)
    {
        if (_startInstaller is null && IsLastWindow(window))
            StartUpdateOnQuit();
    }

    private void StartUpdateOnQuit()
    {
        // Who restarts Beutl depends on the package changes, which package work can still queue until it is idle.
        // CompleteShutdownAsync starts this update then.
        if (IsRestartRequested && IsDirectRelaunchRequested && Volatile.Read(ref _updateOnQuit) is { StartAndRelaunch: not null })
            return;

        StartUpdateOnQuit(hasPackageChanges: true);
    }

    private void StartUpdateOnQuit(bool hasPackageChanges)
    {
        try
        {
            // Once only: a save that fails after this step can leave the close to be tried again.
            if (Interlocked.Exchange(ref _updateOnQuit, null) is { } update)
            {
                // The hand-off leaves a direct relaunch to the installer. With package changes the package tools carry it on.
                bool relaunches = IsRestartRequested && IsDirectRelaunchRequested && !hasPackageChanges;
                ((relaunches ? update.StartAndRelaunch : null) ?? update.Start)();
                Volatile.Write(ref _updateStarted, 1);
            }
        }
        catch (Exception ex)
        {
            // The user asked to quit, and the update is offered again on the next start.
            _logger.LogError(ex, "Failed to start the update when quitting.");
        }
    }

    public void BeginPackageInstallerShutdown()
    {
        PackageInstaller packageInstaller = ApiApplication.GetResource<PackageInstaller>();
        _packageInstallerForShutdown = packageInstaller;
        packageInstaller.BeginShutdown();
    }

    public ValueTask DisposeAgentRuntimeAsync() => AgentRuntimeManager.DisposeAsync();

    // Cancels a cycle in flight; the outbox keeps what it had not pushed for the next start.
    public void DisposeSettingsSync() => SettingsSync?.Dispose();

    // Closes the relay socket, so the account's phones see this desktop go offline. The computers that share a project get what has
    // been changed in it first: they could go on with an old version otherwise.
    public async ValueTask DisposeRemoteControlAsync()
    {
        if (RemoteControl.Synchronizer is { } synchronizer) await synchronizer.FinishAsync(s_sharing);
        OfflineMediaPlaceholder.IsExpected = null;
        await RemoteControl.DisposeAsync();
        _keepsAwakeForComputers.Dispose();
    }

    public void DisposeNotifiers()
    {
        _settingsSyncLanguageNotifier?.Dispose();
        _settingsSyncExtensionsNotifier?.Dispose();
    }

    public async Task DisposeProxyMediaServicesAsync()
    {
        if (AppServices.GetService<ProxyMediaServices>() is { } proxyMediaServices)
        {
            await proxyMediaServices.DisposeAsync();
        }
    }

    public async Task CompleteShutdownAsync()
    {
        try
        {
            if (_waitForPackageInstallerIdle is not null)
                await _waitForPackageInstallerIdle(TimeSpan.FromSeconds(5));
            else if (_packageInstallerForShutdown is not null)
                await _packageInstallerForShutdown.WaitUntilIdleAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to wait for package operations during shutdown.");
        }

        if (_startInstaller is null && Volatile.Read(ref _updateOnQuit) is not null)
        {
            // Without knowing, the package tools carry the restart on, which they do with or without changes.
            bool hasPackageChanges = true;
            try
            {
                hasPackageChanges = HasPackageChanges(ApiApplication.GetResource<PackageChangesQueue>());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to read the package changes during shutdown.");
            }

            _packageChangesAtHandoff = hasPackageChanges;
            StartUpdateOnQuit(hasPackageChanges);
        }

        try
        {
            _shutdownHandoff(ApiApplication);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to hand package changes to the shutdown helper.");
        }
        finally
        {
            try
            {
                await ApiApplication.DisposeAsync();
            }
            finally
            {
                _authHttpClient.Dispose();
            }
        }
    }

    private void PerformShutdownHandoff(BeutlApiApplication clients)
    {
        PackageChangesQueue queue = clients.GetResource<PackageChangesQueue>();
        if (CreateHandoffStartInfo(
                queue,
                IsRestartRequested,
                SessionId,
                IsDirectRelaunchRequested,
                updateStarted: Volatile.Read(ref _updateStarted) != 0,
                decidedPackageChanges: _packageChangesAtHandoff) is { } startInfo)
        {
            using Process? _ = Process.Start(startInfo);
        }
    }

    private static bool HasPackageChanges(PackageChangesQueue queue) => queue.GetInstalls().Any() || queue.GetUninstalls().Any();

    // What Beutl starts on its way out: the package tools when changes wait for them or Beutl is restarting,
    // or nothing. A restart always goes through them, even with nothing to apply: they wait for this process
    // to exit, so the next Beutl never starts beside it.
    public static ProcessStartInfo? CreateHandoffStartInfo(
        PackageChangesQueue queue,
        bool restart,
        string sessionId,
        bool relaunchDirectly = false,
        int? processId = null,
        bool updateStarted = false,
        bool? decidedPackageChanges = null)
    {
        bool hasPackageChanges = decidedPackageChanges ?? HasPackageChanges(queue);
        if (!restart && !hasPackageChanges)
        {
            return null;
        }

        // When restarting with nothing to apply (for example after a language change), wait for this process
        // to exit and start Beutl directly without opening the package tools window — unless an update
        // installer already started for this exit, in which case the updater owns restarting Beutl.
        if (restart && relaunchDirectly && !hasPackageChanges)
        {
            if (updateStarted)
                return null;

            ProcessStartInfo relaunchStartInfo = DotNetProcess.CreateBesideApplication("Beutl.PackageTools.UI");
            relaunchStartInfo.ArgumentList.AddRange([
                "--relaunch",
                "--wait-pid",
                (processId ?? Environment.ProcessId).ToString(CultureInfo.InvariantCulture)
            ]);
            return relaunchStartInfo;
        }

        // PackageTools.UI reads the changes from the queue's file, and from arguments when the last save failed.
        ProcessStartInfo startInfo = DotNetProcess.CreateBesideApplication("Beutl.PackageTools.UI");

        startInfo.ArgumentList.AddRange(queue.GetUnsavedArguments());
        startInfo.ArgumentList.AddRange(["--session-id", sessionId]);

        // PackageTools.UI applies the changes without waiting for Start, then offers to start Beutl.
        if (restart)
            startInfo.ArgumentList.Add("--restart");

        if (Debugger.IsAttached)
            startInfo.ArgumentList.Add("--launch-debugger");

        return startInfo;
    }
}
