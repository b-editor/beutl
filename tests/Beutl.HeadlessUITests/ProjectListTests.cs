using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Clients;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.Styling.Themes;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using SkiaSharp;
using Bitmap = Beutl.Media.Bitmap;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.HeadlessUITests;

// Guards the sidebar's project list: it lists the recent projects whether or not each one is loaded, selecting an
// entry shows its project and moves no entry, removing one unloads it unless the close is vetoed, and the pane's
// collapse is kept.
[TestFixture, NonParallelizable]
public class ProjectListTests
{
    private string[] _savedRecentProjects = [];
    private bool _savedExpanded;
    private double _savedWidth;
    private bool _oldAutoCommitOnClose;

    private static ProjectListViewModel List => TestShell.MainViewModel.ProjectList;

    private static ProjectSessionRegistry Registry => TestShell.Project.Sessions;

    private static ViewConfig ViewConfig => TestShell.Configuration.ViewConfig;

    private static string[] Shown() => [.. List.Items.Select(item => item.FullName)];

    [SetUp]
    public async Task SetUp()
    {
        await TestReset.ResetShellAsync();
        _savedRecentProjects = [.. ViewConfig.RecentProjects];
        _savedExpanded = ViewConfig.IsProjectListExpanded.Value;
        // The list starts closed by default; these tests drive it open unless they test the closed state.
        ViewConfig.IsProjectListExpanded.Value = true;
        _savedWidth = ViewConfig.ProjectListWidth.Value;
        ViewConfig.ProjectListWidth.Value = ProjectListViewModel.DefaultPaneWidth;
        _oldAutoCommitOnClose = TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value;
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = false;
        ViewConfig.RecentProjects.Clear();
        HeadlessTestHelpers.Settle();
    }

    [TearDown]
    public async Task TearDown()
    {
        await TestReset.ResetShellAsync();
        ViewConfig.RecentProjects.Replace(_savedRecentProjects);
        ViewConfig.IsProjectListExpanded.Value = _savedExpanded;
        ViewConfig.ProjectListWidth.Value = _savedWidth;
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        HeadlessTestHelpers.Settle();
    }

