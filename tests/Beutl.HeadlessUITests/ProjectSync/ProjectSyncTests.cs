using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services.ProjectSync;
using SkiaSharp;

namespace Beutl.HeadlessUITests.ProjectSync;

// Two computers that keep a project the same.
[TestFixture]
public sealed class ProjectSyncTests
{
    private SyncedComputers _all = null!;

    private SyncedComputer Laptop => _all.Laptop;

    private SyncedComputer Studio => _all.Studio;

    [SetUp]
    public async Task SetUp() => _all = await SyncedComputers.StartAsync();

    [TearDown]
    public async Task TearDown() => await _all.DisposeAsync();

    // The laptop sends a project with a text and a picture from elsewhere, and the studio has all of it.
    private async Task<(string Here, string There)> ShareAsync(string text = "One")
    {
        string photo = Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red);
        string file = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText(text), SyncedFolder.CreateImage(photo));
        await Laptop.Sync.SendAsync(file, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0];
        await Laptop.UntilAsync(file, SyncedState.Same);
        await Studio.UntilAsync(there, SyncedState.Same);
        return (file, there);
    }

    // Has an image of the laptop name a file that only the studio has, in a folder that both of them call the same.
    private string NameSecret(string element)
    {
        Studio.Drive.Services.SharedFolders["Private"] = Studio.Drive.Get("private");
        SyncedFolder.NameImage(element, "beutl-media:Private/passport.png");
        return Studio.Drive.WriteImage("private/passport.png", SKColors.Black);
    }

    [AvaloniaTest]
    public async Task A_project_that_is_sent_is_a_project_there()
    {
        (string here, string there) = await ShareAsync();

        Assert.That(there, Is.EqualTo(Studio.Drive.Get("projects/trip/trip.bep")));
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));
        Assert.That(SyncedFolder.ReadImages(there), Is.EqualTo(new[] { Studio.Drive.Get("projects/trip/resources/photo.png") }));
        Assert.That(File.ReadAllBytes(SyncedFolder.ReadImages(there)[0]), Is.EqualTo(File.ReadAllBytes(SyncedFolder.ReadImages(here)[0])));
        Assert.That(Studio.Drive.Services.Arrived, Is.EqualTo(new[] { Studio.Drive.Get("projects/trip/resources/photo.png") }));
    }

    [AvaloniaTest]
    public async Task What_is_changed_on_one_computer_is_on_the_other_one_once_the_project_is_closed()
    {
        (string here, string there) = await ShareAsync();

        await Laptop.EditAsync(here, "Two");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change did not arrive.");
        await Laptop.UntilAsync(here, SyncedState.Same);
        string added = Studio.Drive.WriteImage("downloads/new.png", SKColors.Green);
        await Studio.OpenAsync(there);
        SyncedFolder.Edit(there, scene =>
        {
            SyncedFolder.GetText(scene).Text.Value = "Three";
            SyncedFolder.AddElement(scene, "new.belm", SyncedFolder.CreateImage(added), 5);
        });
        Studio.Close(there);

        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(here) == "Three" && File.Exists(Laptop.Drive.Get("projects/trip/resources/new.png")), () => "The change did not come back.");
        Assert.That(SyncedFolder.ReadImages(here), Is.EqualTo(new[] { Laptop.Drive.Get("pictures/photo.png"), Laptop.Drive.Get("projects/trip/resources/new.png") }));
        Assert.That(SyncedFolder.ReadImages(there), Is.EqualTo(new[] { Studio.Drive.Get("projects/trip/resources/photo.png"), added }));
        await Laptop.UntilAsync(here, SyncedState.Same);
        await Studio.UntilAsync(there, SyncedState.Same);
        // Nothing is left to be told.
        IReadOnlyDictionary<string, long> before = Laptop.Sync.Find(here)!.Changes;
        await Laptop.OpenAsync(here);
        Laptop.Close(here);
        await Studio.OpenAsync(there);
        Studio.Close(there);
        await Laptop.Sync.LookAsync(here);
        await Studio.Sync.LookAsync(there);
        Assert.That(Laptop.Sync.Find(here)!.Changes, Is.EquivalentTo(before));
        Assert.That(Studio.Sync.Find(there)!.Changes, Is.EquivalentTo(before));
    }

    [AvaloniaTest]
    public async Task Nothing_changes_under_a_window_that_has_the_project()
    {
        (string here, string there) = await ShareAsync();
        await Studio.OpenAsync(there);
        bool isTried = false;
        Studio.Drive.Services.Busy = () =>
        {
            isTried = true;
            return Task.CompletedTask;
        };
        string added = Laptop.Drive.WriteImage("pictures/new.png", SKColors.Green);
        await Laptop.OpenAsync(here);
        SyncedFolder.Edit(here, scene =>
        {
            SyncedFolder.GetText(scene).Text.Value = "Two";
            SyncedFolder.AddElement(scene, "new.belm", SyncedFolder.CreateImage(added), 5);
        });
        Laptop.Close(here);

        await Studio.UntilAsync(there, SyncedState.New);
        // The file is here before anyone needs it.
        await Laptop.UntilAsync(here, SyncedState.Unsent);
        await SyncedComputer.UntilAsync(
            () => Directory.Exists(Studio.Drive.Get("projects/trip/.beutl/sync")) && Directory.GetFiles(Studio.Drive.Get("projects/trip/.beutl/sync")).Length == 1, () => "The file did not come.");
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));
        Assert.That(isTried, Is.False, "It waits for the window, and does not ask again and again.");
        await Laptop.StopAsync();
        Studio.Close(there);

        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change was not taken in.");
        Assert.That(SyncedFolder.ReadImages(there).Select(File.Exists), Is.All.True);
        Assert.That(Studio.Drive.Services.Reopened, Is.Empty);
        // The user hears of it when they next open the project.
        Assert.That(await Studio.OpenAsync(there), Is.EqualTo(Laptop.Key));
        Studio.Close(there);
        Assert.That(await Studio.OpenAsync(there), Is.Null);
    }

    // The documents come first, so that the user has begun already.
    [AvaloniaTest]
    public async Task What_is_saved_while_the_files_are_put_into_their_places_is_sent()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0, saved = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0], picture = SyncedFolder.ReadImages(there).Single(), store = Studio.Drive.Get("projects/trip/.beutl/sync");
        await Studio.OpenAsync(there);
        // The last one is saved between the two times that the project is read for this.
        Studio.Drive.Services.Reading = () =>
        {
            if (!File.Exists(picture) && Directory.Exists(store) && Directory.GetFiles(store).Length > 0) SyncedFolder.SetText(there, $"Two {++saved}");
        };

        held.SetResult();

        await SyncedComputer.UntilAsync(() => File.Exists(picture), () => "The picture did not come.");
        Studio.Close(there);
        Assert.That(saved, Is.Positive);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(here) == $"Two {saved}", () => $"The laptop has {SyncedFolder.ReadText(here)}, and the studio {SyncedFolder.ReadText(there)}.");
        await Studio.UntilAsync(there, SyncedState.Same);
    }

    // As on Windows, where nobody can take the place of a file that a window reads.
    [AvaloniaTest]
    public async Task A_file_whose_place_is_taken_waits_until_the_window_lets_go_of_the_project()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0], picture = SyncedFolder.ReadImages(there).Single();
        await Studio.OpenAsync(there);
        Studio.Drive.Write("projects/trip/resources/photo.png/taken.txt");

        // It does not try again and again.
        Task paused = Studio.PauseAsync();
        held.SetResult();
        await paused;
        Directory.Delete(picture, recursive: true);
        Studio.Close(there);

        await SyncedComputer.UntilAsync(() => File.Exists(picture), () => "The picture did not get into its place.");
        await Laptop.UntilAsync(here, SyncedState.Same);
    }

    // Nobody has closed it there.
    [AvaloniaTest]
    public async Task Opening_the_project_takes_in_what_the_other_computer_has_open()
    {
        (string here, string there) = await ShareAsync();
        await Laptop.OpenAsync(here);
        SyncedFolder.SetText(here, "Two");

        RemotePublicKey? from = await Studio.OpenAsync(there);

        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("Two"));
        Assert.That(from, Is.EqualTo(Laptop.Key));
        Assert.That(Studio.GetStatus(there)!.IsOpenThere, Is.True);
    }

    [AvaloniaTest]
    public async Task When_both_have_changed_something_nothing_happens_until_somebody_chooses()
    {
        (string here, string there) = await ShareAsync();
        await Laptop.OpenAsync(here);
        await Studio.OpenAsync(there);
        SyncedFolder.SetText(here, "Laptop");
        SyncedFolder.SetText(there, "Studio");
        Laptop.Close(here);
        Studio.Close(there);

        await Laptop.UntilAsync(here, SyncedState.Both);
        await Studio.UntilAsync(there, SyncedState.Both);
        await Laptop.OpenAsync(here);
        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Laptop"));
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("Studio"));
        await Laptop.Sync.ChooseAsync(Laptop.Sync.Find(here)!.Id, Studio.Key, isOther: true);

        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Studio"));
        Assert.That(Laptop.Drive.Services.Reopened, Is.EqualTo(new[] { here }));
        await Laptop.UntilAsync(here, SyncedState.Same);
        await Studio.UntilAsync(there, SyncedState.Same);
        Assert.That(Studio.Drive.Services.Projects, Has.Count.EqualTo(1), "Its version is the one that is used.");
        // What the laptop had is another project now, with the same picture.
        string kept = Laptop.Drive.Services.Projects[1];
        Assert.That(kept, Is.EqualTo(Laptop.Drive.Get("projects/trip (Test PC)/trip (Test PC).bep")));
        Assert.That(SyncedFolder.ReadText(kept), Is.EqualTo("Laptop"));
        Assert.That(SyncedFolder.ReadImages(kept), Is.EqualTo(new[] { Laptop.Drive.Get("pictures/photo.png") }));
        Assert.That(ProjectReader.ReadId(kept), Is.Not.EqualTo(ProjectReader.ReadId(here)));
        Assert.That(Laptop.Sync.GetStatuses(kept), Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_version_of_this_computer_can_be_chosen_too()
    {
        (string here, string there) = await ShareAsync();
        await Laptop.OpenAsync(here);
        await Studio.OpenAsync(there);
        SyncedFolder.SetText(here, "Laptop");
        SyncedFolder.SetText(there, "Studio");
        Laptop.Close(here);
        Studio.Close(there);
        await Laptop.UntilAsync(here, SyncedState.Both);
        await Studio.UntilAsync(there, SyncedState.Both);

        await Laptop.Sync.ChooseAsync(Laptop.Sync.Find(here)!.Id, Studio.Key, isOther: false);

        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Laptop", () => "The choice did not arrive.");
        await Laptop.UntilAsync(here, SyncedState.Same);
        await Studio.UntilAsync(there, SyncedState.Same);
        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Laptop"));
        Assert.That(Laptop.Drive.Services.Projects, Has.Count.EqualTo(1));
        string kept = Studio.Drive.Services.Projects[1];
        Assert.That(SyncedFolder.ReadText(kept), Is.EqualTo("Studio"));
        Assert.That(File.ReadAllBytes(SyncedFolder.ReadImages(kept)[0]), Is.EqualTo(File.ReadAllBytes(SyncedFolder.ReadImages(here)[0])));
        Assert.That(SyncedFolder.ReadImages(kept), Is.EqualTo(new[] { Studio.Drive.Get("projects/trip (Test PC)/resources/photo.png") }));
        // It is over with that.
        await Studio.EditAsync(there, "Again");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(here) == "Again", () => "The change did not come back.");
        await Laptop.EditAsync(here, "And again");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "And again", () => "The change did not arrive.");
        Assert.That(Studio.Drive.Services.Projects, Has.Count.EqualTo(2));
        // Some programs write into the file that is there.
        File.AppendAllText(SyncedFolder.ReadImages(there)[0], "changed");
        Assert.That(File.ReadAllBytes(SyncedFolder.ReadImages(kept)[0]), Is.EqualTo(File.ReadAllBytes(SyncedFolder.ReadImages(here)[0])));
    }

    [AvaloniaTest]
    public async Task A_version_that_is_in_the_history_is_no_project_of_its_own()
    {
        (string here, string there) = await ShareAsync();
        Laptop.Drive.Services.HasHistory = Studio.Drive.Services.HasHistory = true;
        await Laptop.OpenAsync(here);
        await Studio.OpenAsync(there);
        SyncedFolder.SetText(here, "Laptop");
        SyncedFolder.SetText(there, "Studio");
        Laptop.Close(here);
        Studio.Close(there);
        await Laptop.UntilAsync(here, SyncedState.Both);

        await Laptop.Sync.ChooseAsync(Laptop.Sync.Find(here)!.Id, Studio.Key, isOther: true);

        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Studio"));
        Assert.That(Laptop.Drive.Services.Projects, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task The_same_change_on_both_computers_is_none()
    {
        (string here, string there) = await ShareAsync();
        await Laptop.OpenAsync(here);
        await Studio.OpenAsync(there);
        SyncedFolder.SetText(here, "Two");
        SyncedFolder.SetText(there, "Two");
        Laptop.Close(here);
        Studio.Close(there);

        await SyncedComputer.UntilAsync(() => Laptop.Sync.Find(here)!.Changes.Count == 2, () => "The computers have not heard of each other.");
        await Laptop.UntilAsync(here, SyncedState.Same);
        await Studio.UntilAsync(there, SyncedState.Same);
        Assert.That(Laptop.Drive.Services.Projects.Concat(Studio.Drive.Services.Projects).Count(), Is.EqualTo(2));
    }

    // The studio finds out that both have the same when it is told of the change, and the laptop when it gets the answer. Each has to
    // hear that the other one has found out.
    [AvaloniaTest]
    public async Task The_same_change_on_both_computers_is_none_when_only_one_of_them_tells_of_it()
    {
        (string here, string there) = await ShareAsync();
        SyncedFolder.SetText(here, "Two");
        SyncedFolder.SetText(there, "Two");
        await Laptop.Sync.LookAsync(here);
        await Studio.Sync.LookAsync(there);

        Laptop.Close(here);

        await SyncedComputer.UntilAsync(() => Laptop.Sync.Find(here)!.Changes.Count == 2, () => "The computers have not heard of each other.");
        await Laptop.UntilAsync(here, SyncedState.Same);
        await Studio.UntilAsync(there, SyncedState.Same);
    }

    [AvaloniaTest]
    public async Task What_was_taken_in_can_be_taken_back()
    {
        (string here, string there) = await ShareAsync();
        string photo = Studio.Drive.Get("projects/trip/resources/photo.png");
        byte[] before = File.ReadAllBytes(photo);
        // The same file, with something else in it.
        await Laptop.OpenAsync(here);
        SyncedFolder.SetText(here, "Two");
        Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Blue);
        Laptop.Close(here);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two" && !SyncedFolder.ReadBytes(photo).SequenceEqual(before), () => "The change did not arrive.");
        await Laptop.UntilAsync(here, SyncedState.Same);
        await Studio.OpenAsync(there);
        using (StorageWriteTransaction.InjectFaultsForTesting((step, _) =>
               {
                   if (step == StorageWriteStep.Replace) throw new IOException("The drive is gone.");
               }))
            await Studio.Sync.UndoAsync(Studio.Sync.Find(there)!.Id);
        Assert.That(Studio.GetStatus(there)!.Problem, Is.EqualTo(ProjectSyncProblem.Failed));
        Studio.Drive.Services.Reopened.Clear();

        await Studio.Sync.UndoAsync(Studio.Sync.Find(there)!.Id);

        Assert.That(Studio.GetStatus(there)!.Problem, Is.Null);
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));
        Assert.That(File.ReadAllBytes(photo), Is.EqualTo(before));
        Assert.That(Studio.Drive.Services.Reopened, Is.EqualTo(new[] { there }));
        // The other computer gets that, but its picture elsewhere stays as the user has made it.
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(here) == "One", () => "It did not go back on the other computer.");
        string own = Laptop.Drive.Get("projects/trip/resources/photo.png");
        await SyncedComputer.UntilAsync(() => File.Exists(own), () => "The picture did not come.");
        Assert.That(SyncedFolder.ReadImages(here), Is.EqualTo(new[] { own }));
        Assert.That(File.ReadAllBytes(own), Is.EqualTo(before));
        Assert.That(File.ReadAllBytes(Laptop.Drive.Get("pictures/photo.png")), Is.Not.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task Without_the_automatic_way_nothing_goes_until_the_user_asks_for_it()
    {
        (string here, string there) = await ShareAsync();
        Guid id = Laptop.Sync.Find(here)!.Id;
        Laptop.Sync.SetAutomatic(id, Studio.Key, false);
        Studio.Sync.SetAutomatic(id, Laptop.Key, false);
        await Laptop.EditAsync(here, "Two");
        await Laptop.UntilAsync(here, SyncedState.Unsent);
        await Studio.OpenAsync(there);
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));

        await Studio.Sync.SynchronizeAsync(id, Laptop.Key, CancellationToken.None);

        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("Two"));
        Assert.That(Studio.Drive.Services.Reopened, Is.EqualTo(new[] { there }));
    }

    [AvaloniaTest]
    public async Task Two_projects_go_their_own_ways_after_the_end_of_it_and_can_find_together_again()
    {
        (string here, string there) = await ShareAsync();
        Guid id = Laptop.Sync.Find(here)!.Id;

        await Laptop.Sync.LeaveAsync(id, Studio.Key);
        await SyncedComputer.UntilAsync(() => Studio.Sync.GetStatuses(there).Count == 0, () => "The other computer did not hear of it.");
        await Laptop.EditAsync(here, "Two");
        Assert.That(Laptop.Sync.GetStatuses(here), Is.Empty);
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));

        // Only one of them has been changed since, so nobody has to choose.
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change did not arrive.");
        await Laptop.UntilAsync(here, SyncedState.Same);
        Assert.That(Studio.Drive.Services.Projects, Has.Count.EqualTo(1));
    }

    // An answer of the laptop from the time in between arrives after that.
    [AvaloniaTest]
    public async Task What_a_computer_says_before_it_sends_a_project_again_does_not_end_that()
    {
        (string here, string there) = await ShareAsync();
        TaskCompletionSource answered = new(TaskCreationOptions.RunContinuationsAsynchronously), held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Hold = method => method == RemoteComputerProjectMethods.Leave ? throw new RemoteRpcException(RemoteErrorCodes.InternalError, "Not now.") : Task.CompletedTask;
        await Laptop.Sync.LeaveAsync(Laptop.Sync.Find(here)!.Id, Studio.Key);
        Laptop.HoldAnswer = method =>
        {
            if (method != RemoteComputerProjectMethods.Exchange) return Task.CompletedTask;

            answered.TrySetResult();
            return held.Task;
        };
        Studio.Close(there);
        await answered.Task.WaitAsync(TestLimits.Hang);

        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        held.SetResult();

        await Laptop.EditAsync(here, "Two");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The two do not share it any more.");
    }

    [AvaloniaTest]
    public async Task A_computer_that_was_away_hears_that_it_is_over()
    {
        (string here, string there) = await ShareAsync();
        await Studio.StopAsync();
        await SyncedComputer.UntilAsync(() => !Laptop.Sees(Studio), () => "The computer is still there.");
        await Laptop.Sync.LeaveAsync(Laptop.Sync.Find(here)!.Id, Studio.Key);

        await Studio.StartAsync();

        await SyncedComputer.UntilAsync(() => Studio.Sync.GetStatuses(there).Count == 0, () => "The other computer did not hear of it.");
        Assert.That(there, Does.Exist);
    }

    // As when it ended all of a sudden.
    [AvaloniaTest]
    public async Task What_was_changed_while_Beutl_did_not_run_goes_to_the_other_computer()
    {
        (string here, string there) = await ShareAsync();
        await Laptop.StopAsync();
        SyncedFolder.SetText(here, "Two");

        await Laptop.StartAsync();

        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change did not arrive.");
        await Laptop.UntilAsync(here, SyncedState.Same);
    }

    // The next Beutl may be running already.
    [AvaloniaTest]
    public async Task Nothing_is_written_after_the_end()
    {
        (string here, _) = await ShareAsync();
        await Laptop.StopAsync();
        string record = Directory.GetFiles(Laptop.Drive.Get("home/projects"), "project.json", SearchOption.AllDirectories).Single();
        string before = File.ReadAllText(record);

        Laptop.Sync.SetAutomatic(Laptop.Sync.Find(here)!.Id, Studio.Key, false);
        Laptop.Sync.OnDeleted(here);

        Assert.That(File.ReadAllText(record), Is.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task What_was_changed_while_the_other_computer_was_away_goes_there_later()
    {
        (string here, string there) = await ShareAsync();
        await Studio.StopAsync();
        await SyncedComputer.UntilAsync(() => !Laptop.Sees(Studio), () => "The computer is still there.");
        await Laptop.EditAsync(here, "Two");
        await Laptop.UntilAsync(here, SyncedState.Unsent);
        await Laptop.StopAsync();

        await Laptop.StartAsync();
        await Studio.StartAsync();

        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change did not arrive.");
        await Laptop.UntilAsync(here, SyncedState.Same);
    }

    [AvaloniaTest]
    public async Task A_project_of_the_other_computer_can_be_copied_here()
    {
        string photo = Studio.Drive.WriteImage("pictures/photo.png", SKColors.Red);
        string there = await Studio.CreateProjectAsync("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(photo));

        string here = await Laptop.Sync.CopyHereAsync(Studio.Key, ProjectReader.ReadId(there)!.Value.ToString(), CancellationToken.None);

        Assert.That(here, Is.EqualTo(Laptop.Drive.Get("projects/trip/trip.bep")));
        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("One"));
        await Laptop.UntilAsync(here, SyncedState.Same);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadImages(here).All(File.Exists), () => "The picture did not come.");
        await Laptop.EditAsync(here, "Two");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change did not arrive.");
    }

    // As when it was brought along on a drive, or came from a repository.
    [AvaloniaTest]
    public async Task A_project_that_the_other_computer_has_already_is_not_made_again()
    {
        string here = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        string there = Studio.Drive.Get("mine/trip.bep");
        foreach ((string path, string text) in SyncedFolder.ReadAll(here)) Studio.Drive.Write($"mine/{path}", text);
        await Studio.Drive.Services.AddProjectAsync(there);
        // The studio goes on with it before the laptop knows that it has agreed.
        Studio.HoldAnswer = method => method == RemoteComputerProjectMethods.Send
            ? SyncedComputer.UntilAsync(() => Laptop.Answered.Contains(RemoteComputerProjectMethods.Exchange), () => "The studio does not go on.") : Task.CompletedTask;

        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);

        await Studio.UntilAsync(there, SyncedState.Same);
        await Laptop.UntilAsync(here, SyncedState.Same);
        Assert.That(Studio.Drive.Services.Projects, Is.EqualTo(new[] { there }));
        await Studio.EditAsync(there, "Two");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(here) == "Two", () => "The change did not come.");
    }

    [AvaloniaTest]
    public async Task The_link_between_the_computers_ends_it_too()
    {
        (string here, string there) = await ShareAsync();

        await Laptop.Host.UnlinkAsync(Studio.Key);

        await SyncedComputer.UntilAsync(() => Laptop.Sync.GetStatuses(here).Count == 0 && Studio.Sync.GetStatuses(there).Count == 0, () => "It goes on without a link.");
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));
    }

    [AvaloniaTest]
    public async Task A_computer_that_is_not_there_gets_nothing()
    {
        string here = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        await Studio.StopAsync();
        await SyncedComputer.UntilAsync(() => !Laptop.Sees(Studio), () => "The computer is still there.");

        RemoteComputerException? exception = await Assert.CatchAsync<RemoteComputerException>(() => Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None));

        Assert.That(exception!.Error, Is.EqualTo(RemoteComputerError.Offline));
        Assert.That(Laptop.Sync.GetStatuses(here), Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_version_that_is_kept_does_not_give_away_later_what_the_other_computer_has_named()
    {
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        string secret = NameSecret(Laptop.Drive.Get("projects/trip/Main/1.belm"));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0];
        await Laptop.OpenAsync(here);
        await Studio.OpenAsync(there);
        SyncedFolder.SetText(here, "Laptop");
        SyncedFolder.SetText(there, "Studio");
        Laptop.Close(here);
        Studio.Close(there);
        await Studio.UntilAsync(there, SyncedState.Both);
        await Studio.Sync.ChooseAsync(Studio.Sync.Find(there)!.Id, Laptop.Key, isOther: true);
        string kept = Studio.Drive.Services.Projects[1];

        await Studio.Sync.SendAsync(kept, Laptop.Key, CancellationToken.None);

        await SyncedComputer.UntilAsync(() => Laptop.HasProjects(2), () => "The kept version did not arrive.");
        string arrived = Laptop.Drive.Services.Projects[1];
        await Studio.UntilAsync(kept, SyncedState.Same);
        Assert.That(SyncedFolder.ReadText(arrived), Is.EqualTo("Studio"));
        Assert.That(Studio.Sync.Find(there)!.Foreign, Does.Contain(secret));
        Assert.That(Studio.Sync.Find(kept)!.Foreign, Does.Contain(secret));
        Assert.That(Laptop.Sync.Find(arrived)!.Awaited, Is.Empty);
        Assert.That(Directory.GetFiles(Laptop.Drive.Path, "passport.png", SearchOption.AllDirectories), Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_version_that_cannot_be_written_leaves_everything_as_it_was_until_it_can()
    {
        (string here, string there) = await ShareAsync();
        await Studio.OpenAsync(there);
        await Laptop.OpenAsync(here);
        SyncedFolder.Edit(here, scene =>
        {
            SyncedFolder.GetText(scene).Text.Value = "Two";
            SyncedFolder.AddElement(scene, "new.belm", SyncedFolder.CreateImage(Laptop.Drive.Get("pictures/photo.png")), 5);
        });
        string secret = NameSecret(Laptop.Drive.Get("projects/trip/Main/new.belm"));
        Laptop.Close(here);
        await SyncedComputer.UntilAsync(() => Studio.Sync.Find(there)!.Partners.Values.Single().Arrived is not null, () => "The version did not come.");

        using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
               {
                   if (step == StorageWriteStep.Replace && path.EndsWith("new.belm", StringComparison.Ordinal)) throw new IOException("The drive is gone.");
               }))
            Assert.That(await Studio.Sync.TakeInNowAsync(Studio.Sync.Find(there)!.Id), Is.False);

        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));
        Assert.That(Studio.Sync.Find(there)!.Writing, Is.Null);
        Assert.That(Studio.Sync.Find(there)!.Foreign, Does.Contain(secret), "Some of its documents could be there.");
        Assert.That(Studio.GetStatus(there)!.Problem, Is.EqualTo(ProjectSyncProblem.Failed));
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here)!.ProblemThere == ProjectSyncProblem.Failed, () => "The laptop does not hear of it.");
        Studio.Close(there);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change was not taken in.");
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same, ProblemThere: null }, () => "The laptop does not hear that it is over.");
    }

    // The studio has the file of the second scene, and it is not a part of the project there either.
    [AvaloniaTest]
    public async Task What_the_user_does_with_a_version_that_cannot_be_read_again_is_never_written_over()
    {
        (string here, string there) = await ShareAsync();
        Studio.Drive.CreateProject("other", SyncedFolder.CreateText("Mine"));
        await Laptop.OpenAsync(here);
        SyncedFolder.SetText(here, "Two");
        File.WriteAllText(here, File.ReadAllText(here).Replace("\"Main/Main.scene\"", "\"Main/Main.scene\",\n    \"../other/Main/Main.scene\"", StringComparison.Ordinal));
        Laptop.Close(here);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change did not arrive.");
        // All of it is there, also when it cannot be read.
        await Studio.UntilAsync(there, SyncedState.Same);

        await Studio.EditAsync(there, "Three");
        await Studio.OpenAsync(there);

        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("Three"));
        Assert.That(Studio.Sync.Find(there)!.Writing, Is.Null);
    }

    [AvaloniaTest]
    [TestCase(true)]
    // In the file manager.
    [TestCase(false)]
    public async Task A_project_that_was_deleted_on_one_computer_stays_on_the_other_one_and_can_come_again(bool isInBeutl)
    {
        (string here, string there) = await ShareAsync();
        await Studio.Drive.Services.RemoveProjectAsync(there);
        Directory.Delete(Path.GetDirectoryName(there)!, recursive: true);
        if (isInBeutl)
        {
            Studio.Sync.OnDeleted(there);
            await SyncedComputer.UntilAsync(() => Laptop.Sync.GetStatuses(here).Count == 0, () => "The laptop did not hear of it.");
        }

        await Laptop.EditAsync(here, "Two");
        await Laptop.Sync.LookAsync(here);
        Assert.That(there, Does.Not.Exist);
        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Two"));
        // The laptop would hear that the studio does not have it.
        bool wasUnknown = false;
        Studio.Sync.Changed += _ => wasUnknown |= Studio.Sync.Projects.Count == 0;
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);

        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not come again.");
        Assert.That(wasUnknown, Is.False);
        await Laptop.UntilAsync(here, SyncedState.Same);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadImages(there).All(File.Exists), () => "The picture did not come.");
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("Two"));
    }

    // Neither of the two takes it for the end of a project that the other one is only about to hear of it.
    [AvaloniaTest]
    public async Task A_project_can_be_sent_while_the_computers_talk_about_another_one()
    {
        (string here, string there) = await ShareAsync();
        string second = await Laptop.CreateProjectAsync("second", SyncedFolder.CreateText("Two"));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Hold = method =>
        {
            if (method != RemoteComputerProjectMethods.Send) return Task.CompletedTask;

            asked.TrySetResult();
            return held.Task;
        };
        Task sending = Laptop.Sync.SendAsync(second, Studio.Key, CancellationToken.None);
        await asked.Task.WaitAsync(TestLimits.Hang);

        Laptop.Sync.OnShown(here);
        Studio.Sync.OnShown(there);
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here)!.IsOpenThere, () => "The studio does not tell that it is open there.");
        Studio.Sync.OnLeft(there);
        // By now the studio is done with the first answer.
        await SyncedComputer.UntilAsync(() => !Laptop.GetStatus(here)!.IsOpenThere, () => "The studio does not tell that it is closed there.");
        held.SetResult();
        await sending;

        await SyncedComputer.UntilAsync(() => Studio.HasProjects(2), () => "The second project did not arrive.");
        await Laptop.UntilAsync(second, SyncedState.Same);
    }

    [AvaloniaTest]
    public async Task A_project_that_the_other_computer_refuses_is_shared_only_when_it_was_before()
    {
        string here = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        bool isRefused = true;
        Studio.Hold = method => isRefused && method == RemoteComputerProjectMethods.Send
            ? Task.FromException(new RemoteRpcException(RemoteErrorCodes.ProjectUnreadable, "Not now.")) : Task.CompletedTask;

        await Assert.CatchAsync<RemoteRpcException>(() => Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None));
        Assert.That(Laptop.Sync.GetStatuses(here), Is.Empty);
        isRefused = false;
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await Laptop.UntilAsync(here, SyncedState.Same);

        isRefused = true;
        await Assert.CatchAsync<RemoteRpcException>(() => Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None));
        Assert.That(Laptop.GetStatus(here)?.State, Is.EqualTo(SyncedState.Same));
    }

    // In the file manager, so that Beutl hears of it only when the user opens it there.
    [AvaloniaTest]
    public async Task A_project_that_the_user_has_moved_is_still_known_when_it_is_sent_again()
    {
        (string here, string there) = await ShareAsync();
        string secret = NameSecret(Laptop.Drive.Get("projects/trip/Main/1.belm"));
        await Laptop.EditAsync(here, "Two");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Two", () => "The change did not arrive.");
        string moved = Studio.Drive.Get("elsewhere/trip/trip.bep");
        Directory.CreateDirectory(Studio.Drive.Get("elsewhere"));
        Directory.Move(Path.GetDirectoryName(there)!, Path.GetDirectoryName(moved)!);
        await Studio.Drive.Services.RemoveProjectAsync(there);
        await Studio.Drive.Services.AddProjectAsync(moved);
        await Laptop.EditAsync(here, "Three");

        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);

        // Only the laptop has changed it since, which would not be known of a copy that has just been found.
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(moved) == "Three", () => "The change was not taken in.");
        await Studio.UntilAsync(moved, SyncedState.Same);
        Assert.That(Studio.Sync.Find(moved)!.Foreign, Does.Contain(secret));
        Assert.That(Studio.Drive.Services.Projects, Is.EqualTo(new[] { moved }));
        Assert.That(there, Does.Not.Exist);
    }

    [AvaloniaTest]
    public async Task A_computer_that_does_not_share_a_project_any_more_has_no_say_in_it()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0];
        Guid id = Studio.Sync.Find(there)!.Id;
        // The user of the studio keeps what has come.
        await Studio.Sync.LeaveAsync(id, Laptop.Key);

        await using (RemoteComputerConnection connection = await Laptop.Host.ConnectAsync(Studio.Key, ProjectSynchronizer.ConnectionCapabilities, cancellationToken: CancellationToken.None))
            await connection.RequestAsync(RemoteComputerProjectMethods.Capability, RemoteComputerProjectMethods.Leave, new RemoteComputerProjectParams(id), CancellationToken.None);

        await Studio.Sync.LookAsync(there);
        held.SetResult();
        Assert.That(there, Does.Exist);
        Assert.That(Studio.Drive.Services.Projects, Is.EqualTo(new[] { there }));
    }

    [AvaloniaTest]
    public async Task Whoever_sends_a_project_can_think_better_of_it_while_the_files_are_on_their_way()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        // The documents come, and the files do not.
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        (int count, long size) = await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        Assert.That((count, size), Is.EqualTo((1, new FileInfo(Laptop.Drive.Get("pictures/photo.png")).Length)));
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0];

        await Laptop.Sync.LeaveAsync(Laptop.Sync.Find(here)!.Id, Studio.Key);
        held.SetResult();

        await SyncedComputer.UntilAsync(() => Studio.HasProjects(0), () => "A part of the project stays there.");
        Assert.That(Path.GetDirectoryName(there), Does.Not.Exist);
        Assert.That(Studio.Sync.Projects, Is.Empty);
        Assert.That(Laptop.Sync.GetStatuses(here), Is.Empty);
        Assert.That(here, Does.Exist);
    }

    [AvaloniaTest]
    public async Task Files_that_do_not_come_any_more_are_not_on_their_way()
    {
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? Task.Delay(Timeout.Infinite) : Task.CompletedTask;
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0], picture = SyncedFolder.ReadImages(there).Single();
        await Studio.OpenAsync(there);
        Assert.That(Studio.Sync.IsArriving(picture), Is.True);
        Assert.That(Studio.Sync.GetArrivals().Keys, Is.EqualTo(new[] { picture }));

        await Studio.Sync.LeaveAsync(Studio.Sync.Find(there)!.Id, Laptop.Key);

        Assert.That(Studio.Sync.IsArriving(picture), Is.False);
        Assert.That(Studio.Sync.GetArrivals(), Is.Empty);
        // The window looks at it again.
        Assert.That(Studio.Drive.Services.Arrived, Is.EqualTo(new[] { picture }));
        Assert.That(there, Does.Exist);
    }

    [AvaloniaTest]
    public async Task A_project_whose_files_are_still_to_go_is_not_the_same_after_a_restart()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await Laptop.UntilAsync(here, SyncedState.Sending);

        await Laptop.StopAsync();
        await Laptop.StartAsync();

        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here)!.IsOnline, () => "The computers do not see each other.");
        Assert.That(Laptop.GetStatus(here)!.State, Is.EqualTo(SyncedState.Sending));
        held.SetResult();
        await Laptop.UntilAsync(here, SyncedState.Same);
    }

    // The windows of the other computer were busy, so that the part of it there was not deleted yet.
    [AvaloniaTest]
    public async Task A_project_that_is_sent_again_right_after_it_was_called_back_stays()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0];
        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Drive.Services.Busy = () =>
        {
            deleting.TrySetResult();
            return busy.Task;
        };
        await Laptop.Sync.LeaveAsync(Laptop.Sync.Find(here)!.Id, Studio.Key);
        await deleting.Task.WaitAsync(TestLimits.Hang);

        try
        {
            await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        }
        finally
        {
            busy.SetResult();
            held.SetResult();
        }

        // Whatever the studio had begun is over then.
        await Studio.StopAsync();
        Assert.That(there, Does.Exist);
        await Studio.StartAsync();
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadImages(there).All(File.Exists), () => "The picture did not come.");
        await Laptop.UntilAsync(here, SyncedState.Same);
        Assert.That(Studio.Drive.Services.Projects, Is.EqualTo(new[] { there }));
    }

    [AvaloniaTest]
    public async Task Without_a_direct_connection_the_one_who_sends_hears_why_nothing_comes()
    {
        await SetRouteAsync(false);
        string here = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));

        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);

        await SyncedComputer.UntilAsync(
            () => Laptop.GetStatus(here) is { State: SyncedState.Unsent, ProblemThere: ProjectSyncProblem.NoDirectConnection }, () => $"The laptop hears {Laptop.GetStatus(here)}.");
        Assert.That(Studio.Drive.Services.Projects, Is.Empty);
        // They are in one network now.
        await SetRouteAsync(true);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1), () => "The project did not arrive.");
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same, ProblemThere: null }, () => $"The laptop hears {Laptop.GetStatus(here)}.");
    }

    private async Task SetRouteAsync(bool hasRoute)
    {
        foreach (SyncedComputer computer in new[] { Laptop, Studio })
        {
            await computer.StopAsync();
            computer.HasRoute = hasRoute;
        }

        await Laptop.StartAsync();
        await Studio.StartAsync();
        await SyncedComputer.UntilAsync(() => Laptop.Sees(Studio) && Studio.Sees(Laptop), () => "The computers do not see each other.");
    }

    [AvaloniaTest]
    public async Task Files_that_have_no_room_go_on_when_the_one_who_sends_asks_for_it()
    {
        Studio.Drive.Services.FreeSpace = 10;
        Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here)?.ProblemThere == ProjectSyncProblem.StorageFull, () => $"The laptop hears {Laptop.GetStatus(here)}.");
        string there = Studio.Drive.Services.Projects.Single(), picture = SyncedFolder.ReadImages(there).Single();
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));
        Assert.That(picture, Does.Not.Exist);

        await Studio.PauseAsync();
        Studio.Drive.Services.FreeSpace = null;
        await Laptop.Sync.SynchronizeAsync(Laptop.Sync.Find(here)!.Id, Studio.Key, CancellationToken.None);

        await SyncedComputer.UntilAsync(() => File.Exists(picture), () => "The picture did not come.");
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same, ProblemThere: null }, () => $"The laptop hears {Laptop.GetStatus(here)}.");
    }

    [AvaloniaTest]
    public async Task What_has_come_in_part_needs_no_room_any_more()
    {
        Studio.Drive.Services.FreeSpace = 10;
        Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        string photo = Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red);
        string here = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(photo));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here)?.ProblemThere == ProjectSyncProblem.StorageFull, () => $"The laptop hears {Laptop.GetStatus(here)}.");
        string there = Studio.Drive.Services.Projects.Single();
        RemoteContent content = Studio.Sync.Find(there)!.Awaited.Values.Single();
        string part = new RemoteContentFile(content, ProjectWriter.GetStorePath(there, content.Sha256)).PartPath;
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);

        File.WriteAllBytes(part, File.ReadAllBytes(photo)[..^1]);
        Studio.Drive.Services.FreeSpace = ProjectSynchronizer.ReservedSpace + 1;

        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same, ProblemThere: null }, () => $"The laptop hears {Laptop.GetStatus(here)}.");
    }

    [AvaloniaTest]
    public async Task A_project_that_cannot_get_its_files_does_not_hold_up_the_others()
    {
        Studio.Drive.Services.FreeSpace = 10;
        Studio.Drive.Services.FullFolder = Studio.Drive.Get("projects/film");
        Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        string film = await Laptop.CreateProjectAsync("film", SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/film.png", SKColors.Red)));
        string trip = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/trip.png", SKColors.Blue)));
        await Laptop.Sync.SendAsync(film, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(film)?.ProblemThere == ProjectSyncProblem.StorageFull, () => $"The laptop hears {Laptop.GetStatus(film)}.");

        await Laptop.Sync.SendAsync(trip, Studio.Key, CancellationToken.None);

        await Laptop.UntilAsync(trip, SyncedState.Same);
        Assert.That(Laptop.GetStatus(trip)!.ProblemThere, Is.Null);
        Assert.That(Laptop.GetStatus(film)!.ProblemThere, Is.EqualTo(ProjectSyncProblem.StorageFull));
    }

    // The folder for projects is a file at first.
    [AvaloniaTest]
    public async Task A_project_that_cannot_be_written_the_first_time_comes_as_soon_as_it_can()
    {
        string folder = Studio.Drive.Write("projects");
        Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        string here = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here)?.ProblemThere == ProjectSyncProblem.Failed, () => $"The laptop hears {Laptop.GetStatus(here)}.");

        File.Delete(folder);

        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same, ProblemThere: null }, () => $"The laptop hears {Laptop.GetStatus(here)}.");
        Assert.That(Studio.Drive.Services.Projects, Is.EqualTo(new[] { Studio.Drive.Get("projects/trip/trip.bep") }));
        Assert.That(Directory.GetFileSystemEntries(folder), Has.Length.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Two_projects_with_one_name_do_not_get_the_same_folder()
    {
        string first = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        string other = Laptop.Drive.CreateProject("other", SyncedFolder.CreateText("Two")), second = Laptop.Drive.Get("elsewhere/trip/trip.bep");
        Directory.CreateDirectory(Laptop.Drive.Get("elsewhere"));
        Directory.Move(Path.GetDirectoryName(other)!, Path.GetDirectoryName(second)!);
        File.Move(Laptop.Drive.Get("elsewhere/trip/other.bep"), second);
        // Both have chosen a folder before either one is made.
        using var both = new ManualResetEventSlim();
        int count = 0;
        Studio.Drive.Services.Preparing = () =>
        {
            if (Interlocked.Increment(ref count) == 2) both.Set();
            both.Wait(TestLimits.Hang);
        };

        await Laptop.Sync.SendAsync(first, Studio.Key, CancellationToken.None);
        await Laptop.Sync.SendAsync(second, Studio.Key, CancellationToken.None);

        await SyncedComputer.UntilAsync(() => Studio.HasProjects(2), () => "They did not arrive.");
        Assert.That(Studio.Drive.Services.Projects, Is.EquivalentTo(new[] { Studio.Drive.Get("projects/trip/trip.bep"), Studio.Drive.Get("projects/trip 2/trip.bep") }));
        Assert.That(Studio.Drive.Services.Projects.Select(SyncedFolder.ReadText), Is.EquivalentTo(new[] { "One", "Two" }));
    }

    // Both computers go on talking about all of them meanwhile.
    [AvaloniaTest]
    public async Task A_project_that_is_being_written_does_not_hold_up_the_others()
    {
        (string here, string there) = await ShareAsync();
        string first = await Laptop.CreateProjectAsync("game", SyncedFolder.CreateText("Two")), second = await Laptop.CreateProjectAsync("wedding", SyncedFolder.CreateText("Three"));
        using ManualResetEventSlim isWriting = new(), goesOn = new();
        int count = 0;
        Studio.Drive.Services.Preparing = () =>
        {
            if (Interlocked.Increment(ref count) > 1) return;

            isWriting.Set();
            goesOn.Wait(TestLimits.Hang * 3);
        };
        await Laptop.Sync.SendAsync(first, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => isWriting.IsSet, () => "Nobody writes it.");

        await Laptop.EditAsync(here, "Four");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(there) == "Four", () => "The change did not come.");
        await Laptop.Sync.SendAsync(second, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(2), () => "The other project has to wait.");

        goesOn.Set();
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(3), () => "The first project did not arrive.");
    }

    // Nobody knows of it, so that no version has it.
    [AvaloniaTest]
    public async Task A_file_that_the_user_has_put_into_the_folder_makes_room_and_stays()
    {
        (string here, string there) = await ShareAsync();
        string logo = Studio.Drive.WriteImage("projects/trip/resources/logo.png", SKColors.Blue);
        byte[] own = File.ReadAllBytes(logo);
        await Laptop.OpenAsync(here);
        string[] used =
        [
            Laptop.Drive.WriteImage("projects/trip/resources/logo.png", SKColors.Green), Laptop.Drive.WriteImage("projects/trip/resources/logo_1.png", SKColors.White),
        ];
        SyncedFolder.Edit(here, scene =>
        {
            foreach (string file in used) SyncedFolder.AddElement(scene, $"{Path.GetFileNameWithoutExtension(file)}.belm", SyncedFolder.CreateImage(file), 5);
        });

        Laptop.Close(here);

        await SyncedComputer.UntilAsync(() => used.All(file => IsThere(file)), () => "The logos did not arrive.");
        Assert.That(File.ReadAllBytes(Studio.Drive.Get("projects/trip/resources/logo_2.png")), Is.EqualTo(own));

        bool IsThere(string file)
        {
            string arrived = Studio.Drive.Get($"projects/trip/resources/{Path.GetFileName(file)}");
            return File.Exists(arrived) && SyncedFolder.ReadBytes(arrived).SequenceEqual(File.ReadAllBytes(file));
        }
    }

    // Something keeps the project from being read right after its files have got into their places.
    [AvaloniaTest]
    public async Task Files_are_there_also_when_the_project_cannot_be_read_with_them()
    {
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        Studio.Drive.Services.Reading = () =>
        {
            if (Studio.Drive.Services.Projects is [var project] && SyncedFolder.ReadImages(project).All(File.Exists)) throw new ProjectNotSyncableException(project, ProjectNotSyncableReason.Unreadable);
        };

        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);

        await SyncedComputer.UntilAsync(() => Studio.Drive.Services.Arrived.Count == 1, () => "The windows do not hear of the picture.");
        Assert.That(Studio.Sync.Projects.Single().Awaited, Is.Empty);
        Studio.Drive.Services.Reading = null;
        await Laptop.UntilAsync(here, SyncedState.Same);
    }

    // The laptop has a newer Beutl.
    [AvaloniaTest]
    public async Task A_project_that_the_other_Beutl_is_too_old_for_does_not_go_there()
    {
        (string here, string there) = await ShareAsync();
        await Laptop.OpenAsync(here);
        string needed = SyncedFolder.ReadJson(here)[FileFormat.MinAppVersionKey]!.GetValue<string>();
        File.WriteAllText(here, File.ReadAllText(here).Replace($"\"{FileFormat.MinAppVersionKey}\": \"{needed}\"", $"\"{FileFormat.MinAppVersionKey}\": \"99.0.0\"", StringComparison.Ordinal));
        Dictionary<string, string> before = SyncedFolder.ReadAll(there);

        Laptop.Close(here);

        await SyncedComputer.UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Unsent, ProblemThere: ProjectSyncProblem.Outdated }, () => $"The laptop hears {Laptop.GetStatus(here)}.");
        Assert.That(SyncedFolder.ReadAll(there), Is.EquivalentTo(before));
        Assert.That(Studio.GetStatus(there), Is.EqualTo(Studio.GetStatus(there)! with { State = SyncedState.New, Problem = ProjectSyncProblem.Outdated }));
    }

    // Beutl ended while it wrote.
    [AvaloniaTest]
    public async Task What_was_begun_is_written_again_after_a_restart()
    {
        (string here, string there) = await ShareAsync();
        await Studio.OpenAsync(there);
        await Laptop.EditAsync(here, "Two");
        await Studio.UntilAsync(there, SyncedState.New);
        await SyncedComputer.UntilAsync(() => Studio.Sync.Find(there)!.Partners.Values.Single().Arrived is not null, () => "The version did not come.");
        await Studio.StopAsync();
        string record = Directory.GetFiles(Studio.Drive.Get("home/projects"), "project.json", SearchOption.AllDirectories).Single();
        string text = File.ReadAllText(record);
        File.WriteAllText(record, text.Replace("{\n  \"id\"", $"{{\n  \"writing\": \"{Laptop.Key.Value}\",\n  \"id\"", StringComparison.Ordinal));
        Assert.That(File.ReadAllText(record), Is.Not.EqualTo(text));
        // One document was written, and the others were not.
        Studio.Drive.Write("projects/trip/Main/Main.scene", "{\"Broken\":true}");
        Studio.Drive.Services.Loaded.Clear();

        await Studio.StartAsync();

        await SyncedComputer.UntilAsync(() => Studio.Sync.Find(there)!.Writing is null, () => "Nobody has gone on with it.");
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("Two"));
        await Studio.UntilAsync(there, SyncedState.Same);
    }

    // Beutl ended right before it wrote the first document.
    [AvaloniaTest]
    public async Task A_project_that_was_about_to_be_written_is_there_after_a_restart()
    {
        string here = await Laptop.CreateProjectAsync("trip", SyncedFolder.CreateText("One")), there = Studio.Drive.Get("projects/trip/trip.bep");
        Studio.Drive.Services.Preparing = () => throw new IOException("Not now.");
        Task paused = Studio.PauseAsync();
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await paused;
        await Studio.StopAsync();
        string record = Directory.GetFiles(Studio.Drive.Get("home/projects"), "project.json", SearchOption.AllDirectories).Single();
        JsonNode project = JsonNode.Parse(File.ReadAllText(record))!;
        project["file"] = there;
        project["writing"] = Laptop.Key.Value;
        File.WriteAllText(record, project.ToJsonString());

        int tried = 0;
        Studio.Drive.Services.Preparing = () =>
        {
            Interlocked.Increment(ref tried);
            throw new IOException("Not now either.");
        };

        await Studio.StartAsync();
        Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        await SyncedComputer.UntilAsync(() => Volatile.Read(ref tried) > 1, () => "Nobody tries it again.");
        Studio.Drive.Services.Preparing = null;

        await SyncedComputer.UntilAsync(() => Studio.Drive.Services.Projects.Contains(there), () => "Nobody has gone on with it.");
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));
        await Studio.UntilAsync(there, SyncedState.Same);
    }

    // It is opened then, so nothing of it stays when the user does not want to wait for it.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_copy_that_is_cancelled_goes_from_both_computers(bool isWriting)
    {
        string there = await Studio.CreateProjectAsync("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Studio.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        using ManualResetEventSlim isHeld = new(), goesOn = new();
        Action hold = () =>
        {
            isHeld.Set();
            goesOn.Wait(TestLimits.Hang);
        };
        if (isWriting) Laptop.Drive.Services.Preparing = hold;
        else Studio.Hold = method => method == RemoteComputerProjectMethods.Get ? Task.Run(hold) : Task.CompletedTask;
        using var cancel = new CancellationTokenSource();
        Task<string> copying = Laptop.Sync.CopyHereAsync(Studio.Key, ProjectReader.ReadId(there)!.Value.ToString(), cancel.Token);
        await SyncedComputer.UntilAsync(() => isHeld.IsSet, () => "Nobody copies it.");

        await cancel.CancelAsync();

        await Assert.CatchAsync<OperationCanceledException>(() => copying);
        goesOn.Set();
        await SyncedComputer.UntilAsync(() => Laptop.Sync.Projects.Count == 0 && Studio.Sync.Projects.Single().Partners.Count == 0, () => "They go on.");
        await SyncedComputer.UntilAsync(() => Laptop.HasProjects(0), () => "It is still in the list.");
        Assert.That(Path.GetDirectoryName(Laptop.Drive.Get("projects/trip/trip.bep")), Does.Not.Exist);
    }

    [AvaloniaTest]
    public async Task The_user_hears_why_what_is_new_cannot_come()
    {
        (string here, string there) = await ShareAsync();
        await Laptop.OpenAsync(here);
        Studio.Hold = method => method == RemoteComputerProjectMethods.Get ? throw new RemoteRpcException(RemoteErrorCodes.ProjectUnreadable, "Not now.") : Task.CompletedTask;
        await Studio.EditAsync(there, "Two");
        await Laptop.UntilAsync(here, SyncedState.New);
        Guid project = Laptop.Sync.Find(here)!.Id;

        await Assert.CatchAsync<RemoteRpcException>(() => Laptop.Sync.SynchronizeAsync(project, Studio.Key, CancellationToken.None));

        Studio.Hold = null;
        Assert.That(await Laptop.Sync.SynchronizeAsync(project, Studio.Key, CancellationToken.None), Is.True);
        Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Two"));
    }

    // A window asks for each project that it opens. On Linux, a folder that cannot be listed does not tell how a file in it is spelled.
    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public async Task A_project_is_found_by_a_link_to_its_folder_and_below_a_folder_that_cannot_be_listed()
    {
        (string here, _) = await ShareAsync();
        if (OperatingSystem.IsWindows()) return;

        string folder = Path.GetDirectoryName(here)!;
        string link = Path.Combine(Path.GetDirectoryName(folder)!, "link");
        Directory.CreateSymbolicLink(link, folder);
        string other = Laptop.Drive.Get("elsewhere/trip.bep");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "{}");
        Guid id = Laptop.Sync.Projects.Single().Id;

        Assert.That(Laptop.Sync.Find(Path.Combine(link, "trip.bep"))?.Id, Is.EqualTo(id));
        Assert.That(Laptop.Sync.Find(other), Is.Null);

        UnixFileMode mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserExecute);
        try
        {
            Assert.That(Laptop.Sync.Find(other), Is.Null);
            Assert.That(Laptop.Sync.Find(here)?.Id, Is.EqualTo(id));
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    // They go on to the new place.
    [AvaloniaTest]
    public async Task A_project_that_is_moved_while_its_files_are_coming_leaves_nothing_behind()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        string here = await Laptop.CreateProjectAsync(
            "trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedComputer.UntilAsync(() => Studio.HasProjects(1) && Volatile.Read(ref asked) > 1, () => "Nobody asks for the files.");
        string there = Studio.Drive.Services.Projects[0], moved = Studio.Drive.Get("projects/holiday/holiday.bep");
        using (await Studio.Sync.HoldFilesAsync(there))
        {
            Directory.Move(Path.GetDirectoryName(there)!, Path.GetDirectoryName(moved)!);
            File.Move(Studio.Drive.Get("projects/holiday/trip.bep"), moved);
            Studio.Sync.OnMoved(there, moved);
        }

        held.SetResult();

        await Studio.UntilAsync(moved, SyncedState.Same);
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadImages(moved).All(File.Exists), () => "The picture did not come.");
        Assert.That(Path.GetDirectoryName(there), Does.Not.Exist);
    }

    [AvaloniaTest]
    public async Task While_the_files_of_a_project_are_held_nobody_reads_them()
    {
        (string here, _) = await ShareAsync();
        Task looking;
        using (await Laptop.Sync.HoldFilesAsync(here))
        {
            looking = Laptop.Sync.LookAsync(here);
            await Task.WhenAny(looking, Task.Delay(200));
            Assert.That(looking.IsCompleted, Is.False);
        }

        await looking.WaitAsync(TestLimits.Hang);
        Assert.That(await Laptop.Sync.HoldFilesAsync(Laptop.Drive.Get("projects/other/other.bep")), Is.Null);
    }

    [AvaloniaTest]
    public async Task A_project_that_was_moved_goes_on()
    {
        (string here, string there) = await ShareAsync();
        string moved = Studio.Drive.Get("projects/holiday/holiday.bep");
        Directory.Move(Path.GetDirectoryName(there)!, Path.GetDirectoryName(moved)!);
        File.Move(Studio.Drive.Get("projects/holiday/trip.bep"), moved);

        Studio.Sync.OnMoved(there, moved);

        await Studio.UntilAsync(moved, SyncedState.Same);
        await Studio.EditAsync(moved, "Two");
        await SyncedComputer.UntilAsync(() => SyncedFolder.ReadText(here) == "Two", () => "The change did not come.");
        Assert.That(SyncedFolder.ReadImages(here), Is.EqualTo(new[] { Laptop.Drive.Get("pictures/photo.png") }));
    }
}
