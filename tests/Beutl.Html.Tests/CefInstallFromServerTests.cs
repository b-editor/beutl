namespace Beutl.Html.Tests;

/// <summary>
/// Installs the pinned CEF build from the real server, the way the application does on first use. It is about 100 MB, so it
/// runs only when asked for: <c>dotnet test --filter FullyQualifiedName~CefInstallFromServerTests</c>. Set
/// BEUTL_CEF_INSTALL_HOME to a folder to keep the install, and point BEUTL_CEF_DIR at the folder the test prints to draw real
/// pages with it afterwards.
/// </summary>
[TestFixture]
[Explicit("Downloads the pinned CEF build, about 100 MB, from the real build server.")]
public class CefInstallFromServerTests
{
    [Test]
    public async Task The_pinned_build_is_downloaded_checked_unpacked_and_found_afterwards()
    {
        if (!CefInstaller.IsSupported)
        {
            Assert.Ignore("CEF is not offered for this operating system and processor.");
        }

        string home = Environment.GetEnvironmentVariable("BEUTL_CEF_INSTALL_HOME") is { Length: > 0 } kept
            ? kept
            : Path.Combine(Path.GetTempPath(), "bt-cef-real-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(home);
        var installer = new CefInstaller(
            home,
            CefPin.CurrentDistribution!,
            static () => new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            CefInstaller.ExtractWithTarAsync);
        Assert.That(installer.IsInstalled, Is.False, "the folder already holds the build");

        var stages = new List<CefInstallStage>();
        long lastDone = 0;
        long total = 0;
        var progress = new SynchronousProgress(p =>
        {
            if (stages.Count == 0 || stages[^1] != p.Stage)
            {
                stages.Add(p.Stage);
            }

            if (p.Stage == CefInstallStage.Downloading)
            {
                lastDone = p.BytesDone;
                total = p.BytesTotal;
            }
        });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        string root = await installer.InstallAsync(progress);
        TestContext.Out.WriteLine($"Installed {CefPin.Version} in {clock.Elapsed.TotalSeconds:0.0} s: {root}");

        Assert.That(root, Is.EqualTo(installer.InstallDirectory));
        Assert.That(CefLayout.IsComplete(root), Is.True, "the install is missing parts of CEF");
        Assert.That(installer.IsInstalled, Is.True);
        Assert.That(stages, Does.Contain(CefInstallStage.Downloading).And.Contain(CefInstallStage.Extracting));
        Assert.That(lastDone, Is.EqualTo(total).And.GreaterThan(0), "the download did not report its end");
        Assert.That(File.Exists(Path.Combine(root, "LICENSE.txt")), Is.True, "CEF's license was not kept");

        // A second call finds the build and downloads nothing.
        var again = new List<CefInstallProgress>();
        Assert.That(await installer.InstallAsync(new SynchronousProgress(again.Add)), Is.EqualTo(root));
        Assert.That(again, Is.Empty, "the build was installed again");
    }

    // Progress<T> posts to the thread pool; the test reads what was reported when the call returns.
    private sealed class SynchronousProgress(Action<CefInstallProgress> report) : IProgress<CefInstallProgress>
    {
        public void Report(CefInstallProgress value) => report(value);
    }
}
