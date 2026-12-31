using System.Buffers.Binary;
using System.Text.Json;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;

namespace Beutl.FFmpegIpc.Tests;

[TestFixture]
public sealed class IpcMessageSerializationTests
{
    [Test]
    public async Task Create_SinglePassRoundTrip_MatchesWireFormatForSmallAndLargePayloads()
    {
        var smallRequest = new ReadAudioRequest { ReaderId = 7, Start = 48000, Length = 256 };
        var smallMsg = IpcMessage.Create(11, MessageType.ReadAudio, smallRequest);

        await using var stream = new MemoryStream();
        await MessageSerializer.WriteMessageAsync(stream, smallMsg);

        byte[] wireBytes = stream.ToArray();
        int declaredLength = BinaryPrimitives.ReadInt32LittleEndian(wireBytes.AsSpan(0, 4));
        Assert.That(declaredLength, Is.EqualTo(wireBytes.Length - 4));

        // Verify null envelope fields (error/errorStack/errorCode) are omitted on the wire.
        using (JsonDocument doc = JsonDocument.Parse(wireBytes.AsMemory(4)))
        {
            JsonElement root = doc.RootElement;
            Assert.That(root.GetProperty("id").GetInt32(), Is.EqualTo(11));
            Assert.That(root.GetProperty("type").GetInt32(), Is.EqualTo((int)MessageType.ReadAudio));
            Assert.That(root.TryGetProperty("error", out _), Is.False);
            Assert.That(root.TryGetProperty("errorStack", out _), Is.False);
            Assert.That(root.TryGetProperty("errorCode", out _), Is.False);
            JsonElement payload = root.GetProperty("payload");
            Assert.That(payload.GetProperty("readerId").GetInt32(), Is.EqualTo(7));
            Assert.That(payload.GetProperty("start").GetInt32(), Is.EqualTo(48000));
            Assert.That(payload.GetProperty("length").GetInt32(), Is.EqualTo(256));
        }

        stream.Position = 0;
        IpcMessage? received = await MessageSerializer.ReadMessageAsync(stream);
        Assert.That(received, Is.Not.Null);
        Assert.That(received!.Id, Is.EqualTo(11));
        Assert.That(received.Type, Is.EqualTo(MessageType.ReadAudio));
        ReadAudioRequest? decodedSmall = received.GetPayload<ReadAudioRequest>();
        Assert.That(decodedSmall, Is.Not.Null);
        Assert.That(decodedSmall!.ReaderId, Is.EqualTo(7));
        Assert.That(decodedSmall.Start, Is.EqualTo(48000));
        Assert.That(decodedSmall.Length, Is.EqualTo(256));

        // Exercise PooledPrefixBufferWriter growth and ReadMessageAsync > 512 byte buffer path.
        var largeOptions = Enumerable.Range(0, 40)
            .ToDictionary(i => $"opt_{i:D2}", i => new string('v', 24) + i);
        var largeRequest = new EncodeStartRequest
        {
            OutputFile = "/tmp/beutl-large-payload-test-output.mp4",
            SourceWidth = 3840,
            SourceHeight = 2160,
            DestWidth = 1920,
            DestHeight = 1080,
            FrameRateNum = 60,
            FrameRateDen = 1,
            VideoOptions = largeOptions,
        };
        var largeMsg = IpcMessage.Create(12, MessageType.StartEncode, largeRequest);

        await using var largeStream = new MemoryStream();
        await MessageSerializer.WriteMessageAsync(largeStream, largeMsg);
        Assert.That(largeStream.Length, Is.GreaterThan(1024));

        largeStream.Position = 0;
        IpcMessage? receivedLarge = await MessageSerializer.ReadMessageAsync(largeStream);
        Assert.That(receivedLarge, Is.Not.Null);
        EncodeStartRequest? decodedLarge = receivedLarge!.GetPayload<EncodeStartRequest>();
        Assert.That(decodedLarge, Is.Not.Null);
        Assert.That(decodedLarge!.OutputFile, Is.EqualTo(largeRequest.OutputFile));
        Assert.That(decodedLarge.SourceWidth, Is.EqualTo(3840));
        Assert.That(decodedLarge.VideoOptions, Is.EqualTo(largeOptions));
    }

