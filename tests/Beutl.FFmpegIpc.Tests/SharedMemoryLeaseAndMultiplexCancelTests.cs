using System.IO.Pipes;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;

namespace Beutl.FFmpegIpc.Tests;

[TestFixture]
public class SharedMemoryLeaseAndMultiplexCancelTests
{
    [Test]
    public unsafe void SharedMemoryBuffer_ZeroCopyLease_SurvivesDisposeUntilReleased()
    {
        string name = $"beutl-shm-lease-{Guid.NewGuid():N}";
        using var creator = SharedMemoryBuffer.Create(name, 256);
        byte[] payload = Enumerable.Range(0, 64).Select(i => (byte)(i * 3 + 1)).ToArray();
        creator.Write(payload);

        var opener = SharedMemoryBuffer.Open(name, 256);
        Assert.That(opener.TryAcquireLease(out byte* ptr), Is.True);
        try
        {
            // Disposing the SharedMemoryBuffer while a zero-copy lease is active must keep the mapping valid.
            opener.Dispose();
            byte[] readBack = new ReadOnlySpan<byte>(ptr, payload.Length).ToArray();
            Assert.That(readBack, Is.EqualTo(payload));
        }
        finally
        {
            opener.ReleaseLease();
        }
    }

    [Test]
    public async Task IpcConnection_Multiplexed_CancelEncodeAndShutdown_CancelPendingAndStopLoop()
    {
        string pipeName = $"beutl-ipc-mux-cancel-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        Task connectServer = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await connectServer;

        using var serverConn = new IpcConnection(server);
        using var clientConn = new IpcConnection(client);

        using var cancelSignaled = new ManualResetEventSlim();
        clientConn.StopReceiveLoopOnShutdown = true;
        clientConn.CancelEncodeHandler = cancelSignaled.Set;
        clientConn.StartMultiplexedReceive();

        // Start a request that the server never answers directly; send CancelEncode instead.
        Task<IpcMessage> pendingRequest = clientConn.SendAndReceiveAsync(
            IpcMessage.CreateSimple(clientConn.NextId(), MessageType.RequestFrame)).AsTask();

        IpcMessage? received = await serverConn.ReceiveAsync();
        Assert.That(received?.Type, Is.EqualTo(MessageType.RequestFrame));

        await serverConn.SendAsync(IpcMessage.CreateSimple(serverConn.NextId(), MessageType.CancelEncode));

        Assert.That(cancelSignaled.Wait(TimeSpan.FromSeconds(5)), Is.True);
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await pendingRequest);

        await serverConn.SendAsync(IpcMessage.CreateSimple(0, MessageType.Shutdown));
        await clientConn.WaitForReceiveLoopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
