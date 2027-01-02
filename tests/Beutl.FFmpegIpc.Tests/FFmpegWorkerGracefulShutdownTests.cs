using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegIpc.Transport;

namespace Beutl.FFmpegIpc.Tests;

[TestFixture]
public sealed class FFmpegWorkerGracefulShutdownTests
{
    [Test]
    public void Dispose_WaitsForWorkerToExitGracefully()
    {
        if (!FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
        {
            Assert.Ignore("FFmpeg worker binary not present in the test output; skipping.");
        }

        using var worker = FFmpegWorkerProcess.CreateForEncoding();
        IpcConnection connection;
        try
        {
            connection = worker.EnsureStarted();
        }
        catch (FFmpegLibrariesNotFoundException ex)
        {
            Assert.Ignore($"FFmpeg native libraries are not available ({ex.Message}).");
            throw;
        }

        Assert.That(connection.IsConnected, Is.True);
        Assert.That(worker.IsRunning, Is.True);

        worker.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(worker.IsRunning, Is.False);
            Assert.That(worker.ExitedGracefully, Is.True, "Worker should exit cleanly after Shutdown instead of being killed.");
            Assert.That(worker.LastExitCode, Is.EqualTo(0));
        });
    }
}
