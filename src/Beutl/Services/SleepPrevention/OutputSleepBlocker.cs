using System.Collections.Immutable;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.SleepPrevention;

/// <summary>
/// Keeps the system from going to sleep for lack of input while an output runs. Outputs start and end on any thread and
/// must not wait for the OS or fail because of it, so a worker follows them and only logs what goes wrong.
/// </summary>
internal sealed class OutputSleepBlocker : IDisposable
{
    // The checked profiles of a run are outputs of their own, with a moment between them in which none runs. Nobody has
    // touched an unattended computer for longer than it waits before it sleeps, so letting go for that moment is enough.
    internal static readonly TimeSpan DefaultReleaseDelay = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = Log.CreateLogger<OutputSleepBlocker>();
    private readonly Func<Task<IDisposable>> _acquire;
    private readonly TimeSpan _releaseDelay;
    private readonly CancellationTokenSource _disposed = new();
    private readonly IDisposable _subscription;
    private readonly object _sync = new();
    private bool _wanted;
    private bool _isFollowing;

    // Of the worker alone.
    private bool _isApplied;
    private IDisposable? _block;

    internal OutputSleepBlocker(
        IObservable<ImmutableArray<OutputProfileItem>> runningOutputs,
        Func<Task<IDisposable>> acquire,
        TimeSpan releaseDelay)
    {
        _acquire = acquire;
        _releaseDelay = releaseDelay;
        _subscription = runningOutputs.Subscribe(outputs => Request(!outputs.IsEmpty));
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _disposed.Cancel();
        Request(false);
    }

    private void Request(bool wanted)
    {
        lock (_sync)
        {
            _wanted = wanted && !_disposed.IsCancellationRequested;
            if (_isFollowing || _wanted == _isApplied)
                return;

            _isFollowing = true;
        }

        _ = Task.Run(FollowAsync);
    }

    private async Task FollowAsync()
    {
        while (true)
        {
            bool wanted;
            lock (_sync)
            {
                wanted = _wanted;
                if (wanted == _isApplied)
                {
                    _isFollowing = false;
                    return;
                }
            }

            if (!wanted)
            {
                await Task.Delay(_releaseDelay, _disposed.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                lock (_sync)
                {
                    if (_wanted)
                        continue;
                }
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

            // Also after a failure: the next output after these tries again.
            lock (_sync)
            {
                _isApplied = wanted;
            }
        }
    }
}
