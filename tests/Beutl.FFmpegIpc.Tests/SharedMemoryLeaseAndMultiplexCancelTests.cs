using System.IO.Pipes;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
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
            // Disposing the SharedMemoryBuffer while a zero-copy lease is active must keep the mapping valid,
            // while rejecting any new lease or pointer acquisition after disposal.
            opener.Dispose();
            Assert.That(opener.TryAcquireLease(out _), Is.False);
            Assert.Throws<ObjectDisposedException>(() => opener.AcquirePointer());

            byte[] readBack = new ReadOnlySpan<byte>(ptr, payload.Length).ToArray();
            Assert.That(readBack, Is.EqualTo(payload));
        }
        finally
        {
            opener.ReleaseLease();
        }
    }

    [Test]
    public async Task IpcFrameProvider_RetainedFrames_DoNotHavePixelsOverwrittenBySubsequentReads()
    {
        const int width = 4;
        const int height = 4;
        const int frameBytes = width * height * 4;
        string pipeName = $"beutl-ipc-lease-stable-{Guid.NewGuid():N}";
        string shm0 = $"beutl-shm-stable0-{Guid.NewGuid():N}";
        string shm1 = $"beutl-shm-stable1-{Guid.NewGuid():N}";

        using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous
        );
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task accept = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await accept;

        using var serverConn = new IpcConnection(server);
        using var clientConn = new IpcConnection(client);
        using var buf0 = SharedMemoryBuffer.Create(shm0, frameBytes);
        using var buf1 = SharedMemoryBuffer.Create(shm1, frameBytes);
        SharedMemoryBuffer[] buffers = [buf0, buf1];

        // Host loop writes a distinct fill byte per frame index into the requested buffer slot.
        Task hostLoop = Task.Run(async () =>
        {
            for (int served = 0; served < 3; served++)
            {
                IpcMessage? msg = await serverConn.ReceiveAsync();
                if (msg is null)
                    break;

                var req = msg.RequirePayload<RequestFrameMessage>(MessageType.RequestFrame);
                byte[] pixels = new byte[frameBytes];
                Array.Fill(pixels, (byte)(req.FrameIndex + 10));
                buffers[req.BufferIndex].Write(pixels);
                await serverConn.SendAsync(
                    IpcMessage.Create(
                        msg.Id,
                        MessageType.ProvideFrame,
                        new ProvideFrameMessage
                        {
                            Width = width,
                            Height = height,
                            DataLength = frameBytes,
                            Premul = true,
                            ColorType = (int)Beutl.Media.BitmapColorType.Bgra8888,
                        }
                    )
                );
            }
        });

        using var provider = new Beutl.FFmpegIpc.Providers.IpcFrameProvider(
            clientConn,
            buffers,
            3,
            new Rational(30, 1),
            width,
            height
        );

        using var frame0 = await provider.ReadNextFrame();
        Assert.That(frame0, Is.Not.Null);
        byte[] expected0 = frame0!.GetPixelSpan<byte>().ToArray();

        // Keep frame0 alive while reading frame1 and frame2; frame0's pixels must remain untouched.
        using var frame1 = await provider.ReadNextFrame();
        using var frame2 = await provider.ReadNextFrame();
        await hostLoop;

        Assert.Multiple(() =>
        {
            Assert.That(frame0.GetPixelSpan<byte>().ToArray(), Is.EqualTo(expected0));
            Assert.That(frame1!.GetPixelSpan<byte>()[0], Is.EqualTo((byte)11));
            Assert.That(frame2!.GetPixelSpan<byte>()[0], Is.EqualTo((byte)12));
        });
    }

    [Test]
    public async Task IpcConnection_Multiplexed_CancelEncodeAndShutdown_CancelPendingAndStopLoop()
    {
        string pipeName = $"beutl-ipc-mux-cancel-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous
        );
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
        Task<IpcMessage> pendingRequest = clientConn
            .SendAndReceiveAsync(IpcMessage.CreateSimple(clientConn.NextId(), MessageType.RequestFrame))
            .AsTask();

        IpcMessage? received = await serverConn.ReceiveAsync();
        Assert.That(received?.Type, Is.EqualTo(MessageType.RequestFrame));

        await serverConn.SendAsync(IpcMessage.CreateSimple(serverConn.NextId(), MessageType.CancelEncode));

        Assert.That(cancelSignaled.Wait(TimeSpan.FromSeconds(5)), Is.True);
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await pendingRequest);

        await serverConn.SendAsync(IpcMessage.CreateSimple(0, MessageType.Shutdown));
        await clientConn.WaitForReceiveLoopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
