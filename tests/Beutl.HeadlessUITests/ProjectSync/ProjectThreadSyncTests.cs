using System.Text.Json.Nodes;
using Beutl.Agents;
using Beutl.RemoteControl;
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
        await _all.Studio.OpenAsync(there);
        await SayAsync(_all.Studio, there, thread, "there");
        await SayAsync(_all.Laptop, here, thread, "here");
        await TestGit.CloseAsync(_all.Studio, there);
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
    }

    // #6612: pictures go to the home folder, which can be on another drive than the project.
    [Test]
    public async Task The_room_for_a_picture_is_looked_for_where_it_goes([Values] bool isHomeFull)
    {
        (string here, string there) = await ShareAsync(await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One")));
        var studio = _all.Studio.Drive.Services;
        studio.FullFolder = isHomeFull ? Threads(_all.Studio).SharedAttachments : Path.GetDirectoryName(there);
        studio.FreeSpace = 10;
        _all.Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(here, "claude-code", "Pictures", AgentPermissionMode.Auto);
        await SayAsync(_all.Laptop, here, thread.Id, "Look", Attach(_all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue)));
        await CloseAsync(_all.Laptop, here);

        if (isHomeFull)
        {
            await SyncedComputer.UntilAsync(() => _all.Laptop.GetStatus(here)?.ProblemThere == ProjectSyncProblem.StorageFull, () => $"The laptop hears {_all.Laptop.GetStatus(here)}.");
            studio.FreeSpace = null;
        }

        await UntilSameAsync(here, there);
        await UntilHasAsync(_all.Studio, there, (await AttachmentsAsync(_all.Studio, there, thread.Id)).Single().Path);
    }

    // #6760: whoever deletes the original of a picture and goes on with the conversation leaves it to those that have a copy.
    [Test]
    public async Task A_picture_whose_original_is_deleted_stays_with_the_others([Values] bool isStartedAgain)
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(file, "claude-code", "Pictures", AgentPermissionMode.Auto);
        // The same picture at two places.
        string[] pictures = [_all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue), _all.Laptop.Drive.WriteImage("desktop/copy.png", SKColors.Blue)];
        await SayAsync(_all.Laptop, file, thread.Id, "Look", [.. pictures.Select(Attach)]);
        (string here, string there) = await ShareAsync(file);
        string[] arrived = await PathsAsync(_all.Studio, there);
        await UntilHasAsync(_all.Studio, there, arrived);

        foreach (string picture in pictures) File.Delete(picture);
        if (isStartedAgain)
        {
            await _all.Laptop.StopAsync();
            await _all.Laptop.StartAsync();
        }

        await SayAsync(_all.Laptop, here, thread.Id, "Nice");
        await CloseAsync(_all.Laptop, here);
        await SyncedComputer.UntilAsync(() => ReadAsync(_all.Studio, there).Result.Single().Contains("Nice", StringComparison.Ordinal), () => "The reply did not arrive.");
        await UntilSameAsync(here, there);

        Assert.Multiple(async () =>
        {
            Assert.That(await PathsAsync(_all.Studio, there), Is.EqualTo(arrived));
            Assert.That(arrived.Select(File.Exists), Is.All.True);
            Assert.That(await PathsAsync(_all.Laptop, here), Is.EqualTo(pictures));
        });

        async Task<string[]> PathsAsync(SyncedComputer computer, string copy)
            => [.. (await AttachmentsAsync(computer, copy, thread.Id)).Select(static attachment => attachment.Path)];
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

    // #6726: the studio goes on with its half before it has heard that there are two, as while it is offline.
    [TestCase("there\nmore\n", new[] { "first\nhere\n", "first\nthere\nmore\n" })]
    [TestCase("another\n", new[] { "first\nhere\n", "first\nthere\n", "first\nanother\n" }, TestName = "What_went_another_way_stays")]
    public async Task A_half_that_somebody_goes_on_with_stays_one(string next, string[] expected)
    {
        Guid id = Guid.NewGuid();
        var details = new AgentThreadMetadata(id, "claude", "Title", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AgentPermissionMode.Auto);
        Dictionary<string, string> names = new() { ["laptop"] = "Laptop", ["studio"] = "Studio" };
        SharedThread Say(string copy, long change, string text) => new(
            new SyncedThread("laptop", copy, copy == "laptop" ? new Dictionary<string, long> { [copy] = change } : new Dictionary<string, long> { ["laptop"] = 1, [copy] = change }, $"hash of {text}"), details, $"first\n{text}");
        Dictionary<Guid, SharedThread> laptop = new() { [id] = Say("laptop", 2, "here\n") }, studio = new() { [id] = Say("studio", 1, "there\n") };
        await TakeInAsync(laptop, studio);
        studio[id] = Say("studio", 2, next);
        Dictionary<Guid, SharedThread> before = new(laptop);
        await TakeInAsync(laptop, studio);
        await TakeInAsync(studio, before);
        await TakeInAsync(laptop, studio);
        await TakeInAsync(studio, laptop);

        foreach (Dictionary<Guid, SharedThread> here in new[] { laptop, studio })
        {
            Assert.That(here[id].Transcript, Is.EqualTo(expected[0]));
            Assert.That(here.Values.Select(thread => thread.Transcript), Is.EquivalentTo(expected));
        }

        async Task TakeInAsync(Dictionary<Guid, SharedThread> here, Dictionary<Guid, SharedThread> there)
        {
            foreach (ThreadChange change in await ThreadMerge.MergeAsync(
                         here.ToDictionary(thread => thread.Key, thread => thread.Value.State), there, known => Task.FromResult(here.GetValueOrDefault(known)), names))
                here[change.Id] = change.Thread.Transcript is null ? here[change.Former ?? change.Id] with { State = change.Thread.State } : change.Thread;
        }
    }

    // When the studio gets the picture, as the tablet sees it.
    public enum StudioGetsIt
    {
        BeforeTheTabletAsks,
        BeforeTheTabletHasTheOffer,
        BeforeTheTabletAsksForTheContents,
        AfterTheTabletHasMissedIt,
    }

    // #6752: the project changes after the studio was told of the picture and before it asks for it, as while large media come first.
    [Test]
    public async Task A_picture_comes_though_the_project_changes_while_it_is_on_its_way()
    {
        (string here, string there) = await ShareAsync(await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One")));
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously), goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int looked = 0;
        // It looks up the free space before it asks for an offer, and again before it asks for the contents.
        _all.Studio.Drive.Services.CheckingSpace = () =>
        {
            if (!_all.Studio.Sync.Find(there)!.Partners.Values.Any(partner => partner.Media.Count > 0) || Interlocked.Increment(ref looked) != 2) return;

            reached.TrySetResult();
            goesOn.Task.Wait(TestLimits.Hang);
        };
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(here, "claude-code", "Pictures", AgentPermissionMode.Auto);
        string picture = _all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue);
        await SayAsync(_all.Laptop, here, thread.Id, "Look", Attach(picture));
        await CloseAsync(_all.Laptop, here);
        await reached.Task.WaitAsync(TestLimits.Hang);

        await ChangeAsync(here, _all.Studio, there, "Two");
        goesOn.SetResult();

        string named = (await AttachmentsAsync(_all.Studio, there, thread.Id)).Single().Path;
        await UntilHasAsync(_all.Studio, there, named);
        Assert.That(File.ReadAllBytes(named), Is.EqualTo(File.ReadAllBytes(picture)));
    }

    // The tablet gets the conversation from the studio while the studio has it without the picture.
    [Test]
    public async Task A_picture_on_its_way_reaches_a_third_computer([Values] StudioGetsIt when, [Values] bool hadTheProject)
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        (_, string there) = await ShareAsync(file);
        Guid id = ProjectReader.ReadId(there)!.Value;
        Task<string>? copying = hadTheProject ? CopyAsync(tablet, _all.Studio, id) : null;
        if (copying is not null) await copying;

        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously), goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Reach()
        {
            reached.TrySetResult();
            return goesOn.Task;
        }

        bool IsAwaiting() => tablet.Sync.Projects.Any(project => project.Partners.Values.Any(partner => partner.Media.Count > 0));
        if (when == StudioGetsIt.BeforeTheTabletHasTheOffer)
            _all.Studio.HoldAnswer = method => method == RemoteComputerProjectMethods.Get && IsAwaiting() ? Reach() : Task.CompletedTask;
        else if (when != StudioGetsIt.AfterTheTabletHasMissedIt)
        {
            // It looks up the free space before it asks for an offer, and again before it asks for the contents.
            int looked = 0, at = when == StudioGetsIt.BeforeTheTabletAsks ? 1 : 2;
            tablet.Drive.Services.CheckingSpace = () =>
            {
                if (IsAwaiting() && Interlocked.Increment(ref looked) == at) Reach().Wait(TestLimits.Hang);
            };
        }

        (Guid thread, string picture) = await SayWithPictureAsync(file, there);
        IReadOnlyDictionary<string, long> said = _all.Laptop.Sync.Find(file)!.Threads[thread].Changes;
        copying ??= CopyAsync(tablet, _all.Studio, id);
        if (when == StudioGetsIt.AfterTheTabletHasMissedIt) await UntilAskedAsync(tablet, await copying, _all.Studio, there);
        else await reached.Task.WaitAsync(TestLimits.Hang);
        await GiveRoomAsync(_all.Studio, id, _all.Laptop);
        await UntilStudioHasAllAsync(there);
        if (when == StudioGetsIt.BeforeTheTabletAsksForTheContents)
            await SyncedComputer.UntilAsync(() => tablet.Sync.Projects.Single().Partners[_all.Studio.Key.Value].State?.MessageFilesStamp is not null, () => "The tablet did not hear of it.");
        goesOn.SetResult();

        string third = await copying;
        string named = (await AttachmentsAsync(tablet, third, thread)).Single().Path;
        Assert.That(Path.GetDirectoryName(named), Is.EqualTo(Threads(tablet).SharedAttachments), "The studio has not named the picture by its contents.");
        await UntilHasAsync(tablet, third, named);
        Assert.That(File.ReadAllBytes(named), Is.EqualTo(File.ReadAllBytes(picture)));
        await AssertNotChangedAsync(said, (_all.Laptop, file), (_all.Studio, there), (tablet, third));
    }

    [Test]
    public async Task What_a_computer_has_missed_comes_after_it_is_started_again()
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        (_, string there, Guid thread, string picture) = await ShareWithoutPictureAsync();
        Guid id = ProjectReader.ReadId(there)!.Value;
        string third = await CopyAsync(tablet, _all.Studio, id);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        await tablet.StopAsync();
        await GiveRoomAsync(_all.Studio, id, _all.Laptop);
        await UntilStudioHasAllAsync(there);

        await tablet.StartAsync();

        string named = (await AttachmentsAsync(tablet, third, thread)).Single().Path;
        await UntilHasAsync(tablet, third, named);
        Assert.That(File.ReadAllBytes(named), Is.EqualTo(File.ReadAllBytes(picture)));
    }

    // The studio has one of the two pictures of a message from before.
    [Test]
    public async Task Of_two_pictures_each_comes_once_the_studio_has_it()
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        string sea = _all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue), hill = _all.Laptop.Drive.WriteImage("desktop/hill.png", SKColors.Green);
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(file, "claude-code", "Pictures", AgentPermissionMode.Auto);
        await SayAsync(_all.Laptop, file, thread.Id, "One", Attach(sea));
        (_, string there) = await ShareAsync(file);
        Guid id = ProjectReader.ReadId(there)!.Value;
        await UntilStudioHasAllAsync(there);
        _all.Studio.Drive.Services.FreeSpace = ProjectSynchronizer.ReservedSpace;
        Task failed = _all.Studio.PauseAsync();
        await SayAsync(_all.Laptop, file, thread.Id, "Both", Attach(sea), Attach(hill));
        await CloseAsync(_all.Laptop, file);
        await failed;
        await UntilSameAsync(file, there);

        string third = await CopyAsync(tablet, _all.Studio, id);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        string[] named = [.. (await AttachmentsAsync(tablet, third, thread.Id)).Select(attachment => attachment.Path)];
        bool[] first = [.. named.Select(File.Exists)];
        await GiveRoomAsync(_all.Studio, id, _all.Laptop);
        await UntilHasAsync(tablet, third, named);

        Assert.That(first, Is.EqualTo(new[] { true, true, false }));
        Assert.That(named.Select(File.ReadAllBytes), Is.EqualTo(new[] { sea, sea, hill }.Select(File.ReadAllBytes)));
    }

    // The studio may never get the picture.
    [Test]
    public async Task A_picture_that_could_not_be_had_is_not_waited_for()
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        (string file, string there, Guid thread, _) = await ShareWithoutPictureAsync();
        IReadOnlyDictionary<string, long> said = _all.Laptop.Sync.Find(file)!.Threads[thread].Changes;
        string third = await CopyAsync(tablet, _all.Studio, ProjectReader.ReadId(there)!.Value);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        int looked = 0;
        tablet.Drive.Services.CheckingSpace = () => Interlocked.Increment(ref looked);

        // What else happens goes the same ways, and would have the tablet ask again.
        await ChangeAsync(file, tablet, third, "Two");
        await ChangeAsync(file, tablet, third, "Three");

        // Nothing is on its way, as far as the user sees.
        await tablet.UntilAsync(third, SyncedState.Same);
        Assert.Multiple(() =>
        {
            Assert.That(looked, Is.Zero, "The tablet asked again.");
            Assert.That(tablet.Sync.Find(third)!.Partners[_all.Studio.Key.Value].Missed, Has.Count.EqualTo(1));
            Assert.That(_all.Studio.Sync.Find(there)!.Partners[tablet.Key.Value].State!.Missing, Is.Null);
        });
        // Giving up on the picture is no change of the conversation.
        await AssertNotChangedAsync(said, (_all.Laptop, file), (_all.Studio, there), (tablet, third));
    }

    [Test]
    public async Task A_missed_picture_is_forgotten_once_it_is_here_or_nothing_names_it([Values] bool isDeleted)
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        (string file, string there, Guid thread, string picture) = await ShareWithoutPictureAsync();
        string third = await CopyAsync(tablet, _all.Studio, ProjectReader.ReadId(there)!.Value);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        string named = (await AttachmentsAsync(tablet, third, thread)).Single().Path;

        if (isDeleted)
        {
            await Threads(tablet).DeleteAsync(third, thread);
            await tablet.Sync.LookAsync(third);
        }
        else
        {
            // As from another computer, or another project.
            Directory.CreateDirectory(Path.GetDirectoryName(named)!);
            File.Copy(picture, named);
            await ChangeAsync(file, tablet, third, "Two");
        }

        await UntilMissedAsync(tablet, third, 0);
        Assert.That(tablet.Sync.Find(third)!.MessageFilesStamp, isDeleted ? Is.Null : Is.Not.Null, "Others can get it from here.");
    }

    // Each names a picture that is gone by the time the other one asks for its contents.
    [Test]
    public async Task Two_computers_that_miss_pictures_of_each_other_come_to_rest()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        (_, string there) = await ShareAsync(file);
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(file, "claude-code", "Pictures", AgentPermissionMode.Auto);
        string sea = _all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue);
        await SayAsync(_all.Laptop, file, thread.Id, "Look", Attach(sea));
        _all.Laptop.HoldAnswer = method => Delete(method, sea);
        await CloseAsync(_all.Laptop, file);
        await UntilSameAsync(file, there);
        await UntilMissedAsync(_all.Studio, there, 1);
        string hill = _all.Studio.Drive.WriteImage("desktop/hill.png", SKColors.Green);
        await SayAsync(_all.Studio, there, thread.Id, "And here", Attach(hill));
        _all.Studio.HoldAnswer = method => Delete(method, hill);
        await CloseAsync(_all.Studio, there);
        await UntilSameAsync(file, there);
        // Also the one that the laptop had sent, and does not have any more.
        await UntilMissedAsync(_all.Laptop, file, 2);

        // Once the studio gets something, the laptop asks once more, and that is the end of it.
        string peak = _all.Laptop.Drive.WriteImage("desktop/peak.png", SKColors.Red);
        await SayAsync(_all.Laptop, file, thread.Id, "Up there", Attach(peak));
        await CloseAsync(_all.Laptop, file);
        await SyncedComputer.UntilAsync(
            () => _all.Studio.Sync.Find(there)!.MessageFilesStamp is { } stamp
                && _all.Laptop.Sync.Find(file)!.Partners.Values.Single() is { Media.Count: 0, Missed.Count: 2 } laptop && laptop.Missed.Values.All(missed => missed.Asked == stamp),
            () => "The laptop did not ask again.");
        // The conversation that has come names the picture that the studio has lost, too.
        await UntilMissedAsync(_all.Studio, there, 2);

        int looked = 0;
        _all.Laptop.Drive.Services.CheckingSpace = _all.Studio.Drive.Services.CheckingSpace = () => Interlocked.Increment(ref looked);
        await ChangeAsync(file, _all.Studio, there, "Two");
        await ChangeAsync(file, _all.Studio, there, "Three");
        Assert.That(looked, Is.Zero, "One of them asks again.");

        static Task Delete(string method, string picture)
        {
            if (method == RemoteComputerProjectMethods.Get) File.Delete(picture);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task A_computer_that_does_not_tell_of_new_files_is_asked_as_before()
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        _all.Studio.IsOlder = true;
        (string file, string there, Guid thread, string picture) = await ShareWithoutPictureAsync();
        Guid id = ProjectReader.ReadId(there)!.Value;
        string third = await CopyAsync(tablet, _all.Studio, id);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        int looked = 0;
        tablet.Drive.Services.CheckingSpace = () => Interlocked.Increment(ref looked);
        await GiveRoomAsync(_all.Studio, id, _all.Laptop);
        await UntilStudioHasAllAsync(there);
        await ChangeAsync(file, tablet, third, "Two");
        Assert.That(looked, Is.Zero, "Nothing told the tablet to ask again.");

        // The next thing that is said brings the picture, as before.
        await SayAsync(_all.Studio, there, thread, "Again");
        await CloseAsync(_all.Studio, there);
        await SyncedComputer.UntilAsync(() => looked > 0, () => "The tablet did not ask for the picture.");

        string named = (await AttachmentsAsync(tablet, third, thread)).Single().Path;
        await UntilHasAsync(tablet, third, named);
        Assert.That(File.ReadAllBytes(named), Is.EqualTo(File.ReadAllBytes(picture)));
    }

    [Test]
    public async Task A_picture_that_is_awaited_is_named_and_not_offered()
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        (_, string there, _, string picture) = await ShareWithoutPictureAsync();
        Guid id = ProjectReader.ReadId(there)!.Value;
        await UntilAskedAsync(tablet, await CopyAsync(tablet, _all.Studio, id), _all.Studio, there);

        await using RemoteComputerConnection connection = await tablet.Host.ConnectAsync(_all.Studio.Key, ProjectSynchronizer.ConnectionCapabilities, cancellationToken: CancellationToken.None);
        RemoteComputerProjectOffer offer = await connection.RequestAsync<RemoteComputerProjectGetParams, RemoteComputerProjectOffer>(
            RemoteComputerProjectMethods.Capability, RemoteComputerProjectMethods.Get, new RemoteComputerProjectGetParams(id, null, new Dictionary<Guid, string>()), CancellationToken.None);
        string path = tablet.Drive.Get("offered");
        await connection.ReceiveAsync([new RemoteContentFile(offer.Threads!, path)], null, CancellationToken.None);
        RemoteComputerProjectThread offered = (await ProjectVersionFile.ReadThreadsAsync(path, CancellationToken.None)).Threads.Single();

        RemoteContent content = offered.Files!.Single();
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(picture)));
        Assert.That(content.Sha256, Is.EqualTo(hash));
        Assert.That(offered.Transcript, Does.Contain($"beutl-sync:{hash}.png"));
        RemoteComputerException? refused = await Assert.CatchAsync<RemoteComputerException>(
            () => connection.ReceiveAsync([new RemoteContentFile(content, tablet.Drive.Get("sea.png"))], null, CancellationToken.None));
        Assert.That(refused!.Error, Is.EqualTo(RemoteComputerError.ContentsChanged));
    }

    // The phone gets the project from the tablet, which keeps the picture that the studio does not have yet.
    [Test]
    public async Task A_picture_reaches_a_fourth_computer_over_the_third_one()
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet"), phone = await _all.AddAsync("Phone");
        (_, string there, Guid thread, string picture) = await ShareWithoutPictureAsync();
        Guid id = ProjectReader.ReadId(there)!.Value;
        string third = await CopyAsync(tablet, _all.Studio, id);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        string fourth = await CopyAsync(phone, tablet, id);
        await UntilAskedAsync(phone, fourth, tablet, third);

        await GiveRoomAsync(_all.Studio, id, _all.Laptop);

        string named = (await AttachmentsAsync(phone, fourth, thread)).Single().Path;
        await UntilHasAsync(phone, fourth, named);
        Assert.That(File.ReadAllBytes(named), Is.EqualTo(File.ReadAllBytes(picture)));
    }

    // The studio goes on with the conversation before it has the picture.
    [Test]
    public async Task A_reply_without_the_picture_does_not_take_it_from_the_one_that_sent_it()
    {
        (string here, string there, Guid thread, string picture) = await ShareWithoutPictureAsync();

        await SayAsync(_all.Studio, there, thread, "Nice");
        await CloseAsync(_all.Studio, there);
        await UntilSameAsync(here, there);

        Assert.That((await AttachmentsAsync(_all.Laptop, here, thread)).Single().Path, Is.EqualTo(picture));
    }

    // How the tablet comes to know nothing any more of pictures that it has missed.
    public enum Forgetting
    {
        // Sharing ends and begins again.
        SharingAgain,
        // Its Beutl is one from before it kept what did not come.
        OlderBeutl,
        // It is started once while the project file is not at its place.
        NoProjectFile,
    }

    // Whatever has become of what the tablet knows, what it says next leaves the pictures to those that have them.
    [Test]
    public async Task A_reply_takes_no_picture_from_those_that_have_it([Values] Forgetting how, [Values] bool hasStudioGotIt, [Values(1, 2)] int count)
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        (string file, string there, Guid thread, string[] pictures) = await ShareWithoutPicturesAsync(count);
        Guid id = ProjectReader.ReadId(there)!.Value;
        string third = await CopyAsync(tablet, _all.Studio, id);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        switch (how)
        {
            case Forgetting.SharingAgain:
                await tablet.Sync.LeaveAsync(id, _all.Studio.Key);
                await SyncedComputer.UntilAsync(() => !_all.Studio.Sync.Find(there)!.Partners.ContainsKey(tablet.Key.Value), () => "The studio did not hear of the end.");
                break;
            case Forgetting.OlderBeutl:
                await tablet.StopAsync();
                EditPartners(tablet, partner => partner.Remove("missed"));
                await tablet.StartAsync();
                break;
            default:
                await StartOnceWithoutAsync(tablet, Unread.ProjectFile, third);
                break;
        }

        async Task GiveStudioThePicturesAsync()
        {
            await GiveRoomAsync(_all.Studio, id, _all.Laptop);
            await UntilStudioHasAllAsync(there);
        }

        if (hasStudioGotIt) await GiveStudioThePicturesAsync();
        await SayAsync(tablet, third, thread, "Nice");
        await CloseAsync(tablet, third);
        if (how == Forgetting.SharingAgain) await _all.Studio.Sync.SendAsync(there, tablet.Key, CancellationToken.None);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        await UntilSameAsync(file, there);
        if (!hasStudioGotIt) await GiveStudioThePicturesAsync();

        string[] laptop = [.. (await AttachmentsAsync(_all.Laptop, file, thread)).Select(attachment => attachment.Path)];
        string[] studio = [.. (await AttachmentsAsync(_all.Studio, there, thread)).Select(attachment => attachment.Path)];
        Assert.That(laptop, Is.EqualTo(pictures), "The laptop has lost its own pictures.");
        Assert.That(studio.Where(path => !File.Exists(path)), Is.Empty, "The studio names pictures that are not there.");
        Assert.That(studio.Select(File.ReadAllBytes), Is.EqualTo(pictures.Select(File.ReadAllBytes)));
        (SyncedComputer Computer, string File)[] all = [(_all.Laptop, file), (_all.Studio, there), (tablet, third)];
        foreach ((SyncedComputer computer, string own) in all)
            Assert.That(await Threads(computer).ListAsync(own), Has.Count.EqualTo(1), $"{computer.Name} has two conversations.");
        await AssertNotChangedAsync(_all.Laptop.Sync.Find(file)!.Threads[thread].Changes, all);
    }

    // The tablet no longer knows of the picture, and it and the studio, which still awaits it, both go on with the conversation before either
    // has heard of the other. Both conversations that there are then have the picture, whichever of the two the first one was begun on, and
    // whichever of the two has split it.
    [Test]
    public async Task A_reply_written_meanwhile_leaves_the_picture_to_both_conversations([Values] bool isBegunOnTheTablet, [Values] bool isSplitByTheTablet)
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        (_, string there) = await ShareAsync(file);
        Guid id = ProjectReader.ReadId(there)!.Value;
        string third = await CopyAsync(tablet, _all.Studio, id);
        (SyncedComputer first, string its) = isBegunOnTheTablet ? (tablet, third) : (_all.Studio, there);
        Guid thread = await BeginAsync(first, its, "Pictures", "Hello");
        await CloseAsync(first, its);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        await UntilSameAsync(file, there);
        string sea = _all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue);
        _all.Studio.Drive.Services.FreeSpace = ProjectSynchronizer.ReservedSpace;
        Task failed = _all.Studio.PauseAsync();
        await SayAsync(_all.Laptop, file, thread, "Look", Attach(sea));
        await CloseAsync(_all.Laptop, file);
        await failed;
        await UntilSameAsync(file, there);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        await tablet.StopAsync();
        EditPartners(tablet, partner => Assert.That(partner.Remove("missed"), Is.True));
        await tablet.StartAsync();

        (SyncedComputer splitter, string splitting) = isSplitByTheTablet ? (tablet, third) : (_all.Studio, there);
        (SyncedComputer other, string another) = isSplitByTheTablet ? (_all.Studio, there) : (tablet, third);
        await splitter.OpenAsync(splitting);
        // The other one gets nothing from it until it has split the conversation by itself.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        splitter.Hold = method => method == RemoteComputerProjectMethods.Get ? done.Task : Task.CompletedTask;
        await SayAsync(other, another, thread, "there");
        await CloseAsync(other, another);
        await SayAsync(splitter, splitting, thread, "here");
        await TestGit.CloseAsync(splitter, splitting);
        await SyncedComputer.UntilAsync(() => splitter.Sync.Find(splitting)!.Threads.Count == 2, () => Describe(splitter, splitting));
        done.SetResult();
        await GiveRoomAsync(_all.Studio, id, _all.Laptop);
        await AssertAllHaveThePictureAsync();

        await SayAsync(_all.Studio, there, thread, "again");
        await CloseAsync(_all.Studio, there);
        await AssertAllHaveThePictureAsync();

        // Every computer comes to have both conversations, and the picture in each of them.
        async Task AssertAllHaveThePictureAsync()
        {
            // The laptop hears from the studio only, which has to have what the tablet has first.
            await UntilAskedAsync(tablet, third, _all.Studio, there);
            await UntilSameAsync(file, there);
            foreach ((SyncedComputer computer, string own) in new[] { (_all.Laptop, file), (_all.Studio, there), (tablet, third) })
            {
                await SyncedComputer.UntilAsync(
                    () => computer.Sync.Find(own)!.Partners.Values.All(partner => partner.Media.Count + partner.Missed.Count == 0),
                    () => $"{computer.Name} did not get the picture.");
                AgentThreadMetadata[] threads = [.. await Threads(computer).ListAsync(own)];
                Assert.That(threads, Has.Length.EqualTo(2), computer.Name);
                foreach (AgentThreadMetadata known in threads)
                {
                    string path = (await AttachmentsAsync(computer, own, known.Id)).Single().Path;
                    Assert.That(File.Exists(path) ? File.ReadAllBytes(path) : null, Is.EqualTo(File.ReadAllBytes(sea)), $"{computer.Name}: {known.Title} names {path}.");
                }
            }

            Assert.That((await AttachmentsAsync(_all.Laptop, file, thread)).Single().Path, Is.EqualTo(sea), "The laptop has lost its own picture.");
        }
    }

    // What the conversations of a project are read with, when that says nothing or not all of it.
    public enum Unread
    {
        ProjectFile,
        ThreadList,
        DamagedThreadList,
        Transcript,
    }

    // Nobody else has to be there for that, as when the drive with the project is not plugged in while Beutl starts.
    [Test]
    public async Task What_a_computer_has_missed_stays_while_its_conversations_cannot_be_read([Values] Unread what)
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet");
        (_, string there, Guid thread, string picture) = await ShareWithoutPictureAsync();
        Guid id = ProjectReader.ReadId(there)!.Value;
        string third = await CopyAsync(tablet, _all.Studio, id);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        await _all.Studio.StopAsync();

        Assert.That(await StartOnceWithoutAsync(tablet, what, third), Is.EqualTo(1), "The tablet forgot the picture.");

        _all.Studio.Drive.Services.FreeSpace = null;
        await _all.Studio.StartAsync();
        await UntilStudioHasAllAsync(there);
        string named = (await AttachmentsAsync(tablet, third, thread)).Single().Path;
        await UntilHasAsync(tablet, third, named);
        Assert.That(File.ReadAllBytes(named), Is.EqualTo(File.ReadAllBytes(picture)));
    }

    // The phone gets the project from the tablet. Both miss the picture, and the phone, which is older, forgets that.
    [Test]
    public async Task A_reply_leaves_the_picture_to_the_computer_that_still_misses_it()
    {
        SyncedComputer tablet = await _all.AddAsync("Tablet"), phone = await _all.AddAsync("Phone");
        (_, string there, Guid thread, string picture) = await ShareWithoutPictureAsync();
        Guid id = ProjectReader.ReadId(there)!.Value;
        string third = await CopyAsync(tablet, _all.Studio, id);
        await UntilAskedAsync(tablet, third, _all.Studio, there);
        string named = (await AttachmentsAsync(tablet, third, thread)).Single().Path;
        string fourth = await CopyAsync(phone, tablet, id);
        await UntilAskedAsync(phone, fourth, tablet, third);
        await phone.StopAsync();
        EditPartners(phone, partner => partner.Remove("missed"));
        await phone.StartAsync();

        await SayAsync(phone, fourth, thread, "Nice");
        await CloseAsync(phone, fourth);
        await UntilAskedAsync(phone, fourth, tablet, third);

        Assert.That((await AttachmentsAsync(tablet, third, thread)).Single().Path, Is.EqualTo(named), "The tablet has lost the name that it finds the picture by.");
        await GiveRoomAsync(_all.Studio, id, _all.Laptop);
        await UntilHasAsync(tablet, third, named);
        Assert.That(File.ReadAllBytes(named), Is.EqualTo(File.ReadAllBytes(picture)));
    }

    // A computer can run another system, with other separators in the paths that it tells.
    [Test]
    public async Task A_name_of_another_system_for_a_picture_of_the_conversation_keeps_the_picture_here([Values('/', '\\')] char separator)
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(file, "claude-code", "Pictures", AgentPermissionMode.Auto);
        string sea = _all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue);
        await SayAsync(_all.Laptop, file, thread.Id, "Look", Attach(sea));
        (_, string there) = await ShareAsync(file);
        await UntilStudioHasAllAsync(there);
        string arrived = (await AttachmentsAsync(_all.Studio, there, thread.Id)).Single().Path;

        // What a computer calls it that has got it and no longer knows that.
        string name = string.Join(separator, separator == '/' ? "/home/someone" : @"C:\Users\someone", "attachments", Path.GetFileName(arrived));
        await SayAsync(_all.Studio, there, thread.Id, "Nice", Attach(name));
        await CloseAsync(_all.Studio, there);
        await UntilSameAsync(file, there);

        Assert.That((await AttachmentsAsync(_all.Laptop, file, thread.Id)).Select(attachment => attachment.Path), Is.EqualTo(new[] { sea, sea }));
    }

    // Also when the attachments folder here has a file by that name, of another conversation.
    [Test]
    public async Task A_name_for_no_picture_of_the_conversation_stays_elsewhere()
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        AgentThreadMetadata pictures = await Threads(_all.Laptop).CreateAsync(file, "claude-code", "Pictures", AgentPermissionMode.Auto);
        string sea = _all.Laptop.Drive.WriteImage("desktop/sea.png", SKColors.Blue);
        await SayAsync(_all.Laptop, file, pictures.Id, "Look", Attach(sea));
        Guid other = await BeginAsync(_all.Laptop, file, "Other", "Hello");
        (_, string there) = await ShareAsync(file);
        await UntilStudioHasAllAsync(there);
        string arrived = (await AttachmentsAsync(_all.Studio, there, pictures.Id)).Single().Path;

        // Both go on, so that the studio reads both of them.
        string name = $"/home/someone/attachments/{Path.GetFileName(arrived)}";
        await SayAsync(_all.Laptop, file, pictures.Id, "More");
        await SayAsync(_all.Laptop, file, other, "See", Attach(name));
        await CloseAsync(_all.Laptop, file);
        await UntilSameAsync(file, there);

        Assert.That(File.Exists(arrived), Is.True);
        Assert.That((await AttachmentsAsync(_all.Studio, there, other)).Single().Path, Is.EqualTo($"beutl-sync:elsewhere/{name}"));
    }

    // The studio takes in a conversation with a picture, and has no room for the picture yet.
    private async Task<(string Here, string There, Guid Thread, string Picture)> ShareWithoutPictureAsync()
    {
        (string file, string there, Guid thread, string[] pictures) = await ShareWithoutPicturesAsync(1);
        return (file, there, thread, pictures[0]);
    }

    private async Task<(string Here, string There, Guid Thread, string[] Pictures)> ShareWithoutPicturesAsync(int count)
    {
        string file = await _all.Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        (_, string there) = await ShareAsync(file);
        (Guid thread, string[] pictures) = await SayWithPicturesAsync(file, there, count);
        return (file, there, thread, pictures);
    }

    // The laptop begins a conversation with a picture once the studio has no room for that.
    private async Task<(Guid Thread, string Picture)> SayWithPictureAsync(string file, string there)
    {
        (Guid thread, string[] pictures) = await SayWithPicturesAsync(file, there, 1);
        return (thread, pictures[0]);
    }

    private async Task<(Guid Thread, string[] Pictures)> SayWithPicturesAsync(string file, string there, int count)
    {
        AgentThreadMetadata thread = await Threads(_all.Laptop).CreateAsync(file, "claude-code", "Pictures", AgentPermissionMode.Auto);
        string[] pictures =
            [.. new[] { ("sea", SKColors.Blue), ("hill", SKColors.Green) }.Take(count).Select(picture => _all.Laptop.Drive.WriteImage($"desktop/{picture.Item1}.png", picture.Item2))];
        await SayAsync(_all.Laptop, file, thread.Id, "Look", [.. pictures.Select(Attach)]);
        _all.Studio.Drive.Services.FreeSpace = ProjectSynchronizer.ReservedSpace;
        Task failed = _all.Studio.PauseAsync();
        await CloseAsync(_all.Laptop, file);
        await failed;
        await UntilSameAsync(file, there);
        return (thread.Id, pictures);
    }

    // Starts the tablet once while that is so, until it has looked at what it has missed, and returns how many files it misses then. It is
    // stopped after that, and started again with everything as it was.
    private async Task<int> StartOnceWithoutAsync(SyncedComputer tablet, Unread what, string copy)
    {
        await tablet.StopAsync();
        string read = what switch
        {
            Unread.ProjectFile => copy,
            Unread.Transcript => Directory.EnumerateFiles(tablet.Drive.Get("beutl"), "*.jsonl", SearchOption.AllDirectories).Single(),
            _ => Directory.EnumerateFiles(tablet.Drive.Get("beutl"), "index.json", SearchOption.AllDirectories).Single(),
        };
        byte[] before = File.ReadAllBytes(read);
        if (what == Unread.DamagedThreadList) File.WriteAllText(read, "[");
        else File.Delete(read);

        // A file that is here after all is forgotten at the same time as those that nothing names.
        string here = tablet.Drive.Write("here.png");
        EditPartners(tablet, partner => ((JsonObject)partner["missed"]!)[here] = ((JsonObject)partner["missed"]!).First().Value!.DeepClone());
        tablet.Drive.Services.ForgetThreads();
        await tablet.StartAsync();
        IReadOnlyDictionary<string, MissedFile> Missed() => tablet.Sync.Projects.Single().Partners[_all.Studio.Key.Value].Missed;
        await SyncedComputer.UntilAsync(() => !Missed().ContainsKey(here), () => "The tablet did not look at what it has missed.");
        int count = Missed().Count;

        await tablet.StopAsync();
        File.WriteAllBytes(read, before);
        await tablet.StartAsync();
        return count;
    }

    // Changes what a computer that is stopped knows of those that share its project.
    private static void EditPartners(SyncedComputer computer, Action<JsonObject> change)
    {
        string file = Directory.EnumerateFiles(computer.Drive.Get("home"), "project.json", SearchOption.AllDirectories).Single();
        var project = (JsonObject)JsonNode.Parse(File.ReadAllText(file))!;
        foreach ((_, JsonNode? partner) in project["partners"]!.AsObject()) change((JsonObject)partner!);
        File.WriteAllText(file, project.ToJsonString());
    }

    // The studio waits for nothing from the laptop.
    private Task UntilStudioHasAllAsync(string there)
        => SyncedComputer.UntilAsync(
            () => _all.Studio.Sync.Find(there)!.Partners[_all.Laptop.Key.Value] is { Media.Count: 0, Missed.Count: 0 },
            () => "The studio did not get the picture.");

    private static Task<string> CopyAsync(SyncedComputer computer, SyncedComputer from, Guid project)
        => computer.Sync.CopyHereAsync(from.Key, project.ToString(), CancellationToken.None);

    // There is room again, and the computer does not wait any longer.
    private static async Task GiveRoomAsync(SyncedComputer computer, Guid project, SyncedComputer from)
    {
        computer.Drive.Services.FreeSpace = null;
        await computer.Sync.SynchronizeAsync(project, from.Key, CancellationToken.None);
    }

    // Until the computer has the conversations of the other one, and has asked for the files of their messages.
    private static Task UntilAskedAsync(SyncedComputer computer, string file, SyncedComputer from, string there)
        => SyncedComputer.UntilAsync(
            () => computer.Sync.Find(file) is { } project && from.Sync.Find(there) is { } source
                && ThreadMerge.GetHash(project.Threads) == ThreadMerge.GetHash(source.Threads)
                && project.Partners[from.Key.Value] is { Parts: null, Media.Count: 0 },
            () => $"{Describe(computer, file)}\n{Describe(from, there)}");

    private static Task UntilMissedAsync(SyncedComputer computer, string file, int count)
        => SyncedComputer.UntilAsync(
            () => computer.Sync.Find(file)!.Partners.Values.Single() is { Media.Count: 0 } partner && partner.Missed.Count == count,
            () => $"{computer.Name} does not miss {count}.");

    private static Task UntilHasAsync(SyncedComputer computer, string file, params string[] pictures)
        => SyncedComputer.UntilAsync(
            () => pictures.All(File.Exists) && computer.Sync.Find(file)!.Partners.Values.All(partner => partner.Media.Count + partner.Missed.Count == 0),
            () => $"{computer.Name} did not get {string.Join(", ", pictures)}.");

    // The laptop changes the project, and the change gets to the computer.
    private async Task ChangeAsync(string file, SyncedComputer computer, string copy, string text)
    {
        await _all.Laptop.EditAsync(file, text);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(copy) == text, () => $"{computer.Name} did not get {text}.");
    }

    // Reads every conversation anew, as after its file was written, and has none of them counted as changed.
    private static async Task AssertNotChangedAsync(IReadOnlyDictionary<string, long> said, params (SyncedComputer Computer, string File)[] copies)
    {
        foreach ((SyncedComputer computer, string file) in copies)
        {
            foreach (string transcript in Directory.EnumerateFiles(computer.Drive.Get("beutl"), "*.jsonl", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(transcript, File.GetLastWriteTimeUtc(transcript).AddSeconds(1));
            await computer.Sync.LookAsync(file);
            Assert.That(computer.Sync.Find(file)!.Threads.Values.Single().Changes, Is.EqualTo(said), computer.Name);
        }
    }

    private static async Task<AgentUserAttachment[]> AttachmentsAsync(SyncedComputer computer, string file, Guid thread)
        => [.. (await Threads(computer).ReadTimelineAsync(file, thread)).OfType<AgentUserMessage>().SelectMany(message => message.Attachments ?? [])];

    private static AgentUserAttachment Attach(string path) => new(path, Path.GetFileName(path), null, null, IsImage: true);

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
