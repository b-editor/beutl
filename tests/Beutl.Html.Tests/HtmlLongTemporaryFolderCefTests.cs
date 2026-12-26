namespace Beutl.Html.Tests;

/// <summary>
/// The renderer where the temporary folder is too long for a socket's path (#5822). On Unix its pipe is the socket
/// <c>&lt;temporary folder&gt;/CoreFxPipe_&lt;name&gt;</c>, and macOS and Linux refuse a path of 104 or 108 bytes. On Linux Chromium
/// makes a socket of its own in the temporary folder too, and the browser cannot start where the path of it is too long. They skip,
/// saying so, where CEF is not installed.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlLongTemporaryFolderCefTests
{
    // The longest folder that Chromium's lock socket, <folder>/org.chromium.Chromium.XXXXXX/SingletonSocket, fits in on Linux (107
    // bytes): found by starting the worker with folders of 62 and 63 characters.
    private const int LongestFolderChromiumFitsIn = 62;

    [Test]
    public async Task A_page_opens_and_draws_where_the_temporary_folder_is_too_long_for_a_socket()
    {
        CefTestEnvironment.RequireRenderer();
        IgnoreOnWindows();

        string root = Path.Combine(
            Path.GetTempPath(),
            "bt-long-" + Guid.NewGuid().ToString("N")[..8] + "-" + new string('x', 60)
        );

        await OpenAndDrawAsync(root);
    }

    [TestCase(LongestFolderChromiumFitsIn)]
    [TestCase(LongestFolderChromiumFitsIn + 1)]
    [TestCase(150)]
    public async Task A_page_opens_and_draws_where_the_temporary_folder_is_at_the_limit_of_Chromiums_own_socket(
        int length
    )
    {
        CefTestEnvironment.RequireRenderer();
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("Only Linux's Chromium makes a socket in the temporary folder that a long one stops.");
        }

        string start = "/tmp/bt-" + Guid.NewGuid().ToString("N")[..8] + "-";
        string root = start + new string('x', length - start.Length);
        Assert.That(root, Has.Length.EqualTo(length));

        await OpenAndDrawAsync(root);
    }

    private static void IgnoreOnWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows pipes are not sockets, and have no path.");
        }
    }

    private static async Task OpenAndDrawAsync(string root)
    {
        Directory.CreateDirectory(root);
        try
        {
            // The worker is started with this environment. Where Chromium cannot make its socket in the folder the worker is given
            // another one, and its profile folder and everything else it makes are there.
            using var scope = new TemporaryFolderScope(root);
            using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
            var client = new HtmlWorkerClient(process);

            await using HtmlPage page = await client.OpenPageAsync(
                new HtmlPageOptions
                {
                    RootDirectory = CefTestEnvironment.PageFolder("seek-box"),
                    Width = 640,
                    Height = 360,
                    ReadyTimeout = TimeSpan.FromSeconds(20),
                    FrameTimeout = TimeSpan.FromSeconds(20),
                }
            );
            using HtmlPageFrame frame = await page.RenderAsync(0.5);

            // The red box, 100 by 100, is at 200 pixels per second.
            FrameAssert.AssertPixel(frame, 150, 100, 0, 0, 255, 255);
            Assert.That(FrameAssert.CountOpaque(frame), Is.EqualTo(100 * 100));
        }
        finally
        {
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
