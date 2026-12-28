using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Threading;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

// Skia's GPU context is thread-affine: releasing a surface off the thread that allocated it
// corrupts the context and faults the render thread later (SIGSEGV inside libSkiaSharp with no
// managed stack). These assert on the backing SKSurface rather than on IsDisposed, which Dispose
// sets before the release runs and so cannot distinguish an inline release from a queued one.
public class RenderTargetThreadAffinityTests
{
    private sealed class ProbeRenderTarget(SKSurface surface) : RenderTarget(surface, 4, 4);

    private static ProbeRenderTarget CreateOnRenderThread(out SKSurface surface)
    {
        SKSurface? created = null;
        ProbeRenderTarget target = RenderThread.Dispatcher.Invoke(() =>
        {
            created = SKSurface.CreateNull(4, 4);
            return new ProbeRenderTarget(created);
        });
        surface = created!;
        return target;
    }

    [Test]
    public void Dispose_from_another_thread_defers_the_release_to_the_owning_thread()
    {
        ProbeRenderTarget target = CreateOnRenderThread(out SKSurface surface);
        using var occupied = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var disposer = new Thread(() =>
        {
            entered.Set();
            target.Dispose();
        })
        { IsBackground = true, Name = "dispose-probe" };

        try
        {
            RenderThread.Dispatcher.Dispatch(() =>
            {
                occupied.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            });
            Assert.That(occupied.Wait(TimeSpan.FromSeconds(30)), Is.True, "the render thread never took the blocker");

            // A dedicated thread rather than the pool: a starved pool could delay Dispose past the
            // observation below and let an inline release pass unnoticed.
            disposer.Start();
            Assert.That(entered.Wait(TimeSpan.FromSeconds(30)), Is.True);
            Assert.That(WaitUntilBlocked(disposer), Is.True,
                "Dispose never blocked while the owning render thread was occupied");

            Assert.That(surface.Handle, Is.Not.EqualTo(IntPtr.Zero),
                "the surface was released while the render thread was blocked, so Dispose released it on the calling thread");
        }
        finally
        {
            release.Set();
        }

        Assert.That(disposer.Join(TimeSpan.FromSeconds(30)), Is.True);
        Assert.That(surface.Handle, Is.EqualTo(IntPtr.Zero), "the surface should be released once the render thread is free");
        Assert.That(target.IsDisposed, Is.True);
    }

    // A target nobody disposed becomes unreachable together with its surface, and SkiaSharp's surface has a finalizer of
    // its own, which knows nothing of the render thread.
    [Test]
    public void An_abandoned_target_leaves_its_surface_to_the_owning_thread()
    {
        using var occupied = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        WeakReference<SKSurface>? abandoned = null;
        SKSurface? surface;

        try
        {
            // Abandoned by the blocker itself: a collection at any time after that finds the render thread occupied.
            RenderThread.Dispatcher.Dispatch(() =>
            {
                abandoned = Abandon();
                occupied.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            });
            Assert.That(occupied.Wait(TimeSpan.FromSeconds(30)), Is.True, "the render thread never took the blocker");

            GC.Collect();
            GC.WaitForPendingFinalizers();

            Assert.That(abandoned!.TryGetTarget(out surface), Is.True, "the target's finalizer never queued the release");
            Assert.That(surface!.Handle, Is.Not.EqualTo(IntPtr.Zero),
                "the surface was released while the render thread was blocked, so a finalizer released it on its own thread");
        }
        finally
        {
            release.Set();
        }

        Assert.That(WaitUntilReleased(surface), Is.True,
            "the queued release should still run once the render thread drains it");
    }

    // Out of the caller's frame, so that nothing on its stack keeps the target alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<SKSurface> Abandon()
    {
        var surface = SKSurface.CreateNull(4, 4);
        _ = new ProbeRenderTarget(surface);
        return new WeakReference<SKSurface>(surface, trackResurrection: true);
    }

