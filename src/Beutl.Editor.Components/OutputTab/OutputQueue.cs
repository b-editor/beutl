using System.Diagnostics.CodeAnalysis;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

// Exports the outputs of a scene one after another, in the order they were asked for. More can be asked for while it runs.
// Used on the UI thread only.
internal sealed class OutputQueue(IOutputOperationLeaseProvider leases, INotificationService notifications)
{
    private readonly ILogger _logger = Log.CreateLogger<OutputQueue>();
    private readonly CoreList<OutputProfileItem> _waiting = [];
    private readonly ReactivePropertySlim<OutputProfileItem?> _current = new();
    private readonly Dictionary<OutputProfileItem, TaskCompletionSource> _awaited = [];
    private bool _isRunning;
    private bool _stopsAfterCurrent;

    // Those that wait for their turn, in order.
    internal ICoreList<OutputProfileItem> Waiting => _waiting;

    internal IReadOnlyReactiveProperty<OutputProfileItem?> Current => _current;

    // An output that ran to its end, failed or was stopped. Its Result says which.
    internal event Action<OutputProfileItem>? Ended;

    internal void Add(IEnumerable<OutputProfileItem> items)
    {
        _stopsAfterCurrent = false;
        foreach (OutputProfileItem item in items)
        {
            if (item != _current.Value && !_waiting.Contains(item)) _waiting.Add(item);
        }

        if (!_isRunning) _ = RunAsync();
    }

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
        else if (item == _current.Value) item.Cancel();
    }

    // Gives the turn of an output that waits to another one.
    internal void Replace(OutputProfileItem item, OutputProfileItem other)
    {
        int index = _waiting.IndexOf(item);
        if (index < 0 || _waiting.Contains(other)) return;

        _waiting[index] = other;
        Complete(item, null, stopped: true);
    }

    internal void StopAll()
    {
        StopWaiting();
        _current.Value?.Cancel();
    }

    // Takes everything out that has not started. The running output goes on.
    internal void StopWaiting()
    {
        OutputProfileItem[] waiting = [.. _waiting];
        _waiting.Clear();
        foreach (OutputProfileItem item in waiting) Complete(item, null, stopped: true);
    }

    // Lets the running output finish. Those behind it stay where they are until more is asked for.
    internal void StopAfterCurrent() => _stopsAfterCurrent = true;

    private async Task RunAsync()
    {
        _isRunning = true;
        // Held between the exports too, so that nothing else takes the workspace from those that still wait.
        IDisposable? lease = null;
        try
        {
            lease = leases.TryBeginOutputOperation();
            if (lease is null)
            {
                _logger.LogWarning("Could not reserve the workspace before exporting the outputs of the queue.");
                notifications.ShowWarning(ExportStrings.Title, Strings.Output_WorkspaceBusy);
                StopAll();
                return;
            }

            while (_waiting.Count > 0 && !_stopsAfterCurrent)
            {
                OutputProfileItem item = _waiting[0];
                _waiting.RemoveAt(0);
                _current.Value = item;
                bool ran = await RunAsync(item);
                _current.Value = null;
                if (ran) TellEnded(item);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The output queue stopped on an unexpected failure.");
        }
        finally
        {
            lease?.Dispose();
            _isRunning = false;
            _current.Value = null;
        }
    }

    // What follows an export, such as saving the list, is no reason to leave those behind it.
    private void TellEnded(OutputProfileItem item)
    {
        try
        {
            Ended?.Invoke(item);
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
