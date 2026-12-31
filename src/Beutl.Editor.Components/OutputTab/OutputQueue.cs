using System.Diagnostics.CodeAnalysis;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

// Exports the outputs of a scene one after another, in the order they were asked for. More can be asked for while it runs. Every
// computer makes one at a time, so those of different computers run side by side. Used on the UI thread only.
internal sealed class OutputQueue(IOutputOperationLeaseProvider leases, INotificationService notifications)
{
    private readonly ILogger _logger = Log.CreateLogger<OutputQueue>();
    private readonly CoreList<OutputProfileItem> _waiting = [];
    private readonly CoreList<OutputProfileItem> _running = [];
    private readonly Dictionary<OutputProfileItem, TaskCompletionSource> _awaited = [];
    // The computers that are at work, where an empty key is this one.
    private readonly HashSet<string> _computers = [];
    private bool _stopsAfterCurrent;

    // Those that wait for their turn, in order.
    internal ICoreList<OutputProfileItem> Waiting => _waiting;

    // Those that are exported now, one of each computer at the most.
    internal ICoreList<OutputProfileItem> Running => _running;

    // An output that ran to its end, failed or was stopped. Its Result says which.
    internal event Action<OutputProfileItem>? Ended;

    // Every computer has done what there was for it, or stopped before the rest of it.
    internal event Action? Idle;

    // Whether something runs, or starts as soon as what has just ended is told.
    internal bool GoesOn => _running.Count > 0 || (!_stopsAfterCurrent && _waiting.Count > 0);

    internal void Add(IEnumerable<OutputProfileItem> items)
    {
        _stopsAfterCurrent = false;
        foreach (OutputProfileItem item in items)
        {
            if (!_running.Contains(item) && !_waiting.Contains(item)) _waiting.Add(item);
        }

        StartComputers();
    }

    // Has every computer that something waits for go to work.
    private void StartComputers()
    {
        foreach (string computer in _waiting.Select(ComputerOf).Distinct().ToArray())
        {
            if (_computers.Add(computer)) _ = RunAsync(computer);
        }
    }

    private static string ComputerOf(OutputProfileItem item) => item.Elsewhere?.ComputerKey ?? "";

    // The same for one output, with a task that completes as the output does.
    internal Task AddAndWaitAsync(OutputProfileItem item)
    {
        if (!_awaited.TryGetValue(item, out TaskCompletionSource? completion))
        {
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaited.Add(item, completion);
        }

        Add([item]);
        return completion.Task;
    }

    // Takes an output out of the queue, and stops it when it is running.
    internal void Remove(OutputProfileItem item)
    {
        if (_waiting.Remove(item)) Complete(item, null, stopped: true);
        else if (_running.Contains(item)) item.Cancel();
    }

    // Gives the turn of an output that waits to another one, which can be for another computer.
    internal void Replace(OutputProfileItem item, OutputProfileItem other)
    {
        int index = _waiting.IndexOf(item);
        if (index < 0 || _waiting.Contains(other) || _running.Contains(other)) return;

        _waiting[index] = other;
        Complete(item, null, stopped: true);
        if (!_stopsAfterCurrent) StartComputers();
    }

    internal void StopAll()
    {
        StopWaiting();
        foreach (OutputProfileItem item in _running.ToArray()) item.Cancel();
    }

    // Takes everything out that has not started. The running outputs go on.
    internal void StopWaiting() => StopWaiting(static _ => true);

    private void StopWaiting(Func<OutputProfileItem, bool> which)
    {
        OutputProfileItem[] waiting = [.. _waiting.Where(which)];
        foreach (OutputProfileItem item in waiting) _waiting.Remove(item);
        foreach (OutputProfileItem item in waiting) Complete(item, null, stopped: true);
    }

    // Lets the running outputs finish. Those behind them stay where they are until more is asked for.
    internal void StopAfterCurrent() => _stopsAfterCurrent = true;

    // Lets go of the outputs that other computers make. They go on without the queue.
    internal void Leave()
    {
        foreach (OutputProfileItem item in _running.ToArray()) item.Elsewhere?.Leave();
    }

    private async Task RunAsync(string computer)
    {
        IDisposable? lease = null;
        try
        {
            // Held between the exports too, so that nothing else takes the workspace from those that still wait. One that another
            // computer makes needs it only until everything has been sent, and has its own for that.
            if (computer.Length == 0)
            {
                lease = leases.TryBeginOutputOperation();
                if (lease is null)
                {
                    _logger.LogWarning("Could not reserve the workspace before exporting the outputs of the queue.");
                    notifications.ShowWarning(ExportStrings.Title, Strings.Output_WorkspaceBusy);
                    StopWaiting(static item => ComputerOf(item).Length == 0);
                    return;
                }
            }

            while (!_stopsAfterCurrent && _waiting.FirstOrDefault(item => ComputerOf(item) == computer) is { } item)
            {
                _waiting.Remove(item);
                _running.Add(item);
                bool ran;
                try
                {
                    ran = await RunAsync(item);
                }
                finally
                {
                    _running.Remove(item);
                }

                if (item.Elsewhere?.StopsQueue == true) _stopsAfterCurrent = true;
                if (ran) Tell(() => Ended?.Invoke(item));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The output queue stopped on an unexpected failure.");
        }
        finally
        {
            lease?.Dispose();
            _computers.Remove(computer);
        }

        if (_computers.Count == 0) Tell(() => Idle?.Invoke());
    }

    // What follows an export, such as saving the list, is no reason to leave those behind it.
    private void Tell(Action tell)
    {
        try
        {
            tell();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "What follows an export of the queue failed.");
        }
    }

    // False when the output did not start: the workspace is busy, another export writes its file, or it was removed.
    private async Task<bool> RunAsync(OutputProfileItem item)
    {
        Task? execution = null;
        item.Queue = this;
        try
        {
            if (!item.TryStart(out execution))
            {
                Complete(item, null, stopped: true);
                return false;
            }

            await execution;
            Complete(item, null, stopped: false);
        }
        catch (OperationCanceledException) when (execution?.IsCanceled == true)
        {
            Complete(item, null, stopped: true);
        }
        catch (ObjectDisposedException) when (execution is null)
        {
            Complete(item, null, stopped: true);
            return false;
        }
        catch (Exception ex)
        {
            // Who waits for the output may tell of the failure too, and it is told once.
            Complete(item, ex, stopped: false);
            await OutputFailureReporting.ReportUnreportedFailureAsync(ex, notifications);
        }
        finally
        {
            item.Queue = null;
        }

        return true;
    }

    private void Complete(OutputProfileItem item, Exception? failure, bool stopped)
    {
        if (!_awaited.Remove(item, out TaskCompletionSource? completion)) return;

        if (failure is not null) completion.TrySetException(failure);
        else if (stopped) completion.TrySetCanceled();
        else completion.TrySetResult();
    }
}

// Hands the control of an output its place in the queue, in place of a run of its own.
internal sealed class QueuedOutputExecution(OutputProfileItem item, Func<OutputProfileItem, Task> run, Action<OutputProfileItem> stop)
    : IOutputExecutionController
{
    public IReadOnlyReactiveProperty<bool> IsRunning => item.IsRunning;

    public bool TryStart([NotNullWhen(true)] out Task? execution)
    {
        Task queued = run(item);
        // The queue refuses it at once while the workspace is busy.
        execution = queued.IsCanceled ? null : queued;
        return execution is not null;
    }

    public void Cancel() => stop(item);
}
