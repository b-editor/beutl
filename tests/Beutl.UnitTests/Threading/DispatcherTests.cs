using System.Diagnostics;
using System.Globalization;
using Beutl.Threading;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.UnitTests.Threading;

public class DispatcherTests
{
    [Test]
    public void Invoke()
    {
        int id = Environment.CurrentManagedThreadId;
        var dispatcher = Dispatcher.Spawn();

        int dispatcherId = dispatcher.Invoke(() => Environment.CurrentManagedThreadId);
        Assert.That(id, Is.Not.EqualTo(dispatcherId));

        dispatcher.Shutdown();
    }

    [Test]
    public void Invoke_WithTimeout_ReturnsTheResult()
    {
        var dispatcher = Dispatcher.Spawn();

        Assert.That(dispatcher.Invoke(() => 42, TimeSpan.FromMinutes(1)), Is.EqualTo(42));

        dispatcher.Shutdown();
    }

    [Test]
    public void Invoke_WithTimeout_DropsAnOperationStillQueuedAtTheDeadline()
    {
        var dispatcher = Dispatcher.Spawn();
        using var release = new ManualResetEventSlim();
        dispatcher.Dispatch(() => release.Wait(TimeSpan.FromMinutes(1)));
        bool ran = false;

        Assert.Throws<TimeoutException>(() => dispatcher.Invoke(() => { ran = true; }, TimeSpan.FromMilliseconds(50)));
        release.Set();
        dispatcher.Invoke(() => { });

        Assert.That(ran, Is.False);
        dispatcher.Shutdown();
    }

    [Test]
    public async Task InvokeAsync()
    {
        int id = Environment.CurrentManagedThreadId;
        var dispatcher = Dispatcher.Spawn();

        int dispatcherId = await dispatcher.InvokeAsync(async () => await Task.FromResult(Environment.CurrentManagedThreadId));
        Assert.That(id, Is.Not.EqualTo(dispatcherId));

        dispatcher.Shutdown();
    }

    private static IEnumerable<TestCaseData> CanceledInvocations()
    {
        yield return Case("InvokeVoid", (d, ct) =>
        {
            d.Invoke(() => { }, ct: ct);
            return Task.CompletedTask;
        });
        yield return Case("Invoke", (d, ct) =>
        {
            d.Invoke(() => 100, ct: ct);
            return Task.CompletedTask;
        });
        yield return Case("InvokeSyncVoid", (d, ct) => d.InvokeAsync(() => { }, ct: ct));
        yield return Case("InvokeAsyncVoid", (d, ct) => d.InvokeAsync(async () => await Task.Delay(100), ct: ct));
        yield return Case("InvokeSync", (d, ct) => d.InvokeAsync(() => 100, ct: ct));
        yield return Case("InvokeAsync", (d, ct) => d.InvokeAsync(async () => await Task.FromResult(100), ct: ct));

        static TestCaseData Case(string name, Func<Dispatcher, CancellationToken, Task> invoke)
            => new TestCaseData(invoke).SetArgDisplayNames(name);
    }

    [TestCaseSource(nameof(CanceledInvocations))]
    public async Task Invoke_WithCanceledToken_Throws(Func<Dispatcher, CancellationToken, Task> invoke)
    {
        var dispatcher = Dispatcher.Spawn();

        await Assert.CatchAsync<OperationCanceledException>(() => invoke(dispatcher, new CancellationToken(true)));

        dispatcher.Shutdown();
    }