    [Test]
    public async Task Create_InMemoryGetPayloadAndLazyPayloadProperty_RemainConsistentAcrossSerialization()
    {
        var request = new ReadVideoRequest { ReaderId = 3, Frame = 99, AllowKeyframe = true };
        var msg = IpcMessage.Create(21, MessageType.ReadVideo, request);

        // In-memory typed fast path returns the payload directly without requiring wire serialization.
        ReadVideoRequest? direct = msg.GetPayload<ReadVideoRequest>();
        Assert.That(direct, Is.Not.Null);
        Assert.That(direct!.ReaderId, Is.EqualTo(3));
        Assert.That(direct.Frame, Is.EqualTo(99));
        Assert.That(direct.AllowKeyframe, Is.True);

        // Lazy JsonElement materialization stays compatible for callers inspecting Payload directly.
        JsonElement? element = msg.Payload;
        Assert.That(element.HasValue, Is.True);
        Assert.That(element!.Value.GetProperty("readerId").GetInt32(), Is.EqualTo(3));
        Assert.That(element.Value.GetProperty("frame").GetInt32(), Is.EqualTo(99));
        Assert.That(element.Value.GetProperty("allowKeyframe").GetBoolean(), Is.True);

        // Writing after Payload was inspected still round-trips cleanly.
        await using var stream = new MemoryStream();
        await MessageSerializer.WriteMessageAsync(stream, msg);
        stream.Position = 0;
        IpcMessage? roundTripped = await MessageSerializer.ReadMessageAsync(stream);
        Assert.That(roundTripped, Is.Not.Null);
        ReadVideoRequest? decoded = roundTripped!.GetPayload<ReadVideoRequest>();
        Assert.That(decoded, Is.Not.Null);
        Assert.That(decoded!.ReaderId, Is.EqualTo(3));
        Assert.That(decoded.Frame, Is.EqualTo(99));
        Assert.That(decoded.AllowKeyframe, Is.True);

        // Re-sending a deserialized message (JsonElement-backed) also round-trips cleanly.
        await using var resendStream = new MemoryStream();
        await MessageSerializer.WriteMessageAsync(resendStream, roundTripped);
        resendStream.Position = 0;
        IpcMessage? resent = await MessageSerializer.ReadMessageAsync(resendStream);
        Assert.That(resent?.GetPayload<ReadVideoRequest>()?.Frame, Is.EqualTo(99));
    }

    [Test]
    public async Task Create_NullOrJsonElementPayload_KeepsThePayload()
    {
        JsonElement element = JsonSerializer.SerializeToElement(new { readerId = 5 });
        foreach ((IpcMessage message, JsonValueKind kind) in new[]
        {
            (IpcMessage.Create<ReadAudioRequest?>(1, MessageType.ReadAudio, null), JsonValueKind.Null),
            (IpcMessage.Create(2, MessageType.CloseReader, element), JsonValueKind.Object),
        })
        {
            await using var stream = new MemoryStream();
            await MessageSerializer.WriteMessageAsync(stream, message);

            using JsonDocument doc = JsonDocument.Parse(stream.ToArray().AsMemory(4));
            Assert.That(message.Payload?.ValueKind, Is.EqualTo(kind));
            Assert.That(doc.RootElement.GetProperty("payload").ValueKind, Is.EqualTo(kind));
        }
    }

    [Test]
    public async Task Open_file_response_without_the_audio_stream_field_reads_it_false_and_keeps_it_when_written()
    {
        // An older worker does not send hasAudioStream; it must read as false, while a new worker's true must survive the wire.
        JsonElement oldPayload = JsonSerializer.SerializeToElement(new { readerId = 7, hasVideo = true, hasAudio = false });
        IpcMessage oldMessage = IpcMessage.Create(23, MessageType.OpenFileResult, oldPayload);
        OpenFileResponse? oldResponse = oldMessage.GetPayload<OpenFileResponse>();
        Assert.That(oldResponse, Is.Not.Null);
        Assert.That((oldResponse!.ReaderId, oldResponse.HasVideo, oldResponse.HasAudio, oldResponse.HasAudioStream),
            Is.EqualTo((7, true, false, false)));

        var response = new OpenFileResponse
        {
            ReaderId = 8,
            HasVideo = true,
            HasAudio = false,
            HasAudioStream = true,
        };
        IpcMessage message = IpcMessage.Create(24, MessageType.OpenFileResult, response);
        await using var stream = new MemoryStream();
        await MessageSerializer.WriteMessageAsync(stream, message);

        using (JsonDocument doc = JsonDocument.Parse(stream.ToArray().AsMemory(4)))
            Assert.That(doc.RootElement.GetProperty("payload").GetProperty("hasAudioStream").GetBoolean(), Is.True);

        stream.Position = 0;
        IpcMessage? received = await MessageSerializer.ReadMessageAsync(stream);
        OpenFileResponse? decoded = received?.GetPayload<OpenFileResponse>();
        Assert.That(decoded, Is.Not.Null);
        Assert.That((decoded!.ReaderId, decoded.HasAudio, decoded.HasAudioStream), Is.EqualTo((8, false, true)));
    }

