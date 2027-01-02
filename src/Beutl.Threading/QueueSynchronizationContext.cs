using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace Beutl.Threading;

internal sealed class QueueSynchronizationContext(Dispatcher dispatcher, TimeProvider timeProvider) : SynchronizationContext
{
    // Re-arm long waits until the deadline, keeping each timer within int.MaxValue milliseconds.
    private static readonly TimeSpan s_maxWaitDelay = TimeSpan.FromMilliseconds(int.MaxValue);
    private static readonly Task s_shutdownCanceledTask = CreateShutdownCanceledTask();

    private readonly OperationQueue _operationQueue = new();
    private readonly TimerQueue _timerQueue = new(timeProvider);

    private const int WaitStateNone = 0;
    private const int WaitStateMonitor = 1;
    private const int WaitStateToken = 2;

    // _running and the shutdown flags below are written on one thread and read on others without the lock;
    // volatile stops a stale read that misses a shutdown on weak-memory architectures.
    private volatile bool _running;
    private int _waitState;
    private CancellationTokenSource? _waitToken;

    private volatile bool _hasShutdownFinished;
    private int _shutdownStarted;

    public event EventHandler<DispatcherUnhandledExceptionEventArgs>? UnhandledException;

    public event EventHandler? ShutdownStarted;

    public event EventHandler? ShutdownFinished;

    public bool HasShutdownFinished { get => _hasShutdownFinished; private set => _hasShutdownFinished = value; }

    public bool HasShutdownStarted => Volatile.Read(ref _shutdownStarted) != 0;

    internal void Start()
    {
        lock (this)
        {
            // Shutdown() can run before this thread gets here; setting _running back to true would restart a
            // stopped loop that nothing stops again, so the dispatcher would never raise ShutdownFinished.
            if (!HasShutdownStarted)
                _running = true;
        }

        while (_running)
        {
            ExecuteAvailableOperations();
            WaitForPendingOperations();
        }

        DrainPendingOperations();
        HasShutdownFinished = true;
        ShutdownFinished?.Invoke(dispatcher, EventArgs.Empty);
    }

    internal void Shutdown()
    {
        // Under the same lock as Start()'s _running write, so a dispatcher thread still on its way
        // into the loop observes this shutdown instead of overwriting it.
        lock (this)
        {
            if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
                return;

            _running = false;
            if (_waitState == WaitStateMonitor)
            {
                Monitor.PulseAll(this);
            }
            _waitToken?.Cancel();
        }

        DrainPendingOperations();
        ShutdownStarted?.Invoke(dispatcher, EventArgs.Empty);
    }

    private void ExecuteAvailableOperations()
    {
        FlushTimerQueue();

        while (_running && _operationQueue.TryDequeue(out DispatcherOperation? operation))
        {
            try
            {
                // Each frame leaves autoreleased Metal objects on the render thread, and nothing else drains them.
                using var pool = AutoreleasePool.Open();
                operation.Run();
            }
            catch (Exception ex)
            {
                var args = new DispatcherUnhandledExceptionEventArgs(ex);
                UnhandledException?.Invoke(dispatcher, args);
                if (!args.Handled)
                {
                    throw;
                }
            }

            FlushTimerQueue();
        }
    }

    private void WaitForPendingOperations()
    {
        if (!_running)
            return;

        CancellationTokenSource? cts = null;
        lock (this)
        {
            // Publish WaitStateMonitor with a full fence before re-checking the queues so any concurrent
            // Post/PostDelayed either becomes visible here or observes the wait state and wakes us.
            Interlocked.Exchange(ref _waitState, WaitStateMonitor);

            // Shutdown() may have cleared _running since the check above; bail out so we
            // don't block forever.
            if (!_running || _operationQueue.Any(DispatchPriority.Low))
            {
                Volatile.Write(ref _waitState, WaitStateNone);
                return;
            }

            if (_timerQueue.Next is { } next)
            {
                cts = CreateWaitTokenSource(next);
                _waitToken = cts;
                Volatile.Write(ref _waitState, WaitStateToken);
            }
            else
            {
                try
                {
                    Monitor.Wait(this);
                }
                finally
                {
                    Volatile.Write(ref _waitState, WaitStateNone);
                }

                return;
            }
        }

        cts.Token.WaitHandle.WaitOne();

        lock (this)
        {
            _waitToken = null;
            Volatile.Write(ref _waitState, WaitStateNone);
        }

        // Dispose after clearing _waitToken: other threads see null and won't cancel it.
        cts.Dispose();
    }

