using Beutl.RuntimeComponents;
using Beutl.UnitTests.Core.RuntimeComponents;

namespace Beutl.Html.Tests;

// What is CEF's own of its installation: which build it is, how its archive is arranged, and that it stays whole while a worker runs
// from it. The download, the check and the move are those of every component.
[TestFixture]
[NonParallelizable]
public sealed class CefComponentTests
{
    private readonly List<RuntimeComponentManager> _managers = [];
    private FakeCefBuild _build = null!;
    private CancellationTokenSource _timeout = null!;
    private string? _overridden;
    private string _home = null!;

    [SetUp]
    public void SetUp()
    {
        _home = Path.Combine(Path.GetTempPath(), "bt-cef-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_home);
        _build = new FakeCefBuild();
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // A developer's own CEF would be used in place of the installed one.
        _overridden = Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable);
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, null);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, _overridden);
        foreach (RuntimeComponentManager manager in _managers)
            manager.Dispose();
        _managers.Clear();
        _timeout.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Test]
    public async Task A_missing_build_is_downloaded_checked_unpacked_and_put_in_one_folder()
    {
        CefComponent component = Component();
        Assert.That(component.IsInstalled, Is.False);

        RuntimeComponentResult result = await InstallAsync(component);

        string root = component.InstallDirectory;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsInstalled, Is.True);
            Assert.That(root, Is.EqualTo(Path.Combine(_home, "cef", CefPin.Version + "-test")));
            Assert.That(component.IsInstalled, Is.True);
            Assert.That(File.Exists(Path.Combine(root, "LICENSE.txt")), Is.True);
            Assert.That(
                Directory.GetDirectories(Path.Combine(_home, "cef")),
                Is.EqualTo(new[] { root }),
                "Nothing else remains."
            );
            Assert.That(
                await component.FindInstalledAsync(_timeout.Token),
                Is.EqualTo(new RuntimeComponentInfo(CefPin.Version.Split('+')[0], root))
            );
        }

        if (!OperatingSystem.IsMacOS())
        {
            // CEF looks for these beside its library.
            string release = CefLayout.ReleaseDirectory(root);
            Assert.That(File.Exists(Path.Combine(release, "icudtl.dat")), Is.True);
            Assert.That(File.Exists(Path.Combine(release, "resources.pak")), Is.True);
            Assert.That(File.Exists(Path.Combine(release, "locales", "en-US.pak")), Is.True);
            Assert.That(Directory.Exists(Path.Combine(root, "Resources")), Is.False);
        }
    }

    [Test]
    public async Task An_archive_without_the_renderers_files_is_not_installed()
    {
        _build = new FakeCefBuild(isComplete: false);
        CefComponent component = Component();

        RuntimeComponentResult result = await InstallAsync(component);

        Assert.That(result.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
        Assert.That(component.IsInstalled, Is.False);
        Assert.That(Directory.GetDirectories(Path.Combine(_home, "cef")), Is.Empty);
    }

    [Test]
    public async Task A_build_that_another_caller_finished_meanwhile_is_used_and_left_alone()
    {
        // The late one starts first and waits for its download while the other installs the same build in full. A worker may be running
        // from that folder by then, so the late one must not put its own in its place.
        var release = new TaskCompletionSource();
        var server = new FakeServer(_ => FakeServer.Ok(new HeldStream(_build.Archive, release.Task)));
        CefComponent component = Component();
        Task<RuntimeComponentResult> late = InstallAsync(Component(), server);
        while (server.Requests.Length == 0)
            await Task.Delay(5, _timeout.Token);

        await InstallAsync(component);
        string inUse = Path.Combine(component.InstallDirectory, "in-use.txt");
        File.WriteAllText(inUse, "a worker has this open");
        release.SetResult();

        Assert.That((await late).IsInstalled, Is.True);
        Assert.That(File.Exists(inUse), Is.True, "The installation that was there was replaced.");
        Assert.That(
            Directory.GetDirectories(Path.Combine(_home, "cef")),
            Is.EqualTo(new[] { component.InstallDirectory })
        );
    }

    [Test]
    public async Task Builds_for_two_platforms_in_one_home_are_kept_apart()
    {
        CefComponent first = Component();
        await InstallAsync(first);
        _build = new FakeCefBuild(platform: "other");
        CefComponent second = Component();

        Assert.That(second.IsInstalled, Is.False, "A build for another platform was taken for this one.");
        await InstallAsync(second);

        Assert.That(second.InstallDirectory, Is.Not.EqualTo(first.InstallDirectory));
        Assert.That((first.IsInstalled, second.IsInstalled), Is.EqualTo((true, true)));
    }

    [Test]
    public async Task A_folder_that_holds_another_platforms_build_is_replaced_not_used()
    {
        // As when the home is copied from another machine: the folder is complete, and its marker says what it is.
        _build = new FakeCefBuild(platform: "other");
        CefComponent other = Component();
        await InstallAsync(other);
        _build = new FakeCefBuild();
        CefComponent component = Component();
        Directory.Move(other.InstallDirectory, component.InstallDirectory);
        Assert.That(CefLayout.IsComplete(component.InstallDirectory), Is.True);
        Assert.That(component.IsInstalled, Is.False);

        await InstallAsync(component);

        Assert.That(component.IsInstalled, Is.True);
        Assert.That(
            File.ReadAllText(Path.Combine(component.InstallDirectory, CefComponent.MarkerName)),
            Does.Contain("\"platform\":\"test\"")
        );
    }

    [Test]
    public async Task No_worker_runs_while_the_files_are_put_in_place_or_removed()
    {
        bool isStopped = false;
        List<(bool Before, bool After)> seen = [];
        CefComponent component = null!;
        component = new CefComponent(_home, _build.Distribution, async (action, _) =>
        {
            bool before = component.IsInstalled;
            isStopped = true;
            await action();
            isStopped = false;
            seen.Add((before, component.IsInstalled));
        });
        RuntimeComponentInstaller installer = Installer(component);

        await installer.InstallAsync(reinstall: false, _timeout.Token);
        await installer.InstallAsync(reinstall: true, _timeout.Token);
        await installer.UninstallAsync(_timeout.Token);

        Assert.That(seen, Is.EqualTo(new[] { (false, true), (true, true), (true, false) }));
        Assert.That(isStopped, Is.False);
        Assert.That(Directory.Exists(Path.Combine(_home, "cef")), Is.False);
    }

    [Test]
    public async Task The_builds_that_earlier_versions_left_go_once_nothing_uses_them()
    {
        string unused = CreateEarlierBuild("120.0.0-test", TimeSpan.FromDays(30));
        string used = CreateEarlierBuild("140.0.0-test", TimeSpan.FromDays(3));
        CefComponent component = Component();

        await component.CleanUpAsync(_timeout.Token);

        Assert.That((Directory.Exists(unused), Directory.Exists(used)), Is.EqualTo((false, true)));

        string CreateEarlierBuild(string name, TimeSpan age)
        {
            string directory = Directory.CreateDirectory(Path.Combine(_home, "cef", name)).FullName;
            string marker = Path.Combine(directory, CefComponent.MarkerName);
            File.WriteAllText(marker, "{}");
            File.SetLastWriteTimeUtc(marker, DateTime.UtcNow - age);
            return directory;
        }
    }

    [Test]
    public void A_machine_that_CEF_is_not_built_for_is_told_so()
    {
        var component = new CefComponent(_home, distribution: null);

        Assert.That(component.FindObstacle()?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Unsupported));
        Assert.That(component.IsInstalled, Is.False);
    }

    [Test]
    public async Task The_override_folder_is_used_instead_of_the_installed_build()
    {
        CefComponent component = Component();
        await InstallAsync(component);
        string root = component.InstallDirectory;

        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, root);
        Assert.That(CefInstallation.FindInstalledRoot(), Is.EqualTo(root));
        Assert.That(
            await component.FindInstalledAsync(_timeout.Token),
            Is.EqualTo(new RuntimeComponentInfo(null, root, RuntimeComponentOrigin.External) { CanInstall = false })
        );
        Assert.That(component.FindObstacle(), Is.Null);

        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, _home);
        Assert.That(CefInstallation.FindInstalledRoot(), Is.Null, "A folder that is not a CEF build is not used.");
        Assert.That(component.FindObstacle()?.Message, Does.Contain(CefInstallation.OverrideVariable));
    }

    private CefComponent Component() => new(_home, _build.Distribution);

    private Task<RuntimeComponentResult> InstallAsync(CefComponent component, FakeServer? server = null) =>
        Installer(component, server).EnsureInstalledAsync(_timeout.Token);

    private RuntimeComponentInstaller Installer(CefComponent component, FakeServer? server = null)
    {
        byte[] archive = _build.Archive;
        var manager = new RuntimeComponentManager(_home, () => server ?? new FakeServer(_ => FakeServer.Ok(archive)));
        _managers.Add(manager);
        return manager.Register(component);
    }
}
