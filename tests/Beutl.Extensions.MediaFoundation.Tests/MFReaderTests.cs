using Beutl.Embedding.MediaFoundation.Decoding;
using Beutl.Media.Decoding;
using Beutl.Threading;

using Windows.Win32.Media.MediaFoundation;

namespace Beutl.Extensions.MediaFoundation.Tests;

[TestFixture]
public class MFReaderTests
{
    [Test]
    public void Constructor_WhenNoAudioStreamAndVideoSucceeds_FallsBackToVideoOnly()
    {
        var decoder = new FakeVideoDecoder();

        // A video-only file opened in the default AudioVideo mode: the video stream
        // decodes fine, but there is no audio stream. The reader must fall back to
        // video-only instead of failing the whole open.
        var reader = new MFReader(
            "sample.mp4",
            new MediaOptions(MediaMode.AudioVideo),
            new MFDecodingExtension(),
            (_, _) => decoder,
            static (_, _) => throw new NotSupportedException("audio factory must not be called without an audio stream"),
            hasAudioStream: static _ => false);

        Assert.Multiple(() =>
        {
            Assert.That(reader.HasVideo, Is.True);
            Assert.That(reader.HasAudio, Is.False);
            Assert.That(decoder.DisposeCount, Is.EqualTo(0));
        });

        // The live reader still owns the video decoder; it is disposed only when the
        // reader is, not eagerly on the tolerated audio failure.
        reader.Dispose();
        Assert.That(decoder.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void Constructor_WhenAudioStreamExistsAndAudioFactoryThrows_Propagates()
    {
        var decoder = new FakeVideoDecoder();

        // If the file advertises an audio stream, losing audio silently is worse than
        // failing this decoder. Propagate so MFDecoderInfo.Open returns null and the
        // registry can try the next decoder, such as FFmpeg.
        Assert.Throws<InvalidOperationException>(() => new MFReader(
            "sample.mp4",
            new MediaOptions(MediaMode.AudioVideo),
            new MFDecodingExtension(),
            (_, _) => decoder,
            static (_, _) => throw new InvalidOperationException("audio initialization failed"),
            hasAudioStream: static _ => true));

        Assert.That(decoder.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void Constructor_AudioOnlyMode_WhenAudioFactoryThrows_Propagates()
    {
        // With no video stream to fall back to, an audio-open failure is genuine and
        // must propagate so other decoders (e.g. FFmpeg) can retry.
        Assert.Throws<InvalidOperationException>(() => new MFReader(
            "sample.mp3",
            new MediaOptions(MediaMode.Audio),
            new MFDecodingExtension(),
            static (_, _) => throw new NotSupportedException("video factory must not be called in audio-only mode"),
            static (_, _) => throw new InvalidOperationException("audio initialization failed")));
    }

    [Test]
    public void Constructor_WhenVideoMediaInfoThrows_DisposesVideoDecoder()
    {
        var decoder = new FakeVideoDecoder
        {
            GetMediaInfoException = new InvalidOperationException("media info failed"),
        };

        Assert.Throws<InvalidOperationException>(() => new MFReader(
            "sample.mp4",
            new MediaOptions(MediaMode.Video),
            new MFDecodingExtension(),
            (_, _) => decoder,
            static (_, _) => throw new NotSupportedException()));

        Assert.That(decoder.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void Constructor_WhenVideoStreamSucceeds_DoesNotDisposeVideoDecoder()
    {
        var decoder = new FakeVideoDecoder();

        // MediaMode.Video skips the audio branch, so the throwing audio factory is never invoked.
        using var reader = new MFReader(
            "sample.mp4",
            new MediaOptions(MediaMode.Video),
            new MFDecodingExtension(),
            (_, _) => decoder,
            static (_, _) => throw new NotSupportedException());

        Assert.Multiple(() =>
        {
            Assert.That(reader.HasVideo, Is.True);
            Assert.That(reader.HasAudio, Is.False);
            Assert.That(decoder.DisposeCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void Dispose_FromOtherThread_MarshalsDecoderDisposalOntoDispatcherThread()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        try
        {
            var decoder = new FakeVideoDecoder();
            var reader = new MFReader(
                "sample.mp4",
                new MediaOptions(MediaMode.Video),
                new MFDecodingExtension(),
                (_, _) => decoder,
                static (_, _) => throw new NotSupportedException(),
                dispatcher: dispatcher);

            reader.Dispose();
            reader.Dispose();

            Assert.Multiple(() =>
            {
                Assert.That(decoder.DisposeCount, Is.EqualTo(1));
                Assert.That(decoder.DisposeThreadId, Is.EqualTo(dispatcher.Thread.ManagedThreadId));
            });
        }
        finally
        {
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }
    }

    [Test]
    public void Dispose_OnDispatcherThread_DisposesInlineWithoutDeadlock()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        try
        {
            var decoder = new FakeVideoDecoder();
            var reader = new MFReader(
                "sample.mp4",
                new MediaOptions(MediaMode.Video),
                new MFDecodingExtension(),
                (_, _) => decoder,
                static (_, _) => throw new NotSupportedException(),
                dispatcher: dispatcher);

            dispatcher.Invoke(() => reader.Dispose());

            Assert.Multiple(() =>
            {
                Assert.That(decoder.DisposeCount, Is.EqualTo(1));
                Assert.That(decoder.DisposeThreadId, Is.EqualTo(dispatcher.Thread.ManagedThreadId));
            });
        }
        finally
        {
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }
    }

    [Test]
    public async Task Dispose_WhileReadVideoIsActiveOnDispatcher_SerializesDisposalAfterRead()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        try
        {
            using var readEntered = new ManualResetEventSlim(false);
            using var allowReadExit = new ManualResetEventSlim(false);
            using var disposeWaiting = new ManualResetEventSlim(false);
            var decoder = new FakeVideoDecoder
            {
                OnReadFrame = () =>
                {
                    readEntered.Set();
                    allowReadExit.Wait(TestLimits.Hang);
                    return 0;
                },
            };

            var reader = new MFReader(
                "sample.mp4",
                new MediaOptions(MediaMode.Video),
                new MFDecodingExtension(),
                (_, _) => decoder,
                static (_, _) => throw new NotSupportedException(),
                dispatcher: dispatcher)
            {
                OnDisposeWaitingForDispatcher = () => disposeWaiting.Set(),
            };

            Task<bool> readTask = Task.Run(() => reader.ReadVideo(0, out _));
            Assert.That(readEntered.Wait(TestLimits.Hang), Is.True, "ReadFrame did not start on dispatcher.");

            Task disposeTask = Task.Run(() => reader.Dispose());
            Assert.That(disposeWaiting.Wait(TestLimits.Hang), Is.True, "Dispose did not reach dispatcher synchronization.");

            // short wait: confirm Dispose stays blocked while ReadFrame is active on the dispatcher.
            Assert.Multiple(() =>
            {
                Assert.That(disposeTask.Wait(TimeSpan.FromMilliseconds(50)), Is.False);
                Assert.That(decoder.DisposeCount, Is.EqualTo(0));
                Assert.That(decoder.ConcurrentDisposeDetected, Is.False);
            });

            allowReadExit.Set();

            await Task.WhenAll(readTask, disposeTask).WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(decoder.ConcurrentDisposeDetected, Is.False);
                Assert.That(decoder.DisposeCount, Is.EqualTo(1));
                Assert.That(decoder.DisposeThreadId, Is.EqualTo(dispatcher.Thread.ManagedThreadId));
                Assert.That(reader.ReadVideo(0, out _), Is.False);
            });
        }
        finally
        {
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }
    }

    [Test]
    public async Task Dispose_WhenShutdownStartedDuringActiveRead_WaitsForDispatcherBeforeDisposing()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        using var readEntered = new ManualResetEventSlim(false);
        using var allowReadExit = new ManualResetEventSlim(false);
        using var disposeWaiting = new ManualResetEventSlim(false);
        try
        {
            var decoder = new FakeVideoDecoder
            {
                OnReadFrame = () =>
                {
                    readEntered.Set();
                    allowReadExit.Wait(TestLimits.Hang);
                    return 0;
                },
            };
            var reader = new MFReader(
                "sample.mp4",
                new MediaOptions(MediaMode.Video),
                new MFDecodingExtension(),
                (_, _) => decoder,
                static (_, _) => throw new NotSupportedException(),
                dispatcher: dispatcher)
            {
                OnDisposeWaitingForDispatcher = () => disposeWaiting.Set(),
            };

            Task<bool> readTask = Task.Run(() => reader.ReadVideo(0, out _));
            Assert.That(readEntered.Wait(TestLimits.Hang), Is.True, "ReadFrame did not start on dispatcher.");

            dispatcher.Shutdown();
            Assert.That(dispatcher.HasShutdownStarted, Is.True);
            Assert.That(dispatcher.HasShutdownFinished, Is.False);

            Task disposeTask = Task.Run(() => reader.Dispose());
            Assert.That(disposeWaiting.Wait(TestLimits.Hang), Is.True, "Dispose did not reach shutdown wait.");

            // short wait: confirm Dispose does not race ahead of the in-flight read during shutdown.
            Assert.Multiple(() =>
            {
                Assert.That(disposeTask.Wait(TimeSpan.FromMilliseconds(50)), Is.False);
                Assert.That(decoder.DisposeCount, Is.EqualTo(0));
                Assert.That(decoder.ConcurrentDisposeDetected, Is.False);
            });

            allowReadExit.Set();
            await Task.WhenAll(readTask, disposeTask).WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(decoder.ConcurrentDisposeDetected, Is.False);
                Assert.That(decoder.DisposeCount, Is.EqualTo(1));
                Assert.That(dispatcher.HasShutdownFinished, Is.True);
            });
        }
        finally
        {
            allowReadExit.Set();
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }
    }

    [Test]
    public async Task Dispose_WhenShutdownInterruptsQueuedInvokeDuringActiveRead_WaitsForDispatcherBeforeDisposing()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        using var readEntered = new ManualResetEventSlim(false);
        using var allowReadExit = new ManualResetEventSlim(false);
        using var disposeWaiting = new ManualResetEventSlim(false);
        try
        {
            var decoder = new FakeVideoDecoder
            {
                OnReadFrame = () =>
                {
                    readEntered.Set();
                    allowReadExit.Wait(TestLimits.Hang);
                    return 0;
                },
            };
            var reader = new MFReader(
                "sample.mp4",
                new MediaOptions(MediaMode.Video),
                new MFDecodingExtension(),
                (_, _) => decoder,
                static (_, _) => throw new NotSupportedException(),
                dispatcher: dispatcher)
            {
                OnDisposeWaitingForDispatcher = () => disposeWaiting.Set(),
            };

            Task<bool> readTask = Task.Run(() => reader.ReadVideo(0, out _));
            Assert.That(readEntered.Wait(TestLimits.Hang), Is.True, "ReadFrame did not start on dispatcher.");

            Task disposeTask = Task.Run(() => reader.Dispose());
            Assert.That(disposeWaiting.Wait(TestLimits.Hang), Is.True, "Dispose did not reach dispatcher invoke.");

            dispatcher.Shutdown();

            // short wait: confirm ShutdownStarted cancellation still waits for the active read to finish.
            Assert.Multiple(() =>
            {
                Assert.That(disposeTask.Wait(TimeSpan.FromMilliseconds(50)), Is.False);
                Assert.That(decoder.DisposeCount, Is.EqualTo(0));
                Assert.That(decoder.ConcurrentDisposeDetected, Is.False);
            });

            allowReadExit.Set();
            await Task.WhenAll(readTask, disposeTask).WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(decoder.ConcurrentDisposeDetected, Is.False);
                Assert.That(decoder.DisposeCount, Is.EqualTo(1));
                Assert.That(dispatcher.HasShutdownFinished, Is.True);
            });
        }
        finally
        {
            allowReadExit.Set();
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }
    }

    [Test]
    public void Dispose_WhenDispatcherHasShutdownFinished_DoesNotDeadlockAndDisposesDirectly()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        var decoder = new FakeVideoDecoder();
        var reader = new MFReader(
            "sample.mp4",
            new MediaOptions(MediaMode.Video),
            new MFDecodingExtension(),
            (_, _) => decoder,
            static (_, _) => throw new NotSupportedException(),
            dispatcher: dispatcher);

        dispatcher.Shutdown();
        Assert.That(dispatcher.Thread.Join(TestLimits.Hang), Is.True);

        reader.Dispose();

        Assert.That(decoder.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Dispose_FinalizerPath_DispatchesOntoDispatcherWithoutBlocking()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        using var gateEntered = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        try
        {
            var disposedOnDispatcher = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decoder = new FakeVideoDecoder
            {
                OnDispose = threadId => disposedOnDispatcher.TrySetResult(threadId),
            };
            var reader = new FinalizableMFReader(decoder, dispatcher);

            dispatcher.Dispatch(() =>
            {
                gateEntered.Set();
                releaseGate.Wait(TestLimits.Hang);
            });
            Assert.That(gateEntered.Wait(TestLimits.Hang), Is.True);

            // Must return without waiting for the blocked dispatcher thread.
            reader.SimulateFinalizer();
            Assert.That(decoder.DisposeCount, Is.EqualTo(0));

            releaseGate.Set();
            int disposeThreadId = await disposedOnDispatcher.Task.WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(decoder.DisposeCount, Is.EqualTo(1));
                Assert.That(disposeThreadId, Is.EqualTo(dispatcher.Thread.ManagedThreadId));
            });
        }
        finally
        {
            releaseGate.Set();
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }
    }

    [Test]
    public async Task Dispose_FinalizerPath_WhenShutdownDropsQueuedDispatch_FallsBackOnShutdownFinished()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        using var gateEntered = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        try
        {
            var disposed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decoder = new FakeVideoDecoder
            {
                OnDispose = threadId => disposed.TrySetResult(threadId),
            };
            var reader = new FinalizableMFReader(decoder, dispatcher);

            dispatcher.Dispatch(() =>
            {
                gateEntered.Set();
                releaseGate.Wait(TestLimits.Hang);
            });
            Assert.That(gateEntered.Wait(TestLimits.Hang), Is.True);

            // Queues disposal behind the blocked operation and registers a ShutdownFinished fallback.
            reader.SimulateFinalizer();

            // Shutting down before the queued item runs prevents the queue from draining it.
            dispatcher.Shutdown();
            Assert.That(decoder.DisposeCount, Is.EqualTo(0));

            releaseGate.Set();
            await disposed.Task.WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(decoder.DisposeCount, Is.EqualTo(1));
                Assert.That(dispatcher.HasShutdownFinished, Is.True);
            });
        }
        finally
        {
            releaseGate.Set();
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }
    }

    [Test]
    public async Task Dispose_FinalizerPath_WhenShutdownStartedDuringActiveWork_DefersUntilShutdownFinishedWithoutBlocking()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        using var gateEntered = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        try
        {
            var disposed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decoder = new FakeVideoDecoder
            {
                OnDispose = threadId => disposed.TrySetResult(threadId),
            };
            var reader = new FinalizableMFReader(decoder, dispatcher);

            dispatcher.Dispatch(() =>
            {
                gateEntered.Set();
                releaseGate.Wait(TestLimits.Hang);
            });
            Assert.That(gateEntered.Wait(TestLimits.Hang), Is.True);

            dispatcher.Shutdown();
            Assert.That(dispatcher.HasShutdownStarted, Is.True);
            Assert.That(dispatcher.HasShutdownFinished, Is.False);

            // Must return immediately without blocking or racing with the active dispatcher operation.
            reader.SimulateFinalizer();
            Assert.That(decoder.DisposeCount, Is.EqualTo(0));

            releaseGate.Set();
            await disposed.Task.WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(decoder.DisposeCount, Is.EqualTo(1));
                Assert.That(dispatcher.HasShutdownFinished, Is.True);
            });
        }
        finally
        {
            releaseGate.Set();
            dispatcher.Shutdown();
            dispatcher.Thread.Join(TestLimits.Hang);
        }
    }

    private sealed class FinalizableMFReader(IMediaFoundationVideoDecoder decoder, Dispatcher dispatcher)
        : MFReader(
            "sample.mp4",
            new MediaOptions(MediaMode.Video),
            new MFDecodingExtension(),
            (_, _) => decoder,
            static (_, _) => throw new NotSupportedException(),
            dispatcher: dispatcher)
    {
        public void SimulateFinalizer()
        {
            Dispose(disposing: false);
            GC.SuppressFinalize(this);
        }
    }

    private sealed class FakeVideoDecoder : IMediaFoundationVideoDecoder
    {
        private int _inRead;

        public Exception? GetMediaInfoException { get; init; }

        public Func<int>? OnReadFrame { get; init; }

        public Action<int>? OnDispose { get; init; }

        public int DisposeCount { get; private set; }

        public int? DisposeThreadId { get; private set; }

        public bool ConcurrentDisposeDetected { get; private set; }

        public MFMediaInfo GetMediaInfo()
        {
            if (GetMediaInfoException != null)
            {
                throw GetMediaInfoException;
            }

            return new()
            {
                VideoStreamIndex = 0,
                Fps = new MFRatio { Numerator = 30, Denominator = 1 },
                TotalFrameCount = 1,
                StorageSize = new(16, 16),
                DisplaySize = new(16, 16),
                Yuy2BufferSize = 16 * 16 * 2,
                VideoFormatName = "YUY2",
            };
        }

        public int ReadFrame(int frame, nint buf)
        {
            if (OnReadFrame is null)
                throw new NotSupportedException();

            Interlocked.Increment(ref _inRead);
            try
            {
                return OnReadFrame();
            }
            finally
            {
                Interlocked.Decrement(ref _inRead);
            }
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _inRead) > 0)
            {
                ConcurrentDisposeDetected = true;
            }

            DisposeCount++;
            DisposeThreadId = Environment.CurrentManagedThreadId;
            OnDispose?.Invoke(Environment.CurrentManagedThreadId);
        }
    }
}
