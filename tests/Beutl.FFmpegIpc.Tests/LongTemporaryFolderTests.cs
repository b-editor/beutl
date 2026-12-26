using System.IO.Pipes;
using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegIpc.Transport;

namespace Beutl.FFmpegIpc.Tests;

/// <summary>
/// The FFmpeg worker where the temporary folder is too long for a socket's path (#5822): on Unix its pipe is the socket
/// <c>&lt;temporary folder&gt;/CoreFxPipe_&lt;name&gt;</c>, and macOS and Linux refuse a path of 104 or 108 bytes.
/// </summary>
[TestFixture]
[NonParallelizable]
public class LongTemporaryFolderTests
{
    [Test]
    public void The_worker_starts_and_answers_where_the_temporary_folder_is_too_long_for_a_socket()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows pipes are not sockets, and have no path.");
        }

        if (!FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
        {
            Assert.Ignore("FFmpeg worker binary not present in the test output; skipping.");
        }

        // .NET reads the temporary folder once, when the first pipe is made. Make one now, so that the long folder below is
        // not what the rest of this test run (and the folders of the tests after this one) is left with.
        try
        {
            using var warm = new NamedPipeServerStream(
                "beutl-warm-" + Guid.NewGuid().ToString("N")[..16],
                PipeDirection.InOut,
                1
            );
        }
        catch (ArgumentOutOfRangeException)
        {
            // The folder of this whole run is already too long for a pipe, and that is the one .NET has read.
        }

        string root = Path.Combine(
            Path.GetTempPath(),
            "bt-long-" + Guid.NewGuid().ToString("N")[..8] + "-" + new string('x', 60)
        );
        Directory.CreateDirectory(root);
        string? previous = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", root);
        try
        {
            // The worker is started with this environment, so it too finds a temporary folder that is too long.
            using var worker = FFmpegWorkerProcess.CreateForEncoding();
            IpcConnection connection;
            try
            {
                connection = worker.EnsureStarted();
            }
            catch (FFmpegLibrariesNotFoundException ex)
            {
                Assert.Ignore($"FFmpeg natives unavailable ({ex.Message}); skipping.");
                throw; // Assert.Ignore always throws.
            }

            Assert.That(connection.IsConnected, Is.True);
            Assert.That(worker.IsRunning, Is.True);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previous);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A process that was ended just now may still be writing in it.
            }
        }
    }
}
