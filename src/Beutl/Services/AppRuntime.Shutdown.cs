using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Helpers;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What Beutl does on its way out. MainViewModel.DisposeCoreAsync takes these steps between those of its window, in an
// order its comments give the reasons for.
internal sealed partial class AppRuntime
{
    private readonly Action<BeutlApiApplication> _shutdownHandoff;
    private readonly Func<TimeSpan, Task>? _waitForPackageInstallerIdle;
    private PackageInstaller? _packageInstallerForShutdown;
    private Action? _updateOnQuit;
    // 1 while a restart's close is in flight or accepted, so the package hand-off carries the restart on.
    private int _restartRequested;

    // Whether the package hand-off carries a restart on.
    public bool IsRestartRequested
    {
        get => Volatile.Read(ref _restartRequested) != 0;
        set => Volatile.Write(ref _restartRequested, value ? 1 : 0);
    }

    // What to start once the session is saved and Beutl is on its way out, or null for nothing.
    public void SetUpdateOnQuit(Action? startInstaller)
    {
        Volatile.Write(ref _updateOnQuit, startInstaller);
    }

    public Func<bool>? CreateUpdateOnQuitStep()
    {
        if (Volatile.Read(ref _updateOnQuit) is null)
            return null;

        return () =>
        {
            try
            {
                // Once only: a save that fails after this step can leave the close to be tried again.
                Interlocked.Exchange(ref _updateOnQuit, null)?.Invoke();
            }
            catch (Exception ex)
            {
                // The user asked to quit, and the update is offered again on the next start.
                _logger.LogError(ex, "Failed to start the update when quitting.");
            }

            return true;
        };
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

    public void DisposeNotifiers()
    {
        AiJobCompletionNotifier.Dispose();
        _settingsSyncLanguageNotifier?.Dispose();
        _settingsSyncExtensionsNotifier?.Dispose();
    }

    public void DisposeAiRequestRecovery() => AiRequestRecoveryContext.Dispose();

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
        if (CreateHandoffStartInfo(queue, IsRestartRequested, SessionId) is { } startInfo)
        {
            using Process? _ = Process.Start(startInfo);
        }
    }

    // What Beutl starts on its way out: the package tools when changes wait for them or Beutl is restarting,
    // or nothing. A restart always goes through them, even with nothing to apply: they wait for this process
    // to exit, so the next Beutl never starts beside it.
    public static ProcessStartInfo? CreateHandoffStartInfo(PackageChangesQueue queue, bool restart, string sessionId)
    {
        if (!restart && !queue.GetInstalls().Any() && !queue.GetUninstalls().Any())
        {
            return null;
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
