using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Unloads a loaded project the editor does not show once nothing has run for it for the timeout the settings give. The
// time counts from the moment its last activity lease ended, so every job that finishes starts it again. The project
// list is left alone: selecting an unloaded project reads it from its file again, as it reads any project.
//
// An unload saves the project's edits first and closes it through the ordinary close chain, so a failed save or a veto
// leaves it loaded, and the time counts again from then. It gives up as soon as any other work starts for the project,
// whether before its transition begins or while its Closing handlers run, up to where the close releases the
// project's version control.
//
// A save that fails is shown to the user once (#4805). The unload is not tried again until something changes for the
// project: work runs for it, the user activates it, or its edits are saved some other way. A retry that then fails for
// the same reason is not shown again, one that fails for another reason is; the failures the user causes by saving or
// closing are shown each time as before.
//
// Being an ordinary close that saves, an unload records the close snapshot when AutoCommitOnClose is on. That is on
// purpose: the snapshot marks the end of an editing session, and a project unloaded in the background is no longer
// loaded when Beutl quits, so skipping it here would leave its last edits without one. The close is automatic, so it
// never asks the user anything: when the project cannot be saved for the snapshot, the unload gives up and keeps it
// loaded, and that failure is shown once like a failed save (#4845).
internal sealed class ProjectIdleUnloader : IDisposable
{
    // How often the timer looks for projects to unload.
    internal static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(1);

    // Work the unload itself causes once it has saved the project: the media-fingerprint scan a save queues for each
    // editor it saved, which closing the editor abandons. Any other lease is work that started for the project since
    // it was found idle, and keeps it loaded.
    private static readonly SessionActivityKind[] s_unloadKinds =
    [
        SessionActivityKind.IdleUnload,
        SessionActivityKind.MediaFingerprints,
    ];

    // The same once the Closing handlers have run, which add the version control's close of the project. Checked
    // before ClosingFinalizing retires the version control, after which an aborted close would leave the project
    // loaded but untracked; work that starts later is closed with the project as on any close.
    private static readonly SessionActivityKind[] s_closeChainKinds =
    [
        .. s_unloadKinds,
        SessionActivityKind.VersionControl,
        SessionActivityKind.Lifecycle,
    ];

    private readonly ILogger _logger = Log.CreateLogger<ProjectIdleUnloader>();
    private readonly ProjectService _projects;
    private readonly EditorService _editors;
    private readonly EditorConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _disposal = new();
    private readonly List<Task> _unloads = [];
    // The loaded sessions whose last unload failed to save, used on the UI thread.
    private readonly Dictionary<ProjectSession, SaveFailure> _saveFailures = [];
    private readonly IDisposable _activation;
    private readonly DispatcherTimer? _timer;
    private volatile bool _disposed;
    private int _suspensions;

