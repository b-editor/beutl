using System.Collections.Immutable;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.SleepPrevention;

/// <summary>
/// Keeps the system from going to sleep for lack of input while an output runs, or while another computer is connected for one. Outputs
/// start and end on any thread and must not wait for the OS or fail because of it, so a worker follows them and only logs what goes wrong.
/// </summary>
internal sealed class OutputSleepBlocker : IDisposable
{
    // The checked profiles of a run are outputs of their own, with a moment between them in which none runs. Nobody has
    // touched an unattended computer for longer than it waits before it sleeps, so letting go for that moment is enough.
    internal static readonly TimeSpan DefaultReleaseDelay = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = Log.CreateLogger<OutputSleepBlocker>();
    private readonly Func<Task<IDisposable>> _acquire;
    private readonly TimeSpan _releaseDelay;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _disposed = new();
    private readonly IDisposable _subscription;
    private readonly object _sync = new();
    private bool _wanted;
    private long _lastEnded;
    private bool _isFollowing;
    private Task _worker = Task.CompletedTask;

    // Of the worker alone.
    private bool _isApplied;
    private IDisposable? _block;

    internal OutputSleepBlocker(
        IObservable<ImmutableArray<IRunningOutput>> runningOutputs,
        Func<Task<IDisposable>> acquire,
        TimeSpan releaseDelay,
        TimeProvider? time = null)
        : this(runningOutputs.Select(static outputs => !outputs.IsEmpty), acquire, releaseDelay, time)
    {
    }

    internal OutputSleepBlocker(
        IObservable<bool> isWanted,
        Func<Task<IDisposable>> acquire,
        TimeSpan releaseDelay,
        TimeProvider? time = null)
    {
        _acquire = acquire;
        _releaseDelay = releaseDelay;
        _time = time ?? TimeProvider.System;
        _subscription = isWanted.Subscribe(Request);
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _disposed.Cancel();
        Request(false);
    }

    // For tests: completes when the worker has caught up with the outputs.
    internal Task WaitForWorkerAsync()
    {
        lock (_sync)
        {
            return _worker;
        }
    }

    private void Request(bool wanted)
    {
        lock (_sync)
        {
            if (_wanted && !wanted)
                _lastEnded = _time.GetTimestamp();

            _wanted = wanted && !_disposed.IsCancellationRequested;
            if (_isFollowing || _wanted == _isApplied)
                return;

            _isFollowing = true;
            _worker = Task.Run(FollowAsync);
        }
    }

    private async Task FollowAsync()
    {
        while (true)
        {
            bool wanted;
            TimeSpan remaining;
            lock (_sync)
            {
                wanted = _wanted;
                remaining = _releaseDelay - _time.GetElapsedTime(_lastEnded);
                if (wanted == _isApplied)
                {
                    _isFollowing = false;
                    return;
                }
            }

            // Looks again after the delay, in which outputs can have started and ended. A request the system refused has
            // nothing to keep, so the next output asks again.
            if (!wanted && _block is not null && remaining > TimeSpan.Zero && !_disposed.IsCancellationRequested)
            {
                await Task.Delay(remaining, _time, _disposed.Token)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }

            try
            {
                if (wanted)
                {
                    _block = await _acquire().ConfigureAwait(false);
                }
                else
                {
                    IDisposable? block = _block;
                    _block = null;
                    block?.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The system could not be {Action} sleep for the running outputs.",
                    wanted ? "kept from" : "allowed to");
            }

            // Also after a failure, so the outputs that run on do not ask over and over.
            lock (_sync)
            {
                _isApplied = wanted;
            }
        }
    }
}
