using System.Runtime.CompilerServices;
using Avalonia.Controls.ApplicationLifetimes;
using Beutl.Editor.Components.Helpers;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// How Beutl exits, with all of its windows. An exit, a restart and an update close every open window, one after the other,
// and the last one takes the steps in AppRuntime.Shutdown.cs with it. With several windows open, what usually keeps one of
// them open comes before the first one closes: the question about running exports, asked once for all of them, and saving
// the projects of every window. App registers the runtime with the lifetime, so the requests of the system get here too.
// Used on the UI thread.
internal sealed partial class AppRuntime
{
    private IClassicDesktopStyleApplicationLifetime? _desktopLifetime;
    private bool _isExitRequestedInApp;
    private int _exitObserved;
    private Task? _shutdownRequestTask;
    private Task<bool>? _exitTask;

    // What the update whose exit is under way starts before the last window goes. Null for any other exit.
    private Func<bool>? _startInstaller;

    // The exit that is closing the windows now, or null.
    public Task<bool>? ExitUnderWay => _exitTask is { IsCompleted: false } exit ? exit : null;

    // Whether the last exit was given up because the user kept the exports running.
    public bool WasExitDeclined => _windows.Exists(static window => window.ExitPrompt.WasDeclined);

    // Quits as Exit does. The package tools then apply the scheduled changes without waiting for Start
    // and offer to start Beutl when they finish.
    // False when the close was refused: Beutl keeps running, and quitting later does not restart it.
    public Task<bool> RestartAsync() => RestartCoreAsync(relaunchDirectly: false);

    // Quits as Exit does and starts Beutl again directly when no package changes wait to be applied.
    // False when the close was refused: Beutl keeps running, and quitting later does not restart it.
    public Task<bool> RelaunchAsync() => RestartCoreAsync(relaunchDirectly: true);

    private async Task<bool> RestartCoreAsync(bool relaunchDirectly)
    {
        bool joinedExistingRestart = IsRestartRequested;
        if (!joinedExistingRestart)
        {
            IsRestartRequested = true;
            IsDirectRelaunchRequested = relaunchDirectly;
        }
        else if (!relaunchDirectly)
        {
            // A package-tools restart takes precedence over a direct relaunch.
            IsDirectRelaunchRequested = false;
        }

        bool accepted = false;
        try
        {
            accepted = await TryExitAsync();
        }
        finally
        {
            if (!accepted && !joinedExistingRestart)
            {
                IsRestartRequested = false;
                IsDirectRelaunchRequested = false;
            }
        }

        if (!accepted)
            return false;

        await LeaveAsync();
        return true;
    }

    // Quits as Exit does for an update, and starts the installer before the last window goes. False when the close was
    // refused, also by startInstaller.
    public async Task<bool> ExitForUpdateAsync(Func<bool> startInstaller)
    {
        if (!await TryExitForUpdateAsync(startInstaller))
            return false;

        await LeaveAsync();
        return true;
    }

    // Lets the process go once every window has drained, whose close was accepted.
    private async Task LeaveAsync()
    {
        try
        {
            await WaitForLastWindowAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cleanup failed after the exit was accepted.");
        }

        _desktopLifetime?.TryShutdown();
    }

    // Closes every window for an update, without letting the process go yet.
    public Task<bool> TryExitForUpdateAsync(Func<bool> startInstaller)
    {
        ArgumentNullException.ThrowIfNull(startInstaller);
        // An update must not launch from a second, overlapping close request. Beside a window that closes on its own it
        // might not launch at all: each could find the other still open and leave the installer to that one.
        if (_windows.Count == 0 || ExitUnderWay is not null || _windows.Any(static window => window.IsClosing))
            return Task.FromResult(false);

        return TryExitAsync(startInstaller);
    }

    // Closes every open window. False when the user keeps Beutl open, or a window refuses. The first leaves every window as it
    // is. The second is rare with several windows, which saved everything before: the window that refuses stays open with
    // those after it, and those that closed before it stay closed. A request that comes meanwhile joins this exit, so that no
    // window saves or asks twice. One that was refused or failed does not answer the next request, which begins with the
    // windows left.
    private Task<bool> TryExitAsync(Func<bool>? startInstaller = null)
    {
        if (ExitUnderWay is { } exit)
            return exit;

        // Publish the exit before invoking callbacks that may re-enter the shell.
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _exitTask = completion.Task;
        _ = CompleteExitAsync(startInstaller, completion);
        return completion.Task;
    }

