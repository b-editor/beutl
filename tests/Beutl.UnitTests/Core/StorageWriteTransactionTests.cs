using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Core;

[TestFixture]
public class StorageWriteTransactionTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-storage-transaction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void StoreToUri_SkipsUnchangedBytes_ButWritesChangedAndMissingFiles()
    {
        string path = PathOf("unchanged.belm");
        var element = new Element { Name = { Value = "before" }, Uri = new Uri(path) };
        CoreSerializer.StoreToUri(element, element.Uri);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime lastWrite = File.GetLastWriteTimeUtc(path);
        byte[] original = File.ReadAllBytes(path);
        int replacements = 0;
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, target) =>
        {
            if (step == StorageWriteStep.Replace && target == path) replacements++;
        });

        CoreSerializer.StoreToUri(element, element.Uri);

        Assert.That(replacements, Is.Zero);
        Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(lastWrite));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));

        element.Name.Value = "after";
        CoreSerializer.StoreToUri(element, element.Uri);
        Assert.That(replacements, Is.EqualTo(1));
        Assert.That(CoreSerializer.RestoreFromUri<Element>(element.Uri).Name.Value, Is.EqualTo("after"));

        File.Delete(path);
        CoreSerializer.StoreToUri(element, element.Uri);
        Assert.That(replacements, Is.EqualTo(2));
        Assert.That(CoreSerializer.RestoreFromUri<Element>(element.Uri).Name.Value, Is.EqualTo("after"));
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
    }

    // Windows does not replace a file that somebody has open, and most readers have closed it a moment later.
    [Test]
    [Platform("Win")]
    public void StoreToUri_WaitsForWhoeverReadsTheFile()
    {
        string path = PathOf("read.belm");
        var element = new Element { Name = { Value = "before" }, Uri = new Uri(path) };
        CoreSerializer.StoreToUri(element, element.Uri);
        element.Name.Value = "after";
        int retries = 0;
        using FileStream reader = File.OpenRead(path);
        using (StorageWriteTransaction.InjectFaultsForTesting((step, target) =>
               {
                   if (step == StorageWriteStep.Retry && target == path && ++retries == 3) reader.Dispose();
               }))
            CoreSerializer.StoreToUri(element, element.Uri);

        Assert.That(retries, Is.EqualTo(3));
        Assert.That(CoreSerializer.RestoreFromUri<Element>(element.Uri).Name.Value, Is.EqualTo("after"));
    }

    // Nobody has looked at what it has now, so a save must not take its place.
    [Test]
    [Platform("Win")]
    public void StoreToUri_KeepsWhatSomebodyElseWritesMeanwhile()
    {
        string path = PathOf("edited.belm");
        var element = new Element { Name = { Value = "before" }, Uri = new Uri(path) };
        CoreSerializer.StoreToUri(element, element.Uri);
        element.Name.Value = "after";
        FileStream? writer = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        using (StorageWriteTransaction.InjectFaultsForTesting((step, _) =>
               {
                   if (step != StorageWriteStep.Retry || writer is null) return;

                   writer.SetLength(0);
                   writer.Write("Mine"u8);
                   writer.Dispose();
                   writer = null;
               }))
            Assert.Throws<UnauthorizedAccessException>(() => CoreSerializer.StoreToUri(element, element.Uri));

        Assert.That(File.ReadAllText(path), Is.EqualTo("Mine"));
    }

    [Test]
    [Platform("Win")]
    public void StoreToUri_GivesUpOnAFileThatStaysOpenOrIsReadOnly([Values] bool isReadOnly)
    {
        string path = PathOf("kept.belm");
        var element = new Element { Name = { Value = "before" }, Uri = new Uri(path) };
        CoreSerializer.StoreToUri(element, element.Uri);
        byte[] before = File.ReadAllBytes(path);
        element.Name.Value = "after";
        int retries = 0;
        if (isReadOnly) File.SetAttributes(path, FileAttributes.ReadOnly);
        using (isReadOnly ? null : File.OpenRead(path))
        using (StorageWriteTransaction.InjectFaultsForTesting((step, _) => retries += step == StorageWriteStep.Retry ? 1 : 0))
            Assert.Throws<UnauthorizedAccessException>(() => CoreSerializer.StoreToUri(element, element.Uri));

        File.SetAttributes(path, FileAttributes.Normal);
        Assert.That(retries, isReadOnly ? Is.Zero : Is.GreaterThan(3));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
    }

    [Test]
    public void StoreToUri_UnchangedSceneStillSavesChangedElementAndUpdatesProjectStamp()
    {
        var project = new Project { Uri = new Uri(PathOf("project.bep")) };
        var scene = new Scene { Uri = new Uri(PathOf("scene.scene")) };
        var element = new Element { Uri = new Uri(PathOf("element.belm")), Name = { Value = "before" } };
        scene.Children.Add(element);
        project.Items.Add(scene);
        CoreSerializer.StoreToUri(project, project.Uri);
        byte[] projectBytes = File.ReadAllBytes(project.Uri.LocalPath);
        File.SetLastWriteTimeUtc(project.Uri.LocalPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        DateTime projectStamp = File.GetLastWriteTimeUtc(project.Uri.LocalPath);
        var replaced = new List<string>();
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Replace) replaced.Add(path);
        });

        element.Name.Value = "after";
        CoreSerializer.StoreToUri(project, project.Uri);

        Assert.That(replaced, Is.EquivalentTo(new[] { element.Uri.LocalPath, project.Uri.LocalPath }));
        Assert.That(File.GetLastWriteTimeUtc(project.Uri.LocalPath), Is.GreaterThan(projectStamp));
        Assert.That(File.ReadAllBytes(project.Uri.LocalPath), Is.EqualTo(projectBytes));
        Assert.That(CoreSerializer.RestoreFromUri<Element>(element.Uri).Name.Value, Is.EqualTo("after"));
    }

    [Test]
    public void Commit_KeepsEveryReplacementAndCreatedFile()
    {
        string existing = CreateFile("existing.json", "before");
        string created = PathOf("created.json");

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(existing, "after");
            Replace(created, "new");
            transaction.Commit();
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("after"));
            Assert.That(File.ReadAllText(created), Is.EqualTo("new"));
            Assert.That(StorageWriteTransaction.Current, Is.Null);
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        });
    }

    [TestCase(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [TestCase(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    [TestCase(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite)]
    public void StoreToUri_KeepsTemporaryBytesPrivateAndPreservesCurrentPermissions(UnixFileMode expectedMode)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permissions are required.");
            return;
        }
        string path = PathOf("private.bep");
        var project = new Project { Name = { Value = "before" }, Uri = new Uri(path) };
        CoreSerializer.StoreToUri(project, project.Uri);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        bool inspected = false;
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, target) =>
        {
            if (OperatingSystem.IsWindows() || step != StorageWriteStep.Replace || target != path) return;
            string temporary = Directory.GetFiles(_directory, "private.bep.*.tmp").Single();
            Assert.That(File.GetUnixFileMode(temporary), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
            Assert.That(File.ReadAllText(temporary), Does.Contain("after"));
            // The publisher must observe a permission change made while serialization ran.
            File.SetUnixFileMode(path, expectedMode);
            inspected = true;
        });
        project.Name.Value = "after";

        CoreSerializer.StoreToUri(project, project.Uri);

        Assert.That(inspected, Is.True);
        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(expectedMode));
        Assert.That(CoreSerializer.RestoreFromUri<Project>(project.Uri).Name.Value, Is.EqualTo("after"));
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Rollback_RestoresOriginalBytesAndPermissions(bool destinationRemoved)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permissions are required.");
            return;
        }
        string path = CreateFile("private.json", "original");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        File.SetUnixFileMode(path, mode);
        using var transaction = StorageWriteTransaction.Begin();
        Replace(path, "changed");
        if (destinationRemoved) File.Delete(path);
        else File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.That(transaction.Rollback(), Is.True);

        Assert.That(File.ReadAllText(path), Is.EqualTo("original"));
        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(mode));
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
    }

    [Test]
    public void AutoSave_PreservesPrivateElementPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permissions are required.");
            return;
        }
        string path = PathOf("private.belm");
        var scene = new Beutl.ProjectSystem.Scene(64, 64, "scene");
        var element = new Beutl.ProjectSystem.Element { Uri = new Uri(path), Length = { Value = MediaTime.FromSeconds(2) } };
        scene.Children.Add(element);
        CoreSerializer.StoreToUri(element, element.Uri);
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(path, mode);
        element.Start.Value = MediaTime.FromSeconds(1);
        using var autoSave = new Beutl.Editor.AutoSaveService();

        autoSave.SaveObjects([element]);

        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(mode));
        Assert.That(CoreSerializer.RestoreFromUri<Beutl.ProjectSystem.Element>(element.Uri).Start.Value,
            Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    [Test]
    public void Rollback_RestoresReplacedBytesAndRemovesCreatedFiles()
    {
        string existing = CreateFile("existing.json", "before");
        string created = PathOf("nested", "created.json");
        bool restored;

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(existing, "first");
            Replace(existing, "second");
            Directory.CreateDirectory(Path.GetDirectoryName(created)!);
            Replace(created, "new", overwrite: false);
            Replace(created, "newer");
            restored = transaction.Rollback();
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.True);
            Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
            Assert.That(File.Exists(created), Is.False);
            Assert.That(StorageWriteTransaction.Current, Is.Null);
            Assert.That(Directory.GetFiles(_directory, "*.tmp", SearchOption.AllDirectories), Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Rollback_RestoresADeletedFileLikeAReplacedOne(bool restoreFails)
    {
        string path = CreateFile("deleted.json", "before");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, mode);
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, file) =>
        {
            if (restoreFails && step == StorageWriteStep.Restore && file == path)
                throw new IOException("The folder is locked.");
        });
        bool restored;

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            StorageWriteTransaction.Delete(path);
            Assert.That(File.Exists(path), Is.False);
            restored = transaction.Rollback();
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.EqualTo(!restoreFails), "A failed restore is part of the rollback's result.");
            Assert.That(File.Exists(path), Is.EqualTo(!restoreFails));
            if (!restoreFails)
            {
                Assert.That(File.ReadAllText(path), Is.EqualTo("before"));
                if (!OperatingSystem.IsWindows()) Assert.That(File.GetUnixFileMode(path), Is.EqualTo(mode));
            }
        });
    }

    [Test]
    public void Rollback_RestoresTheOriginalBytesOfAFileJournaledThroughTwoSpellings()
    {
        // A link stands in for another case on a case-insensitive volume: two spellings, one file.
        string realDirectory = Directory.CreateDirectory(PathOf("real")).FullName;
        string aliasDirectory = PathOf("alias");
        SymbolicLinks.CreateOrIgnore(aliasDirectory, realDirectory, directory: true);

        string existing = CreateFile(Path.Combine("real", "existing.belm"), "before");
        string existingAlias = Path.Combine(aliasDirectory, "existing.belm");
        string created = Path.Combine(realDirectory, "created.belm");
        string createdAlias = Path.Combine(aliasDirectory, "created.belm");

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(existing, "first");
            Replace(existingAlias, "second");
            Replace(created, "new", overwrite: false);
            Replace(createdAlias, "newer");
            Assert.That(transaction.Rollback(), Is.True);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
            Assert.That(File.Exists(created), Is.False);
        });
    }

    [Test]
    public void Rollback_RestoresTheCompatibilityGateAfterEveryOtherFile()
    {
        string gate = CreateFile("project.bep", "gate-before");
        string first = CreateFile("first.belm", "first-before");
        string second = CreateFile("second.belm", "second-before");
        var restorations = new List<string>();
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Restore)
                restorations.Add(path);
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(first, "first-after");
            Replace(gate, "gate-after", isCompatibilityGate: true);
            Replace(second, "second-after");
            Assert.That(transaction.Rollback(), Is.True);
        }

        Assert.Multiple(() =>
        {
            // Newest first, except the gate, which waits for every other file.
            Assert.That(restorations, Is.EqualTo(new[] { second, first, gate }));
            Assert.That(File.ReadAllText(gate), Is.EqualTo("gate-before"));
            Assert.That(File.ReadAllText(first), Is.EqualTo("first-before"));
            Assert.That(File.ReadAllText(second), Is.EqualTo("second-before"));
        });
    }

    [Test]
    public void Rollback_RetainsTheCompatibilityGateWhenAnotherFileCannotBeRestored()
    {
        string gate = CreateFile("project.bep", "gate-before");
        string unrestorable = CreateFile("first.belm", "first-before");
        string restorable = CreateFile("second.belm", "second-before");
        string created = PathOf("third.belm");
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Restore && path == unrestorable)
                throw new IOException("The sidecar is locked.");
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(gate, "gate-after", isCompatibilityGate: true);
            Replace(unrestorable, "first-after");
            Replace(restorable, "second-after");
            Replace(created, "third");
            Assert.That(transaction.Rollback(), Is.False);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(gate), Is.EqualTo("gate-after"));
            Assert.That(File.ReadAllText(unrestorable), Is.EqualTo("first-after"));
            Assert.That(File.ReadAllText(restorable), Is.EqualTo("second-before"));
            Assert.That(File.Exists(created), Is.False);
        });
    }

    [Test]
    public void Rollback_ReportsACompatibilityGateThatCannotBeRestored()
    {
        string gate = CreateFile("project.bep", "gate-before");
        string sidecar = CreateFile("element.belm", "sidecar-before");
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Restore && path == gate)
                throw new IOException("The project file is locked.");
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Replace(gate, "gate-after", isCompatibilityGate: true);
            Replace(sidecar, "sidecar-after");
            Assert.That(transaction.Rollback(), Is.False);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(gate), Is.EqualTo("gate-after"));
            Assert.That(File.ReadAllText(sidecar), Is.EqualTo("sidecar-before"));
        });
    }

    [Test]
    public void StoreToUri_TreatsAProjectFileAsTheCompatibilityGate()
    {
        string projectPath = CreateFile("project.bep", "project-before");
        string sidecar = CreateFile("element.belm", "sidecar-before");
        var project = new Project { Uri = new Uri(projectPath) };
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Restore && path == sidecar)
                throw new IOException("The sidecar is locked.");
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            CoreSerializer.StoreToUri(project, project.Uri, CoreSerializationMode.Write);
            Replace(sidecar, "sidecar-after");
            Assert.That(transaction.Rollback(), Is.False);
        }

        Assert.That(File.ReadAllText(projectPath), Is.Not.EqualTo("project-before"));
    }

    [Test]
    public void FailedMoves_AreNotJournaled()
    {
        string collision = CreateFile("collision.belm", "theirs");
        string injected = CreateFile("injected.belm", "before");
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Replace && path == injected)
                throw new IOException("The disk is full.");
        });

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Assert.Throws<IOException>(() => Replace(collision, "ours", overwrite: false));
            Assert.Throws<IOException>(() => Replace(injected, "after"));
            Assert.That(transaction.Rollback(), Is.True);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(collision), Is.EqualTo("theirs"));
            Assert.That(File.ReadAllText(injected), Is.EqualTo("before"));
        });
    }

    [Test]
    public void Rollback_RunsCompensationsNewestFirst()
    {
        var calls = new List<string>();

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            transaction.OnRollback(() => calls.Add("first"));
            transaction.OnRollback(() => throw new InvalidOperationException("Compensation failed."));
            transaction.OnRollback(() => calls.Add("third"));
            transaction.Rollback();
        }

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            transaction.OnRollback(() => calls.Add("committed"));
            transaction.Commit();
        }

        Assert.That(calls, Is.EqualTo(new[] { "third", "first" }));
    }

    [Test]
    public void ParallelWorkers_JournalIntoTheTransactionOfTheirFlow()
    {
        string[] paths = Enumerable.Range(0, 32)
            .Select(index => CreateFile($"element-{index}.belm", $"before-{index}"))
            .ToArray();

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            Parallel.ForEach(
                paths,
                new ParallelOptions { MaxDegreeOfParallelism = 8 },
                path => Replace(path, "after"));
            Assert.That(transaction.Rollback(), Is.True);
        }

        Assert.That(
            paths.Select(File.ReadAllText),
            Is.EqualTo(Enumerable.Range(0, 32).Select(index => $"before-{index}")));
    }

    [Test]
    public void Batch_KeepsTheLastWriteOfAFile()
    {
        string existing = CreateFile("existing.belm", "before");
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        transaction.WriteInBatch(() =>
        {
            WriteJson(existing, "first");
            WriteJson(existing, "second");
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Has.Length.EqualTo(1));
        });
        transaction.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("\"second\""));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        });
    }

    [Test]
    public void Batch_LeavesNoTemporaryFileWhenThreadsWriteTheSameFile()
    {
        string existing = CreateFile("existing.belm", "before");
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        transaction.WriteInBatch(() => Parallel.For(0, 256, index => WriteJson(existing, $"write {index}")));
        transaction.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Does.StartWith("\"write "));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        });
    }

    [Test]
    public void Batch_DoesNotPutAWriteOverTheBytesASuppressedObjectRestores()
    {
        string path = CreateFile("element.belm", "before");
        byte[] retained = "retained"u8.ToArray();
        var element = new Element
        {
            Uri = new Uri(path),
            SuppressedStorageSource = new SuppressedStorageSource(retained, new Uri(path)) { WasReinstated = true },
        };
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        transaction.WriteInBatch(() =>
        {
            WriteJson(path, "queued");
            CoreSerializer.StoreToUri(element, element.Uri!);
        });
        transaction.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(retained));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        });
    }

    [Test]
    public void Batch_LeavesAFileAsItWasWhenItsWriteIsTakenBack()
    {
        string existing = CreateFile("existing.belm", "before");
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        transaction.WriteInBatch(() =>
        {
            WriteJson(existing, "first");
            transaction.RemoveFromBatch(existing);
        });
        transaction.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        });
    }

    [Test]
    public void Batch_MovesItsFilesIntoPlaceAfterTheLastWrite()
    {
        string existing = CreateFile("existing.belm", "before");
        string created = PathOf("created.belm");
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        transaction.WriteInBatch(() =>
        {
            WriteJson(existing, "after");
            WriteJson(created, "new");
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
                Assert.That(File.Exists(created), Is.False);
                Assert.That(Directory.GetFiles(_directory, "*.tmp"), Has.Length.EqualTo(2));
            });
        });
        transaction.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("\"after\""));
            Assert.That(File.ReadAllText(created), Is.EqualTo("\"new\""));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        });
    }

    [Test]
    public void Batch_TakesTheWritesOfParallelWorkersAndRollsThemBack()
    {
        string[] paths = Enumerable.Range(0, 32)
            .Select(index => CreateFile($"element-{index}.belm", $"before-{index}"))
            .ToArray();

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            transaction.WriteInBatch(() => Parallel.ForEach(
                paths,
                new ParallelOptions { MaxDegreeOfParallelism = 8 },
                path => WriteJson(path, "after")));
            Assert.That(paths.Select(File.ReadAllText), Is.All.EqualTo("\"after\""));
            Assert.That(transaction.Rollback(), Is.True);
        }

        Assert.That(
            paths.Select(File.ReadAllText),
            Is.EqualTo(Enumerable.Range(0, 32).Select(index => $"before-{index}")));
    }

    [Test]
    public void Batch_ThatWritesAFileTwice_RollsBackToWhatItHeldBefore()
    {
        string existing = CreateFile("existing.belm", "before");

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        {
            transaction.WriteInBatch(() =>
            {
                WriteJson(existing, "first");
                WriteJson(existing, "second");
            });
            Assert.That(File.ReadAllText(existing), Is.EqualTo("\"second\""));
            Assert.That(transaction.Rollback(), Is.True);
        }

        Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
    }

    [Test]
    public void Batch_ThatFailsToWrite_LeavesEveryDestinationAndNoTemporaryFile()
    {
        string existing = CreateFile("existing.belm", "before");
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        Assert.Throws<IOException>(() => transaction.WriteInBatch(() =>
        {
            WriteJson(existing, "after");
            throw new IOException("The next write failed.");
        }));

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
            Assert.That(StorageWriteTransaction.CurrentBatch, Is.Null);
        });
    }

    [Test]
    public void Batch_ThatFailsToMove_LeavesTheMovesBeforeItForRollback()
    {
        string first = CreateFile("first.belm", "before");
        string second = CreateFile("second.belm", "before");
        string third = CreateFile("third.belm", "before");
        bool restored;

        using (StorageWriteTransaction transaction = StorageWriteTransaction.Begin())
        using (StorageWriteTransaction.InjectFaultsForTesting((step, target) =>
               {
                   if (step == StorageWriteStep.Replace && target == second) throw new IOException("The move failed.");
               }))
        {
            Assert.Throws<IOException>(() => transaction.WriteInBatch(() =>
            {
                WriteJson(first, "after");
                WriteJson(second, "after");
                WriteJson(third, "after");
            }));
            Assert.That(File.ReadAllText(first), Is.EqualTo("\"after\""));
            restored = transaction.Rollback();
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.True);
            Assert.That(new[] { first, second, third }.Select(File.ReadAllText), Is.All.EqualTo("before"));
            Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty);
        });
    }

    [Test]
    public void Batch_WritesTheCompatibilityGateAtOnce()
    {
        string gate = CreateFile("project.bep", "before");
        string element = CreateFile("element.belm", "before");
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        transaction.WriteInBatch(() =>
        {
            WriteJson(gate, "after", isCompatibilityGate: true);
            WriteJson(element, "after");
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(gate), Is.EqualTo("\"after\""));
                Assert.That(File.ReadAllText(element), Is.EqualTo("before"));
            });
        });
    }

    [Test]
    public void Batch_FlushesTheDeviceOncePerFolderBeforeItsFirstMove()
    {
        string nested = Directory.CreateDirectory(PathOf("nested")).FullName;
        var steps = new List<StorageWriteStep>();
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, _) => steps.Add(step));

        transaction.WriteInBatch(() =>
        {
            WriteJson(PathOf("first.belm"), "after");
            WriteJson(PathOf("second.belm"), "after");
            WriteJson(Path.Combine(nested, "third.belm"), "after");
        });

        StorageWriteStep[] flushes = OperatingSystem.IsMacOS() ? [StorageWriteStep.FlushDevice, StorageWriteStep.FlushDevice] : [];
        Assert.That(steps, Is.EqualTo(flushes.Concat(Enumerable.Repeat(StorageWriteStep.Replace, 3))));
    }

    [Test]
    public void Batch_WhileABatchIsRunning_Throws()
    {
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        transaction.WriteInBatch(() =>
            Assert.Throws<InvalidOperationException>(() => transaction.WriteInBatch(() => { })));
    }

    [Test]
    public void Dispose_WithoutCommit_RollsBack()
    {
        string existing = CreateFile("existing.json", "before");

        using (StorageWriteTransaction.Begin())
        {
            Replace(existing, "after");
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(existing), Is.EqualTo("before"));
            Assert.That(StorageWriteTransaction.Current, Is.Null);
        });
    }

    [Test]
    public void Begin_WhileATransactionIsActive_Throws()
    {
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();

        Assert.Throws<InvalidOperationException>(() => StorageWriteTransaction.Begin());
    }

    [Test]
    public void CompletedTransaction_RejectsFurtherWork()
    {
        StorageWriteTransaction transaction = StorageWriteTransaction.Begin();
        transaction.Commit();

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => transaction.OnRollback(() => { }));
            Assert.Throws<InvalidOperationException>(() => transaction.Rollback());
            Assert.Throws<InvalidOperationException>(() => transaction.WriteInBatch(() => { }));
            Assert.DoesNotThrow(transaction.Dispose);
        });
    }

    private string PathOf(params string[] parts) => Path.Combine([_directory, .. parts]);

    private string CreateFile(string name, string contents)
    {
        string path = PathOf(name);
        File.WriteAllText(path, contents);
        return path;
    }

    private static void WriteJson(string path, string contents, bool isCompatibilityGate = false)
        => JsonHelper.WriteAtomically(
            path,
            writer => writer.WriteStringValue(contents),
            journal: true,
            isCompatibilityGate: isCompatibilityGate);

    private static void Replace(
        string path,
        string contents,
        bool overwrite = true,
        bool isCompatibilityGate = false)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, contents);
        try
        {
            StorageWriteTransaction.MoveIntoPlace(temporary, path, overwrite, isCompatibilityGate);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
