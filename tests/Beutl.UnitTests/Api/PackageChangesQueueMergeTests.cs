using System.Diagnostics;
using Beutl.Api.Services;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.UnitTests.Api;

// What two Beutl instances on one home, and the package tools that run beside them, need of packageChanges.json
// (#5235): each has a queue on the file, and a change is made to the file as it is now, so none loses the changes
// another queued.
[TestFixture]
public sealed class PackageChangesQueueMergeTests
{
    private static readonly PackageIdentity s_first = new("Queued.First", NuGetVersion.Parse("1.0.0"));
    private static readonly PackageIdentity s_second = new("Queued.Second", NuGetVersion.Parse("2.0.0"));
    private static readonly PackageIdentity s_third = new("Queued.Third", NuGetVersion.Parse("3.0.0"));
    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, "packageChanges.json");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("package-changes-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void Changes_queued_in_two_queues_on_one_file_are_both_kept()
    {
        PackageChangesQueue a = Open();
        PackageChangesQueue b = Open();

        a.InstallQueue(s_first);
        b.UninstallQueue(s_second);

        PackageChangesQueue saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved.GetInstalls(), Is.EqualTo(new[] { s_first }), "the change A queued");
            Assert.That(saved.GetUninstalls(), Is.EqualTo(new[] { s_second }), "the change B queued");
        });
    }

    [Test]
    public void A_queue_does_not_take_the_changes_the_other_queued()
    {
        PackageChangesQueue a = Open();
        PackageChangesQueue b = Open();
        var states = new List<PackageChangesQueue.EventType>();
        using IDisposable subscription = b.GetObservable(s_first.Id).Subscribe(states.Add);

        a.InstallQueue(s_first);
        b.UninstallQueue(s_second);

        Assert.Multiple(() =>
        {
            Assert.That(b.GetInstalls(), Is.Empty);
            Assert.That(
                states,
                Is.EqualTo(new[] { PackageChangesQueue.EventType.None }),
                "only the state on subscribing"
            );
            // What the hand-off to the package tools runs is the file's.
            Assert.That(b.GetProfileChanges().Installs, Is.EqualTo(new[] { s_first }));
        });
    }

    [Test]
    public void When_two_queues_queue_one_package_the_later_one_wins()
    {
        PackageChangesQueue a = Open();
        PackageChangesQueue b = Open();

        a.InstallQueue(s_first);
        b.UninstallQueue(s_first);
        // The earlier queue still holds its install, and must not write it back with another change.
        a.InstallQueue(s_second);

        PackageChangesQueue saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved.GetInstalls(), Is.EqualTo(new[] { s_second }));
            Assert.That(saved.GetUninstalls(), Is.EqualTo(new[] { s_first }));
        });
    }

    // A cancel is of a package id: it also removes the change the other instance queued for it, in any version.
    [Test]
    public void A_cancel_removes_every_change_of_the_package_the_file_has()
    {
        var older = new PackageIdentity(s_first.Id, NuGetVersion.Parse("0.9.0"));
        PackageChangesQueue a = Open();
        PackageChangesQueue b = Open();
        a.InstallQueue(older);
        a.InstallQueue(s_second);
        b.InstallQueue(s_first);
        var states = new List<PackageChangesQueue.EventType>();
        using IDisposable subscription = b.GetObservable(s_first.Id).Subscribe(states.Add);

        b.Cancel(s_first.Id.ToUpperInvariant());

        Assert.Multiple(() =>
        {
            Assert.That(Open().GetInstalls(), Is.EqualTo(new[] { s_second }));
            Assert.That(
                states,
                Is.EqualTo(new[] { PackageChangesQueue.EventType.Install, PackageChangesQueue.EventType.None })
            );
        });
    }

    [Test]
    public void A_cancel_reaches_a_change_only_the_other_queued()
    {
        PackageChangesQueue a = Open();
        PackageChangesQueue b = Open();
        a.InstallQueue(s_first);
        a.UninstallQueue(s_second);
        var states = new List<PackageChangesQueue.EventType>();
        using IDisposable subscription = b.GetObservable(s_first.Id).Subscribe(states.Add);

        b.Cancel(s_first.Id);

        PackageChangesQueue saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved.GetInstalls(), Is.Empty);
            Assert.That(saved.GetUninstalls(), Is.EqualTo(new[] { s_second }));
            Assert.That(
                states,
                Is.EqualTo(new[] { PackageChangesQueue.EventType.None }),
                "nothing changed in this queue"
            );
            Assert.That(b.GetUnsavedArguments(), Is.Empty);
        });
    }

    // The package tools remove a change once they ran it, while a Beutl instance that is still open queues others.
    [Test]
    public void Removing_a_change_that_ran_keeps_the_changes_the_other_queued()
    {
        Open().InstallQueue(s_first);
        PackageChangesQueue beutl = Open();
        PackageChangesQueue tools = Open();

        beutl.InstallQueue(s_second);
        beutl.UninstallQueue(s_third);
        tools.Remove(s_first, PackageChangesQueue.EventType.Install);

        PackageChangesQueue saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved.GetInstalls(), Is.EqualTo(new[] { s_second }));
            Assert.That(saved.GetUninstalls(), Is.EqualTo(new[] { s_third }));
        });
    }

    // Such as a change that reached the package tools on their command line and that another instance queued too.
    [Test]
    public void Removing_a_change_that_ran_reaches_one_only_the_other_queued()
    {
        PackageChangesQueue beutl = Open();
        PackageChangesQueue tools = Open();
        beutl.InstallQueue(new PackageIdentity(s_first.Id, null));
        beutl.UninstallQueue(s_second);

        tools.Remove(s_first, PackageChangesQueue.EventType.Install);
        tools.Remove(s_second, PackageChangesQueue.EventType.Install);

        PackageChangesQueue saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved.GetInstalls(), Is.Empty, "an entry without a version matches any");
            Assert.That(saved.GetUninstalls(), Is.EqualTo(new[] { s_second }), "the uninstall is another change");
        });
    }

    [Test]
    public void A_cancel_or_a_removal_that_changes_nothing_writes_nothing()
    {
        PackageChangesQueue queue = Open();

        queue.Cancel(s_first.Id);
        queue.Remove(s_first, PackageChangesQueue.EventType.Install);
        bool created = File.Exists(FilePath);
        queue.InstallQueue(s_second);
        DateTime written = File.GetLastWriteTimeUtc(FilePath);
        byte[] before = File.ReadAllBytes(FilePath);
        queue.Cancel(s_first.Id);
        queue.Remove(s_first, PackageChangesQueue.EventType.Install);
        queue.Remove(s_second, PackageChangesQueue.EventType.Uninstall);

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.False);
            Assert.That(File.ReadAllBytes(FilePath), Is.EqualTo(before));
            Assert.That(File.GetLastWriteTimeUtc(FilePath), Is.EqualTo(written));
        });
    }

    [TestCase(null, TestName = "{m}(missing)")]
    [TestCase("not json", TestName = "{m}(not JSON)")]
    [TestCase("""{"Installs":["Queued.Install/1.0.0"],"Uninstalls":[]}""", TestName = "{m}(an old file)")]
    [TestCase(
        """{"Installs":[{"Name":"Queued.Install","Version":"not a version"}],"Uninstalls":[]}""",
        TestName = "{m}(a version that cannot be read)"
    )]
    [TestCase("null", TestName = "{m}(null)")]
    public void A_file_that_cannot_be_read_is_replaced_by_the_changes_the_queue_holds(string? text)
    {
        PackageChangesQueue queue = Open();
        queue.InstallQueue(s_first);
        if (text is null)
            File.Delete(FilePath);
        else
            File.WriteAllText(FilePath, text);

        queue.UninstallQueue(s_second);

        PackageChangesQueue saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved.GetInstalls(), Is.EqualTo(new[] { s_first }));
            Assert.That(saved.GetUninstalls(), Is.EqualTo(new[] { s_second }));
            Assert.That(queue.GetUnsavedArguments(), Is.Empty);
        });
    }

    // After a save that failed the file lacks more than the next change, and the command line gives the changes
    // only while the last save failed. So the save after a failed one writes all the queue holds.
    [Test]
    public void The_save_after_one_that_failed_writes_all_the_queue_holds()
    {
        PackageChangesQueue queue = Open();
        queue.InstallQueue(s_first);
        // A folder in the file's place makes the save fail.
        File.Delete(FilePath);
        Directory.CreateDirectory(FilePath);
        queue.InstallQueue(s_second);
        string[] unsaved = [.. queue.GetUnsavedArguments()];
        Directory.Delete(FilePath);
        Open().InstallQueue(new PackageIdentity("Queued.Other", null));

        queue.UninstallQueue(s_third);

        PackageChangesQueue saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(unsaved, Is.EquivalentTo(new[] { "--installs", "Queued.First/1.0.0", "Queued.Second/2.0.0" }));
            Assert.That(saved.GetInstalls(), Is.EquivalentTo(new[] { s_first, s_second }));
            Assert.That(saved.GetUninstalls(), Is.EqualTo(new[] { s_third }));
            Assert.That(queue.GetUnsavedArguments(), Is.Empty);
        });
    }

    // The other queue may be in the middle of its save. The file is read only once the lock is taken, or the save
    // would change the content from before the other's write.
    [Test]
    public void A_save_that_waited_for_the_lock_keeps_what_was_written_meanwhile()
    {
        PackageChangesQueue a = Open();
        PackageChangesQueue b = Open();
        a.InstallQueue(s_first);
        byte[] written = File.ReadAllBytes(FilePath);
        // Back to what both read, so that A's save falls into the time B waits.
        File.Delete(FilePath);
        Task save;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            save = Task.Run(() => b.UninstallQueue(s_second));
            // Long enough for the save to reach the lock, and well within the time it waits for it.
            Thread.Sleep(100);
            File.WriteAllBytes(FilePath, written);
        }

        save.Wait();

        PackageChangesQueue saved = Open();
        Assert.Multiple(() =>
        {
            Assert.That(saved.GetInstalls(), Is.EqualTo(new[] { s_first }), "written while B waited");
            Assert.That(saved.GetUninstalls(), Is.EqualTo(new[] { s_second }), "the change B queued");
        });
    }

    // A change can be queued on the UI thread, so it waits for the lock only so long.
    [Test]
    public void A_save_goes_on_without_the_lock_when_another_holds_it_for_too_long()
    {
        PackageChangesQueue queue = Open();
        TimeSpan waited;
        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            long started = Stopwatch.GetTimestamp();
            queue.InstallQueue(s_first);
            waited = Stopwatch.GetElapsedTime(started);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Open().GetInstalls(), Is.EqualTo(new[] { s_first }));
            Assert.That(queue.GetUnsavedArguments(), Is.Empty);
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(500)), "it waits for the lock first");
            Assert.That(waited, Is.LessThan(TimeSpan.FromSeconds(10)), "but not for as long as the lock is held");
        });
    }

    [Test]
    public void A_save_goes_on_without_the_lock_when_the_lock_file_cannot_be_created()
    {
        PackageChangesQueue queue = Open();
        // A directory in the way keeps the lock file from being opened, as a folder that cannot be written does.
        Directory.CreateDirectory(FilePath + ".lock");

        queue.InstallQueue(s_first);

        Assert.Multiple(() =>
        {
            Assert.That(Open().GetInstalls(), Is.EqualTo(new[] { s_first }));
            Assert.That(queue.GetUnsavedArguments(), Is.Empty);
        });
    }

    // With no other writer the file holds what the queue does, and a change of it must give the bytes that writing
    // the queue's own changes gives, in their order too. The second queue finds no file at each save, so it writes
    // its changes whole. A change that was removed leaves a gap in the queue's set that the next one takes, so the
    // order is not the one the changes were queued in.
    [Test]
    public void With_no_other_writer_a_save_writes_the_bytes_of_the_queues_own_changes()
    {
        string wholePath = Path.Combine(_directory, "whole", "packageChanges.json");
        Directory.CreateDirectory(Path.GetDirectoryName(wholePath)!);
        var merged = new PackageChangesQueue(FilePath);
        var whole = new PackageChangesQueue(wholePath);
        var latest = new PackageIdentity("Queued.Latest", null);
        Action<PackageChangesQueue>[] edits =
        [
            queue => queue.InstallQueue(s_first),
            queue => queue.InstallQueue(s_second),
            queue => queue.InstallQueue(s_third),
            queue => queue.InstallQueue(s_second),
            queue => queue.UninstallQueue(s_first),
            queue => queue.InstallQueue(latest),
            queue => queue.UninstallQueue(s_third),
            queue =>
                queue.Remove(
                    new PackageIdentity(latest.Id, NuGetVersion.Parse("4.0.0")),
                    PackageChangesQueue.EventType.Install
                ),
            queue => queue.InstallQueue(s_first),
            queue => queue.Cancel(s_third.Id),
            queue => queue.UninstallQueue(s_second),
        ];

        for (int i = 0; i < edits.Length; i++)
        {
            edits[i](merged);
            File.Delete(wholePath);
            edits[i](whole);

            Assert.That(File.ReadAllText(FilePath), Is.EqualTo(File.ReadAllText(wholePath)), $"after edit {i}");
        }
    }

    private PackageChangesQueue Open() => new(FilePath);
}
