using Beutl.Api.Services;

namespace Beutl.UnitTests.Api;

// Each reload of a development build loads a fresh copy of its output, and the newest copy loads again at startup
// (b-editor/beutl#5386).
public class DevelopmentExtensionsTests
{
    private string _root = null!;
    private string _build = null!;

    [SetUp]
    public void SetUp()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"beutl-dev-ext-{Guid.NewGuid():N}");
        _root = Path.Combine(folder, "root");
        _build = Path.Combine(folder, "bin");
        Directory.CreateDirectory(Path.Combine(_build, "runtimes"));
        File.WriteAllText(Path.Combine(_build, "Probe.dll"), "1");
        File.WriteAllText(Path.Combine(_build, "runtimes", "native.so"), "n");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);

    [Test]
    public void Each_copy_is_a_new_folder_named_after_the_assembly_and_the_newest_is_the_latest()
    {
        string first = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        Thread.Sleep(5);
        File.WriteAllText(Path.Combine(_build, "Probe.dll"), "2");
        string second = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");

        LocalPackage latest = DevelopmentExtensions.GetLatest(_root).Single();
        Assert.Multiple(() =>
        {
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(Path.GetFileName(second), Is.EqualTo("Probe"), "A sideload loads <folder>/<folder name>.dll.");
            Assert.That(File.ReadAllText(Path.Combine(first, "Probe.dll")), Is.EqualTo("1"));
            Assert.That(File.Exists(Path.Combine(second, "runtimes", "native.so")), Is.True);
            Assert.That(latest.InstalledPath, Is.EqualTo(second));
            Assert.That(latest.SideLoad, Is.True);
            Assert.That(DevelopmentExtensions.IsDevelopmentBuild(_root, latest), Is.True);
        });
    }

    // A copy that failed partway is left under a name the newest-copy lookup passes over.
    [Test]
    public void A_partial_copy_is_never_the_latest()
    {
        string complete = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        string partial = Path.Combine(_root, "Probe", "99999999999999999-zzzzzzzz.partial", "Probe");
        Directory.CreateDirectory(partial);
        File.WriteAllText(Path.Combine(partial, "Probe.dll"), "broken");

        Assert.That(DevelopmentExtensions.GetLatest(_root).Single().InstalledPath, Is.EqualTo(complete));
    }

    // A failed copy that could not be deleted, as when Windows locks its files, is marked and passed over.
    [Test]
    public void A_failed_copy_left_behind_is_never_the_latest()
    {
        string good = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        string failed = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(failed)!, ".failed"), "");

        Assert.That(DevelopmentExtensions.GetLatest(_root).Single().InstalledPath, Is.EqualTo(good));
    }

    // The settings list each build with the folder it was built in (b-editor/beutl#5431).
    [Test]
    public void Each_build_is_listed_once_with_the_folder_it_was_built_in()
    {
        DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        // Copies are ordered by the millisecond they were made in.
        Thread.Sleep(5);
        string newest = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        // A copy made before the folder was recorded.
        string older = DevelopmentExtensions.CopyBuild(_root, _build, "Older");
        File.Copy(Path.Combine(_build, "Probe.dll"), Path.Combine(older, "Older.dll"));
        File.Delete(Path.Combine(Path.GetDirectoryName(older)!, ".source"));

        IReadOnlyList<DevelopmentBuild> builds = DevelopmentExtensions.List(_root);

        Assert.That(
            builds,
            Is.EqualTo(
                new[]
                {
                    new DevelopmentBuild("Older", older, null),
                    new DevelopmentBuild("Probe", newest, Path.GetFullPath(_build)),
                }
            )
        );
    }

    // Removing a build deletes every copy, so that it no longer loads at startup.
    [Test]
    public void Removing_a_build_deletes_all_its_copies()
    {
        DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        string other = DevelopmentExtensions.CopyBuild(_root, _build, "Other");
        File.Copy(Path.Combine(_build, "Probe.dll"), Path.Combine(other, "Other.dll"));

        DevelopmentExtensions.DeleteAll(_root, "Probe");

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(Path.Combine(_root, "Probe")), Is.False);
            Assert.That(DevelopmentExtensions.List(_root).Select(build => build.Name), Is.EqualTo(new[] { "Other" }));
        });
    }

    [Test]
    public void Older_copies_go_and_those_kept_stay()
    {
        string first = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        string second = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");
        string third = DevelopmentExtensions.CopyBuild(_root, _build, "Probe");

        DevelopmentExtensions.DeleteCopiesExcept(_root, "Probe", [second, third]);

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(first), Is.False);
            Assert.That(Directory.Exists(second), Is.True);
            Assert.That(Directory.Exists(third), Is.True);
        });
    }
}
