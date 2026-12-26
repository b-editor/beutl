using System.Diagnostics;
using System.IO.Pipes;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Media;

namespace Beutl.FFmpegIpc.Tests;

// The shared buffers of an encode must not outlive it (#5427). Windows sections vanish with their last handle, so only
// the POSIX shared memory of macOS and the files of Linux and the macOS fallback can be left behind.
[TestFixture, NonParallelizable]
[Platform(
    Exclude = "Win",
    Reason = "Windows sections vanish with their last handle, and the stand-in worker is a POSIX shell."
)]
public class EncodeSharedMemoryCleanupTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task Cancelling_before_the_worker_acknowledges_removes_the_buffers_it_created()
    {
        (FFmpegEncodingControllerProxy proxy, var workerCreated, var startConfigured) = CreateProxyWithStandInWorker();

        using var cancellation = new CancellationTokenSource();
        using var provider = new EmptyProvider();
        using var fakeWorker = new FakeWorker();
        Task encode = proxy.Encode(provider, provider, cancellation.Token).AsTask();
        try
        {
            FFmpegWorkerProcess worker = await PipeTestHelpers.AwaitWithTimeout(
                workerCreated.Task,
                s_timeout,
                "the encode to create its worker"
            );
            await PipeTestHelpers.WaitUntil(
                () => worker.WorkerPid != 0,
                s_timeout,
                "the stand-in worker process to start"
            );
            int workerPid = worker.WorkerPid;
            // The host adds the pipe to the arguments before it starts the process, so they are complete by now.
            ProcessStartInfo start = await startConfigured.Task;
            string pipeName = start.ArgumentList[start.ArgumentList.IndexOf("--pipe") + 1];

            await PipeTestHelpers.AwaitWithTimeout(
                fakeWorker.CreateBuffersAsync(pipeName),
                s_timeout,
                "the worker to create its buffers"
            );

            // As when an export is cancelled just after it starts: the worker has created its buffers and is yet to
            // acknowledge, so the host has not learned their names from the acknowledgement.
            cancellation.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await encode.WaitAsync(s_timeout));

            Assert.Multiple(() =>
            {
                Assert.That(IsRunning(workerPid), Is.False, "The worker process outlived the encode.");
                foreach ((string name, long capacity) in fakeWorker.Buffers)
                    Assert.That(CanOpen(name, capacity), Is.False, $"The buffer '{name}' outlived the encode.");
            });
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                await encode.WaitAsync(s_timeout);
            }
            catch (Exception) { }
        }
    }

    // Once the worker acknowledges, the host opens the four buffers, and then no endpoint reopens them by name: it removes
    // the names (the files of Linux, the POSIX names of macOS), so that killing either process leaves nothing behind (#5806).
    [Test]
    public async Task Once_the_worker_acknowledges_the_host_removes_the_names_of_the_buffers_it_opened()
    {
        (FFmpegEncodingControllerProxy proxy, var workerCreated, var startConfigured) = CreateProxyWithStandInWorker();

        using var cancellation = new CancellationTokenSource();
        using var provider = new EmptyProvider();
        using var fakeWorker = new FakeWorker();
        Task encode = proxy.Encode(provider, provider, cancellation.Token).AsTask();
        try
        {
            await PipeTestHelpers.AwaitWithTimeout(workerCreated.Task, s_timeout, "the encode to create its worker");
            ProcessStartInfo start = await startConfigured.Task;
            string pipeName = start.ArgumentList[start.ArgumentList.IndexOf("--pipe") + 1];
            await PipeTestHelpers.AwaitWithTimeout(
                fakeWorker.CreateBuffersAsync(pipeName),
                s_timeout,
                "the worker to create its buffers"
            );
            Assert.That(
                fakeWorker.Buffers.Select(buffer => CanOpen(buffer.Name, buffer.Capacity)),
                Is.All.True,
                "the worker's buffers have names until the host has opened them"
            );

            await fakeWorker.AcknowledgeAsync();

            // The encode is still running, the worker is alive, and the cleanup after the encode has not run: the host removed
            // the names itself.
            await PipeTestHelpers.WaitUntil(
                () => fakeWorker.Buffers.All(buffer => !CanOpen(buffer.Name, buffer.Capacity)),
                s_timeout,
                "the host to remove the names of the buffers it opened"
            );
            Assert.That(encode.IsCompleted, Is.False);
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                await encode.WaitAsync(s_timeout);
            }
            catch (Exception) { }
        }
    }

    // A shell that only sleeps stands in for the worker process, so that disposal has a process to kill, while FakeWorker
    // speaks for the worker over the pipe the host opens.
    private static (
        FFmpegEncodingControllerProxy Proxy,
        TaskCompletionSource<FFmpegWorkerProcess> WorkerCreated,
        TaskCompletionSource<ProcessStartInfo> StartConfigured
    ) CreateProxyWithStandInWorker()
    {
        var workerCreated = new TaskCompletionSource<FFmpegWorkerProcess>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var startConfigured = new TaskCompletionSource<ProcessStartInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var proxy = new FFmpegEncodingControllerProxy("cleanup.mp4", new FFmpegEncodingSettings())
        {
            WorkerFactory = () =>
            {
                var worker = new FFmpegWorkerProcess(false, start =>
                {
                    start.FileName = "/bin/sh";
                    start.ArgumentList.Add("-c");
                    start.ArgumentList.Add("exec sleep 60");
                    startConfigured.TrySetResult(start);
                });
                workerCreated.TrySetResult(worker);
                return worker;
            },
        };
        return (proxy, workerCreated, startConfigured);
    }

    private static bool CanOpen(string name, long capacity)
    {
        try
        {
            SharedMemoryBuffer.Open(name, capacity).Dispose();
            return true;
        }
        catch (FileNotFoundException)
        {
            // Neither a POSIX shared memory object nor a backing file has the name.
            return false;
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // Speaks for the worker over the host's pipe: it answers the handshake, then creates the four buffers for
    // StartEncode as EncodingHandler.HandleStartAsync does, and never acknowledges. Holding the buffers undisposed
    // stands for a worker that was killed before its using blocks could remove them.
    private sealed class FakeWorker : IDisposable
    {
        private const long Capacity = 4096;
        private readonly List<SharedMemoryBuffer> _created = [];
        private NamedPipeClientStream? _pipe;
        private IpcConnection? _connection;
        private int _startId;

        public List<(string Name, long Capacity)> Buffers { get; } = [];

        public async Task CreateBuffersAsync(string pipeName)
        {
            _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await _pipe.ConnectAsync((int)s_timeout.TotalMilliseconds);
            _connection = new IpcConnection(_pipe);
            await _connection.SendAsync(IpcMessage.Create(0, MessageType.HandshakeAck, new HandshakeMessage()));

            IpcMessage message = await _connection.ReceiveAsync()
                ?? throw new IOException("The host closed the pipe before it sent StartEncode.");
            if (message.Type != MessageType.StartEncode)
                throw new InvalidOperationException($"Expected StartEncode, got {message.Type}.");

            _startId = message.Id;
            var request = message.RequirePayload<EncodeStartRequest>(MessageType.StartEncode);
            // The names the host sends, when it sends all four; otherwise names the worker picks itself, which the host
            // learns only from the acknowledgement.
            string?[] requested =
            [
                request.VideoSharedMemoryName,
                request.VideoSharedMemoryName2,
                request.AudioSharedMemoryName,
                request.AudioSharedMemoryName2,
            ];
            string own = $"beutl-test-worker-named-{Guid.NewGuid():N}";
            string[] names = requested.All(name => !string.IsNullOrEmpty(name))
                ? requested.Select(name => name!).ToArray()
                : [own + "-video-0", own + "-video-1", own + "-audio-0", own + "-audio-1"];

            foreach (string name in names)
            {
                _created.Add(SharedMemoryBuffer.Create(name, Capacity));
                Buffers.Add((name, Capacity));
            }
        }

        // What EncodingHandler.HandleStartAsync answers once its buffers exist: their names and sizes.
        public async Task AcknowledgeAsync()
        {
            await _connection!.SendAsync(
                IpcMessage.Create(
                    _startId,
                    MessageType.StartEncodeAck,
                    new EncodeStartAckMessage
                    {
                        VideoSharedMemoryName = Buffers[0].Name,
                        VideoSharedMemoryName2 = Buffers[1].Name,
                        AudioSharedMemoryName = Buffers[2].Name,
                        AudioSharedMemoryName2 = Buffers[3].Name,
                        VideoBufferSize = Capacity,
                        AudioBufferSize = Capacity,
                    }
                )
            );
        }

        public void Dispose()
        {
            foreach (SharedMemoryBuffer buffer in _created)
                buffer.Dispose();

            if (_connection is not null)
                _connection.Dispose();
            else
                _pipe?.Dispose();
        }
    }

    private sealed class EmptyProvider : IFrameProvider, ISampleProvider
    {
        public long FrameCount => 1;
        public Rational FrameRate => new(30);
        public long SampleCount => 0;
        public long SampleRate => 48000;

        public ValueTask<Bitmap?> ReadNextFrame() => ValueTask.FromResult<Bitmap?>(null);

        public ValueTask<AudioBuffer?> ReadNextSamples(int length) => ValueTask.FromResult<AudioBuffer?>(null);

        public void Dispose() { }
    }
}
