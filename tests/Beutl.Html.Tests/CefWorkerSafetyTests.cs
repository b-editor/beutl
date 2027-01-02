extern alias CefWorker;

using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using CefWorker::Beutl.CefWorker;
using CefWorker::Beutl.CefWorker.Hosting;
using CefWorker::Beutl.CefWorker.Interop;

namespace Beutl.Html.Tests;

public class CefWorkerSafetyTests
{
    [Test]
    public unsafe void Backdrop_resource_handler_holds_its_own_shared_memory_lease_until_closed()
    {
        const int width = 4;
        const int height = 4;
        const int length = width * height * 4;
        string name = "beutl-test-backdrop-" + Guid.NewGuid().ToString("N");
        var buffer = SharedMemoryBuffer.Create(name, length * 2);
        try
        {
            byte* raw = buffer.AcquirePointer();
            var expected = new byte[length];
            for (int i = 0; i < expected.Length; i++)
            {
                expected[i] = (byte)(i * 3 + 7);
                raw[length + i] = expected[i];
            }

            var backdrop = new PageBackdrop((nint)(raw + length), width, height, buffer, length);
            var handler = new FileResourceHandler(backdrop);
            handler.OpenFile();

            // Simulate RenderFrameAsync finishing and ClosePageAsync disposing the buffer while the page still reads.
            buffer.ReleasePointer();
            buffer.Dispose();
            Assert.That(buffer.HasActiveLeases, Is.True);
            Assert.That(buffer.ActiveLeaseCount, Is.EqualTo(1));

            var actual = new byte[length];
            int total = 0;
            while (total < actual.Length)
            {
                int read = handler.ReadBytes(actual.AsSpan(total, Math.Min(16, actual.Length - total)));
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            Assert.That(total, Is.EqualTo(length));
            Assert.That(actual, Is.EqualTo(expected));
            // Final read reaches EOF and releases the handler's lease.
            Assert.That(handler.ReadBytes(actual), Is.EqualTo(0));
            Assert.That(buffer.HasActiveLeases, Is.False);
            Assert.That(buffer.ActiveLeaseCount, Is.EqualTo(0));
            handler.Release();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [Test]
    public unsafe void Releasing_a_cef_handler_disposes_its_managed_resources()
    {
        const int length = 16;
        string name = "beutl-test-release-" + Guid.NewGuid().ToString("N");
        var buffer = SharedMemoryBuffer.Create(name, length);
        byte* raw = buffer.AcquirePointer();
        Assert.That(buffer.ActiveLeaseCount, Is.EqualTo(1));

        var backdrop = new PageBackdrop((nint)raw, 2, 2, buffer, 0);
        var handler = new FileResourceHandler(backdrop);
        handler.OpenFile();
        Assert.That(buffer.ActiveLeaseCount, Is.EqualTo(2));

        buffer.ReleasePointer();
        buffer.Dispose();

        // Disposing the buffer alone must leave the handler's lease pinning the mapping.
        Assert.That(buffer.HasActiveLeases, Is.True);
        Assert.That(buffer.ActiveLeaseCount, Is.EqualTo(1));

        // Non-final release must not dispose the handler or drop the lease early.
        cef_resource_handler_t* extra = handler.Share();
        handler.Release();
        Assert.That(buffer.HasActiveLeases, Is.True);
        Assert.That(buffer.ActiveLeaseCount, Is.EqualTo(1));

        // Final CEF release without reading to EOF or calling Cancel must dispose the handler and release the last lease.
        CefObjects.Release(extra);
        Assert.That(buffer.HasActiveLeases, Is.False);
        Assert.That(buffer.ActiveLeaseCount, Is.EqualTo(0));

        // Verify ReleaseThunk directly invokes IDisposable.Dispose() only on the final release.
        var disposableHandler = new DisposableTestHandler();
        cef_base_ref_counted_t* extraBase = disposableHandler.Share();
        disposableHandler.Release();
        Assert.That(disposableHandler.DisposeCount, Is.EqualTo(0));

        CefObjects.Release(extraBase);
        Assert.That(disposableHandler.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public async Task CloseEntryAsync_does_not_stall_behind_hung_RemoveBackdropAsync()
    {
        const int length = 64;
        string name = "beutl-test-close-backdrop-" + Guid.NewGuid().ToString("N");
        var buffer = SharedMemoryBuffer.Create(name, length);
        var removeSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new PageOptions(
            Path.GetTempPath(),
            "index.html",
            Width: 4,
            Height: 4,
            DeviceScaleFactor: 1f,
            VariablesJson: null,
            ReadyTimeout: TestLimits.Hang,
            FrameTimeout: TestLimits.Hang * 2);
        var session = new PageSession(options)
        {
            SendDevToolsMessageOverride = _ =>
            {
                removeSent.TrySetResult();
                return true;
            },
        };

        var host = new WorkerHost(connection: null, mainThread: new SynchronizationContext());
        host.AddPageForTest(1, session, buffer, length);

        Task<IpcMessage> renderTask = host.WithPageAsync(
            1,
            async (entry, pageCt) =>
            {
                await entry.Session.RemoveBackdropAsync(pageCt);
                return IpcMessage.CreateSimple(1, MessageType.RenderHtmlFrameResult);
            },
            CancellationToken.None);

        await removeSent.Task.WaitAsync(TestLimits.Hang);

        Task<IpcMessage> closeTask = host.ClosePageAsync(
            IpcMessage.Create(2, MessageType.CloseHtmlPage, new HtmlClosePageRequest { PageId = 1 }));

        await closeTask.WaitAsync(TestLimits.Hang);
        await renderTask.WaitAsync(TestLimits.Hang);

        Assert.That(session.PendingDevToolsCallCount, Is.EqualTo(0));
        Assert.That(buffer.HasActiveLeases, Is.False);
        Assert.That(CanAcquireLease(buffer), Is.False);
    }

    [Test]
    public async Task CloseAllAsync_waits_for_in_flight_ClosePageAsync_after_entry_is_removed()
    {
        const int length = 64;
        string name = "beutl-test-close-inflight-" + Guid.NewGuid().ToString("N");
        var buffer = SharedMemoryBuffer.Create(name, length);
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closeCompleted = false;
        var options = new PageOptions(
            Path.GetTempPath(),
            "index.html",
            Width: 4,
            Height: 4,
            DeviceScaleFactor: 1f,
            VariablesJson: null,
            ReadyTimeout: TestLimits.Hang,
            FrameTimeout: TestLimits.Hang * 2);
        var session = new PageSession(options);

        var host = new WorkerHost(connection: null, mainThread: new SynchronizationContext())
        {
            CloseSessionOverride = async s =>
            {
                closeStarted.TrySetResult();
                await allowClose.Task;
                await s.CloseAsync();
                Volatile.Write(ref closeCompleted, true);
            },
        };
        host.AddPageForTest(1, session, buffer, length);

        Task closeRequest = host.StartRequest(
            IpcMessage.Create(1, MessageType.CloseHtmlPage, new HtmlClosePageRequest { PageId = 1 }));

        await closeStarted.Task.WaitAsync(TestLimits.Hang);
        Assert.That(host.PageCount, Is.EqualTo(0));

        Task closeAll = host.CloseAllAsync();
        await Task.Delay(50); // short wait: confirm CloseAllAsync stays pending until in-flight ClosePageAsync finishes
        Assert.That(closeAll.IsCompleted, Is.False);

        allowClose.TrySetResult();
        await closeAll.WaitAsync(TestLimits.Hang);
        await closeRequest.WaitAsync(TestLimits.Hang);

        Assert.That(Volatile.Read(ref closeCompleted), Is.True);
        Assert.That(host.PageCount, Is.EqualTo(0));
        Assert.That(host.InFlightRequestCount, Is.EqualTo(0));
        Assert.That(buffer.HasActiveLeases, Is.False);
        Assert.That(CanAcquireLease(buffer), Is.False);
    }

    [Test]
    public async Task CloseAllAsync_waits_for_and_cleans_up_in_flight_OpenPageAsync_finishing_after_shutdown()
    {
        const int length = 64;
        string name = "beutl-test-open-inflight-" + Guid.NewGuid().ToString("N");
        using var hostBuffer = SharedMemoryBuffer.Create(name, length);
        var openStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowOpenReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCloseFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int closeCount = 0;

        var host = new WorkerHost(connection: null, mainThread: new SynchronizationContext())
        {
            OpenSessionOverride = async (_, ct) =>
            {
                using CancellationTokenRegistration reg = ct.Register(() => openCanceled.TrySetResult());
                openStarted.TrySetResult();
                await allowOpenReturn.Task;
                return new PageInfo(
                    HasFrameContract: true,
                    Duration: 1.0,
                    DeclarationsJson: null,
                    Warnings: [],
                    LoadMilliseconds: 1.0);
            },
            CloseSessionOverride = async s =>
            {
                closeStarted.TrySetResult();
                await allowCloseFinish.Task;
                await s.CloseAsync();
                Interlocked.Increment(ref closeCount);
            },
        };

        Task openRequest = host.StartRequest(
            IpcMessage.Create(1, MessageType.OpenHtmlPage, new HtmlOpenPageRequest
            {
                BufferName = name,
                BufferCapacity = length,
                Width = 4,
                Height = 4,
                DeviceScaleFactor = 1f,
                RootDirectory = Path.GetTempPath(),
                EntryFile = "index.html",
                ReadyTimeoutMilliseconds = (int)TestLimits.Hang.TotalMilliseconds,
                FrameTimeoutMilliseconds = (int)TestLimits.Hang.TotalMilliseconds,
            }));

        await openStarted.Task.WaitAsync(TestLimits.Hang);

        Task closeAll = host.CloseAllAsync();
        await openCanceled.Task.WaitAsync(TestLimits.Hang);

        // Simulate OpenAsync completing with a PageInfo right after shutdown began.
        allowOpenReturn.TrySetResult();

        await closeStarted.Task.WaitAsync(TestLimits.Hang);
        Assert.That(host.PageCount, Is.EqualTo(0));

        await Task.Delay(50); // short wait: confirm CloseAllAsync stays pending until late OpenPageAsync teardown completes
        Assert.That(closeAll.IsCompleted, Is.False);

        allowCloseFinish.TrySetResult();
        await closeAll.WaitAsync(TestLimits.Hang);
        await openRequest.WaitAsync(TestLimits.Hang);

        Assert.That(Volatile.Read(ref closeCount), Is.EqualTo(1));
        Assert.That(host.PageCount, Is.EqualTo(0));
        Assert.That(host.InFlightRequestCount, Is.EqualTo(0));
    }

    [Test]
    public async Task CloseAllAsync_bounds_wait_when_in_flight_request_is_wedged()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new WorkerHost(connection: null, mainThread: new SynchronizationContext())
        {
            // short wait: verify bounded shutdown timeout returns promptly when a request is wedged
            ShutdownTimeout = TimeSpan.FromMilliseconds(100),
        };

        Task wedged = host.TrackRequest(async () =>
        {
            started.TrySetResult();
            await release.Task;
        });

        await started.Task.WaitAsync(TestLimits.Hang);

        try
        {
            await host.CloseAllAsync().WaitAsync(TestLimits.Hang);
            Assert.That(wedged.IsCompleted, Is.False);
        }
        finally
        {
            release.TrySetResult();
            await wedged.WaitAsync(TestLimits.Hang);
        }
    }

    private static unsafe bool CanAcquireLease(SharedMemoryBuffer buffer)
    {
        if (!buffer.TryAcquireLease(out _))
        {
            return false;
        }

        buffer.ReleaseLease();
        return true;
    }

    [Test]
    public async Task RemoveBackdropAsync_skips_devtools_call_when_already_canceled()
    {
        int sentCount = 0;
        var options = new PageOptions(
            Path.GetTempPath(),
            "index.html",
            Width: 4,
            Height: 4,
            DeviceScaleFactor: 1f,
            VariablesJson: null,
            ReadyTimeout: TestLimits.Hang,
            FrameTimeout: TestLimits.Hang * 2);
        var session = new PageSession(options)
        {
            SendDevToolsMessageOverride = _ =>
            {
                Interlocked.Increment(ref sentCount);
                return true;
            },
        };

        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await session.RemoveBackdropAsync(cts.Token);

            Assert.That(sentCount, Is.EqualTo(0));
            Assert.That(session.PendingDevToolsCallCount, Is.EqualTo(0));
        }
        finally
        {
            await session.CloseAsync();
        }
    }

    [Test]
    public unsafe void Unmanaged_callbacks_catch_exceptions_from_page_events()
    {
        var events = new ThrowingPageEvents();
        var render = new RenderHandler(events);
        var devTools = new DevToolsObserver(events);
        try
        {
            byte sample = 0;
            render.Native->on_paint(render.Native, null, 0, 0, null, &sample, 1, 1);
            render.Native->on_accelerated_paint(render.Native, null, 0, 0, null, &sample);
            int oversized = devTools.Native->on_dev_tools_message(devTools.Native, null, &sample, (nuint)int.MaxValue + 1);
            int thrown = devTools.Native->on_dev_tools_message(devTools.Native, null, &sample, 1);
            Assert.That(oversized, Is.EqualTo(0));
            Assert.That(thrown, Is.EqualTo(0));
        }
        finally
        {
            render.Release();
            devTools.Release();
        }
    }

    private sealed unsafe class DisposableTestHandler : CefHandler<cef_base_ref_counted_t>, IDisposable
    {
        public int DisposeCount { get; private set; }

        protected override void Fill(cef_base_ref_counted_t* native)
        {
        }

        public void Dispose() => DisposeCount++;
    }

    private sealed class ThrowingPageEvents : IPageEvents
    {
        public cef_rect_t ViewRect => throw new InvalidOperationException("boom");

        public float DeviceScaleFactor => throw new InvalidOperationException("boom");

        public PageFiles Files => throw new InvalidOperationException("boom");

        public PageBackdrop? ActiveBackdrop => null;

        public unsafe void OnPaint(void* buffer, int width, int height) => throw new InvalidOperationException("boom");

        public unsafe void OnAcceleratedPaint(void* info) => throw new InvalidOperationException("boom");

        public void OnAfterCreated() => throw new InvalidOperationException("boom");

        public void OnBeforeClose() => throw new InvalidOperationException("boom");

        public void OnLoadingStateChange(bool isLoading) => throw new InvalidOperationException("boom");

        public void OnLoadError(bool isMainFrame, int errorCode, string? errorText, string? failedUrl) => throw new InvalidOperationException("boom");

        public void OnConsoleMessage(int level, string? message, string? source, int line) => throw new InvalidOperationException("boom");

        public void OnRenderProcessTerminated(int status, int errorCode, string? errorText) => throw new InvalidOperationException("boom");

        public void OnDevToolsMessage(ReadOnlySpan<byte> message) => throw new InvalidOperationException("boom");

        public void OnBlockedRequest(string? url) => throw new InvalidOperationException("boom");
    }
}
