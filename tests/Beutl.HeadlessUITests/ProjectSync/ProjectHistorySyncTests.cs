using System.Security.Cryptography;
using System.Text;
using Beutl.Editor.VersionControl;
using Beutl.Services.ProjectSync;
using SkiaSharp;

namespace Beutl.HeadlessUITests.ProjectSync;

// The version history of a project that two computers keep the same.
[TestFixture]
public sealed class ProjectHistorySyncTests
{
    private const string Laptop = "MacBook Air";
    private const string Studio = "Studio PC";

    private SyncedComputers _all = null!;

    [SetUp]
    public async Task SetUp()
    {
        _all = await SyncedComputers.StartAsync();
        foreach (SyncedComputer computer in new[] { _all.Laptop, _all.Studio })
        {
            computer.Drive.Services.HasGit = true;
            computer.Drive.Services.Name = computer.Name;
        }
    }

    [TearDown]
    public async Task TearDown() => await _all.DisposeAsync();

    // A project of the laptop with a version of each of the texts, which the studio has got.
    private async Task<(string Here, string There)> ShareAsync(params string[] texts)
    {
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText(texts[0]));
        await TestGit.InitializeAsync(_all.Laptop, here);
        foreach (string text in texts.Skip(1))
        {
            SyncedFolder.SetText(here, text);
            await TestGit.CommitAsync(_all.Laptop, here, text);
        }