    // Called with the lock on this held.
    private CancellationTokenSource CreateWaitTokenSource(DateTimeOffset next)
    {
        CancellationTokenSource cts;
        DateTimeOffset now = timeProvider.GetUtcNow();
        TimeSpan delay = next - now;
        if (delay <= TimeSpan.Zero)
        {
            // The deadline has already passed; wake immediately without arming a timer.
            cts = new CancellationTokenSource();
            cts.Cancel();
        }
        else
        {
            TimeSpan waitDelay = delay < s_maxWaitDelay ? delay : s_maxWaitDelay;
            cts = new CancellationTokenSource(waitDelay, timeProvider);
            DateTimeOffset wakeAt = now + waitDelay;
            DateTimeOffset armedAt = now;
            while (!cts.IsCancellationRequested)
            {
                DateTimeOffset currentTime = timeProvider.GetUtcNow();
                if (wakeAt <= currentTime)
                {
                    cts.Cancel();
                    break;
                }
                // Cancellation timers have millisecond precision. Do not chase the
                // sub-millisecond cost of reading a continuously advancing system clock.
                if (currentTime - armedAt < TimeSpan.FromMilliseconds(1))
                    break;

                // Timer creation and Change both start a relative delay. Recheck after
                // each arm so a clock advance in either operation cannot extend the deadline.
                armedAt = currentTime;
                cts.CancelAfter(wakeAt - currentTime);
            }
        }

        return cts;
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (dispatcher.CheckAccess())
        {
            d(state);
            return;
        }

        Send(DispatchPriority.High, () => d(state), default).Wait();
    }

