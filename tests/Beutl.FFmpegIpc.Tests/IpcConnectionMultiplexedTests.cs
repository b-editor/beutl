using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Transport;
using static Beutl.FFmpegIpc.Tests.PipeTestHelpers;

namespace Beutl.FFmpegIpc.Tests;

/// <summary>
/// IpcConnection.SendAndReceiveMultiplexedAsync のキャンセル順序・競合パス・
/// ドロップ応答フック・受信ループ終端処理を検証する。
/// NamedPipe を使ったクロスプラットフォーム動作。
/// </summary>
/// <remarks>
/// NamedPipe をテストごとに多数生成しタイミングに依存するため、
/// 他フィクスチャと並列に動作させない。
/// </remarks>
[TestFixture, NonParallelizable]
public class IpcConnectionMultiplexedTests
{
    private static readonly MessageType RequestType = MessageType.CloseReader;
    private static readonly MessageType ResponseType = MessageType.CloseReaderResult;

    private const string PipePrefix = "beutl-ipc-";

    [Test]
    public async Task ConcurrentRequests_AllReceiveCorrectResponses()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        // Worker 役: 5 本溜まったら受信と逆順でレスポンスを返す。
        // 受信順とは異なる順序で返すことで ID ルーティングを実際にストレスする。
        var workerCts = new CancellationTokenSource();
        var workerTask = Task.Run(async () =>
        {
            var received = new List<IpcMessage>();
            while (!workerCts.IsCancellationRequested)
            {
                var req = await MessageSerializer.ReadMessageAsync(server, workerCts.Token);
                if (req == null)
                    return;
                received.Add(req);
                if (received.Count == 5)
                {
                    foreach (var msg in received.AsEnumerable().Reverse())
                    {
                        var resp = IpcMessage.CreateSimple(msg.Id, ResponseType);
                        await MessageSerializer.WriteMessageAsync(server, resp, workerCts.Token);
                    }
                    return;
                }
            }
        });

        try
        {
            var tasks = new List<(int Id, Task<IpcMessage> Task)>();
            for (int i = 0; i < 5; i++)
            {
                int id = conn.NextId();
                var req = IpcMessage.CreateSimple(id, RequestType);
                tasks.Add((id, conn.SendAndReceiveAsync(req).AsTask()));
            }

            await AwaitWithTimeout(
                Task.WhenAll(tasks.Select(t => t.Task)),
                TimeSpan.FromSeconds(10),
                "all 5 concurrent requests complete"
            );
            foreach (var (id, t) in tasks)
            {
                Assert.That(t.Result.Id, Is.EqualTo(id));
                Assert.That(t.Result.Type, Is.EqualTo(ResponseType));
            }

            Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
        }
        finally
        {
            workerCts.Cancel();
            server.Dispose();
            try
            {
                await workerTask;
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }

    [Test]
    public async Task AlreadyCanceledToken_ThrowsBeforeRegistering()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        int id = conn.NextId();
        var req = IpcMessage.CreateSimple(id, RequestType);
        // ct.ThrowIfCancellationRequested が _pendingRequests への登録より先に走る。
        await Assert.CatchAsync<OperationCanceledException>(async () => await conn.SendAndReceiveAsync(req, cts.Token));

        Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
    }

