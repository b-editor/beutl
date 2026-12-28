using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.UnitTests.Core.RuntimeComponents;

// What a host installs by itself, what it remembers until the next start, and what it cleans up.
[TestFixture]
public sealed class RuntimeComponentManagerTests
{
    private string _home = null!;
    private CancellationTokenSource _timeout = null!;

    [SetUp]
    public void SetUp()
    {
        _home = Directory.CreateTempSubdirectory("beutl-manager-").FullName;
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    }

    [TearDown]
    public void TearDown()
    {
        _timeout.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Test]
    public async Task The_start_installs_what_is_to_be_there_from_the_start()
    {
        FakeComponent always = Component("always", RuntimeComponentAutoInstall.AtStartup);
        FakeComponent needed = Component("needed", RuntimeComponentAutoInstall.WhenNeeded);
        FakeComponent never = Component("never", RuntimeComponentAutoInstall.Never);
        using RuntimeComponentManager manager = Manager();
        foreach (FakeComponent component in new[] { always, needed, never })
            manager.Register(component);

        manager.Start();
        await WaitUntilAsync(() => always.IsInstalled);
        FakeComponent late = Component("late", RuntimeComponentAutoInstall.AtStartup);
        manager.Register(late, owner: "an extension");
        await WaitUntilAsync(() => late.IsInstalled);

        Assert.That((needed.Installations, never.Installations), Is.EqualTo((0, 0)));
    }

    [Test]
    public async Task The_start_leaves_what_is_there_as_it_is_and_says_nothing()
    {
        FakeComponent component = Component("always", RuntimeComponentAutoInstall.AtStartup);
        component.Put();
        var looking = new TaskCompletionSource();
        component.Looking = looking.Task;
        using RuntimeComponentManager manager = Manager();
        manager.Register(component);
        int installed = 0;
        manager.Installed += _ => installed++;

        manager.Start();
        looking.SetResult();
        await Task.Delay(100, _timeout.Token);

        Assert.That((component.Installations, installed), Is.EqualTo((0, 0)));
    }

    [Test]
    public async Task What_the_user_uninstalled_does_not_come_back_at_the_next_start()
    {
        FakeComponent component = Component("always", RuntimeComponentAutoInstall.AtStartup);
        component.Put();
        using (RuntimeComponentManager manager = Manager())
        {
            await manager.Register(component).UninstallAsync(_timeout.Token);
        }

        using (RuntimeComponentManager next = Manager())
        {
            RuntimeComponentInstaller installer = next.Register(component);
            next.Start();
            await Task.Delay(100, _timeout.Token);
            Assert.That((await installer.EnsureInstalledAsync(_timeout.Token)).Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Declined));
            Assert.That(component.Installations, Is.Zero);

            await installer.InstallAsync(reinstall: false, _timeout.Token);
            Assert.That(component.IsInstalled, Is.True);
        }

