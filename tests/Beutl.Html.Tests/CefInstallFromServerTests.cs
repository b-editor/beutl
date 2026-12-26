using Beutl.RuntimeComponents;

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
        if (CefPin.CurrentDistribution is not { } distribution)
        {
            Assert.Ignore("CEF is not offered for this operating system and processor.");
            return;
        }

        string home = Environment.GetEnvironmentVariable("BEUTL_CEF_INSTALL_HOME") is { Length: > 0 } kept
            ? kept
            : Path.Combine(Path.GetTempPath(), "bt-cef-real-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(home);
        var component = new CefComponent(home, distribution);
        Assert.That(component.IsInstalled, Is.False, "the folder already holds the build");
        using var manager = new RuntimeComponentManager(home, static () => new SocketsHttpHandler());
        RuntimeComponentInstaller installer = manager.Register(component);

        var stages = new List<RuntimeComponentInstallStage>();
        RuntimeComponentProgress last = default;
        installer.StatusChanged += status =>
        {
            if (status.State != RuntimeComponentState.Installing)
            {
                return;
            }

            if (stages.Count == 0 || stages[^1] != status.Progress.Stage)
            {
                stages.Add(status.Progress.Stage);
            }

            if (status.Progress.Stage == RuntimeComponentInstallStage.Downloading)
            {
                last = status.Progress;
            }
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        RuntimeComponentResult result = await installer.InstallAsync(reinstall: false, CancellationToken.None);
        string root = component.InstallDirectory;
        TestContext.Out.WriteLine($"Installed {CefPin.Version} in {clock.Elapsed.TotalSeconds:0.0} s: {root}");

        Assert.That(result.IsInstalled, Is.True, result.Failure?.Message);
        Assert.That(CefLayout.IsComplete(root), Is.True, "the install is missing parts of CEF");
        Assert.That(component.IsInstalled, Is.True);
        Assert.That(
            stages,
            Does.Contain(RuntimeComponentInstallStage.Downloading).And.Contain(RuntimeComponentInstallStage.Extracting)
        );
        Assert.That(
            last.BytesDone,
            Is.EqualTo(last.BytesTotal).And.GreaterThan(0),
            "the download did not report its end"
        );
        Assert.That(File.Exists(Path.Combine(root, "LICENSE.txt")), Is.True, "CEF's license was not kept");

        // A second call finds the build and downloads nothing.
        stages.Clear();
        Assert.That((await installer.InstallAsync(reinstall: false, CancellationToken.None)).IsInstalled, Is.True);
        Assert.That(stages, Is.Empty, "the build was installed again");
    }
}
