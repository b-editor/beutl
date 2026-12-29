using Beutl.RemoteControl;
using Beutl.Services.ProjectSync;

namespace Beutl.HeadlessUITests.ProjectSync;

// What a computer lists of the projects of another one.
[TestFixture]
public sealed class OtherProjectsTests
{
    private SyncedComputers _all = null!;

    private SyncedComputer Laptop => _all.Laptop;

    private SyncedComputer Studio => _all.Studio;

    private OtherComputer Seen => Laptop.Others.GetComputers().Single();

    [SetUp]
    public async Task SetUp() => _all = await SyncedComputers.StartAsync();

    [TearDown]
    public async Task TearDown() => await _all.DisposeAsync();

    private static RemoteProject Project(string name, string? picture = null, string? id = null)
        => new(id ?? $"id-{name}", name, $"/projects/{name}.bep", false, 0, 0, RemoteAgentState.Idle, false, DateTimeOffset.UnixEpoch, ThumbnailVersion: picture);

    private void List(params (RemoteProject Project, byte[] Picture)[] projects)
    {
        Studio.Listed.Clear();
        Studio.Listed.AddRange(projects);
    }

    // A list that is there from the beginning, before the two see each other.
    private async Task RestartAsync()
    {
        await Studio.StopAsync();
        await SyncedComputer.UntilAsync(() => !Seen.IsOnline, () => "The computer is still there.");
        await Studio.StartAsync();
    }

    private Task UntilListedAsync(params string[] names)
        => SyncedComputer.UntilAsync(() => Seen.Projects.Select(project => project.Name).SequenceEqual(names), () => $"The list is {string.Join(", ", Seen.Projects.Select(project => project.Name))}.");

    [Test]
    public async Task The_list_follows_what_happens_on_the_other_computer()
    {
        List((Project("a"), []), (Project("b"), []));
        await RestartAsync();
        await UntilListedAsync("a", "b");
        Assert.That((Seen.Name, Seen.IsOnline), Is.EqualTo(("Studio PC", true)));
        int changes = 0;
        Laptop.Others.Changed += () => Interlocked.Increment(ref changes);

        List((Project("c"), []), (Project("b") with { Name = "B" }, []));
        Studio.Tell("id-a");

        await UntilListedAsync("c", "B");
        await SyncedComputer.UntilAsync(() => Volatile.Read(ref changes) > 0, () => "Nobody was told.");
    }

    // Its answer to the question for the list was made before that, and comes later.
    [Test]
    public async Task What_the_computer_tells_while_it_is_asked_stays()
    {
        await Studio.StopAsync();
        await SyncedComputer.UntilAsync(() => !Seen.IsOnline, () => "The computer is still there.");
        int before = CountAnswers();
        var made = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.HoldAnswer = method =>
        {
            if (method != RemoteProjectMethods.List) return Task.CompletedTask;

            made.TrySetResult();
            return sent.Task;
        };
        await Studio.StartAsync();
        await made.Task.WaitAsync(TestLimits.Hang);

        List((Project("a"), []));
        Studio.Tell();
        await UntilListedAsync("a");
        sent.SetResult();

        await SyncedComputer.UntilAsync(() => CountAnswers() == before + 2, () => "Nobody has asked again.");
        await UntilListedAsync("a");

        int CountAnswers() => Studio.Answered.Count(method => method == RemoteProjectMethods.List);
    }

    [Test]
    public async Task It_stays_while_the_computer_is_away_also_for_the_next_start()
    {
        List((Project("a"), []));
        await RestartAsync();
        await UntilListedAsync("a");

        await Studio.StopAsync();
        await SyncedComputer.UntilAsync(() => !Seen.IsOnline, () => "The computer is still there.");
        await Laptop.StopAsync();
        await Laptop.StartAsync();

        Assert.That(Seen.IsOnline, Is.False);
        Assert.That(Seen.Projects.Select(project => project.Name), Is.EqualTo(new[] { "a" }));
        List((Project("b"), []));
        await Studio.StartAsync();
        await UntilListedAsync("b");
    }

    [Test]
    public async Task It_goes_with_the_link()
    {
        List((Project("a"), []));
        await RestartAsync();
        await UntilListedAsync("a");
        string folder = Directory.GetDirectories(Laptop.Drive.Get("home/elsewhere")).Single();

        await Laptop.Host.UnlinkAsync(Studio.Key);

        await SyncedComputer.UntilAsync(() => Laptop.Others.GetComputers().Count == 0 && !Directory.Exists(folder), () => "It is still there.");
    }

    [Test]
    public async Task A_picture_comes_once_and_stays_while_the_computer_is_away()
    {
        // Whatever the other computer calls a project, its picture has a place of its own.
        const string id = "../../../a";
        List((Project("a", "1", id), [1, 2, 3]));
        await RestartAsync();
        await UntilListedAsync("a");

        string? first = await Laptop.Others.GetThumbnailAsync(Studio.Key, Seen.Projects[0], CancellationToken.None);
        Studio.Listed[0] = (Studio.Listed[0].Project, [9]);
        string? again = await Laptop.Others.GetThumbnailAsync(Studio.Key, Seen.Projects[0], CancellationToken.None);

        Assert.That(Path.GetDirectoryName(first), Is.EqualTo(Directory.GetDirectories(Laptop.Drive.Get("home/elsewhere")).Single()));
        Assert.That(File.ReadAllBytes(first!), Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(again, Is.EqualTo(first));
        RemoteProject before = Seen.Projects[0];
        Studio.Listed[0] = (Project("a", "2", id), [9]);
        Studio.Tell();
        await SyncedComputer.UntilAsync(() => Seen.Projects[0].ThumbnailVersion == "2", () => "The laptop does not hear of the new picture.");
        string? next = await Laptop.Others.GetThumbnailAsync(Studio.Key, Seen.Projects[0], CancellationToken.None);
        Assert.That(File.ReadAllBytes(next!), Is.EqualTo(new byte[] { 9 }));
        Assert.That(first, Does.Not.Exist);
        // Somebody has asked for the one before a moment ago.
        Assert.That(await Laptop.Others.GetThumbnailAsync(Studio.Key, before, CancellationToken.None), Is.EqualTo(next));
        Assert.That(next, Does.Exist);
        await Studio.StopAsync();
        await SyncedComputer.UntilAsync(() => !Laptop.Sees(Studio), () => "The computer is still there.");
        Assert.That(await Laptop.Others.GetThumbnailAsync(Studio.Key, Project("a", "3", id), CancellationToken.None), Is.EqualTo(next));
        Assert.That(await Laptop.Others.GetThumbnailAsync(Studio.Key, Project("b", "1"), CancellationToken.None), Is.Null);
    }
}