    // The writer and its buffer are shared by the messages of a thread, so nothing of a failed one may reach the next.
    [Test]
    public async Task WriteMessageAsync_AfterAMessageThatCannotBeSerialized_WritesTheNextOneWhole()
    {
        await using var stream = new MemoryStream();
        IpcMessage unknown = IpcMessage.Create(1, MessageType.ReadAudio, new Version(1, 2));
        Assert.That(() => MessageSerializer.WriteMessageAsync(stream, unknown).AsTask(), Throws.TypeOf<NotSupportedException>());
        Assert.That(stream.Length, Is.Zero);

        await MessageSerializer.WriteMessageAsync(
            stream, IpcMessage.Create(2, MessageType.ReadAudio, new ReadAudioRequest { ReaderId = 7 }));

        stream.Position = 0;
        IpcMessage? received = await MessageSerializer.ReadMessageAsync(stream);
        Assert.That(received?.Id, Is.EqualTo(2));
        Assert.That(received!.GetPayload<ReadAudioRequest>()?.ReaderId, Is.EqualTo(7));
        Assert.That(stream.Position, Is.EqualTo(stream.Length));
    }

    [TestCase(8)]
    [TestCase(4096)]
    public async Task ReadMessageAsync_StreamEndsInsideTheBody_ReturnsNull(int declaredLength)
    {
        var bytes = new byte[4 + (declaredLength / 2)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, declaredLength);
        await using var stream = new MemoryStream(bytes);

        Assert.That(await MessageSerializer.ReadMessageAsync(stream), Is.Null);
    }

    [Test]
    public async Task SimpleAndErrorMessages_RoundTripCleanly()
    {
        var simple = IpcMessage.CreateSimple(5, MessageType.CloseReaderResult);
        var error = IpcMessage.CreateError(6, "decode failed", "at Worker", errorCode: -541478725);

        await using var stream = new MemoryStream();
        await MessageSerializer.WriteMessageAsync(stream, simple);
        await MessageSerializer.WriteMessageAsync(stream, error);
        stream.Position = 0;

        IpcMessage? receivedSimple = await MessageSerializer.ReadMessageAsync(stream);
        IpcMessage? receivedError = await MessageSerializer.ReadMessageAsync(stream);

        Assert.That(receivedSimple, Is.Not.Null);
        Assert.That(receivedSimple!.Id, Is.EqualTo(5));
        Assert.That(receivedSimple.Type, Is.EqualTo(MessageType.CloseReaderResult));
        Assert.That(receivedSimple.Payload, Is.Null);
        Assert.That(receivedSimple.Error, Is.Null);

        Assert.That(receivedError, Is.Not.Null);
        Assert.That(receivedError!.Id, Is.EqualTo(6));
        Assert.That(receivedError.Type, Is.EqualTo(MessageType.Error));
        Assert.That(receivedError.Error, Is.EqualTo("decode failed"));
        Assert.That(receivedError.ErrorStackTrace, Is.EqualTo("at Worker"));
        Assert.That(receivedError.ErrorCode, Is.EqualTo(-541478725));
    }

