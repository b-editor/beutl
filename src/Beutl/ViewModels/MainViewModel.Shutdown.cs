using System.Runtime.CompilerServices;
using Avalonia.Controls.ApplicationLifetimes;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Helpers;
using Beutl.Services;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class MainViewModel
{
    private Action? _updateOnQuit;
    private bool _isExitRequestedInApp;
    // 1 while a restart's close is in flight or accepted, so the package hand-off carries the restart on.
    private int _restartRequested;

    public override void Dispose()
    {
        try
        {
            BeginDisposeOrThrow();
        }
        catch (ProjectCloseAbortedException)
        {
        }
    }

    private void BeginDisposeOrThrow()
    {
        Task<bool>? sharedClose;
        lock (_disposeGate)
        {
            // Disposal is only published after the project close was accepted, and
            // DisposeCoreAsync closes the project again itself, so a repeated request
            // must not pump the UI thread through another synchronous close.
            if (_disposeTask is not null)
                return;

            sharedClose = _closeForShutdownTask;
        }

        if (sharedClose is { IsCompleted: false })
        {
            // A window or shutdown request is already closing the project. Join that
            // attempt instead of opening a second transition that would pump the UI
            // thread behind the project gate and run the close and veto handlers again.
            // Nobody can answer a question meanwhile.
            ExitPrompt.SkipQuestion();
            WaitOnUiThread(sharedClose);
            if (!sharedClose.GetAwaiter().GetResult())
            {
                throw new ProjectCloseAbortedException(
                    "The in-flight project close was refused.");
            }

            return;
        }

        // Unloading idle projects stops first, so the close saves every project still loaded and nothing unloads one
        // meanwhile. It goes on if the close is refused, and ends for good in DisposeCoreAsync.
        IDisposable idleUnloads = _idleUnloader.Suspend();
        bool closed = false;
        try
        {
            _projectService.CloseAllProjectsOrThrow();
            Task<bool> saveEditors = _editorService.SaveSceneEditorsBeforeCloseAsync(_editorService.TabItems.ToArray());
            WaitOnUiThread(saveEditors);
            if (!saveEditors.GetAwaiter().GetResult())
                throw new ProjectCloseAbortedException(MessageStrings.FileSaveException);
            closed = true;
        }
        finally
        {
            if (!closed)
                idleUnloads.Dispose();
        }

        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
        }
    }

    private static void WaitOnUiThread(Task task)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            while (!task.IsCompleted)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Thread.Sleep(1);
            }
        }
        else
        {
            task.GetAwaiter().GetResult();
        }
    }

    internal Task<bool> TryDisposeForWindowCloseAsync()
    {
        lock (_disposeGate)
        {
            // The window closing path and the desktop shutdown request share one close
            // attempt so that overlapping requests neither save twice nor prompt twice.
            // A vetoed or failed attempt must not answer the next request.
            if (_closeForShutdownTask is { IsCompleted: true } finished
                && !(finished.IsCompletedSuccessfully && finished.Result))
            {
                _closeForShutdownTask = null;
            }

            return _closeForShutdownTask ??= CloseProjectAndBeginDisposeAsync(CreateUpdateOnQuitStep());
        }
    }

    // What to start once the session is saved and Beutl is on its way out, or null for nothing.
    internal void SetUpdateOnQuit(Action? startInstaller)
    {
        Volatile.Write(ref _updateOnQuit, startInstaller);
    }

    private Func<bool>? CreateUpdateOnQuitStep()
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

    // Whether the package hand-off carries a restart on.
    internal bool IsRestartRequested => Volatile.Read(ref _restartRequested) != 0;

    // Quits as Exit does. The package tools then apply the scheduled changes without waiting for Start
    // and offer to start Beutl when they finish.
    // False when the close was refused: Beutl keeps running, and quitting later does not restart it.
    internal async Task<bool> RestartAsync()
    {
        Volatile.Write(ref _restartRequested, 1);
        bool accepted = false;
        try
        {
            accepted = await TryDisposeForWindowCloseAsync();
        }
        finally
        {
            if (!accepted)
                Volatile.Write(ref _restartRequested, 0);
        }

        if (!accepted)
            return false;

        try
        {
            await WaitForDisposalAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cleanup failed after the restart was accepted.");
        }

        _desktopLifetime?.TryShutdown();
        return true;
    }

    internal Task<bool> TryDisposeForUpdateAsync(Func<bool> startInstaller)
    {
        ArgumentNullException.ThrowIfNull(startInstaller);
        TaskCompletionSource<bool> completion;
        lock (_disposeGate)
        {
            // An update must not launch from a second, overlapping close request.
            if (_disposeTask is not null || _closeForShutdownTask is { IsCompleted: false })
                return Task.FromResult(false);

            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _closeForShutdownTask = completion.Task;
        }

        // Publish the shared close before invoking callbacks that may re-enter the shell.
        _ = CompleteUpdateCloseAsync(startInstaller, completion);
        return completion.Task;
    }

    private async Task CompleteUpdateCloseAsync(Func<bool> startInstaller, TaskCompletionSource<bool> completion)
    {
        try
        {
            completion.TrySetResult(await CloseProjectAndBeginDisposeAsync(startInstaller));
        }
        catch (OperationCanceledException ex)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task<bool> CloseProjectAndBeginDisposeAsync(Func<bool>? beforeDispose = null)
    {
        // Before anything closes, so that a user who keeps Beutl open finds it as it was.
        if (!await ExitPrompt.TryStopOutputsAsync())
            return false;

        // As in BeginDisposeOrThrow: no idle project unloads while every project is saved and closed, and unloading
        // goes on if the close is refused.
        IDisposable idleUnloads = _idleUnloader.Suspend();
        bool closed = false;
        try
        {
            if (beforeDispose is null)
            {
                await _projectService.CloseAllProjectsAsync();
                if (!await _editorService.SaveSceneEditorsBeforeCloseAsync(_editorService.TabItems.ToArray()))
                    return false;
            }
            else
            {
                await _projectService.CloseAllProjectsAsync(async () =>
                    await _editorService.SaveSceneEditorsBeforeCloseAsync(_editorService.TabItems.ToArray())
                    && beforeDispose());
            }

            closed = true;
        }
        catch (ProjectCloseAbortedException)
        {
            return false;
        }
        finally
        {
            if (!closed)
                idleUnloads.Dispose();
        }

        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
        }

        return true;
    }

    internal Task WaitForDisposalAsync()
    {
        lock (_disposeGate)
        {
            return _disposeTask ?? Task.CompletedTask;
        }
    }

    // For tests: completes when the shutdown request in flight, if any, has finished.
    internal Task WaitForShutdownRequestAsync()
    {
        lock (_disposeGate)
        {
            return _shutdownRequestTask ?? Task.CompletedTask;
        }
    }

    private bool IsDisposalComplete()
    {
        lock (_disposeGate)
        {
            return _disposeTask is { IsCompleted: true };
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Shutdown runs in this order: idle unloads are suspended, every loaded project is saved and closed (above),
        // the unloader stops for good here, the agents and the editor services go away, and only then does
        // CompleteShutdownAsync wait up to five seconds for the package installer to go idle before the hand-off.
        _idleUnloader.Dispose();
        try
        {
            PackageInstaller packageInstaller = _beutlClients.GetResource<PackageInstaller>();
            _packageInstallerForShutdown = packageInstaller;
            packageInstaller.BeginShutdown();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to begin package installer shutdown.");
        }
        try
        {
            if (_editorService.AgentWorkspaceHost is { } workspace)
                await workspace.ThreadSessions.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop the external agent threads during shutdown.");
        }
        try
        {
            // In-flight turns may still need the live MCP endpoint while cancellation drains.
            await _agentRuntimeManager.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop the external agent runtime during shutdown.");
        }

        try
        {
            // The host uses project/editor services, so join its complete lifecycle before
            // closing either service.
            await _agentHostEndpoint.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop the agent host during shutdown.");
        }
        try
        {
            // Cancels a cycle in flight; the outbox keeps what it had not pushed for the next start.
            SettingsSync?.Dispose();
            _menuSubscriptions.Dispose();
            _projectColorPalettesSubscription.Dispose();
            _projectColorPalettesAttachment.Dispose();
            _aiJobCompletionNotifier.Dispose();
            _settingsSyncLanguageNotifier?.Dispose();
            _settingsSyncExtensionsNotifier?.Dispose();
            CommandPalette.Dispose();
            TabSwitcher.Dispose();
            Status.Dispose();
            ProjectList.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to dispose shell notification services during shutdown.");
        }

        try
        {
            TitleBarBranch.Dispose();
            _versionControl.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to dispose version-control shell services during shutdown.");
        }

        await CloseEditorSessionAsync();

        // Recovery source publication markers belong to the editor operations
        // above. Release their cross-process locks only after every tab has
        // canceled and drained its paid-AI work.
        _aiRequestRecoveryContext.Dispose();

        try
        {
            if (AppServices.GetService<ProxyMediaServices>() is { } proxyMediaServices)
            {
                await proxyMediaServices.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Proxy media services failed to dispose during shutdown.");
        }

        await CompleteShutdownAsync();
    }

    private void OnExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        Volatile.Write(ref _exitObserved, 1);
        if (sender is IControlledApplicationLifetime lifetime)
        {
            lifetime.Exit -= OnExit;
            if (lifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.ShutdownRequested -= OnShutdownRequested;
            }
        }

        // Exit stops the dispatcher as soon as this handler returns, so anything still
        // pending here is lost. The desktop shutdown request is intercepted below to
        // drain the asynchronous close first; this remains the synchronous fallback for
        // forced Shutdown() callers and non-desktop lifetimes.
        CompleteShutdown();
    }

    internal void RegisterExitHandler(IControlledApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        lifetime.Exit += OnExit;

        if (lifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktopLifetime = desktop;
            desktop.ShutdownRequested += OnShutdownRequested;
        }
    }

    // Exit in the File menu. TryShutdown raises ShutdownRequested before it returns.
    internal void RequestExit(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        _isExitRequestedInApp = true;
        try
        {
            lifetime.TryShutdown();
        }
        finally
        {
            _isExitRequestedInApp = false;
        }
    }

    // A shutdown or a logoff of the system. On macOS the Quit command arrives the same way, and Avalonia tells them
    // apart. Elsewhere only the system's requests come from outside Beutl, and what Avalonia says leaves out a logoff on
    // Windows.
    private bool IsRequestOfSystem(ShutdownRequestedEventArgs e)
        => OperatingSystem.IsMacOS() ? GetIsOSShutdown(e) : !_isExitRequestedInApp;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsOSShutdown")]
    internal static extern bool GetIsOSShutdown(ShutdownRequestedEventArgs e);

    internal void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        // Another handler already refused this request; leave the session untouched.
        if (e.Cancel)
            return;

        // The reissued request, or a window that finished draining on its own: let
        // the lifetime raise Exit and stop the dispatcher.
        if (IsDisposalComplete())
            return;

        IClassicDesktopStyleApplicationLifetime? lifetime =
            sender as IClassicDesktopStyleApplicationLifetime ?? _desktopLifetime;
        if (lifetime is null)
            return;

        // Refuse this request while the close and disposal drain with the dispatcher
        // still running, then ask the lifetime to shut down again. Repeated requests
        // join the in-flight drain instead of starting a second close.
        e.Cancel = true;
        if (IsRequestOfSystem(e))
            ExitPrompt.SkipQuestion();

        lock (_disposeGate)
        {
            _shutdownRequestTask ??= DrainShutdownRequestAsync(lifetime);
        }
    }

    private async Task DrainShutdownRequestAsync(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        // Publish the in-flight request before a synchronous veto can clear it.
        await Task.Yield();
        bool closeAccepted = false;
        try
        {
            closeAccepted = await TryDisposeForWindowCloseAsync();
            if (closeAccepted)
            {
                await WaitForDisposalAsync();
            }
        }
        catch (Exception ex)
        {
            // A failed close leaves the project open for a retry; once the close was
            // accepted a cached cleanup failure cannot keep the process alive.
            _logger.LogError(ex, "Failed to drain the editor session for a shutdown request.");
            await ex.Handle(AppServices.GetRequiredService<INotificationService>());
        }

        if (!closeAccepted)
        {
            ExitPrompt.AskAgain();
            lock (_disposeGate)
            {
                _shutdownRequestTask = null;
            }

            return;
        }

        // A window that drained in parallel may have completed the shutdown already.
        if (Volatile.Read(ref _exitObserved) != 0)
            return;

        lifetime.TryShutdown();
    }

    internal void CompleteShutdown()
    {
        Dispose();

        Task? disposal;
        lock (_disposeGate)
        {
            disposal = _disposeTask;
        }

        if (disposal is null || disposal.IsCompleted)
            return;

        // Exit stops the dispatcher as soon as the handler returns, so a disposal that
        // is still running (a forced Shutdown() during a window close, for example)
        // would lose its editor teardown and package handoff. Pump it to completion.
        try
        {
            WaitOnUiThread(disposal);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Disposal failed while draining for application exit.");
        }
    }

    private async Task CompleteShutdownAsync()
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
            _shutdownHandoff(_beutlClients);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to hand package changes to the shutdown helper.");
        }
        finally
        {
            try
            {
                await _beutlClients.DisposeAsync();
            }
            finally
            {
                _authHttpClient.Dispose();
            }
        }
    }

    // Disposes the tabs of every session, the active one's and those put aside, then unloads every session.
    private async Task CloseEditorSessionAsync()
    {
        EditorTabItem[] tabs = _editorService.TabItems.ToArray();
        try
        {
            _editorService.SelectedTabItem.Value = null;
            _editorService.TabItems.Clear();
            tabs = [.. tabs, .. _editorService.TakeAllInactiveTabs()];
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to unpublish editor tabs during shutdown.");
        }

        foreach (EditorTabItem tab in tabs)
        {
            try
            {
                await tab.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to dispose an editor tab during shutdown.");
            }
        }

        try
        {
            await _projectService.CloseAllProjectsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close the loaded projects during shutdown.");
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
    internal static ProcessStartInfo? CreateHandoffStartInfo(PackageChangesQueue queue, bool restart, string sessionId)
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