    // Slow is not stopped: a dispatcher that has not drained the release yet may be mid-frame and
    // still using what the release would tear down, so waiting must time out into leaving the work
    // queued, never into releasing here.
    [Test]
    public void Dispose_gives_up_waiting_rather_than_releasing_off_a_busy_owning_thread()
    {
        ProbeRenderTarget target = CreateOnRenderThread(out SKSurface surface);
        using var occupied = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        try
        {
            RenderThread.Dispatcher.Dispatch(() =>
            {
                occupied.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            });
            Assert.That(occupied.Wait(TimeSpan.FromSeconds(30)), Is.True, "the render thread never took the blocker");

            Task dispose = Task.Run(target.Dispose);

            Assert.That(dispose.Wait(TimeSpan.FromSeconds(30)), Is.True,
                "Dispose must stop waiting on a busy dispatcher instead of blocking its caller indefinitely");
            Assert.That(surface.Handle, Is.Not.EqualTo(IntPtr.Zero),
                "giving up must leave the release queued, not run it on the calling thread while the render thread is live");
        }
        finally
        {
            release.Set();
        }

        Assert.That(WaitUntilReleased(surface), Is.True,
            "the queued release should still run once the render thread drains it");
    }

    [Test]
    public void A_timed_out_release_completes_when_the_busy_dispatcher_shuts_down()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        using var occupied = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        int executions = 0;
        Task? caller = null;
        bool dispatcherJoined;

        try
        {
            dispatcher.Dispatch(() =>
            {
                occupied.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            });
            Assert.That(occupied.Wait(TestLimits.Hang), Is.True);

            caller = Task.Run(() => GpuResourceRelease.Run(
                dispatcher,
                () => Interlocked.Increment(ref executions)));
            Assert.That(
                SpinWait.SpinUntil(() => caller.IsCompleted, TestLimits.Hang),
                Is.True,
                "Run did not return after its bounded wait");
            Assert.That(executions, Is.Zero);

            dispatcher.Shutdown();
        }
        finally
        {
            release.Set();
            if (!dispatcher.HasShutdownStarted)
                dispatcher.Shutdown();
            dispatcherJoined = dispatcher.Thread.Join(TestLimits.Hang);
        }

