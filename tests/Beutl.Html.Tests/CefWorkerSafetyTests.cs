extern alias CefWorker;

using Beutl.FFmpegIpc.SharedMemory;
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
        var backdrop = new PageBackdrop((nint)raw, 2, 2, buffer, 0);
        var handler = new FileResourceHandler(backdrop);
        handler.OpenFile();

        buffer.ReleasePointer();
        buffer.Dispose();

        // Releasing the final CEF ref without reading to EOF or calling Cancel must still release the lease.
        handler.Release();

        Assert.That(buffer.TryAcquireLease(out _), Is.False);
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