    // sweepInterval null runs no timer, so Sweep is called directly. The time provider defaults to the editor
    // service's, which stamps the moments its sessions became idle.
    internal ProjectIdleUnloader(
        ProjectService projects,
        EditorService editors,
        EditorConfig config,
        TimeProvider? timeProvider = null,
        TimeSpan? sweepInterval = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(editors);
        ArgumentNullException.ThrowIfNull(config);
        _projects = projects;
        _editors = editors;
        _config = config;
        _timeProvider = timeProvider ?? editors.TimeProvider;
        // The user has seen a project they activate, so a later failure to unload it is shown again.
        _activation = projects.Sessions.ActiveSession.Subscribe(session =>
        {
            if (session is not null)
                _saveFailures.Remove(session);
        });
        if (sweepInterval is { } interval)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
            _timer.Tick += OnTick;
            _timer.Start();
        }
    }

    // The unloads that have started and not finished, for tests.
    internal Task WhenUnloadsCompleteAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
        return Task.WhenAll(_unloads.ToArray());
    }

    private TimeSpan Timeout => TimeSpan.FromMinutes(Math.Max(1, _config.IdleUnloadTimeoutMinutes.Value));

    private void OnTick(object? sender, EventArgs e) => Sweep(_timeProvider.GetTimestamp());

    // Starts unloading each loaded project the editor does not show that has been idle for the timeout at nowTicks, a
    // timestamp of the time provider. Nothing starts while the setting is off or another project transition runs.
    internal void Sweep(long nowTicks)
    {
        Dispatcher.UIThread.VerifyAccess();
        _unloads.RemoveAll(unload => unload.IsCompleted);
        if (!IsRunning || !_config.AutoUnloadIdleProject.Value || _projects.CurrentTransition is not null)
            return;

        TimeSpan timeout = Timeout;
        ProjectSession? active = _projects.Sessions.ActiveSession.Value;
        ProjectSession[] sessions = _projects.Sessions.Sessions.ToArray();
        foreach (ProjectSession unloaded in _saveFailures.Keys.Except(sessions).ToArray())
            _saveFailures.Remove(unloaded);

        foreach (ProjectSession session in sessions)
        {
            if (ReferenceEquals(session, active))
                continue;

            EditorWorkspace workspace = _editors.WorkspaceFor(session);
            SessionActivityTracker activity = workspace.Activity;
            if (activity.HasActiveLeases)
                continue;

            long idleSince = activity.LastIdleSince;
            if (_timeProvider.GetElapsedTime(idleSince, nowTicks) < timeout)
                continue;

            if (_saveFailures.TryGetValue(session, out SaveFailure? failure))
            {
                // Nothing has saved the edits and no work has run since the save failed, so it would fail again. A
                // project that could not be saved for its close snapshot needs no edits to fail again.
                if (!failure.DuringClose && !workspace.HasUnsavedChanges)
                    _saveFailures.Remove(session);
                else if (failure.LeasesBegun == activity.LeasesBegun)
                    continue;
            }

            Task unload = UnloadAsync(session, workspace, idleSince);
            if (!unload.IsCompleted)
                _unloads.Add(unload);
        }
    }

    private async Task UnloadAsync(ProjectSession session, EditorWorkspace workspace, long idleSince)
    {
        SessionActivityTracker activity = workspace.Activity;
        // Taken before the first await, so the next sweep sees the session busy and starts no second unload. Ending it
        // on any path out makes the session idle from that moment, so a failed or vetoed unload waits a full timeout
        // again.
        using IDisposable lease = activity.Begin(SessionActivityKind.IdleUnload);
        try
        {
            if (!CanUnload(session, activity, idleSince) || activity.CountExcept(SessionActivityKind.IdleUnload) != 0)
                return;

            // The last failure of the unload, kept for the close below even when the save now works.
            SaveFailure? lastFailure = _saveFailures.GetValueOrDefault(session);

            if (workspace.HasUnsavedChanges)
            {
                string? reason = null;
                // Reports its own failure to the user, unless the last failure of the unload was the same.
                if (!await workspace.SaveSceneEditorsBeforeCloseAsync(workspace.TabItems, ex =>
                    {
                        reason = $"{ex.GetType().FullName}: {ex.Message}";
                        return !(_saveFailures.TryGetValue(session, out SaveFailure? last) && last.Reason == reason);
                    }))
                {
                    // Read while this unload's lease is held, so any work that starts from now on moves it on.
                    _saveFailures[session] = new SaveFailure(activity.LeasesBegun, reason ?? string.Empty);
                    _logger.LogInformation("Kept an idle project loaded: its edits could not be saved. Project: {Project}", session.Project.Uri);
                    return;
                }

                _saveFailures.Remove(session);
            }

            string? closeFailure = null;
            bool closed = await _projects.TryCloseProjectAsync(
                session.Project,
                ProjectService.ProjectCloseIntent.SaveChanges,
                _disposal.Token,
                canClose: target => ReferenceEquals(target, session) && CanUnload(session, activity, idleSince),
                beforeFinalizing: () => IsRunning
                                        && !ReferenceEquals(_projects.Sessions.ActiveSession.Value, session)
                                        && activity.CountExcept(s_closeChainKinds) == 0,
                reportAutomaticFailure: reason =>
                {
                    closeFailure = reason;
                    return lastFailure?.Reason != reason;
                });
            if (closed)
            {
                _logger.LogInformation("Unloaded an idle project. Project: {Project}", session.Project.Uri);
            }
            else if (closeFailure is not null)
            {
                // Read once the close is over and while this unload's lease is held, as for a failed save above.
                _saveFailures[session] = new SaveFailure(activity.LeasesBegun, closeFailure, DuringClose: true);
            }
        }
        catch (OperationCanceledException) when (_disposal.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to unload an idle project. Project: {Project}", session.Project.Uri);
        }
    }

    // Whether the unload of session still goes ahead: the setting is on, the session is loaded and not the active one,
    // and no work has run for it since it was found idle at idleSince other than this unload's.
    private bool CanUnload(ProjectSession session, SessionActivityTracker activity, long idleSince)
        => IsRunning
           && _config.AutoUnloadIdleProject.Value
           && _projects.Sessions.Sessions.Contains(session)
           && !ReferenceEquals(_projects.Sessions.ActiveSession.Value, session)
           // A lease that began and ended before the unload took its own moved the idle moment on; the unload's lease
           // keeps it in place from then.
           && activity.LastIdleSince == idleSince
           && activity.CountExcept(s_unloadKinds) == 0;

    private bool IsRunning => !_disposed && Volatile.Read(ref _suspensions) == 0;

    // Holds unloads off until the returned handle is disposed, for a close of every project that can still be vetoed,
    // as on shutdown: no unload starts, and one under way gives up unless its close is already finalizing, so that
    // close saves and closes every project still loaded. Disposing the handle again does nothing.
    internal IDisposable Suspend()
    {
        Interlocked.Increment(ref _suspensions);
        int resumed = 0;
        return Disposable.Create(() =>
        {
            if (Interlocked.Exchange(ref resumed, 1) == 0)
                Interlocked.Decrement(ref _suspensions);
        });
    }

    // Stops the timer, and makes an unload under way give up unless its close is already finalizing.
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
        }

        _activation.Dispose();
        _disposal.Cancel();
    }

    // A failed save of an unload: the leases the session had begun when it failed, what failed, and whether it was the
    // save the close makes for its snapshot.
    private sealed record SaveFailure(long LeasesBegun, string Reason, bool DuringClose = false);
}