        Assert.Multiple(() =>
        {
            Assert.That(caller!.IsCompletedSuccessfully, Is.True);
            Assert.That(dispatcherJoined, Is.True);
            Assert.That(executions, Is.EqualTo(1));
        });
    }

    // Giving up leaves the cleanup queued with IsDisposed still false, so the second Dispose has to
    // be turned away by something claimed before the queue, or the shared paints get disposed twice.
    [Test]
    public void Repeated_canvas_dispose_behind_a_busy_owning_thread_queues_one_cleanup()
    {
        VulkanTestEnvironment.EnsureAvailable();
        ImmediateCanvas canvas = RenderThread.Dispatcher.Invoke(() =>
            new ImmediateCanvas(RenderTarget.CreateNull(4, 4), RenderIntent.Preview, 1f, 1f, new Size(4, 4)));
        using var occupied = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        // Each cleanup flushes once, and an operation carries the observer to the render thread.
        var cleanups = new ConcurrentQueue<ImmediateCanvasFlushKind>();
        using IDisposable observer = ImmediateCanvas.ObserveFlushes(cleanups.Enqueue);

        try
        {
            RenderThread.Dispatcher.Dispatch(() =>
            {
                occupied.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            });
            Assert.That(occupied.Wait(TimeSpan.FromSeconds(30)), Is.True, "the render thread never took the blocker");

            Assert.That(Task.Run(canvas.Dispose).Wait(TimeSpan.FromSeconds(30)), Is.True);
            Assert.That(canvas.IsDisposed, Is.False, "precondition: the first Dispose left the cleanup queued");

            // A guard on IsDisposed alone would queue a rival cleanup here.
            Assert.That(Task.Run(canvas.Dispose).Wait(TestLimits.Hang), Is.True);
        }
        finally
        {
            release.Set();
        }

        RenderThread.Dispatcher.Invoke(() => { });
        Assert.That(canvas.IsDisposed, Is.True);
        Assert.That(cleanups, Is.EqualTo(new[] { ImmediateCanvasFlushKind.CanvasClose }),
            "a second Dispose must be turned away, not queue another cleanup");
    }

    // The deadline exists for a release that never starts. Once it is running on the owner thread,
    // returning early would report free resources that are still being torn down.
    [Test]
    public void A_release_slower_than_the_deadline_is_waited_out_once_it_has_started()
    {
        using var finish = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        var completed = false;

        Task caller = Task.Run(() => GpuResourceRelease.Run(RenderThread.Dispatcher, () =>
        {
            started.Set();
            finish.Wait(TimeSpan.FromSeconds(60));
            completed = true;
        }));

        try
        {
            // A caller the pool never scheduled satisfies the assertion below just as well.
            Assert.That(started.Wait(TimeSpan.FromSeconds(30)), Is.True,
                "the render thread never started the release");

            // Under the finally: a failure would otherwise leave the shared render dispatcher
            // blocked in the callback and take out every later test.
            Assert.That(caller.Wait(TimeSpan.FromSeconds(8)), Is.False,
                "Run returned while the release it started was still executing");
        }
        finally
        {
            finish.Set();
        }

        Assert.That(caller.Wait(TimeSpan.FromSeconds(30)), Is.True);
        Assert.That(completed, Is.True);
    }

    [Test]
    public void Required_operation_keeps_waiting_while_the_dispatcher_is_live()
    {
        using var occupied = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        int result = 0;

        try
        {
            RenderThread.Dispatcher.Dispatch(() =>
            {
                occupied.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            });
            Assert.That(occupied.Wait(TimeSpan.FromSeconds(30)), Is.True);

            Task caller = Task.Run(() =>
                result = GpuResourceRelease.RunRequired(RenderThread.Dispatcher, static () => 42));

            Assert.That(caller.Wait(TimeSpan.FromSeconds(6)), Is.False,
                "a live but busy dispatcher must not turn a valid queued operation into a timeout");
            release.Set();
            Assert.That(caller.Wait(TimeSpan.FromSeconds(30)), Is.True);
            Assert.That(result, Is.EqualTo(42));
        }
        finally
        {
            release.Set();
        }
    }

    [Test]
    public void A_release_that_throws_after_the_wait_was_given_up_leaves_the_dispatcher_usable()
    {
        using var occupied = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        try
        {
            RenderThread.Dispatcher.Dispatch(() =>
            {
                occupied.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            });
            Assert.That(occupied.Wait(TimeSpan.FromSeconds(30)), Is.True, "the render thread never took the blocker");

            Assert.DoesNotThrow(() => GpuResourceRelease.Run(
                RenderThread.Dispatcher,
                static () => throw new InvalidOperationException("release failed after the caller gave up")));
        }
        finally
        {
            release.Set();
        }

        Assert.That(RenderThread.Dispatcher.InvokeAsync(static () => { }).Wait(TimeSpan.FromSeconds(30)), Is.True,
            "the render thread must keep draining after a queued release faulted");
    }

    [Test]
    public void A_required_operation_queued_before_shutdown_is_rejected_once()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        using var occupied = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var callerEntered = new ManualResetEventSlim(false);
        Exception? failure = null;
        int executions = 0;
        var caller = new Thread(() =>
        {
            callerEntered.Set();
            try
            {
                GpuResourceRelease.RunRequired(dispatcher, () => Interlocked.Increment(ref executions));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        { IsBackground = true };

        try
        {
            dispatcher.Dispatch(() =>
            {
                occupied.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            });
            Assert.That(occupied.Wait(TestLimits.Hang), Is.True);
            caller.Start();
            Assert.That(callerEntered.Wait(TestLimits.Hang), Is.True);
            Assert.That(WaitUntilBlocked(caller), Is.True);

            dispatcher.Shutdown();
            Assert.That(caller.Join(TestLimits.Hang), Is.True);
        }
        finally
        {
            release.Set();
            if (!dispatcher.HasShutdownStarted)
                dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.TypeOf<InvalidOperationException>());
            Assert.That(executions, Is.Zero);
        });
    }

    [Test]
    public async Task A_required_operation_that_started_before_shutdown_completes_once()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        using var started = new ManualResetEventSlim(false);
        using var finish = new ManualResetEventSlim(false);
        int executions = 0;
        Task<int> caller = Task.Run(() => GpuResourceRelease.RunRequired(dispatcher, () =>
        {
            started.Set();
            finish.Wait(TimeSpan.FromSeconds(30));
            return Interlocked.Increment(ref executions);
        }));
        int result;
        bool dispatcherJoined;

        try
        {
            Assert.That(started.Wait(TestLimits.Hang), Is.True);
            dispatcher.Shutdown();
            Assert.That(caller.IsCompleted, Is.False);
            finish.Set();
            result = await caller.WaitAsync(TestLimits.Hang);
        }
        finally
        {
            finish.Set();
            if (!dispatcher.HasShutdownStarted)
                dispatcher.Shutdown();
            dispatcherJoined = dispatcher.Thread.Join(TestLimits.Hang);
        }

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(1));
            Assert.That(dispatcherJoined, Is.True);
            Assert.That(executions, Is.EqualTo(1));
        });
    }

    [Test]
    public void A_required_operation_preserves_its_exception_type()
    {
        Assert.Throws<InvalidOperationException>(() =>
            GpuResourceRelease.RunRequired(
                RenderThread.Dispatcher,
                static () => throw new InvalidOperationException("required operation failed")));
    }

    [Test]
    public void Dispose_on_the_owning_thread_releases_inline()
    {
        RenderThread.Dispatcher.Invoke(() =>
        {
            SKSurface surface = SKSurface.CreateNull(4, 4);
            var target = new ProbeRenderTarget(surface);

            target.Dispose();

            Assert.That(surface.Handle, Is.EqualTo(IntPtr.Zero),
                "disposal on the owning thread must release the surface before it returns, not queue it");
            Assert.That(target.IsDisposed, Is.True);
        });
    }

    // Create documents a CPU raster wherever it cannot reach a graphics context, and only the render
    // thread can. Beutl runs several dispatchers - the compose thread and the MediaFoundation thread among
    // them - so "is any dispatcher current" is not that question, and answering it there sends Create into
    // a render-thread-only allocation whose refusal it would report as a failed allocation.
    [Test]
    public void Create_on_a_non_render_dispatcher_rasters_on_the_cpu()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        bool onADispatcher = false;
        bool onTheRenderThread = true;
        bool created = false;
        bool attached = false;

        try
        {
            dispatcher.Invoke(() =>
            {
                onADispatcher = ReferenceEquals(Dispatcher.Current, dispatcher);
                onTheRenderThread = RenderThread.Dispatcher.CheckAccess();

                using RenderTarget? target = RenderTarget.Create(4, 4);
                created = target is not null;
                attached = target?.Texture is not null;
            });
        }
        finally
        {
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TimeSpan.FromSeconds(30));
        }

        Assert.Multiple(() =>
        {
            Assert.That(onADispatcher, Is.True, "the fixture must run on a Beutl dispatcher");
            Assert.That(onTheRenderThread, Is.False, "and that dispatcher must not be the render thread's");
            Assert.That(
                created,
                Is.True,
                "off the render thread Create rasters on the CPU; refusing there reports a failed allocation "
                + "for a target nothing tried to attach");
            Assert.That(attached, Is.False, "a CPU raster carries no backend texture");
        });
    }

    // A flush lets go of what the finished commands used, which the render thread does as well. Two threads at that at the
    // same time broke Skia's list of resources, and Skia stopped the process (#6483).
    [Test]
    public void A_canvas_that_is_closed_outside_the_render_thread_does_not_flush_the_shared_GPU_context()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var flushes = new List<ImmediateCanvasFlushKind>();
        using (ImmediateCanvas.ObserveFlushes(flushes.Add))
        using (RenderTarget target = RenderTarget.Create(4, 4)!)
        using (var canvas = new ImmediateCanvas(target, RenderIntent.Preview))
        {
            canvas.Clear();
        }

        Assert.That(flushes, Is.Empty);

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using (ImmediateCanvas.ObserveFlushes(flushes.Add))
            using (RenderTarget target = RenderTarget.Create(4, 4)!)
            using (var canvas = new ImmediateCanvas(target, RenderIntent.Preview))
            {
                canvas.Clear();
            }
        });
        Assert.That(flushes, Does.Contain(ImmediateCanvasFlushKind.CanvasClose), "The thread that owns the context does.");
    }

    private static bool WaitUntilReleased(SKSurface surface)
        => SpinWait.SpinUntil(() => surface.Handle == IntPtr.Zero, TestLimits.Hang);

    private static bool WaitUntilBlocked(Thread thread)
        => SpinWait.SpinUntil(() => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, TestLimits.Hang);
}
