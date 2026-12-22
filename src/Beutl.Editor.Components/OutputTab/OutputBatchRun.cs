using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

// Exports profiles one after another. One output lease is held from the start of the run to its end, so no worktree
// mutation can slip in between two profiles and the project stays loaded. Each profile starts through TryStart, as
// from its Export button, so a profile that is already exporting is waited for rather than started again.
// Used on the UI thread only.
internal sealed class OutputBatchRun
{
    private readonly ILogger _logger = Log.CreateLogger<OutputBatchRun>();
    private readonly IOutputOperationLeaseProvider _leases;
    private readonly INotificationService _notifications;
    private readonly Func<OutputProfileItem, bool> _isStillIncluded;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ReactivePropertySlim<bool> _isActive = new();
    private readonly ReactivePropertySlim<OutputProfileItem?> _currentProfile = new();
    private readonly ReactivePropertySlim<int> _currentNumber = new();
    private readonly ReactivePropertySlim<bool> _isStopRequested = new();
    private IDisposable? _lease;
    private bool _begun;
    private bool _interrupted;

    internal OutputBatchRun(
        IReadOnlyList<OutputProfileItem> profiles,
        IOutputOperationLeaseProvider leases,
        INotificationService notifications)
        : this(profiles, leases, notifications, static _ => true)
    {
    }

    internal OutputBatchRun(
        IReadOnlyList<OutputProfileItem> profiles,
        IOutputOperationLeaseProvider leases,
        INotificationService notifications,
        Func<OutputProfileItem, bool> isStillIncluded)
    {
        Profiles = profiles;
        _leases = leases;
        _notifications = notifications;
        _isStillIncluded = isStillIncluded;
    }

    // Taken when the run was started; profiles checked or unchecked later do not change it.
    internal IReadOnlyList<OutputProfileItem> Profiles { get; }

    internal int Count => Profiles.Count;

    // From the moment the run holds its lease until it has ended.
    internal IReadOnlyReactiveProperty<bool> IsActive => _isActive;

    internal IReadOnlyReactiveProperty<OutputProfileItem?> CurrentProfile => _currentProfile;

    // The position of the current profile, counted from 1, or 0 when there is none.
    internal IReadOnlyReactiveProperty<int> CurrentNumber => _currentNumber;

    internal IReadOnlyReactiveProperty<bool> IsStopRequested => _isStopRequested;

    // Completes once the run has ended and released its lease. It never faults.
    internal Task Completion => _completion.Task;

    internal int ExportedCount { get; private set; }

    internal int FailedCount { get; private set; }

    internal int CanceledCount { get; private set; }

    // Takes the run's lease. When the workspace cannot give one, nothing starts: one warning is shown and the run is
    // over.
    internal bool TryBegin()
    {
        if (_begun)
        {
            throw new InvalidOperationException("The run has already begun.");
        }

        _begun = true;
        _lease = _leases.TryBeginOutputOperation();
        if (_lease is null)
        {
            _logger.LogWarning("Could not reserve the workspace before exporting the checked output profiles.");
            _notifications.ShowWarning(Strings.Output, Strings.Output_WorkspaceBusy);
            _completion.TrySetResult();
            return false;
        }

        _isActive.Value = true;
        return true;
    }

    // Exports the profiles once TryBegin has taken the lease. It can end before it returns, when every profile fails
    // before its first await.
    internal async Task RunAsync()
    {
        IDisposable lease = _lease ?? throw new InvalidOperationException("The run has not begun.");
        _lease = null;
        try
        {
            try
            {
                await RunProfilesAsync();
            }
            finally
            {
                // Released before anything else at the end, so that nothing failing there keeps the workspace reserved.
                lease.Dispose();
            }
        }
        catch (Exception ex)
        {
            _interrupted = true;
            _logger.LogError(ex, "The run of the checked output profiles stopped on an unexpected failure.");
        }
        finally
        {
            Finish();
        }
    }

