using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Media.Decoding;

namespace Beutl.FFmpegIpc.Tests;

/// <summary>
/// Suspension and reopening of <see cref="FFmpegReaderProxy"/> against an in-process fake worker, so the
/// lifecycle is exercised without FFmpeg natives (the process-level contract tests skip without them).
/// </summary>
[TestFixture, NonParallelizable]
public class FFmpegReaderProxyIdleTests
{
    private FakeWorker _worker = null!;
    private FFmpegReaderIdleTracker _tracker = null!;

    [SetUp]
    public void SetUp()
    {
        _worker = new FakeWorker();
        _tracker = new FFmpegReaderIdleTracker(new FFmpegReaderIdlePolicy.Limits(0, 0, 0), sweepInterval: null);
    }

    [TearDown]
    public void TearDown()
    {
        _tracker.Dispose();
        _worker.Dispose();
    }

    [Test]
    public void ReadVideo_ReturnsTheFrameTheWorkerWrote()
    {
        using var reader = CreateVideoProxy();

        Assert.That(ReadFirstByte(reader, 3), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 3)));
    }

    [Test]
    public void Sweep_SuspendsTheReader_AndTheNextReadReopensIt()
    {
        int reopenCount = 0;
        using var reader = CreateVideoProxy(() =>
        {
            reopenCount++;
            return (_worker.Connection, _worker.OpenVideo());
        });
        int firstId = reader.ReaderId;
        ReadFirstByte(reader, 0);

        _tracker.Sweep(Environment.TickCount64 + 1);

        Assert.Multiple(() =>
        {
            Assert.That(reader.IsSuspended, Is.True);
            Assert.That(_tracker.TrackedCount, Is.Zero);
        });
        _worker.WaitForClose(firstId);

        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 2), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 2)));
            Assert.That(reader.ReaderId, Is.Not.EqualTo(firstId));
            Assert.That(reader.IsSuspended, Is.False);
            Assert.That(reopenCount, Is.EqualTo(1));
            Assert.That(_tracker.TrackedCount, Is.EqualTo(1), "a resumed reader is tracked again");
        });
    }

    // Reopening starts a new worker when the old one exited, which comes with a new connection.
    [Test]
    public void Resume_ReadsOverTheConnectionReturnedByReopen()
    {
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        using var reader = CreateVideoProxy(() => (restartedWorker.Connection, restartedWorker.OpenVideo()));
        Suspend(reader);

        // The original worker does not know reader 9, so a read over the stale connection would fail.
        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(9, 1)));
            Assert.That(reader.ReaderId, Is.EqualTo(9));
        });
    }

    [Test]
    public void FailedReopen_ReturnsFalse_AndTheNextReadRetries()
    {
        int attempts = 0;
        using var reader = CreateVideoProxy(() =>
        {
            if (++attempts == 1)
                throw new FFmpegWorkerException("The file is missing.", null, null);
            return (_worker.Connection, _worker.OpenVideo());
        });
        Suspend(reader);

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out var image), Is.False);
            Assert.That(image, Is.Null);
            Assert.That(reader.IsSuspended, Is.True);
        });

        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));
        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public void ReopenWithOtherStreams_ClosesTheNewReader_AndStopsReturningMedia()
    {
        int attempts = 0;
        int reopenedId = 0;
        using var reader = CreateVideoProxy(() =>
        {
            attempts++;
            OpenFileResponse response = _worker.OpenVideo(frameRateNum: 60);
            reopenedId = response.ReaderId;
            return (_worker.Connection, response);
        });
        int suspendedId = reader.ReaderId;
        Suspend(reader);

        Assert.That(reader.ReadVideo(0, out _), Is.False);
        _worker.WaitForClose(reopenedId);

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out _), Is.False);
            Assert.That(attempts, Is.EqualTo(1), "a replaced file is not reopened on every read");
            Assert.That(reader.ReaderId, Is.EqualTo(suspendedId));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReadAfterDispose_ReturnsFalse(bool suspendFirst)
    {
        int reopenCount = 0;
        var reader = CreateVideoProxy(() =>
        {
            reopenCount++;
            return (_worker.Connection, _worker.OpenVideo());
        });
        int readerId = reader.ReaderId;
        if (suspendFirst)
            Suspend(reader);

        reader.Dispose();
        _worker.WaitForClose(readerId);

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out var image), Is.False);
            Assert.That(image, Is.Null);
            Assert.That(reopenCount, Is.Zero);
            Assert.That(_tracker.TrackedCount, Is.Zero);
        });
    }

    [Test]
    public void TrySuspend_Declines_WhenTheReaderWasReadAfterTheObservedAccess()
    {
        using var reader = CreateVideoProxy();
        var suspendable = (IIdleSuspendableReader)reader;
        long observed = suspendable.LastAccessTicks;
        Thread.Sleep(50);
        ReadFirstByte(reader, 0);

        Assert.Multiple(() =>
        {
            Assert.That(suspendable.TrySuspend(observed), Is.False);
            Assert.That(reader.IsSuspended, Is.False);
        });
    }

    [TestCase(1, true)]
    [TestCase(2, true)]
    [TestCase(6, true)]
    [TestCase(6, false)]
    public void AudioOnlyReader_IsNotTracked_AndReadsAudio(int channels, bool positions)
    {
        OpenFileResponse response = _worker.OpenAudio(sampleRate: 8000, channels, positions);
        using var reader = new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            () => (_worker.Connection, _worker.OpenAudio(sampleRate: 8000, channels, positions)), _tracker);

        Assert.That(_tracker.TrackedCount, Is.Zero);
        Assert.That(reader.AudioInfo.NumChannels, Is.EqualTo(channels));
        Assert.That(reader.AudioInfo.ChannelLayout, Is.EqualTo(positions
            ? AudioChannelLayout.GetDefault(channels) : AudioChannelLayout.Discrete(channels)));
        Assert.That(reader.ReadAudio(17, 100, out var single), Is.True);
        using (single)
            AssertAudio(single!, channels, 17, 100);

        // Longer than one second, so the proxy splits the request into chunks.
        Assert.That(reader.ReadAudio(23, 9000, out var chunked), Is.True);
        using (chunked)
            AssertAudio(chunked!, channels, 23, 9000);
        Assert.That(reader.ReadAudio(0, 0, out var empty), Is.True);
        using (empty)
            AssertAudio(empty!, channels, 0, 0);
    }

    [TestCase(2)]
    [TestCase(6)]
    public void ReadAudio_AtEof_ReturnsTheDecodedChannelsAndLength(int channels)
    {
        _worker.AudioEnd = 8500;
        OpenFileResponse response = _worker.OpenAudio(8000, channels);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        // Exercise a zero-length reply before there is any shared-memory mapping.
        Assert.That(reader.ReadAudio(8500, 100, out var empty), Is.True);
        using (empty)
            AssertAudio(empty!, channels, 8500, 0);
        Assert.That(reader.ReadAudio(8400, 200, out var shortRead), Is.True);
        using (shortRead)
            AssertAudio(shortRead!, channels, 8400, 100);
        Assert.That(reader.ReadAudio(0, 9000, out var chunked), Is.True);
        using (chunked)
            AssertAudio(chunked!, channels, 0, 8500);
    }

    [TestCase(2, -4)]
    [TestCase(2, 4)]
    [TestCase(6, -4)]
    [TestCase(6, 4)]
    public void ReadAudio_MismatchedDataLength_IsRejectedBeforeCopying(int channels, int delta)
    {
        OpenFileResponse response = _worker.OpenAudio(8000, channels);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        _worker.ChangeAudioResponse = r => r.DataLength += delta;
        Assert.That(() => reader.ReadAudio(0, 100, out _), Throws.TypeOf<InvalidOperationException>()
            .With.Message.Contains("Audio response"));
        _worker.ChangeAudioResponse = null;
        Assert.That(reader.ReadAudio(0, 100, out var recovered), Is.True);
        using (recovered)
            AssertAudio(recovered!, channels, 0, 100);
    }

    [TestCase(0)]
    [TestCase(2)]
    public void ReadAudio_ChannelCountMustMatchTheOpenResponse(int reportedChannels)
    {
        OpenFileResponse response = _worker.OpenAudio(8000, 6);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        _worker.ChangeAudioResponse = r => r.NumChannels = reportedChannels;
        Assert.That(() => reader.ReadAudio(0, 100, out _), Throws.TypeOf<InvalidOperationException>()
            .With.Message.Contains("Audio response"));
    }

    [TestCase(-1)]
    [TestCase(101)]
    public void ReadAudio_SampleCountMustFitTheRequest(int samples)
    {
        OpenFileResponse response = _worker.OpenAudio(8000, 6);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        _worker.ChangeAudioResponse = r =>
        {
            r.NumSamples = samples;
            r.DataLength = samples * r.NumChannels * sizeof(float);
        };
        Assert.That(() => reader.ReadAudio(0, 100, out _), Throws.TypeOf<InvalidOperationException>()
            .With.Message.Contains("Audio response"));
    }

    // The worker owns the buffers, so killing it must leave nothing behind (#5806): the host removes the name of each buffer as
    // soon as it has mapped it, and no read opens a buffer by name again.
    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public void ReadVideo_removes_the_name_of_every_ring_buffer_it_maps()
    {
        using var reader = CreateVideoProxy();
        string first = _worker.BufferName(reader.ReaderId);
        Assert.That(SharedMemoryBackingTests.NameExists(first), Is.True, "the host maps the buffer on the first read");

        Assert.That(ReadFirstByte(reader, 0), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 0)));
        Assert.That(SharedMemoryBackingTests.NameExists(first), Is.False);

        // A larger ring buffer has a name of its own, and is mapped and removed the same way.
        _worker.RecreateVideoBufferOnNextRead(reader.ReaderId);
        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));
        string second = _worker.BufferName(reader.ReaderId);
        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That(SharedMemoryBackingTests.NameExists(second), Is.False);
        Assert.That(ReadFirstByte(reader, 2), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 2)));
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public void A_resumed_reader_removes_the_names_of_its_new_buffers()
    {
        using var reader = CreateVideoProxy();
        ReadFirstByte(reader, 0);
        Suspend(reader);

        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));

        Assert.That(SharedMemoryBackingTests.NameExists(_worker.BufferName(reader.ReaderId)), Is.False);
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public void ReadAudio_maps_the_whole_buffer_and_removes_its_name_when_the_worker_gives_its_size()
    {
        OpenFileResponse response = _worker.OpenAudio(8000, channels: 2);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);

        // The first read needs a small part of the buffer.
        Assert.That(reader.ReadAudio(0, 100, out var small), Is.True);
        using (small)
            AssertAudio(small!, 2, 0, 100);
        Assert.That(SharedMemoryBackingTests.NameExists(response.AudioSharedMemoryName!), Is.False);

        // A longer one needs more of it, and finds it mapped: no read opens the buffer by name again.
        Assert.That(reader.ReadAudio(100, 8000, out var large), Is.True);
        using (large)
            AssertAudio(large!, 2, 100, 8000);
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public void ReadAudio_keeps_the_name_of_a_buffer_whose_size_the_worker_does_not_give()
    {
        // An older worker does not say how large its buffer is, so a longer read opens it by name again.
        OpenFileResponse response = _worker.OpenAudio(8000, channels: 2, reportBufferSize: false);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);

        Assert.That(reader.ReadAudio(0, 100, out var small), Is.True);
        using (small)
            AssertAudio(small!, 2, 0, 100);
        Assert.That(SharedMemoryBackingTests.NameExists(response.AudioSharedMemoryName!), Is.True);

        Assert.That(reader.ReadAudio(100, 8000, out var large), Is.True);
        using (large)
            AssertAudio(large!, 2, 100, 8000);
    }

    private static void AssertAudio(AudioBuffer audio, int channels, int start, int count)
    {
        Assert.That(audio.SampleCount, Is.EqualTo(count));
        Assert.That(audio.ChannelCount, Is.EqualTo(channels));
        Assert.That(audio.SampleRate, Is.EqualTo(8000));
        for (int channel = 0; channel < channels; channel++)
            Assert.That(audio.GetChannelData(channel).ToArray(),
                Is.EqualTo(Enumerable.Range(start, count).Select(i => FakeWorker.SampleValue(channel, i)).ToArray()));
    }

    [Test]
    public void ReadAudio_OfAVideoOnlyReader_ReturnsFalse()
    {
        using var reader = CreateVideoProxy();

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadAudio(0, 100, out var sound), Is.False);
            Assert.That(sound, Is.Null);
        });
    }

    // The sweep runs on a timer thread; it must never close the worker reader under a read in progress.
    [Test]
    public void TrySuspend_Declines_WhileAReadIsInProgress()
    {
        using var reader = CreateVideoProxy();
        var suspendable = (IIdleSuspendableReader)reader;
        _worker.ReleaseReads.Reset();
        Task<byte> read = Task.Run(() => ReadFirstByte(reader, 4));
        try
        {
            Assert.That(_worker.ReadVideoReceived.Wait(TestLimits.Hang), Is.True);

            Assert.That(suspendable.TrySuspend(suspendable.LastAccessTicks), Is.False);
        }
        finally
        {
            _worker.ReleaseReads.Set();
        }

        Assert.Multiple(() =>
        {
            Assert.That(read.Wait(TestLimits.Hang), Is.True);
            Assert.That(read.Result, Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 4)));
            Assert.That(reader.IsSuspended, Is.False);
        });
    }

    // Disposal runs on UI and render paths, so it must not wait for a read stuck on the worker; the read
    // that holds the reader closes it once it finishes.
    [Test]
    public void Dispose_DuringARead_ReturnsAtOnce_AndTheReadClosesTheReader()
    {
        var reader = CreateVideoProxy();
        int readerId = reader.ReaderId;
        _worker.ReleaseReads.Reset();
        Task<byte>? read = null;
        try
        {
            read = Task.Run(() => ReadFirstByte(reader, 5));
            Assert.That(_worker.ReadVideoReceived.Wait(TestLimits.Hang), Is.True);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            reader.Dispose();
            stopwatch.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(stopwatch.Elapsed, Is.LessThan(TestLimits.Hang), "Dispose must not wait for the read");
                Assert.That(_worker.IsClosed(readerId), Is.False, "the worker reader is still serving the read");
            });
        }
        finally
        {
            _worker.ReleaseReads.Set();
        }

        Assert.That(read!.Wait(TestLimits.Hang), Is.True);
        _worker.WaitForClose(readerId);
        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out var image), Is.False);
            Assert.That(image, Is.Null);
            Assert.That(_tracker.TrackedCount, Is.Zero);
        });
    }

    [Test]
    public void TrySuspend_Declines_ForSuspendedDisposedOrNonReopenableReaders()
    {
        using var suspended = CreateVideoProxy();
        Suspend(suspended);
        var disposed = CreateVideoProxy();
        disposed.Dispose();
        OpenFileResponse response = _worker.OpenVideo();
        using var withoutReopen = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);

        Assert.Multiple(() =>
        {
            Assert.That(TrySuspend(suspended), Is.False, "already suspended");
            Assert.That(TrySuspend(disposed), Is.False, "disposed");
            Assert.That(TrySuspend(withoutReopen), Is.False, "cannot be reopened");
            Assert.That(withoutReopen.IsSuspended, Is.False);
        });
    }

    // Audio-only readers are not swept, but suspending one directly must still reopen it correctly.
    [Test]
    public void AudioOnlyReader_ReopensAfterSuspension_AndReturnsFalseOnceDisposed()
    {
        int reopenCount = 0;
        OpenFileResponse response = _worker.OpenAudio(sampleRate: 8000);
        var reader = new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            () =>
            {
                reopenCount++;
                return (_worker.Connection, _worker.OpenAudio(sampleRate: 8000));
            },
            _tracker);
        int firstId = reader.ReaderId;
        Assert.That(ReadSamples(reader, 100), Is.EqualTo(100));

        Suspend(reader);
        Assert.Multiple(() =>
        {
            Assert.That(ReadSamples(reader, 100), Is.EqualTo(100));
            Assert.That(reader.ReaderId, Is.Not.EqualTo(firstId));
            Assert.That(reopenCount, Is.EqualTo(1));
            Assert.That(_tracker.TrackedCount, Is.Zero, "audio-only readers are not tracked");
        });

        reader.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadAudio(0, 100, out var sound), Is.False);
            Assert.That(sound, Is.Null);
        });
    }

    [Test]
    public void ReadVideo_FollowsTheSharedMemoryTheWorkerRecreated()
    {
        using var reader = CreateVideoProxy();
        _worker.RecreateVideoBufferOnNextRead(reader.ReaderId);

        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));
        // Later reads report no name, so the proxy must keep the recreated mapping.
        Assert.That(ReadFirstByte(reader, 2), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 2)));
    }

    [Test]
    public void DecoderInfo_Open_SendsTheDecodingSettings_AndTracksTheReader()
    {
        var settings = new FFmpegDecodingSettings
        {
            ThreadCount = { Value = 3 },
            Acceleration = { Value = FFmpegDecodingSettings.AccelerationOptions.D3D11VA },
        };
        var decoderInfo = new FFmpegDecoderInfo(settings, _ => _worker.Connection, _tracker);

        using var reader = decoderInfo.Open("clip.mp4", new MediaOptions(MediaMode.Video)) as FFmpegReaderProxy;

        Assert.That(reader, Is.Not.Null);
        Assert.That(_worker.OpenRequests.TryDequeue(out OpenFileRequest? request), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(request!.FilePath, Is.EqualTo("clip.mp4"));
            Assert.That(request.StreamsToLoad, Is.EqualTo((int)MediaMode.Video));
            Assert.That(request.ThreadCount, Is.EqualTo(3));
            Assert.That(request.Acceleration, Is.EqualTo((int)FFmpegDecodingSettings.AccelerationOptions.D3D11VA));
            Assert.That(_tracker.TrackedCount, Is.EqualTo(1));
            Assert.That(ReadFirstByte(reader!, 0), Is.EqualTo(FakeWorker.PixelValue(reader!.ReaderId, 0)));
        });
    }

    [Test]
    public void DecoderInfo_Reopen_SendsTheCurrentDecodingSettings()
    {
        var settings = new FFmpegDecodingSettings { ThreadCount = { Value = 2 } };
        var decoderInfo = new FFmpegDecoderInfo(settings, _ => _worker.Connection, _tracker);
        using var reader = (FFmpegReaderProxy)decoderInfo.Open("clip.mp4", new MediaOptions(MediaMode.Video))!;
        Assert.That(_worker.OpenRequests.TryDequeue(out _), Is.True);

        settings.ThreadCount.Value = 6;
        Suspend(reader);
        ReadFirstByte(reader, 0);

        Assert.That(_worker.OpenRequests.TryDequeue(out OpenFileRequest? reopenRequest), Is.True);
        Assert.That(reopenRequest!.ThreadCount, Is.EqualTo(6));
    }

    // The options pick the worker, so a background reader whose worker exits reopens on the background worker.
    [Test]
    public void DecoderInfo_ReopensWithTheOpenOptions_AfterTheWorkerExits()
    {
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        var connected = new List<MediaOptions>();
        var decoderInfo = new FFmpegDecoderInfo(new FFmpegDecodingSettings(), options =>
        {
            connected.Add(options);
            return connected.Count == 1 ? _worker.Connection : restartedWorker.Connection;
        }, _tracker);
        var background = new MediaOptions(MediaMode.Video) { IsBackground = true };
        using var reader = (FFmpegReaderProxy)decoderInfo.Open("clip.mp4", background)!;

        _worker.Exit();

        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(9, 1)));
            Assert.That(connected, Is.EqualTo(new[] { background, background }));
        });
    }

    // The idle budget counts the ring buffer the worker allocated: HDR slots take 8 bytes per pixel, and
    // the worker grows the buffer for larger frames without ever shrinking it.
    [Test]
    public void MemoryBytes_IsTheRingBufferTheWorkerAllocated()
    {
        OpenFileResponse hdr = _worker.OpenVideo(slotCount: 4, bytesPerPixel: 8);
        using var hdrReader = new FFmpegReaderProxy(_worker.Connection, hdr.ReaderId, hdr);

        Assert.That(((IIdleSuspendableReader)hdrReader).MemoryBytes, Is.EqualTo(4 * (4 * 4 * 8 + 64)));
    }

    [Test]
    public void MemoryBytes_FollowsTheRingBufferAcrossResizeAndReopen()
    {
        using var reader = CreateVideoProxy();
        var suspendable = (IIdleSuspendableReader)reader;
        long opened = suspendable.MemoryBytes;
        Assert.That(opened, Is.EqualTo(4 * 4 * 4 + 64));

        _worker.ResizeVideoOnNextRead(reader.ReaderId, 8, 8);
        Assert.That(reader.ReadVideo(0, out var image), Is.True);
        using (image)
            Assert.That(image!.Value.Width, Is.EqualTo(8));
        Assert.That(suspendable.MemoryBytes, Is.EqualTo(_worker.SlotSizeOf(reader.ReaderId)).And.GreaterThan(opened));

        Suspend(reader);
        ReadFirstByte(reader, 0);
        Assert.That(suspendable.MemoryBytes, Is.EqualTo(opened), "a reopened reader starts with a fresh ring buffer");
    }

    [Test]
    public void ReadVideo_ResizeThenFailedDecode_UpdatesBufferAndRecoversOnNextRead()
    {
        OpenFileResponse response = _worker.OpenVideo(slotCount: 2);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        var suspendable = (IIdleSuspendableReader)reader;
        long initialMemory = suspendable.MemoryBytes;
        Assert.That(ReadFirstByte(reader, 0), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 0)));

        // Simulate VideoRingBuffer resizing to a larger 2-slot buffer and then failing the retry decode.
        _worker.ResizeVideoOnNextRead(reader.ReaderId, 8, 8, failRead: true);
        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(1, out var failedImage), Is.False);
            Assert.That(failedImage, Is.Null);
        });

        string resizedName = _worker.BufferName(reader.ReaderId);
        long resizedSlotSize = _worker.SlotSizeOf(reader.ReaderId);
        Assert.That(suspendable.MemoryBytes, Is.EqualTo(resizedSlotSize * 2).And.GreaterThan(initialMemory));
        if (!OperatingSystem.IsWindows())
            Assert.That(SharedMemoryBackingTests.NameExists(resizedName), Is.False);

        // Next read succeeds with SharedMemoryName == null and writes into slot 1 (past the old buffer capacity).
        _worker.NextVideoSlotIndex = 1;
        Assert.That(reader.ReadVideo(2, out var recovered), Is.True);
        using (recovered)
        {
            Assert.Multiple(() =>
            {
                Assert.That(recovered!.Value.Width, Is.EqualTo(8));
                Assert.That(recovered.Value.Height, Is.EqualTo(8));
                Assert.That(recovered.Value.GetPixelSpan()[0], Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 2)));
            });
        }
    }

    [TestCase(0, 4, 4, 0)]
    [TestCase(-4, 4, 4, 0)]
    [TestCase(4, 0, 4, 0)]
    [TestCase(4, -4, 4, 0)]
    [TestCase(4, 4, 0, 0)]
    [TestCase(4, 4, 3, 0)]
    [TestCase(4, 4, 16, 0)]
    [TestCase(4, 4, 4, -1)]
    [TestCase(0x40000000, 1, 4, 0)]
    [TestCase(4, 4, 4, long.MaxValue - 16)]
    [TestCase(4, 4, 4, 65)]
    [TestCase(8, 8, 4, 0)]
    public void ReadVideo_InvalidGeometryOrOutOfBounds_IsRejectedBeforeWrappingBitmap(
        int width, int height, int bytesPerPixel, long slotDataOffset)
    {
        OpenFileResponse response = _worker.OpenVideo(slotCount: 1);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);

        _worker.ChangeVideoResponse = r =>
        {
            r.Width = width;
            r.Height = height;
            r.BytesPerPixel = bytesPerPixel;
            r.SlotDataOffset = slotDataOffset;
        };

        Assert.That(() => reader.ReadVideo(0, out _), Throws.TypeOf<InvalidOperationException>());

        _worker.ChangeVideoResponse = null;
        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));
    }

    [Test]
    public void ReadVideo_Hdr8BytesPerPixel_Succeeds()
    {
        OpenFileResponse response = _worker.OpenVideo(slotCount: 1, bytesPerPixel: 8);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);

        Assert.That(reader.ReadVideo(0, out var image), Is.True);
        using (image)
        {
            Assert.Multiple(() =>
            {
                Assert.That(image!.Value.ColorType, Is.EqualTo(Beutl.Media.BitmapColorType.Rgba16161616));
                Assert.That(image.Value.GetPixelSpan()[0], Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 0)));
            });
        }
    }

    // A close stuck behind a long decode must neither put a second decoder next to the old one nor drop the
    // frame: an export would save it without the clip.
    [Test]
    public void Resume_KeepsWaitingForASlowClose_AndStillReturnsTheFrame()
    {
        int reopenCount = 0;
        OpenFileResponse response = _worker.OpenVideo();
        using var reader = new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            () =>
            {
                reopenCount++;
                return (_worker.Connection, _worker.OpenVideo());
            },
            _tracker)
        {
            CloseWarningDelay = TimeSpan.FromMilliseconds(50),
        };

        _worker.ReleaseCloses.Reset();
        Task<byte>? read = null;
        try
        {
            Assert.That(TrySuspend(reader), Is.True);
            read = Task.Run(() => ReadFirstByte(reader, 0));

            // Well past the warning delay, the read is still waiting rather than giving up.
            Thread.Sleep(300);
            Assert.Multiple(() =>
            {
                Assert.That(read.IsCompleted, Is.False);
                Assert.That(reopenCount, Is.Zero);
            });
        }
        finally
        {
            _worker.ReleaseCloses.Set();
        }

        Assert.That(read!.Wait(TestLimits.Hang), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(read.Result, Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 0)));
            Assert.That(reopenCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void Resume_WaitsUntilTheWorkerClosedTheSuspendedReader()
    {
        bool? closedWhenReopened = null;
        int suspendedId = 0;
        using var reader = CreateVideoProxy(() =>
        {
            closedWhenReopened = _worker.IsClosed(suspendedId);
            return (_worker.Connection, _worker.OpenVideo());
        });
        suspendedId = reader.ReaderId;

        _worker.ReleaseCloses.Reset();
        Task<byte>? read = null;
        try
        {
            Assert.That(TrySuspend(reader), Is.True);
            Assert.That(_worker.CloseReceived.Wait(TestLimits.Hang), Is.True);

            read = Task.Run(() => ReadFirstByte(reader, 0));
            Thread.Sleep(100);
            Assert.Multiple(() =>
            {
                Assert.That(read.IsCompleted, Is.False, "the read must wait for the close");
                Assert.That(closedWhenReopened, Is.Null, "nothing may be reopened before the close completes");
            });
        }
        finally
        {
            _worker.ReleaseCloses.Set();
        }

        Assert.Multiple(() =>
        {
            Assert.That(read!.Wait(TestLimits.Hang), Is.True);
            Assert.That(closedWhenReopened, Is.True);
        });
    }

    // After the shared worker exits (a crash, or running out of memory), the host starts a new one on the next
    // open. Readers opened on the old worker must move to the new one instead of failing every read.
    [TestCase(false)]
    [TestCase(true)]
    public void ReadVideo_ReopensOnTheNewWorker_AfterTheWorkerExits(bool hostDisposedTheConnection)
    {
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        int reopenCount = 0;
        using var reader = CreateVideoProxy(() =>
        {
            reopenCount++;
            return (restartedWorker.Connection, restartedWorker.OpenVideo());
        });
        ReadFirstByte(reader, 0);

        // Starting the new worker disposes the connection to the old one.
        if (hostDisposedTheConnection)
            _worker.Connection.Dispose();
        _worker.Exit();

        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(9, 1)));
            Assert.That(reader.ReaderId, Is.EqualTo(9));
            Assert.That(reader.IsSuspended, Is.False);
            Assert.That(_tracker.TrackedCount, Is.EqualTo(1), "the reopened reader is tracked again");
        });
        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 2), Is.EqualTo(FakeWorker.PixelValue(9, 2)));
            Assert.That(reopenCount, Is.EqualTo(1), "later reads stay on the new worker");
        });
    }

    [Test]
    public void ReadAudio_ReopensOnTheNewWorker_AfterTheWorkerExits()
    {
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        OpenFileResponse response = _worker.OpenAudio(sampleRate: 8000);
        using var reader = new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            () => (restartedWorker.Connection, restartedWorker.OpenAudio(sampleRate: 8000)), _tracker);
        Assert.That(ReadSamples(reader, 100), Is.EqualTo(100));

        _worker.Exit();

        Assert.Multiple(() =>
        {
            // Longer than one second, so the proxy splits the request into chunks.
            Assert.That(ReadSamples(reader, 9000), Is.EqualTo(9000));
            Assert.That(reader.ReaderId, Is.EqualTo(9));
        });
    }

    // A worker that stops answering would block the reading thread, often the render thread, for good. It is
    // treated like one that exited, and the worker still closes the old reader once its read finishes.
    [Test]
    public void ReadVideo_ReopensTheReader_WhenTheWorkerStopsAnswering()
    {
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        OpenFileResponse response = _worker.OpenVideo();
        // Well under the 10 seconds the fake holds a read, and long enough for the retry on a slow CI runner.
        using var reader = new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            () => (restartedWorker.Connection, restartedWorker.OpenVideo()), _tracker)
        {
            RequestTimeout = TimeSpan.FromSeconds(3),
        };
        int stuckId = reader.ReaderId;

        _worker.ReleaseReads.Reset();
        try
        {
            // Without the time limit the read waits for the stuck worker, which answers with reader 1's frame.
            Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(9, 1)));
        }
        finally
        {
            _worker.ReleaseReads.Set();
        }

        _worker.WaitForClose(stuckId);
    }

    // The reopened reader can lose its worker too. The read then fails, as a read on a lost worker always did, but
    // the reader stays suspended, so the next read reopens it again.
    [Test]
    public void ReadVideo_ReopensOncePerRead_AndTheNextReadReopensAgain()
    {
        using var crashingWorker = new FakeWorker(firstReaderId: 5);
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        int reopenCount = 0;
        using var reader = CreateVideoProxy(() =>
        {
            if (++reopenCount > 1)
                return (restartedWorker.Connection, restartedWorker.OpenVideo());

            OpenFileResponse opened = crashingWorker.OpenVideo();
            crashingWorker.Exit();
            return (crashingWorker.Connection, opened);
        });
        _worker.Exit();

        Assert.Multiple(() =>
        {
            Assert.That(() => reader.ReadVideo(0, out _), Throws.InstanceOf<IOException>());
            Assert.That(reader.IsSuspended, Is.True);
            Assert.That(reopenCount, Is.EqualTo(1));
        });
        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(9, 1)));
            Assert.That(reopenCount, Is.EqualTo(2));
        });
    }

    // While no worker can be started, a reader that lost its worker returns no media, like a suspended reader
    // that fails to reopen, and the next read tries again.
    [Test]
    public void ReadVideo_ReturnsFalse_WhileTheReaderCannotBeReopened_AndRecoversLater()
    {
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        int attempts = 0;
        using var reader = CreateVideoProxy(() =>
        {
            if (++attempts == 1)
                throw new InvalidOperationException("FFmpeg worker startup failed recently; retry after the cooldown.");
            return (restartedWorker.Connection, restartedWorker.OpenVideo());
        });
        _worker.Exit();

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out var image), Is.False);
            Assert.That(image, Is.Null);
            Assert.That(reader.IsSuspended, Is.True);
        });
        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(9, 1)));
            Assert.That(attempts, Is.EqualTo(2));
        });
    }

    // A close waits at most RequestTimeout, but it must still reach a worker that stopped reading its pipe for longer
    // than that, as when queued requests fill the pipe; a dropped close would leave the reader's decoder in the worker
    // until it exits.
    [Test]
    public void Close_ReachesTheWorker_AfterWaitingToBeWrittenPastTheTimeLimit()
    {
        using FFmpegReaderProxy blocker = CreateVideoProxy();
        OpenFileResponse response = _worker.OpenVideo();
        var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response)
        {
            RequestTimeout = TimeSpan.FromMilliseconds(200),
        };

        _worker.ReleaseReads.Reset();
        Task<byte>? read = null;
        Task? largeWrite = null;
        try
        {
            // While the fake holds this read, it neither answers nor reads its pipe.
            read = Task.Run(() => ReadFirstByte(blocker, 0));
            Assert.That(_worker.ReadVideoReceived.Wait(TimeSpan.FromSeconds(60)), Is.True);

            // Larger than any pipe buffer, so this write holds the connection's write lock until the fake reads again,
            // and the close queues behind it for well over its time limit.
            largeWrite = _worker.Connection.SendAsync(IpcMessage.Create(
                _worker.Connection.NextId(), MessageType.QueryCodecs,
                new OpenFileRequest { FilePath = new string('x', 16 << 20) })).AsTask();
            reader.Dispose();
            Thread.Sleep(TimeSpan.FromSeconds(1));
        }
        finally
        {
            _worker.ReleaseReads.Set();
        }

        Assert.Multiple(() =>
        {
            Assert.That(read!.Wait(TimeSpan.FromSeconds(60)), Is.True);
            Assert.That(largeWrite!.Wait(TimeSpan.FromSeconds(60)), Is.True);
        });
        _worker.WaitForClose(response.ReaderId);
    }

    // Reopening a reader opens it on the worker as well, so an open must not wait for good either. A reader the
    // worker opens after the time limit is closed instead of staying in the worker.
    [Test]
    public void DecoderInfo_Open_GivesUpOnAWorkerThatDoesNotAnswer_AndClosesTheLateReader()
    {
        var decoderInfo = new FFmpegDecoderInfo(
            new FFmpegDecodingSettings(), _ => _worker.Connection, _tracker, TimeSpan.FromSeconds(3));
        _worker.ReleaseOpens.Reset();
        try
        {
            Assert.That(decoderInfo.Open("clip.mp4", new MediaOptions(MediaMode.Video)), Is.Null);
        }
        finally
        {
            _worker.ReleaseOpens.Set();
        }

        // The first reader the worker opens gets ID 1.
        _worker.WaitForClose(1);
    }

    // DecoderRegistry tries the next decoder only when this one returns null.
    [Test]
    public void DecoderInfo_Open_ReturnsNull_AndClosesTheReader_WhenTheFileHasNoneOfTheRequestedStreams()
    {
        var decoderInfo = new FFmpegDecoderInfo(new FFmpegDecodingSettings(), _ => _worker.Connection, _tracker);

        Assert.That(decoderInfo.Open("clip.mp4", new MediaOptions(MediaMode.Audio)), Is.Null);
        _worker.WaitForClose(1);
    }

    private static bool TrySuspend(FFmpegReaderProxy reader)
    {
        var suspendable = (IIdleSuspendableReader)reader;
        return suspendable.TrySuspend(suspendable.LastAccessTicks);
    }

    private static int ReadSamples(FFmpegReaderProxy reader, int length)
    {
        Assert.That(reader.ReadAudio(0, length, out var sound), Is.True);
        using (sound)
            return sound!.SampleCount;
    }

    private FFmpegReaderProxy CreateVideoProxy(
        Func<(IpcConnection Connection, OpenFileResponse Response)>? reopen = null)
    {
        OpenFileResponse response = _worker.OpenVideo();
        return new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            reopen ?? (() => (_worker.Connection, _worker.OpenVideo())), _tracker);
    }

    private void Suspend(FFmpegReaderProxy reader)
    {
        var suspendable = (IIdleSuspendableReader)reader;
        int readerId = reader.ReaderId;
        Assert.That(suspendable.TrySuspend(suspendable.LastAccessTicks), Is.True);
        _worker.WaitForClose(readerId);
    }

    private static byte ReadFirstByte(FFmpegReaderProxy reader, int frame)
    {
        Assert.That(reader.ReadVideo(frame, out var image), Is.True);
        using (image)
            return image!.Value.GetPixelSpan()[0];
    }

    // Answers OpenFile/ReadVideo/ReadAudio/CloseReader like the worker, writing media into shared memory it owns.
    private sealed class FakeWorker : IDisposable
    {
        private const int Width = 4;
        private const int Height = 4;
        private const int BytesPerPixel = 4;

        private readonly NamedPipeServerStream _server;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<int, SharedMemoryBuffer> _buffers = new();
        private readonly ConcurrentDictionary<int, bool> _closed = new();
        private readonly ConcurrentDictionary<int, bool> _recreateVideoBuffer = new();
        private readonly ConcurrentDictionary<int, bool> _failNextVideoRead = new();
        private readonly ConcurrentDictionary<int, (int Width, int Height)> _videoSizes = new();
        private readonly ConcurrentDictionary<int, (int SlotCount, long SlotSize, int BytesPerPixel)> _videoLayouts = new();
        private readonly ConcurrentDictionary<int, OpenFileResponse> _audioStreams = new();
        private readonly ConcurrentBag<SharedMemoryBuffer> _retiredBuffers = [];
        private readonly Task _loop;
        private int _nextReaderId;

        public ConcurrentQueue<OpenFileRequest> OpenRequests { get; } = new();

        // Signalled when a ReadVideo arrives; while ReleaseReads is reset, the worker holds its response.
        public ManualResetEventSlim ReadVideoReceived { get; } = new(false);

        public ManualResetEventSlim ReleaseReads { get; } = new(true);

        // Signalled when a CloseReader arrives; while ReleaseCloses is reset, the reader stays open.
        public ManualResetEventSlim CloseReceived { get; } = new(false);

        public ManualResetEventSlim ReleaseCloses { get; } = new(true);

        // While reset, the worker holds its answer to OpenFile.
        public ManualResetEventSlim ReleaseOpens { get; } = new(true);

        public FakeWorker(int firstReaderId = 1)
        {
            _nextReaderId = firstReaderId - 1;
            (_server, NamedPipeClientStream client) = PipeTestHelpers.ConnectPair("beutl-fake-worker-");

            Connection = new IpcConnection(client);
            Connection.StartMultiplexedReceive();
            _loop = Task.Run(RunAsync);
        }

        public IpcConnection Connection { get; }

        public int AudioEnd { get; set; } = int.MaxValue;

        public int NextVideoSlotIndex { get; set; }

        public Action<ReadVideoResponse>? ChangeVideoResponse { get; set; }

        public Action<ReadAudioResponse>? ChangeAudioResponse { get; set; }

        public static float SampleValue(int channel, int position) => (channel + 1) / 8f + position / 65536f;

        public static byte PixelValue(int readerId, int frame) => (byte)(readerId * 16 + frame);

        public OpenFileResponse OpenVideo(int frameRateNum = 30, int slotCount = 1, int bytesPerPixel = BytesPerPixel)
        {
            int id = Interlocked.Increment(ref _nextReaderId);
            long slotSize = Width * Height * bytesPerPixel + 64;
            string name = $"beutl-fake-video-{Guid.NewGuid():N}";
            _buffers[id] = SharedMemoryBuffer.Create(name, slotSize * slotCount);
            _videoLayouts[id] = (slotCount, slotSize, bytesPerPixel);
            return new OpenFileResponse
            {
                ReaderId = id,
                HasVideo = true,
                VideoCodecName = "fake",
                VideoNumFrames = 30,
                VideoWidth = Width,
                VideoHeight = Height,
                FrameRateNum = frameRateNum,
                FrameRateDen = 1,
                DurationNum = 1,
                DurationDen = 1,
                VideoSharedMemoryName = name,
                VideoRingBufferSlotCount = slotCount,
                VideoRingBufferSlotSize = slotSize,
            };
        }

        // Like the worker, the answer gives the size of the buffer, unless reportBufferSize is false, as for an older worker.
        public OpenFileResponse OpenAudio(int sampleRate, int channels = 2, bool positions = true, bool reportBufferSize = true)
        {
            int id = Interlocked.Increment(ref _nextReaderId);
            string name = $"beutl-fake-audio-{Guid.NewGuid():N}";
            var buffer = _buffers[id] = SharedMemoryBuffer.Create(name, (long)sampleRate * channels * sizeof(float) + 64);
            return _audioStreams[id] = new OpenFileResponse
            {
                ReaderId = id,
                HasAudio = true,
                AudioCodecName = "fake",
                AudioSampleRate = sampleRate,
                AudioNumChannels = channels,
                AudioSpeakerMask = positions ? (uint)AudioChannelLayout.GetDefault(channels).Speakers : 0,
                AudioDurationNum = 10,
                AudioDurationDen = 1,
                AudioSharedMemoryName = name,
                AudioBufferSize = reportBufferSize ? buffer.Capacity : 0,
            };
        }

        // Like the worker growing a ring buffer, the next read answers from a new mapping with a new name.
        public void RecreateVideoBufferOnNextRead(int readerId) => _recreateVideoBuffer[readerId] = true;

        public void ResizeVideoOnNextRead(int readerId, int width, int height, bool failRead = false)
        {
            _videoSizes[readerId] = (width, height);
            _recreateVideoBuffer[readerId] = true;
            if (failRead)
                _failNextVideoRead[readerId] = true;
        }

        public bool IsClosed(int readerId) => _closed.ContainsKey(readerId);

        // The name of the buffer the worker currently has for the reader.
        public string BufferName(int readerId) => _buffers[readerId].Name;

        public long SlotSizeOf(int readerId) => _videoLayouts[readerId].SlotSize;

        public void WaitForClose(int readerId)
        {
            Assert.That(() => _closed.ContainsKey(readerId), Is.True.After(5000, 10),
                $"the worker never received CloseReader for reader {readerId}");
        }

        // Like the worker process exiting: it stops answering, its end of the pipe closes, which faults the host's
        // connection, and the shared memory it owned goes away.
        public void Exit()
        {
            _cts.Cancel();
            _server.Dispose();
            foreach (int readerId in _buffers.Keys)
            {
                if (_buffers.TryRemove(readerId, out SharedMemoryBuffer? buffer))
                    buffer.Dispose();
            }
        }

        public void Dispose()
        {
            // Proxies close their readers asynchronously; let those CloseReader requests finish before the
            // pipe goes away instead of failing them mid-flight.
            // short wait: a reader that a test leaves open never closes
            SpinWait.SpinUntil(() => _buffers.IsEmpty, TimeSpan.FromSeconds(2));
            _cts.Cancel();
            Connection.Dispose();
            _server.Dispose();
            try
            {
                _loop.Wait(TestLimits.Hang);
            }
            catch (AggregateException)
            {
            }

            foreach (SharedMemoryBuffer buffer in _buffers.Values.Concat(_retiredBuffers))
                buffer.Dispose();
            ReadVideoReceived.Dispose();
            ReleaseReads.Dispose();
            CloseReceived.Dispose();
            ReleaseCloses.Dispose();
            ReleaseOpens.Dispose();
        }

        private async Task RunAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                IpcMessage? request;
                try
                {
                    request = await MessageSerializer.ReadMessageAsync(_server, _cts.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }

                if (request == null)
                    return;

                IpcMessage response = request.Type switch
                {
                    MessageType.OpenFile => HandleOpen(request),
                    MessageType.ReadVideo => HandleReadVideo(request),
                    MessageType.ReadAudio => HandleReadAudio(request),
                    MessageType.CloseReader => HandleClose(request),
                    _ => IpcMessage.CreateError(request.Id, $"Unsupported message: {request.Type}"),
                };

                try
                {
                    await MessageSerializer.WriteMessageAsync(_server, response, _cts.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
            }
        }

        private IpcMessage HandleOpen(IpcMessage request)
        {
            var payload = request.GetPayload<OpenFileRequest>()!;
            OpenRequests.Enqueue(payload);
            ReleaseOpens.Wait(TestLimits.Hang);
            // The fake file has only video, so an open without video finds no stream, as the worker answers then.
            OpenFileResponse response = ((MediaMode)payload.StreamsToLoad).HasFlag(MediaMode.Video)
                ? OpenVideo()
                : new OpenFileResponse { ReaderId = Interlocked.Increment(ref _nextReaderId) };
            return IpcMessage.Create(request.Id, MessageType.OpenFileResult, response);
        }

        private IpcMessage HandleReadVideo(IpcMessage request)
        {
            var payload = request.GetPayload<ReadVideoRequest>()!;
            ReadVideoReceived.Set();
            ReleaseReads.Wait(TestLimits.Hang);
            if (!_buffers.TryGetValue(payload.ReaderId, out SharedMemoryBuffer? buffer))
                return IpcMessage.CreateError(request.Id, $"Unknown reader ID: {payload.ReaderId}");

            (int width, int height) = _videoSizes.GetValueOrDefault(payload.ReaderId, (Width, Height));
            (int slotCount, long slotSize, int bpp) = _videoLayouts[payload.ReaderId];
            int length = width * height * bpp;
            string? newName = null;
            long? newSlotSize = null;
            int? newSlotCount = null;
            if (_recreateVideoBuffer.TryRemove(payload.ReaderId, out _))
            {
                newName = $"beutl-fake-video-{Guid.NewGuid():N}";
                slotSize = Math.Max(slotSize * 2, length + 64L);
                newSlotSize = slotSize;
                newSlotCount = slotCount;
                _videoLayouts[payload.ReaderId] = (slotCount, slotSize, bpp);
                _retiredBuffers.Add(buffer);
                buffer = _buffers[payload.ReaderId] = SharedMemoryBuffer.Create(newName, slotSize * slotCount);
            }

            if (_failNextVideoRead.TryRemove(payload.ReaderId, out _))
            {
                var failed = new ReadVideoResponse
                {
                    Success = false,
                    SharedMemoryName = newName,
                    RingBufferSlotSize = newSlotSize,
                    RingBufferSlotCount = newSlotCount,
                };
                ChangeVideoResponse?.Invoke(failed);
                return IpcMessage.Create(request.Id, MessageType.ReadVideoResult, failed);
            }

            long slotOffset = NextVideoSlotIndex * slotSize;
            byte[] fullBuffer = new byte[slotOffset + length];
            Array.Fill(fullBuffer, PixelValue(payload.ReaderId, payload.Frame), (int)slotOffset, length);
            buffer.Write(fullBuffer);

            var response = new ReadVideoResponse
            {
                Success = true,
                Width = width,
                Height = height,
                BytesPerPixel = bpp,
                SlotDataOffset = slotOffset,
                SharedMemoryName = newName,
                RingBufferSlotSize = newSlotSize,
                RingBufferSlotCount = newSlotCount,
            };
            ChangeVideoResponse?.Invoke(response);
            return IpcMessage.Create(request.Id, MessageType.ReadVideoResult, response);
        }

        private IpcMessage HandleReadAudio(IpcMessage request)
        {
            var payload = request.GetPayload<ReadAudioRequest>()!;
            if (!_buffers.TryGetValue(payload.ReaderId, out SharedMemoryBuffer? buffer))
                return IpcMessage.CreateError(request.Id, $"Unknown reader ID: {payload.ReaderId}");

            // Like the worker, fail a request that does not fit the buffer created at open.
            OpenFileResponse stream = _audioStreams[payload.ReaderId];
            int channels = stream.AudioNumChannels;
            if (buffer.Capacity < (long)payload.Length * channels * sizeof(float) + 64)
            {
                return IpcMessage.Create(
                    request.Id, MessageType.ReadAudioResult, new ReadAudioResponse { Success = false });
            }

            int samples = Math.Min(payload.Length, Math.Max(0, AudioEnd - payload.Start));
            float[] interleaved = new float[samples * channels];
            for (int i = 0; i < samples; i++)
                for (int channel = 0; channel < channels; channel++)
                    interleaved[i * channels + channel] = SampleValue(channel, payload.Start + i);
            buffer.Write(MemoryMarshal.AsBytes(interleaved.AsSpan()));
            var response = new ReadAudioResponse
            {
                Success = true,
                SampleRate = stream.AudioSampleRate,
                NumChannels = channels,
                NumSamples = samples,
                DataLength = samples * channels * sizeof(float),
            };
            ChangeAudioResponse?.Invoke(response);
            return IpcMessage.Create(request.Id, MessageType.ReadAudioResult, response);
        }

        private IpcMessage HandleClose(IpcMessage request)
        {
            var payload = request.GetPayload<CloseReaderRequest>()!;
            CloseReceived.Set();
            ReleaseCloses.Wait(TestLimits.Hang);
            if (_buffers.TryRemove(payload.ReaderId, out SharedMemoryBuffer? buffer))
                buffer.Dispose();
            _closed[payload.ReaderId] = true;
            return IpcMessage.CreateSimple(request.Id, MessageType.CloseReaderResult);
        }
    }
}
