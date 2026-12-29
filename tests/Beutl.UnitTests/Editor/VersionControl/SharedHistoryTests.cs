using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Beutl.Editor.VersionControl;

namespace Beutl.UnitTests.Editor.VersionControl;

// A project on two computers with one history. The repository of the fixture is that of the laptop, and the studio has a folder of its own.
public class SharedHistoryTests : RealGitTestRepository
{
    private const string Laptop = "Laptop";
    private const string Studio = "Studio PC";
    private const string Document = "Scene/title.belm";

    private string _studio = null!;
    private GitCliVersionControlService _here = null!, _there = null!;

    [SetUp]
    public void SetUpComputers()
    {
        _studio = CreateTemporaryDirectory();
        _here = CreateService(Repository);
        _there = CreateService(repository: null);
    }

    [TearDown]
    public void TearDownComputers()
    {
        _here.Dispose();
        _there.Dispose();
    }

    private GitCliVersionControlService CreateService(RepositoryInfo? repository)
        => new(CreateInstalledLocator(), repository, watcher: null, _ => CreateRunner());

    [Test]
    public async Task A_computer_gets_all_versions_first_and_then_only_the_new_ones()
    {
        await CommitFileAsync("movie.bep", "first", "first");
        await CommitFileAsync("movie.bep", "second", "second");
        Write(_studio, "movie.bep", "second");

        (SharedHistory all, _) = await SendAsync(_here, _there, Laptop, Studio);
        IReadOnlyList<CommitInfo> got = await _there.GetHistoryAsync(0, 10, default);
        bool wasClean = (await _there.GetStatusAsync(default)).IsClean;
        await CommitFileAsync("movie.bep", "third", "third");
        Write(_studio, "movie.bep", "third");
        string bundle = Path.Combine(CreateTemporaryDirectory(), "new");
        SharedHistory? more = await _here.ExportHistoryAsync(bundle, await _there.GetSharedCommitsAsync(default), default);
        string sent = (await CreateRunner().RunAsync(new RepositoryInfo(_studio, _studio), ["bundle", "verify", bundle], GitCommandOptions.Local, default)).Stdout;
        await SendAsync(_here, _there, Laptop, Studio);
        SharedHistory? nothing = await _here.ExportHistoryAsync(bundle, await _there.GetSharedCommitsAsync(default), default);

        Assert.Multiple(async () =>
        {
            Assert.That(all.HasBundle, Is.True);
            Assert.That(got.Select(version => (version.Subject, version.Computer)), Is.EqualTo(new[] { ("second", Laptop), ("first", Laptop) }));
            Assert.That(wasClean, Is.True, "The files that are there already count as those of the version.");
            Assert.That(more!.HasBundle, Is.True);
            Assert.That(sent, Does.Contain("requires"), "It builds on what the other computer has.");
            Assert.That((await GetVersionsAsync(_there)).Select(version => version.Sha), Is.EqualTo((await GetVersionsAsync(_here)).Select(version => version.Sha)));
            Assert.That(nothing!.HasBundle, Is.False);
            Assert.That((await _there.GetStatusAsync(default)).IsClean, Is.True);
        });
    }

    [Test]
    public async Task What_a_computer_has_made_itself_has_no_name_when_it_comes_back()
    {
        await CommitFileAsync("movie.bep", "first", "first");
        Write(_studio, "movie.bep", "first");
        await SendAsync(_here, _there, Laptop, Studio);
        await CommitThereAsync("movie.bep", "second", "from the studio");
        await SendAsync(_there, _here, Studio, Laptop, isTaken: true);
        string other = CreateTemporaryDirectory();
        using GitCliVersionControlService third = CreateService(repository: null);
        Write(other, "movie.bep", "second");
        await SendAsync(_here, third, Laptop, "Third PC", folder: other);

        Assert.Multiple(async () =>
        {
            Assert.That((await GetVersionsAsync(_here)).Select(version => version.Computer), Is.EqualTo(new[] { Studio, null }));
            Assert.That((await GetVersionsAsync(_there)).Select(version => version.Computer), Is.EqualTo(new[] { null, Laptop }));
            Assert.That((await GetVersionsAsync(third)).Select(version => version.Computer), Is.EqualTo(new[] { Studio, Laptop }), "It is that of the one that made it.");
        });
    }