    [Test]
    public async Task MultiplexedConnection_HandlesNonCancelableAndCancelableTokens()
    {
        var (server, client) = PipeTestHelpers.ConnectPair("ipc-ser-");
        using var _s = server;
        using var _c = client;
        using var serverConn = new IpcConnection(server);
        using var clientConn = new IpcConnection(client);
        clientConn.StartMultiplexedReceive();

        using var serverCts = new CancellationTokenSource();
        var holdId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task serverLoop = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                IpcMessage? req = await serverConn.ReceiveAsync(serverCts.Token);
                if (req is null)
                    break;

                ReadVideoRequest? payload = req.GetPayload<ReadVideoRequest>();
                if (payload?.Frame == 999)
                {
                    holdId.TrySetResult(req.Id);
                    await releaseHold.Task;
                }

                await serverConn.SendAsync(IpcMessage.Create(req.Id, MessageType.ReadVideoResult,
                    new ReadVideoResponse { Success = true, Width = 640, Height = 480, BytesPerPixel = 4 }), serverCts.Token);
            }
        });

        try
        {
            // Default non-cancelable token fast path (!ct.CanBeCanceled).
            ReadVideoResponse resp1 = await clientConn.RequestAsync<ReadVideoRequest, ReadVideoResponse>(
                MessageType.ReadVideo, MessageType.ReadVideoResult,
                new ReadVideoRequest { ReaderId = 1, Frame = 1 }, CancellationToken.None);
            Assert.That(resp1.Success, Is.True);
            Assert.That(resp1.Width, Is.EqualTo(640));

            // Cancelable token that succeeds before cancellation.
            using var okCts = new CancellationTokenSource(TestLimits.Hang);
            ReadVideoResponse resp2 = await clientConn.RequestAsync<ReadVideoRequest, ReadVideoResponse>(
                MessageType.ReadVideo, MessageType.ReadVideoResult,
                new ReadVideoRequest { ReaderId = 1, Frame = 2 }, okCts.Token);
            Assert.That(resp2.Success, Is.True);

            // Cancelable token that cancels while request is in flight.
            using var cancelCts = new CancellationTokenSource();
            Task<ReadVideoResponse> inFlight = clientConn.RequestAsync<ReadVideoRequest, ReadVideoResponse>(
                MessageType.ReadVideo, MessageType.ReadVideoResult,
                new ReadVideoRequest { ReaderId = 1, Frame = 999 }, cancelCts.Token).AsTask();
            await PipeTestHelpers.AwaitWithTimeout(holdId.Task, TimeSpan.FromSeconds(5), "server received held request");
            cancelCts.Cancel();

            await Assert.ThrowsAsync<TaskCanceledException>(async () => await inFlight);
            await PipeTestHelpers.WaitUntil(() => clientConn.PendingRequestCount == 0, TestLimits.Hang,
                "canceled request removed from pending map");
        }
        finally
        {
            releaseHold.TrySetResult();
            serverCts.Cancel();
            clientConn.Dispose();
            try { await serverLoop; } catch { }
        }
    }

    [Test]
    public async Task FFmpegWorkerRequests_Send_CompletesUnwrapsWorkerErrorAndInvokesLateAnswerOnTimeout()
    {
        var (server, client) = PipeTestHelpers.ConnectPair("ipc-req-");
        using var _s = server;
        using var _c = client;
        using var serverConn = new IpcConnection(server);
        using var clientConn = new IpcConnection(client);
        clientConn.StartMultiplexedReceive();

        using var serverCts = new CancellationTokenSource();
        var releaseDelayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task serverLoop = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                IpcMessage? req = await serverConn.ReceiveAsync(serverCts.Token);
                if (req is null)
                    break;

                ReadVideoRequest? payload = req.GetPayload<ReadVideoRequest>();
                if (payload?.Frame == 1)
                {
                    await serverConn.SendAsync(IpcMessage.Create(req.Id, MessageType.ReadVideoResult,
                        new ReadVideoResponse { Success = true, Width = 320, Height = 240 }), serverCts.Token);
                }
                else if (payload?.Frame == 2)
                {
                    await serverConn.SendAsync(IpcMessage.CreateError(req.Id, "worker boom", errorCode: -22), serverCts.Token);
                }
                else if (payload?.Frame == 3)
                {
                    delayedSeen.TrySetResult();
                    await releaseDelayed.Task;
                    await serverConn.SendAsync(IpcMessage.Create(req.Id, MessageType.ReadVideoResult,
                        new ReadVideoResponse { Success = true, Width = 128, Height = 96 }), serverCts.Token);
                }
            }
        });

        try
        {
            ReadVideoResponse ok = FFmpegWorkerRequests.Send<ReadVideoRequest, ReadVideoResponse>(
                clientConn, MessageType.ReadVideo, MessageType.ReadVideoResult,
                new ReadVideoRequest { ReaderId = 1, Frame = 1 }, TimeSpan.FromSeconds(5));
            Assert.That(ok.Width, Is.EqualTo(320));

            // Synchronous Wait path must unwrap FFmpegWorkerException rather than throwing AggregateException.
            FFmpegWorkerException? workerEx = Assert.Throws<FFmpegWorkerException>(() =>
                FFmpegWorkerRequests.Send<ReadVideoRequest, ReadVideoResponse>(
                    clientConn, MessageType.ReadVideo, MessageType.ReadVideoResult,
                    new ReadVideoRequest { ReaderId = 1, Frame = 2 }, TimeSpan.FromSeconds(5)));
            Assert.That(workerEx!.Message, Does.Contain("worker boom"));
            Assert.That(workerEx.FFmpegErrorCode, Is.EqualTo(-22));

            // Timeout must throw TimeoutException and deliver the late response to onLateAnswer.
            var lateAnswer = new TaskCompletionSource<ReadVideoResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Throws<TimeoutException>(() =>
                FFmpegWorkerRequests.Send<ReadVideoRequest, ReadVideoResponse>(
                    clientConn, MessageType.ReadVideo, MessageType.ReadVideoResult,
                    new ReadVideoRequest { ReaderId = 1, Frame = 3 }, TimeSpan.FromMilliseconds(50),
                    onLateAnswer: r => lateAnswer.TrySetResult(r)));

            await PipeTestHelpers.AwaitWithTimeout(delayedSeen.Task, TimeSpan.FromSeconds(5), "server received delayed request");
            releaseDelayed.TrySetResult();
            ReadVideoResponse late = await PipeTestHelpers.AwaitWithTimeout(
                lateAnswer.Task, TimeSpan.FromSeconds(5), "late answer callback");
            Assert.That(late.Width, Is.EqualTo(128));
        }
        finally
        {
            releaseDelayed.TrySetResult();
            serverCts.Cancel();
            clientConn.Dispose();
            try { await serverLoop; } catch { }
        }
    }
}
