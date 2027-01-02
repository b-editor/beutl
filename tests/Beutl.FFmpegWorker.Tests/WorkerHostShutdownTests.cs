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

    [Test]
    public async Task Shutdown_RunAsyncAndDispose_ShareSingleDrainDeadline()
    {
        var time = new ManualTimeProvider();
        (NamedPipeServerStream serverPipe, NamedPipeClientStream clientPipe) = ConnectPipePair("wh-ddl-");
        using var _1 = serverPipe;
        using var _2 = clientPipe;
        using var serverConn = new IpcConnection(serverPipe);
        using var clientConn = new IpcConnection(clientPipe);
        using var host = new WorkerHost(serverConn, time);

        Assert.That(host.ParallelDrainTimeout, Is.EqualTo(TimeSpan.FromSeconds(1)));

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

            // Wait until RunAsync enters its drain wait and arms the shared deadline timer.
            await time.WaitForArmedTimerAsync(TestLimits.Hang);
            Assert.That(time.ArmedTimerCount, Is.EqualTo(1));

            // Halfway through the drain budget, RunAsync must still be waiting.
            time.Advance(host.ParallelDrainTimeout / 2);
            // short wait: verify RunAsync stays pending before the shared drain deadline expires
            Task halfway = await Task.WhenAny(runTask, Task.Delay(50));
            Assert.That(halfway, Is.Not.SameAs(runTask));

            // Exhausting the rest of the single budget unblocks RunAsync.
            time.Advance(host.ParallelDrainTimeout - (host.ParallelDrainTimeout / 2));
            await runTask.WaitAsync(TestLimits.Hang);

            // Dispose shares the same already-expired deadline, so it must return immediately without arming another wait.
            await Task.Run(host.Dispose).WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(time.ArmedTimerCount, Is.EqualTo(1));
                Assert.That(host.InFlightParallelCountForTest, Is.EqualTo(1));
                Assert.That(host.HandlersDisposedForTest, Is.False);
            });
        }
        finally
        {
            release.Set();
            if (!runTask.IsCompleted)
                await runTask.WaitAsync(TestLimits.Hang);
            Assert.That(await TestLimits.UntilAsync(() => host.InFlightParallelCountForTest == 0), Is.True);
            host.DisposeHandlersForTest();
        }
    }

    [Test]
    public async Task Dispose_WhenDrainSucceedsWithinDeadline_DisposesHandlers()
    {
        var time = new ManualTimeProvider();
        (NamedPipeServerStream serverPipe, NamedPipeClientStream clientPipe) = ConnectPipePair("wh-okd-");
        using var _1 = serverPipe;
        using var _2 = clientPipe;
        using var serverConn = new IpcConnection(serverPipe);
        using var clientConn = new IpcConnection(clientPipe);
        using var host = new WorkerHost(serverConn, time);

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

            await clientConn.SendAsync(IpcMessage.CreateSimple(2, MessageType.Shutdown));
            await time.WaitForArmedTimerAsync(TestLimits.Hang);

            // Parallel work completes before the drain deadline expires.
            time.Advance(host.ParallelDrainTimeout / 2);
            release.Set();
            await runTask.WaitAsync(TestLimits.Hang);

            host.Dispose();

            Assert.Multiple(() =>
            {
                Assert.That(host.InFlightParallelCountForTest, Is.Zero);
                Assert.That(host.HandlersDisposedForTest, Is.True);
            });
        }
        finally
        {
            release.Set();
            if (!runTask.IsCompleted)
                await runTask.WaitAsync(TestLimits.Hang);
            host.DisposeHandlersForTest();
        }
    }

    [Test]
    public async Task Dispose_WhenDrainTimesOutWithActiveParallelWork_SkipsDisposingActiveHandlers()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        var time = new ManualTimeProvider();
        (NamedPipeServerStream serverPipe, NamedPipeClientStream clientPipe) = ConnectPipePair("wh-skp-");
        using var _1 = serverPipe;
        using var _2 = clientPipe;
        using var serverConn = new IpcConnection(serverPipe);
        using var clientConn = new IpcConnection(clientPipe);
        using var host = new WorkerHost(serverConn, time);

        int capacity = PreviewEncodingFormat.DecodedBytes(audio: false);
        using var sharedMemory = SharedMemoryBuffer.Create($"wh-prev-{Guid.NewGuid():N}", capacity);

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
            IpcMessage ack = await clientConn.SendAndReceiveAsync(
                IpcMessage.Create(1, MessageType.StartPreviewDecoder,
                    new PreviewDecoderStart(sharedMemory.Name, capacity, Audio: false)));
            Assert.That(ack.Type, Is.EqualTo(MessageType.StartPreviewDecoderResult));
            Assert.That(host.IsPreviewDecoderActiveForTest, Is.True);

            await clientConn.SendAsync(
                IpcMessage.Create(2, MessageType.QueryCodecs, new QueryCodecsRequest { MediaType = "video" }));
            Assert.That(entered.Wait(TestLimits.Hang), Is.True);

            await clientConn.SendAsync(IpcMessage.CreateSimple(3, MessageType.Shutdown));
            await time.WaitForArmedTimerAsync(TestLimits.Hang);

            time.Advance(host.ParallelDrainTimeout);
            await runTask.WaitAsync(TestLimits.Hang);

            await Task.Run(host.Dispose).WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(host.InFlightParallelCountForTest, Is.EqualTo(1));
                Assert.That(host.HandlersDisposedForTest, Is.False);
                Assert.That(host.IsPreviewDecoderActiveForTest, Is.True);
            });
        }
        finally
        {
            release.Set();
            if (!runTask.IsCompleted)
                await runTask.WaitAsync(TestLimits.Hang);
            Assert.That(await TestLimits.UntilAsync(() => host.InFlightParallelCountForTest == 0), Is.True);
            host.DisposeHandlersForTest();
            Assert.That(host.IsPreviewDecoderActiveForTest, Is.False);
        }
    }

    [Test]
    public async Task Dispose_WhenDrainTimesOutWithActiveParallelWork_UnlinksUnreadReaderBackings()
    {
        FFmpegTestHelpers.RequireFFmpeg();
        string fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "marker-bframes.mp4");
        var time = new ManualTimeProvider();
        (NamedPipeServerStream serverPipe, NamedPipeClientStream clientPipe) = ConnectPipePair("wh-ulk-");
        using var _1 = serverPipe;
        using var _2 = clientPipe;
        using var serverConn = new IpcConnection(serverPipe);
        using var clientConn = new IpcConnection(clientPipe);
        using var host = new WorkerHost(serverConn, time);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        Task runTask = host.RunAsync(CancellationToken.None);
        try
        {
            // Open a reader without ever mapping or reading its buffers from the client side.
            IpcMessage openAck = await clientConn.SendAndReceiveAsync(
                IpcMessage.Create(1, MessageType.OpenFile, new OpenFileRequest
                {
                    FilePath = fixturePath,
                    StreamsToLoad = (int)Beutl.Media.Decoding.MediaMode.AudioVideo,
                    ThreadCount = 1,
                }));
            Assert.That(openAck.Type, Is.EqualTo(MessageType.OpenFileResult));
            OpenFileResponse opened = openAck.RequirePayload<OpenFileResponse>(MessageType.OpenFileResult);
            Assert.That(opened.VideoSharedMemoryName, Is.Not.Null.And.Not.Empty);

            host.DispatchParallelOverride = msg =>
            {
                entered.Set();
                release.Wait(TestLimits.Hang);
                return IpcMessage.Create(msg.Id, MessageType.QueryCodecsResult, new QueryCodecsResponse { Codecs = [] });
            };

            await clientConn.SendAsync(
                IpcMessage.Create(2, MessageType.QueryCodecs, new QueryCodecsRequest { MediaType = "video" }));
            Assert.That(entered.Wait(TestLimits.Hang), Is.True);

            await clientConn.SendAsync(IpcMessage.CreateSimple(3, MessageType.Shutdown));
            await time.WaitForArmedTimerAsync(TestLimits.Hang);

            time.Advance(host.ParallelDrainTimeout);
            await runTask.WaitAsync(TestLimits.Hang);

            await Task.Run(host.Dispose).WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(host.InFlightParallelCountForTest, Is.EqualTo(1));
                Assert.That(host.HandlersDisposedForTest, Is.False);
            });

            if (!OperatingSystem.IsWindows())
            {
                long videoCapacity = opened.VideoRingBufferSlotSize * opened.VideoRingBufferSlotCount;
                Assert.Throws<FileNotFoundException>(() =>
                    SharedMemoryBuffer.Open(opened.VideoSharedMemoryName!, videoCapacity));

                if (!string.IsNullOrEmpty(opened.AudioSharedMemoryName))
                {
                    Assert.Throws<FileNotFoundException>(() =>
                        SharedMemoryBuffer.Open(opened.AudioSharedMemoryName, opened.AudioBufferSize));
                }
            }
        }
        finally
        {
            release.Set();
            if (!runTask.IsCompleted)
            {
                clientPipe.Dispose();
                await runTask.WaitAsync(TestLimits.Hang);
            }
            Assert.That(await TestLimits.UntilAsync(() => host.InFlightParallelCountForTest == 0), Is.True);
            host.DisposeHandlersForTest();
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

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly TaskCompletionSource _firstTimerArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _ticks;
        private int _armedTimerCount;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public int ArmedTimerCount
        {
            get
            {
                lock (_gate)
                    return _armedTimerCount;
            }
        }

        public override long GetTimestamp()
        {
            lock (_gate)
                return _ticks;
        }

        public override DateTimeOffset GetUtcNow()
            => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(GetTimestamp());

        public Task WaitForArmedTimerAsync(TimeSpan timeout)
            => _firstTimerArmed.Task.WaitAsync(timeout);

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer>? due = null;
            lock (_gate)
            {
                _ticks += delta.Ticks;
                foreach (ManualTimer timer in _timers)
                {
                    if (!timer.Disposed && timer.DueAt <= _ticks)
                    {
                        timer.DueAt = long.MaxValue;
                        due ??= [];
                        due.Add(timer);
                    }
                }
            }

            if (due != null)
            {
                foreach (ManualTimer timer in due)
                    timer.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate)
                _timers.Add(timer);

            if (dueTime != Timeout.InfiniteTimeSpan)
                Arm(timer, dueTime);

            return timer;
        }

        private bool Arm(ManualTimer timer, TimeSpan dueTime)
        {
            bool fireNow = false;
            lock (_gate)
            {
                if (timer.Disposed)
                    return false;

                _armedTimerCount++;
                if (dueTime <= TimeSpan.Zero)
                {
                    timer.DueAt = long.MaxValue;
                    fireNow = true;
                }
                else
                {
                    timer.DueAt = _ticks + dueTime.Ticks;
                }
            }

            _firstTimerArmed.TrySetResult();

            if (fireNow)
                timer.Fire();

            return true;
        }

        private bool Disarm(ManualTimer timer)
        {
            lock (_gate)
            {
                if (timer.Disposed)
                    return false;

                timer.DueAt = long.MaxValue;
                return true;
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_gate)
            {
                timer.Disposed = true;
                timer.DueAt = long.MaxValue;
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public long DueAt { get; set; } = long.MaxValue;

            public bool Disposed { get; set; }

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
                => dueTime == Timeout.InfiniteTimeSpan
                    ? owner.Disarm(this)
                    : owner.Arm(this, dueTime);

            public void Dispose() => owner.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
