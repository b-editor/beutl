using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Beutl.Html.Tests;

/// <summary>
/// The temporary folder that the HTML worker is started with (#5822). Chromium makes a socket in it, and on Linux the browser
/// cannot start where the path of that socket is too long, so a folder that is too long for it is replaced by a short one of the
/// user's. A script stands in for the worker and says what folder it was given, so these run where CEF is not installed.
/// </summary>
[TestFixture]
[NonParallelizable]
[UnsupportedOSPlatform("windows")]
public class HtmlWorkerTemporaryFolderTests
{
    // The longest folder that Chromium's lock socket, <folder>/org.chromium.Chromium.XXXXXX/SingletonSocket, fits in on Linux (107
    // bytes): found by starting the worker with folders of 62 and 63 characters.
    private const int LongestFolderChromiumFitsIn = 62;

    private string _root = null!;
    private string _app = null!;
    private string _cef = null!;

    [SetUp]
    public void SetUp()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The stand-in for the worker is a shell script.");
        }

        // Next to the tests and not in the temporary folder, which can be mounted so that nothing in it runs.
        _root = Path.Combine(AppContext.BaseDirectory, "bt-wtf-" + Guid.NewGuid().ToString("N")[..8]);
        _app = Path.Combine(_root, "app");
        _cef = Path.Combine(_root, "cef");
        Directory.CreateDirectory(_app);
        Directory.CreateDirectory(_cef);

        // The files that make a deployment of the worker. The program says which temporary folder it was given and ends, which the
        // host reports as a failure to start, with what the program wrote.
        string worker = Path.Combine(_app, "Beutl.CefWorker");
        File.WriteAllText(worker, "#!/bin/sh\necho \"TMPDIR=$TMPDIR\"\nexit 7\n");
        File.SetUnixFileMode(worker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (string part in new[] { ".dll", ".runtimeconfig.json", ".deps.json" })
        {
            File.WriteAllText(worker + part, "");
        }
    }

    [TearDown]
    public void TearDown()
    {
        if (_root is not null && Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // A temporary folder of that many characters, which is not made: the worker's stand-in does not use it.
    private static string Folder(int length) => "/" + new string('t', length - 1);

    private async Task<string> TemporaryFolderTheWorkerGotAsync(string temporaryFolder)
    {
        using var scope = new TemporaryFolderScope(temporaryFolder);
        using var process = new HtmlWorkerProcess(() => _cef, _app);

        HtmlWorkerExitedException? error = await Assert.ThrowsAsync<HtmlWorkerExitedException>(() =>
            process.EnsureStartedAsync()
        );

        Assert.That(error!.ExitCode, Is.EqualTo(7));
        Match told = Regex.Match(error.Message, @"exited with code 7 while starting\. TMPDIR=(\S*)");
        Assert.That(told.Success, Is.True, error.Message);
        return told.Groups[1].Value;
    }

    [Test]
    public async Task The_worker_keeps_a_temporary_folder_that_Chromiums_socket_fits_in()
    {
        string folder = Folder(LongestFolderChromiumFitsIn);

        Assert.That(await TemporaryFolderTheWorkerGotAsync(folder), Is.EqualTo(folder));
    }

    [TestCase(LongestFolderChromiumFitsIn + 1)]
    [TestCase(150)]
    public async Task The_worker_gets_a_short_folder_of_the_user_where_Chromiums_socket_does_not_fit(int length)
    {
        string folder = Folder(length);

        string got = await TemporaryFolderTheWorkerGotAsync(folder);

        if (OperatingSystem.IsLinux())
        {
            Assert.That(got, Does.Match(@"^/tmp/beutl-\d+$"));
            Assert.That(
                File.GetUnixFileMode(got),
                Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                "others can open the folder"
            );
        }
        else
        {
            // Chromium makes its socket in the system's own folder on macOS, and a page opens with a long folder as it is
            // (HtmlLongTemporaryFolderCefTests), so nothing is changed there.
            Assert.That(got, Is.EqualTo(folder));
        }
    }
}
