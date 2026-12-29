using Avalonia.Headless.NUnit;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.ProjectSync;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests.ProjectSync;

// What a window does with a project that another window has.
[TestFixture, NonParallelizable]
public sealed class ProjectSyncCommandsTests
{
    [AvaloniaTest]
    public async Task What_another_window_has_not_saved_yet_goes_too()
    {
        await using SyncedComputers all = await SyncedComputers.StartAsync();
        await using var overview = new ProjectSyncOverview(all.Laptop.Sync, all.Laptop.Others);
        string trip = all.Laptop.Drive.CreateProject("trip", SyncedFolder.CreateText("One"));
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await TwoMainWindows.OpenProjectAsync(windows.First, trip);
        EditViewModel editor = TwoMainWindows.EditorOf(windows.First);
        SyncedFolder.GetText(editor.Scene).Text.Value = "Two";
        editor.HistoryManager.Commit();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var commands = new ProjectSyncCommands(
            all.Laptop.Sync, overview, windows.Second.ProjectService, windows.Second.EditorService, TestShell.Notifications);

        await commands.SendAsync(trip, all.Studio.Key);

        await SyncedComputer.UntilAsync(() => all.Studio.Drive.Services.Projects.Count == 1, () => "The project did not arrive.");
        Assert.That(SyncedFolder.ReadText(all.Studio.Drive.Services.Projects[0]), Is.EqualTo("Two"));
    }
}
