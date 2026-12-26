using Beutl.Extensions.FFmpeg;
using Beutl.RuntimeComponents;

namespace Beutl.UnitTests.Extensions.FFmpeg;

// With a script in the place of Homebrew. It notes what it is asked for, and "install" links the latest version.
[TestFixture]
[Platform(Exclude = "Win", Reason = "The script is one for a Unix shell.")]
public sealed class HomebrewTests
{
    private string _prefix = null!;

    private string Brew => Path.Combine(_prefix, "bin", "brew");

    private string Link => Path.Combine(_prefix, "opt", "tool");

    [SetUp]
    public void SetUp()
    {
        _prefix = Directory.CreateTempSubdirectory("beutl-brew-").FullName;
        Directory.CreateDirectory(Path.Combine(_prefix, "bin"));
        Directory.CreateDirectory(Path.Combine(_prefix, "opt"));
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_prefix, recursive: true);

    [TestCase(null, "install tool")]
    [TestCase(
        "8.1.3",
        "install tool",
        Description = "An update, for which 'reinstall' would not look for a new version."
    )]
    [TestCase(
        "8.1.4",
        "install tool, reinstall tool",
        Description = "One that is damaged, which 'install' leaves as it is."
    )]
    public async Task It_installs_the_latest_version_and_reinstalls_only_that(string? installed, string expected)
    {
        if (installed is not null)
            Directory.CreateSymbolicLink(Link, $"../Cellar/tool/{installed}");
        WriteBrew(
            """
            echo "$@" >> log
            [ "$1" = install ] && rm -f opt/tool && ln -s ../Cellar/tool/8.1.4 opt/tool
            exit 0
            """
        );

        await Homebrew.InstallFormulaAsync(Brew, "tool", "/usr/bin/false", CancellationToken.None);

        Assert.That(string.Join(", ", File.ReadAllLines(Path.Combine(_prefix, "log"))), Is.EqualTo(expected));
        Assert.That(new DirectoryInfo(Link).LinkTarget, Does.EndWith("8.1.4"));
    }

    // Killed in the middle, it could leave packages half installed that other programs use.
    [Test]
    public async Task It_puts_its_files_in_order_when_it_is_canceled()
    {
        WriteBrew(
            """
            trap 'echo "in order" > log; exit 130' INT
            touch started
            while true; do sleep 0.05; done
            """
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = new CancellationTokenSource();
        Task installing = Homebrew.InstallFormulaAsync(Brew, "tool", "/usr/bin/false", cancellation.Token);
        while (!File.Exists(Path.Combine(_prefix, "started")))
            await Task.Delay(10, timeout.Token);

        await cancellation.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(() => installing);

        Assert.That(File.ReadAllLines(Path.Combine(_prefix, "log")), Is.EqualTo(new[] { "in order" }));
    }

    [Test]
    public async Task What_it_says_at_the_end_is_why_it_failed()
    {
        WriteBrew(
            """
            echo "Warning: Something else." >&2
            echo "Error: No bottle available." >&2
            exit 1
            """
        );

        RuntimeComponentException? error = await Assert.ThrowsAsync<RuntimeComponentException>(() =>
            Homebrew.InstallFormulaAsync(Brew, "tool", "/usr/bin/false", CancellationToken.None)
        );

        Assert.That(error!.Message, Is.EqualTo("Warning: Something else. Error: No bottle available."));
    }

    private void WriteBrew(string script)
    {
        File.WriteAllText(Brew, "#!/bin/sh\ncd \"$(dirname \"$0\")/..\"\n" + script + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Brew, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