    internal Task Send(DispatchPriority priority, Action operation, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled(ct);

        if (HasShutdownStarted)
            return s_shutdownCanceledTask;

        var tcs = new TaskCompletionSource();
        CancellationTokenRegistration registration = default;

        void CancelOperation()
        {
            registration.Unregister();
            if (ct.IsCancellationRequested)
                tcs.TrySetCanceled(ct);
            else
                tcs.TrySetCanceled();
        }

        var dispatcherOp = new DispatcherOperation(() =>
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    registration.Unregister();
                    tcs.TrySetCanceled(ct);
                    return;
                }

                operation();
                registration.Unregister();
                tcs.TrySetResult();
            }
            catch (OperationCanceledException oce) when (ct.IsCancellationRequested && oce.CancellationToken == ct)
            {
                registration.Unregister();
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                registration.Unregister();
                tcs.TrySetException(ex);
            }
        }, priority, ct, CancelOperation);

        if (ct.CanBeCanceled)
        {
            registration = ct.UnsafeRegister(static state => ((DispatcherOperation)state!).Cancel(), dispatcherOp);
        }

        if (!PostCore(dispatcherOp))
        {
            dispatcherOp.Cancel();
        }

        return tcs.Task;
    }

    internal Task<T> Send<T>(DispatchPriority priority, Func<T> operation, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        if (HasShutdownStarted)
            return ShutdownCanceledTask<T>.Instance;

        var tcs = new TaskCompletionSource<T>();
        CancellationTokenRegistration registration = default;

        void CancelOperation()
        {
            registration.Unregister();
            if (ct.IsCancellationRequested)
                tcs.TrySetCanceled(ct);
            else
                tcs.TrySetCanceled();
        }

        var dispatcherOp = new DispatcherOperation(() =>
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    registration.Unregister();
                    tcs.TrySetCanceled(ct);
                    return;
                }

                T result = operation();
                registration.Unregister();
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce) when (ct.IsCancellationRequested && oce.CancellationToken == ct)
            {
                registration.Unregister();
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                registration.Unregister();
                tcs.TrySetException(ex);
            }
        }, priority, ct, CancelOperation);

        if (ct.CanBeCanceled)
        {
            registration = ct.UnsafeRegister(static state => ((DispatcherOperation)state!).Cancel(), dispatcherOp);
        }

        if (!PostCore(dispatcherOp))
        {
            dispatcherOp.Cancel();
        }

        return tcs.Task;
    }

    internal void ReportAsyncException(Exception exception)
    {
        var op = new DispatcherOperation(
            () => ExceptionDispatchInfo.Capture(exception).Throw(),
            DispatchPriority.High,
            CancellationToken.None,
            onCancel: () => InvokeUnhandledException(exception));

        if (!PostCore(op))
        {
            op.Cancel();
        }
    }

    private void InvokeUnhandledException(Exception exception)
    {
        var args = new DispatcherUnhandledExceptionEventArgs(exception);
        UnhandledException?.Invoke(dispatcher, args);
        if (!args.Handled)
        {
            Trace.TraceError(
                "Unhandled exception from dispatched async operation after dispatcher shutdown: {0}",
                exception);
        }
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        Post(DispatchPriority.High, () => d(state), default);
    }

    internal void Post(DispatchPriority priority, Action operation, CancellationToken ct)
    {
        if (HasShutdownStarted)
            return;

        var op = new DispatcherOperation(operation, priority, ct);
        if (!PostCore(op))
        {
            op.Cancel();
        }
    }

    internal void Post(DispatcherOperation operation)
    {
        if (!PostCore(operation))
        {
            operation.Cancel();
        }
    }

    internal void PostDelayed(DateTimeOffset dateTime, DispatchPriority priority, Action action, CancellationToken ct)
    {
        if (HasShutdownStarted)
            return;

        var op = new DispatcherOperation(action, priority, ct);
        if (!_timerQueue.TryEnqueue(dateTime, op))
        {
            op.Cancel();
            return;
        }

        WakeDispatcher();
    }

    private bool PostCore(DispatcherOperation operation)
    {
        if (!_operationQueue.TryEnqueue(operation))
            return false;

        WakeDispatcher();
        return true;
    }

    private void DrainPendingOperations()
    {
        if (_operationQueue.CloseAndDrain() is { } drained)
        {
            foreach (DispatcherOperation operation in drained)
            {
                CancelDrainedOperation(operation);
            }
        }

        if (_timerQueue.CloseAndDrain() is { } drainedTimers)
        {
            foreach (DispatcherOperation operation in drainedTimers)
            {
                CancelDrainedOperation(operation);
            }
        }
    }

    private static void CancelDrainedOperation(DispatcherOperation operation)
    {
        if (operation.HasCancelCallback)
        {
            // Cancel off the shutdown path so ExecuteSynchronously continuations attached to one pending
            // Task cannot block Shutdown() or prevent later drained Tasks from being canceled.
            ThreadPool.UnsafeQueueUserWorkItem(static op => op.Cancel(), operation, preferLocal: false);
        }
        else
        {
            operation.Cancel();
        }
    }

    private static Task CreateShutdownCanceledTask()
    {
        var tcs = new TaskCompletionSource();
        tcs.SetCanceled();
        return tcs.Task;
    }

    private static class ShutdownCanceledTask<T>
    {
        public static readonly Task<T> Instance = Create();

        private static Task<T> Create()
        {
            var tcs = new TaskCompletionSource<T>();
            tcs.SetCanceled();
            return tcs.Task;
        }
    }

    private void WakeDispatcher()
    {
        // Full fence ensures our preceding queue enqueue is globally visible before checking _waitState.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _waitState) == WaitStateNone)
            return;

        lock (this)
        {
            int state = _waitState;
            if (state == WaitStateMonitor)
            {
                Monitor.Pulse(this);
            }
            else if (state == WaitStateToken)
            {
                _waitToken?.Cancel();
            }
        }
    }

    private void FlushTimerQueue()
    {
        while (_timerQueue.TryDequeue(out List<DispatcherOperation>? operations))
        {
            foreach (DispatcherOperation operation in operations)
            {
                Post(operation);
            }
        }
    }
}
