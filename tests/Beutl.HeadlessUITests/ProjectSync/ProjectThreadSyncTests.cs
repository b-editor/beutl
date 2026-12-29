using Beutl.Agents;
using Beutl.Services.ProjectSync;
using SkiaSharp;

namespace Beutl.HeadlessUITests.ProjectSync;

// The conversations with agents about a project that two computers keep the same.
[TestFixture]
public sealed class ProjectThreadSyncTests
{
    private const string Laptop = "MacBook Air";
    private const string Studio = "Studio PC";

    private SyncedComputers _all = null!;

    [SetUp]
    public async Task SetUp()
    {
        _all = await SyncedComputers.StartAsync();
        foreach (SyncedComputer computer in new[] { _all.Laptop, _all.Studio }) computer.Drive.Services.Name = computer.Name;
    }

    [TearDown]
    public async Task TearDown() => await _all.DisposeAsync();

    private static AgentThreadStore Threads(SyncedComputer computer) => computer.Drive.Services.Threads;

    // The user says something, and the agent answers it.
    private static async Task SayAsync(SyncedComputer computer, string file, Guid thread, string text, params AgentUserAttachment[] attachments)
    {
        Guid turn = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if ((await Threads(computer).GetAsync(file, thread))!.ContinuesOn is { } name) await Threads(computer).ContinueHereAsync(file, new AgentThreadMoved(thread, null, now, name), default);
        foreach (AgentTimelineEvent entry in new AgentTimelineEvent[]
                 {
                     new AgentTurnStarted(thread, turn, now), new AgentUserMessage(thread, turn, now, text, attachments.Length > 0 ? attachments : null),
                     new AgentSessionStateChanged(thread, turn, now, AgentSessionState.Open, $"session of {computer.Name}"),
                     new AgentAssistantMessageCompleted(thread, turn, now, $"{text}: done"), new AgentTurnCompleted(thread, turn, now),
                 })
            await Threads(computer).AppendAsync(file, entry);
    }

    private static async Task<Guid> BeginAsync(SyncedComputer computer, string file, string title, string text)
    {
        AgentThreadMetadata thread = await Threads(computer).CreateAsync(file, "claude-code", title, AgentPermissionMode.Auto);
        await SayAsync(computer, file, thread.Id, text);
        return thread.Id;
    }

    // The threads as the user sees them, each with what was said in it.
    private static async Task<string[]> ReadAsync(SyncedComputer computer, string file)
    {
        var threads = new List<string>();
        foreach (AgentThreadMetadata thread in (await Threads(computer).ListAsync(file)).OrderBy(thread => thread.Title, StringComparer.Ordinal))
        {
            IEnumerable<string> said = (await Threads(computer).ReadTimelineAsync(file, thread.Id)).Select(entry => entry switch
            {
                AgentUserMessage message => message.Text,
                AgentThreadMoved moved => $"[{moved.Computer}]",
                _ => null,
            }).OfType<string>();
            threads.Add($"{thread.Title}: {string.Join(" ", said)}");
        }

        return [.. threads];
    }

    private async Task<(string Here, string There)> ShareAsync(string here)
    {
        await _all.Laptop.Sync.SendAsync(here, _all.Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => _all.Studio.HasProjects(1), () => "The project did not arrive.");
        string there = _all.Studio.Drive.Services.Projects[0];
        await UntilSameAsync(here, there);
        return (here, there);
    }

    private async Task UntilSameAsync(string here, string there)
    {
        await SyncedComputer.UntilAsync(
            () => _all.Laptop.Sync.Find(here) is { } laptop && _all.Studio.Sync.Find(there) is { } studio && ThreadMerge.GetHash(laptop.Threads) == ThreadMerge.GetHash(studio.Threads)
                && laptop.Partners.Values.Concat(studio.Partners.Values).All(partner => partner.Parts is null),
            () => $"{Describe(_all.Laptop, here)}\n{Describe(_all.Studio, there)}");
    }

    private static string Describe(SyncedComputer computer, string file) => computer.Sync.Find(file) is not { } project ? $"{computer.Name}: no project"
        : $"{computer.Name}: {string.Join("; ", project.Threads.Select(thread => $"{thread.Key} {thread.Value.Hash} {string.Join(",", thread.Value.Changes)}"))} {string.Join("; ", project.Partners.Values.Select(partner => $"{partner.Parts} seen {partner.SeenThreads}"))}";

