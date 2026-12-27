namespace Beutl.Threading;

internal sealed class QueueSynchronizationContext(Dispatcher dispatcher, TimeProvider timeProvider) : SynchronizationContext
{
    // Re-arm long waits until the deadline, keeping each timer within int.MaxValue milliseconds.
    private static readonly TimeSpan s_maxWaitDelay = TimeSpan.FromMilliseconds(int.MaxValue);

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
    private volatile bool _hasShutdownStarted;

    public event EventHandler<DispatcherUnhandledExceptionEventArgs>? UnhandledException;

    public event EventHandler? ShutdownStarted;

    public event EventHandler? ShutdownFinished;

    public bool HasShutdownFinished { get => _hasShutdownFinished; private set => _hasShutdownFinished = value; }

    public bool HasShutdownStarted { get => _hasShutdownStarted; private set => _hasShutdownStarted = value; }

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

        HasShutdownFinished = true;
        ShutdownFinished?.Invoke(dispatcher, EventArgs.Empty);
    }

    internal void Shutdown()
    {
        // Under the same lock as Start()'s _running write, so a dispatcher thread still on its way
        // into the loop observes this shutdown instead of overwriting it.
        lock (this)
        {
            HasShutdownStarted = true;
            _running = false;
            if (_waitState == WaitStateMonitor)
            {
                Monitor.PulseAll(this);
            }
            _waitToken?.Cancel();
        }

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
        var task = new Task(operation, ct);
        Post(priority, () => RunSynchronously(task), ct);
        return task;
    }

    internal Task<T> Send<T>(DispatchPriority priority, Func<T> operation, CancellationToken ct)
    {
        var task = new Task<T>(operation, ct);
        Post(priority, () => RunSynchronously(task), ct);
        return task;
    }

    private static void RunSynchronously(Task task)
    {
        try
        {
            task.RunSynchronously();
        }
        catch (InvalidOperationException) when (task.IsCanceled)
        {
            // Cancellation can complete the task after DispatcherOperation checks the token.
            // The returned task already carries the cancellation; the dispatcher has no failure.
        }
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        Post(DispatchPriority.High, () => d(state), default);
    }

    internal void Post(DispatchPriority priority, Action operation, CancellationToken ct)
    {
        _operationQueue.Enqueue(new(operation, priority, ct));
        WakeDispatcher();
    }

    internal void Post(DispatcherOperation operation)
    {
        _operationQueue.Enqueue(operation);
        WakeDispatcher();
    }

    internal void PostDelayed(DateTimeOffset dateTime, DispatchPriority priority, Action action, CancellationToken ct)
    {
        _timerQueue.Enqueue(dateTime, priority, action, ct);
        WakeDispatcher();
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
