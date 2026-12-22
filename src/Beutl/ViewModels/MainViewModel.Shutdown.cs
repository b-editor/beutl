using Avalonia.Controls.ApplicationLifetimes;
using Beutl.Api.Services;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class MainViewModel
{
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

        BeginDisposal();
    }

    internal static void WaitOnUiThread(Task task)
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

    // Closes this window alone. The disposal of the last one shuts down the rest of Beutl too.
    internal Task<bool> TryDisposeForWindowCloseAsync() => TryDisposeAsync(_app.ExitUnderWay, forExit: false);

    // The turn of this window in an exit, which closes every one.
    internal Task<bool> TryDisposeForExitAsync() => TryDisposeAsync(exitUnderWay: null, forExit: true);

    // For an exit of several windows, which closes none before everything is saved: saves every project of this one as its
    // close does, the one on screen last, and closes nothing. False when one cannot be saved and the user keeps it open. The
    // close of the window saves what changes after this, and the scenes that belong to no project.
    internal async Task<bool> TrySaveProjectsForExitAsync()
    {
        bool saved = true;
        // A switch or a version-control operation under way finishes first, and none begins before everything is saved.
        await _projectService.RunExclusiveOfTransitionsAsync(async () =>
        {
            ProjectSessionRegistry sessions = _projectService.Sessions;
            ProjectSession[] loaded =
                [.. sessions.Sessions.OrderBy(session => ReferenceEquals(session, sessions.ActiveSession.Value))];
            foreach (ProjectSession session in loaded)
            {
                if (!await EditorHost.TrySaveForExitAsync(session))
                {
                    saved = false;
                    return;
                }
            }
        });
        return saved;
    }

    // That exit has ended, and with it what the user agreed to lose.
    internal void KeepUnsavedProjects()
    {
        foreach (ProjectSession session in _projectService.Sessions.Sessions)
            session.MayCloseWithoutSaving = false;
    }

    internal bool IsClosing
    {
        get
        {
            lock (_disposeGate)
            {
                return _closeForShutdownTask is { IsCompleted: false };
            }
        }
    }

    private Task<bool> TryDisposeAsync(Task<bool>? exitUnderWay, bool forExit)
    {
        lock (_disposeGate)
        {
            // The window closing path and an exit share one close
            // attempt so that overlapping requests neither save twice nor prompt twice.
            // A vetoed or failed attempt must not answer the next request.
            if (_closeForShutdownTask is { IsCompleted: true } finished
                && !(finished.IsCompletedSuccessfully && finished.Result))
            {
                _closeForShutdownTask = null;
            }

            // An exit under way gets to this window in its turn. Closed beside it, this window and the one the exit is
            // closing could each find the other still open, and neither would start the installer of an update.
            if (_closeForShutdownTask is null && exitUnderWay is not null)
                return JoinExitAsync(exitUnderWay);

            return _closeForShutdownTask ??= CloseProjectAndBeginDisposeAsync(forExit);
        }
    }

    // Whoever asked for the exit hears how it ended. This answers whether it closed the window, which it can have done
    // before it was refused by another one.
    private async Task<bool> JoinExitAsync(Task exit)
    {
        await exit.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        lock (_disposeGate)
        {
            return _disposeTask is not null;
        }
    }

    private async Task<bool> CloseProjectAndBeginDisposeAsync(bool forExit)
    {
        // Before anything closes, so that a user who keeps Beutl open finds it as it was. Closed by itself while other
        // windows stay open, this window asks about closing it: Beutl goes on. The last one quits, as does an exit.
        if (!await ExitPrompt.TryStopOutputsAsync(closesWindowOnly: !forExit && _app.HasOtherWindows(this)))
            return false;

        // As in BeginDisposeOrThrow: no idle project unloads while every project is saved and closed, and unloading
        // goes on if the close is refused.
        IDisposable idleUnloads = _idleUnloader.Suspend();
        bool closed = false;
        try
        {
            if (!_app.HasInstallerToStart)
            {
                await _projectService.CloseAllProjectsAsync(closeProjectsOpenedWhileWaiting: true);
                if (!await _editorService.SaveSceneEditorsBeforeCloseAsync(_editorService.TabItems.ToArray()))
                    return false;
            }
            else
            {
                await _projectService.CloseAllProjectsAsync(async () =>
                        await _editorService.SaveSceneEditorsBeforeCloseAsync(_editorService.TabItems.ToArray())
                        && _app.TryStartInstaller(this),
                    closeProjectsOpenedWhileWaiting: true);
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

        _app.StartUpdateOnQuitWithLastWindow(this);
        BeginDisposal();
        return true;
    }

    // The close was accepted: the window is no longer open, and from here on its disposal goes through.
    private void BeginDisposal()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= _app.BeginWindowDisposal(this, DisposeCoreAsync);
        }
    }

    internal Task WaitForDisposalAsync()
    {
        lock (_disposeGate)
        {
            return _disposeTask ?? Task.CompletedTask;
        }
    }

    // Disposes what belongs to this window. The last one (isLast) also takes the steps of _app, which shut down what the
    // windows share. A step that fails must not keep those after it from running, least of all the package hand-off.
    private async Task DisposeCoreAsync(bool isLast)
    {
        // Shutdown runs in this order: idle unloads are suspended, every loaded project is saved and closed (above),
        // the unloader stops for good here, the agents and the editor services go away, and only then does
        // CompleteShutdownAsync wait up to five seconds for the package installer to go idle before the hand-off.
        try
        {
            _idleUnloader.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop unloading idle projects during shutdown.");
        }

        if (isLast)
        {
            // Windows that closed before this one can still be draining. Their agent threads need the runtime, their
            // paid-AI work the recovery locks and the API client, so nothing the windows share goes before they are done.
            await _app.WaitForOtherWindowsAsync();
            try
            {
                _app.BeginPackageInstallerShutdown();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to begin package installer shutdown.");
            }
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

        if (isLast)
        {
            try
            {
                // In-flight turns may still need the live MCP endpoint while cancellation drains.
                await _app.DisposeAgentRuntimeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stop the external agent runtime during shutdown.");
            }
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
        if (isLast)
        {
            try
            {
                await _app.DisposeRemoteControlAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stop remote control during shutdown.");
            }
        }
        try
        {
            if (isLast)
                _app.DisposeSettingsSync();
            Commands.DisposeMenus();
            if (isLast)
            {
                _app.DisposeProjectPalettes();
                _app.DisposeNotifiers();
            }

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

        _app.DetachEditorService(_editorService);
        await CloseEditorSessionAsync();
        try
        {
            // From here on the other windows find nothing of this one, and the ledger does not keep it.
            _ledgerEntries.Dispose();
            _projectService.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to leave the loaded projects during shutdown.");
        }

        if (!isLast)
            return;

        try
        {
            // Recovery source publication markers belong to the editor operations
            // above. Release their cross-process locks only after every tab of every
            // window has canceled and drained its paid-AI work.
            _app.DisposeAiRequestRecovery();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to release the recovery of AI requests during shutdown.");
        }

        try
        {
            await _app.DisposeProxyMediaServicesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Proxy media services failed to dispose during shutdown.");
        }

        await _app.CompleteShutdownAsync();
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
            await _projectService.CloseAllProjectsAsync(closeProjectsOpenedWhileWaiting: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close the loaded projects during shutdown.");
        }
    }

    // The exit closes every window and ends the process, so the runtime runs it (AppRuntime.Exit.cs). What asks for one
    // has a window at hand.
    internal void RegisterExitHandler(IControlledApplicationLifetime lifetime) => _app.RegisterExitHandler(lifetime);

    internal void RequestExit(IClassicDesktopStyleApplicationLifetime lifetime) => _app.RequestExit(lifetime);

    // The lifetime that the runtime was registered with, which an exit asks to shut down. Null before that, as in a window that
    // a test makes without one.
    internal IClassicDesktopStyleApplicationLifetime? DesktopLifetime => _app.DesktopLifetime;

    // Whether New Window, used in this window, would open one: not while Beutl exits or this window closes.
    internal bool CanOpenWindowBeside => _app.CanOpenWindowFor(this);

    // Opens another main window with the start screen beside this one, and returns it. Null when none opened.
    internal MainViewModel? OpenWindowBeside() => _app.OpenWindowBeside(this);

    internal Task<bool> RestartAsync() => _app.RestartAsync();

    internal bool IsRestartRequested => _app.IsRestartRequested;

    internal bool WasExitDeclined => _app.WasExitDeclined;

    internal Task<bool> TryDisposeForUpdateAsync(Func<bool> startInstaller) => _app.TryExitForUpdateAsync(startInstaller);

    internal void SetUpdateOnQuit(Action? startInstaller) => _app.SetUpdateOnQuit(startInstaller);

    internal Task WaitForShutdownRequestAsync() => _app.WaitForShutdownRequestAsync();

    internal void CompleteShutdown() => _app.CompleteShutdown();

    internal static bool GetIsOSShutdown(ShutdownRequestedEventArgs e) => AppRuntime.GetIsOSShutdown(e);

    internal static ProcessStartInfo? CreateHandoffStartInfo(PackageChangesQueue queue, bool restart, string sessionId)
        => AppRuntime.CreateHandoffStartInfo(queue, restart, sessionId);
}