    // What was said while the project was open goes to the other computer once it is closed.
    private static async Task CloseAsync(SyncedComputer computer, string file)
    {
        await computer.OpenAsync(file);
        await TestGit.CloseAsync(computer, file);
    }

    [Test]
    public async Task A_conversation_goes_on_on_the_other_computer()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        Guid thread = await BeginAsync(_all.Laptop, file, "Title of the trip", "Add a title");
        (string here, string there) = await ShareAsync(file);
        string[] first = await ReadAsync(_all.Studio, there);
        AgentThreadMetadata arrived = (await Threads(_all.Studio).GetAsync(there, thread))!;

        await SayAsync(_all.Studio, there, thread, "Change it");
        await CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);
        AgentThreadMetadata back = (await Threads(_all.Laptop).GetAsync(here, thread))!;
        await SayAsync(_all.Laptop, here, thread, "Once more");
        await CloseAsync(_all.Laptop, here);
        await UntilSameAsync(here, there);

        string[] all = [$"Title of the trip: Add a title [{Studio}] Change it [{Laptop}] Once more"];
        Assert.Multiple(async () =>
        {
            Assert.That(first, Is.EqualTo(new[] { "Title of the trip: Add a title" }));
            Assert.That(arrived, Has.Property(nameof(AgentThreadMetadata.ExternalSessionId)).Null, "The session is on the laptop.");
            Assert.That(arrived.RestorePreviousMessages, Is.True);
            Assert.That(back, Has.Property(nameof(AgentThreadMetadata.ExternalSessionId)).Null, "The session does not know what was said in the studio.");
            Assert.That(await ReadAsync(_all.Laptop, here), Is.EqualTo(all));
            Assert.That(await ReadAsync(_all.Studio, there), Is.EqualTo(all));
        });
    }

    [Test]
    public async Task Another_name_does_not_end_the_session()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        Guid thread = await BeginAsync(_all.Laptop, file, "Title", "Add a title");
        (string here, string there) = await ShareAsync(file);

        await Threads(_all.Studio).RenameAsync(there, thread, "Another title");
        await Threads(_all.Studio).SetPinnedAsync(there, thread, true);
        await CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);

        AgentThreadMetadata renamed = (await Threads(_all.Laptop).GetAsync(here, thread))!;
        Assert.Multiple(() =>
        {
            Assert.That((renamed.Title, renamed.IsPinned), Is.EqualTo(("Another title", true)));
            Assert.That(renamed.PermissionMode, Is.EqualTo(AgentPermissionMode.Auto));
            Assert.That(renamed.ExternalSessionId, Is.EqualTo($"session of {Laptop}"));
            Assert.That(renamed.ContinuesOn, Is.Null);
        });
    }

    // The user has let the agent do everything on one computer, and not on the other one.
    [Test]
    public async Task What_an_agent_may_do_is_up_to_each_computer()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        Guid thread = await BeginAsync(_all.Laptop, file, "Title", "One");
        await Threads(_all.Laptop).SetPermissionModeAsync(file, thread, AgentPermissionMode.FullAccess);

        (string here, string there) = await ShareAsync(file);
        AgentPermissionMode arrived = (await Threads(_all.Studio).GetAsync(there, thread))!.PermissionMode;
        await SayAsync(_all.Studio, there, thread, "Two");
        await CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);

        Assert.That(arrived, Is.EqualTo(AgentPermissionMode.Supervised));
        Assert.That((await Threads(_all.Laptop).GetAsync(here, thread))!.PermissionMode, Is.EqualTo(AgentPermissionMode.FullAccess));
        Assert.That(await ReadAsync(_all.Laptop, here), Is.EqualTo(new[] { $"Title: One [{Studio}] Two" }));
    }

    [Test]
    public async Task Where_both_go_on_with_a_conversation_there_are_two([Values("Trip", "旅行のタイトル")] string title)
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        Guid thread = await BeginAsync(_all.Laptop, file, title, "Add");
        (string here, string there) = await ShareAsync(file);
        await _all.Laptop.OpenAsync(here);
        await SayAsync(_all.Studio, there, thread, "there");
        await SayAsync(_all.Laptop, here, thread, "here");
        await CloseAsync(_all.Studio, there);
        await TestGit.CloseAsync(_all.Laptop, here);
        await UntilSameAsync(here, there);

        string[] all = [$"{title}: Add here", title == "Trip" ? $"Trip ({Studio}): Add [{Studio}] there" : $"{title}（{Studio}）: Add [{Studio}] there"];
        AgentThreadMetadata[] studio = [.. await Threads(_all.Studio).ListAsync(there)];
        Assert.Multiple(async () =>
        {
            Assert.That(await ReadAsync(_all.Laptop, here), Is.EqualTo(all));
            Assert.That(await ReadAsync(_all.Studio, there), Is.EqualTo(all));
            Assert.That((await Threads(_all.Laptop).GetAsync(here, thread))!.ExternalSessionId, Is.EqualTo($"session of {Laptop}"));
            Assert.That(studio.Single(other => other.Id != thread).ExternalSessionId, Is.EqualTo($"session of {Studio}"), "It goes on there as before.");
            Assert.That(studio.Single(other => other.Id == thread).ExternalSessionId, Is.Null);
        });

        // They stay two, whoever goes on with them.
        await SayAsync(_all.Studio, there, thread, "again");
        await CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);
        Assert.That(await ReadAsync(_all.Laptop, here), Is.EqualTo(new[] { $"{all[0]} [{Studio}] again", all[1] }));
    }

    [Test]
    public async Task A_deleted_conversation_goes_everywhere_unless_somebody_goes_on_with_it()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        Guid gone = await BeginAsync(_all.Laptop, file, "Gone", "One"), kept = await BeginAsync(_all.Laptop, file, "Kept", "Two");
        (string here, string there) = await ShareAsync(file);
        await _all.Laptop.OpenAsync(here);
        await Threads(_all.Studio).DeleteAsync(there, gone);
        await Threads(_all.Studio).DeleteAsync(there, kept);
        await SayAsync(_all.Laptop, here, kept, "more");
        await CloseAsync(_all.Studio, there);
        await TestGit.CloseAsync(_all.Laptop, here);
        await UntilSameAsync(here, there);

        Assert.That(await ReadAsync(_all.Laptop, here), Is.EqualTo(new[] { "Kept: Two more" }));
        Assert.That(await ReadAsync(_all.Studio, there), Is.EqualTo(new[] { "Kept: Two more" }));
    }

    [Test]
    public async Task Pictures_that_were_sent_come_too_and_other_files_stay()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(file, "claude-code", "Pictures", AgentPermissionMode.Auto);
        string picture = _all.Laptop.Drive.WriteImage("desktop/sea.PNG", SKColors.Blue), notes = _all.Laptop.Drive.Write("desktop/notes.md", "private"),
            clip = _all.Laptop.Drive.Write("projects/trip/clip.mp4", "clip");
        // The studio has something else at the same place.
        await SayAsync(_all.Laptop, file, thread.Id, "Look", Attach(picture), Attach(notes), Attach(clip));
        (string here, string there) = await ShareAsync(file);

        AgentUserAttachment[] arrived = [.. (await Threads(_all.Studio).ReadTimelineAsync(there, thread.Id)).OfType<AgentUserMessage>().Single().Attachments!];
        await SyncedComputer.UntilAsync(() => File.Exists(arrived[0].Path) && _all.Studio.Sync.Find(there)!.Partners.Values.All(partner => partner.Media.Count == 0), () => $"The picture did not arrive at {arrived[0].Path}.");
        await SayAsync(_all.Studio, there, thread.Id, "Again");
        await CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);
        AgentUserAttachment[] back = [.. (await Threads(_all.Laptop).ReadTimelineAsync(here, thread.Id)).OfType<AgentUserMessage>().First().Attachments!];

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(arrived[0].Path), Is.EqualTo(File.ReadAllBytes(picture)));
            Assert.That(Path.GetDirectoryName(arrived[0].Path), Is.EqualTo(Threads(_all.Studio).SharedAttachments));
            Assert.That(arrived[0].Label, Is.EqualTo("sea.PNG"));
            Assert.That(arrived[1].Path, Is.EqualTo($"beutl-sync:elsewhere/{notes}"), "A file with this name here is another one.");
            Assert.That(arrived[2].Path, Is.EqualTo(Path.Combine(Path.GetDirectoryName(there)!, "clip.mp4")));
            Assert.That(back.Select(attachment => attachment.Path), Is.EqualTo(new[] { picture, notes, clip }));
        });

        static AgentUserAttachment Attach(string path) => new(path, Path.GetFileName(path), null, null, IsImage: true);
    }

    // The computer that has gone on with it heard first that it was deleted, and has told both.
    [Test]
    public async Task A_deleted_conversation_that_goes_on_comes_back()
    {
        Guid id = Guid.NewGuid();
        var details = new AgentThreadMetadata(id, "claude", "Title", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AgentPermissionMode.Auto);
        var deleted = new SyncedThread("laptop", "laptop", new Dictionary<string, long> { ["laptop"] = 2 }, "");
        var kept = new SharedThread(new SyncedThread("laptop", "studio", new Dictionary<string, long> { ["laptop"] = 2, ["studio"] = 1 }, "hash"), details, "text\n");

        IReadOnlyList<ThreadChange> changes = await ThreadMerge.MergeAsync(
            new Dictionary<Guid, SyncedThread> { [id] = deleted }, new Dictionary<Guid, SharedThread> { [id] = kept }, _ => Task.FromResult<SharedThread?>(null), new Dictionary<string, string>());

        Assert.That(changes.Single().Thread.Transcript, Is.EqualTo("text\n"));
        Assert.That(changes.Single().Thread.State.Changes, Is.EqualTo(kept.State.Changes));
    }

    // Each of three computers has gone on with it while it was away, and each hears of the others in another order.
    [Test]
    public async Task Nothing_that_was_said_on_three_computers_gets_lost()
    {
        Guid id = Guid.NewGuid();
        var details = new AgentThreadMetadata(id, "claude", "Title", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AgentPermissionMode.Auto);
        Dictionary<string, string> names = new() { ["a"] = "A", ["b"] = "B", ["c"] = "C" };
        SharedThread Say(string copy, long change) => new(
            new SyncedThread("a", copy, copy == "a" ? new Dictionary<string, long> { ["a"] = change } : new Dictionary<string, long> { ["a"] = 1, [copy] = change }, $"hash of {copy}"),
            details, $"first\nof {copy}\n");
        var all = new[] { "a", "b", "c" }.Select((copy, i) => new Dictionary<Guid, SharedThread> { [id] = Say(copy, (i + 1) * 10) }).ToArray();
        foreach ((int from, int to) in new[] { (2, 0), (0, 1), (1, 0), (1, 2), (2, 1), (0, 2), (2, 0) })
        {
            Dictionary<Guid, SharedThread> here = all[to];
            foreach (ThreadChange change in await ThreadMerge.MergeAsync(
                         here.ToDictionary(thread => thread.Key, thread => thread.Value.State), all[from], known => Task.FromResult<SharedThread?>(here[known]), names))
                here[change.Id] = change.Thread.Transcript is null ? here[change.Former ?? change.Id] with { State = change.Thread.State } : change.Thread;
        }

        foreach (Dictionary<Guid, SharedThread> here in all)
        {
            Assert.That(here[id].Transcript, Is.EqualTo("first\nof a\n"), "It stays with the one that began it.");
            Assert.That(here.Values.Select(thread => thread.Transcript), Is.EquivalentTo(new[] { "first\nof a\n", "first\nof b\n", "first\nof c\n" }));
            Assert.That(here.Values.Select(thread => thread.Details!.Title), Is.EquivalentTo(new[] { "Title", "Title (B)", "Title (C)" }));
        }
    }

    // Neither changes the project, and both have files that come after everything else.
    [Test]
    public async Task Pictures_come_together_with_a_version()
    {
        foreach (SyncedComputer computer in new[] { _all.Laptop, _all.Studio }) computer.Drive.Services.HasGit = computer.Drive.Services.HasGitLfs = true;
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One")), folder = Path.GetDirectoryName(file)!;
        await TestGit.InitializeAsync(_all.Laptop, file);
        (string here, string there) = await ShareAsync(file);
        await SyncedComputer.UntilAsync(() => _all.Studio.Sync.Find(there)!.Commit is not null, () => "The history did not arrive.");
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("a clip"u8));
        string media = Beutl.Editor.VersionControl.GitCliVersionControlService.GetSharedMediaPath(Path.Combine(folder, ".git", "lfs", "objects"), hash);
        Directory.CreateDirectory(Path.GetDirectoryName(media)!);
        await File.WriteAllTextAsync(media, "a clip");
        await File.WriteAllTextAsync(Path.Combine(folder, "clip.txt"), $"version https://git-lfs.github.com/spec/v1\noid sha256:{hash}\nsize 6\n");
        await TestGit.CommitAsync(_all.Laptop, here, "With a clip");
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(here, "claude", "Pictures", AgentPermissionMode.Auto);
        string picture = _all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue);
        await SayAsync(_all.Laptop, here, thread.Id, "Look", new AgentUserAttachment(picture, "sea.png", null, null, IsImage: true));

        await CloseAsync(_all.Laptop, here);
        await UntilSameAsync(here, there);

        string arrived = (await Threads(_all.Studio).ReadTimelineAsync(there, thread.Id)).OfType<AgentUserMessage>().Single().Attachments![0].Path;
        await SyncedComputer.UntilAsync(() => _all.Studio.Sync.Find(there) is { Commit: { } commit } project && commit == _all.Laptop.Sync.Find(here)!.Commit
            && project.Partners.Values.All(partner => partner.Media.Count == 0), () => Describe(_all.Studio, there));
        Assert.That(await File.ReadAllBytesAsync(arrived), Is.EqualTo(await File.ReadAllBytesAsync(picture)));
        Assert.That(File.Exists(Beutl.Editor.VersionControl.GitCliVersionControlService.GetSharedMediaPath(Path.Combine(Path.GetDirectoryName(there)!, ".git", "lfs", "objects"), hash)), Is.True);
    }

    // The file is called something else there, which does not make it another conversation.
    [Test]
    public async Task A_conversation_with_a_file_that_stays_here_is_still_one()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(file, "claude-code", "Notes", AgentPermissionMode.Auto);
        await SayAsync(_all.Laptop, file, thread.Id, "One", new AgentUserAttachment(_all.Laptop.Drive.Write("desktop/日記.md", "private"), "日記.md", null, null, IsImage: false));
        (string here, string there) = await ShareAsync(file);
        await _all.Laptop.OpenAsync(here);
        await SayAsync(_all.Studio, there, thread.Id, "Two");
        await CloseAsync(_all.Studio, there);
        await Threads(_all.Laptop).SetPinnedAsync(here, thread.Id, true);
        await TestGit.CloseAsync(_all.Laptop, here);
        await UntilSameAsync(here, there);

        Assert.That(await ReadAsync(_all.Laptop, here), Is.EqualTo(new[] { $"Notes: One [{Studio}] Two" }));
        Assert.That(await ReadAsync(_all.Studio, there), Is.EqualTo(new[] { $"Notes: One [{Studio}] Two" }));
    }

    [Test]
    public async Task What_the_agent_is_doing_comes_once_it_is_done()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        Guid thread = await BeginAsync(_all.Laptop, file, "Title", "One");
        Guid turn = Guid.NewGuid();
        await Threads(_all.Laptop).AppendAsync(file, new AgentTurnStarted(thread, turn, DateTimeOffset.UtcNow));
        await Threads(_all.Laptop).AppendAsync(file, new AgentUserMessage(thread, turn, DateTimeOffset.UtcNow, "Two"));
        (string here, string there) = await ShareAsync(file);
        string[] before = await ReadAsync(_all.Studio, there);

        await Threads(_all.Laptop).AppendAsync(here, new AgentTurnCompleted(thread, turn, DateTimeOffset.UtcNow));
        await CloseAsync(_all.Laptop, here);
        await UntilSameAsync(here, there);

        Assert.That(before, Is.EqualTo(new[] { "Title: One" }));
        Assert.That(await ReadAsync(_all.Studio, there), Is.EqualTo(new[] { "Title: One Two" }));
    }

    // The user has not chosen a version yet.
    [Test]
    public async Task The_conversations_of_both_are_there_before_the_choice()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        Guid thread = await BeginAsync(_all.Laptop, file, "Title", "One");
        (string here, string there) = await ShareAsync(file);
        await _all.Laptop.OpenAsync(here);
        await SayAsync(_all.Studio, there, thread, "Two");
        await _all.Studio.EditAsync(there, "Three");
        SyncedFolder.SetText(here, "Two");
        await TestGit.CloseAsync(_all.Laptop, here);
        await _all.Laptop.UntilAsync(here, SyncedState.Both);
        await UntilSameAsync(here, there);

        Assert.That(await ReadAsync(_all.Laptop, here), Is.EqualTo(new[] { $"Title: One [{Studio}] Two" }));
        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Two"));
    }
}
