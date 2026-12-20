using System.IO.Pipes;

namespace Beutl.Html.Tests;

/// <summary>
/// The renderer where the temporary folder is too long for a socket's path (#5822): on Unix its pipe is the socket
/// <c>&lt;temporary folder&gt;/CoreFxPipe_&lt;name&gt;</c>, and macOS and Linux refuse a path of 104 or 108 bytes. They skip, saying so,
/// where CEF is not installed.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlLongTemporaryFolderCefTests
{
    [Test]
    public async Task A_page_opens_and_draws_where_the_temporary_folder_is_too_long_for_a_socket()
    {
        CefTestEnvironment.RequireRenderer();
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows pipes are not sockets, and have no path.");
        }

        // .NET reads the temporary folder once, when the first pipe is made. Make one now, so that the long folder below is
        // not what the rest of this test run (and the folders of the tests after this one) is left with.
        try
        {
            using var warm = new NamedPipeServerStream("beutl-warm-" + Guid.NewGuid().ToString("N")[..16], PipeDirection.InOut, 1);
        }
        catch (ArgumentOutOfRangeException)
        {
            // The folder of this whole run is already too long for a pipe, and that is the one .NET has read.
        }

        string root = Path.Combine(Path.GetTempPath(), "bt-long-" + Guid.NewGuid().ToString("N")[..8] + "-" + new string('x', 60));
        Directory.CreateDirectory(root);
        string? previous = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", root);
        try
        {
            // The worker is started with this environment, so its profile folder and everything else it makes are in the long one.
            using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
            var client = new HtmlWorkerClient(process);

            await using HtmlPage page = await client.OpenPageAsync(new HtmlPageOptions
            {
                RootDirectory = CefTestEnvironment.PageFolder("seek-box"),
                Width = 640,
                Height = 360,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                FrameTimeout = TimeSpan.FromSeconds(20),
            });
            using HtmlPageFrame frame = await page.RenderAsync(0.5);

            // The red box, 100 by 100, is at 200 pixels per second.
            FrameAssert.AssertPixel(frame, 150, 100, 0, 0, 255, 255);
            Assert.That(FrameAssert.CountOpaque(frame), Is.EqualTo(100 * 100));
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