    [Test]
    public async Task CancelWhileAwaitingResponse_ThrowsAndDictIsClean()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        // worker は意図的に返事しない。
        using var cts = new CancellationTokenSource();
        try
        {
            int id = conn.NextId();
            var req = IpcMessage.CreateSimple(id, RequestType);
            var requestTask = conn.SendAndReceiveAsync(req, cts.Token).AsTask();

            // 送信完了 (= pending に積まれた) を観測してからキャンセル。
            // 固定 Task.Delay だと CI 環境差でフレーキーになるため、PendingRequestCount を直接ポーリング。
            await WaitUntil(
                () => conn.PendingRequestCount == 1,
                TimeSpan.FromSeconds(5),
                "request enters pending dict"
            );
            cts.Cancel();

            var oce = await Assert.CatchAsync<OperationCanceledException>(async () => await requestTask);
            Assert.That(oce!.CancellationToken, Is.EqualTo(cts.Token));

            await WaitUntil(
                () => conn.PendingRequestCount == 0,
                TimeSpan.FromSeconds(5),
                "pending dict drains after cancel"
            );
            Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
        }
        finally
        {
            server.Dispose();
        }
    }

    [Test]
    public async Task LateResponseAfterCancel_InvokesDroppedHandler_NoDeadlock()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);

        var dropped = new ConcurrentQueue<IpcMessage>();
        conn.DroppedResponseHandler = msg => dropped.Enqueue(msg);

        conn.StartMultiplexedReceive();

        using var cts = new CancellationTokenSource();
        int id;
        try
        {
            id = conn.NextId();
            var req = IpcMessage.CreateSimple(id, RequestType);
            var requestTask = conn.SendAndReceiveAsync(req, cts.Token).AsTask();

            await WaitUntil(
                () => conn.PendingRequestCount == 1,
                TimeSpan.FromSeconds(5),
                "request enters pending dict"
            );
            cts.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await requestTask);
            await WaitUntil(
                () => conn.PendingRequestCount == 0,
                TimeSpan.FromSeconds(5),
                "pending dict drains after cancel"
            );

            // 遅延レスポンスを送り込む → dropped ハンドラに来るはず。
            // cts は既に発火済みなので渡せるトークンが無く、無トークン書き込みでよい。
            var resp = IpcMessage.CreateSimple(id, ResponseType);
            await MessageSerializer.WriteMessageAsync(server, resp);

            await WaitUntil(
                () => dropped.Count >= 1,
                TimeSpan.FromSeconds(5),
                "DroppedResponseHandler is invoked for late response"
            );
            Assert.That(dropped.Count, Is.EqualTo(1));
            Assert.That(dropped.TryDequeue(out var dropMsg), Is.True);
            Assert.That(dropMsg!.Id, Is.EqualTo(id));
            Assert.That(dropMsg.Type, Is.EqualTo(ResponseType));
        }
        finally
        {
            server.Dispose();
        }
    }

    [Test]
    public async Task DroppedResponseHandler_Throws_ReceiveLoopSurvives()
    {
        // DroppedResponseHandler が例外を投げても受信ループは生存し、
        // 後続リクエストが正常応答を受け取れる契約。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);

        int handlerCalls = 0;
        conn.DroppedResponseHandler = _ =>
        {
            Interlocked.Increment(ref handlerCalls);
            throw new InvalidOperationException("intentional from test");
        };
        conn.StartMultiplexedReceive();

        // 1) キャンセル後の遅延応答でハンドラを発火させる。
        using (var cts = new CancellationTokenSource())
        {
            int firstId = conn.NextId();
            var firstReq = IpcMessage.CreateSimple(firstId, RequestType);
            var firstTask = conn.SendAndReceiveAsync(firstReq, cts.Token).AsTask();

            // Drain the outbound request first (see KillReceiveLoopUnderPendingRequest for why).
            var drainedFirst = await AwaitWithTimeout(
                MessageSerializer.ReadMessageAsync(server).AsTask(),
                TimeSpan.FromSeconds(5),
                "the outbound request"
            );
            Assert.That(drainedFirst!.Id, Is.EqualTo(firstId));
            await WaitUntil(
                () => conn.PendingRequestCount == 1,
                TimeSpan.FromSeconds(5),
                "first request awaits its response"
            );
            cts.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await firstTask);
            await WaitUntil(
                () => conn.PendingRequestCount == 0,
                TimeSpan.FromSeconds(5),
                "pending dict drains after cancel"
            );

            var lateResp = IpcMessage.CreateSimple(firstId, ResponseType);
            await MessageSerializer.WriteMessageAsync(server, lateResp);
            await WaitUntil(
                () => Volatile.Read(ref handlerCalls) >= 1,
                TimeSpan.FromSeconds(5),
                "dropped handler is invoked"
            );
        }

        // 2) 二本目のリクエストが正常応答を受け取る = 受信ループ生存中。
        int secondId = conn.NextId();
        var secondReq = IpcMessage.CreateSimple(secondId, RequestType);
        var secondTask = conn.SendAndReceiveAsync(secondReq).AsTask();

        // Drain the outbound request first (see KillReceiveLoopUnderPendingRequest for why).
        var drainedSecond = await AwaitWithTimeout(
            MessageSerializer.ReadMessageAsync(server).AsTask(),
            TimeSpan.FromSeconds(5),
            "the outbound request"
        );
        Assert.That(drainedSecond!.Id, Is.EqualTo(secondId));
        await WaitUntil(
            () => conn.PendingRequestCount == 1,
            TimeSpan.FromSeconds(5),
            "second request awaits its response"
        );

        // ハンドラを差し替えてから応答を返す (二本目で再度発火させない)。
        conn.DroppedResponseHandler = null;
        var secondResp = IpcMessage.CreateSimple(secondId, ResponseType);
        await MessageSerializer.WriteMessageAsync(server, secondResp);

        var got = await AwaitWithTimeout(secondTask, TimeSpan.FromSeconds(5), "the second response");
        Assert.That(got.Id, Is.EqualTo(secondId));
        Assert.That(got.Type, Is.EqualTo(ResponseType));
    }

    [Test]
    public async Task RaceCancelAndResponse_NoLeak_StressLoop()
    {
        // レスポンス勝ち / キャンセル勝ち どちらでもリークしない不変を確認。
        // 結果は気にしないが、dropped に乗ったメッセージは必ず送信した id と一致するはず。
        const int iterations = 500;

        for (int iter = 0; iter < iterations; iter++)
        {
            var (server, client) = ConnectPair(PipePrefix);
            using var conn = new IpcConnection(client);

            var dropped = new ConcurrentQueue<IpcMessage>();
            conn.DroppedResponseHandler = msg => dropped.Enqueue(msg);
            conn.StartMultiplexedReceive();

            var workerCts = new CancellationTokenSource();
            var workerTask = Task.Run(async () =>
            {
                var req = await MessageSerializer.ReadMessageAsync(server, workerCts.Token);
                if (req == null)
                    return;
                var resp = IpcMessage.CreateSimple(req.Id, ResponseType);
                await MessageSerializer.WriteMessageAsync(server, resp, workerCts.Token);
            });

            using var cts = new CancellationTokenSource();
            int id = conn.NextId();
            try
            {
                var req = IpcMessage.CreateSimple(id, RequestType);
                var requestTask = conn.SendAndReceiveAsync(req, cts.Token).AsTask();

                // 受信ループとキャンセルがほぼ同時に走るよう仕向ける。
                cts.Cancel();

                // キャンセル経路がリークすると await が返らなくなるため上限を切る。
                await AwaitWithTimeout(requestTask, TimeSpan.FromSeconds(5), $"iter={iter}: requestTask");
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            finally
            {
                workerCts.Cancel();
                server.Dispose();
                // worker は書き込み中に server.Dispose() を踏むと
                // ObjectDisposedException を投げうる。stress テストでは
                // この競合は不可避なので想定例外として許容する。
                try
                {
                    await AwaitWithTimeout(workerTask, TimeSpan.FromSeconds(5), $"iter={iter}: workerTask");
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }

            await WaitUntil(
                () => conn.PendingRequestCount == 0,
                TimeSpan.FromSeconds(2),
                $"iter={iter}: pending dict drains"
            );
            Assert.That(conn.PendingRequestCount, Is.EqualTo(0), $"iter={iter}");

            // dropped に乗ったメッセージはすべて送信した id と一致するはず。
            foreach (var d in dropped)
            {
                Assert.That(d.Id, Is.EqualTo(id), $"iter={iter}: dropped foreign id");
            }
        }
    }

    [Test]
    public async Task SamePendingRequestId_ThrowsAndFirstSurvives()
    {
        // 同じ Id の二重登録は 2 つ目だけが InvalidOperationException で失敗し、
        // 1 つ目の TCS には影響しない。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        using var cts = new CancellationTokenSource();
        const int fixedId = 12345;
        var first = IpcMessage.CreateSimple(fixedId, RequestType);
        var second = IpcMessage.CreateSimple(fixedId, RequestType);

        var firstTask = conn.SendAndReceiveAsync(first, cts.Token).AsTask();
        await WaitUntil(
            () => conn.PendingRequestCount == 1,
            TimeSpan.FromSeconds(5),
            "first request enters pending dict"
        );

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await conn.SendAndReceiveAsync(second)
        );
        Assert.That(ex!.Message, Does.Contain("already in flight"));
        Assert.That(conn.PendingRequestCount, Is.EqualTo(1));

        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await firstTask);
        await WaitUntil(
            () => conn.PendingRequestCount == 0,
            TimeSpan.FromSeconds(5),
            "pending dict drains after cancel"
        );
    }

    [Test]
    public async Task PostDispose_SendAndReceive_FailsFastWithObjectDisposed()
    {
        // clean-cancel パスでも _receiveLoopFault が公開され、Dispose 後の
        // 新規呼び出しが永久 await せずに ObjectDisposedException で即時失敗する。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();
        conn.Dispose();

        int id = conn.NextId();
        var req = IpcMessage.CreateSimple(id, RequestType);
        var task = conn.SendAndReceiveAsync(req).AsTask();
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.That(completed, Is.SameAs(task), "post-Dispose call must fail fast, not hang");
        await Assert.CatchAsync<ObjectDisposedException>(async () => await task);
        Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
    }

    [Test]
    public void StartMultiplexedReceive_CalledTwice_Throws()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        Assert.Throws<InvalidOperationException>(() => conn.StartMultiplexedReceive());
    }

    [Test]
    public async Task ErrorResponse_ThrowsWorkerException_AndDictIsClean()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        var workerCts = new CancellationTokenSource();
        var workerTask = Task.Run(async () =>
        {
            var req = await MessageSerializer.ReadMessageAsync(server, workerCts.Token);
            if (req == null)
                return;
            var resp = IpcMessage.CreateError(req.Id, "boom", "stack-here");
            await MessageSerializer.WriteMessageAsync(server, resp, workerCts.Token);
        });

        try
        {
            int id = conn.NextId();
            var req = IpcMessage.CreateSimple(id, RequestType);
            var ex = await Assert.ThrowsAsync<FFmpegWorkerException>(async () => await conn.SendAndReceiveAsync(req));
            Assert.That(ex!.Message, Is.EqualTo("boom"));

            await WaitUntil(
                () => conn.PendingRequestCount == 0,
                TimeSpan.FromSeconds(5),
                "pending dict drains after error response"
            );
            Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
        }
        finally
        {
            workerCts.Cancel();
            server.Dispose();
            try
            {
                await workerTask;
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }

    [Test]
    public async Task ProtocolCorruption_PendingRequestsObserveIOExceptionWithCause()
    {
        // 不正な length prefix で MessageSerializer が InvalidOperationException を
        // 投げて受信ループが死ぬケース。pending TCS は IOException (InnerException が
        // 元の InvalidOperationException) として観測されること。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        Task<IpcMessage> requestTask = await KillReceiveLoopUnderPendingRequest(conn, server);
        var ex = await Assert.CatchAsync<IOException>(async () => await requestTask);
        Assert.That(ex!.Message, Does.Contain("unexpected protocol or deserialization error"));
        Assert.That(ex.InnerException, Is.InstanceOf<InvalidOperationException>());

        await WaitUntil(
            () => conn.PendingRequestCount == 0,
            TimeSpan.FromSeconds(5),
            "pending dict drains after protocol error"
        );
        Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
    }

    /// <summary>
    /// Sends a request and, once it awaits its response, kills the receive loop with an invalid message length.
    /// Returns the request, which has completed by then.
    /// </summary>
    private static async Task<Task<IpcMessage>> KillReceiveLoopUnderPendingRequest(
        IpcConnection conn,
        NamedPipeServerStream server
    )
    {
        int id = conn.NextId();
        var req = IpcMessage.CreateSimple(id, RequestType);
        var requestTask = conn.SendAndReceiveAsync(req).AsTask();

        // Drain the outbound request on the server side so the client's send completes before we inject
        // the fault. A real peer always reads the request; without draining, SendAsync's pipe write stays
        // pending (on Windows an unread pipe write does not return), so the request never reaches the
        // await-on-response stage and the fault injection cannot complete a send that is still stuck.
        var sentRequest = await AwaitWithTimeout(
            MessageSerializer.ReadMessageAsync(server).AsTask(),
            TimeSpan.FromSeconds(5),
            "the outbound request"
        );
        Assert.That(sentRequest!.Id, Is.EqualTo(id));
        await WaitUntil(() => conn.PendingRequestCount == 1, TimeSpan.FromSeconds(5), "request awaits its response");

        // 長さ -1 は MessageSerializer.ReadMessageAsync で
        // "Invalid message length" の InvalidOperationException を引き起こす。
        byte[] badLength = [0xFF, 0xFF, 0xFF, 0xFF];
        await server.WriteAsync(badLength);
        await server.FlushAsync();

        var completed = await Task.WhenAny(requestTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.That(completed, Is.SameAs(requestTask), "request must fault after the loop dies, not hang");
        return requestTask;
    }

    [Test]
    public async Task AfterReceiveLoopDies_NewRequestsFailFast()
    {
        // 受信ループ死亡後の新規リクエストはキャッシュされた _receiveLoopFault で
        // 即時失敗する。fault が公開されていないと TCS が誰にも完了されず永久 await になる。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        Task<IpcMessage> firstTask = await KillReceiveLoopUnderPendingRequest(conn, server);
        await Assert.CatchAsync<IOException>(async () => await firstTask);

        // ここでループは死んで _receiveLoopFault が公開されている。次のリクエストは
        // 待たずに即時 IOException を投げるはず (cached fault による fail-fast)。
        int secondId = conn.NextId();
        var secondReq = IpcMessage.CreateSimple(secondId, RequestType);
        var secondTask = conn.SendAndReceiveAsync(secondReq).AsTask();
        var completed = await Task.WhenAny(secondTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.That(completed, Is.SameAs(secondTask), "second request must fail fast, not hang");
        await Assert.CatchAsync<IOException>(async () => await secondTask);
        Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
    }

    [Test]
    public async Task DisposeWhileRequestPending_ObservesCancellationNotIOException()
    {
        // 自己 Dispose 中は受信ループ完了を待ってからパイプを破棄する。
        // 逆順だと pending TCS に IOException("broken pipe") が伝播し、
        // 自プロセス由来と peer 由来の区別がつかなくなる。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        var conn = new IpcConnection(client);
        try
        {
            conn.StartMultiplexedReceive();

            int id = conn.NextId();
            var req = IpcMessage.CreateSimple(id, RequestType);
            var requestTask = conn.SendAndReceiveAsync(req).AsTask();

            // Drain the outbound request first (see KillReceiveLoopUnderPendingRequest for why).
            var drained = await AwaitWithTimeout(
                MessageSerializer.ReadMessageAsync(server).AsTask(),
                TimeSpan.FromSeconds(5),
                "the outbound request"
            );
            Assert.That(drained!.Id, Is.EqualTo(id));
            await WaitUntil(
                () => conn.PendingRequestCount == 1,
                TimeSpan.FromSeconds(5),
                "request awaits its response"
            );

            conn.Dispose();

            var ex = await Assert.CatchAsync(async () => await requestTask);
            Assert.That(
                ex,
                Is.InstanceOf<OperationCanceledException>(),
                $"expected OperationCanceledException (self-dispose), got {ex?.GetType().Name}: {ex?.Message}"
            );
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Test]
    public void Dispose_CalledTwice_SecondCallIsNoOp()
    {
        // Interlocked.Exchange ガードが効いていれば 2 回目以降の Dispose は本体を
        // 通らない。ガードが緩むと SemaphoreSlim が再 Dispose されて
        // ObjectDisposedException が漏れ出すため、no-throw でガードをピン留めできる。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        Assert.DoesNotThrow(() => conn.Dispose());
        Assert.DoesNotThrow(() => conn.Dispose(), "second Dispose must be a no-op");
        Assert.DoesNotThrow(() => conn.Dispose(), "third Dispose must be a no-op");
    }

    [Test]
    public async Task Dispose_ProceedsWhenReceiveLoopDoesNotExitWithinTimeout()
    {
        // 受信ループが loopCt を無視してハングしても、Dispose は 5 秒で待機を諦めて残りを解放する。
        // 実時間で 5 秒待つ。
        var pipe = new HangingPipeStream();
        using var conn = new IpcConnection(pipe);
        conn.StartMultiplexedReceive();

        await AwaitWithTimeout(pipe.ReadStarted, TimeSpan.FromSeconds(5), "the receive loop starts reading");

        var sw = Stopwatch.StartNew();
        Assert.DoesNotThrow(() => conn.Dispose());
        sw.Stop();

        Assert.That(
            sw.Elapsed,
            Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(4)),
            "Dispose must wait for the receive loop until the timeout fires"
        );
        Assert.That(
            sw.Elapsed,
            Is.LessThan(TimeSpan.FromSeconds(8)),
            "Dispose must give up after the timeout instead of hanging indefinitely"
        );
    }

    [Test]
    public async Task ForeignTokenCancellation_ObservedAsIOExceptionNotCleanCancel()
    {
        // 受信ループは自分のトークンの OCE だけを正常終了として扱い、ほかの OCE は IOException として
        // 伝えることを確かめる。
        var foreignCts = new CancellationTokenSource();
        foreignCts.Cancel();
        var pipe = new FailingPipeStream(() => new OperationCanceledException(foreignCts.Token));
        using var conn = new IpcConnection(pipe);
        conn.StartMultiplexedReceive();

        int id = conn.NextId();
        var req = IpcMessage.CreateSimple(id, RequestType);
        var ex = await Assert.CatchAsync<IOException>(async () => await conn.SendAndReceiveAsync(req));
        // メッセージ文字列ではなく InnerException 型でルートを判定する。
        // 「OCE を clean-cancel として握り潰すかどうか」だけが本テストの本質。
        Assert.That(ex!.InnerException, Is.InstanceOf<OperationCanceledException>());

        await WaitUntil(
            () => conn.PendingRequestCount == 0,
            TimeSpan.FromSeconds(5),
            "pending dict drains after foreign-token OCE"
        );
    }

    [Test]
    public async Task Dispose_RethrowsFatalExceptionFromReceiveLoop()
    {
        // 受信ループが OOM/SOE/AVE を投げた場合、IPC のフレーム化エラーとして
        // 握りつぶしてはならない。Dispose は AggregateException から取り出した
        // 致命例外を ExceptionDispatchInfo で原型のまま再 throw する。
        using var pipe = new FailingPipeStream(() => new OutOfMemoryException("synthetic fatal"));
        var conn = new IpcConnection(pipe);
        try
        {
            conn.StartMultiplexedReceive();

            // ループが OOM を投げて Faulted で終わるまで観測してから Dispose を呼ぶ。
            // StartMultiplexedReceive 直後に Dispose だと、まだ loop body が走らないうちに
            // _receiveLoopCts.Cancel() が先に走り、OOM ではなく cancel 経路で終わる可能性がある。
            int id = conn.NextId();
            var req = IpcMessage.CreateSimple(id, RequestType);
            await Assert.CatchAsync(async () => await conn.SendAndReceiveAsync(req));

            var oom = Assert.Throws<OutOfMemoryException>(() => conn.Dispose());
            Assert.That(oom!.Message, Is.EqualTo("synthetic fatal"));
        }
        finally
        {
            // OOM で Dispose が抜けた後の保険。Interlocked ガードのおかげで再呼び出しは no-op。
            conn.Dispose();
        }
    }

    [Test]
    public async Task BrokenPipe_PendingRequestsObserveIOException()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        // worker は何も返さない。リクエストを 3 本立てて in-flight にしてから
        // server 側を強制クローズし、受信ループを IOException で終わらせる。
        var tasks = new List<Task<IpcMessage>>();
        for (int i = 0; i < 3; i++)
        {
            int id = conn.NextId();
            var req = IpcMessage.CreateSimple(id, RequestType);
            tasks.Add(conn.SendAndReceiveAsync(req).AsTask());
        }

        await WaitUntil(
            () => conn.PendingRequestCount == 3,
            TimeSpan.FromSeconds(5),
            "all 3 requests enter pending dict"
        );

        server.Dispose();

        var exceptions = await Task.WhenAll(
            tasks.Select(async t =>
            {
                try
                {
                    await t;
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            })
        );

        Assert.That(exceptions, Has.All.Not.Null);
        // 全タスクが broken-pipe 例外として観測される (OperationCanceledException ではない)。
        Assert.That(exceptions, Has.All.InstanceOf<IOException>());
        await WaitUntil(
            () => conn.PendingRequestCount == 0,
            TimeSpan.FromSeconds(5),
            "pending dict drains after broken pipe"
        );
        Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
    }

    // A pipe on Unix keeps reporting itself connected after the remote end closed it, until a write fails, while the
    // worker host decides by IsConnected whether the worker must be started again.
    [Test]
    public async Task IsConnected_TurnsFalse_WhenTheRemoteEndClosesThePipe()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();
        Assert.That(conn.IsConnected, Is.True);

        server.Dispose();

        await WaitUntil(() => !conn.IsConnected, TimeSpan.FromSeconds(5), "the connection reports the closed pipe");
    }

    /// <summary>
    /// キャンセルを無視し、パイプが破棄されるまで ReadAsync が完了しない PipeStream。
    /// Dispose の Wait タイムアウト経路を
    /// 検証する目的でだけ使う。
    /// </summary>
    private sealed class HangingPipeStream : PipeStream
    {
        private readonly TaskCompletionSource<bool> _readStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource<int> _blockedRead = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public HangingPipeStream()
            : base(PipeDirection.InOut, 4096) { }

        public Task<bool> ReadStarted => _readStarted.Task;

        public override int Read(byte[] buffer, int offset, int count) => ReadUntilDisposed().GetAwaiter().GetResult();

        public override int Read(Span<byte> buffer) => Read(Array.Empty<byte>(), 0, 0);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(ReadUntilDisposed());

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadUntilDisposed();

        public override void Write(byte[] buffer, int offset, int count) { }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;

        private Task<int> ReadUntilDisposed()
        {
            _readStarted.TrySetResult(true);
            return _blockedRead.Task;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                _blockedRead.TrySetResult(0);
        }
    }

    /// <summary>
    /// ReadAsync/Read で任意の例外を投げる PipeStream。Dispose 内 receive-loop の
    /// fail-fast 経路や fatal 再 throw 経路をテストするために使う。
    /// </summary>
    private sealed class FailingPipeStream : PipeStream
    {
        private readonly Func<Exception> _factory;

        public FailingPipeStream(Func<Exception> factory)
            : base(PipeDirection.InOut, 4096)
        {
            _factory = factory;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw _factory();

        public override int Read(Span<byte> buffer) => throw _factory();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw _factory();

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => throw _factory();

        public override void Write(byte[] buffer, int offset, int count) { }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;
    }
}