    [Test]
    public async Task The_version_that_nobody_uses_stays_in_the_history([Values] bool isTaken)
    {
        await ShareAsync(("movie.bep", "first"));
        await CommitFileAsync("movie.bep", "laptop", "on the laptop");
        await CommitThereAsync("movie.bep", "studio", "in the studio");
        if (isTaken) Write(_studio, "movie.bep", "laptop");

        await SendAsync(_here, _there, Laptop, Studio, isTaken, isChosen: true);
        IReadOnlyList<CommitInfo> versions = await GetVersionsAsync(_there);
        bool isClean = (await _there.GetStatusAsync(default)).IsClean;
        // The laptop has nothing to decide any more.
        Write(Root, "movie.bep", isTaken ? "laptop" : "studio");
        await SendAsync(_there, _here, Studio, Laptop, isTaken: true);
        string unused = versions.Single(version => version.Subject == (isTaken ? "in the studio" : "on the laptop")).Sha;
        await ((IProjectVersionControlBackend)_here).ExecuteExclusiveAsync(
            transaction => transaction.RestoreProjectTreeAsync(unused, "restore", SnapshotKind.Restore, default), default);

        Assert.Multiple(async () =>
        {
            Assert.That(versions.Select(version => version.Subject), Is.SupersetOf(new[] { "on the laptop", "in the studio", "first" }));
            Assert.That(versions[0].Kind, Is.EqualTo(SnapshotKind.Sync));
            Assert.That(versions[0].UsedComputer, Is.EqualTo(isTaken ? Laptop : null));
            Assert.That(isClean, Is.True);
            Assert.That((await GetVersionsAsync(_here)).Skip(1).Select(version => version.Sha), Is.EqualTo(versions.Select(version => version.Sha)));
            Assert.That((await GetVersionsAsync(_here))[1].UsedComputer, Is.EqualTo(isTaken ? null : Studio));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, "movie.bep")), Is.EqualTo(isTaken ? "studio" : "laptop"));
        });
    }

    [Test]
    public async Task Two_computers_come_to_the_same_version_without_a_user()
    {
        await ShareAsync(("movie.bep", "first"), ("notes.txt", "a"));
        await CommitFileAsync("laptop.txt", "1", "on the laptop");
        await CommitThereAsync("studio.txt", "2", "in the studio");
        string toStudio = Path.Combine(CreateTemporaryDirectory(), "bundle"), toLaptop = toStudio + "2";
        SharedHistory here = (await _here.ExportHistoryAsync(toStudio, await _there.GetSharedCommitsAsync(default), default))!;
        SharedHistory there = (await _there.ExportHistoryAsync(toLaptop, await _here.GetSharedCommitsAsync(default), default))!;

        SharedHistoryJoined? studio = await TakeAsync(_there, here, toStudio, Laptop, Studio, isTaken: null, isChosen: false);
        SharedHistoryJoined? laptop = await TakeAsync(_here, there, toLaptop, Studio, Laptop, isTaken: null, isChosen: false);

        Assert.Multiple(async () =>
        {
            Assert.That(studio!.Commit, Is.EqualTo(laptop!.Commit), "Each one would have something new for the other one for ever.");
            Assert.That((await _here.GetStatusAsync(default)).IsClean && (await _there.GetStatusAsync(default)).IsClean, Is.True);
        });
    }

    // Both computers have the project like this, and one of their clocks is wrong.
    [Test]
    public async Task The_version_that_the_project_is_like_is_used([Values] bool isThere)
    {
        await ShareAsync(("movie.bep", "first"), (Document, Name("a.mp4")));
        await CommitFileAsync(Document, Name("b.mp4"), "on the laptop");
        await CommitThereAsync(Document, Name("c.mp4"), "in the studio");
        string current = Name(isThere ? "c.mp4" : "b.mp4");
        Write(Root, Document, current);
        Write(_studio, Document, current);
        await JoinBothAsync();

        Assert.That((await _here.GetStatusAsync(default)).IsClean, Is.True);
        Assert.That((await _there.GetStatusAsync(default)).IsClean, Is.True);
    }

    // Each Beutl writes its own version into the project file, which does not make it another project.
    [Test]
    public async Task Different_versions_of_Beutl_come_to_the_same_history()
    {
        await ShareAsync(("movie.bep", """{"appVersion":"1.0.0","Name":"a"}"""), (Document, Name("a.mp4")));
        await CommitFileAsync("movie.bep", """{"appVersion":"2.0.0","Name":"a"}""", "on the laptop");
        await CommitThereAsync("movie.bep", """{"appVersion":"2.1.0","Name":"a"}""", "in the studio");

        await JoinBothAsync();
    }

    // The laptop has made a version of something else after that, while it did not know the one of the studio.
    [Test]
    public async Task The_settings_that_the_project_has_are_in_the_version_that_joins_both()
    {
        const string Settings = """{"appVersion":"1.0.0","Name":"new"}""";
        await ShareAsync(("movie.bep", """{"appVersion":"1.0.0","Name":"old"}"""), ("notes.txt", "a"));
        await CommitThereAsync("movie.bep", Settings, "in the studio");
        await CommitFileAsync("notes.txt", "b", "on the laptop");
        await MakeLaterAsync();
        Write(Root, "movie.bep", Settings);

        await JoinBothAsync();

        Assert.That((await _here.GetStatusAsync(default)).Changes.Select(change => change.Path), Has.None.EqualTo("movie.bep"));
        Assert.That((await _there.GetStatusAsync(default)).IsClean, Is.True);
    }

    // Both do it at the same time, without a user.
    private async Task JoinBothAsync()
    {
        string toStudio = Path.Combine(CreateTemporaryDirectory(), "bundle"), toLaptop = toStudio + "2";
        SharedHistory here = (await _here.ExportHistoryAsync(toStudio, await _there.GetSharedCommitsAsync(default), default))!;
        SharedHistory there = (await _there.ExportHistoryAsync(toLaptop, await _here.GetSharedCommitsAsync(default), default))!;

        SharedHistoryJoined? studio = await TakeAsync(_there, here, toStudio, Laptop, Studio, isTaken: null, isChosen: false);
        SharedHistoryJoined? laptop = await TakeAsync(_here, there, toLaptop, Studio, Laptop, isTaken: null, isChosen: false);

        Assert.That(studio!.Commit, Is.EqualTo(laptop!.Commit));
    }

    // Whatever it was that the two did not agree about, it is over the next time.
    [Test]
    public async Task Two_computers_do_not_go_on_joining_the_same_versions()
    {
        await ShareAsync(("movie.bep", "first"), (Document, Name("a.mp4")));
        await CommitFileAsync(Document, Name("b.mp4"), "on the laptop");
        await CommitThereAsync(Document, Name("c.mp4"), "in the studio");
        string toStudio = Path.Combine(CreateTemporaryDirectory(), "bundle"), toLaptop = toStudio + "2";
        SharedHistory here = (await _here.ExportHistoryAsync(toStudio, await _there.GetSharedCommitsAsync(default), default))!;
        SharedHistory there = (await _there.ExportHistoryAsync(toLaptop, await _here.GetSharedCommitsAsync(default), default))!;

        SharedHistoryJoined? studio = await TakeAsync(_there, here, toStudio, Laptop, Studio, isTaken: null, isChosen: false);
        SharedHistoryJoined? laptop = await TakeAsync(_here, there, toLaptop, Studio, Laptop, isTaken: null, isChosen: false);
        Assert.That(studio!.Commit, Is.Not.EqualTo(laptop!.Commit), "Each of them takes its own version for the one that the project is like.");

        await JoinBothAsync();
    }

    [Test]
    public async Task A_document_that_names_a_file_by_its_place_here_is_not_changed()
    {
        await ShareAsync((Document, Name("../../../Videos/clip.mp4")), ("movie.bep", "{}"));
        await _there.WriteSharedFilesAsync(Files(("../../Videos/clip.mp4", "resources/clip.mp4")), default);
        Write(_studio, "resources/clip.mp4", "the clip");
        Write(_studio, Document, Name("../resources/clip.mp4"));

        WorkspaceStatus status = await _there.GetStatusAsync(default);
        CommitResult nothing = await _there.CommitAllAsync("on close", SnapshotKind.Close, default);
        Write(_studio, Document, Name("../resources/clip.mp4", "changed"));
        CommitResult changed = await _there.CommitAllAsync("on close", SnapshotKind.Close, default);

        Assert.Multiple(async () =>
        {
            Assert.That(status.Changes, Is.Empty);
            Assert.That(nothing, Is.TypeOf<CommitResult.NoChanges>());
            Assert.That(changed, Is.TypeOf<CommitResult.Committed>());
            Assert.That(await ShowAsync(_studio, $"HEAD:{Document}"), Is.EqualTo(Name("../../../Videos/clip.mp4", "changed")), "Every computer reads the version.");
            Assert.That(await ShowAsync(_studio, "HEAD", "--name-only", "--format="), Is.EqualTo(Document + "\n"), "The clip is outside the project in the history.");
            Assert.That((await _there.GetStatusAsync(default)).Changes, Is.Empty);
            Assert.That(await File.ReadAllTextAsync(Path.Combine(_studio, Document)), Is.EqualTo(Name("../resources/clip.mp4", "changed")));
        });
    }

    [Test]
    public async Task Whatever_Git_has_written_gets_the_names_of_this_computer()
    {
        await ShareAsync((Document, Name("../../../Videos/clip.mp4", "first")), ("movie.bep", "{}"));
        await _there.WriteSharedFilesAsync(Files(("../../Videos/clip.mp4", "resources/clip.mp4")), default);
        Write(_studio, Document, Name("../resources/clip.mp4", "first"));
        string first = (await GetVersionsAsync(_there))[0].Sha;
        Write(_studio, Document, Name("../resources/clip.mp4", "second"));
        await _there.CommitAllAsync("second", SnapshotKind.Manual, default);

        await RunAsync(service => service.CreateBranchAsync("other", first, default));
        await RunAsync(service => service.SwitchBranchAsync("main", default));
        await _there.PutOwnNamesAsync(default);
        string afterSwitch = await File.ReadAllTextAsync(Path.Combine(_studio, Document));
        await RunAsync(service => service.SwitchBranchAsync("other", default));
        await RunAsync(service => service.SwitchBranchAsync("main", default));
        await RunAsync(service => service.RestoreProjectTreeAsync(first, "restore", SnapshotKind.Restore, default));
        bool isAny = await _there.PutOwnNamesAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(afterSwitch, Is.EqualTo(Name("../resources/clip.mp4", "second")));
            Assert.That(isAny, Is.True);
            Assert.That(await File.ReadAllTextAsync(Path.Combine(_studio, Document)), Is.EqualTo(Name("../resources/clip.mp4", "first")));
            Assert.That((await _there.GetStatusAsync(default)).Changes, Is.Empty);
        });

        Task RunAsync(Func<IProjectVersionControlTransaction, Task> operation) => ((IProjectVersionControlBackend)_there).ExecuteExclusiveAsync(async transaction =>
        {
            await operation(transaction);
            return true;
        }, default);
    }

    [Test]
    public async Task A_file_that_is_still_on_its_way_is_not_deleted()
    {
        await CommitFileAsync("resources/a clip [1].mp4", "clip", "clip");
        await CommitFileAsync("movie.bep", "first", "first");
        Write(_studio, "movie.bep", "first");
        await SendAsync(_here, _there, Laptop, Studio, isOwn: _ => true);
        await _there.WriteSharedFilesAsync(new SharedHistoryFiles(new Dictionary<string, string>(), [], ["resources/a clip [1].mp4"]), default);

        WorkspaceStatus status = await _there.GetStatusAsync(default);
        Write(_studio, "movie.bep", "second");
        await _there.CommitAllAsync("second", SnapshotKind.Close, default);

        Assert.Multiple(async () =>
        {
            Assert.That(status.Changes, Is.Empty);
            Assert.That(await ShowAsync(_studio, "HEAD", "--name-status", "--format="), Is.EqualTo("M\tmovie.bep\n"));
        });
    }

    [Test]
    public async Task Files_that_are_no_part_of_the_project_come_with_the_history()
    {
        await ShareAsync(("movie.bep", "first"), ("notes.txt", "1"), ("own.txt", "1"), ("old.txt", "1"));
        bool wasThere = File.Exists(Path.Combine(_studio, "notes.txt"));
        Write(_studio, "own.txt", "the studio's");
        await CommitFileAsync("movie.bep", "second", "second");
        File.Delete(Path.Combine(Root, "old.txt"));
        await CommitFileAsync("notes.txt", "2", "notes");
        await CommitFileAsync("own.txt", "2", "own");
        await RunGitAsync("commit", "-am", "old");
        Write(_studio, "movie.bep", "second");
        await SendAsync(_here, _there, Laptop, Studio, isTaken: true, isOwn: path => path == "movie.bep");

        Assert.Multiple(async () =>
        {
            Assert.That(wasThere, Is.True);
            Assert.That(await File.ReadAllTextAsync(Path.Combine(_studio, "notes.txt")), Is.EqualTo("2"));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(_studio, "own.txt")), Is.EqualTo("the studio's"), "Somebody has changed it here.");
            Assert.That(File.Exists(Path.Combine(_studio, "old.txt")), Is.False);
            Assert.That((await _there.GetStatusAsync(default)).Changes.Select(change => change.Path), Is.EqualTo(new[] { "own.txt" }));
        });
    }

    [Test]
    public async Task What_the_other_computer_has_not_recorded_yet_is_unrecorded_here()
    {
        await CommitFileAsync(Document, "{}", "title");
        await CommitFileAsync("movie.bep", "first", "first");
        File.Delete(Path.Combine(Root, Document));
        Write(Root, "movie.bep", "second");
        Write(_studio, "movie.bep", "second");
        await SendAsync(_here, _there, Laptop, Studio, isTaken: true, isOwn: path => path == "movie.bep");

        Assert.Multiple(async () =>
        {
            Assert.That(File.Exists(Path.Combine(_studio, Document)), Is.False, "The scene would take the element in again.");
            Assert.That((await _there.GetStatusAsync(default)).Changes.Select(change => (change.Path, change.Status)),
                Is.EquivalentTo((await _here.GetStatusAsync(default)).Changes.Select(change => (change.Path, change.Status))));
        });
    }

    [Test]
    public async Task Media_in_Git_LFS_are_still_to_come()
    {
        string old = await CommitPointerAsync("clip.mp4", "old"), current = await CommitPointerAsync("clip.mp4", "current");
        Write(_studio, "movie.bep", "x");
        (SharedHistory history, SharedHistoryJoined? joined) = await SendAsync(_here, _there, Laptop, Studio);
        SharedHistoryMedia[] missing = await FindMissingMediaAsync();
        string place = (await _there.FindMediaAsync(default)).Single(media => media.Value.Sha256 == old).Key;
        Directory.CreateDirectory(Path.GetDirectoryName(place)!);
        await File.WriteAllTextAsync(place, "old");

        Assert.Multiple(async () =>
        {
            Assert.That(history.UsesLfs, Is.True, "No rule says so any more, and the versions still need Git LFS.");
            Assert.That(joined!.Missing, Is.EqualTo(new Dictionary<string, SharedHistoryMedia> { ["clip.mp4"] = new(current, 7) }));
            Assert.That(File.Exists(Path.Combine(_studio, "clip.mp4")), Is.False, "A pointer is no video.");
            Assert.That(missing.Select(media => media.Sha256), Is.EquivalentTo(new[] { old, current }));
            Assert.That((await FindMissingMediaAsync()).Select(media => media.Sha256), Is.EqualTo(new[] { current }));
        });
    }

    [Test]
    public async Task Versions_that_were_combined_on_one_computer_do_not_come_back_from_the_other_one([Values] bool isThere)
    {
        await CommitFileAsync("movie.bep", "first", "first");
        await CommitFileAsync("movie.bep", "second", "second");
        string second = (await GetVersionsAsync(_here))[0].Sha;
        await CommitFileAsync("movie.bep", "third", "third");
        Write(_studio, "movie.bep", "third");
        await SendAsync(_here, _there, Laptop, Studio);
        await ((IProjectVersionControlBackend)_here).ExecuteExclusiveAsync(async transaction =>
        {
            await transaction.PreviewCombineHistoryAsync(second, fetch: false, progress: null, default);
            await transaction.CombineHistoryAsync(second, default);
            await transaction.PublishCombinedHistoryAsync(progress: null, default);
            return true;
        }, default);
        // The other one has gone on meanwhile.
        if (isThere) await CommitThereAsync("movie.bep", "fourth", "fourth");
        if (isThere) Write(Root, "movie.bep", "fourth");

        if (isThere) await SendAsync(_there, _here, Studio, Laptop, isTaken: true);
        await SendAsync(_here, _there, Laptop, Studio, isTaken: isThere ? null : true);

        Assert.Multiple(async () =>
        {
            IReadOnlyList<CommitInfo> versions = await GetVersionsAsync(_there);
            Assert.That(versions, Has.Count.EqualTo(isThere ? 3 : 2));
            Assert.That(versions.Select(version => version.Subject), Does.Not.Contain("first"));
            Assert.That((await GetVersionsAsync(_here)).Select(version => version.Sha), Is.EqualTo(versions.Select(version => version.Sha)));
            Assert.That((await _there.GetStatusAsync(default)).IsClean, Is.True);
        });
    }

    [Test]
    public async Task The_project_goes_on_in_the_branch_of_the_other_computer()
    {
        await ShareAsync(("movie.bep", "first"));
        await RunGitAsync("switch", "-c", "trailer");
        await CommitFileAsync("movie.bep", "trailer", "trailer");
        Write(_studio, "movie.bep", "trailer");
        await SendAsync(_here, _there, Laptop, Studio, isTaken: true);

        Assert.Multiple(async () =>
        {
            Assert.That((await _there.GetSharedTipAsync(default))!.Branch, Is.EqualTo("trailer"));
            Assert.That((await _there.GetBranchesAsync(default)).Select(branch => branch.Name), Is.EquivalentTo(new[] { "main", "trailer" }));
            Assert.That((await _there.GetStatusAsync(default)).IsClean, Is.True);
        });
    }

    // The user works in several branches, and goes on in one of them on the other computer.
    [Test]
    public async Task Another_branch_does_not_become_part_of_this_one()
    {
        await ShareAsync(("movie.bep", "first"));
        await RunStudioAsync("switch", "-q", "-c", "trailer");
        await CommitThereAsync("movie.bep", "trailer", "trailer");
        await CommitFileAsync("notes.txt", "a", "on the laptop");
        Write(Root, "movie.bep", "trailer");

        await SendAsync(_there, _here, Studio, Laptop, isTaken: true);
        await SendAsync(_here, _there, Laptop, Studio, isTaken: false);

        foreach (GitCliVersionControlService computer in new[] { _here, _there })
        {
            Assert.That((await computer.GetSharedTipAsync(default))!.Branch, Is.EqualTo("trailer"));
            Assert.That((await GetVersionsAsync(computer)).Select(version => version.Subject), Is.EqualTo(new[] { "trailer", "first" }));
            Assert.That((await computer.GetStatusAsync(default)).IsClean, Is.True);
        }

        Assert.That(await ReadBranchAsync(Root, "main"), Is.EqualTo("on the laptop"));
        Assert.That(await ReadBranchAsync(_studio, "main"), Is.EqualTo("on the laptop"));
    }

    [Test]
    public async Task Branches_that_nobody_has_open_keep_the_versions_of_both()
    {
        await ShareAsync(("movie.bep", "first"));
        foreach ((string folder, string text) in new[] { (Root, "of the laptop"), (_studio, "of the studio") })
        {
            await RunAsync(folder, "switch", "-q", "-c", "trailer");
            Write(folder, "movie.bep", text);
            await RunAsync(folder, "-c", "user.name=a", "-c", "user.email=a@example.com", "commit", "-q", "-a", "-m", text);
            await RunAsync(folder, "switch", "-q", "main");
        }

        string toStudio = Path.Combine(CreateTemporaryDirectory(), "bundle"), toLaptop = toStudio + "2";
        SharedHistory here = (await _here.ExportHistoryAsync(toStudio, await _there.GetSharedCommitsAsync(default), default))!;
        SharedHistory there = (await _there.ExportHistoryAsync(toLaptop, await _here.GetSharedCommitsAsync(default), default))!;
        await TakeAsync(_there, here, toStudio, Laptop, Studio, isTaken: null, isChosen: false);
        await TakeAsync(_here, there, toLaptop, Studio, Laptop, isTaken: null, isChosen: false);

        Assert.That((await _here.GetSharedTipAsync(default))!.Branch, Is.EqualTo("main"));
        Assert.That((await GetVersionsAsync(_here)).Select(version => version.Subject), Is.EqualTo(new[] { "first" }));
        string joined = await RunAsync(Root, "rev-parse", "trailer");
        Assert.That(await RunAsync(_studio, "rev-parse", "trailer"), Is.EqualTo(joined));
        Assert.That((await RunAsync(Root, "log", "--format=%s", "trailer")).Split('\n'), Is.SupersetOf(new[] { "of the laptop", "of the studio", "first" }));
    }

    private async Task<string> RunAsync(string folder, params string[] arguments)
        => (await CreateRunner().RunAsync(new RepositoryInfo(folder, folder), arguments, GitCommandOptions.Local, default)).Stdout.Trim();

    private Task<string> RunStudioAsync(params string[] arguments) => RunAsync(_studio, arguments);

    // What its last version says.
    private Task<string> ReadBranchAsync(string folder, string branch) => RunAsync(folder, "log", "-1", "--format=%s", branch);

    // Nobody has given that one to the other computer.
    [Test]
    public async Task A_history_with_another_project_stays_here()
    {
        await CommitFileAsync("movie.bep", "first", "first");
        await CommitFileAsync("other/private.bep", "first", "another one");

        Assert.That(await _here.ExportHistoryAsync(Path.Combine(CreateTemporaryDirectory(), "bundle"), [], default), Is.Null);
    }

    [Test]
    public async Task Only_the_repository_of_a_project_alone_is_shared()
    {
        await CommitFileAsync("films/movie.bep", "first", "first");
        using GitCliVersionControlService nested = CreateService(new RepositoryInfo(Root, Path.Combine(Root, "films")));
        SharedHistoryTip? own = await _here.GetSharedTipAsync(default), other = await nested.GetSharedTipAsync(default);
        await RunGitAsync("switch", "--detach");

        Assert.Multiple(async () =>
        {
            Assert.That(own!.Branch, Is.EqualTo("main"));
            Assert.That(other, Is.Null, "The rest of the repository would go along.");
            Assert.That(await _here.GetSharedTipAsync(default), Is.Null, "Nothing would lead to the versions on the other computer.");
        });
    }

    // It decides which files the project may give away, so it does not depend on what the other computer says.
    [Test]
    public async Task What_another_computer_has_written_stays_its_own([Values] bool isClaimed)
    {
        await ShareAsync(("movie.bep", "first"), (Document, Name("a.mp4")), ("Scene/other.belm", Name("a.mp4")));
        await CommitThereAsync(Document, Name("b.mp4"), "in the studio");
        await CommitFileAsync("Scene/other.belm", Name("c.mp4"), "on the laptop");
        Write(Root, Document, Name("b.mp4"));
        string bundle = Path.Combine(CreateTemporaryDirectory(), "bundle");
        SharedHistory history = (await _there.ExportHistoryAsync(bundle, await _here.GetSharedCommitsAsync(default), default))!;
        // It says that the laptop has made it.
        if (isClaimed) history = history with { Computers = new Dictionary<string, string> { [history.Commit] = Laptop } };
        await TakeAsync(_here, history, bundle, Studio, Laptop, isTaken: true, isChosen: false);
        IReadOnlySet<string> merged = await _here.FindDocumentsOfOthersAsync(default);
        IReadOnlyList<CommitInfo> versions = await GetVersionsAsync(_here);
        await CommitFileAsync(Document, Name("b.mp4", "changed"), "changed on the laptop");
        IReadOnlySet<string> changed = await _here.FindDocumentsOfOthersAsync(default);
        await CommitFileAsync(Document, Name("b.mp4"), "back again");

        Assert.Multiple(async () =>
        {
            Assert.That(merged, Is.EqualTo(new[] { Document }));
            Assert.That(versions.Single(version => version.Subject == "in the studio").Computer, Is.EqualTo(isClaimed ? null : Studio));
            Assert.That(changed, Is.Empty);
            Assert.That(await _here.FindDocumentsOfOthersAsync(default), Is.EqualTo(new[] { Document }), "Nobody writes a document by bringing it back.");
        });
    }

    // It has names that only this computer has for its files, and looks changed when they are taken for those.
    [Test]
    public async Task A_document_of_another_computer_with_names_of_this_one_stays_its_own([Values] bool isWrittenByGit)
    {
        await ShareAsync(("movie.bep", "first"), (Document, Name("../a.mp4")));
        SharedHistoryFiles files = Files(("../Videos/clip.mp4", "resources/clip.mp4"));
        await _here.WriteSharedFilesAsync(files, default);
        await CommitThereAsync(Document, Name("../resources/clip.mp4", "../../Videos/clip.mp4"), "in the studio");
        byte[] document = await File.ReadAllBytesAsync(Path.Combine(_studio, Document));
        await File.WriteAllBytesAsync(Path.Combine(Root, Document), isWrittenByGit ? document : files.ToThisComputer(Document, document));

        await SendAsync(_there, _here, Studio, Laptop, isTaken: true);

        Assert.That(await _here.FindDocumentsOfOthersAsync(default), Is.EqualTo(new[] { Document }));
    }

    // Who has made the versions is in a file of its own.
    [Test]
    public async Task Without_what_is_known_of_the_computers_no_version_counts_as_one_of_this_one()
    {
        await ShareAsync(("movie.bep", "first"), (Document, Name("a.mp4")));
        await CommitThereAsync(Document, Name("b.mp4"), "in the studio");
        Write(Root, Document, Name("b.mp4"));
        await SendAsync(_there, _here, Studio, Laptop, isTaken: true);
        await File.WriteAllTextAsync(Path.Combine(Root, ".git", SharedHistoryComputers.Path), "{");

        IReadOnlySet<string> lost = await _here.FindDocumentsOfOthersAsync(default);
        await CommitFileAsync(Document, Name("c.mp4"), "on the laptop");

        Assert.That(lost, Is.EquivalentTo(new[] { "movie.bep", Document }));
        Assert.That(await _here.FindDocumentsOfOthersAsync(default), Is.EqualTo(new[] { "movie.bep" }));
        Assert.That((await GetVersionsAsync(_here)).Select(version => version.Computer), Is.All.Null, "The names are lost.");
    }

    // What is written to such a place would go to where the link leads.
    [Test]
    public async Task A_history_with_a_link_is_not_shared([Values] bool isGiven)
    {
        await ShareAsync(("movie.bep", "first"));
        SharedHistoryTip? before = await _here.GetSharedTipAsync(default);
        string folder = isGiven ? Root : _studio;
        var repository = new RepositoryInfo(folder, folder);
        Write(folder, "target", "/etc");
        string blob = (await CreateRunner().RunAsync(repository, ["hash-object", "-w", "target"], GitCommandOptions.Local, default)).Stdout.Trim();
        File.Delete(Path.Combine(folder, "target"));
        await CreateRunner().RunAsync(repository, ["update-index", "--add", "--cacheinfo", $"120000,{blob},Scene"], GitCommandOptions.Local, default);
        await CreateRunner().RunAsync(repository, ["-c", "user.name=a", "-c", "user.email=a@example.com", "commit", "-m", "link"], GitCommandOptions.Local, default);
        string bundle = Path.Combine(CreateTemporaryDirectory(), "bundle");

        if (isGiven)
        {
            Assert.That(await _here.ExportHistoryAsync(bundle, [], default), Is.Null);
            return;
        }

        // The other computer does not mind.
        string commit = (await CreateRunner().RunAsync(repository, ["rev-parse", "HEAD"], GitCommandOptions.Local, default)).Stdout.Trim();
        await CreateRunner().RunAsync(repository, ["bundle", "create", bundle, "--branches"], GitCommandOptions.Local, default);
        var history = new SharedHistory(commit, "main", new Dictionary<string, string> { ["main"] = commit }, HasBundle: true, UsesLfs: false, [], new Dictionary<string, string>());

        Assert.That(await TakeAsync(_here, history, bundle, Studio, Laptop, isTaken: true, isChosen: false), Is.Null);
        Assert.That((await _here.GetSharedTipAsync(default))!.Commit, Is.EqualTo(before!.Commit));
        Assert.That(File.Exists(Path.Combine(Root, "Scene")), Is.False);
    }

    [Test]
    public async Task Nothing_is_replaced_while_nobody_knows_what_has_changed_here()
    {
        await ShareAsync(("movie.bep", "first"), ("notes.txt", "a"), ("old.txt", "a"));
        await CommitThereAsync("notes.txt", "b", "in the studio");
        File.Delete(Path.Combine(_studio, "old.txt"));
        await _there.CommitAllAsync("without the old one", SnapshotKind.Manual, default);
        Write(Root, "notes.txt", "here");
        string bundle = Path.Combine(CreateTemporaryDirectory(), "bundle");
        SharedHistory history = (await _there.ExportHistoryAsync(bundle, await _here.GetSharedCommitsAsync(default), default))!;
        await _here.ImportHistoryAsync(bundle, "computer", Studio, history.Computers, Laptop, default);

        await _here.JoinHistoryAsync(
            new SharedHistoryJoin(history.Commit, history.Branch, history.Branches, IsTaken: true, IsChosen: false, static path => path == "movie.bep", Changed: null, history.Deleted),
            "computer", default);

        Assert.Multiple(async () =>
        {
            Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, "notes.txt")), Is.EqualTo("here"));
            Assert.That(File.Exists(Path.Combine(Root, "old.txt")), Is.True);
            Assert.That((await GetVersionsAsync(_here))[0].Subject, Is.EqualTo("without the old one"));
        });
    }

    // The user has made the repository, and has not told Beutl to record versions.
    [Test]
    public async Task A_history_that_is_not_one_of_Beutl_stays_here()
    {
        await base.CommitFileAsync("movie.bep", "first", "first");
        string bundle = Path.Combine(CreateTemporaryDirectory(), "bundle");

        Assert.That(await _here.GetSharedTipAsync(default), Is.Null);
        Assert.That(await _here.ExportHistoryAsync(bundle, [], default), Is.Null);
        Assert.That(File.Exists(bundle), Is.False);
    }

    // On Windows nobody can replace a file that another program has open.
    [Test]
    public async Task Nothing_has_changed_when_a_file_cannot_be_written()
    {
        await ShareAsync(("movie.bep", "first"), ("notes.txt", "a"));
        await CommitThereAsync("notes.txt", "b", "in the studio");
        SharedHistoryTip before = (await _here.GetSharedTipAsync(default))!;
        using var here = new GitCliVersionControlService(CreateInstalledLocator(), Repository, watcher: null, _ => new FailingRunner(CreateRunner(), "checkout-index"));

        Assert.That(async () => await SendAsync(_there, here, Studio, Laptop, isTaken: true), Throws.InstanceOf<GitOperationException>());

        Assert.That(await _here.GetSharedTipAsync(default), Is.EqualTo(before));
        Assert.That((await _here.GetStatusAsync(default)).IsClean, Is.True);
        // It works with the next version.
        await CommitThereAsync("notes.txt", "c", "again");
        await SendAsync(_there, _here, Studio, Laptop, isTaken: true);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, "notes.txt")), Is.EqualTo("c"));
        Assert.That((await GetVersionsAsync(_here)).Select(version => version.Subject), Is.EqualTo(new[] { "again", "in the studio", "first" }));
    }

    private sealed class FailingRunner(IGitCliRunner runner, string command) : IGitCliRunner
    {
        public Task<GitCommandResult> RunAsync(
            RepositoryInfo repository, IReadOnlyList<string> arguments, GitCommandOptions options, CancellationToken cancellationToken, IProgress<string>? stderrProgress = null)
            => arguments.Contains(command) ? throw new GitOperationException(1, "error: unable to unlink old 'notes.txt'") : runner.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);

        public RepositoryLockInfo? GetRecoverableRepositoryLock(RepositoryInfo repository) => runner.GetRecoverableRepositoryLock(repository);
    }

    [TestCase("notes/b/a.txt", "notes")]
    [TestCase("notes", "notes/b/a.txt")]
    public async Task A_file_can_take_the_place_of_a_folder(string before, string after)
    {
        await ShareAsync(("movie.bep", "first"), (before, "a"));
        string folder = Path.Combine(_studio, "notes");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        else File.Delete(folder);
        await CommitThereAsync(after, "b", "in the studio");

        await SendAsync(_there, _here, Studio, Laptop, isTaken: true);

        Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, after)), Is.EqualTo("b"));
        Assert.That((await _here.GetStatusAsync(default)).IsClean, Is.True);
    }

    // Git would clear its way otherwise.
    [TestCase("notes")]
    [TestCase("notes/a.txt")]
    [TestCase("cache.bin")]
    public async Task What_is_here_and_in_no_version_stays(string own)
    {
        await ShareAsync(("movie.bep", "first"));
        await File.WriteAllTextAsync(Path.Combine(Root, ".git", "info", "exclude"), "*.bin\nnotes\n");
        Write(Root, own, "mine");
        await CommitThereAsync(own switch { "notes" => "notes/b.txt", "notes/a.txt" => "notes", _ => own }, "theirs", "in the studio");

        await SendAsync(_there, _here, Studio, Laptop, isTaken: true);

        Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, own)), Is.EqualTo("mine"));
        Assert.That((await GetVersionsAsync(_here))[0].Subject, Is.EqualTo("in the studio"));
    }

    // Another program uses the repository, or this system does not know such a name.
    [Test]
    public async Task Nothing_has_changed_when_the_history_cannot_be_taken_in([Values] bool isInUse)
    {
        await ShareAsync(("movie.bep", "first"), ("notes.txt", "a"));
        SharedHistoryTip before = (await _here.GetSharedTipAsync(default))!;
        string commit;
        string bundle = Path.Combine(CreateTemporaryDirectory(), "bundle");
        var there = new RepositoryInfo(_studio, _studio);
        if (isInUse)
        {
            await CommitThereAsync("notes.txt", "b", "in the studio");
            await File.WriteAllTextAsync(Path.Combine(Root, ".git", "index.lock"), "");
        }
        else
        {
            // No Git takes a file with such a name in, and some systems do not take others.
            string blob = (await CreateRunner().RunAsync(there, ["rev-parse", "HEAD:notes.txt"], GitCommandOptions.Local, default)).Stdout.Trim();
            string hooks = await MakeTreeAsync($"100644 blob {blob}\tpost-commit\n"), git = await MakeTreeAsync($"040000 tree {hooks}\thooks\n");
            string tree = await MakeTreeAsync($"100644 blob {blob}\tmovie.bep\n040000 tree {git}\t.git\n");
            commit = (await CreateRunner().RunAsync(
                there, ["-c", "user.name=a", "-c", "user.email=a@example.com", "commit-tree", tree, "-p", "HEAD", "-m", "in the studio\n\nBeutl-Snapshot: manual"], GitCommandOptions.Local, default)).Stdout.Trim();
            await CreateRunner().RunAsync(there, ["update-ref", "HEAD", commit], GitCommandOptions.Local, default);
        }

        commit = (await CreateRunner().RunAsync(there, ["rev-parse", "HEAD"], GitCommandOptions.Local, default)).Stdout.Trim();
        await CreateRunner().RunAsync(there, ["bundle", "create", bundle, "--branches"], GitCommandOptions.Local, default);
        var history = new SharedHistory(commit, "main", new Dictionary<string, string> { ["main"] = commit }, HasBundle: true, UsesLfs: false, [], new Dictionary<string, string>());

        Assert.That(async () => await TakeAsync(_here, history, bundle, Studio, Laptop, isTaken: true, isChosen: false), Throws.InstanceOf<GitOperationException>());
        File.Delete(Path.Combine(Root, ".git", "index.lock"));

        Assert.Multiple(async () =>
        {
            Assert.That(await _here.GetSharedTipAsync(default), Is.EqualTo(before));
            Assert.That((await _here.GetStatusAsync(default)).IsClean, Is.True);
            Assert.That(File.Exists(Path.Combine(Root, ".git", "hooks", "post-commit")), Is.False);
        });

        async Task<string> MakeTreeAsync(string entries)
            => (await CreateRunner().RunAsync(there, ["mktree"], GitCommandOptions.Local with { StandardInput = entries }, default)).Stdout.Trim();
    }

    [TestCase("../../Videos/clip.mp4", "Scene/title.belm", "../Videos/clip.mp4")]
    [TestCase("../resources/clip.mp4", "Scene/title.belm", "resources/clip.mp4")]
    [TestCase("../../../clip.mp4", "Scene/title.belm", "../../clip.mp4")]
    [TestCase("file:///D:/clip.mp4", "Scene/title.belm", "file:///D:/clip.mp4")]
    [TestCase("../clip.mp4", "movie.bep", "../clip.mp4")]
    [TestCase("clip.mp4", "Scene/title.belm", "Scene/clip.mp4")]
    [TestCase("/Volumes/Media/clip.mp4", "Scene/title.belm", "/Volumes/Media/clip.mp4")]
    public void References_are_seen_from_the_folder_of_the_project(string reference, string document, string expected)
    {
        string[] folders = document.Split('/')[..^1];
        string? seen = ProjectReference.SeenFromProject(reference, folders);

        Assert.That(seen, Is.EqualTo(expected));
        Assert.That(ProjectReference.SeenFromDocument(seen!, folders), Is.EqualTo(reference));
    }

    // ---- what the tests are made of

    // As Beutl makes them.
    private new Task CommitFileAsync(string path, string text, string message) => base.CommitFileAsync(path, text, message + "\n\nBeutl-Snapshot: manual");

    private static string Name(string file, string text = "") => $$"""{"Source":"{{file}}","Text":"{{text}}"}""";

    private static SharedHistoryFiles Files(params (string There, string Here)[] references)
        => new(references.ToDictionary(reference => reference.There, reference => reference.Here), [.. references.Select(reference => reference.Here)], []);

    private static void Write(string folder, string path, string text)
    {
        string file = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    // The last version of the laptop is a minute younger than it was.
    private async Task MakeLaterAsync()
    {
        string commit = (await RunGitAsync("cat-file", "commit", "HEAD")).Stdout;
        string later = Regex.Replace(commit, @"^(committer .* )(\d+)(?= )", match => $"{match.Groups[1].Value}{long.Parse(match.Groups[2].Value) + 60}", RegexOptions.Multiline);
        string id = (await Runner.RunAsync(Repository, ["hash-object", "-t", "commit", "-w", "--stdin"], GitCommandOptions.Local with { StandardInput = later }, default)).Stdout.Trim();
        await RunGitAsync("update-ref", "HEAD", id);
    }

    private async Task<SharedHistoryMedia[]> FindMissingMediaAsync() => [.. (await _there.FindMediaAsync(default)).Where(media => !File.Exists(media.Key)).Select(media => media.Value)];

    // What Git LFS would have made of the file. Returns the hash of its contents.
    private async Task<string> CommitPointerAsync(string path, string text)
    {
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        await CommitFileAsync(path, $"version https://git-lfs.github.com/spec/v1\noid sha256:{hash}\nsize {text.Length}\n", text);
        return hash;
    }

    private async Task CommitThereAsync(string path, string text, string message)
    {
        Write(_studio, path, text);
        await _there.CommitAllAsync(message, SnapshotKind.Manual, default);
    }

    // The studio has the files with the same version.
    private async Task ShareAsync(params (string Path, string Text)[] files)
    {
        foreach ((string path, string text) in files)
        {
            Write(Root, path, text);
            Write(_studio, path, text);
        }

        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "first\n\nBeutl-Snapshot: manual");
        await SendAsync(_here, _there, Laptop, Studio);
    }

    private async Task<(SharedHistory History, SharedHistoryJoined? Joined)> SendAsync(
        GitCliVersionControlService from, GitCliVersionControlService to, string sender, string receiver, bool? isTaken = true, bool isChosen = false,
        Func<string, bool>? isOwn = null, string? folder = null)
    {
        if (to.Repository is null) await to.CreateSharedRepositoryAsync(folder ?? _studio, "main", default);
        string bundle = Path.Combine(CreateTemporaryDirectory(), "bundle");
        SharedHistory history = (await from.ExportHistoryAsync(bundle, await to.GetSharedCommitsAsync(default), default))!;
        return (history, await TakeAsync(to, history, bundle, sender, receiver, isTaken, isChosen, isOwn));
    }

    private static async Task<SharedHistoryJoined?> TakeAsync(
        GitCliVersionControlService to, SharedHistory history, string bundle, string sender, string receiver, bool? isTaken, bool isChosen,
        Func<string, bool>? isOwn = null)
    {
        WorkspaceStatus before = await to.GetStatusAsync(default);
        if (history.HasBundle) await to.ImportHistoryAsync(bundle, "computer", sender, history.Computers, receiver, default);
        return await to.JoinHistoryAsync(
            new SharedHistoryJoin(
                history.Commit, history.Branch, history.Branches, isTaken, isChosen, isOwn ?? (path => path == "movie.bep"),
                before.Changes.Select(change => change.Path).Where(path => path != "movie.bep").ToHashSet(), history.Deleted),
            "computer", default);
    }

    private static Task<IReadOnlyList<CommitInfo>> GetVersionsAsync(GitCliVersionControlService service) => service.GetHistoryAsync(0, 50, default);

    private async Task<string> ShowAsync(string folder, params string[] arguments)
        => (await CreateRunner().RunAsync(new RepositoryInfo(folder, folder), ["show", .. arguments], GitCommandOptions.Local, default)).Stdout;
}