    // Cancels the profile exporting now and starts no other.
    internal void StopNow()
    {
        if (!_isActive.Value)
        {
            return;
        }

        _isStopRequested.Value = true;
        _currentProfile.Value?.Cancel();
    }

    // Lets the profile exporting now finish and starts no other.
    internal void StopAfterCurrent()
    {
        if (!_isActive.Value)
        {
            return;
        }

        _isStopRequested.Value = true;
    }

    private async Task RunProfilesAsync()
    {
        for (int i = 0; i < Profiles.Count && !_isStopRequested.Value; i++)
        {
            OutputProfileItem profile = Profiles[i];
            if (!_isStillIncluded(profile))
            {
                // Its scene closed, or the profile was taken out of the run while it waited for its turn.
                _logger.LogInformation(
                    "Skipping output profile {Number} of {Count}, which is no longer part of an open scene.",
                    i + 1, Profiles.Count);
                continue;
            }

            _currentNumber.Value = i + 1;
            SetCurrentProfile(profile);

            Task? execution;
            try
            {
                if (!profile.TryStart(out execution))
                {
                    // TryStart has shown why. It does not happen while the run holds its lease.
                    _logger.LogWarning(
                        "Output profile {Number} of {Count} could not start, so the run stops.", i + 1, Profiles.Count);
                    _interrupted = true;
                    return;
                }
            }
            catch (ObjectDisposedException)
            {
                // The profile was removed while it waited for its turn.
                _logger.LogInformation(
                    "Skipping output profile {Number} of {Count}, which has been removed.", i + 1, Profiles.Count);
                continue;
            }

            try
            {
                await execution;
                ExportedCount++;
            }
            catch (OperationCanceledException) when (execution.IsCanceled)
            {
                // Its own Cancel moves on to the next profile. StopNow has also asked the run to stop.
                CanceledCount++;
            }
            catch (Exception ex)
            {
                FailedCount++;
                _logger.LogWarning(
                    ex, "Output profile {Number} of {Count} failed, and the run goes on.", i + 1, Profiles.Count);
                await OutputFailureReporting.ReportUnreportedFailureAsync(ex, _notifications);
            }
        }
    }

    private void Finish()
    {
        // Each step runs even if an observer of an earlier one throws.
        Guard(() => SetCurrentProfile(null));
        Guard(() => _currentNumber.Value = 0);
        Guard(() => _isActive.Value = false);
        Guard(ShowSummary);
        _completion.TrySetResult();
    }

    private void SetCurrentProfile(OutputProfileItem? profile)
    {
        if (_currentProfile.Value is { } previous)
        {
            previous.BatchRun = null;
        }

        if (profile is not null)
        {
            profile.BatchRun = this;
        }

        _currentProfile.Value = profile;
    }

    private void ShowSummary()
    {
        int total = Profiles.Count;
        if (FailedCount > 0)
        {
            _notifications.ShowWarning(
                Strings.Output,
                string.Format(CultureInfo.CurrentCulture, Strings.Output_ExportCheckedFailed, ExportedCount, total,
                    FailedCount));
        }
        else if (ExportedCount == total)
        {
            _notifications.ShowSuccess(
                Strings.Output,
                string.Format(CultureInfo.CurrentCulture, Strings.Output_ExportCheckedCompleted, ExportedCount, total));
        }
        else if (_isStopRequested.Value || _interrupted)
        {
            _notifications.ShowInformation(
                Strings.Output,
                string.Format(CultureInfo.CurrentCulture, Strings.Output_ExportCheckedStopped, ExportedCount, total));
        }
        else
        {
            // Some profiles were canceled one by one, or removed while they waited.
            _notifications.ShowInformation(
                Strings.Output,
                string.Format(CultureInfo.CurrentCulture, Strings.Output_ExportCheckedCompleted, ExportedCount, total));
        }
    }

    private void Guard(Action step)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ending the run of the checked output profiles failed.");
        }
    }
}
