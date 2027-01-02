using System.IO.Pipes;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture]
public sealed class WorkerHostShutdownTests
{
    [Test]
    public async Task Dispose_DisposesActivePreviewDecoder()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        (NamedPipeServerStream serverPipe, NamedPipeClientStream clientPipe) = ConnectPipePair("wh-dec-");
        using var _1 = serverPipe;
        using var _2 = clientPipe;
        using var serverConn = new IpcConnection(serverPipe);
        using var clientConn = new IpcConnection(clientPipe);
        using var host = new WorkerHost(serverConn);

        int capacity = PreviewEncodingFormat.DecodedBytes(audio: false);
        using var sharedMemory = SharedMemoryBuffer.Create($"wh-prev-{Guid.NewGuid():N}", capacity);

        Task runTask = host.RunAsync(CancellationToken.None);
        try
        {
            IpcMessage ack = await clientConn.SendAndReceiveAsync(
                IpcMessage.Create(1, MessageType.StartPreviewDecoder,
                    new PreviewDecoderStart(sharedMemory.Name, capacity, Audio: false)));
            Assert.That(ack.Type, Is.EqualTo(MessageType.StartPreviewDecoderResult));
            Assert.That(host.IsPreviewDecoderActiveForTest, Is.True);

            await clientConn.SendAsync(IpcMessage.CreateSimple(2, MessageType.Shutdown));
            await runTask.WaitAsync(TestLimits.Hang);
        }
        finally
        {
            if (!runTask.IsCompleted)
            {
                clientPipe.Dispose();
                await runTask.WaitAsync(TestLimits.Hang);
            }
        }

        host.Dispose();
        Assert.That(host.IsPreviewDecoderActiveForTest, Is.False);
    }

    [Test]
    public async Task Shutdown_DrainsInFlightParallelWorkBeforeReturning()
    {
        (NamedPipeServerStream serverPipe, NamedPipeClientStream clientPipe) = ConnectPipePair("wh-drn-");
        using var _1 = serverPipe;
        using var _2 = clientPipe;
        using var serverConn = new IpcConnection(serverPipe);
        using var clientConn = new IpcConnection(clientPipe);
        using var host = new WorkerHost(serverConn) { ParallelDrainTimeout = TestLimits.Hang };

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        host.DispatchParallelOverride = msg =>
        {
            entered.Set();
            release.Wait(TestLimits.Hang);
            return IpcMessage.Create(msg.Id, MessageType.QueryCodecsResult, new QueryCodecsResponse { Codecs = [] });
        };

        Task runTask = host.RunAsync(CancellationToken.None);
        try
        {
            await clientConn.SendAsync(
                IpcMessage.Create(1, MessageType.QueryCodecs, new QueryCodecsRequest { MediaType = "video" }));
            Assert.That(entered.Wait(TestLimits.Hang), Is.True);
            Assert.That(host.InFlightParallelCountForTest, Is.EqualTo(1));

            await clientConn.SendAsync(IpcMessage.CreateSimple(2, MessageType.Shutdown));

            // short wait: verify RunAsync stays pending while the parallel work item is still executing
            Task completed = await Task.WhenAny(runTask, Task.Delay(50));
            Assert.That(completed, Is.Not.SameAs(runTask));

            release.Set();
            await runTask.WaitAsync(TestLimits.Hang);
            Assert.That(host.InFlightParallelCountForTest, Is.Zero);
        }
        finally
        {
            release.Set();
            if (!runTask.IsCompleted)
                await runTask.WaitAsync(TestLimits.Hang);
        }
    }

    [Test]
    public async Task ParallelWorkItem_WhenConnectionDisposedDuringShutdown_LeavesNoUnobservedFault()
    {
        var unobserved = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (unobserved)
                unobserved.Add(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            (NamedPipeServerStream serverPipe, NamedPipeClientStream clientPipe) = ConnectPipePair("wh-ode-");
            using var _1 = serverPipe;
            using var _2 = clientPipe;
            using var serverConn = new IpcConnection(serverPipe);
            using var clientConn = new IpcConnection(clientPipe);
            using var host = new WorkerHost(serverConn) { ParallelDrainTimeout = TestLimits.Hang };

            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            host.DispatchParallelOverride = msg =>
            {
                entered.Set();
                release.Wait(TestLimits.Hang);
                // Dispose the connection before ParallelWorkItem calls SendAsync to exercise ObjectDisposedException handling.
                serverConn.Dispose();
                return IpcMessage.Create(msg.Id, MessageType.QueryCodecsResult, new QueryCodecsResponse { Codecs = [] });
            };

            Task runTask = host.RunAsync(CancellationToken.None);
            await clientConn.SendAsync(
                IpcMessage.Create(1, MessageType.QueryCodecs, new QueryCodecsRequest { MediaType = "video" }));
            Assert.That(entered.Wait(TestLimits.Hang), Is.True);

            release.Set();
            await runTask.WaitAsync(TestLimits.Hang);
            Assert.That(host.InFlightParallelCountForTest, Is.Zero);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            lock (unobserved)
                Assert.That(unobserved, Is.Empty);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private static (NamedPipeServerStream Server, NamedPipeClientStream Client) ConnectPipePair(string prefix)
    {
        string pipeName = prefix + Guid.NewGuid().ToString("N")[..8];
        var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        Task serverConnect = server.WaitForConnectionAsync();
        client.Connect(TestLimits.Hang);
        serverConnect.GetAwaiter().GetResult();
        return (server, client);
    }
}
