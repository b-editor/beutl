using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.ProjectSync;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using SkiaSharp;

namespace Beutl.HeadlessUITests.ProjectSync;

// What the window shows of the projects on another computer, and what the user can do with them there.
[TestFixture, NonParallelizable]
public sealed class ProjectSyncWindowTests
{
    private const string StudioName = "Studio PC";
    private static readonly string s_same = string.Format(SyncStrings.Same, StudioName);
    private static readonly string s_unsent = string.Format(SyncStrings.Unsent, StudioName);
    private SyncedWindow _window = null!;

    private SyncedComputer Laptop => _window.Laptop;

    private SyncedComputer Studio => _window.Studio;

    private static Scene ShownScene => (Scene)TestShell.Project.CurrentProject.Value!.Items[0];

    // Null while the project is being opened again.
    private static string? ShownText
        => TestShell.Project.CurrentProject.Value?.Items.FirstOrDefault() is Scene { Children.Count: > 0 } scene ? SyncedFolder.GetText(scene).Text.Value : null;

    private static EditViewModel ShownEditor => (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

    [TearDown]
    public async Task TearDown()
    {
        if (_window is not null) await _window.DisposeAsync();
        _window = null!;
    }

    private static RemoteProject Listed(string name, string? id = null, DateTimeOffset? at = null)
        => new(id ?? $"id-{name}", name, $"/Users/user/Videos/{name}/{name}.bep", false, 0, 0, RemoteAgentState.Idle, false, at ?? DateTime.Today.AddHours(-1));

    // Says what there was instead when the time is up.
    private static async Task UntilAsync(Func<bool> condition, Func<string> describe)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(condition, TestLimits.Hang, "It did not happen.");
        }
        catch (Exception ex)
        {
            Assert.Fail($"{describe()}\n{ex}");
        }
    }

    private static Task UntilRowsAsync(params string[] rows) => UntilAsync(
        () => SyncedWindow.ReadRows().SequenceEqual(rows), () => $"The rows are: {string.Join(" / ", SyncedWindow.ReadRows())}");

    // What is told in the window, with the texts of its buttons.
    private FAInfoBar[] Told => [.. _window.Window.GetVisualDescendants().OfType<MainView>().Single().NotificationPanel.Children.OfType<FAInfoBar>()];

    private Task<FAInfoBar> UntilToldAsync(string title) => UntilToldAsync(title, _ => true);

    private async Task<FAInfoBar> UntilToldAsync(string title, Func<FAInfoBar, bool> condition)
    {
        await UntilAsync(() => Told.Any(bar => bar.Title == title && condition(bar)), () => $"The user hears: {string.Join(" / ", Told.Select(bar => bar.Title))}");
        return Told.Single(bar => bar.Title == title && condition(bar));
    }

    private static string[] GetButtons(FAInfoBar bar) => [.. ((WrapPanel)bar.ActionButton!).Children.OfType<Button>().Select(button => (string)button.Content!)];

    private static void Press(FAInfoBar bar, string text)
        => ((WrapPanel)bar.ActionButton!).Children.OfType<Button>().Single(button => Equals(button.Content, text)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string[] ReadMenu(FAMenuFlyout menu) => [.. menu.Items.OfType<FAMenuFlyoutItemBase>().Where(item => item.IsVisible).Select(item => item switch
    {
        FAToggleMenuFlyoutItem toggle => $"{toggle.Text} {(toggle.IsChecked ? "on" : "off")}",
        FAMenuFlyoutItem single => single.Text,
        _ => "-",
    })];

    private static void Choose(FAMenuFlyout menu, string text)
    {
        FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        HeadlessTestHelpers.Render();
    }

    private static async Task OpenAsync(string file)
    {
        await TestShell.Project.OpenProject(file);
        TestShell.Editor.ActivateTabItem(ShownScene);
        HeadlessTestHelpers.Render();
    }

    private static async Task SetTextAsync(string text)
    {
        SyncedFolder.GetText(ShownScene).Text.Value = text;
        ShownEditor.HistoryManager.Commit();
        await TestShell.WaitForAutoSavesAsync(ShownEditor);
    }

    // A project that both computers have. It is open here when isOpen is set.
    private async Task<(string Here, string There)> ShareAsync(bool isOpen = true)
    {
        string here = _window.CreateProject("trip", SyncedFolder.CreateText("One"));
        if (isOpen) await OpenAsync(here);
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await SyncedWindow.UntilAsync(() => Studio.HasProjects(1), "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0];
        await SyncedWindow.UntilAsync(() => Laptop.GetStatus(here)?.State == SyncedState.Same, "The two are not the same.");
        return (here, there);
    }

    [AvaloniaTest]
    public async Task Without_projects_on_another_computer_the_list_has_no_headings()
    {
        _window = await SyncedWindow.OpenAsync(isShown: false);
        _window.CreateProject("trip");

        await UntilRowsAsync("trip");
        Assert.That(SyncedWindow.List.Rows, Is.EqualTo(SyncedWindow.List.Items));

        Studio.Listed.Add((Listed("game"), []));
        Studio.Tell();
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} *", "game");

        // The cloud comes before the other computers, which can be away.
        SyncedWindow.List.Feed.ShowHostedRepositories(
            [new(Guid.NewGuid().ToString("D"), "backup", "https://example.invalid/backup", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)],
            new Dictionary<string, Guid>(StringComparer.Ordinal));
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {Strings.HostedGit_CloudProject}", "backup", $"# {StudioName} *", "game");
        SyncedWindow.List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));

        Studio.Listed.Clear();
        Studio.Tell("id-game");
        await UntilRowsAsync("trip");
    }

    [AvaloniaTest]
    public async Task The_list_says_which_computer_has_a_project_and_whether_it_is_there()
    {
        _window = await SyncedWindow.OpenAsync();
        Laptop.LastConnectedAt = DateTime.Today.AddDays(-1).AddHours(21).AddMinutes(40);
        // The start screen would be there otherwise.
        await OpenAsync(_window.CreateProject("trip", SyncedFolder.CreateText("One")));
        Studio.Listed.AddRange([(Listed("game"), []), (Listed("missing") with { IsMissing = true }, []), (Listed("PV"), [])]);
        Studio.Tell();
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} *", "game", "PV");

        // A project that has another name now is another row, and the others stay.
        RecentProjectItem kept = SyncedWindow.GetItem("PV", isElsewhere: true);
        Studio.Listed[0] = (Listed("gameplay", "id-game"), []);
        Studio.Tell();
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} *", "gameplay", "PV");
        Assert.That(SyncedWindow.GetItem("PV", isElsewhere: true), Is.SameAs(kept));

        await Studio.StopAsync();
        string away = string.Format(SettingsStrings.OtherComputers_LastConnected, ExportFormat.Moment(Laptop.LastConnectedAt.Value));
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} ({away})", "gameplay", "PV");
        Assert.That(kept.IsAway.Value, Is.True);
        Assert.That(await _window.OpenMenuAsync(kept), Is.Null, "Nothing can be done with it.");
    }

    [AvaloniaTest]
    public async Task A_picture_that_could_not_be_had_comes_when_the_computer_is_back_and_goes_when_there_is_none_any_more()
    {
        _window = await SyncedWindow.OpenAsync();
        await OpenAsync(_window.CreateProject("trip", SyncedFolder.CreateText("One")));
        byte[] picture = File.ReadAllBytes(Studio.Drive.WriteImage("picture.png", SKColors.Red));
        int asked = 0;
        Studio.Hold = method => method == RemoteProjectMethods.Thumbnail && Interlocked.Increment(ref asked) == 1
            ? throw new RemoteRpcException(RemoteErrorCodes.InternalError, "Not now.") : Task.CompletedTask;
        Studio.Listed.Add((Listed("game") with { ThumbnailVersion = "1" }, picture));
        Studio.Tell();
        await UntilAsync(() => Studio.Answered.Contains(RemoteProjectMethods.Thumbnail) || asked > 0, () => "Nobody asks for the picture.");
        RecentProjectItem item = SyncedWindow.GetItem("game", isElsewhere: true);
        await UntilAsync(() => item.HasNoThumbnail.Value, () => "The row waits for the picture.");

        await Studio.StopAsync();
        await UntilAsync(() => item.IsAway.Value, () => "The computer is still there.");
        await Studio.StartAsync();

        await UntilAsync(() => item.Thumbnail.Value is not null, () => "The picture did not come.");
        Studio.Listed[0] = (Listed("game"), []);
        Studio.Tell();
        await UntilAsync(() => item.Thumbnail.Value is null && item.HasNoThumbnail.Value, () => "The picture is still there.");
        Assert.That(SyncedWindow.GetItem("game", isElsewhere: true), Is.SameAs(item));
    }

    // A heading is no project, whichever way one goes through the list.
    [AvaloniaTest]
    public async Task The_arrow_keys_go_over_the_headings()
    {
        _window = await SyncedWindow.OpenAsync();
        string trip = _window.CreateProject("trip", SyncedFolder.CreateText("One"));
        Studio.Listed.Add((Listed("game"), []));
        Studio.Tell();
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} *", "game");
        await OpenAsync(trip);
        HeadlessTestHelpers.Render(3);

        var row = (ListBoxItem)_window.ListBox.ContainerFromItem(SyncedWindow.GetItem("trip"))!;
        row.Focus(NavigationMethod.Directional);
        _window.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        Assert.That(Focused, Is.EqualTo("game"));
        _window.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        Assert.That(Focused, Is.EqualTo("trip"));
        _window.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        Assert.That(Focused, Is.EqualTo("trip"), "There is only a heading above it.");
    }

    private string? Focused => ((_window.Window.FocusManager!.GetFocusedElement() as ListBoxItem)?.DataContext as RecentProjectItem)?.Name;

    [AvaloniaTest]
    public async Task A_project_is_sent_from_its_menu_and_stays_the_same_until_the_user_ends_it()
    {
        _window = await SyncedWindow.OpenAsync();
        string photo = Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red);
        string trip = _window.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(photo));
        await OpenAsync(trip);
        RecentProjectItem item = SyncedWindow.GetItem("trip");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        string? textSent = null;
        Studio.Hold = method =>
        {
            if (method == RemoteComputerProjectMethods.Send) textSent = SyncedFolder.ReadText(trip);
            return Task.CompletedTask;
        };

        FAMenuFlyout menu = (await _window.OpenMenuAsync(item))!;
        Assert.That(ReadMenu(menu), Does.Contain(string.Format(SyncStrings.SendTo, StudioName)));
        // The window has not saved this yet.
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
        SyncedFolder.GetText(ShownScene).Text.Value = "Two";
        ShownEditor.HistoryManager.Commit();
        EditViewModel.IsAutoSaveSuppressedForTesting = false;
        Choose(menu, string.Format(SyncStrings.SendTo, StudioName));

        // The picture is not in the folder of the project, and goes along.
        FAInfoBar sending = await UntilToldAsync(string.Format(SyncStrings.Sending, StudioName));
        Assert.That(sending.Message, Is.EqualTo(string.Format(SyncStrings.Sending_Elsewhere, 1, ExportFormat.Size(new FileInfo(photo).Length).Replace(' ', '\u00A0'))));
        Assert.That(GetButtons(sending), Is.EqualTo(new[] { Strings.Cancel }));
        Assert.That(textSent, Is.EqualTo("Two"));
        await SyncedWindow.UntilAsync(() => item.Sync.Value?.Progress is 0, "The row does not say how far it is.");
        held.SetResult();
        FAInfoBar sent = await UntilToldAsync(string.Format(SyncStrings.Sent, StudioName));
        Assert.That(Told, Is.EqualTo(new[] { sent }));
        await SyncedWindow.UntilAsync(() => item.Sync.Value?.Text == s_same, "The row does not say that the two are the same.");
        Assert.That(SyncedFolder.ReadText(Studio.Drive.Services.Projects.Single()), Is.EqualTo("Two"));

        await SetTextAsync("Three");
        await SyncedWindow.UntilAsync(() => item.Sync.Value?.Text == s_unsent, "The row does not say that something is to be sent.");
        Assert.That(item.Sync.Value!.Detail, Is.EqualTo(SyncStrings.Unsent_Tip));
        menu = (await _window.OpenMenuAsync(item))!;
        Assert.That(ReadMenu(menu), Is.SupersetOf(new[] { string.Format(SyncStrings.SynchronizeNow, StudioName), $"{SyncStrings.Automatic} on", SyncStrings.Leave }));
        Assert.That(ReadMenu(menu), Does.Not.Contain(string.Format(SyncStrings.SendTo, StudioName)));
        Choose(menu, string.Format(SyncStrings.SynchronizeNow, StudioName));
        await SyncedWindow.UntilAsync(() => SyncedFolder.ReadText(Studio.Drive.Services.Projects.Single()) == "Three", "The change did not arrive.");
        await SyncedWindow.UntilAsync(() => item.Sync.Value?.Text == s_same, "The row does not say that the two are the same.");

        menu = (await _window.OpenMenuAsync(item))!;
        Choose(menu, SyncStrings.Leave);
        await SyncedWindow.UntilAsync(() => item.Sync.Value is null, "The row still says something about the other computer.");
        Assert.That(ReadMenu((await _window.OpenMenuAsync(item))!), Does.Contain(string.Format(SyncStrings.SendTo, StudioName)));
    }

    [AvaloniaTest]
    public async Task A_project_that_cannot_be_saved_is_not_sent()
    {
        _window = await SyncedWindow.OpenAsync();
        string trip = _window.CreateProject("trip", SyncedFolder.CreateText("One"));
        await OpenAsync(trip);
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
        try
        {
            SyncedFolder.GetText(ShownScene).Text.Value = "Two";
            ShownEditor.HistoryManager.Commit();
            using (StorageWriteTransaction.InjectFaultsForTesting((step, _) =>
                   {
                       if (step == StorageWriteStep.Replace) throw new IOException("The drive is gone.");
                   }))
                await SyncedWindow.Commands.SendAsync(trip, Studio.Key);

            await UntilAsync(() => Told.Any(bar => bar.Message == MessageStrings.FileSaveException), () => $"The user hears: {string.Join(" / ", Told.Select(bar => bar.Title))}");
            Assert.That(Laptop.Sync.Projects, Is.Empty);
            await SyncedWindow.Commands.SendAsync(trip, Studio.Key);
            await SyncedWindow.UntilAsync(() => Studio.HasProjects(1), "The project did not arrive.");
            Assert.That(SyncedFolder.ReadText(Studio.Drive.Services.Projects[0]), Is.EqualTo("Two"));
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = false;
        }
    }

    [AvaloniaTest]
    public async Task A_project_has_not_been_sent_while_the_other_computer_is_away_with_a_part_of_it()
    {
        _window = await SyncedWindow.OpenAsync();
        string trip = _window.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        await SyncedWindow.Commands.SendAsync(trip, Studio.Key);
        await SyncedWindow.UntilAsync(() => Laptop.GetStatus(trip) is { State: SyncedState.Sending, Version.Length: > 0 }, "The project did not arrive.");

        await Studio.StopAsync();
        await SyncedWindow.UntilAsync(() => SyncedWindow.GetItem("trip").Sync.Value?.Text == string.Format(SyncStrings.Offline, StudioName), "The row does not say that the computer is away.");
        Assert.That(Told.Select(bar => bar.Title), Is.EqualTo(new[] { string.Format(SyncStrings.Sending, StudioName) }));
        held.SetResult();
        await Studio.StartAsync();

        await UntilToldAsync(string.Format(SyncStrings.Sent, StudioName));
    }

    [AvaloniaTest]
    public async Task Sending_can_be_cancelled_while_the_files_are_on_their_way()
    {
        _window = await SyncedWindow.OpenAsync();
        string trip = _window.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        await SyncedWindow.Commands.SendAsync(trip, Studio.Key);
        await SyncedWindow.UntilAsync(() => Studio.HasProjects(1), "The project did not arrive.");

        Press(await UntilToldAsync(string.Format(SyncStrings.Sending, StudioName)), Strings.Cancel);

        await SyncedWindow.UntilAsync(() => SyncedWindow.GetItem("trip").Sync.Value is null, "The row still says something about the other computer.");
        held.SetResult();
        await SyncedWindow.UntilAsync(() => Studio.HasProjects(0), "A part of the project stays there.");
        Assert.That(Told.Select(bar => bar.Title), Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_user_hears_why_a_project_does_not_arrive_and_can_try_again()
    {
        _window = await SyncedWindow.OpenAsync();
        Studio.Drive.Services.FreeSpace = 10;
        Studio.Sync.GetPause = _ => TimeSpan.FromMilliseconds(50);
        string trip = _window.CreateProject("trip", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/photo.png", SKColors.Red)));

        await SyncedWindow.Commands.SendAsync(trip, Studio.Key);

        FAInfoBar problem = await UntilToldAsync(string.Format(SyncStrings.CannotSend, StudioName));
        Assert.That(problem.Message, Is.EqualTo(string.Format(ExportStrings.Computer_NoSpace, StudioName)));
        Assert.That(SyncedWindow.GetItem("trip").Sync.Value, Is.EqualTo(
            new ProjectSyncLine(string.Format(SyncStrings.Unsent, StudioName), Icon.Warning, IsCaution: true, Detail: problem.Message, Computer: StudioName)));
        Assert.That(Told, Is.EqualTo(new[] { problem }), "It takes the place of the notice that it is being sent.");
        int refreshed = 0;
        ProjectSyncOverview overview = SyncedWindow.Commands.Overview;
        overview.Changed += () => refreshed++;
        overview.Refresh();
        await SyncedWindow.UntilAsync(() => refreshed > 0, "The window does not look again.");
        Assert.That(Told, Is.EqualTo(new[] { problem }), "It is told once.");
        await Studio.PauseAsync();
        Studio.Drive.Services.FreeSpace = null;
        Press(problem, ExportStrings.Retry);
        await UntilToldAsync(string.Format(SyncStrings.Sent, StudioName));
    }

    [AvaloniaTest]
    public async Task A_project_that_cannot_be_on_another_computer_says_so()
    {
        _window = await SyncedWindow.OpenAsync();
        string trip = _window.CreateProject("trip", SyncedFolder.CreateText("One"));
        File.WriteAllText(Laptop.Drive.Get("projects/trip/Main/0.belm"), "<<<<<<< HEAD");

        await SyncedWindow.Commands.SendAsync(trip, Studio.Key);

        FAInfoBar problem = await UntilToldAsync(string.Format(SyncStrings.CannotSend, StudioName));
        Assert.That(problem.Message, Is.EqualTo(string.Format(SyncStrings.File_Unreadable, "0.belm")));
        Assert.That(SyncedWindow.GetItem("trip").Sync.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_project_of_another_computer_is_copied_here_and_opens()
    {
        _window = await SyncedWindow.OpenAsync();
        _window.CreateProject("trip", SyncedFolder.CreateText("One"));
        string game = await Studio.CreateProjectAsync("game", SyncedFolder.CreateText("Game"));
        Studio.Listed.Add((Listed("game", ProjectReader.ReadId(game).ToString()), []));
        Studio.Tell();
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} *", "game");
        // While the other computer reads its files.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Hold = method => method == RemoteComputerProjectMethods.Join ? held.Task : Task.CompletedTask;
        await OpenAsync(Laptop.Drive.Get("projects/trip/trip.bep"));

        FAMenuFlyout menu = (await _window.OpenMenuAsync(SyncedWindow.GetItem("game", isElsewhere: true)))!;
        Assert.That(ReadMenu(menu), Is.EqualTo(new[] { Strings.Open, SyncStrings.CopyHere }));
        Choose(menu, SyncStrings.CopyHere);
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} *", $"game: {ExportStrings.Preparing}");
        held.SetResult();

        await SyncedWindow.UntilAsync(() => TestShell.Project.CurrentProject.Value?.Uri?.LocalPath == Laptop.Drive.Get("projects/game/game.bep"), "The project did not open.");
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", $"game: {s_same}", "trip", $"# {StudioName} *", "game");
        // It is here now, so nothing is copied.
        await OpenAsync(Laptop.Drive.Get("projects/trip/trip.bep"));
        menu = (await _window.OpenMenuAsync(SyncedWindow.GetItem("game", isElsewhere: true)))!;
        Assert.That(ReadMenu(menu), Is.EqualTo(new[] { Strings.Open, SyncStrings.EditHere }));
        Choose(menu, SyncStrings.EditHere);
        await SyncedWindow.UntilAsync(() => TestShell.Project.CurrentProject.Value?.Uri?.LocalPath == Laptop.Drive.Get("projects/game/game.bep"), "The copy did not open.");
        await SyncedWindow.UntilAsync(() => SyncedWindow.List.SelectedItem.Value == SyncedWindow.GetItem("game"), "The copy is what is shown.");
    }

    // How the project is can be read, however long the name of the computer is.
    [AvaloniaTest]
    public void The_name_of_a_computer_gives_way_to_what_is_said_about_it()
    {
        var line = new ProjectSyncLine("Not sent to Editing-Room-On-The-Second-Floor yet", Detail: "Tip", Computer: "Editing-Room-On-The-Second-Floor");
        var view = new ProjectSyncLineView { DataContext = line, Width = 160 };
        var window = new Window { Content = view, Width = 600, Height = 100 };
        window.Show();
        HeadlessTestHelpers.Render();

        TextBlock[] parts = [.. view.GetVisualDescendants().OfType<TextBlock>()];
        Assert.That(string.Concat(parts.Select(part => part.Text)), Is.EqualTo(line.Text));
        Assert.That(parts.Select(IsCut), Is.EqualTo(new[] { false, true, false }));
        Assert.That(parts[^1].TranslatePoint(new Point(parts[^1].Bounds.Width, 0), view)!.Value.X, Is.LessThanOrEqualTo(160));
        Assert.That(ToolTip.GetTip(view), Is.EqualTo($"{line.Text}\nTip"));
        double[] widths = [.. parts.Select(part => part.Bounds.Width)];
        view.Width = 500;
        HeadlessTestHelpers.Render();
        Assert.That(parts.Select(IsCut), Is.All.False);
        Assert.That((widths[0], widths[2]), Is.EqualTo((parts[0].Bounds.Width, parts[2].Bounds.Width)));
        Assert.That(ToolTip.GetTip(view), Is.EqualTo("Tip"));
        window.Close();
    }

    [AvaloniaTest]
    public void The_heading_of_a_computer_with_a_long_name_still_says_that_it_is_there()
    {
        var view = new ProjectListHeadingView
        {
            DataContext = new ProjectListHeading(null, "Editing-Room-On-The-Second-Floor-Of-The-House", IsOnline: true, Detail: null),
            Width = 200,
        };
        var window = new Window { Content = view, Width = 600, Height = 100 };
        window.Show();
        HeadlessTestHelpers.Render();

        Ellipse dot = view.GetVisualDescendants().OfType<Ellipse>().Single();
        Assert.That(dot.TranslatePoint(new Point(dot.Bounds.Width, 0), view)!.Value.X, Is.LessThanOrEqualTo(200));
        Assert.That(IsCut(view.GetVisualDescendants().OfType<TextBlock>().First()), Is.True);
        window.Close();
    }

    private static bool IsCut(TextBlock text) => text.TextLayout.TextLines.Any(line => line.HasCollapsed);

    // Nobody wants to wait for a large project, or to fill the drive, by a click on it.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_click_on_a_project_of_another_computer_copies_nothing(bool isStartScreen)
    {
        _window = await SyncedWindow.OpenAsync();
        string trip = _window.CreateProject("trip", SyncedFolder.CreateText("One"));
        string game = await Studio.CreateProjectAsync("game", SyncedFolder.CreateText("Game"));
        Studio.Listed.Add((Listed("game", ProjectReader.ReadId(game).ToString()), []));
        Studio.Tell();
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} *", "game");
        if (!isStartScreen) await OpenAsync(trip);
        ListBox list = isStartScreen
            ? _window.Window.GetVisualDescendants().OfType<EditorHostFallback>().Single().FindControl<ListBox>("recentList")!
            : _window.ListBox;
        await SyncedWindow.UntilAsync(() => list.GetRealizedContainers().OfType<ListBoxItem>().Any(IsGame), "The list does not show the project.");
        HeadlessTestHelpers.Render(5);
        ListBoxItem row = list.GetRealizedContainers().OfType<ListBoxItem>().Single(IsGame);

        var menu = (FAMenuFlyout)row.ContextFlyout!;
        HeadlessTestHelpers.Click(row, move: true);
        HeadlessTestHelpers.Render();

        await SyncedWindow.UntilAsync(() => TestShell.MainViewModel.OtherProject.Value is not null, "It does not open.");
        Assert.That(menu.IsOpen, Is.False);
        Assert.That(Studio.Answered, Does.Not.Contain(RemoteComputerProjectMethods.Join));
        Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);

        static bool IsGame(ListBoxItem row) => row.DataContext is RecentProjectItem { Name: "game", Computer: not null };
    }

    // The tiles of a computer begin in a line of their own.
    [AvaloniaTest]
    public async Task A_heading_of_the_start_screen_has_a_line_of_its_own()
    {
        _window = await SyncedWindow.OpenAsync();
        TestShell.Configuration.ViewConfig.RecentProjectsLayout.Value = RecentProjectsLayout.Grid;
        for (int i = 0; i < 3; i++) _window.CreateProject($"p{i}");
        Studio.Listed.AddRange([(Listed("a"), []), (Listed("b"), [])]);
        Studio.Tell();
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "p2", "p1", "p0", $"# {StudioName} *", "a", "b");
        HeadlessTestHelpers.Render(5);

        Control[] rows = [.. _window.Window.GetVisualDescendants().OfType<EditorHostFallback>().Single().FindControl<ListBox>("recentList")!.GetRealizedContainers()];
        double[] tops = [.. rows.Select(row => row.Bounds.Top)];
        Assert.That(tops[1..4], Is.All.EqualTo(rows[0].Bounds.Bottom));
        Assert.That(rows[4].Bounds.Top, Is.EqualTo(rows[1..4].Max(row => row.Bounds.Bottom)));
        Assert.That(tops[5..], Is.All.EqualTo(rows[4].Bounds.Bottom));
        Assert.That(rows[5].Bounds.Left, Is.EqualTo(rows[1].Bounds.Left));
        Assert.That(rows[0].IsEnabled, Is.False);
    }

    [AvaloniaTest]
    public async Task What_the_other_computer_has_changed_can_be_taken_back_after_the_project_has_opened()
    {
        _window = await SyncedWindow.OpenAsync();
        (string here, string there) = await ShareAsync(isOpen: false);
        await Studio.EditAsync(there, "Two");
        await SyncedWindow.UntilAsync(() => SyncedFolder.ReadText(here) == "Two", "The change did not come.");

        await OpenAsync(here);

        FAInfoBar taken = await UntilToldAsync(string.Format(SyncStrings.TakenIn, StudioName));
        Assert.That(ShownText, Is.EqualTo("Two"));
        Press(taken, Strings.Undo);
        await SyncedWindow.UntilAsync(() => ShownText == "One", "It is not taken back.");
        await SyncedWindow.UntilAsync(() => SyncedFolder.ReadText(there) == "One", "The other computer did not hear of it.");
        Assert.That(Told.Count(bar => bar.Title == string.Format(SyncStrings.TakenIn, StudioName)), Is.Zero, "The user has done that here.");
    }

    [AvaloniaTest]
    public async Task What_changes_while_the_project_is_open_waits_for_the_user()
    {
        _window = await SyncedWindow.OpenAsync();
        (_, string there) = await ShareAsync();
        await SyncedWindow.UntilAsync(() => Studio.GetStatus(there)?.IsOpenThere == true, "The studio does not hear that it was open here all the time.");
        await Studio.EditAsync(there, "Two");

        FAInfoBar news = await UntilToldAsync(string.Format(SyncStrings.New_Title, StudioName));
        Assert.That(GetButtons(news), Is.EqualTo(new[] { SyncStrings.TakeIn, SyncStrings.NotNow }));
        Press(news, SyncStrings.NotNow);
        Assert.That(ShownText, Is.EqualTo("One"));
        await SyncedWindow.UntilAsync(() => SyncedWindow.GetItem("trip").Sync.Value?.Text == string.Format(SyncStrings.New, StudioName), "The row does not say it.");
        // Only something new is told again.
        await Studio.EditAsync(there, "Three");
        news = await UntilToldAsync(string.Format(SyncStrings.New_Title, StudioName));
        Press(news, SyncStrings.TakeIn);

        await SyncedWindow.UntilAsync(() => ShownText == "Three", "The change was not taken in.");
        await SyncedWindow.UntilAsync(() => SyncedWindow.GetItem("trip").Sync.Value?.Text == s_same, "The row does not say it.");
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task When_both_have_changed_the_project_the_user_chooses_a_version(bool isOther)
    {
        _window = await SyncedWindow.OpenAsync();
        (string here, string there) = await ShareAsync();
        await Studio.OpenAsync(there);
        await SetTextAsync("Laptop");
        SyncedFolder.SetText(there, "Studio");
        Studio.Close(there);

        FAInfoBar both = await UntilToldAsync(SyncStrings.Both_Title);
        Assert.That(both.Message, Does.EndWith(SyncStrings.Both_Project));
        Assert.That(GetButtons(both), Is.EqualTo(new[] { string.Format(SyncStrings.UseOther, StudioName), SyncStrings.UseThis }));
        await SyncedWindow.UntilAsync(() => SyncedWindow.GetItem("trip").Sync.Value is { IsCaution: true, Text: var text } && text == SyncStrings.Both, "The row does not say it.");
        Press(both, isOther ? string.Format(SyncStrings.UseOther, StudioName) : SyncStrings.UseThis);

        string chosen = isOther ? "Studio" : "Laptop";
        await SyncedWindow.UntilAsync(() => ShownText == chosen && SyncedFolder.ReadText(there) == chosen, "The two are not the same.");
        await SyncedWindow.UntilAsync(() => SyncedWindow.GetItem("trip").Sync.Value?.Text == s_same, "The row does not say it.");
        Assert.That(Told.Where(bar => bar.Title == SyncStrings.Both_Title), Is.Empty);
        // The other version is a project of its own on the computer that had it.
        if (isOther) Assert.That(TestShell.Configuration.ViewConfig.RecentProjects.Count(file => file != here), Is.EqualTo(1));
        else await SyncedWindow.UntilAsync(() => Studio.HasProjects(2), "The version of the other computer is gone.");
    }

    // With a history, the version that was not chosen is in there, and no project of its own.
    [AvaloniaTest]
    public async Task The_history_has_the_versions_of_both_computers()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(autoCommitOnSave: false, autoCommitOnClose: true, useLfsWhenAvailable: false);
        _window = await SyncedWindow.OpenAsync();
        Studio.Drive.Services.HasGit = true;
        Studio.Drive.Services.Name = StudioName;
        string here = _window.CreateProject("trip", SyncedFolder.CreateText("One"));
        await OpenAsync(here);
        Assert.That(await GitTestSupport.InitializeCurrentProjectAsync(TestShell.Project.CurrentProject.Value!, _ => Task.FromResult<GitIdentity?>(new GitIdentity("User", "user@localhost"))), Is.True);
        await SyncedWindow.Commands.SendAsync(here, Studio.Key);
        await UntilSameHistoryAsync(here);
        FAInfoBar sent = await UntilToldAsync(string.Format(SyncStrings.Sent, StudioName));
        string there = Studio.Drive.Services.Projects[0];
        await Studio.OpenAsync(there);
        await SetTextAsync("Laptop");
        SyncedFolder.SetText(there, "Studio");
        await TestGit.CommitAsync(Studio, there, "In the studio");
        await TestGit.CloseAsync(Studio, there);

        FAInfoBar both = await UntilToldAsync(SyncStrings.Both_Title);
        string question = both.Message;
        Press(both, string.Format(SyncStrings.UseOther, StudioName));
        await SyncedWindow.UntilAsync(() => ShownText == "Studio", "The version is not chosen.");
        FAInfoBar taken = await UntilToldAsync(string.Format(SyncStrings.TakenIn, StudioName));
        await UntilSameHistoryAsync(here);
        using var tab = new VersionControlTabViewModel(VersionControlTabExtension.Instance, ShownEditor);
        await UntilAsync(() => tab.Commits.Count >= 4, () => $"The versions are: {string.Join(" / ", tab.Commits.Select(commit => commit.DisplayMessage))}");

        Assert.Multiple(() =>
        {
            Assert.That(sent.Message, Is.EqualTo(SyncStrings.Sent_History_Message));
            Assert.That(question, Does.EndWith(SyncStrings.Both_History));
            Assert.That(taken.Message, Is.EqualTo(SyncStrings.TakenIn_History_Message));
            Assert.That(tab.Commits[0].DisplayMessage, Is.EqualTo(string.Format(Strings.VersionControl_UsedVersion, StudioName)));
            Assert.That(tab.Commits[0].KindText, Is.EqualTo(Strings.VersionControl_SnapshotSync));
            Assert.That(tab.Commits.Select(commit => (commit.DisplayMessage, commit.Commit.Computer)), Does.Contain(("In the studio", StudioName)));
            Assert.That(tab.Commits.Count(commit => commit.Commit.Computer is null), Is.EqualTo(3), "Those of this computer: the choice, what it replaced, and the first one.");
            Assert.That(TestShell.Configuration.ViewConfig.RecentProjects, Is.EqualTo(new[] { here }));
            Assert.That(Studio.HasProjects(1), Is.True);
        });
    }

    private Task UntilSameHistoryAsync(string here) => UntilAsync(
        () => Studio.Drive.Services.Projects is [var there] && Laptop.Sync.Find(here) is { Commit: { } commit } laptop && Studio.Sync.Find(there) is { } studio
            && studio.Commit == commit && studio.Contents == laptop.Contents && laptop.Partners.Values.Concat(studio.Partners.Values).All(partner => partner.Parts is null),
        () => $"{Laptop.Sync.Find(here)}\n{(Studio.Drive.Services.Projects is [var there] ? Studio.Sync.Find(there) : null)}");

    // The files of the project come, and the user hears why its versions do not.
    [AvaloniaTest]
    public async Task Without_Git_LFS_the_user_hears_that_the_history_does_not_come()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(autoCommitOnSave: false, autoCommitOnClose: true, useLfsWhenAvailable: false);
        _window = await SyncedWindow.OpenAsync(hasLfs: false);
        Studio.Drive.Services.HasGit = Studio.Drive.Services.HasGitLfs = true;
        Studio.Drive.Services.Name = StudioName;
        string there = await Studio.CreateProjectAsync("trip", SyncedFolder.CreateText("One"));
        await TestGit.InitializeAsync(Studio, there);
        await File.WriteAllTextAsync(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(there)!, ".gitattributes"), "*.mp4 filter=lfs\n");
        await TestGit.CommitAsync(Studio, there, "Git LFS");
        string here = await Laptop.Sync.CopyHereAsync(Studio.Key, ProjectReader.ReadId(there)!.Value.ToString(), CancellationToken.None);
        await SyncedWindow.UntilAsync(() => Laptop.GetStatus(here) is { NeedsLfs: true, State: SyncedState.Same }, "The project does not say what it lacks.");

        await OpenAsync(here);

        FAInfoBar told = await UntilToldAsync(string.Format(SyncStrings.NoLfs_Title, StudioName));
        Assert.That(told.Message, Is.EqualTo(SyncStrings.NoLfs_Message));
        Assert.That(GetButtons(told), Is.EqualTo(new[] { SyncStrings.DownloadLfs }));
        Assert.That(ShownText, Is.EqualTo("One"));
        Assert.That(Told.Count(bar => bar.Title == told.Title), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task While_an_export_uses_the_project_nothing_is_chosen_and_the_question_stays()
    {
        _window = await SyncedWindow.OpenAsync();
        (_, string there) = await ShareAsync();
        await Studio.OpenAsync(there);
        await SetTextAsync("Laptop");
        SyncedFolder.SetText(there, "Studio");
        Studio.Close(there);
        FAInfoBar both = await UntilToldAsync(SyncStrings.Both_Title);
        string useOther = string.Format(SyncStrings.UseOther, StudioName);
        using (TestShell.Editor.ActiveWorkspace.Value.TryBeginOutputOperation())
        {
            Press(both, useOther);
            FAInfoBar refused = await UntilToldAsync(string.Format(SyncStrings.CannotSynchronize, StudioName));
            Assert.That(refused.Message, Is.EqualTo(MessageStrings.ProjectBusyCannotRename));
            both = await UntilToldAsync(SyncStrings.Both_Title, bar => bar != both);
        }

        Press(both, useOther);

        await SyncedWindow.UntilAsync(() => ShownText == "Studio", "The choice came to nothing.");
    }

    // The notice about the first one is among the earlier ones by then.
    [AvaloniaTest]
    public async Task Only_what_has_come_last_can_be_taken_back()
    {
        _window = await SyncedWindow.OpenAsync();
        (string here, string there) = await ShareAsync(isOpen: false);
        string title = string.Format(SyncStrings.TakenIn, StudioName);
        await Studio.EditAsync(there, "Two");
        await SyncedWindow.UntilAsync(() => SyncedFolder.ReadText(here) == "Two", "The change did not come.");
        await OpenAsync(here);
        FAInfoBar first = await UntilToldAsync(title);
        await TestShell.Project.CloseProjectAsync();
        await Studio.EditAsync(there, "Three");
        await SyncedWindow.UntilAsync(() => SyncedFolder.ReadText(here) == "Three", "The change did not come.");

        await SyncedWindow.UntilAsync(() => first.Parent is null, "The user could still take back something else.");
        await OpenAsync(here);
        Press(await UntilToldAsync(title), Strings.Undo);

        await SyncedWindow.UntilAsync(() => ShownText == "Two", "It was not taken back.");
    }

    [AvaloniaTest]
    public async Task The_version_that_is_chosen_has_what_the_window_shows()
    {
        _window = await SyncedWindow.OpenAsync();
        (string here, string there) = await ShareAsync();
        await Studio.OpenAsync(there);
        await SetTextAsync("Laptop");
        SyncedFolder.SetText(there, "Studio");
        Studio.Close(there);
        FAInfoBar both = await UntilToldAsync(SyncStrings.Both_Title);
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
        try
        {
            SyncedFolder.GetText(ShownScene).Text.Value = "Not saved";
            ShownEditor.HistoryManager.Commit();
            Assert.That(SyncedFolder.ReadText(here), Is.EqualTo("Laptop"));

            Press(both, SyncStrings.UseThis);

            await SyncedWindow.UntilAsync(() => SyncedFolder.ReadText(there) == "Not saved", "The choice did not arrive.");
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = false;
        }
    }

    [AvaloniaTest]
    public async Task A_project_that_is_open_on_the_other_computer_opens_with_a_warning()
    {
        _window = await SyncedWindow.OpenAsync();
        (string here, string there) = await ShareAsync(isOpen: false);
        await Studio.OpenAsync(there);
        await SyncedWindow.UntilAsync(() => Laptop.GetStatus(here)?.IsOpenThere == true, "The laptop does not hear of it.");
        await SyncedWindow.UntilAsync(() => SyncedWindow.Commands.Overview.GetStatuses(here).Any(status => status.IsOpenThere), "The window does not hear of it.");

        await OpenAsync(here);
        FAInfoBar open = await UntilToldAsync(string.Format(SyncStrings.OpenThere_Title, StudioName));

        Assert.That(GetButtons(open), Is.EqualTo(new[] { SyncStrings.GoOnHere }));
        Studio.Close(there);
        await SyncedWindow.UntilAsync(() => Told.Length == 0, "It is closed there now.");
    }

    // On Windows, making a link needs a right that few users have.
    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public async Task A_project_that_is_opened_by_a_link_is_the_same()
    {
        _window = await SyncedWindow.OpenAsync();
        (string here, string there) = await ShareAsync(isOpen: false);
        string link = Laptop.Drive.Get("videos");
        Directory.CreateSymbolicLink(link, System.IO.Path.GetDirectoryName(here)!);
        await OpenAsync(System.IO.Path.Combine(link, System.IO.Path.GetFileName(here)));

        await Studio.EditAsync(there, "Two");

        await UntilToldAsync(string.Format(SyncStrings.New_Title, StudioName));
        await SyncedWindow.UntilAsync(() => SyncedWindow.List.Rows.OfType<RecentProjectItem>().Count(item => item.Computer is null && item.Sync.Value?.Text == string.Format(SyncStrings.New, StudioName)) == 2,
            "One of the two rows does not say it.");
    }

    // A project of the studio, which does not have a copy of it ready before held is over. Another project is open.
    private async Task<RecentProjectItem> ListSlowProjectAsync(Task held)
    {
        _window = await SyncedWindow.OpenAsync();
        await OpenAsync(_window.CreateProject("trip", SyncedFolder.CreateText("One")));
        string there = await Studio.CreateProjectAsync("game", SyncedFolder.CreateText("Two"));
        Studio.Listed.Add((Listed("game", ProjectReader.ReadId(there)!.ToString()), []));
        Studio.Tell();
        await UntilRowsAsync($"# {ExportStrings.ThisComputer}", "trip", $"# {StudioName} *", "game");
        Studio.Hold = method => method == RemoteComputerProjectMethods.Join ? held : Task.CompletedTask;
        return SyncedWindow.GetItem("game", isElsewhere: true);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_copy_is_opened_unless_something_else_was_opened_meanwhile(bool isOther)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RecentProjectItem item = await ListSlowProjectAsync(held.Task);
        Task copying = SyncedWindow.Commands.OpenAsync(Studio.Key, item.Project!);
        // The copy can be there while the other one is still being read.
        Task opening = isOther ? OpenAsync(_window!.CreateProject("wedding", SyncedFolder.CreateText("Three"))) : Task.CompletedTask;

        held.SetResult();
        await Task.WhenAll(copying, opening).WaitAsync(TestLimits.Hang);

        await SyncedWindow.UntilAsync(() => ShownText == (isOther ? "Three" : "Two"), "The window shows something else.");
        await SyncedWindow.UntilAsync(() => SyncedWindow.Commands.Overview.FindCopy(Studio.Key, item.Project!.Id) is not null, "The copy did not come.");
    }

    [AvaloniaTest]
    public async Task Copying_a_project_here_can_be_cancelled_while_the_other_computer_gets_it_ready()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RecentProjectItem item = await ListSlowProjectAsync(held.Task);
        FAMenuFlyout menu = (await _window!.OpenMenuAsync(item))!;
        Assert.That(ReadMenu(menu), Is.EqualTo(new[] { Strings.Open, SyncStrings.CopyHere }));
        Choose(menu, SyncStrings.CopyHere);
        await SyncedWindow.UntilAsync(() => item.Sync.Value == ProjectSyncText.Preparing, "Nobody gets it ready.");

        menu = (await _window.OpenMenuAsync(item))!;
        Assert.That(ReadMenu(menu), Is.EqualTo(new[] { Strings.Open, Strings.Cancel }));
        Choose(menu, Strings.Cancel);

        await SyncedWindow.UntilAsync(() => item.Sync.Value is null, "It goes on.");
        held.SetResult();
        menu = (await _window.OpenMenuAsync(item))!;
        Assert.That(ReadMenu(menu), Is.EqualTo(new[] { Strings.Open, SyncStrings.CopyHere }));
        Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Does.EndWith("trip.bep"));
    }

    // There, the folder of a project was copied, so that two projects have the same ID.
    [AvaloniaTest]
    public async Task A_copy_belongs_to_the_one_that_was_copied()
    {
        _window = await SyncedWindow.OpenAsync();
        string there = await Studio.CreateProjectAsync("game", SyncedFolder.CreateText("Two"));
        Studio.ListedFiles["other"] = there;
        Studio.Listed.Add((Listed("game", "other"), []));
        Studio.Listed.Add((Listed("game before", ProjectReader.ReadId(there)!.Value.ToString()), []));
        Studio.Tell();
        await UntilRowsAsync($"# {StudioName} *", "game", "game before");

        string here = await Laptop.Sync.CopyHereAsync(Studio.Key, "other", CancellationToken.None);

        ProjectSyncOverview overview = TestShell.MainViewModel.ProjectSync!.Overview;
        await SyncedWindow.UntilAsync(() => overview.FindCopy(Studio.Key, "other") == here, "Nobody knows of the copy.");
        Assert.That(overview.FindCopy(Studio.Key, ProjectReader.ReadId(there)!.Value.ToString()), Is.Null);
    }

    // The preview says it as well, in the tag that is returned. The documents come first, so that the user can begin.
    private async Task<(ElementViewModel Picture, ElementViewModel Text, Border Tag)> ShowArrivingAsync(Task held)
    {
        _window = await SyncedWindow.OpenAsync();
        string photo = Studio.Drive.WriteImage("pictures/photo.png", SKColors.Red);
        string game = await Studio.CreateProjectAsync("game", SyncedFolder.CreateText("Game"), SyncedFolder.CreateImage(photo));
        int asked = 0;
        Studio.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held : Task.CompletedTask;
        string here = await Laptop.Sync.CopyHereAsync(Studio.Key, ProjectReader.ReadId(game)!.Value.ToString(), CancellationToken.None);
        await OpenAsync(here);
        TimelineTabViewModel timeline = ShownEditor.FindToolTab<TimelineTabViewModel>()!;
        await SyncedWindow.UntilAsync(() => timeline.RealizedElements.Count() == 2, "The timeline does not show the elements.");
        ElementViewModel picture = timeline.RealizedElements.Single(element => element.Model.ZIndex.Value == 1), text = timeline.RealizedElements.Single(element => element.Model.ZIndex.Value == 0);
        await SyncedWindow.UntilAsync(() => picture.Arrival.Value is { Ratio: 0 }, "The timeline does not say it.");
        Border tag = _window.Window.GetVisualDescendants().OfType<PlayerView>().Single().FindControl<Border>("arrivalTag")!;
        await SyncedWindow.UntilAsync(() => tag.IsVisible, "The preview does not say it.");
        return (picture, text, tag);
    }

    [AvaloniaTest]
    public async Task Media_that_took_the_place_of_those_to_come_are_there()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (ElementViewModel picture, _, Border tag) = await ShowArrivingAsync(held.Task);

        ((Graphics.SourceImage)picture.Model.Objects[0]).Source.Value = SyncedFolder.CreateImage(Laptop.Drive.WriteImage("pictures/other.png", SKColors.Blue)).Source.Value;
        ShownEditor.HistoryManager.Commit();

        Assert.That(picture.Arrival.Value, Is.Null, "Nobody waits for it any more.");
        await SyncedWindow.UntilAsync(() => !tag.IsVisible, "The preview still says it.");
        held.SetResult();
    }

    [AvaloniaTest]
    public async Task The_preview_says_nothing_of_media_that_it_does_not_show()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (ElementViewModel picture, _, Border tag) = await ShowArrivingAsync(held.Task);

        picture.Model.IsEnabled.Value = false;
        ShownEditor.HistoryManager.Commit();
        await SyncedWindow.UntilAsync(() => !tag.IsVisible, "The element is switched off.");
        picture.Model.IsEnabled.Value = true;
        ShownEditor.HistoryManager.Commit();
        await SyncedWindow.UntilAsync(() => tag.IsVisible, "The element is shown again.");
        var layer = new TimelineLayer { ZIndex = { Value = picture.Model.ZIndex.Value }, IsVideoMuted = { Value = true } };
        ShownEditor.Scene.Layers.Add(layer);
        ShownEditor.HistoryManager.Commit();
        await SyncedWindow.UntilAsync(() => !tag.IsVisible, "The layer is switched off.");
        layer.IsVideoMuted.Value = false;
        ShownEditor.HistoryManager.Commit();
        await SyncedWindow.UntilAsync(() => tag.IsVisible, "The layer is shown again.");
        picture.Model.Start.Value = MediaTime.FromSeconds(5);
        ShownEditor.HistoryManager.Commit();
        await SyncedWindow.UntilAsync(() => !tag.IsVisible, "The element is somewhere else.");

        Assert.That(picture.Arrival.Value, Is.Not.Null);
        held.SetResult();
    }

    [AvaloniaTest]
    public async Task The_timeline_and_the_preview_say_which_media_are_still_to_come()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (ElementViewModel picture, ElementViewModel text, Border tag) = await ShowArrivingAsync(held.Task);
        Assert.That(picture.ShownName.Value, Does.EndWith(string.Format(ExportStrings.Receiving, ExportFormat.Percent(0))));
        Assert.That(text.Arrival.Value, Is.Null);
        Assert.That(tag.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Name == "arrivalText").Text, Is.EqualTo(string.Format(SyncStrings.Arriving, "photo.png", ExportFormat.Percent(0))));
        await ShownEditor.WaitForMissingMediaAsync();
        Assert.That(Told.Where(bar => bar.Severity == FAInfoBarSeverity.Warning), Is.Empty, "It is not lost.");

        held.SetResult();
        await SyncedWindow.UntilAsync(() => picture.Arrival.Value is null && !tag.IsVisible, "It is there now.");
        Assert.That(picture.ShownName.Value, Is.EqualTo(picture.Name.Value));
    }
}