    private async Task CompleteExitAsync(Func<bool>? startInstaller, TaskCompletionSource<bool> completion)
    {
        try
        {
            completion.TrySetResult(await CloseWindowsAsync(startInstaller));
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

    // One after the other, so that a window that refuses leaves those after it alone, and so that the last one finds no
    // other window open when it is to start the installer. The next window does not wait until this one has drained. The
    // last one does, for all of them (WaitForOtherWindowsAsync).
    private async Task<bool> CloseWindowsAsync(Func<bool>? startInstaller)
    {
        _startInstaller = startInstaller;
        bool prepared = false,
            closed = false;
        try
        {
            // The close of a single window asks and saves before it closes anything.
            if (_windows.Count > 1)
            {
                prepared = true;
                if (!await PrepareWindowsAsync())
                    return false;
            }

            // Looked up again each time, as the user can have gone to another window meanwhile, and one that was closing
            // before the exit began can have gone.
            while (GetOpenWindowsInClosingOrder() is [MainViewModel window, ..])
            {
                if (!await window.TryDisposeForExitAsync())
                    return false;
            }

            return closed = true;
        }
        finally
        {
            _startInstaller = null;
            if (prepared && !closed)
                TakeBackAnswers();
        }
    }

    // Asks what the windows would ask, and saves what they would save, with every window still open. False when the user
    // keeps Beutl open.
    private async Task<bool> PrepareWindowsAsync()
    {
        // A window that was closing before the exit began asks and saves by itself, and the exit joins it when its turn comes.
        MainViewModel[] windows = [.. GetOpenWindowsInClosingOrder().Where(static window => !window.IsClosing)];
        if (!await StopOutputsAsync(windows))
            return false;

        foreach (MainViewModel window in windows)
        {
            if (!await window.TrySaveProjectsForExitAsync())
                return false;
        }

        return true;
    }

    // Asks once about the exports of all windows, in the one the user was in last, and stops them. False when the user keeps
    // them running.
    private static async Task<bool> StopOutputsAsync(MainViewModel[] windows)
    {
        foreach (MainViewModel window in windows)
            window.ExitPrompt.ForgetAnswer();

        // The window that would ask first asks for the others. Without a question, as in a shutdown of the system, each
        // window stops its own when its turn comes: one that refuses before leaves them running.
        MainViewModel? asking = windows.FirstOrDefault(static window =>
            !window.EditorService.RunningOutputs.Value.IsEmpty
        );
        if (asking is null || asking.ExitPrompt.IsQuestionSkipped)
            return true;

        if (
            !await asking.ExitPrompt.TryStopOutputsAsync(
                [.. windows.Select(static window => window.EditorService)],
                windows[^1].EditorService.Window
            )
        )
        {
            return false;
        }

        // An export that starts from here on is stopped with its window.
        foreach (MainViewModel window in windows)
            window.ExitPrompt.SkipQuestion();

        return true;
    }

    // What the user agreed to was for the exit that has ended with windows open.
    private void TakeBackAnswers()
    {
        foreach (MainViewModel window in _windows)
        {
            window.ExitPrompt.AskAgain();
            window.KeepUnsavedProjects();
        }
    }

    // The window the user was in last goes last, so that its bounds are the ones kept for the next start. Every way out
    // takes the order from here.
    private MainViewModel[] GetOpenWindowsInClosingOrder() => [.. _windows];

    // For all of them, as the last window waits for the others.
    private Task WaitForLastWindowAsync() => _lastWindowDisposal ?? Task.CompletedTask;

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

    public void RegisterExitHandler(IControlledApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        lifetime.Exit += OnExit;

        if (lifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktopLifetime = desktop;
            desktop.ShutdownRequested += OnShutdownRequested;
        }
    }

    // The lifetime registered with RegisterExitHandler, when it is a desktop one.
    public IClassicDesktopStyleApplicationLifetime? DesktopLifetime => _desktopLifetime;

    // Exit in the File menu. TryShutdown raises ShutdownRequested before it returns.
    public void RequestExit(IClassicDesktopStyleApplicationLifetime lifetime)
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
    private bool IsRequestOfSystem(ShutdownRequestedEventArgs e) =>
        OperatingSystem.IsMacOS() ? GetIsOSShutdown(e) : !_isExitRequestedInApp;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsOSShutdown")]
    public static extern bool GetIsOSShutdown(ShutdownRequestedEventArgs e);

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        // Another handler already refused this request; leave the session untouched.
        if (e.Cancel)
            return;

        // The reissued request, or windows that finished draining on their own: let
        // the lifetime raise Exit and stop the dispatcher.
        if (IsShutdownComplete)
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
            SkipQuestions();

        _shutdownRequestTask ??= DrainShutdownRequestAsync(lifetime);
    }

    // Nobody answers a question of any window now, also of those the exit has not got to yet. A copy, as a window whose
    // question was on show can go on at once and close.
    private void SkipQuestions()
    {
        foreach (MainViewModel window in _windows.ToArray())
            window.ExitPrompt.SkipQuestion();
    }

    private async Task DrainShutdownRequestAsync(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        // Publish the in-flight request before a synchronous veto can clear it.
        await Task.Yield();
        bool closeAccepted = false;
        try
        {
            closeAccepted = await TryExitAsync();
            if (closeAccepted)
            {
                await WaitForLastWindowAsync();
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
            foreach (MainViewModel window in _windows)
                window.ExitPrompt.AskAgain();

            _shutdownRequestTask = null;
            return;
        }

        // A window that drained in parallel may have completed the shutdown already.
        if (Volatile.Read(ref _exitObserved) != 0)
            return;

        lifetime.TryShutdown();
    }

    // For tests: completes when the shutdown request in flight, if any, has finished.
    public Task WaitForShutdownRequestAsync() => _shutdownRequestTask ?? Task.CompletedTask;

    // Closes and drains every window before it returns, for an exit that does not wait.
    public void CompleteShutdown()
    {
        SkipQuestions();
        foreach (MainViewModel window in GetOpenWindowsInClosingOrder())
        {
            try
            {
                window.Dispose();
            }
            catch (Exception ex)
            {
                // The windows after it still have their work to save.
                _logger.LogError(ex, "Failed to close a window while draining for application exit.");
            }
        }

        // The last window waits for the others, but there is no last one while a window has refused to close.
        Task disposals = Task.WhenAll([.. _windowDisposals, WaitForLastWindowAsync()]);
        if (disposals.IsCompleted)
            return;

        // Exit stops the dispatcher as soon as the handler returns, so a disposal that
        // is still running (a forced Shutdown() during a window close, for example)
        // would lose its editor teardown and package handoff. Pump it to completion.
        try
        {
            MainViewModel.WaitOnUiThread(disposals);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Disposal failed while draining for application exit.");
        }
    }
}