    [Test]
    public async Task Schedule()
    {
        var dispatcher = Dispatcher.Spawn();
        var scheduledAt = DateTime.UtcNow;
        var tcs = new TaskCompletionSource<DateTime>();

        dispatcher.Schedule(TimeSpan.FromMilliseconds(100), () => { tcs.SetResult(DateTime.UtcNow); });

        var responseAt = await tcs.Task;

        Assert.That(responseAt - scheduledAt, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100)));

        dispatcher.Shutdown();
    }

    [Test]
    public async Task ScheduleAsync()
    {
        var dispatcher = Dispatcher.Spawn();
        var scheduledAt = DateTime.UtcNow;
        var tcs = new TaskCompletionSource<DateTime>();

        dispatcher.Schedule(TimeSpan.FromMilliseconds(100), async () =>
        {
            await Task.CompletedTask;
            tcs.SetResult(DateTime.UtcNow);
        });

        var responseAt = await tcs.Task;

        Assert.That(responseAt - scheduledAt, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100)));

        dispatcher.Shutdown();
    }

    [Test]
    public async Task Schedule_Multiple()
    {
        var timeProvider = new FakeTimeProvider();
        var dispatcher = Dispatcher.Spawn(timeProvider);
        var tcs1 = new TaskCompletionSource();
        var tcs2 = new TaskCompletionSource();
        var delay = TimeSpan.FromMilliseconds(100);

        dispatcher.Schedule(delay, () => tcs1.SetResult());
        dispatcher.Schedule(delay, () => tcs2.SetResult());

        timeProvider.Advance(delay);
        await tcs1.Task;
        await tcs2.Task;

        dispatcher.Shutdown();
    }

    [Test]
    public void SyncContext_Send()
    {
        var dispatcher = Dispatcher.Spawn();
        var context = dispatcher.Invoke(() => SynchronizationContext.Current);
        Assert.That(context, Is.Not.Null, "SynchronizationContext.Current is null");

        bool value = false;
        context!.Send(_ =>
        {
            Thread.Sleep(10);
            value = true;
        }, null);

        Assert.That(value, Is.True, "Send did not execute the action synchronously");

        dispatcher.Shutdown();
    }

    [Test]
    public void SyncContext_Send_Throws()
    {
        var dispatcher = Dispatcher.Spawn();
        var context = dispatcher.Invoke(() => SynchronizationContext.Current);
        Assert.That(context, Is.Not.Null, "SynchronizationContext.Current is null");
        var exception = new Exception();

        Assert.Catch<Exception>(() => context!.Send(_ => throw exception, null));

        dispatcher.Shutdown();
    }

    [Test]
    public void SyncContext_Post()
    {
        var dispatcher = Dispatcher.Spawn();
        var context = dispatcher.Invoke(() => SynchronizationContext.Current);
        Assert.That(context, Is.Not.Null, "SynchronizationContext.Current is null");

        bool value = false;
        context!.Post(_ =>
        {
            Thread.Sleep(10);
            value = true;
        }, null);

        Assert.That(value, Is.False, "Post executed the action synchronously");

        dispatcher.Shutdown();
    }

    [Test]
    public async Task SyncContext_Post_Throws_Handled()
    {
        var dispatcher = Dispatcher.Spawn();
        var context = dispatcher.Invoke(() => SynchronizationContext.Current);
        Assert.That(context, Is.Not.Null, "SynchronizationContext.Current is null");
        var exception = new Exception();
        var tcs = new TaskCompletionSource();
        dispatcher.UnhandledException += (_, args) =>
        {
            Assert.That(args.Exception, Is.EqualTo(exception));
            args.Handled = true;
            tcs.SetResult();
        };

        context!.Post(_ => throw exception, null);

        await tcs.Task;
        dispatcher.Shutdown();
    }

    [Test]
    public async Task SyncContext_Post_Throws_Unhandled()
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher._catchExceptions = true;

        var context = dispatcher.Invoke(() => SynchronizationContext.Current);
        Assert.That(context, Is.Not.Null, "SynchronizationContext.Current is null");
        var exception = new Exception();
        var tcs = new TaskCompletionSource();
        dispatcher.UnhandledException += (_, args) =>
        {
            Assert.That(args.Exception, Is.EqualTo(exception));
            args.Handled = false;
            tcs.SetResult();
        };

        context!.Post(_ => throw exception, null);

        await tcs.Task;
        dispatcher.Shutdown();
    }

    [Test]
    public void HasShutdownStarted_Be_True_When_ShutdownStarted()
    {
        var dispatcher = Dispatcher.Spawn();
        Assert.That(dispatcher.HasShutdownStarted, Is.False);
        dispatcher.ShutdownStarted += (_, _) =>
        {
            Assert.That(dispatcher.HasShutdownStarted, Is.True);
        };

        dispatcher.Shutdown();
    }

    [Test]
    public void HasShutdownFinished_Be_True_When_ShutdownFinished()
    {
        var dispatcher = Dispatcher.Spawn();
        Assert.That(dispatcher.HasShutdownFinished, Is.False);

        dispatcher.Shutdown();

        Assert.That(dispatcher.Thread.Join(TimeSpan.FromSeconds(30)), Is.True);
        Assert.That(dispatcher.HasShutdownFinished, Is.True);
    }

    [Test]
    public void VerifyAccess_Throws_OutsideDispatcherThread()
    {
        var dispatcher = Dispatcher.Spawn();
        Assert.Catch<InvalidOperationException>(() => dispatcher.VerifyAccess());
        dispatcher.Shutdown();
    }

    [Test]
    public void Spawn_With_InitialOperation()
    {
        bool flag = false;
        var dispatcher = Dispatcher.Spawn(() => flag = true);
        dispatcher.Invoke(() => Assert.That(flag, Is.True));
        dispatcher.Shutdown();
    }

    [Test]
    public void Invoke_Inside_DispatcherThread()
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Invoke(() =>
        {
            dispatcher.Invoke(() => Assert.That(dispatcher.CheckAccess(), Is.True));
            Assert.That(dispatcher.Invoke(() => dispatcher.CheckAccess()), Is.True);
        });

        dispatcher.Shutdown();
    }

    // Regression: an operation dispatched after the queue drains but before the wait token exists was missed, and
    // the dispatcher blocked on WaitOne. Each iteration drains the queue and then dispatches into that window.
    [Test]
    public async Task Post_BeforeWaitTokenCreated_OperationExecutedPromptly()
    {
        var dispatcher = Dispatcher.Spawn();

        for (int i = 0; i < 50; i++)
        {
            var operationExecuted = new TaskCompletionSource();

            dispatcher.Invoke(() => { });

            dispatcher.Dispatch(() => operationExecuted.SetResult());

            var completed = await Task.WhenAny(operationExecuted.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.That(completed, Is.EqualTo(operationExecuted.Task),
                $"Iteration {i}: Dispatched operation was not executed promptly; dispatcher may have blocked in WaitForPendingOperations");
        }

        dispatcher.Shutdown();
    }

    // Regression: Shutdown() racing WaitForPendingOperations' lock left a _waitToken nothing cancels, and the
    // dispatcher blocked forever. Each iteration needs a fresh dispatcher because Shutdown is terminal.
    [Test]
    public void Shutdown_RacingWithWaitForPendingOperations_DoesNotDeadlock()
    {
        for (int i = 0; i < 100; i++)
        {
            var dispatcher = Dispatcher.Spawn();

            // Mark background so a thread leaked by a regressed race cannot keep the test process
            // alive after the assertion fails.
            dispatcher.Thread.IsBackground = true;

            // Drain the queue so the dispatcher reaches WaitForPendingOperations, then shut down from
            // this thread to race its lock acquisition.
            dispatcher.Invoke(() => { });
            dispatcher.Shutdown();

            // Join the thread rather than poll HasShutdownFinished: the thread exits only when the
            // dispatcher loop ends, the exact condition under test. A timeout here means deadlock.
            Assert.That(
                dispatcher.Thread.Join(TestLimits.Hang),
                Is.True,
                $"Iteration {i}: dispatcher deadlocked in WaitForPendingOperations after Shutdown");
        }
    }

    // Regression: an unguarded negative `next - now` (timer slips past between flush and wait)
    // used to throw in CancelAfter and kill the dispatcher thread.
    [Test]
    public void Schedule_WhenTimerElapsesBetweenFlushAndWait_DoesNotCrashDispatcher()
    {
        // step < delay < 2*step: timer is future at the flush read (+10) but past at the wait read (+20).
        var timeProvider = new AdvancingTimeProvider(DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(10));
        var dispatcher = Dispatcher.Spawn(timeProvider);
        var tcs = new TaskCompletionSource();

        dispatcher.Schedule(TimeSpan.FromMilliseconds(15), () => tcs.SetResult());

        Assert.That(tcs.Task.Wait(TestLimits.Hang), Is.True,
            "Scheduled operation did not run; the dispatcher likely crashed on CancelAfter with a negative delay.");

        dispatcher.Shutdown();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DispatchAsync_FaultedTask_ForwardsExceptionToUnhandledException(bool continueOnCapturedContext)
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        var expected = new InvalidOperationException("Async dispatch failure");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource<(Exception Exception, bool OnDispatcherThread)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        dispatcher.UnhandledException += (_, args) =>
        {
            args.Handled = true;
            reported.TrySetResult((args.Exception, dispatcher.CheckAccess()));
        };

        try
        {
            dispatcher.Dispatch(async () =>
            {
                started.TrySetResult();
                await gate.Task.ConfigureAwait(continueOnCapturedContext);
                throw expected;
            });

            await started.Task.WaitAsync(TestLimits.Hang);
            // Wait for ObserveAsyncOperation to return with the incomplete task before faulting it.
            await dispatcher.InvokeAsync(() => { }).WaitAsync(TestLimits.Hang);
            gate.TrySetResult();

            (Exception actual, bool onDispatcherThread) = await reported.Task.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(actual, Is.SameAs(expected));
                Assert.That(onDispatcherThread, Is.True);
            });
        }
        finally
        {
            gate.TrySetResult();
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task DispatchAsync_FaultedAfterShutdown_TracesUnhandledException()
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        var expected = new InvalidOperationException("Late post-shutdown async dispatch failure");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var traced = new TaskCompletionSource<(TraceEventType EventType, string Message)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        using var listener = new RecordingTraceListener((eventType, message) =>
        {
            if (message.Contains(expected.Message, StringComparison.Ordinal))
            {
                traced.TrySetResult((eventType, message));
            }
        });

        try
        {
            dispatcher.Dispatch(async () =>
            {
                started.TrySetResult();
                await gate.Task.ConfigureAwait(false);
                throw expected;
            });

            await started.Task.WaitAsync(TestLimits.Hang);
            await dispatcher.InvokeAsync(() => { }).WaitAsync(TestLimits.Hang);

            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);

            gate.TrySetResult();

            (TraceEventType eventType, string message) = await traced.Task.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(eventType, Is.EqualTo(TraceEventType.Error));
                Assert.That(message, Does.Contain(nameof(InvalidOperationException)));
            });
        }
        finally
        {
            gate.TrySetResult();
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task DispatchAsync_FaultedAfterShutdown_WhenHandled_DoesNotTraceError()
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        var expected = new InvalidOperationException("Handled post-shutdown async dispatch failure");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource();
        var handled = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        int traceCount = 0;

        dispatcher.UnhandledException += (_, args) =>
        {
            args.Handled = true;
            handled.TrySetResult(args.Exception);
        };

        using var listener = new RecordingTraceListener((eventType, message) =>
        {
            if (eventType == TraceEventType.Error && message.Contains(expected.Message, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref traceCount);
            }
        });

        try
        {
            dispatcher.Dispatch(async () =>
            {
                started.TrySetResult();
                await gate.Task.ConfigureAwait(false);
                throw expected;
            });

            await started.Task.WaitAsync(TestLimits.Hang);
            await dispatcher.InvokeAsync(() => { }).WaitAsync(TestLimits.Hang);

            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);

            gate.TrySetResult();

            Exception actual = await handled.Task.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(actual, Is.SameAs(expected));
                Assert.That(Volatile.Read(ref traceCount), Is.EqualTo(0));
            });
        }
        finally
        {
            gate.TrySetResult();
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);
        }
    }

    [Test]
    public async Task DispatchAsync_CanceledTask_DoesNotRaiseUnhandledException()
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? unhandled = null;

        dispatcher.UnhandledException += (_, args) =>
        {
            unhandled = args.Exception;
            args.Handled = true;
        };

        try
        {
            dispatcher.Dispatch(async () =>
            {
                started.TrySetResult();
                await gate.Task;
                reachedEnd.TrySetResult();
                throw new OperationCanceledException();
            });

            await started.Task.WaitAsync(TestLimits.Hang);
            await dispatcher.InvokeAsync(() => { }).WaitAsync(TestLimits.Hang);
            gate.TrySetResult();
            await reachedEnd.Task.WaitAsync(TestLimits.Hang);

            // Drain any follow-up high-priority exception report if one were posted.
            await dispatcher.InvokeAsync(() => { }).WaitAsync(TestLimits.Hang);

            Assert.That(unhandled, Is.Null);
        }
        finally
        {
            gate.TrySetResult();
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);
        }
    }

    [Test]
    public async Task ScheduleAsync_FaultedTask_ForwardsExceptionToUnhandledException()
    {
        var timeProvider = new FakeTimeProvider();
        var dispatcher = Dispatcher.Spawn(timeProvider);
        dispatcher.Thread.IsBackground = true;
        var expected = new InvalidOperationException("Async schedule failure");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource<(Exception Exception, bool OnDispatcherThread)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        dispatcher.UnhandledException += (_, args) =>
        {
            args.Handled = true;
            reported.TrySetResult((args.Exception, dispatcher.CheckAccess()));
        };

        try
        {
            var delay = TimeSpan.FromSeconds(5);
            dispatcher.Schedule(delay, async () =>
            {
                started.TrySetResult();
                await gate.Task.ConfigureAwait(false);
                throw expected;
            });

            // Wait until the dispatcher has drained startup work, then advance the fake clock past the delay.
            await dispatcher.InvokeAsync(() => { }).WaitAsync(TestLimits.Hang);
            timeProvider.Advance(delay);
            await started.Task.WaitAsync(TestLimits.Hang);
            // Wait for ObserveAsyncOperation to return with the incomplete task before faulting it.
            await dispatcher.InvokeAsync(() => { }).WaitAsync(TestLimits.Hang);
            gate.TrySetResult();

            (Exception actual, bool onDispatcherThread) = await reported.Task.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(actual, Is.SameAs(expected));
                Assert.That(onDispatcherThread, Is.True);
            });
        }
        finally
        {
            gate.TrySetResult();
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);
        }
    }

    [Test]
    public void Shutdown_CalledMultipleTimes_RaisesShutdownStartedOnce()
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        int shutdownStartedCount = 0;
        dispatcher.ShutdownStarted += (_, _) =>
        {
            Interlocked.Increment(ref shutdownStartedCount);
            // Re-entrant Shutdown() inside the event handler must also be ignored.
            dispatcher.Shutdown();
        };

        dispatcher.Shutdown();
        dispatcher.Shutdown();

        Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);
        dispatcher.Shutdown();

        Assert.That(shutdownStartedCount, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvokeAsync_PendingWhenShutdownOccurs_CompletesAsCanceled(bool returnsValue)
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        using var blockerStarted = new ManualResetEventSlim();
        using var releaseBlocker = new ManualResetEventSlim();
        bool queuedRan = false;

        try
        {
            dispatcher.Dispatch(() =>
            {
                blockerStarted.Set();
                releaseBlocker.Wait(TestLimits.Hang);
            });

            Assert.That(blockerStarted.Wait(TestLimits.Hang), Is.True);

            Task pending = returnsValue
                ? dispatcher.InvokeAsync(() => { queuedRan = true; return 42; })
                : dispatcher.InvokeAsync(() => { queuedRan = true; });

            dispatcher.Shutdown();

            await Assert.ThrowsAsync<TaskCanceledException>(
                async () => await pending.WaitAsync(TestLimits.Hang));

            Assert.Multiple(() =>
            {
                Assert.That(pending.IsCanceled, Is.True);
                Assert.That(queuedRan, Is.False);
            });
        }
        finally
        {
            releaseBlocker.Set();
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvokeAsync_AfterShutdown_ReturnsCanceledTask(bool returnsValue)
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        dispatcher.Shutdown();
        Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);

        bool invoked = false;
        Task task = returnsValue
            ? dispatcher.InvokeAsync(() => { invoked = true; return 42; })
            : dispatcher.InvokeAsync(() => { invoked = true; });

        await Assert.ThrowsAsync<TaskCanceledException>(
            async () => await task.WaitAsync(TestLimits.Hang));

        Assert.Multiple(() =>
        {
            Assert.That(task.IsCanceled, Is.True);
            Assert.That(invoked, Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Shutdown_WithExecuteSynchronouslyContinuationWaitingOnAnotherPendingInvoke_DoesNotHang(bool returnsValue)
    {
        var dispatcher = Dispatcher.Spawn();
        dispatcher.Thread.IsBackground = true;
        using var blockerStarted = new ManualResetEventSlim();
        using var releaseBlocker = new ManualResetEventSlim();

        try
        {
            dispatcher.Dispatch(() =>
            {
                blockerStarted.Set();
                releaseBlocker.Wait(TestLimits.Hang);
            });

            Assert.That(blockerStarted.Wait(TestLimits.Hang), Is.True);

            Task first = returnsValue
                ? dispatcher.InvokeAsync(() => 1)
                : dispatcher.InvokeAsync(() => { });
            Task second = returnsValue
                ? dispatcher.InvokeAsync(() => 2)
                : dispatcher.InvokeAsync(() => { });

            Task continuation = first.ContinueWith(
                _ =>
                {
                    try
                    {
                        second.Wait(TestLimits.Hang);
                    }
                    catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is TaskCanceledException))
                    {
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            await Task.Run(dispatcher.Shutdown).WaitAsync(TestLimits.Hang);
            await continuation.WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(first.IsCanceled, Is.True);
                Assert.That(second.IsCanceled, Is.True);
            });
        }
        finally
        {
            releaseBlocker.Set();
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);
        }
    }

    // Advances a fixed step per GetUtcNow() so a timer deterministically slips past between
    // the dispatcher's flush and wait clock reads.
    private sealed class AdvancingTimeProvider(DateTimeOffset start, TimeSpan step) : TimeProvider
    {
        private readonly object _lock = new();
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                DateTimeOffset now = _now;
                _now += step;
                return now;
            }
        }
    }

    private sealed class RecordingTraceListener : TraceListener
    {
        private readonly Action<TraceEventType, string> _onEvent;

        public RecordingTraceListener(Action<TraceEventType, string> onEvent)
        {
            _onEvent = onEvent;
            Trace.Listeners.Add(this);
        }

        public override void TraceEvent(
            TraceEventCache? eventCache,
            string source,
            TraceEventType eventType,
            int id,
            string? message)
        {
            if (message is not null)
            {
                _onEvent(eventType, message);
            }
        }

        public override void TraceEvent(
            TraceEventCache? eventCache,
            string source,
            TraceEventType eventType,
            int id,
            string? format,
            params object?[]? args)
        {
            if (format is null)
            {
                return;
            }

            string message = args is { Length: > 0 }
                ? string.Format(CultureInfo.InvariantCulture, format, args)
                : format;
            _onEvent(eventType, message);
        }

        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message)
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Trace.Listeners.Remove(this);
            }

            base.Dispose(disposing);
        }
    }
}
