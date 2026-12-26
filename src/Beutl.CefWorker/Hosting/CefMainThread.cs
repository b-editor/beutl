using System.Collections.Concurrent;
using System.Diagnostics;
using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>
/// The thread CEF runs its browser process on: it runs the work posted to it between the turns of CEF's own message loop.
/// </summary>
/// <remarks>
/// CEF is started with its external message pump, which is the one loop every operating system offers. macOS
/// insists on the process's main thread for it, and Windows and Linux allow it, so the worker uses the main thread
/// everywhere. <see cref="SynchronizationContext"/> makes <c>await</c> continue here, so the code that drives pages is
/// written once without locks.
/// </remarks>
internal sealed class CefMainThread : SynchronizationContext
{
    // CEF asks for a turn through OnScheduleMessagePumpWork; without a request it is still given one this often.
    private static readonly TimeSpan s_idleInterval = TimeSpan.FromMilliseconds(20);

    // A page that waits for something CEF does gets a turn of CEF's loop on every pass for this long, as a frame is ready within a
    // millisecond or two. A reply that takes longer, such as a seek that runs for seconds, is not worth a core: from then on the
    // loop turns when CEF asks for it or work is queued, and otherwise once a millisecond.
    private static readonly long s_spinTicks = Stopwatch.Frequency / 20;

    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private long _pumpDueTicks = long.MaxValue;
    private long _busySinceTicks;
    private int _threadId;
    private volatile bool _stopping;

    public static new CefMainThread? Current { get; private set; }

    /// <summary>Set while a page waits for something CEF does, so the loop turns more often.</summary>
    public int BusyCount;

    public bool IsMainThread => Environment.CurrentManagedThreadId == Volatile.Read(ref _threadId);

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        _wake.Set();
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (IsMainThread)
        {
            d(state);
            return;
        }

        using var done = new ManualResetEventSlim();
        Exception? failure = null;
        Post(
            _ =>
            {
                try
                {
                    d(state);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    done.Set();
                }
            },
            null
        );
        done.Wait();
        if (failure is not null)
        {
            throw new InvalidOperationException("The work on the CEF thread failed.", failure);
        }
    }

    /// <summary>Asks for a turn of CEF's loop <paramref name="delayMs"/> from now; callable from any thread.</summary>
    public void SchedulePumpWork(long delayMs)
    {
        long due = Stopwatch.GetTimestamp() + Math.Max(0, delayMs) * Stopwatch.Frequency / 1000;
        long current;
        do
        {
            current = Interlocked.Read(ref _pumpDueTicks);
            if (due >= current)
            {
                break;
            }
        } while (Interlocked.CompareExchange(ref _pumpDueTicks, due, current) != current);

        _wake.Set();
    }

    public void Stop()
    {
        _stopping = true;
        _wake.Set();
    }

    /// <summary>Runs the loop until <see cref="Stop"/>; call it on the main thread.</summary>
    public void Run()
    {
        Volatile.Write(ref _threadId, Environment.CurrentManagedThreadId);
        SetSynchronizationContext(this);
        Current = this;
        try
        {
            while (!_stopping)
            {
                // What is queued now; work that this work queues waits for the next turn, so that CEF gets one.
                for (int pending = _queue.Count; pending > 0 && _queue.TryDequeue(out var item); pending--)
                {
                    item.Callback(item.State);
                }

                long now = Stopwatch.GetTimestamp();
                bool busy = Volatile.Read(ref BusyCount) > 0;
                if (Interlocked.Read(ref _pumpDueTicks) <= now || busy)
                {
                    Interlocked.Exchange(
                        ref _pumpDueTicks,
                        now + (long)(s_idleInterval.TotalSeconds * Stopwatch.Frequency)
                    );
                    unsafe
                    {
                        CefLibrary.cef_do_message_loop_work();
                    }

                    // Work that CEF's own turn queued, such as a continuation of a finished request, runs next. While a page
                    // waits for a frame the loop turns as fast as it can, and then only as often as the wait below.
                    if (_queue.IsEmpty)
                    {
                        if (!busy || now - Volatile.Read(ref _busySinceTicks) < s_spinTicks)
                        {
                            Thread.Yield();
                        }
                        else
                        {
                            // Set by a request for a turn of CEF's loop and by queued work, so that neither waits for the timeout.
                            _wake.WaitOne(1);
                        }
                    }

                    continue;
                }

                if (!_queue.IsEmpty)
                {
                    continue;
                }

                long wait = Interlocked.Read(ref _pumpDueTicks) - now;
                int milliseconds = (int)
                    Math.Clamp(wait * 1000 / Stopwatch.Frequency, 1, (long)s_idleInterval.TotalMilliseconds);
                _wake.WaitOne(milliseconds);
            }
        }
        finally
        {
            SetSynchronizationContext(null);
            Current = null;
        }
    }

    /// <summary>Marks the loop busy until the returned scope is disposed; CEF then gets a turn on every pass.</summary>
    public BusyScope Busy()
    {
        if (Interlocked.Increment(ref BusyCount) == 1)
        {
            Volatile.Write(ref _busySinceTicks, Stopwatch.GetTimestamp());
        }

        _wake.Set();
        return new BusyScope(this);
    }

    internal readonly struct BusyScope(CefMainThread owner) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref owner.BusyCount);
    }
}

internal static class CefMainThreadExtensions
{
    /// <summary>Runs <paramref name="work"/> on the CEF thread, and completes with its result.</summary>
    public static Task<T> InvokeAsync<T>(this CefMainThread thread, Func<Task<T>> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        thread.Post(
            _ =>
            {
                try
                {
                    Task<T> task = work();
                    task.ContinueWith(
                        static (finished, state) =>
                        {
                            var target = (TaskCompletionSource<T>)state!;
                            if (finished.IsFaulted)
                            {
                                target.TrySetException(finished.Exception!.InnerExceptions);
                            }
                            else if (finished.IsCanceled)
                            {
                                target.TrySetCanceled();
                            }
                            else
                            {
                                target.TrySetResult(finished.Result);
                            }
                        },
                        completion,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            },
            null
        );
        return completion.Task;
    }
}
