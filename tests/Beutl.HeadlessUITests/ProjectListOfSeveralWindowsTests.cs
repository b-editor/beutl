using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Services;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// Each main window opens and closes its project list by itself. The setting keeps the last change of any of them, for the window
// that opens next (#5305). The projects are in the same order in every window.
[TestFixture, NonParallelizable]
public sealed class ProjectListOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private static IProperty<bool> Setting => TestShell.Configuration.ViewConfig.IsProjectListExpanded;

    [AvaloniaTest]
    public async Task A_window_moves_its_own_list_only_and_a_new_one_starts_as_the_last_change_left_it()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        Setting.Value = false;
        AssertOpen(windows, first: false, second: false);

        windows.First.ProjectList.IsExpanded.Value = true;
        AssertOpen(windows, first: true, second: false);
        Assert.That(await IsOpenInNewWindowAsync(windows), Is.True);

        windows.Second.ProjectList.IsExpanded.Value = true;
        windows.First.ProjectList.IsExpanded.Value = false;
        AssertOpen(windows, first: false, second: true);
        Assert.That(await IsOpenInNewWindowAsync(windows), Is.False);

        // Settings sync, say, brings it from another computer.
        Setting.Value = true;
        AssertOpen(windows, first: true, second: true);
    }

    // The projects remember it still, and the list of the window that opens one goes by that.
    [AvaloniaTest]
    public async Task A_project_moves_the_list_of_the_window_that_opens_it()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        Setting.Value = true;
        string closed = TwoMainWindows.WriteProject("closed");
        ProjectViewState.SaveProjectListExpanded(closed, false);

        await TwoMainWindows.OpenProjectAsync(windows.First, closed);

        AssertOpen(windows, first: false, second: true);
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("other"));
        windows.Second.ProjectList.IsExpanded.Value = false;
        windows.First.ProjectList.IsExpanded.Value = true;
        Assert.That(ProjectViewState.FindProjectListExpanded(closed), Is.True);
        AssertOpen(windows, first: true, second: false);
    }

    [AvaloniaTest]
    public async Task A_dock_layout_moves_the_list_of_its_own_window()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("first"));
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("second"));
        DockHostViewModel first = TwoMainWindows.EditorOf(windows.First).DockHost,
            second = TwoMainWindows.EditorOf(windows.Second).DockHost;
        windows.Second.ProjectList.IsExpanded.Value = true;
        windows.First.ProjectList.IsExpanded.Value = false;

        JsonObject closed = first.CaptureLayout(),
            open = second.CaptureLayout();
        Assert.Multiple(() =>
        {
            Assert.That(DockLayoutProjectList.Find(closed), Is.False);
            Assert.That(DockLayoutProjectList.Find(open), Is.True, "Each has the list of its own window.");
        });

        Assert.That(first.ApplyLayout(open), Is.True);
        AssertOpen(windows, first: true, second: true);
        Assert.That(second.ApplyLayout(closed), Is.True);
        AssertOpen(windows, first: true, second: false);

        second.ApplyBuiltInLayout(BuiltInDockLayout.Agent);
        AssertOpen(windows, first: true, second: true);
        first.ApplyBuiltInLayout(BuiltInDockLayout.Landscape);
        AssertOpen(windows, first: false, second: true);
    }

    [AvaloniaTest]
    public async Task Switching_in_one_window_moves_no_project_in_another()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string a = TwoMainWindows.WriteProject("a"),
            b = TwoMainWindows.WriteProject("b"),
            c = TwoMainWindows.WriteProject("c");
        await TwoMainWindows.OpenProjectAsync(windows.First, a);
        await TwoMainWindows.OpenProjectAsync(windows.First, b);
        await TwoMainWindows.OpenProjectAsync(windows.Second, c);
        AssertShown(c, b, a);

        await TwoMainWindows.OpenProjectAsync(windows.First, a);
        AssertShown(c, b, a);

        // A window that opens now has them in the same order, though a was used last.
        var third = new MainViewModel(windows.App);
        string[] shown = Shown(third);
        third.Dispose();
        await third.WaitForDisposalAsync().WaitAsync(s_timeout);
        Assert.That(shown, Is.EqualTo(new[] { c, b, a }));

        void AssertShown(params string[] files) =>
            Assert.Multiple(() =>
            {
                Assert.That(Shown(windows.First), Is.EqualTo(files));
                Assert.That(Shown(windows.Second), Is.EqualTo(files));
            });

        static string[] Shown(MainViewModel window) => [.. window.ProjectList.Items.Select(item => item.FullName)];
    }

    private static void AssertOpen(TwoMainWindows windows, bool first, bool second) =>
        Assert.That(
            (windows.First.ProjectList.IsExpanded.Value, windows.Second.ProjectList.IsExpanded.Value),
            Is.EqualTo((first, second))
        );

    private static async Task<bool> IsOpenInNewWindowAsync(TwoMainWindows windows)
    {
        var window = new MainViewModel(windows.App);
        bool isOpen = window.ProjectList.IsExpanded.Value;
        window.Dispose();
        await window.WaitForDisposalAsync().WaitAsync(s_timeout);
        return isOpen;
    }
}