    // Creates a project and closes it again, so it is listed and not loaded.
    private static async Task<string> CreateClosedProjectAsync(string name)
    {
        Project project = (await TestShell.Project.CreateProject(
            320, 180, new Rational(30), 44100, name, TestShell.NewWorkspace($"project-list-{name}")))!;
        HeadlessTestHelpers.Settle();
        string file = project.Uri!.LocalPath;
        Assert.That(await TestShell.Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.SaveChanges), Is.True);
        HeadlessTestHelpers.Settle();
        return file;
    }

    private static RecentProjectItem Entry(string file) => List.Items.Single(item => item.FullName == file);

    private static async Task SelectAsync(string file)
    {
        List.SelectedItem.Value = Entry(file);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => Registry.ActiveSession.Value?.IsAt(file) == true && ReferenceEquals(List.SelectedItem.Value, Entry(file)),
            TestLimits.Hang);
        HeadlessTestHelpers.Settle();
    }

    [AvaloniaTest]
    public async Task Selecting_entries_switches_projects_and_the_selection_follows_the_active_session()
    {
        string first = await CreateClosedProjectAsync("switch-first");
        string second = await CreateClosedProjectAsync("switch-second");
        Assert.That(Shown(), Is.EqualTo(new[] { second, first }));
        Assert.That(List.SelectedItem.Value, Is.Null, "Nothing is active.");

        await SelectAsync(first);
        ProjectSession firstSession = Registry.ActiveSession.Value!;
        Assert.That(TestShell.MainViewModel.WindowTitle.Value, Does.Contain(Path.GetFileName(first)));

        await SelectAsync(second);
        Assert.Multiple(() =>
        {
            Assert.That(Registry.Sessions, Has.Member(firstSession), "Switching keeps the first project loaded.");
            Assert.That(TestShell.MainViewModel.WindowTitle.Value, Does.Contain(Path.GetFileName(second)));
            Assert.That(Shown(), Is.EqualTo(new[] { second, first }));
        });

        // A project opened some other way is selected too, where it is.
        RecentProjectItem firstEntry = Entry(first);
        await TestShell.Project.OpenProject(first);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(first)));
            Assert.That(Shown(), Is.EqualTo(new[] { second, first }));
            Assert.That(Entry(first), Is.SameAs(firstEntry), "The entry is not made again.");
        });
    }

    // Whether an entry is loaded comes from what its own read found, not from asking the disk on each switch.
    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public async Task An_entry_under_a_folder_that_cannot_be_listed_does_not_disturb_the_loaded_state()
    {
        string open = await CreateClosedProjectAsync("unlisted-open");
        string hidden = await CreateClosedProjectAsync("unlisted-hidden");
        if (!OperatingSystem.IsWindows())
        {
            string parent = Path.GetDirectoryName(Path.GetDirectoryName(hidden)!)!;
            UnixFileMode mode = File.GetUnixFileMode(parent);
            File.SetUnixFileMode(parent, UnixFileMode.UserExecute);
            try
            {
                Assume.That(() => Directory.GetFileSystemEntries(parent), Throws.TypeOf<UnauthorizedAccessException>(),
                    "This user can list every folder.");

                await SelectAsync(open);

                Assert.Multiple(() =>
                {
                    Assert.That(Entry(open).IsLoaded.Value, Is.True);
                    Assert.That(Entry(hidden).IsLoaded.Value, Is.False);
                });
            }
            finally
            {
                File.SetUnixFileMode(parent, mode);
            }
        }
    }

    [AvaloniaTest]
    public async Task An_entry_that_reaches_a_loaded_project_by_another_path_shows_it_loaded()
    {
        string file = await CreateClosedProjectAsync("alias-target");
        string alias = Path.Combine(TestShell.NewWorkspace("project-list-alias"), "linked");
        try
        {
            Directory.CreateSymbolicLink(alias, Path.GetDirectoryName(file)!);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Assert.Ignore("This machine cannot make symbolic links.");
        }

        string linked = Path.Combine(alias, Path.GetFileName(file));
        await SelectAsync(file);
        ViewConfig.RecentProjects.Add(linked);
        HeadlessTestHelpers.Settle();

        await HeadlessTestHelpers.WaitUntilAsync(
            () => Entry(linked).IsLoaded.Value, TestLimits.Hang, "The entry does not show the loaded project.");
        Assert.Multiple(() =>
        {
            Assert.That(Shown(), Is.EqualTo(new[] { linked, file }));
            Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(file)), "The entry above took the selection.");
        });
    }

    [AvaloniaTest]
    public async Task An_unloaded_project_stays_listed_dimmed_and_selecting_it_reads_it_again()
    {
        string first = await CreateClosedProjectAsync("unloaded-first");
        string second = await CreateClosedProjectAsync("unloaded-second");
        Assert.That(List.Items.Select(item => item.IsLoaded.Value), Is.All.False, "Nothing is loaded yet.");
        await SelectAsync(first);
        Assert.That(Entry(first).IsLoaded.Value, Is.True);
        Project firstProject = Registry.ActiveSession.Value!.Project;
        await SelectAsync(second);
        RecentProjectItem[] before = [.. List.Items];

        // Unloads the background project the way the idle unloader does.
        Assert.That(await TestShell.Project.TryCloseProjectAsync(firstProject, ProjectService.ProjectCloseIntent.SaveChanges), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(Registry.Find(first), Is.Null);
            Assert.That(List.Items, Is.EqualTo(before), "Unloading keeps the entry where it was.");
            Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(second)));
            Assert.That(Entry(first).IsLoaded.Value, Is.False, "The unloaded project is dimmed.");
            Assert.That(Entry(second).IsLoaded.Value, Is.True);
        });

        await SelectAsync(first);
        Assert.Multiple(() =>
        {
            Assert.That(Registry.ActiveSession.Value!.Project, Is.Not.SameAs(firstProject), "The project was read again.");
            Assert.That(List.Items, Is.EqualTo(before), "It stays where it was, loaded or not.");
            Assert.That(Entry(first).IsLoaded.Value, Is.True, "Read again, it is no longer dimmed.");
        });

        // Closing the active project dims it too; a hosted repository that is not cloned counts as not loaded.
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        List.Feed.ShowHostedRepositories([HostedRepository("Cloud", Guid.NewGuid(), 1)], new Dictionary<string, Guid>(StringComparer.Ordinal));
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(Entry(first).IsLoaded.Value, Is.False);
                Assert.That(Entry(second).IsLoaded.Value, Is.True, "The background project is still loaded.");
                Assert.That(List.Items.Single(item => item.IsRemoteOnly).IsLoaded.Value, Is.False);
            });
        }
        finally
        {
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
        }
    }

    [AvaloniaTest]
    public async Task Rapid_selections_activate_only_the_last_one_and_the_selection_ends_on_it()
    {
        string current = await CreateClosedProjectAsync("rapid-current");
        string first = await CreateClosedProjectAsync("rapid-first");
        string second = await CreateClosedProjectAsync("rapid-second");
        await SelectAsync(current);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, Task> hold = file =>
        {
            if (file != current) return Task.CompletedTask;
            held.TrySetResult();
            return release.Task;
        };
        var activated = new List<string?>();
        TestShell.Project.Opening += hold;
        try
        {
            // Holds a transition, so the clicks below queue up behind it like clicks during a slow switch.
            Task running = TestShell.Project.OpenProject(current);
            await held.Task.WaitAsync(TestLimits.Hang);
            using IDisposable subscription = Registry.ActiveSession.Subscribe(session =>
            {
                if (session is not null)
                    activated.Add(session.FilePath);
            });

            List.SelectedItem.Value = Entry(first);
            List.SelectedItem.Value = Entry(second);
            List.SelectedItem.Value = Entry(first);
            List.SelectedItem.Value = Entry(second);
            // While the requests wait, the list keeps showing the last click rather than what is active.
            Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(second)));

            release.TrySetResult();
            await running.WaitAsync(TestLimits.Hang);
            await HeadlessTestHelpers.WaitUntilAsync(() => Registry.ActiveSession.Value?.IsAt(second) == true, TestLimits.Hang);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(second)));
                Assert.That(activated, Has.No.Member(first), "An overtaken request does not activate its project.");
            });
        }
        finally
        {
            release.TrySetResult();
            TestShell.Project.Opening -= hold;
        }
    }

    // Clicking the row of a project whose file is gone says so, and the list goes back to the active project instead
    // of keeping the clicked row selected.
    [AvaloniaTest]
    public async Task A_missing_project_file_leaves_the_selection_on_the_active_project()
    {
        string first = await CreateClosedProjectAsync("missing-first");
        string missing = await CreateClosedProjectAsync("missing-gone");
        await SelectAsync(first);
        File.Delete(missing);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListBox list = view.FindControl<ListBox>("projectList")!;
            ListBoxItem Row(string file) => list.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(item => ((RecentProjectItem)item.DataContext!).FullName == file);
            Assert.That(list.SelectedItem, Is.SameAs(Entry(first)));

            HeadlessTestHelpers.Click(Row(missing));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => ReferenceEquals(List.SelectedItem.Value, Entry(first)),
                TestLimits.Hang);
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(window, nameof(ProjectListTests), "missing-project-selection");

            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value!.IsAt(first), Is.True);
                Assert.That(list.SelectedItem, Is.SameAs(Entry(first)), "The list shows the project the editor shows.");
                Assert.That(Row(first).IsSelected, Is.True, "The active project's row takes the selection back.");
                Assert.That(Row(missing).IsSelected, Is.False, "The row of the missing project is no longer selected.");
            });
        }
        finally
        {
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    // A missing file's request yields before it restores the active row. A newer click during that pause owns the
    // selection, so the older continuation must not put the active project back over it.
    [AvaloniaTest]
    public async Task A_missing_project_request_does_not_clear_a_newer_selection()
    {
        string active = await CreateClosedProjectAsync("stale-missing-active");
        string missing = await CreateClosedProjectAsync("stale-missing-gone");
        string newer = await CreateClosedProjectAsync("stale-missing-newer");
        await SelectAsync(active);
        File.Delete(missing);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, Task> hold = file =>
        {
            if (file != newer) return Task.CompletedTask;
            held.TrySetResult();
            return release.Task;
        };
        TestShell.Project.Opening += hold;
        try
        {
            List.SelectedItem.Value = Entry(missing);
            List.SelectedItem.Value = Entry(newer);
            await held.Task.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Settle();

            Assert.That(
                List.SelectedItem.Value,
                Is.SameAs(Entry(newer)),
                "The newer selection stays while its own open is pending.");

            release.TrySetResult();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => Registry.ActiveSession.Value?.IsAt(newer) == true,
                TestLimits.Hang);
            Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(newer)));
        }
        finally
        {
            release.TrySetResult();
            TestShell.Project.Opening -= hold;
        }
    }

    [AvaloniaTest]
    public async Task Removing_an_entry_unloads_its_project_and_forgets_it()
    {
        string kept = await CreateClosedProjectAsync("remove-kept");
        string removed = await CreateClosedProjectAsync("remove-removed");
        string never = await CreateClosedProjectAsync("remove-never-loaded");
        await SelectAsync(removed);
        await SelectAsync(kept);

        Assert.That(await List.RemoveAsync(Entry(removed)), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(Registry.Find(removed), Is.Null, "The background project was unloaded.");
            Assert.That(ViewConfig.RecentProjects, Has.No.Member(removed));
            Assert.That(Shown(), Has.No.Member(removed));
            Assert.That(Registry.ActiveSession.Value!.IsAt(kept), Is.True, "The active project is left alone.");
        });

        // A project that is not loaded is only forgotten.
        Assert.That(await List.RemoveAsync(Entry(never)), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.That(Shown(), Is.EqualTo(new[] { kept }));

        // Removing the active project closes it, and with nothing loaded the start screen comes back.
        Assert.That(await List.RemoveAsync(Entry(kept)), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(Registry.Sessions, Is.Empty);
            Assert.That(List.Items, Is.Empty);
            Assert.That(List.SelectedItem.Value, Is.Null);
            Assert.That(List.ShowsStartScreen.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_vetoed_close_keeps_the_entry_and_the_project()
    {
        string first = await CreateClosedProjectAsync("veto-first");
        string second = await CreateClosedProjectAsync("veto-second");
        await SelectAsync(first);
        await SelectAsync(second);
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> veto = (context, _) =>
            context.Kind == ProjectService.ProjectCloseKind.Close
                ? throw new ProjectCloseAbortedException("Vetoed.")
                : Task.CompletedTask;
        TestShell.Project.ClosingPreparing += veto;
        try
        {
            Assert.That(await List.RemoveAsync(Entry(first)), Is.False);
            Assert.That(await List.RemoveAsync(Entry(second)), Is.False);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Find(first), Is.Not.Null);
                Assert.That(Registry.ActiveSession.Value!.IsAt(second), Is.True);
                Assert.That(ViewConfig.RecentProjects, Is.SupersetOf(new[] { first, second }));
                Assert.That(Shown(), Is.EqualTo(new[] { second, first }));
            });
        }
        finally
        {
            TestShell.Project.ClosingPreparing -= veto;
        }
    }

    [AvaloniaTest]
    public async Task The_start_screen_shows_only_while_no_project_is_loaded_or_active()
    {
        Assert.That(List.ShowsStartScreen.Value, Is.True);
        string first = await CreateClosedProjectAsync("start-first");
        string second = await CreateClosedProjectAsync("start-second");
        await SelectAsync(first);
        Assert.That(List.ShowsStartScreen.Value, Is.False);

        // Between deactivating the first project and activating the second, none is active; the start screen must
        // not flash up then.
        var seen = new List<bool>();
        using (List.ShowsStartScreen.Subscribe(seen.Add))
        {
            await SelectAsync(second);
        }

        Assert.That(seen, Has.No.Member(true));

        // Closing the active project leaves the first one loaded in the background and none active.
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(Registry.Sessions, Is.Not.Empty);
            Assert.That(List.ShowsStartScreen.Value, Is.True);
            Assert.That(List.SelectedItem.Value, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_failed_switch_with_nothing_else_active_shows_the_start_screen()
    {
        string background = await CreateClosedProjectAsync("failed-background");
        string closed = await CreateClosedProjectAsync("failed-closed");
        await SelectAsync(background);
        await SelectAsync(closed);
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(List.ShowsStartScreen.Value, Is.True);

        // Activating the loaded background project fails; it is rolled back without a commit.
        Func<Project, Task> reject = _ => throw new InvalidOperationException("Activation failed.");
        TestShell.Project.Opened += reject;
        try
        {
            List.SelectedItem.Value = Entry(background);
            await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.Project.CurrentTransition is null && List.SelectedItem.Value is null);
            HeadlessTestHelpers.Settle(5);
            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value, Is.Null);
                Assert.That(Registry.Find(background), Is.Not.Null, "The project stays loaded in the background.");
                Assert.That(List.ShowsStartScreen.Value, Is.True, "The editor area must not stay blank.");
            });
        }
        finally
        {
            TestShell.Project.Opened -= reject;
        }
    }

    // Activating the selected project fails and so does activating the previous one again, which leaves nothing
    // active. The start screen takes the editor area and the user is told the previous project could not be shown
    // again; it stays loaded, so it can be picked again.
    [AvaloniaTest]
    public async Task A_failed_switch_whose_return_fails_too_shows_the_start_screen_and_reports_it()
    {
        string previous = await CreateClosedProjectAsync("unrestorable-previous");
        string target = await CreateClosedProjectAsync("unrestorable-target");
        await SelectAsync(previous);

        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1200, Height = 700 };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        Func<Project, Task> reject = _ => throw new InvalidOperationException("Activation failed.");
        TestShell.Project.Opened += reject;
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();

            List.SelectedItem.Value = Entry(target);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => TestShell.Project.CurrentTransition is null && List.SelectedItem.Value is null,
                TestLimits.Hang);
            HeadlessTestHelpers.Settle(5);
            HeadlessTestHelpers.Render();
            EditorHostFallback fallback = view.GetVisualDescendants().OfType<EditorHostFallback>().Single();
            string expected = string.Format(
                MessageStrings.CouldNotReturnToPreviousProject,
                Path.GetFileNameWithoutExtension(previous));
            Assert.Multiple(() =>
            {
                Assert.That(Registry.ActiveSession.Value, Is.Null);
                Assert.That(Registry.Find(previous), Is.Not.Null, "The previous project stays loaded with its edits.");
                Assert.That(Registry.Find(target), Is.Null, "The project read for the switch is unloaded again.");
                Assert.That(List.ShowsStartScreen.Value, Is.True, "The editor area must not stay blank.");
                Assert.That(fallback.IsEffectivelyVisible, Is.True);
                Assert.That(fallback.IsEffectivelyEnabled, Is.True);
                Assert.That(
                    notifications.All.Where(n => n.Type == NotificationType.Error).Select(n => n.Message),
                    Is.EqualTo(new[] { expected, MessageStrings.FailedToOpenProject }));
            });
            HeadlessCapture.SaveIfRequested(view, nameof(ProjectListTests), "failed-switch-recovery");

            // The previous project can be picked again once it can be activated.
            TestShell.Project.Opened -= reject;
            await SelectAsync(previous);
            Assert.That(List.ShowsStartScreen.Value, Is.False);
        }
        finally
        {
            TestShell.Project.Opened -= reject;
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void A_hosted_repository_deleted_through_one_list_leaves_the_other()
    {
        Guid kept = Guid.NewGuid();
        Guid deleted = Guid.NewGuid();
        GitRepositorySummary[] repositories = [HostedRepository("Kept", kept, 1), HostedRepository("Deleted", deleted, 2)];
        // The start screen's list of the same window, while it is shown.
        var startScreenItems = new System.Collections.ObjectModel.ObservableCollection<RecentProjectItem>();
        var startScreen = new RecentProjectsFeed(startScreenItems);
        try
        {
            startScreen.Bind(ViewConfig, TestShell.MainViewModel);
            startScreen.ShowHostedRepositories(repositories, new Dictionary<string, Guid>(StringComparer.Ordinal));
            List.Feed.ShowHostedRepositories(repositories, new Dictionary<string, Guid>(StringComparer.Ordinal));
            Assert.That(List.Items.Where(item => item.IsRemoteOnly).Select(item => item.UnclonedRepositoryId), Is.EqualTo(new Guid?[] { kept, deleted }));

            startScreen.PublishHostedRepositoryDeleted(deleted);
            Assert.That(List.Items.Where(item => item.IsRemoteOnly).Select(item => item.UnclonedRepositoryId), Is.EqualTo(new Guid?[] { kept }));

            // A list that is not shown any more hears nothing.
            startScreen.Bind(null, null);
            List.Feed.PublishHostedRepositoryDeleted(kept);
            Assert.That(startScreenItems, Is.Empty);
        }
        finally
        {
            startScreen.Dispose();
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
        }
    }

    [AvaloniaTest]
    public async Task The_title_bar_toggle_opens_and_closes_the_pane_and_keeps_its_state_in_the_settings()
    {
        await TestShell.OpenNewSceneEditorAsync("collapse");
        ViewConfig.IsProjectListExpanded.Value = true;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1200, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView pane = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Button toggle = view.FindControl<Button>("ProjectListToggle")!;
            Control editor = view.FindControl<Control>("EditorHost")!;
            Assert.Multiple(() =>
            {
                Assert.That(pane.FindControl<Control>("pane")!.IsEffectivelyVisible, Is.True);
                Assert.That(pane.FindControl<Control>("pane")!.IsSet(Layoutable.WidthProperty), Is.False,
                    "The pane opens with the window at once.");
                Assert.That(pane.Bounds.Width, Is.EqualTo(257), "256 for the list and 1 for its divider.");
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.EqualTo(257));
                Assert.That(pane.FindControl<ListBox>("projectList")!.ItemCount, Is.EqualTo(1));
                Assert.That(ToolTip.GetTip(toggle), Is.EqualTo(Strings.ProjectList_Collapse));
                Assert.That(AutomationProperties.GetName(toggle), Is.EqualTo(Strings.ProjectList_Collapse));
            });

            HeadlessTestHelpers.Click(toggle);
            await SettlePaneAsync(pane);
            Assert.Multiple(() =>
            {
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.False, "The state is kept in the settings.");
                Assert.That(pane.FindControl<Control>("pane")!.IsVisible, Is.False, "Closed, the pane shows nothing.");
                Assert.That(pane.Bounds.Width, Is.Zero);
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.Zero, "The editor area takes the whole width.");
                Assert.That(editor.Bounds.Width, Is.EqualTo(1200));
                Assert.That(ToolTip.GetTip(toggle), Is.EqualTo(Strings.ProjectList_Expand));
                Assert.That(AutomationProperties.GetName(toggle), Is.EqualTo(Strings.ProjectList_Expand));
            });

            HeadlessTestHelpers.Click(toggle);
            await SettlePaneAsync(pane);
            Assert.Multiple(() =>
            {
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.True);
                Assert.That(pane.Bounds.Width, Is.EqualTo(257));
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.EqualTo(257));
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task With_motion_reduced_the_toggle_opens_and_closes_the_pane_at_once()
    {
        await TestShell.OpenNewSceneEditorAsync("reduced");
        ViewConfig.IsProjectListExpanded.Value = true;
        ViewConfig.ReduceMotion.Value = true;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1200, Height = 700 };
        ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Control pane = list.FindControl<Control>("pane")!;
            Button toggle = view.FindControl<Button>("ProjectListToggle")!;

            foreach (bool expanded in new[] { false, true })
            {
                HeadlessTestHelpers.Click(toggle);
                Assert.Multiple(() =>
                {
                    Assert.That(pane.IsSet(Layoutable.WidthProperty), Is.False, "The pane's width is on its way.");
                    Assert.That(pane.IsVisible, Is.EqualTo(expanded));
                });
            }
        }
        finally
        {
            ViewConfig.ReduceMotion.Value = false;
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The pane's width moves between none and the list's, the editor following it, while the list keeps its own
    // width and slides under the clip. A toggle part-way turns it back from where it is, and it settles as the last
    // toggle asks.
    [AvaloniaTest]
    public async Task The_pane_slides_open_and_closed_and_a_toggle_part_way_turns_it_back()
    {
        await TestShell.OpenNewSceneEditorAsync("slide");
        ViewConfig.IsProjectListExpanded.Value = false;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1200, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border pane = list.FindControl<Border>("pane")!;
            Control content = list.FindControl<Control>("paneContent")!;
            Control editor = view.FindControl<Control>("EditorHost")!;
            Button toggle = view.FindControl<Button>("ProjectListToggle")!;
            // Long enough to look at it part-way, even though the editor beside it takes a while to lay out.
            list.ExpandDuration = TimeSpan.FromSeconds(20);

            HeadlessTestHelpers.Click(toggle, ticks: 0);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return list.Bounds.Width is > 40 and < 200;
            }, message: "The pane did not open part-way.");
            double opening = list.Bounds.Width;
            Assert.Multiple(() =>
            {
                Assert.That(pane.IsVisible, Is.True);
                Assert.That(content.Bounds.Width, Is.EqualTo(256), "The list does not reflow while the pane opens.");
                Assert.That(content.TranslatePoint(new Point(content.Bounds.Width, 0), list)!.Value.X,
                    Is.EqualTo(opening - 1).Within(1), "The list slides in with the pane's edge.");
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.EqualTo(opening).Within(1), "The editor follows the pane.");
            });

            // Closed part-way, it turns back from where it is rather than jumping open first.
            // The motion runs on a real-time timer, so a frame may still move it open between the measurement
            // and the click; what matters is that it shrinks from the width it had when it turned.
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            HeadlessTestHelpers.Render();
            double turned = list.Bounds.Width;
            Assert.That(turned, Is.LessThan(257), "It turns back before it is fully open.");
            Assert.That(pane.IsHitTestVisible, Is.False, "A closing pane does not take the pointer.");
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return list.Bounds.Width < turned;
            }, message: "The pane did not turn back.");

            // Toggled again twice before it settles, it ends open.
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            list.ExpandDuration = Beutl.Controls.UiMotion.Normal;
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.True);
                Assert.That(pane.IsVisible, Is.True);
                Assert.That(pane.IsHitTestVisible, Is.True);
                Assert.That(list.Bounds.Width, Is.EqualTo(257));
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.EqualTo(257));
            });

            // Closed and opened again at once, then closed, it ends closed and hidden.
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            HeadlessTestHelpers.Click(toggle, ticks: 0);
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.False);
                Assert.That(pane.IsVisible, Is.False);
                Assert.That(list.Bounds.Width, Is.Zero);
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.Zero);
                Assert.That(editor.Bounds.Width, Is.EqualTo(1200));
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Waits for the pane to finish opening or closing, then lays it out once more.
    private static async Task SettlePaneAsync(ProjectListView list)
    {
        Border pane = list.FindControl<Border>("pane")!;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return !pane.IsSet(Layoutable.WidthProperty);
        }, message: "The project list did not finish opening or closing.");
        HeadlessTestHelpers.Render();
    }

    [AvaloniaTest]
    public async Task A_closed_pane_stays_closed_in_a_new_window()
    {
        await CreateClosedProjectAsync("closed-at-start");
        // As read from the settings at startup.
        ViewConfig.IsProjectListExpanded.Value = false;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1200, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView pane = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            EditorHostFallback fallback = view.GetVisualDescendants().OfType<EditorHostFallback>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(pane.Bounds.Width, Is.Zero);
                Assert.That(fallback.Bounds.Width, Is.EqualTo(1200));
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The start screen lists the projects itself, so beside it there is no pane and no toggle, however the pane was
    // left; the choice is kept and comes back with the first project.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_start_screen_shows_no_pane_and_no_toggle_and_keeps_the_choice(bool macOS)
    {
        string file = await CreateClosedProjectAsync("start-screen");
        ViewConfig.IsProjectListExpanded.Value = true;
        MainView.UseMacOSTitleBarForTesting = macOS;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1200, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border pane = list.FindControl<Border>("pane")!;
            Control titlebar = view.FindControl<Control>("Titlebar")!;
            Button toggle = view.FindControl<Button>("ProjectListToggle")!;
            TitleBreadcrumbBar breadcrumb = view.FindControl<TitleBreadcrumbBar>("TitleBreadcrumbBar")!;
            EditorHostFallback fallback = view.GetVisualDescendants().OfType<EditorHostFallback>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(List.ShowsStartScreen.Value, Is.True);
                Assert.That(pane.IsVisible, Is.False, "No pane beside the start screen.");
                Assert.That(list.Bounds.Width, Is.Zero);
                Assert.That(fallback.TranslatePoint(default, view)!.Value.X, Is.Zero);
                Assert.That(fallback.Bounds.Width, Is.EqualTo(1200));
                Assert.That(toggle.IsVisible, Is.False, "Nothing to toggle beside the start screen.");
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.True, "The choice is kept.");
                if (macOS)
                {
                    Assert.That(breadcrumb.TranslatePoint(default, titlebar)!.Value.X, Is.GreaterThanOrEqualTo(80),
                        "With the toggle gone, what comes first still keeps clear of the traffic lights.");
                }
            });

            await SelectAsync(file);
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(List.ShowsStartScreen.Value, Is.False);
                Assert.That(pane.IsVisible, Is.True, "The pane comes back as it was left.");
                Assert.That(list.Bounds.Width, Is.EqualTo(257));
                Assert.That(toggle.IsVisible, Is.True);
                Assert.That(toggle.TranslatePoint(default, titlebar)!.Value.X, Is.EqualTo(macOS ? 80 : 40),
                    macOS ? "The toggle keeps clear of the traffic lights." : "The toggle follows the window icon.");
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.True);
            });

            // Closed with the project, the pane steps aside again and the choice stays.
            Assert.That(await TestShell.Project.TryCloseProjectAsync(
                Registry.Find(file)!.Project, ProjectService.ProjectCloseIntent.SaveChanges), Is.True);
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(List.ShowsStartScreen.Value, Is.True);
                Assert.That(pane.IsVisible, Is.False);
                Assert.That(toggle.IsVisible, Is.False);
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.True);
            });

            // Closed while a project is open, it stays closed when the project opens again from the start screen.
            await SelectAsync(file);
            await SettlePaneAsync(list);
            HeadlessTestHelpers.Click(toggle);
            await SettlePaneAsync(list);
            Assert.That(await TestShell.Project.TryCloseProjectAsync(
                Registry.Find(file)!.Project, ProjectService.ProjectCloseIntent.SaveChanges), Is.True);
            await TestShell.Project.OpenProject(file);
            HeadlessTestHelpers.Settle();
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.False);
                Assert.That(pane.IsVisible, Is.False);
                Assert.That(toggle.IsVisible, Is.True);
            });
        }
        finally
        {
            MainView.UseMacOSTitleBarForTesting = null;
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Opens the project at file from outside the list, as the start screen, the File menu or the command line do.
    private static async Task OpenElsewhereAsync(string file)
    {
        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();
        Assert.That(Registry.ActiveSession.Value?.IsAt(file), Is.True);
    }

    // Each project remembers whether the pane was open with it, in its view state beside the project file rather than
    // in the project file, and opened from anywhere but the list it comes back that way. Opened from the list, the
    // pane is open by definition and stays so.
    [AvaloniaTest]
    public async Task Each_project_opens_with_the_pane_as_it_left_it_unless_opened_from_the_list()
    {
        string closedOne = await CreateClosedProjectAsync("pane-closed");
        string openOne = await CreateClosedProjectAsync("pane-open");
        string fresh = await CreateClosedProjectAsync("pane-fresh");
        string closedOneFormat = await File.ReadAllTextAsync(closedOne);
        // As projects kept before they remembered the pane, or never shown: no record yet. (Creating them showed them.)
        foreach (string file in new[] { closedOne, openOne, fresh })
            File.Delete(ProjectViewState.GetPath(file));

        ViewConfig.IsProjectListExpanded.Value = true;
        await OpenElsewhereAsync(closedOne);
        Assert.That(List.IsExpanded.Value, Is.True, "With no record, a project opens with the pane as last used.");
        List.IsExpanded.Value = false;
        await OpenElsewhereAsync(openOne);
        Assert.That(List.IsExpanded.Value, Is.False, "With no record, a project opens with the pane as last used.");
        List.IsExpanded.Value = true;

        await OpenElsewhereAsync(closedOne);
        Assert.Multiple(() =>
        {
            Assert.That(List.IsExpanded.Value, Is.False);
            Assert.That(List.ShowsPane.Value, Is.False);
            Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.False, "The setting keeps the state last used.");
        });
        await OpenElsewhereAsync(openOne);
        Assert.That(List.ShowsPane.Value, Is.True);

        // A project never toggled records the state it leaves the pane in.
        await OpenElsewhereAsync(fresh);
        Assert.That(ProjectViewState.FindProjectListExpanded(fresh), Is.Null);
        await OpenElsewhereAsync(closedOne);
        Assert.That(ProjectViewState.FindProjectListExpanded(fresh), Is.True);

        // Unloaded in the background, as an idle project is, and read again from its file: still closed. The
        // record is on disk, so it also outlasts the app.
        await OpenElsewhereAsync(openOne);
        Assert.That(await TestShell.Project.TryCloseProjectAsync(
            Registry.Find(closedOne)!.Project, ProjectService.ProjectCloseIntent.SaveChanges), Is.True);
        Assert.That(Registry.Find(closedOne), Is.Null);
        Assert.That(ProjectViewState.FindProjectListExpanded(closedOne), Is.False);
        await OpenElsewhereAsync(closedOne);
        Assert.That(List.ShowsPane.Value, Is.False);

        // Selected in the list, the project shows with the pane open, and remembers that.
        await OpenElsewhereAsync(openOne);
        await SelectAsync(closedOne);
        Assert.Multiple(() =>
        {
            Assert.That(List.IsExpanded.Value, Is.True);
            Assert.That(List.ShowsPane.Value, Is.True);
            Assert.That(ProjectViewState.FindProjectListExpanded(closedOne), Is.True);
        });

        // The scene the project shows is kept beside the pane's state, not instead of it.
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        string state = await File.ReadAllTextAsync(ProjectViewState.GetPath(closedOne));
        string project = await File.ReadAllTextAsync(closedOne);
        Assert.Multiple(() =>
        {
            Assert.That(state, Does.Contain("selected-scene"));
            Assert.That(ProjectViewState.FindProjectListExpanded(closedOne), Is.True);
            Assert.That(project, Is.EqualTo(closedOneFormat), "The project file is left as it was.");
        });

        // From the start screen, the pane does not come in as last used on the way to the project's own state.
        ProjectViewState.SaveProjectListExpanded(closedOne, false);
        List.IsExpanded.Value = true;
        var seen = new List<bool>();
        using (List.ShowsPane.Subscribe(seen.Add))
            await OpenElsewhereAsync(closedOne);
        Assert.That(seen, Is.EqualTo(new[] { false }));
    }

    // Narrower than AutoHideWidth, the window hides the pane and keeps the choice; wider again, the pane comes back.
    [AvaloniaTest]
    public async Task A_narrow_window_hides_the_pane_and_keeps_the_choice()
    {
        await TestShell.OpenNewSceneEditorAsync("narrow");
        string file = Registry.ActiveSession.Value!.FilePath!;
        ViewConfig.IsProjectListExpanded.Value = true;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1200, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border pane = list.FindControl<Border>("pane")!;
            Control editor = view.FindControl<Control>("EditorHost")!;
            Assert.That(list.Bounds.Width, Is.EqualTo(257));

            window.Width = ProjectListViewModel.AutoHideWidth - 1;
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(pane.IsVisible, Is.False, "Narrow, the pane steps aside.");
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.Zero);
                Assert.That(editor.Bounds.Width, Is.EqualTo(ProjectListViewModel.AutoHideWidth - 1));
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.True, "The choice is kept.");
                Assert.That(ProjectViewState.FindProjectListExpanded(file), Is.Not.False, "The project's record is kept.");
            });

            window.Width = ProjectListViewModel.AutoHideWidth;
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(pane.IsVisible, Is.True, "Wide enough again, the pane comes back.");
                Assert.That(list.Bounds.Width, Is.EqualTo(257));
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.EqualTo(257));
            });

            // Closed while wide, it stays closed through narrowing and widening.
            List.IsExpanded.Value = false;
            await SettlePaneAsync(list);
            window.Width = 640;
            await SettlePaneAsync(list);
            window.Width = 1200;
            await SettlePaneAsync(list);
            Assert.That(pane.IsVisible, Is.False);
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A window that opens narrow shows the pane hidden at once rather than closing it in front of the user.
    [AvaloniaTest]
    public async Task A_window_opening_narrow_hides_the_pane_at_once()
    {
        await TestShell.OpenNewSceneEditorAsync("narrow-at-start");
        ViewConfig.IsProjectListExpanded.Value = true;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 640, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            Border pane = view.GetVisualDescendants().OfType<ProjectListView>().Single().FindControl<Border>("pane")!;
            Assert.Multiple(() =>
            {
                Assert.That(pane.IsVisible, Is.False);
                Assert.That(pane.IsSet(Layoutable.WidthProperty), Is.False, "It does not slide closed.");
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Narrow, the toggle opens the pane over the editor instead of beside it, and leaves the choice and the project's
    // record alone. A click outside it or Escape closes it, and so does the toggle.
    [AvaloniaTest]
    public async Task In_a_narrow_window_the_toggle_opens_the_pane_over_the_editor()
    {
        await TestShell.OpenNewSceneEditorAsync("overlay");
        string file = Registry.ActiveSession.Value!.FilePath!;
        List.IsExpanded.Value = false;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 800, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border pane = list.FindControl<Border>("pane")!;
            Control editor = view.FindControl<Control>("EditorHost")!;
            Control scrim = view.FindControl<Control>("ProjectListScrim")!;
            Button toggle = view.FindControl<Button>("ProjectListToggle")!;

            async Task OpenAsync()
            {
                HeadlessTestHelpers.Click(toggle);
                await SettlePaneAsync(list);
                Assert.Multiple(() =>
                {
                    Assert.That(pane.IsVisible, Is.True);
                    Assert.That(pane.Bounds.Width, Is.EqualTo(257));
                    Assert.That(scrim.IsVisible, Is.True, "The editor dims behind the pane.");
                    Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.Zero, "The pane takes no width.");
                    Assert.That(editor.Bounds.Width, Is.EqualTo(800));
                    Assert.That(toggle.Classes, Does.Contain("expanded"));
                    Assert.That(ToolTip.GetTip(toggle), Is.EqualTo(Strings.ProjectList_Collapse));
                    Assert.That(List.IsExpanded.Value, Is.False, "The overlay is not the choice.");
                    Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.False);
                    Assert.That(ProjectViewState.FindProjectListExpanded(file), Is.Not.True);
                });
            }

            void AssertClosed(string how)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(pane.IsVisible, Is.False, how);
                    Assert.That(scrim.IsVisible, Is.False, how);
                    Assert.That(toggle.Classes, Does.Not.Contain("expanded"));
                    Assert.That(List.IsExpanded.Value, Is.False);
                });
            }

            await OpenAsync();
            // A click on the pane itself keeps it open.
            HeadlessTestHelpers.Click(pane, new Point(128, 16));
            Assert.That(List.IsOverlayOpen.Value, Is.True, "A click on the pane keeps it open.");

            HeadlessTestHelpers.Click(scrim, new Point(600, 300));
            await SettlePaneAsync(list);
            AssertClosed("A click outside closes it.");

            await OpenAsync();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await SettlePaneAsync(list);
            AssertClosed("Escape closes it.");

            await OpenAsync();
            HeadlessTestHelpers.Click(toggle);
            await SettlePaneAsync(list);
            AssertClosed("The toggle closes it.");

            // Open while the window widens, the overlay closes and the pane is as chosen: closed.
            await OpenAsync();
            window.Width = 1200;
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(List.IsOverlayOpen.Value, Is.False);
                Assert.That(pane.IsVisible, Is.False);
                Assert.That(scrim.IsVisible, Is.False);
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Escape closes the topmost thing: with the command palette open over the overlay, the first Escape closes the
    // palette and leaves the overlay, the second closes the overlay.
    [AvaloniaTest]
    public async Task Escape_closes_the_command_palette_before_the_overlay_beneath_it()
    {
        await TestShell.OpenNewSceneEditorAsync("overlay-palette");
        List.IsExpanded.Value = false;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 800, Height = 700 };
        CommandPaletteViewModel palette = TestShell.MainViewModel.CommandPalette;
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border pane = list.FindControl<Border>("pane")!;
            HeadlessTestHelpers.Click(view.FindControl<Button>("ProjectListToggle")!);
            await SettlePaneAsync(list);
            Assert.That(List.IsOverlayOpen.Value, Is.True);

            palette.Open();
            HeadlessTestHelpers.Settle();
            TextBox query = view.GetVisualDescendants().OfType<CommandPaletteView>().Single()
                .FindControl<TextBox>("QueryTextBox")!;
            Assert.That(query.IsFocused, Is.True, "The palette takes the focus.");

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(palette.IsOpen.Value, Is.False, "The first Escape closes the palette.");
                Assert.That(List.IsOverlayOpen.Value, Is.True, "The overlay beneath it stays.");
            });

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(List.IsOverlayOpen.Value, Is.False, "The second Escape closes the overlay.");
                Assert.That(pane.IsVisible, Is.False);
            });
        }
        finally
        {
            palette.Close();
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static bool Hits(Window window, Visual target, Point point)
        => window.InputHitTest(point) is Visual hit && (hit == target || target.IsVisualAncestorOf(hit));

    // The pane's edge follows a drag of the grip over its divider, the editor beside it following, between the
    // narrowest and the widest the list gets. The width is kept in the settings once the button is up, and a window
    // that leaves less room shows the list narrower without changing what is kept.
    [AvaloniaTest]
    public async Task Dragging_the_edge_resizes_the_pane_and_keeps_the_width_in_the_settings()
    {
        await TestShell.OpenNewSceneEditorAsync("resize");
        ViewConfig.IsProjectListExpanded.Value = true;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1400, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border pane = list.FindControl<Border>("pane")!;
            Border grip = list.FindControl<Border>("resizeGrip")!;
            Control editor = view.FindControl<Control>("EditorHost")!;
            const double y = 300;
            TimelineTestHost.WaitForHitTest(window, grip, new Point(256.5, y));
            Assert.Multiple(() =>
            {
                Assert.That(
                    Enumerable.Range(248, 20).Select(x => x + 0.5).Where(x => Hits(window, grip, new Point(x, y))),
                    Is.EqualTo(new[] { 253.5, 254.5, 255.5, 256.5 }),
                    "The grip takes the divider and the 3 px of the list before it.");
                Assert.That(Hits(window, pane, new Point(252.5, y)), Is.True, "The list keeps the rest of its edge.");
                Assert.That(list.Bounds.Width, Is.EqualTo(257), "The grip adds no width to the pane.");
            });

            window.MouseDown(new Point(256.5, y), MouseButton.Left);
            window.MouseMove(new Point(356.5, y), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(list.Bounds.Width, Is.EqualTo(357), "The edge follows the pointer.");
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.EqualTo(357), "The editor follows the edge.");
                Assert.That(editor.Bounds.Width, Is.EqualTo(1400 - 357));
                Assert.That(pane.IsSet(Layoutable.WidthProperty), Is.False, "A drag is not the pane opening or closing.");
                Assert.That(ViewConfig.ProjectListWidth.Value, Is.EqualTo(256), "The width is kept once the button is up.");
            });

            window.MouseMove(new Point(900, y), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            Assert.That(list.Bounds.Width, Is.EqualTo(ProjectListViewModel.MaxPaneWidth + 1), "It stops at its widest.");

            // Between the narrowest width and the one that closes the pane, the edge waits at the narrowest.
            window.MouseMove(new Point(120, y), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(list.Bounds.Width, Is.EqualTo(ProjectListViewModel.MinPaneWidth + 1), "It stops at its narrowest.");
                Assert.That(List.IsExpanded.Value, Is.True);
            });

            window.MouseMove(new Point(300.5, y), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(300.5, y), MouseButton.Left);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(ViewConfig.ProjectListWidth.Value, Is.EqualTo(300));
                Assert.That(list.Bounds.Width, Is.EqualTo(301));
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.EqualTo(301));
            });

            // A window that leaves the editor too little beside the list shows the list narrower. A press on the
            // grip that does not move the edge, the pointer going along it or pulling it against that limit, keeps
            // what was dragged, and the list is as wide again once the window is.
            window.Width = 1040;
            await SettlePaneAsync(list);
            Assert.That(list.Bounds.Width, Is.EqualTo(1040 - 768 + 1));
            TimelineTestHost.WaitForHitTest(window, grip, new Point(272.5, y + 20));
            window.MouseDown(new Point(272.5, y + 20), MouseButton.Left);
            window.MouseMove(new Point(272.5, y + 60), RawInputModifiers.LeftMouseButton);
            window.MouseMove(new Point(400.5, y + 60), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(400.5, y + 60), MouseButton.Left);
            HeadlessTestHelpers.Render();
            Assert.That(ViewConfig.ProjectListWidth.Value, Is.EqualTo(300));
            window.Width = 1400;
            await SettlePaneAsync(list);
            Assert.That(list.Bounds.Width, Is.EqualTo(301));

            // The pane still opens and closes as wide as it was dragged.
            Button toggle = view.FindControl<Button>("ProjectListToggle")!;
            HeadlessTestHelpers.Click(toggle);
            await SettlePaneAsync(list);
            Assert.That(list.Bounds.Width, Is.Zero);
            HeadlessTestHelpers.Click(toggle);
            await SettlePaneAsync(list);
            Assert.That(list.Bounds.Width, Is.EqualTo(301));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Dragged on well past its narrowest, the pane closes instead of staying a sliver, and the rest of the drag does
    // nothing. The width from before the drag is kept, so the title-bar toggle opens the pane at a width that can be
    // dragged again.
    [AvaloniaTest]
    public async Task Dragging_the_edge_well_past_the_narrowest_closes_the_pane_and_the_toggle_opens_it_as_wide_as_before()
    {
        await TestShell.OpenNewSceneEditorAsync("resize-close");
        string file = Registry.ActiveSession.Value!.FilePath!;
        ViewConfig.IsProjectListExpanded.Value = true;
        ViewConfig.ProjectListWidth.Value = 300;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1400, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border pane = list.FindControl<Border>("pane")!;
            Border grip = list.FindControl<Border>("resizeGrip")!;
            Control editor = view.FindControl<Control>("EditorHost")!;
            Button toggle = view.FindControl<Button>("ProjectListToggle")!;
            const double y = 300;
            Assert.That(list.Bounds.Width, Is.EqualTo(301), "The pane comes as wide as the settings keep it.");
            TimelineTestHost.WaitForHitTest(window, grip, new Point(300.5, y));

            // Up to the width that closes it, the pane stays open at its narrowest.
            window.MouseDown(new Point(300.5, y), MouseButton.Left);
            window.MouseMove(new Point(300.5 - 300 + ProjectListViewModel.CollapseWidth, y), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(List.IsExpanded.Value, Is.True);
                Assert.That(list.Bounds.Width, Is.EqualTo(ProjectListViewModel.MinPaneWidth + 1));
            });

            window.MouseMove(new Point(300.5 - 300 + ProjectListViewModel.CollapseWidth - 1, y), RawInputModifiers.LeftMouseButton);
            Assert.Multiple(() =>
            {
                Assert.That(List.IsExpanded.Value, Is.False, "A step further closes the pane.");
                Assert.That(grip.IsVisible, Is.True, "The grip keeps the pointer until the button is up.");
            });
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(pane.IsVisible, Is.False);
                Assert.That(list.Bounds.Width, Is.Zero);
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.Zero);
                Assert.That(editor.Bounds.Width, Is.EqualTo(1400));
            });

            // Dragged back out, it stays closed: the title bar opens it.
            window.MouseMove(new Point(400, y), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            Assert.That(List.IsExpanded.Value, Is.False);
            window.MouseUp(new Point(400, y), MouseButton.Left);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(pane.IsVisible, Is.False);
                Assert.That(grip.IsVisible, Is.False, "Closed, nothing at the window's edge takes the pointer.");
                Assert.That(ViewConfig.ProjectListWidth.Value, Is.EqualTo(300), "The width from before the drag is kept.");
                Assert.That(ViewConfig.IsProjectListExpanded.Value, Is.False, "Closed by a drag is closed as by the toggle.");
                Assert.That(ProjectViewState.FindProjectListExpanded(file), Is.False);
            });

            HeadlessTestHelpers.Click(toggle);
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(List.IsExpanded.Value, Is.True);
                Assert.That(list.Bounds.Width, Is.EqualTo(301), "It opens as wide as before the drag.");
                Assert.That(grip.IsVisible, Is.True);
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Over the editor, as in a narrow window, the edge drags the same way: the pane takes no width of the editor's
    // at any width, a press on the grip is not a click outside the pane, and a drag that closes it closes the overlay
    // and leaves the choice alone.
    [AvaloniaTest]
    public async Task In_a_narrow_window_dragging_the_edge_resizes_and_closes_the_overlay()
    {
        await TestShell.OpenNewSceneEditorAsync("resize-overlay");
        List.IsExpanded.Value = false;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 800, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border pane = list.FindControl<Border>("pane")!;
            Border grip = list.FindControl<Border>("resizeGrip")!;
            Control editor = view.FindControl<Control>("EditorHost")!;
            const double y = 300;
            HeadlessTestHelpers.Click(view.FindControl<Button>("ProjectListToggle")!);
            await SettlePaneAsync(list);
            TimelineTestHost.WaitForHitTest(window, grip, new Point(256.5, y));

            window.MouseDown(new Point(256.5, y), MouseButton.Left);
            window.MouseMove(new Point(406.5, y), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(406.5, y), MouseButton.Left);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(List.IsOverlayOpen.Value, Is.True, "A press on the grip is not a click outside the pane.");
                Assert.That(pane.Bounds.Width, Is.EqualTo(407));
                Assert.That(ViewConfig.ProjectListWidth.Value, Is.EqualTo(406));
                Assert.That(editor.TranslatePoint(default, view)!.Value.X, Is.Zero, "The pane takes no width.");
                Assert.That(editor.Bounds.Width, Is.EqualTo(800));
            });

            TimelineTestHost.WaitForHitTest(window, grip, new Point(406.5, y + 20));
            window.MouseDown(new Point(406.5, y + 20), MouseButton.Left);
            window.MouseMove(new Point(60, y + 20), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(60, y + 20), MouseButton.Left);
            await SettlePaneAsync(list);
            Assert.Multiple(() =>
            {
                Assert.That(List.IsOverlayOpen.Value, Is.False, "The drag closes the overlay.");
                Assert.That(pane.IsVisible, Is.False);
                Assert.That(List.IsExpanded.Value, Is.False, "The overlay is not the choice.");
                Assert.That(ViewConfig.ProjectListWidth.Value, Is.EqualTo(406));
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A width the settings hold out of range, as from a file edited by hand, shows within the range.
    [AvaloniaTest]
    public void A_width_out_of_range_in_the_settings_shows_within_the_range()
    {
        // No window limits the list here, whatever an earlier test's window left behind.
        List.WindowWidth.Value = double.PositiveInfinity;
        Assert.That(List.PaneWidth.Value, Is.EqualTo(ProjectListViewModel.DefaultPaneWidth));
        ViewConfig.ProjectListWidth.Value = 10;
        Assert.That(List.PaneWidth.Value, Is.EqualTo(ProjectListViewModel.MinPaneWidth));
        ViewConfig.ProjectListWidth.Value = 5000;
        Assert.That(List.PaneWidth.Value, Is.EqualTo(ProjectListViewModel.MaxPaneWidth));
        ViewConfig.ProjectListWidth.Value = double.NaN;
        Assert.That(List.PaneWidth.Value, Is.EqualTo(ProjectListViewModel.DefaultPaneWidth));
    }

    // Switching between loaded projects never passes through the start screen, so the pane does not blink.
    [AvaloniaTest]
    public async Task Switching_projects_keeps_the_pane_open_throughout()
    {
        string first = await CreateClosedProjectAsync("steady-a");
        string second = await CreateClosedProjectAsync("steady-b");
        ViewConfig.IsProjectListExpanded.Value = true;
        await SelectAsync(first);
        await SelectAsync(second);
        var seen = new List<bool>();
        using (List.ShowsPane.Subscribe(seen.Add))
        {
            await SelectAsync(first);
            await SelectAsync(second);
        }

        Assert.That(seen, Is.EqualTo(new[] { true }), "The pane stays open while switching.");
        Assert.That(List.ShowsPane.Value, Is.True);
    }

    // The rows below a project that comes in at the top move down instead of jumping. Rows the list changed while the
    // pane was hidden go straight to their place when it shows again.
    [AvaloniaTest]
    public async Task Rows_move_down_when_a_project_comes_in_at_the_top_and_jump_after_the_pane_was_hidden()
    {
        string first = await CreateClosedProjectAsync("motion-first");
        string second = await CreateClosedProjectAsync("motion-second");
        // An open project shows the pane.
        await SelectAsync(first);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListBox list = view.FindControl<ListBox>("projectList")!;
            ListBoxItem Row(string file) => list.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(item => ((RecentProjectItem)item.DataContext!).FullName == file);
            Assert.That(Shown(), Is.EqualTo(new[] { second, first }));
            ListBoxItem[] displaced = [Row(second), Row(first)];
            await UntilMoving(displaced);
            double[] before = [.. displaced.Select(row => row.Bounds.Y)];

            string added = Path.Combine(Path.GetDirectoryName(first)!, "motion-added.bep");
            ViewConfig.UpdateRecentProject(added);
            await HeadlessTestHelpers.WaitUntilAsync(() => Shown()[0] == added);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(displaced[0].Bounds.Y, Is.GreaterThan(before[0]));
                Assert.That(displaced[1].Bounds.Y, Is.GreaterThan(before[1]));
                Assert.That(displaced.Where(Beutl.Controls.ImplicitMotion.IsActive), Is.EquivalentTo(displaced),
                    "A row jumped down instead of moving.");
            });

            await UntilMoving(displaced);
            ViewConfig.IsProjectListExpanded.Value = false;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return !view.FindControl<Border>("pane")!.IsVisible;
            }, message: "The pane did not close.");
            ViewConfig.RecentProjects.Remove(added);
            await HeadlessTestHelpers.WaitUntilAsync(() => !Shown().Contains(added));
            ViewConfig.IsProjectListExpanded.Value = true;
            Assert.That(displaced.Where(Beutl.Controls.ImplicitMotion.IsActive), Is.Empty,
                "A row would move from where it was before the pane closed.");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Projects stay where they are, but the hosted repositories are listed by when each was updated.
    [AvaloniaTest]
    public async Task A_hosted_repository_that_moves_up_fades_in_while_the_row_it_passed_moves_down()
    {
        await SelectAsync(await CreateClosedProjectAsync("motion-hosted"));
        Guid passed = Guid.NewGuid();
        Guid updated = Guid.NewGuid();
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            Show(HostedRepository("Passed", passed, 1), HostedRepository("Updated", updated, 2));
            window.Show();
            HeadlessTestHelpers.Render();
            ListBox list = view.FindControl<ListBox>("projectList")!;
            ListBoxItem Row(Guid repository) => list.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(item => item.DataContext is RecentProjectItem project && project.UnclonedRepositoryId == repository);
            ListBoxItem passedRow = Row(passed);
            await UntilMoving(passedRow);
            double before = passedRow.Bounds.Y;

            Show(HostedRepository("Passed", passed, 1), HostedRepository("Updated", updated, 0));
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(passedRow.Bounds.Y, Is.GreaterThan(before));
                Assert.That(Beutl.Controls.ImplicitMotion.IsActive(passedRow), Is.True, "The row jumped down instead of moving.");
                Assert.That(Row(updated).Opacity, Is.LessThan(1), "The entry that moved did not fade in where it landed.");
            });
        }
        finally
        {
            Show();
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        static void Show(params GitRepositorySummary[] repositories)
            => List.Feed.ShowHostedRepositories(repositories, new Dictionary<string, Guid>(StringComparer.Ordinal));
    }

    private static Task UntilMoving(params ListBoxItem[] rows) => HeadlessTestHelpers.WaitUntilAsync(() =>
    {
        HeadlessTestHelpers.Render();
        return rows.All(Beutl.Controls.ImplicitMotion.IsActive);
    }, message: "The rows did not start moving with their layout.");

    [AvaloniaTest]
    public async Task The_context_menu_removes_an_entry_unless_the_close_is_vetoed()
    {
        string first = await CreateClosedProjectAsync("menu-first");
        string second = await CreateClosedProjectAsync("menu-second");
        ViewConfig.IsProjectListExpanded.Value = true;
        await SelectAsync(first);
        await SelectAsync(second);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        int vetoes = 0;
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> veto = (context, _) =>
        {
            if (context.Kind != ProjectService.ProjectCloseKind.Close)
                return Task.CompletedTask;
            vetoes++;
            throw new ProjectCloseAbortedException("Vetoed.");
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListBox list = view.FindControl<ListBox>("projectList")!;
            ListBoxItem Row(string file) => list.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(item => ((RecentProjectItem)item.DataContext!).FullName == file);
            Assert.That(Row(first).GetVisualDescendants().OfType<Button>(), Is.Empty, "An entry has no inline buttons.");

            // A right click opens the menu of the entry without selecting it, which would switch projects.
            Point onFirst = HeadlessTestHelpers.Center(Row(first), window);
            window.MouseDown(onFirst, MouseButton.Right);
            window.MouseUp(onFirst, MouseButton.Right);
            HeadlessTestHelpers.Render();
            var menu = (FAMenuFlyout)Row(first).ContextFlyout!;
            Assert.Multiple(() =>
            {
                Assert.That(menu.IsOpen, Is.True);
                Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(second)));
                Assert.That(Registry.ActiveSession.Value!.IsAt(second), Is.True);
            });

            FAMenuFlyoutItem remove = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.ProjectList_Remove);

            TestShell.Project.ClosingPreparing += veto;
            remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            await HeadlessTestHelpers.WaitUntilAsync(() => vetoes > 0);
            HeadlessTestHelpers.Settle(5);
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Find(first), Is.Not.Null, "A vetoed close keeps the project loaded.");
                Assert.That(Shown(), Is.EqualTo(new[] { second, first }));
            });

            TestShell.Project.ClosingPreparing -= veto;
            menu.ShowAt(Row(first));
            HeadlessTestHelpers.Render();
            remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            await HeadlessTestHelpers.WaitUntilAsync(() => !Shown().Contains(first));
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Find(first), Is.Null, "The project was closed.");
                Assert.That(ViewConfig.RecentProjects, Has.No.Member(first));
                Assert.That(Registry.ActiveSession.Value!.IsAt(second), Is.True);
            });
        }
        finally
        {
            TestShell.Project.ClosingPreparing -= veto;
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task F2_renames_the_focused_entry_and_not_the_open_one()
    {
        string first = await CreateClosedProjectAsync("f2-first");
        string second = await CreateClosedProjectAsync("f2-second");
        ViewConfig.IsProjectListExpanded.Value = true;
        await SelectAsync(first);
        await SelectAsync(second);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        var asked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ProjectDiskRename rename = TestShell.MainViewModel.ProjectDiskRename;
        rename.PromptNewNameAsync = target =>
        {
            asked.TrySetResult(target.ProjectFile);
            return Task.FromResult<string?>(null);
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListBoxItem row = view.FindControl<ListBox>("projectList")!.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(item => (item.DataContext as RecentProjectItem)?.FullName == first);
            Assert.That(row.Focus(), Is.True);

            window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);

            Assert.That(await asked.Task.WaitAsync(TestLimits.Hang), Is.EqualTo(first));
        }
        finally
        {
            rename.PromptNewNameAsync = null;
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_header_buttons_create_and_open_a_project()
    {
        ViewConfig.IsProjectListExpanded.Value = true;
        // Beside the start screen there is no pane.
        await SelectAsync(await CreateClosedProjectAsync("header"));
        int created = 0;
        int opened = 0;
        using IDisposable create = TestShell.MainViewModel.MenuBar.CreateNewProject.Subscribe(() =>
        {
            created++;
            return Task.CompletedTask;
        });
        using IDisposable open = TestShell.MainViewModel.MenuBar.OpenProject.Subscribe(() =>
        {
            opened++;
            return Task.CompletedTask;
        });
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Button createButton = view.FindControl<Button>("createNewButton")!;
            Button openButton = view.FindControl<Button>("openButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(ToolTip.GetTip(createButton), Is.EqualTo(Strings.CreateNewProject));
                Assert.That(AutomationProperties.GetName(createButton), Is.EqualTo(Strings.CreateNewProject));
                Assert.That(ToolTip.GetTip(openButton), Is.EqualTo(Strings.OpenProject));
                Assert.That(AutomationProperties.GetName(openButton), Is.EqualTo(Strings.OpenProject));
                // In the header row, right of its title.
                Assert.That(createButton.TranslatePoint(default, view)!.Value.Y, Is.LessThan(40));
                Visual column = openButton.GetVisualAncestors().OfType<DockPanel>().First();
                Assert.That(openButton.TranslatePoint(new Point(openButton.Bounds.Width, 0), column)!.Value.X, Is.LessThanOrEqualTo(column.Bounds.Width));
                Assert.That(createButton.TranslatePoint(default, column)!.Value.X, Is.GreaterThan(column.Bounds.Width / 2));
            });

            HeadlessTestHelpers.Click(createButton);
            HeadlessTestHelpers.Click(openButton);
            Assert.Multiple(() =>
            {
                Assert.That(created, Is.EqualTo(1));
                Assert.That(opened, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Entries_keep_their_places_and_one_new_to_the_list_comes_first()
    {
        string a = await CreateClosedProjectAsync("order-a");
        string b = await CreateClosedProjectAsync("order-b");
        string c = await CreateClosedProjectAsync("order-c");
        Assert.That(Shown(), Is.EqualTo(new[] { c, b, a }));

        var changes = new List<NotifyCollectionChangedAction>();
        NotifyCollectionChangedEventHandler onChanged = (_, e) => changes.Add(e.Action);
        ((INotifyCollectionChanged)List.Items).CollectionChanged += onChanged;
        await SelectAsync(a);
        await SelectAsync(b);
        ((INotifyCollectionChanged)List.Items).CollectionChanged -= onChanged;
        Assert.Multiple(() =>
        {
            Assert.That(Shown(), Is.EqualTo(new[] { c, b, a }));
            Assert.That(changes, Is.Empty, "Switching takes no entry out, not even for a moment.");
            Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(b)));
            Assert.That(ViewConfig.RecentProjects, Is.EqualTo(new[] { b, a, c }), "The start screen lists them by last use.");
        });

        string d = await CreateClosedProjectAsync("order-d");
        Assert.That(Shown(), Is.EqualTo(new[] { d, c, b, a }));

        // Removed from the list, a project is new to it when it is opened again.
        Assert.That(await List.RemoveAsync(Entry(b)), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.That(Shown(), Is.EqualTo(new[] { d, c, a }));
        await OpenElsewhereAsync(b);
        Assert.That(Shown(), Is.EqualTo(new[] { b, d, c, a }));
    }

    [AvaloniaTest]
    public async Task The_order_is_the_same_at_the_next_start()
    {
        string a = await CreateClosedProjectAsync("start-a");
        string b = await CreateClosedProjectAsync("start-b");
        string c = await CreateClosedProjectAsync("start-c");
        await SelectAsync(a);
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        JsonObject settings = CoreSerializer.SerializeToJsonObject(ViewConfig);

        Assert.That(ShownAtStart(settings), Is.EqualTo(new[] { c, b, a }));

        // Settings of a version that listed the projects by last use have no order yet, and the list starts from that one.
        settings.Remove(nameof(ViewConfig.ProjectListOrder));
        Assert.That(ShownAtStart(settings), Is.EqualTo(new[] { a, c, b }));

        static string[] ShownAtStart(JsonObject settings)
        {
            var config = new ViewConfig();
            CoreSerializer.PopulateFromJsonObject(config, settings);
            using var list = new ProjectListViewModel(TestShell.Project, config, TestShell.MainViewModel.MenuBar);
            return [.. list.Items.Select(item => item.FullName)];
        }
    }

    // Every change to the settings saves them. The window makes its list as it opens, and must open even so.
    [AvaloniaTest]
    public void Projects_are_listed_when_their_order_cannot_be_saved()
    {
        string[] files = [.. new[] { "a.bep", "b.bep" }.Select(name => Path.Combine(Path.GetTempPath(), "beutl-unsaved-order", name))];
        var config = new ViewConfig();
        config.RecentProjects.AddRange(files);
        config.ProjectListOrder.CollectionChanged += (_, _) => throw new IOException("The settings cannot be saved.");

        using var list = new ProjectListViewModel(TestShell.Project, config, TestShell.MainViewModel.MenuBar);

        Assert.That(list.Items.Select(item => item.FullName), Is.EqualTo(files));
    }

    // The project that is opened can be anywhere in the list, not only at the top.
    [AvaloniaTest]
    public async Task The_row_of_an_opened_project_comes_into_view_also_when_the_pane_was_hidden()
    {
        string top = await CreateClosedProjectAsync("view-top");
        string bottom = await CreateClosedProjectAsync("view-bottom");
        string folder = Path.GetDirectoryName(top)!;
        ViewConfig.RecentProjects.Clear();
        HeadlessTestHelpers.Settle();
        ViewConfig.RecentProjects.AddRange(
            [top, .. Enumerable.Range(0, 40).Select(i => Path.Combine(folder, $"between-{i}.bep")), bottom]);
        HeadlessTestHelpers.Settle();
        await OpenElsewhereAsync(top);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 400 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Border pane = view.FindControl<Border>("pane")!;
            ListBox list = view.FindControl<ListBox>("projectList")!;
            Assert.That((IsInView(top), IsInView(bottom)), Is.EqualTo((true, false)));

            await OpenElsewhereAsync(bottom);
            HeadlessTestHelpers.Render();
            Assert.That((IsInView(top), IsInView(bottom)), Is.EqualTo((false, true)));

            // From the start screen, which hides the pane.
            await TestShell.Project.CloseProjectAsync();
            await SettlePaneAsync(view);
            Assert.That(pane.IsVisible, Is.False);
            await OpenElsewhereAsync(top);
            await SettlePaneAsync(view);
            Assert.That((IsInView(top), IsInView(bottom)), Is.EqualTo((true, false)));

            // With the pane closed throughout, and opened only afterwards.
            List.IsExpanded.Value = false;
            await SettlePaneAsync(view);
            ProjectViewState.SaveProjectListExpanded(bottom, false);
            await OpenElsewhereAsync(bottom);
            await SettlePaneAsync(view);
            Assert.That(pane.IsVisible, Is.False);
            List.IsExpanded.Value = true;
            await SettlePaneAsync(view);
            Assert.That((IsInView(top), IsInView(bottom)), Is.EqualTo((false, true)));

            bool IsInView(string file)
                => list.GetRealizedContainers().SingleOrDefault(row => ((RecentProjectItem)row.DataContext!).FullName == file) is { } row
                   && row.TranslatePoint(default, list) is { Y: >= 0 } origin
                   && origin.Y + row.Bounds.Height <= list.Bounds.Height;
        }
        finally
        {
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_renewed_picture_is_read_again_for_its_entry_only()
    {
        string first = await CreateClosedProjectAsync("thumbnail-first");
        string second = await CreateClosedProjectAsync("thumbnail-second");
        using (Bitmap dark = StartScreenCaptureTests.DrawFrame(
            1920, 1080, new SKColor(0x26, 0x32, 0x3B), new SKColor(0x0C, 0x10, 0x14), new SKColor(0xD8, 0xB4, 0x9A)))
        {
            ProjectThumbnailService.Save(dark, first);
            ProjectThumbnailService.Save(dark, second);
        }

        // Listed again, so each entry has read its picture once and no renewal is still on its way.
        ViewConfig.RecentProjects.Clear();
        HeadlessTestHelpers.Settle();
        ViewConfig.RecentProjects.AddRange(new[] { first, second });
        await HeadlessTestHelpers.WaitUntilAsync(
            () => List.Items.Count == 2 && List.Items.All(item => item.Status.Value is not null), TestLimits.Hang);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 400 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            CaptureIfRequested(window, "project-list-thumbnail-before.png");
            RecentProjectItem firstEntry = Entry(first);
            Avalonia.Media.Imaging.Bitmap? firstBefore = firstEntry.Thumbnail.Value;
            Avalonia.Media.Imaging.Bitmap? secondBefore = Entry(second).Thumbnail.Value;
            Assert.That(firstBefore, Is.Not.Null);

            // Saved off the UI thread, as closing a project does.
            using Bitmap frame = StartScreenCaptureTests.DrawFrame(
                1920, 1080, new SKColor(0x4F, 0xB3, 0xD9), new SKColor(0x1E, 0x6A, 0x5B), new SKColor(0xF5, 0xF1, 0xD0));
            await Task.Run(() =>
            {
                ProjectThumbnailService.Save(frame, first);
                TestShell.Project.Sessions.Ledger.PublishThumbnailSaved(first);
            });
            await HeadlessTestHelpers.WaitUntilAsync(
                () => firstEntry.Thumbnail.Value is { } renewed && !ReferenceEquals(renewed, firstBefore),
                TestLimits.Hang);
            HeadlessTestHelpers.Render(5);
            CaptureIfRequested(window, "project-list-thumbnail-after.png");

            Assert.Multiple(() =>
            {
                Assert.That(Entry(first), Is.SameAs(firstEntry), "The entry is kept, and only its picture is read again.");
                Assert.That(firstEntry.HasNoThumbnail.Value, Is.False);
                Assert.That(firstEntry.Thumbnail.Value!.PixelSize.Width, Is.EqualTo(128), "The sidebar holds the picture small.");
                Assert.That(Entry(second).Thumbnail.Value, Is.SameAs(secondBefore), "The other entries are left alone.");
            });
        }
        finally
        {
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    private static void CaptureIfRequested(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("BEUTL_THEME_CAPTURE_DIR") is not null)
            ThemeCaptureTests.Capture(window, name);
    }

    private static GitRepositorySummary HostedRepository(string name, Guid id, int hoursAgo)
        => new(id.ToString("D"), name, $"https://example.invalid/{name}", DateTimeOffset.UtcNow.AddDays(-30),
            DateTimeOffset.UtcNow.AddHours(-hoursAgo));

    [AvaloniaTest]
    public void Media_repositories_are_left_out_of_both_lists()
    {
        Guid media = Guid.NewGuid();
        Guid project = Guid.NewGuid();
        Guid unknown = Guid.NewGuid();
        GitRepositorySummary[] repositories =
        [
            HostedRepository("Media", media, 1) with { Kind = GitRepositoryKinds.Media },
            HostedRepository("Project", project, 2) with { Kind = GitRepositoryKinds.Project },
            HostedRepository("Unknown", unknown, 3),
        ];
        var startScreenItems = new System.Collections.ObjectModel.ObservableCollection<RecentProjectItem>();
        var startScreen = new RecentProjectsFeed(startScreenItems);
        try
        {
            List.Feed.ShowHostedRepositories(repositories, new Dictionary<string, Guid>(StringComparer.Ordinal));
            startScreen.Bind(ViewConfig, TestShell.MainViewModel);
            startScreen.ShowHostedRepositories(repositories, new Dictionary<string, Guid>(StringComparer.Ordinal));

            Assert.Multiple(() =>
            {
                Assert.That(
                    List.Items.Where(item => item.IsRemoteOnly).Select(item => item.UnclonedRepositoryId),
                    Is.EqualTo(new Guid?[] { project, unknown }));
                Assert.That(
                    startScreenItems.Where(item => item.IsRemoteOnly).Select(item => item.UnclonedRepositoryId),
                    Is.EqualTo(new Guid?[] { project, unknown }));
            });
        }
        finally
        {
            startScreen.Dispose();
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
        }
    }

    [AvaloniaTest]
    public void Shared_media_repositories_are_left_out_and_marked_once()
    {
        Guid unknownKind = Guid.NewGuid();
        Guid projectKind = Guid.NewGuid();
        Guid mediaKind = Guid.NewGuid();
        GitRepositorySummary[] repositories =
        [
            HostedRepository("Unknown", unknownKind, 1),
            HostedRepository("Project", projectKind, 2) with { Kind = GitRepositoryKinds.Project },
            HostedRepository("Media", mediaKind, 3) with { Kind = GitRepositoryKinds.Media },
        ];
        var sharedMedia = new HashSet<Guid> { unknownKind, projectKind, mediaKind };
        var marked = new List<Guid>();
        List.Feed.SetRepositoryKindForTesting = id =>
        {
            marked.Add(id);
            return Task.CompletedTask;
        };
        try
        {
            List.Feed.ShowHostedRepositories(repositories, new Dictionary<string, Guid>(StringComparer.Ordinal), sharedMedia);
            List.Feed.ShowHostedRepositories(repositories, new Dictionary<string, Guid>(StringComparer.Ordinal), sharedMedia);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(List.Items.Where(item => item.IsRemoteOnly), Is.Empty);
                Assert.That(marked, Is.EquivalentTo(new[] { unknownKind, projectKind }));
                Assert.That(marked.Count(id => id == unknownKind), Is.EqualTo(1));
                Assert.That(marked.Count(id => id == projectKind), Is.EqualTo(1));
                Assert.That(marked, Does.Not.Contain(mediaKind));
            });
        }
        finally
        {
            List.Feed.SetRepositoryKindForTesting = null;
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
        }
    }

    [AvaloniaTest]
    public async Task A_hosted_repository_is_listed_and_selecting_it_opens_it_as_the_start_screen_does()
    {
        string local = await CreateClosedProjectAsync("hosted-local");
        await SelectAsync(local);
        Guid older = Guid.NewGuid();
        Guid newer = Guid.NewGuid();
        List.Feed.ShowHostedRepositories(
            [HostedRepository("Older cloud project", older, 5), HostedRepository("Newer cloud project", newer, 1)],
            new Dictionary<string, Guid>(StringComparer.Ordinal));
        var opened = new List<Guid>();
        Func<Window, Guid, Task> saved = List.OpenHostedRepositoryAsync;
        List.OpenHostedRepositoryAsync = (_, id) =>
        {
            opened.Add(id);
            return Task.CompletedTask;
        };
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            // After the recent projects, the newest first, as the start screen lists them.
            Assert.Multiple(() =>
            {
                Assert.That(List.Items.Select(item => item.UnclonedRepositoryId), Is.EqualTo(new Guid?[] { null, newer, older }));
                Assert.That(List.Rows, Is.EqualTo(new object[]
                {
                    ProjectListHeading.Own, Entry(local), ProjectListHeading.Cloud, List.Items[1], List.Items[2],
                }));
            });

            List.SelectedItem.Value = List.Items[1];
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(opened, Is.EqualTo(new[] { newer }));
                Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(local)), "The active project stays selected.");
                Assert.That(Registry.ActiveSession.Value!.IsAt(local), Is.True);
            });

            // A listed project cloned from one of them takes its place, labelled as a clone.
            List.Feed.ShowHostedRepositories(
                [HostedRepository("Older cloud project", older, 5), HostedRepository("Newer cloud project", newer, 1)],
                new Dictionary<string, Guid>(StringComparer.Ordinal) { [local] = newer });
            Assert.Multiple(() =>
            {
                Assert.That(List.Items.Select(item => item.UnclonedRepositoryId), Is.EqualTo(new Guid?[] { null, older }));
                Assert.That(Entry(local).IsLocalCopy.Value, Is.True);
            });

            // Without any other place there is nothing to tell apart.
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
            Assert.That(List.Rows, Is.EqualTo(new object[] { Entry(local) }));
        }
        finally
        {
            List.OpenHostedRepositoryAsync = saved;
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_whole_text_of_a_row_selected_or_pointed_at_has_the_color_of_the_selection_in_high_contrast()
    {
        string selected = await CreateClosedProjectAsync("contrast-selected");
        string other = await CreateClosedProjectAsync("contrast-other");
        await SelectAsync(selected);
        Guid id = Guid.NewGuid();
        List.Feed.ShowHostedRepositories(
            [HostedRepository("Cloud project", id, 1)],
            new Dictionary<string, Guid>(StringComparer.Ordinal) { [selected] = id, [other] = id });
        using ThemeVariantScope scope = ThemeVariantScope.Use(ThemeVariant.Light);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        ProjectSyncLine?[] lines =
        [
            null,
            new("Sent", Icon.Checkmark),
            new("New", Icon.ArrowDownload, IsNew: true),
            new("Changed on both", Icon.Warning, IsCaution: true),
        ];
        try
        {
            window.Show();
            foreach (ThemeVariant theme in (ThemeVariant[])[.. ThemePixels.Themes, ThemeVariant.Light])
            {
                Application.Current!.RequestedThemeVariant = theme;
                foreach (ProjectSyncLine? line in lines)
                {
                    // ProjectSyncOverview reads in the background how the projects are, and the list then puts what it says in place
                    // of these lines.
                    using IDisposable keptOnSelected = Keep(Entry(selected), line);
                    using IDisposable keptOnOther = Keep(Entry(other), line);
                    window.MouseMove(new Point(150, 590));
                    HeadlessTestHelpers.Render(2);
                    CaptureIfRequested(window, $"contrast-{theme.Key}-{line?.Text ?? "folder"}");
                    Color name = Name(selected);
                    Color[] texts = Below(selected);
                    Color[] others = Below(other);
                    ListBoxItem otherRow = Row(other);
                    window.MouseMove(otherRow.TranslatePoint(new Point(100, otherRow.Bounds.Height / 2), window)!.Value);
                    HeadlessTestHelpers.Render(2);
                    Color[] pointedAt = Below(other);
                    string context = $"{theme}, {line?.Text ?? "folder"}";
                    Assert.That(otherRow.IsPointerOver, context);
                    Assert.That(texts, Has.Length.GreaterThanOrEqualTo(3), context);
                    if (theme == FluentAvaloniaTheme.HighContrastTheme)
                    {
                        Assert.That(texts, Is.All.EqualTo(name), context);
                        Assert.That(others, Has.None.EqualTo(name), context);
                        Assert.That(Name(other), Is.EqualTo(name), context);
                        Assert.That(pointedAt, Is.All.EqualTo(name), context);
                    }
                    else
                    {
                        Assert.That(texts, Is.EqualTo(others), context);
                        Assert.That(pointedAt, Is.EqualTo(others), context);
                    }
                }
            }
        }
        finally
        {
            Entry(selected).Sync.Value = null;
            Entry(other).Sync.Value = null;
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }

        ListBoxItem Row(string file) =>
            view.GetVisualDescendants().OfType<ListBoxItem>().Single(row => ReferenceEquals(row.DataContext, Entry(file)));

        Color Name(string file) =>
            ColorOf(Row(file).GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == Entry(file).Name));

        // The icon and label of the repository, then the folder or what the line about other computers shows.
        Color[] Below(string file) =>
        [
            .. Row(file).GetVisualDescendants().OfType<DockPanel>().Single().GetVisualDescendants().OfType<Control>()
                .Where(control => control is TextBlock or FluentIcon && control.IsEffectivelyVisible)
                .Select(ColorOf)
        ];

        static Color ColorOf(Control control) => ((ISolidColorBrush)control.GetValue(TextElement.ForegroundProperty)!).Color;

        static IDisposable Keep(RecentProjectItem item, ProjectSyncLine? line) => item.Sync.Subscribe(_ => item.Sync.Value = line);
    }

    private static FAMenuFlyoutItem[] OpenMenu(ListBox list, RecentProjectItem entry, out FAMenuFlyout menu)
    {
        ListBoxItem row = list.GetRealizedContainers().OfType<ListBoxItem>().Single(item => ReferenceEquals(item.DataContext, entry));
        menu = (FAMenuFlyout)row.ContextFlyout!;
        menu.ShowAt(row);
        HeadlessTestHelpers.Render();
        return [.. menu.Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible)];
    }

    private static void Invoke(FAMenuFlyout menu, string text)
    {
        FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>().Single(x => x.Text == text);
        Assert.That(item.IsVisible, Is.True, text);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
    }

    [AvaloniaTest]
    public async Task The_menu_shows_what_suits_the_entry()
    {
        string loaded = await CreateClosedProjectAsync("menu-loaded");
        string notLoaded = await CreateClosedProjectAsync("menu-not-loaded");
        await SelectAsync(loaded);
        Guid remote = Guid.NewGuid();
        List.Feed.ShowHostedRepositories([HostedRepository("Cloud", remote, 1)], new Dictionary<string, Guid>(StringComparer.Ordinal));
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListBox list = view.FindControl<ListBox>("projectList")!;

            string[] Texts(RecentProjectItem entry)
            {
                FAMenuFlyoutItem[] items = OpenMenu(list, entry, out FAMenuFlyout menu);
                string[] texts = [.. items.Select(item => item.Text!)];
                menu.Hide();
                HeadlessTestHelpers.Settle();
                return texts;
            }

            Assert.Multiple(() =>
            {
                Assert.That(Texts(Entry(loaded)), Is.EqualTo(new[]
                {
                    Strings.Open, Strings.ProjectList_CloseProject, Strings.RenameMenu,
                    EditorHostFallback.FileManagerMenuHeader, Strings.ProjectList_CopyPath,
                    Strings.ProjectList_Remove, Strings.DeleteFromDiskMenu,
                }), "A loaded project can be closed, renamed, and deleted from disk too.");
                Assert.That(Texts(Entry(notLoaded)), Is.EqualTo(new[]
                {
                    Strings.Open, Strings.RenameMenu, EditorHostFallback.FileManagerMenuHeader,
                    Strings.ProjectList_CopyPath, Strings.ProjectList_Remove, Strings.DeleteFromDiskMenu,
                }));
                Assert.That(Texts(List.Items.Single(item => item.IsRemoteOnly)), Is.EqualTo(new[]
                {
                    Strings.HostedGit_CloneMenu, Strings.HostedGit_DeleteRepositoryMenu,
                }));
            });
        }
        finally
        {
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Close_project_unloads_it_and_keeps_the_entry_unless_vetoed()
    {
        string first = await CreateClosedProjectAsync("close-first");
        string second = await CreateClosedProjectAsync("close-second");
        await SelectAsync(first);
        await SelectAsync(second);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        int vetoes = 0;
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> veto = (context, _) =>
        {
            if (context.Kind != ProjectService.ProjectCloseKind.Close)
                return Task.CompletedTask;
            vetoes++;
            throw new ProjectCloseAbortedException("Vetoed.");
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListBox list = view.FindControl<ListBox>("projectList")!;

            TestShell.Project.ClosingPreparing += veto;
            OpenMenu(list, Entry(first), out FAMenuFlyout menu);
            Invoke(menu, Strings.ProjectList_CloseProject);
            await HeadlessTestHelpers.WaitUntilAsync(() => vetoes > 0);
            HeadlessTestHelpers.Settle(5);
            Assert.That(Registry.Find(first), Is.Not.Null, "A vetoed close keeps the project loaded.");
            TestShell.Project.ClosingPreparing -= veto;

            OpenMenu(list, Entry(first), out menu);
            Invoke(menu, Strings.ProjectList_CloseProject);
            await HeadlessTestHelpers.WaitUntilAsync(() => Registry.Find(first) is null);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(Shown(), Is.EqualTo(new[] { second, first }), "Closing keeps the entry.");
                Assert.That(ViewConfig.RecentProjects, Has.Member(first));
                Assert.That(Registry.ActiveSession.Value!.IsAt(second), Is.True);
            });

            // Closing the active project leaves the start screen; its entry stays too.
            OpenMenu(list, Entry(second), out menu);
            Invoke(menu, Strings.ProjectList_CloseProject);
            await HeadlessTestHelpers.WaitUntilAsync(() => Registry.Sessions.Count == 0);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(Shown(), Is.EqualTo(new[] { second, first }));
                Assert.That(List.ShowsStartScreen.Value, Is.True);
            });
        }
        finally
        {
            TestShell.Project.ClosingPreparing -= veto;
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Copy_path_puts_the_project_file_on_the_clipboard()
    {
        string file = await CreateClosedProjectAsync("copy-path");
        // Beside the start screen there is no pane.
        await SelectAsync(file);
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            OpenMenu(view.FindControl<ListBox>("projectList")!, Entry(file), out FAMenuFlyout menu);
            Invoke(menu, Strings.ProjectList_CopyPath);
            HeadlessTestHelpers.Settle(5);
            Assert.That(await window.Clipboard!.TryGetTextAsync(), Is.EqualTo(file));
        }
        finally
        {
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Delete_from_disk_deletes_a_project_that_is_not_loaded()
    {
        string kept = await CreateClosedProjectAsync("delete-kept");
        string deleted = await CreateClosedProjectAsync("delete-deleted");
        await SelectAsync(kept);
        ProjectDiskDeletion deletion = TestShell.MainViewModel.ProjectDiskDeletion;
        Func<FAContentDialog, Task<FAContentDialogResult>> savedConfirm = deletion.ConfirmAsync;
        int confirmations = 0;
        deletion.ConfirmAsync = _ =>
        {
            confirmations++;
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            OpenMenu(view.FindControl<ListBox>("projectList")!, Entry(deleted), out FAMenuFlyout menu);
            Invoke(menu, Strings.DeleteFromDiskMenu);
            await HeadlessTestHelpers.WaitUntilAsync(() => !File.Exists(deleted) && !Shown().Contains(deleted), TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(confirmations, Is.EqualTo(1), "It asks first, as the start screen does.");
                Assert.That(Shown(), Is.EqualTo(new[] { kept }));
                Assert.That(Registry.ActiveSession.Value!.IsAt(kept), Is.True);
            });
        }
        finally
        {
            deletion.ConfirmAsync = savedConfirm;
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Delete_from_disk_closes_a_loaded_project_first_and_deletes_nothing_when_the_close_is_vetoed()
    {
        string background = await CreateClosedProjectAsync("delete-loaded-background");
        string active = await CreateClosedProjectAsync("delete-loaded-active");
        await SelectAsync(background);
        await SelectAsync(active);
        ProjectDiskDeletion deletion = TestShell.MainViewModel.ProjectDiskDeletion;
        Func<FAContentDialog, Task<FAContentDialogResult>> savedConfirm = deletion.ConfirmAsync;
        int confirmations = 0;
        bool loadedWhenConfirmed = false;
        deletion.ConfirmAsync = _ =>
        {
            confirmations++;
            loadedWhenConfirmed = Registry.Sessions.Count == 2;
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        int vetoes = 0;
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> veto = (context, _) =>
        {
            if (context.Kind != ProjectService.ProjectCloseKind.Close)
                return Task.CompletedTask;
            vetoes++;
            throw new ProjectCloseAbortedException("Vetoed.");
        };
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListBox list = view.FindControl<ListBox>("projectList")!;

            // A vetoed close deletes nothing and keeps the entry and the project.
            TestShell.Project.ClosingPreparing += veto;
            OpenMenu(list, Entry(background), out FAMenuFlyout menu);
            Invoke(menu, Strings.DeleteFromDiskMenu);
            await HeadlessTestHelpers.WaitUntilAsync(() => vetoes > 0);
            HeadlessTestHelpers.Settle(5);
            TestShell.Project.ClosingPreparing -= veto;
            Assert.Multiple(() =>
            {
                Assert.That(confirmations, Is.EqualTo(1));
                Assert.That(loadedWhenConfirmed, Is.True, "It asks before closing anything.");
                Assert.That(File.Exists(background), Is.True);
                Assert.That(Registry.Find(background), Is.Not.Null);
                Assert.That(Shown(), Is.EqualTo(new[] { active, background }));
            });

            // A project loaded in the background is closed, then deleted; the active one stays.
            OpenMenu(list, Entry(background), out menu);
            Invoke(menu, Strings.DeleteFromDiskMenu);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !File.Exists(background) && !Shown().Contains(background), TestLimits.Hang);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Find(background), Is.Null);
                Assert.That(Registry.ActiveSession.Value!.IsAt(active), Is.True);
            });

            // The active project is closed too, which leaves the start screen.
            OpenMenu(list, Entry(active), out menu);
            Invoke(menu, Strings.DeleteFromDiskMenu);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !File.Exists(active) && !Shown().Contains(active), TestLimits.Hang);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Is.Empty);
                Assert.That(List.ShowsStartScreen.Value, Is.True);
                Assert.That(confirmations, Is.EqualTo(3));
            });
        }
        finally
        {
            TestShell.Project.ClosingPreparing -= veto;
            deletion.ConfirmAsync = savedConfirm;
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Clicking_a_row_switches_to_its_project()
    {
        string first = await CreateClosedProjectAsync("click-first");
        string second = await CreateClosedProjectAsync("click-second");
        ViewConfig.IsProjectListExpanded.Value = true;
        await SelectAsync(first);
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1200, Height = 700 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ListBox list = view.GetVisualDescendants().OfType<ProjectListView>().Single().FindControl<ListBox>("projectList")!;
            ListBoxItem secondRow = list.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(item => ((RecentProjectItem)item.DataContext!).FullName == second);
            Assert.That(list.SelectedItem, Is.SameAs(Entry(first)));

            HeadlessTestHelpers.Click(secondRow);
            await HeadlessTestHelpers.WaitUntilAsync(() => Registry.ActiveSession.Value?.IsAt(second) == true, TestLimits.Hang);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(list.SelectedItem, Is.SameAs(Entry(second)));
                Assert.That(secondRow.IsSelected, Is.True);
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Arrow_keys_move_the_focus_without_switching_and_Enter_switches_to_the_focused_project()
    {
        string bottom = await CreateClosedProjectAsync("keys-bottom");
        string middle = await CreateClosedProjectAsync("keys-middle");
        string top = await CreateClosedProjectAsync("keys-top");
        await SelectAsync(top);
        Assert.That(Shown(), Is.EqualTo(new[] { top, middle, bottom }));
        var view = new ProjectListView { DataContext = List };
        var window = new Window { Content = view, Width = 300, Height = 400 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ListBox list = view.FindControl<ListBox>("projectList")!;
            ListBoxItem Row(string file) => list.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(item => ((RecentProjectItem)item.DataContext!).FullName == file);
            Row(top).Focus(NavigationMethod.Tab);
            HeadlessTestHelpers.Render();

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            // At the end of the list the key goes nowhere, and still selects nothing.
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(5);
            CaptureIfRequested(window, "project-list-keyboard-focus.png");
            Assert.Multiple(() =>
            {
                Assert.That(window.FocusManager?.GetFocusedElement(), Is.SameAs(Row(bottom)));
                Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(top)), "Moving the focus selects nothing.");
                Assert.That(Registry.ActiveSession.Value?.IsAt(top), Is.True);
                Assert.That(Registry.Find(middle), Is.Null, "A project passed over is not loaded.");
                Assert.That(Registry.Find(bottom), Is.Null, "The focused project is not loaded before Enter.");
            });

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => Registry.ActiveSession.Value?.IsAt(bottom) == true, TestLimits.Hang);
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(5);
            CaptureIfRequested(window, "project-list-keyboard-enter.png");
            Assert.Multiple(() =>
            {
                Assert.That(List.SelectedItem.Value, Is.SameAs(Entry(bottom)));
                Assert.That(Registry.Find(middle), Is.Null, "Only the project Enter was pressed on is loaded.");
            });
        }
        finally
        {
            window.Close();
            view.DataContext = null;
            HeadlessTestHelpers.Settle();
        }
    }

    // Produces PNG captures of the start screen with the pane left open, which shows neither pane nor toggle, and of
    // the project opened from it, for manual design review.
    [AvaloniaTest]
    [Explicit("Produces PNG captures for manual design review; not a regression test.")]
    [TestCase("dark")]
    [TestCase("light")]
    public async Task Capture_start_screen_without_pane(string theme)
    {
        ThemeCaptureTests.UseCaptureTheme(
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            theme == "dark" ? BeutlDarkBorderTheme.AccentColor : null);
        string file = await CreateClosedProjectAsync("Product launch");
        ViewConfig.IsProjectListExpanded.Value = true;
        MainView? view = null;
        Window? window = null;
        try
        {
            foreach (bool macOS in new[] { false, true })
            {
                string layout = macOS ? "macos-" : "";
                MainView.UseMacOSTitleBarForTesting = macOS;
                view = new MainView { DataContext = TestShell.MainViewModel };
                window = new Window { Width = 1280, Height = 720 };
                window.Show();
                window.Content = view;
                HeadlessTestHelpers.Render(5);
                ThemeCaptureTests.Capture(window, $"start-screen-{layout}{theme}.png");

                ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
                await SelectAsync(file);
                await SettlePaneAsync(list);
                HeadlessTestHelpers.Render(5);
                ThemeCaptureTests.Capture(window, $"project-opened-{layout}{theme}.png");

                Assert.That(await TestShell.Project.TryCloseProjectAsync(
                    Registry.Find(file)!.Project, ProjectService.ProjectCloseIntent.SaveChanges), Is.True);
                await SettlePaneAsync(list);
                view.DataContext = null;
                window.Close();
                window = null;
            }
        }
        finally
        {
            MainView.UseMacOSTitleBarForTesting = null;
            if (view is not null)
                view.DataContext = null;
            window?.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Produces PNG captures of the pane hiding in narrow windows and opening over the editor, for manual design review.
    [AvaloniaTest]
    [Explicit("Produces PNG captures for manual design review; not a regression test.")]
    [TestCase("dark")]
    [TestCase("light")]
    public async Task Capture_auto_hide(string theme)
    {
        ThemeCaptureTests.UseCaptureTheme(
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            theme == "dark" ? BeutlDarkBorderTheme.AccentColor : null);
        foreach (string name in new[] { "Summer trailer", "Interview cut" })
            await CreateClosedProjectAsync(name);
        await TestShell.OpenNewSceneEditorAsync("Product launch");
        ViewConfig.IsProjectListExpanded.Value = true;
        MainView? view = null;
        Window? window = null;
        try
        {
            foreach (bool macOS in new[] { false, true })
            {
                string layout = macOS ? "macos-" : "";
                MainView.UseMacOSTitleBarForTesting = macOS;
                view = new MainView { DataContext = TestShell.MainViewModel };
                window = new Window { Width = 1280, Height = 720 };
                window.Show();
                window.Content = view;
                HeadlessTestHelpers.Render();
                ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
                Button toggle = view.FindControl<Button>("ProjectListToggle")!;
                foreach (int width in new[] { 1280, 1024, 800, 640 })
                {
                    window.Width = width;
                    await SettlePaneAsync(list);
                    HeadlessTestHelpers.Render(5);
                    ThemeCaptureTests.Capture(window, $"auto-hide-{layout}{width}-{theme}.png");
                    if (width < ProjectListViewModel.AutoHideWidth)
                    {
                        HeadlessTestHelpers.Click(toggle);
                        await SettlePaneAsync(list);
                        HeadlessTestHelpers.Render(5);
                        ThemeCaptureTests.Capture(window, $"auto-hide-{layout}{width}-overlay-{theme}.png");
                        HeadlessTestHelpers.Click(toggle);
                        await SettlePaneAsync(list);
                    }
                }

                view.DataContext = null;
                window.Close();
                window = null;
            }
        }
        finally
        {
            MainView.UseMacOSTitleBarForTesting = null;
            if (view is not null)
                view.DataContext = null;
            window?.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Produces PNG captures of the pane's edge being dragged, for manual design review.
    [AvaloniaTest]
    [Explicit("Produces PNG captures for manual design review; not a regression test.")]
    [TestCase("dark")]
    [TestCase("light")]
    public async Task Capture_resize(string theme)
    {
        ThemeCaptureTests.UseCaptureTheme(
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            theme == "dark" ? BeutlDarkBorderTheme.AccentColor : null);
        foreach (string name in new[] { "Summer trailer", "Interview cut", "A project with a rather long name" })
            await CreateClosedProjectAsync(name);
        await TestShell.OpenNewSceneEditorAsync("Product launch");
        ViewConfig.IsProjectListExpanded.Value = true;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1280, Height = 720 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();
            ProjectListView list = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            Border grip = list.FindControl<Border>("resizeGrip")!;
            const double y = 400;
            TimelineTestHost.WaitForHitTest(window, grip, new Point(256.5, y));

            async Task CaptureAsync(string name)
            {
                // The grip's line fades in real time.
                await Task.Delay(300);
                HeadlessTestHelpers.Render(5);
                ThemeCaptureTests.Capture(window, $"project-list-resize-{name}-{theme}.png");
            }

            await CaptureAsync("rest");
            window.MouseMove(new Point(256.5, y));
            await CaptureAsync("hover");
            window.MouseDown(new Point(256.5, y), MouseButton.Left);
            window.MouseMove(new Point(416.5, y), RawInputModifiers.LeftMouseButton);
            await CaptureAsync("wide");
            window.MouseMove(new Point(1000, y), RawInputModifiers.LeftMouseButton);
            await CaptureAsync("widest");
            window.MouseMove(new Point(130, y), RawInputModifiers.LeftMouseButton);
            await CaptureAsync("narrowest");
            window.MouseMove(new Point(60, y), RawInputModifiers.LeftMouseButton);
            await SettlePaneAsync(list);
            await CaptureAsync("closed-by-drag");
            window.MouseUp(new Point(60, y), MouseButton.Left);
            HeadlessTestHelpers.Click(view.FindControl<Button>("ProjectListToggle")!, move: true);
            await SettlePaneAsync(list);
            await CaptureAsync("reopened");
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Produces PNG captures of the sidebar for manual design review.
    [AvaloniaTest]
    [Explicit("Produces PNG captures for manual design review; not a regression test.")]
    [TestCase("dark")]
    [TestCase("light")]
    public async Task Capture_project_list(string theme)
    {
        ThemeCaptureTests.UseCaptureTheme(
            theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
            theme == "dark" ? BeutlDarkBorderTheme.AccentColor : null);
        ViewConfig.IsProjectListExpanded.Value = true;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Width = 1280, Height = 720 };
        try
        {
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-empty-{theme}.png");

            string[] files = new string[4];
            string[] names = ["Summer trailer", "Interview cut", "Product launch", "A project with a rather long name"];
            for (int i = 0; i < names.Length; i++)
                files[i] = await CreateClosedProjectAsync(names[i]);

            // Pictures as closing a rendered project leaves them, read when the entries are listed again.
            (SKColor Top, SKColor Bottom, SKColor Accent)[] colors =
            [
                (new SKColor(0xFF, 0x8A, 0x4C), new SKColor(0x4A, 0x1B, 0x5E), new SKColor(0xFF, 0xE0, 0x8A)),
                (new SKColor(0x26, 0x32, 0x3B), new SKColor(0x0C, 0x10, 0x14), new SKColor(0xD8, 0xB4, 0x9A)),
                (new SKColor(0x4F, 0xB3, 0xD9), new SKColor(0x1E, 0x6A, 0x5B), new SKColor(0xF5, 0xF1, 0xD0)),
            ];
            for (int i = 0; i < colors.Length; i++)
            {
                using Bitmap frame = StartScreenCaptureTests.DrawFrame(i == 1 ? 1080 : 1920, i == 1 ? 1920 : 1080, colors[i].Top, colors[i].Bottom, colors[i].Accent);
                ProjectThumbnailService.Save(frame, files[i]);
            }

            ViewConfig.RecentProjects.Clear();
            HeadlessTestHelpers.Settle();
            ViewConfig.RecentProjects.AddRange(files);
            await HeadlessTestHelpers.WaitUntilAsync(() => List.Items.Count == files.Length && List.Items.All(item => item.Status.Value is not null));
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-none-active-{theme}.png");

            await SelectAsync(files[1]);
            await SelectAsync(files[2]);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-active-{theme}.png");

            // Interview cut loaded in the background and Product launch active; then Interview cut unloaded.
            Assert.That(await TestShell.Project.TryCloseProjectAsync(
                Registry.Find(files[1])!.Project, ProjectService.ProjectCloseIntent.SaveChanges), Is.True);
            await SelectAsync(files[0]);
            await SelectAsync(files[1]);
            await SelectAsync(files[2]);
            await TestShell.Project.TryCloseProjectAsync(Registry.Find(files[0])!.Project, ProjectService.ProjectCloseIntent.SaveChanges);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-loaded-mix-{theme}.png");

            ProjectListView pane = view.GetVisualDescendants().OfType<ProjectListView>().Single();
            ListBoxItem row = pane.FindControl<ListBox>("projectList")!.GetRealizedContainers().OfType<ListBoxItem>()
                .Single(item => ((RecentProjectItem)item.DataContext!).FullName == files[1]);
            var menu = (FAMenuFlyout)row.ContextFlyout!;
            menu.ShowAt(row);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-context-menu-{theme}.png");
            menu.Hide();
            HeadlessTestHelpers.Render(5);

            // Hosted repositories of the account that are not cloned yet follow the recent projects.
            List.Feed.ShowHostedRepositories(
                [HostedRepository("Cloud documentary", Guid.NewGuid(), 2), HostedRepository("Team promo", Guid.NewGuid(), 30)],
                new Dictionary<string, Guid>(StringComparer.Ordinal));
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-hosted-{theme}.png");

            ListBoxItem hostedRow = pane.FindControl<ListBox>("projectList")!.GetRealizedContainers().OfType<ListBoxItem>()
                .First(item => item.DataContext is RecentProjectItem { IsRemoteOnly: true });
            menu.ShowAt(hostedRow);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-hosted-context-menu-{theme}.png");
            menu.Hide();
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
            HeadlessTestHelpers.Render(5);

            ViewConfig.IsProjectListExpanded.Value = false;
            await SettlePaneAsync(pane);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-closed-{theme}.png");

            // Part-way open: the list slides in under the clip while the editor gives way.
            pane.ExpandDuration = TimeSpan.FromSeconds(4);
            ViewConfig.IsProjectListExpanded.Value = true;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return pane.Bounds.Width > 120;
            });
            ThemeCaptureTests.Capture(window, $"project-list-opening-{theme}.png");
            pane.ExpandDuration = Beutl.Controls.UiMotion.Normal;
            ViewConfig.IsProjectListExpanded.Value = false;
            await SettlePaneAsync(pane);

            ViewConfig.IsProjectListExpanded.Value = true;
            window.Width = 640;
            await SettlePaneAsync(pane);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-narrow-{theme}.png");

            ViewConfig.IsProjectListExpanded.Value = false;
            await SettlePaneAsync(pane);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-narrow-closed-{theme}.png");

            // The title bar as macOS lays it out, simulated: the menu moves into the system menu bar and the
            // traffic lights, which the headless window does not draw, take the left corner.
            window.Content = null;
            view.DataContext = null;
            MainView.UseMacOSTitleBarForTesting = true;
            view = new MainView { DataContext = TestShell.MainViewModel };
            window.Width = 1280;
            window.Content = view;
            ViewConfig.IsProjectListExpanded.Value = true;
            await SettlePaneAsync(view.FindControl<ProjectListView>("ProjectListPane")!);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-macos-{theme}.png");
            ViewConfig.IsProjectListExpanded.Value = false;
            await SettlePaneAsync(view.FindControl<ProjectListView>("ProjectListPane")!);
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"project-list-macos-closed-{theme}.png");
        }
        finally
        {
            MainView.UseMacOSTitleBarForTesting = null;
            List.Feed.ShowHostedRepositories([], new Dictionary<string, Guid>(StringComparer.Ordinal));
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