        return (here, await SendAsync(here));
    }

    private async Task<string> SendAsync(string here)
    {
        await _all.Laptop.Sync.SendAsync(here, _all.Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => _all.Studio.HasProjects(1), () => "The project did not arrive.");
        return _all.Studio.Drive.Services.Projects[0];
    }

    // What a window does when the user opens a project, changes a text and closes the project, which records a version.
    private static async Task EditAsync(SyncedComputer computer, string file, string text)
    {
        await computer.OpenAsync(file);
        SyncedFolder.SetText(file, text);
        await TestGit.CommitAsync(computer, file, text);
        await TestGit.CloseAsync(computer, file);
    }

    // Both have the same versions, with these for the user of each.
    private async Task AssertVersionsAsync(string here, string there, string[] laptop, string[] studio)
    {
        await UntilSameAsync(here, there);
        Assert.Multiple(async () =>
        {
            Assert.That(await TestGit.ReadVersionsAsync(_all.Laptop, here), Is.EqualTo(laptop));
            Assert.That(await TestGit.ReadVersionsAsync(_all.Studio, there), Is.EqualTo(studio));
            Assert.That(await TestGit.ReadChangesAsync(_all.Laptop, here), Is.Empty);
            Assert.That(await TestGit.ReadChangesAsync(_all.Studio, there), Is.Empty);
        });
    }

    private async Task UntilSameAsync(string here, string there)
        => await SyncedComputer.UntilAsync(
            () => _all.Laptop.Sync.Find(here) is { Commit: { } commit } laptop && _all.Studio.Sync.Find(there) is { } studio && studio.Commit == commit
                && studio.Contents == laptop.Contents && studio.Partners.Values.All(partner => partner.Parts is null) && laptop.Partners.Values.All(partner => partner.Parts is null),
            () => $"{Describe(_all.Laptop, here)}\n{Describe(_all.Studio, there)}");

    private static string Describe(SyncedComputer computer, string file) => computer.Sync.Find(file) is not { } project ? $"{computer.Name}: no project" :
        $"{computer.Name}: commit {project.Commit}, contents {project.Contents} (read {project.Read}), {string.Join(", ", project.Changes)}, awaited {string.Join(", ", project.Awaited.Keys)}, "
        + string.Join("; ", project.Partners.Values.Select(partner => $"there {partner.State?.Commit} {partner.State?.Contents}, seen {partner.SeenCommit}, arrived {partner.Arrived is not null}, {partner.Parts}"));

    [Test]
    public async Task All_versions_come_with_a_project_and_the_new_ones_later()
    {
        (string here, string there) = await ShareAsync("One", "Two");
        await AssertVersionsAsync(here, there, ["Two", "beutl: initialize version control"], [$"Two ({Laptop})", $"beutl: initialize version control ({Laptop})"]);

        await EditAsync(_all.Studio, there, "Three");

        await AssertVersionsAsync(
            here, there, [$"Three ({Studio})", "Two", "beutl: initialize version control"], ["Three", $"Two ({Laptop})", $"beutl: initialize version control ({Laptop})"]);
        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Three"));
    }

    [Test]
    public async Task A_version_without_a_change_comes_too()
    {
        (string here, string there) = await ShareAsync("One");
        await UntilSameAsync(here, there);
        await TestGit.UseAsync(_all.Laptop, here, async git =>
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(here)!, "notes.txt"), "Buy a map");
            await git.CommitAllAsync("notes", SnapshotKind.Manual, default);
        });

        await _all.Laptop.OpenAsync(here);
        await TestGit.CloseAsync(_all.Laptop, here);

        await AssertVersionsAsync(here, there, ["notes", "beutl: initialize version control"], [$"notes ({Laptop})", $"beutl: initialize version control ({Laptop})"]);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(there)!, "notes.txt")), Is.EqualTo("Buy a map"));
    }

    // Both computers go on with the project while they do not hear of each other. Whoever has it open does not get anything.
    private async Task<(string Here, string There)> ChangeBothAsync(bool isRecorded = true)
    {
        (string here, string there) = await ShareAsync("One");
        await UntilSameAsync(here, there);
        await _all.Laptop.OpenAsync(here);
        await EditAsync(_all.Studio, there, "In the studio");
        SyncedFolder.SetText(here, "On the laptop");
        if (isRecorded) await TestGit.CommitAsync(_all.Laptop, here, "On the laptop");
        await _all.Laptop.Sync.LookAsync(here);
        await _all.Laptop.UntilAsync(here, SyncedState.Both);
        await SyncedComputer.UntilAsync(() => _all.Laptop.GetStatus(here)!.HasArrived, () => "The version of the studio did not arrive.");
        return (here, there);
    }

    [Test]
    public async Task The_version_that_nobody_uses_stays_in_both_histories([Values] bool isOther, [Values] bool isRecorded)
    {
        (string here, string there) = await ChangeBothAsync(isRecorded);

        Assert.That(await _all.Laptop.Sync.ChooseAsync(_all.Laptop.Sync.Find(here)!.Id, _all.Studio.Key, isOther), Is.True);
        _all.Laptop.Close(here);

        await UntilSameAsync(here, there);
        string own = isRecorded ? "On the laptop" : "beutl: safety snapshot before the version of another computer";
        string[] laptop = await TestGit.ReadVersionsAsync(_all.Laptop, here), studio = await TestGit.ReadVersionsAsync(_all.Studio, there);
        Assert.Multiple(async () =>
        {
            Assert.That(laptop[0], Is.EqualTo(isOther ? $"= {Studio}" : "= here"));
            Assert.That(laptop.Skip(1), Is.EquivalentTo(new[] { own, $"In the studio ({Studio})", "beutl: initialize version control" }));
            Assert.That(studio[0], Is.EqualTo(isOther ? "= here" : $"= {Laptop}"));
            Assert.That(studio.Skip(1), Is.EquivalentTo(new[] { $"{own} ({Laptop})", "In the studio", $"beutl: initialize version control ({Laptop})" }));
            Assert.That(SyncedFolder.ReadText(here), Is.EqualTo(isOther ? "In the studio" : "On the laptop"));
            Assert.That(SyncedFolder.ReadText(there), Is.EqualTo(SyncedFolder.ReadText(here)));
            Assert.That(await TestGit.ReadChangesAsync(_all.Laptop, here), Is.Empty);
            Assert.That(await TestGit.ReadChangesAsync(_all.Studio, there), Is.Empty);
            Assert.That(_all.Laptop.Drive.Services.Projects, Has.Count.EqualTo(1), "No other project is made for it.");
            Assert.That(_all.Studio.Drive.Services.Projects, Has.Count.EqualTo(1));
        });

        // Every version is there on every computer.
        CommitInfo unused = (await TestGit.ListVersionsAsync(_all.Studio, there)).Single(version => version.Subject == (isOther ? own : "In the studio"));
        await TestGit.RestoreAsync(_all.Studio, there, unused.Sha);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(here) == (isOther ? "On the laptop" : "In the studio"), () => SyncedFolder.ReadText(here));
        await UntilSameAsync(here, there);
        Assert.That((await TestGit.ReadVersionsAsync(_all.Laptop, here))[0], Is.EqualTo($"restored ({Studio})"));
    }

    [Test]
    public async Task What_was_taken_back_is_a_version_too()
    {
        (string here, string there) = await ShareAsync("One");
        await UntilSameAsync(here, there);
        string before = _all.Laptop.Sync.Find(here)!.Commit!;
        await EditAsync(_all.Studio, there, "Two");
        await UntilSameAsync(here, there);

        Assert.That(await _all.Laptop.Sync.UndoAsync(_all.Laptop.Sync.Find(here)!.Id), Is.True);

        string restored = $"beutl: restore project state from {before[..7]}";
        await AssertVersionsAsync(
            here, there, [restored, $"Two ({Studio})", "beutl: initialize version control"], [$"{restored} ({Laptop})", "Two", $"beutl: initialize version control ({Laptop})"]);
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));
    }

    [Test]
    public async Task Without_Git_the_project_comes_alone_and_the_history_once_Git_is_there()
    {
        _all.Studio.Drive.Services.HasGit = false;
        (string here, string there) = await ShareAsync("One", "Two");
        await _all.Laptop.UntilAsync(here, SyncedState.Same);
        bool wasThere = ProjectHistory.IsThere(there);

        _all.Studio.Drive.Services.HasGit = true;
        await _all.Studio.OpenAsync(there);
        await TestGit.CloseAsync(_all.Studio, there);

        await AssertVersionsAsync(here, there, ["Two", "beutl: initialize version control"], [$"Two ({Laptop})", $"beutl: initialize version control ({Laptop})"]);
        Assert.That(wasThere, Is.False);
    }

    // The studio has the picture in the folder of the project.
    [Test]
    public async Task Files_outside_the_project_change_no_version()
    {
        string image = _all.Laptop.Drive.WriteImage("pictures/sea.png", SKColors.Blue);
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateImage(image), SyncedFolder.CreateText("One"));
        await TestGit.InitializeAsync(_all.Laptop, here);
        string there = await SendAsync(here);
        await SyncedComputer.UntilAsync(() => File.Exists(SyncedFolder.ReadImages(there)[0]), () => "The picture did not arrive.");
        await AssertVersionsAsync(here, there, ["beutl: initialize version control"], [$"beutl: initialize version control ({Laptop})"]);
        await EditAsync(_all.Studio, there, "Two");
        await AssertVersionsAsync(here, there, [$"Two ({Studio})", "beutl: initialize version control"], ["Two", $"beutl: initialize version control ({Laptop})"]);
        await EditAsync(_all.Laptop, here, "Three");
        await UntilSameAsync(here, there);

        // Whoever made it, a version finds the picture on the computer that brings it back.
        foreach (CommitInfo version in await TestGit.ListVersionsAsync(_all.Studio, there))
        {
            await TestGit.RestoreAsync(_all.Studio, there, version.Sha);
            Assert.That(SyncedFolder.ReadImages(there)[0], Is.EqualTo(Path.Combine(Path.GetDirectoryName(there)!, "resources", "sea.png")), version.Subject);
        }

        await UntilSameAsync(here, there);
        Assert.Multiple(async () =>
        {
            Assert.That(SyncedFolder.ReadImages(here), Is.EqualTo(new[] { image }));
            Assert.That(await TestGit.ReadChangesAsync(_all.Laptop, here), Is.Empty);
            Assert.That(await TestGit.ReadChangesAsync(_all.Studio, there), Is.Empty);
            Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(here)!, "resources", "sea.png")), Is.False);
        });
    }

    // What the studio adds from its own drive is outside of the project for the laptop.
    [Test]
    public async Task A_file_that_the_other_computer_has_added_is_found_in_every_version()
    {
        (string here, string there) = await ShareAsync("One");
        await UntilSameAsync(here, there);
        string image = _all.Studio.Drive.WriteImage("elsewhere/sea.png", SKColors.Blue);
        await _all.Studio.OpenAsync(there);
        SyncedFolder.Edit(there, scene => SyncedFolder.AddElement(scene, "image.belm", SyncedFolder.CreateImage(image), 1));
        await TestGit.CommitAsync(_all.Studio, there, "A picture");
        await TestGit.CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);
        await SyncedComputer.UntilAsync(() => _all.Laptop.Sync.Find(here)!.Awaited.Count == 0, () => "The picture did not arrive.");
        string own = Path.Combine(Path.GetDirectoryName(here)!, "resources", "sea.png");
        string added = (await TestGit.ListVersionsAsync(_all.Laptop, here))[0].Sha;
        await EditAsync(_all.Laptop, here, "Two");
        await UntilSameAsync(here, there);

        await TestGit.RestoreAsync(_all.Laptop, here, added);

        await UntilSameAsync(here, there);
        Assert.Multiple(async () =>
        {
            Assert.That(SyncedFolder.ReadImages(here), Is.EqualTo(new[] { own }));
            Assert.That(File.Exists(own), Is.True);
            Assert.That(SyncedFolder.ReadImages(there), Is.EqualTo(new[] { image }));
            Assert.That(await TestGit.ReadChangesAsync(_all.Laptop, here), Is.Empty);
            Assert.That(await TestGit.ReadChangesAsync(_all.Studio, there), Is.Empty);
        });
    }

    // A document of the studio names a file by a place where the laptop happens to have one. Nobody has chosen it there, also not by going
    // back to that version.
    [Test]
    public async Task A_file_that_only_the_other_computer_has_named_is_not_given_to_it()
    {
        (string here, string there) = await ShareAsync("One");
        await UntilSameAsync(here, there);
        string diary = _all.Laptop.Drive.WriteImage("private/diary.png", SKColors.Red);
        await _all.Studio.OpenAsync(there);
        SyncedFolder.Edit(there, scene => SyncedFolder.AddElement(scene, "image.belm", SyncedFolder.CreateImage(diary), 1));
        string document = Directory.EnumerateFiles(Path.GetDirectoryName(there)!, "image.belm", SearchOption.AllDirectories).Single();
        // It is not at this place in the studio, so the document has it as it is.
        File.Move(diary, diary + ".away");
        await TestGit.CommitAsync(_all.Studio, there, "A diary");
        await TestGit.CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);
        File.Move(diary + ".away", diary);
        string named = (await TestGit.ListVersionsAsync(_all.Laptop, here))[0].Sha;
        await _all.Studio.OpenAsync(there);
        File.Delete(document);
        await TestGit.CommitAsync(_all.Studio, there, "Without it");
        await TestGit.CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);

        await TestGit.RestoreAsync(_all.Laptop, here, named);
        await UntilSameAsync(here, there);

        Assert.Multiple(() =>
        {
            Assert.That(SyncedFolder.ReadImages(here), Is.EqualTo(new[] { diary }), "The test says nothing otherwise.");
            Assert.That(_all.Laptop.Sync.Find(here)!.Sources.Values.Select(source => source.Path), Has.None.EqualTo(diary));
            Assert.That(SyncedFolder.ReadImages(there), Is.EqualTo(new[] { diary }), "The studio has the name and no file.");
            Assert.That(Directory.EnumerateFiles(Path.GetDirectoryName(there)!, "*.png", SearchOption.AllDirectories), Is.Empty);
        });
    }

    // It is on its way with the media, and the project can be used before.
    [Test]
    public async Task A_large_history_comes_too()
    {
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        string notes = Path.Combine(Path.GetDirectoryName(here)!, "notes.bin");
        await TestGit.InitializeAsync(_all.Laptop, here);
        await WriteLargeAsync(notes);
        await TestGit.CommitAsync(_all.Laptop, here, "Large");

        string there = await SendAsync(here);

        await AssertVersionsAsync(here, there, ["Large", "beutl: initialize version control"], [$"Large ({Laptop})", $"beutl: initialize version control ({Laptop})"]);
        Assert.That(new FileInfo(Path.Combine(Path.GetDirectoryName(there)!, "notes.bin")).Length, Is.EqualTo(ProjectSynchronizer.MaxBytesAtOnce + 1));
    }

    // Too large to come together with the documents.
    private static async Task WriteLargeAsync(string file)
    {
        byte[] bytes = new byte[ProjectSynchronizer.MaxBytesAtOnce + 1];
        new Random(1).NextBytes(bytes);
        await File.WriteAllBytesAsync(file, bytes);
    }

    // What an earlier attempt has left does not count as a part of it, and takes no room.
    [Test]
    public async Task A_large_history_waits_until_there_is_room()
    {
        _all.Studio.Drive.Services.FreeSpace = ProjectSynchronizer.ReservedSpace + 1_000_000;
        _all.Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        string notes = Path.Combine(Path.GetDirectoryName(here)!, "notes.bin");
        await TestGit.InitializeAsync(_all.Laptop, here);
        await WriteLargeAsync(notes);
        await TestGit.CommitAsync(_all.Laptop, here, "Large");
        File.Delete(notes);
        await TestGit.CommitAsync(_all.Laptop, here, "Small");

        string there = await SendAsync(here);
        string left = new SyncedProjectStore(Path.Combine(_all.Studio.Drive.Path, "home", "projects")).GetCommitsPath(_all.Studio.Sync.Find(there)!.Id, _all.Laptop.Key) + ".later.tmp";
        await File.WriteAllTextAsync(left + ".test", "another one");
        await File.WriteAllTextAsync(left + ".0123456789abcdef.part", "a part of another one");
        File.Move(left + ".test", left);
        await SyncedComputer.UntilAsync(() => !File.Exists(left) && !File.Exists(left + ".0123456789abcdef.part"), () => "There was no other attempt.");
        await SyncedComputer.UntilAsync(() => _all.Laptop.GetStatus(here)?.ProblemThere == ProjectSyncProblem.StorageFull, () => $"The laptop hears {_all.Laptop.GetStatus(here)}.");
        Assert.That(ProjectHistory.IsThere(there), Is.False);

        _all.Studio.Drive.Services.FreeSpace = null;

        await AssertVersionsAsync(
            here, there, ["Small", "Large", "beutl: initialize version control"], [$"Small ({Laptop})", $"Large ({Laptop})", $"beutl: initialize version control ({Laptop})"]);
    }

    // #6612: a large history is still on its way when the next version comes, which waits as its project is open.
    [Test]
    public async Task A_large_history_leaves_a_newer_version_in_its_place()
    {
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        await TestGit.InitializeAsync(_all.Laptop, here);
        await WriteLargeAsync(Path.Combine(Path.GetDirectoryName(here)!, "notes.bin"));
        await TestGit.CommitAsync(_all.Laptop, here, "Large");
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously), goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _all.Laptop.Wrap = way => new HeldStream(way, token =>
        {
            reached.TrySetResult();
            return goesOn.Task.WaitAsync(token);
        });
        string there = await SendAsync(here);
        await reached.Task.WaitAsync(TestLimits.Hang);
        await _all.Studio.OpenAsync(there);
        await _all.Laptop.EditAsync(here, "Two");
        SyncedPartner Partner() => _all.Studio.Sync.Find(there)!.Partners.Values.Single();
        await SyncedComputer.UntilAsync(() => Partner().Arrived is not null, () => "The newer version did not come.");
        IReadOnlyDictionary<string, long> newer = Partner().Arrived!.Changes;
        string history = new SyncedProjectStore(Path.Combine(_all.Studio.Drive.Path, "home", "projects")).GetCommitsPath(_all.Studio.Sync.Find(there)!.Id, _all.Laptop.Key);
        Assert.That(File.Exists(history), Is.False);

        goesOn.SetResult();

        await SyncedComputer.UntilAsync(() => File.Exists(history), () => $"The history did not come. {Partner()}");
        Assert.That(Partner().Arrived?.Changes, Is.EqualTo(newer));
    }

    // Holds up what is large once a part of it is over.
    private sealed class HeldStream(Stream way, Func<CancellationToken, Task> hold) : Stream
    {
        private long _written;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => way.ReadAsync(buffer, cancellationToken);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if ((_written += buffer.Length) > 1_000_000) await hold(cancellationToken);
            await way.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => way.FlushAsync(cancellationToken);

        public override void Flush() => way.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) way.Dispose();
        }
    }

    [Test]
    public async Task Media_of_earlier_versions_come_too()
    {
        _all.Laptop.Drive.Services.HasGitLfs = _all.Studio.Drive.Services.HasGitLfs = true;
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        string folder = Path.GetDirectoryName(here)!;
        await TestGit.InitializeAsync(_all.Laptop, here);
        // What Git LFS does with a file that was in the project once.
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("a clip")));
        await File.WriteAllTextAsync(Path.Combine(folder, "clip.mp4"), $"version https://git-lfs.github.com/spec/v1\noid sha256:{hash}\nsize 6\n");
        await TestGit.CommitAsync(_all.Laptop, here, "With a clip");
        File.Delete(Path.Combine(folder, "clip.mp4"));
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitattributes"), "*.mp4 filter=lfs\n");
        await TestGit.CommitAsync(_all.Laptop, here, "Without it");
        string media = GitCliVersionControlService.GetSharedMediaPath(Path.Combine(folder, ".git", "lfs", "objects"), hash);
        Directory.CreateDirectory(Path.GetDirectoryName(media)!);
        await File.WriteAllTextAsync(media, "a clip");

        string there = await SendAsync(here);
        string arrived = GitCliVersionControlService.GetSharedMediaPath(Path.Combine(Path.GetDirectoryName(there)!, ".git", "lfs", "objects"), hash);
        await SyncedComputer.UntilAsync(() => _all.Studio.Sync.Find(there) is { Commit: not null } project && project.Partners.Values.All(partner => partner.Media.Count == 0), () => $"{_all.Studio.Sync.Find(there)}");

        Assert.That(await File.ReadAllTextAsync(arrived), Is.EqualTo("a clip"));
        await _all.Laptop.UntilAsync(here, SyncedState.Same);
    }

    [Test]
    public async Task A_history_with_media_in_Git_LFS_is_of_no_use_without_it()
    {
        _all.Laptop.Drive.Services.HasGitLfs = true;
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        await TestGit.InitializeAsync(_all.Laptop, here);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(here)!, ".gitattributes"), "*.mp4 filter=lfs\n");
        await TestGit.CommitAsync(_all.Laptop, here, "Git LFS");

        string there = await SendAsync(here);
        await _all.Laptop.UntilAsync(here, SyncedState.Same);
        await _all.Laptop.EditAsync(here, "Two");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change did not arrive.");

        Assert.That(ProjectHistory.IsThere(there), Is.False);
    }

    [Test]
    public async Task A_history_that_cannot_be_had_at_the_moment_comes_the_next_time([Values("bundle", "read-tree")] string command)
    {
        (string here, string there) = await ShareAsync("One");
        await UntilSameAsync(here, there);
        SyncedComputer computer = command == "bundle" ? _all.Laptop : _all.Studio;
        var failed = new TaskCompletionSource();
        computer.Drive.Services.CreateRunner = git => new TestGit.FailingRunner(TestGit.CreateRunner(git), command, () => failed.TrySetResult());
        await EditAsync(_all.Laptop, here, "Two");
        await failed.Task.WaitAsync(TestLimits.Hang);
        computer.Drive.Services.CreateRunner = TestGit.CreateRunner;

        await _all.Studio.Sync.SynchronizeAsync(_all.Studio.Sync.Find(there)!.Id, _all.Laptop.Key, CancellationToken.None);

        await SyncedComputer.UntilAsync(
            () => _all.Studio.Sync.Find(there)!.Commit == _all.Laptop.Sync.Find(here)!.Commit, () => $"{Describe(_all.Laptop, here)}\n{Describe(_all.Studio, there)}");
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("Two"));
    }

    // The history has one name for the project file.
    [Test]
    public async Task A_new_name_of_a_project_comes_with_the_history()
    {
        (string here, string there) = await ShareAsync("One");
        await UntilSameAsync(here, there);
        string renamed = Path.Combine(Path.GetDirectoryName(here)!, "journey.bep");
        File.Move(here, renamed);
        _all.Laptop.Sync.OnMoved(here, renamed);
        await TestGit.CommitAsync(_all.Laptop, renamed, "Another name");

        await _all.Laptop.OpenAsync(renamed);
        await TestGit.CloseAsync(_all.Laptop, renamed);

        string expected = Path.Combine(Path.GetDirectoryName(there)!, "journey.bep");
        await SyncedComputer.UntilAsync(() => _all.Studio.Drive.Services.Projects is [var file] && file == expected, () => _all.Studio.Drive.Services.Projects[0]);
        await AssertVersionsAsync(
            renamed, expected, ["Another name", "beutl: initialize version control"], [$"Another name ({Laptop})", $"beutl: initialize version control ({Laptop})"]);
        Assert.That(await _all.Studio.Sync.BringUpToDateAsync(expected, () => Task.FromResult(true)), Is.EqualTo(expected));
    }

    // The studio has made a history of its own for the copy.
    [Test]
    public async Task Two_histories_become_one()
    {
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        string there = await SendAsync(here);
        await _all.Laptop.UntilAsync(here, SyncedState.Same);
        await TestGit.InitializeAsync(_all.Laptop, here);
        await TestGit.InitializeAsync(_all.Studio, there);
        await EditAsync(_all.Studio, there, "Two");

        await UntilSameAsync(here, there);

        Assert.Multiple(async () =>
        {
            Assert.That(await TestGit.ReadVersionsAsync(_all.Laptop, here), Has.Exactly(1).EqualTo($"Two ({Studio})"));
            Assert.That((await TestGit.ReadVersionsAsync(_all.Laptop, here)).Count(version => version.StartsWith("beutl: initialize", StringComparison.Ordinal)), Is.EqualTo(2));
            Assert.That(await TestGit.ReadChangesAsync(_all.Laptop, here), Is.Empty);
            Assert.That(await TestGit.ReadChangesAsync(_all.Studio, there), Is.Empty);
            Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Two"));
        });
    }

    [Test]
    public async Task Once_nobody_shares_it_the_history_is_that_of_this_computer_again()
    {
        string image = _all.Laptop.Drive.WriteImage("pictures/sea.png", SKColors.Blue);
        string here = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateImage(image), SyncedFolder.CreateText("One"));
        await TestGit.InitializeAsync(_all.Laptop, here);
        string there = await SendAsync(here);
        await SyncedComputer.UntilAsync(() => File.Exists(SyncedFolder.ReadImages(there)[0]), () => "The picture did not arrive.");
        await UntilSameAsync(here, there);

        await _all.Studio.Sync.LeaveAsync(_all.Studio.Sync.Find(there)!.Id, _all.Laptop.Key);

        Assert.That(await TestGit.ReadChangesAsync(_all.Studio, there), Is.EquivalentTo(new[] { "Modified Main/0.belm", "Added resources/sea.png" }));
    }
}