        Directory.Delete(component.Directory, recursive: true);
        using RuntimeComponentManager last = Manager();
        last.Register(component);
        last.Start();
        await WaitUntilAsync(() => component.IsInstalled);
    }

    [Test]
    public void Two_components_cannot_have_the_same_id()
    {
        using RuntimeComponentManager manager = Manager();
        manager.Register(Component("same"));

        Assert.Throws<InvalidOperationException>(() => manager.Register(Component("same")));
        Assert.That(manager.Installers, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task What_is_no_longer_registered_is_no_longer_installed()
    {
        bool isCanceled = false;
        FakeComponent component = Component("fake");
        component.Installing = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                isCanceled = true;
            }
        };
        using RuntimeComponentManager manager = Manager();
        RuntimeComponentInstaller installer = manager.Register(component);
        int changes = 0;
        manager.InstallersChanged += () => changes++;
        installer.Start();
        await WaitUntilAsync(() => component.Installations > 0);

        manager.Unregister(component);

        Assert.That((isCanceled, changes, manager.Find("fake")), Is.EqualTo((true, 1, (RuntimeComponentInstaller?)null)));
        manager.Register(component);
    }

    [Test]
    public async Task The_end_of_the_host_stops_a_download_and_leaves_nothing_of_it()
    {
        FakeComponent component = Component("fake");
        component.Installing = async (context, token) =>
        {
            string work = context.CreateWorkDirectory(Path.Combine(_home, "software"));
            await context.DownloadAsync(new RuntimeComponentDownload("https://example.com/file"), Path.Combine(work, "file"), token);
        };
        var server = new FakeServer(_ => FakeServer.Ok(new HeldStream(new byte[100], new TaskCompletionSource().Task)));
        RuntimeComponentManager manager = Manager(server);
        RuntimeComponentInstaller installer = manager.Register(component);
        installer.Start();
        await WaitUntilAsync(() => server.Requests.Length > 0);

        manager.Dispose();

        Assert.That(Directory.GetDirectories(Path.Combine(_home, "software")), Is.Empty);
        Assert.That(installer.Status, Is.EqualTo(RuntimeComponentStatus.Idle), "The end of the host is no failure.");
    }

    [Test]
    public void What_the_extensions_installed_is_remembered_until_it_is_removed()
    {
        var first = new RuntimeComponentRecord("a", "A", "Package.A", "/a");
        var second = new RuntimeComponentRecord("b", "B", "Package.B", "/b");
        using (RuntimeComponentManager manager = Manager())
        {
            manager.Records.Remember(first with { Name = "Old name" });
            manager.Records.Remember(first);
            manager.Records.Remember(second);
        }

        using RuntimeComponentManager next = Manager();
        Assert.That(next.Records.GetInstalled(), Is.EquivalentTo(new[] { first, second }));
        next.Records.Forget("a");
        Assert.That(next.Records.GetInstalled(), Is.EqualTo(new[] { second }));
    }

    [Test]
    public void A_damaged_record_is_read_as_an_empty_one()
    {
        File.WriteAllText(Path.Combine(_home, "runtime-components.json"), "{ \"Removed\": 5 }");
        using RuntimeComponentManager manager = Manager();

        Assert.That(manager.Records.IsRemoved("a"), Is.False);
        manager.Records.SetRemoved("a", true);
        Assert.That(manager.Records.IsRemoved("a"), Is.True);
    }

    [Test]
    public void Versions_that_nothing_has_used_for_two_weeks_are_deleted()
    {
        const string marker = "marker.json";
        string parent = Path.Combine(_home, "software");
        string current = CreateVersion("2.0", TimeSpan.FromDays(100));
        string inUse = CreateVersion("1.9", TimeSpan.FromDays(100));
        string unused = CreateVersion("1.0", TimeSpan.FromDays(15));
        string recent = CreateVersion("1.8", TimeSpan.FromDays(13));
        string crashed = Directory.CreateDirectory(Path.Combine(parent, ".install-12345678")).FullName;
        Directory.SetLastWriteTimeUtc(crashed, DateTime.UtcNow.AddDays(-2));
        string running = Directory.CreateDirectory(Path.Combine(parent, ".install-87654321")).FullName;
        RuntimeComponentFiles.MarkUsed(Path.Combine(inUse, marker));

        RuntimeComponentFiles.DeleteUnusedVersions(parent, current, marker, NullLogger.Instance);

        Assert.That(Directory.GetDirectories(parent), Is.EquivalentTo(new[] { current, inUse, recent, running }));
        Assert.That(Directory.Exists(unused), Is.False);

        string CreateVersion(string name, TimeSpan age)
        {
            string directory = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
            string file = Path.Combine(directory, marker);
            File.WriteAllText(file, "{}");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow - age);
            return directory;
        }
    }

    [Test]
    public async Task What_could_not_be_deleted_goes_after_the_next_start()
    {
        string removed = Directory.CreateDirectory(Path.Combine(_home, ".removed-12345678")).FullName;
        File.WriteAllText(Path.Combine(removed, "library.dll"), "It was loaded then.");
        string running = Directory.CreateDirectory(Path.Combine(_home, ".install-12345678")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(_home, ".git")).FullName;
        using RuntimeComponentManager manager = Manager();

        await manager.CleanUpAsync(_timeout.Token);

        Assert.That(Directory.Exists(removed), Is.False);
        Assert.That((Directory.Exists(running), Directory.Exists(other)), Is.EqualTo((true, true)));
    }

    [Test]
    public async Task What_an_extension_left_in_its_own_folder_goes_too()
    {
        string extension = Path.Combine(_home, "extensions", "Vendor.WaveTools");
        string removed = Directory.CreateDirectory(Path.Combine(extension, ".removed-12345678")).FullName;
        File.WriteAllText(Path.Combine(removed, "library.dll"), "It was loaded then.");
        string installed = Directory.CreateDirectory(Path.Combine(extension, "wavetool")).FullName;
        using RuntimeComponentManager manager = Manager();

        await manager.CleanUpAsync(_timeout.Token);

        Assert.That(Directory.GetDirectories(extension), Is.EquivalentTo(new[] { installed }));
    }

    [Test]
    public async Task Extension_folders_that_cannot_be_listed_do_not_stop_the_cleanup()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Ignore("Needs a folder that this user cannot read.");
            return;
        }

        string extensions = Directory.CreateDirectory(Path.Combine(_home, "extensions")).FullName;
        UnixFileMode mode = File.GetUnixFileMode(extensions);
        var component = new FakeComponent(Path.Combine(_home, "software"));
        using RuntimeComponentManager manager = Manager();
        manager.Register(component);

        File.SetUnixFileMode(extensions, UnixFileMode.None);
        try
        {
            await manager.CleanUpAsync(_timeout.Token);
        }
        finally
        {
            File.SetUnixFileMode(extensions, mode);
        }

        Assert.That(component.CleanUps, Is.EqualTo(1));
    }

    [Test]
    public async Task A_folder_in_use_is_left_whole()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("Only Windows keeps a folder from being removed while one of its files is open.");
        string directory = Directory.CreateDirectory(Path.Combine(_home, "software", "tool")).FullName;
        string file = Path.Combine(directory, "file.txt");
        File.WriteAllText(file, "x");
        using FileStream use = File.OpenRead(file);

        var failure = await Assert.ThrowsAsync<RuntimeComponentException>(() => RuntimeComponentFiles.DeleteDirectoryAsync(directory, _timeout.Token));

        Assert.That(failure!.Kind, Is.EqualTo(RuntimeComponentFailureKind.InUse));
        Assert.That(File.Exists(file), Is.True);
    }

    private FakeComponent Component(string id, RuntimeComponentAutoInstall when = RuntimeComponentAutoInstall.WhenNeeded)
        => new(Path.Combine(_home, id), id) { When = when };

    private RuntimeComponentManager Manager(FakeServer? server = null)
        => new(_home, () => server ?? new FakeServer(_ => throw new AssertionException("Nothing is to be downloaded.")));

    private async Task WaitUntilAsync(Func<bool> condition)
    {
        while (!condition())
            await Task.Delay(5, _timeout.Token);
    }
}
