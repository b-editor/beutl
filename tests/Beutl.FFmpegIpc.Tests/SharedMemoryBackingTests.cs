using System.Diagnostics;
using System.Text;
using Beutl.FFmpegIpc.SharedMemory;

namespace Beutl.FFmpegIpc.Tests;

// What a shared buffer leaves behind when a process dies (#5806). A Windows section vanishes with its last handle, so only the
// POSIX shared memory of macOS and the files of Linux (and of the macOS fallback) can be left behind.
[TestFixture, NonParallelizable]
[Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
public class SharedMemoryBackingTests
{
    private const int Capacity = 8192;
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private static readonly byte[] s_pattern = Enumerable.Range(0, 64).Select(i => (byte)(i * 3 + 1)).ToArray();

    [Test]
    public void Unlinking_removes_the_name_and_leaves_both_mappings_working()
    {
        string name = NewName();
        using var owner = SharedMemoryBuffer.Create(name, Capacity);
        using var opener = SharedMemoryBuffer.Open(name, Capacity);
        Assert.That(NameExists(name), Is.True, "the name exists until an endpoint unlinks it");

        opener.UnlinkBacking();

        Assert.That(NameExists(name), Is.False);
        // The pages are the same ones: what one end writes the other reads.
        owner.Write(s_pattern);
        AssertPattern(opener);
        byte[] answer = [5, 4, 3, 2, 1];
        opener.Write(answer);
        byte[] read = new byte[answer.Length];
        owner.Read(read);
        Assert.That(read, Is.EqualTo(answer));
    }

    [Test]
    public void Unlinking_twice_and_unlinking_from_the_owner_are_harmless()
    {
        string name = NewName();
        using var owner = SharedMemoryBuffer.Create(name, Capacity);
        using var opener = SharedMemoryBuffer.Open(name, Capacity);

        owner.UnlinkBacking();
        owner.UnlinkBacking();
        opener.UnlinkBacking();

        Assert.That(NameExists(name), Is.False);
        owner.Write(s_pattern);
        AssertPattern(opener);
    }

    [Test]
    public void Disposing_an_owner_that_unlinked_leaves_a_later_buffer_of_the_same_name_alone()
    {
        string name = NewName();
        var first = SharedMemoryBuffer.Create(name, Capacity);
        first.UnlinkBacking();
        using var second = SharedMemoryBuffer.Create(name, Capacity);

        // The name is the second buffer's now; the first has nothing left to remove.
        first.Dispose();

        Assert.That(NameExists(name), Is.True);
    }

    [Test]
    public void Disposing_an_owner_that_never_unlinked_removes_the_name()
    {
        string name = NewName();
        var owner = SharedMemoryBuffer.Create(name, Capacity);
        Assert.That(NameExists(name), Is.True);

        owner.Dispose();

        Assert.That(NameExists(name), Is.False);
    }

    [Test]
    public async Task Killing_the_owner_of_an_unlinked_buffer_leaves_nothing_behind()
    {
        string name = NewName();
        using OwnerProcess owner = await OwnerProcess.StartAsync(name);
        try
        {
            using var opener = SharedMemoryBuffer.Open(name, Capacity);
            AssertPattern(opener);

            // Both processes have it mapped.
            opener.UnlinkBacking();
            await owner.KillAsync();

            Assert.That(NameExists(name), Is.False, "the killed owner left its buffer behind");
            // The owner and its mapping are gone, and the pages are still the opener's.
            AssertPattern(opener);
        }
        finally
        {
            SharedMemoryBuffer.TryRemoveBacking(name);
        }
    }

    // The problem the unlink answers, and the proof that the check above can fail: nothing removes a buffer whose owner dies
    // before an endpoint unlinks it.
    [Test]
    public async Task Killing_the_owner_of_a_buffer_nobody_unlinked_leaves_it_behind()
    {
        string name = NewName();
        using OwnerProcess owner = await OwnerProcess.StartAsync(name);
        try
        {
            using var opener = SharedMemoryBuffer.Open(name, Capacity);
            AssertPattern(opener);

            await owner.KillAsync();

            Assert.That(NameExists(name), Is.True, "a killed owner cannot remove its own buffer");
        }
        finally
        {
            SharedMemoryBuffer.TryRemoveBacking(name);
        }
    }

    // Runs in the second process, started by OwnerProcess: creates the buffer, fills it, says so, and waits to be killed
    // without disposing it, as a process that crashed would.
    internal static void RunOwnerWorker(string name, long capacity, string readyPath)
    {
        var buffer = SharedMemoryBuffer.Create(name, capacity);
        buffer.Write(s_pattern);
        File.WriteAllText(readyPath + ".tmp", "ready");
        File.Move(readyPath + ".tmp", readyPath);
        Thread.Sleep(TimeSpan.FromMinutes(2));
        GC.KeepAlive(buffer);
    }

    private static string NewName() => $"beutl-shm-backing-{Guid.NewGuid():N}";

    private static void AssertPattern(SharedMemoryBuffer buffer)
    {
        byte[] read = new byte[s_pattern.Length];
        buffer.Read(read);
        Assert.That(read, Is.EqualTo(s_pattern));
    }

    // Whether a buffer can still be opened by its name. Neither a POSIX shared memory object nor a backing file has it
    // when this is false.
    internal static bool NameExists(string name)
    {
        try
        {
            SharedMemoryBuffer.Open(name, 1).Dispose();
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private sealed class OwnerProcess : IDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _output = new();

        private OwnerProcess(Process process)
        {
            _process = process;
            process.OutputDataReceived += (_, e) => Append(e.Data);
            process.ErrorDataReceived += (_, e) => Append(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        public static async Task<OwnerProcess> StartAsync(string name)
        {
            string readyPath = Path.Combine(Path.GetTempPath(), $"beutl-shm-owner-{Guid.NewGuid():N}.ready");
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(typeof(TestWorkerProgram).Assembly.Location);
            start.ArgumentList.Add(TestWorkerProgram.SharedMemoryOwnerArgument);
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(Capacity.ToString());
            start.ArgumentList.Add(readyPath);

            var owner = new OwnerProcess(
                Process.Start(start) ?? throw new InvalidOperationException("The owner did not start.")
            );
            try
            {
                await PipeTestHelpers.WaitUntil(
                    () => File.Exists(readyPath) || owner._process.HasExited,
                    s_timeout,
                    "the second process to create its buffer"
                );
                if (!File.Exists(readyPath))
                    Assert.Fail("The second process ended before it created its buffer. " + owner.Output);

                return owner;
            }
            catch
            {
                owner.Dispose();
                throw;
            }
            finally
            {
                File.Delete(readyPath);
            }
        }

        public string Output
        {
            get
            {
                lock (_output)
                    return _output.ToString();
            }
        }

        // SIGKILL: the process gets no chance to dispose anything.
        public async Task KillAsync()
        {
            _process.Kill();
            using var cancellation = new CancellationTokenSource(s_timeout);
            await _process.WaitForExitAsync(cancellation.Token);
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill();
            }
            catch (InvalidOperationException) { }

            _process.Dispose();
        }

        private void Append(string? line)
        {
            lock (_output)
                _output.AppendLine(line);
        }
    }
}
