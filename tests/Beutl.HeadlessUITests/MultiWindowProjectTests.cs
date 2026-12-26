using System.Reflection;
using Avalonia.Headless.NUnit;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;

namespace Beutl.HeadlessUITests;

// Two main windows of one process with a project each. A window opens, switches and closes its own projects, and a
// project file is loaded, or on its way, in one of them only (#5303).
[TestFixture, NonParallelizable]
public sealed class MultiWindowProjectTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task What_a_window_does_with_its_projects_leaves_those_of_the_other()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        (MainViewModel first, MainViewModel second) = (windows.First, windows.Second);
        string file = TwoMainWindows.WriteProject("first"),
            next = TwoMainWindows.WriteProject("first-next");
        ProjectSession shown = await TwoMainWindows.OpenProjectAsync(second, TwoMainWindows.WriteProject("second"));
        EditorTabItem[] tabs = [.. second.EditorService.TabItems];
        EditorTabItem selected = second.EditorService.SelectedTabItem.Value!;
        Assert.That(tabs, Is.Not.Empty);

        ProjectSession opened = await TwoMainWindows.OpenProjectAsync(first, file);
        AssertLeftAlone(active: opened.Project, "after the first window opened a project");

        ProjectSession switched = await TwoMainWindows.OpenProjectAsync(first, next);
        AssertLeftAlone(active: switched.Project, "after the first window switched projects");

        await first.ProjectService.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(first.ProjectService.Sessions.Sessions, Is.EqualTo(new[] { opened }));
        AssertLeftAlone(active: null, "after the first window, which is the current one, closed its active project");

        // The user goes to the second window. From then on the first one changes nothing about it.
        windows.App.LoadedProjects.MakeCurrent(second.ProjectService.Sessions);
        AssertLeftAlone(active: shown.Project, "after the user went to the second window");
        await TwoMainWindows.OpenProjectAsync(first, file);
        AssertLeftAlone(active: shown.Project, "after the first window activated its project in the background");
        await first.ProjectService.CloseAllProjectsAsync();
        HeadlessTestHelpers.Settle();
        AssertLeftAlone(active: shown.Project, "after the first window closed all of its projects");
        Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { shown.Project }));

        void AssertLeftAlone(Project? active, string when)
        {
            Assert.Multiple(() =>
            {
                Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(active), $"ActiveProject {when}");
                Assert.That(second.ProjectService.Sessions.Sessions, Is.EqualTo(new[] { shown }), $"Sessions {when}");
                Assert.That(
                    second.ProjectService.Sessions.ActiveSession.Value,
                    Is.SameAs(shown),
                    $"ActiveSession {when}"
                );
                Assert.That(
                    second.ProjectService.CurrentProject.Value,
                    Is.SameAs(shown.Project),
                    $"CurrentProject {when}"
                );
                Assert.That(second.EditorService.TabItems, Is.EqualTo(tabs), $"Tabs {when}");
                Assert.That(second.EditorService.SelectedTabItem.Value, Is.SameAs(selected), $"Selected tab {when}");
                Assert.That(((EditViewModel)selected.Context.Value).IsDisposingOrDisposed, Is.False, $"Editor {when}");
            });
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_file_requested_in_two_windows_at_once_is_opened_by_the_first(bool fails)
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        (ProjectService first, ProjectService second) = (windows.First.ProjectService, windows.Second.ProjectService);
        string file = TwoMainWindows.WriteProject("requested-twice");
        string content = File.ReadAllText(file);
        if (fails)
            File.WriteAllText(file, "{ invalid json");
        int openings = 0;
        second.Opening += _ =>
        {
            openings++;
            return Task.CompletedTask;
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);

        TwoMainWindows.HeldOpening opening = await windows.HoldOpeningAsync(windows.First, file);
        Task<ProjectSession?> refused = second.EnsureSessionAsync(file);

        Assert.Multiple(() =>
        {
            Assert.That(refused.IsCompletedSuccessfully, Is.True, "The request does not wait for the other window.");
            Assert.That(openings, Is.Zero, "The second window reads nothing.");
            Assert.That(notifications.All, Is.Empty, "It is not an error.");
            Assert.That(windows.Requests, Is.EqualTo(new[] { (first.Sessions, file) }));
        });
        Assert.That(await refused, Is.Null);

        ProjectSession? opened = await opening.ReleaseAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(second.Sessions.Sessions, Is.Empty);
        if (!fails)
        {
            Assert.That(opened, Is.Not.Null.And.SameAs(first.Sessions.Sessions.Single()));
            Assert.That(await second.EnsureSessionAsync(file), Is.Null, "Nor does it once the project is loaded.");
            Assert.That(windows.Requests, Has.Count.EqualTo(2));
            return;
        }

        Assert.That(opened, Is.Null);
        Assert.That(first.Sessions.Sessions, Is.Empty);

        // The failed request gave the file back.
        File.WriteAllText(file, content);
        ProjectSession again = await TwoMainWindows.OpenProjectAsync(windows.Second, file);
        Assert.Multiple(() =>
        {
            Assert.That(again.IsAt(file), Is.True);
            Assert.That(openings, Is.EqualTo(1));
            Assert.That(windows.Requests, Has.Count.EqualTo(1));
        });
    }

    // A request can also end without opening anything: a newer one for the same file takes its place, or the window
    // closes its project meanwhile.
    [AvaloniaTest]
    public async Task A_request_that_is_canceled_gives_the_file_back()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        (ProjectService first, ProjectService second) = (windows.First.ProjectService, windows.Second.ProjectService);
        string file = TwoMainWindows.WriteProject("canceled");
        await using (ProjectService.ProjectTransitionScope transition = await first.BeginRenameTransitionAsync(this))
        {
            Task<ProjectSession?> superseded = first.EnsureSessionAsync(file);
            Task<ProjectSession?> pending = first.EnsureSessionAsync(file);
            Assert.That(await superseded.WaitAsync(s_timeout), Is.Null);
            Assert.That(second.Sessions.FindElsewhere(file), Is.SameAs(first.Sessions), "The newer request has it.");

            Task close = first.CloseProjectAsync();
            Assert.That(await pending.WaitAsync(s_timeout), Is.Null);
            Assert.That(second.Sessions.FindElsewhere(file), Is.Null);
            await transition.DisposeAsync();
            await close.WaitAsync(s_timeout);
        }

        await TwoMainWindows.OpenProjectAsync(windows.Second, file);
    }

    // A restore, a pull and a switch of branches close the project and open it again.
    [AvaloniaTest]
    public async Task A_project_closed_to_be_opened_again_stays_with_its_window()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        (ProjectService first, ProjectService second) = (windows.First.ProjectService, windows.Second.ProjectService);
        string file = TwoMainWindows.WriteProject("reopened");
        await TwoMainWindows.OpenProjectAsync(windows.First, file);

        await using (
            ProjectService.ProjectTransitionScope transition = await first.BeginVersionControlTransitionAsync(
                this,
                CancellationToken.None
            )
        )
        {
            await transition.CloseProjectAsync();
            Assert.That(first.Sessions.Sessions, Is.Empty);

            Assert.That(await second.EnsureSessionAsync(file).WaitAsync(s_timeout), Is.Null);
            Assert.That(windows.Requests, Is.EqualTo(new[] { (first.Sessions, file) }));

            await transition.OpenProjectAsync(file);
        }

        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(first.Sessions.ActiveSession.Value?.IsAt(file), Is.True);
            Assert.That(second.Sessions.Sessions, Is.Empty);
        });

        // One that could not open it again leaves it to whoever asks next.
        await using (
            ProjectService.ProjectTransitionScope transition = await first.BeginVersionControlTransitionAsync(
                this,
                CancellationToken.None
            )
        )
        {
            await transition.CloseProjectAsync();
        }

        await TwoMainWindows.OpenProjectAsync(windows.Second, file);
    }

    [AvaloniaTest]
    public async Task A_project_being_renamed_stays_with_its_window_under_both_names()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        (ProjectService first, ProjectService second) = (windows.First.ProjectService, windows.Second.ProjectService);
        string file = TwoMainWindows.WriteProject("before");
        string renamed = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(file))!, "after", "after.bep");
        await TwoMainWindows.OpenProjectAsync(windows.First, file);
        TwoMainWindows.Edit(windows.First, 61);
        var attempts = new List<(string File, Task<ProjectSession?> Opening)>();
        // The project is closed, and its files have yet to move.
        first.TransitionCommitted += commit =>
        {
            if (commit.Change == ProjectService.ProjectSessionChange.Closed)
                attempts.Add((file, second.EnsureSessionAsync(file)));
        };
        // They have moved, and the project is about to be read.
        first.Opening += opening =>
        {
            attempts.Add((opening, second.EnsureSessionAsync(opening)));
            return Task.CompletedTask;
        };
        windows.First.ProjectDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("after");

        string? result = await windows.First.ProjectDiskRename.RenameAsync(file).WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(renamed));
            Assert.That(attempts.Select(attempt => attempt.File), Is.EqualTo(new[] { file, renamed }));
            Assert.That(
                attempts.Select(attempt => attempt.Opening.IsCompletedSuccessfully && attempt.Opening.Result is null),
                Is.All.True
            );
            Assert.That(windows.Requests, Is.EqualTo(new[] { (first.Sessions, file), (first.Sessions, renamed) }));
            Assert.That(first.Sessions.ActiveSession.Value?.IsAt(renamed), Is.True);
            Assert.That(
                TwoMainWindows.EditorOf(windows.First).Scene.Duration.Value,
                Is.EqualTo(MediaTime.FromSeconds(61))
            );
            Assert.That(second.Sessions.Sessions, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task A_project_whose_scene_is_being_renamed_stays_with_its_window()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        (ProjectService first, ProjectService second) = (windows.First.ProjectService, windows.Second.ProjectService);
        string file = TwoMainWindows.WriteProject("scene-before");
        ProjectSession session = await TwoMainWindows.OpenProjectAsync(windows.First, file);
        Scene scene = session.Project.Items.OfType<Scene>().Single();
        Task<ProjectSession?>? attempt = null;
        first.TransitionCommitted += commit =>
        {
            if (commit.Change == ProjectService.ProjectSessionChange.Closed)
                attempt = second.EnsureSessionAsync(file);
        };
        windows.First.SceneDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("scene-after");

        string? result = await windows.First.SceneDiskRename.RenameAsync(session.Project, scene).WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(Path.GetFileName(result), Is.EqualTo("scene-after.scene"));
            Assert.That(attempt is { IsCompletedSuccessfully: true, Result: null }, Is.True);
            Assert.That(windows.Requests, Is.EqualTo(new[] { (first.Sessions, file) }));
            Assert.That(first.Sessions.ActiveSession.Value?.IsAt(file), Is.True);
            Assert.That(second.Sessions.Sessions, Is.Empty);
        });
    }

    // Another window restores a version, say, of a project whose folder or repository covers the one to open.
    [AvaloniaTest]
    public async Task A_project_is_read_after_another_window_has_replaced_the_files_around_it()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        (ProjectService first, ProjectService second) = (windows.First.ProjectService, windows.Second.ProjectService);
        string file = TwoMainWindows.WriteProject("replaced");
        string alternate = TwoMainWindows.CopyProject(file, "alternate");
        await TwoMainWindows.OpenProjectAsync(windows.First, file);
        EditorWorkspace workspace = windows.First.EditorService.ActiveWorkspace.Value;
        Scene scene = TwoMainWindows.EditorOf(windows.First).Scene;

        Task<ProjectSession?> opening;
        using (IDisposable? mutation = workspace.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            opening = second.EnsureSessionAsync(alternate);
            HeadlessTestHelpers.Settle();
            Assert.That(opening.IsCompleted, Is.False);

            // The window is free for what has nothing to do with it.
            string unrelated = TwoMainWindows.WriteProject("unrelated");
            await TwoMainWindows.OpenProjectAsync(windows.Second, unrelated);
            Assert.That(opening.IsCompleted, Is.False);

            var replacement = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);
            replacement.Duration.Value = MediaTime.FromSeconds(83);
            CoreSerializer.StoreToUri(replacement, scene.Uri!);
        }

        ProjectSession? opened = await opening.WaitAsync(s_timeout);
        Assert.That(
            opened!.Project.Items.OfType<Scene>().Single().Duration.Value,
            Is.EqualTo(MediaTime.FromSeconds(83))
        );

        // The other way round, a project on its way keeps its files until it is loaded, and then counts as the other
        // project in the folder.
        await second.TryCloseProjectAsync(opened.Project, ProjectService.ProjectCloseIntent.SaveChanges);
        Assert.That(workspace.FindOverlappingLoadedProject(), Is.Null);
        TwoMainWindows.HeldOpening held = await windows.HoldOpeningAsync(windows.Second, alternate);
        using (IDisposable? mutation = workspace.TryBeginWorktreeMutation())
            Assert.That(mutation, Is.Null);
        opened = await held.ReleaseAsync();
        Assert.That(workspace.FindOverlappingLoadedProject(), Is.SameAs(opened!.Project));
    }

    [AvaloniaTest]
    public async Task A_project_is_not_created_where_another_window_has_one()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string file = TwoMainWindows.WriteProject("taken");
        string location = Path.GetDirectoryName(Path.GetDirectoryName(file))!;
        byte[] content = File.ReadAllBytes(file);
        await TwoMainWindows.OpenProjectAsync(windows.First, file);
        ProjectSession current = await TwoMainWindows.OpenProjectAsync(
            windows.Second,
            TwoMainWindows.WriteProject("current")
        );
        using var notifications = new NotificationCapture(TestShell.Notifications);

        Project? created = await windows.Second.ProjectService.CreateProject(
            64,
            64,
            new Rational(30),
            44100,
            "taken",
            location
        );
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.Null);
            Assert.That(notifications.Single().Message, Is.EqualTo(MessageStrings.AlreadyExists));
            Assert.That(File.ReadAllBytes(file), Is.EqualTo(content));
            Assert.That(windows.Second.ProjectService.Sessions.ActiveSession.Value, Is.SameAs(current));
            Assert.That(windows.Second.EditorService.TabItems, Is.Not.Empty);
        });
    }

    // A project being created belongs to its window while its files are written and its version control is set up.
    [AvaloniaTest]
    public async Task A_project_being_created_is_not_opened_by_another_window()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string location = TestShell.NewWorkspace($"two-windows-{Guid.NewGuid():N}");
        string file = Path.Combine(location, "created", "created.bep");
        // Its window is tracking a repository that covers the new folder.
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("enclosing", location));
        EditorWorkspace enclosing = windows.Second.EditorService.ActiveWorkspace.Value;
        bool? refused = null;
        bool? mutated = null;

        Project? created = await windows.First.ProjectService.CreateProject(
            64,
            64,
            new Rational(30),
            44100,
            "created",
            location,
            async (_, _) =>
            {
                refused = File.Exists(file) && await windows.Second.ProjectService.EnsureSessionAsync(file) is null;
                using IDisposable? mutation = enclosing.TryBeginWorktreeMutation();
                mutated = mutation is not null;
            }
        );
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.Not.Null);
            Assert.That(refused, Is.True);
            Assert.That(mutated, Is.False);
            Assert.That(windows.Requests, Is.EqualTo(new[] { (windows.First.ProjectService.Sessions, file) }));
            Assert.That(windows.First.ProjectService.Sessions.ActiveSession.Value?.Project, Is.SameAs(created));
        });

        // While the other window replaces files there, nothing is written among them.
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using (IDisposable? mutation = enclosing.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            Assert.That(
                await windows.First.ProjectService.CreateProject(
                    64,
                    64,
                    new Rational(30),
                    44100,
                    "too-early",
                    location
                ),
                Is.Null
            );
        }

        Assert.Multiple(() =>
        {
            Assert.That(notifications.Single().Message, Is.EqualTo(MessageStrings.ProjectFilesBeingChanged));
            Assert.That(Directory.Exists(Path.Combine(location, "too-early")), Is.False);
            Assert.That(windows.First.ProjectService.CurrentProject.Value, Is.SameAs(created));
        });
    }

    // An extension sees the projects of every window, and can ask the editor of one for a scene of another.
    [AvaloniaTest]
    public async Task A_scene_of_another_window_gets_no_second_editor()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        ProjectSession theirs = await TwoMainWindows.OpenProjectAsync(
            windows.First,
            TwoMainWindows.WriteProject("theirs")
        );
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("own"));
        EditorService editors = windows.Second.EditorService;
        (EditorTabItem[] tabs, EditorTabItem? selected) = ([.. editors.TabItems], editors.SelectedTabItem.Value);
        string[] recent = [.. TwoMainWindows.ViewConfig.RecentFiles];

        editors.ActivateTabItem(theirs.Project.Items.OfType<Scene>().Single());

        Assert.Multiple(() =>
        {
            Assert.That(editors.TabItems, Is.EqualTo(tabs));
            Assert.That(editors.SelectedTabItem.Value, Is.SameAs(selected));
            Assert.That(TwoMainWindows.ViewConfig.RecentFiles, Is.EqualTo(recent));
        });
    }

    [AvaloniaTest]
    public async Task The_project_to_recover_after_a_crash_is_the_most_recent_one_of_every_window()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string first = TwoMainWindows.WriteProject("recent-first"),
            second = TwoMainWindows.WriteProject("recent-second");
        await TwoMainWindows.OpenProjectAsync(windows.First, first);
        await TwoMainWindows.OpenProjectAsync(windows.Second, second);
        Assert.That(TwoMainWindows.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(second));

        await windows.Second.ProjectService.CloseProjectAsync();
        Assert.That(TwoMainWindows.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(first));

        // Closing the older one does not take the newer one away.
        await TwoMainWindows.OpenProjectAsync(windows.Second, second);
        await windows.First.ProjectService.CloseProjectAsync();
        Assert.That(TwoMainWindows.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(second));

        await windows.Second.ProjectService.CloseProjectAsync();
        Assert.That(TwoMainWindows.ViewConfig.LastOpenedProjectFile.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task Closing_a_window_saves_and_closes_its_own_projects_only()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        (MainViewModel closed, MainViewModel left) = (windows.First, windows.Second);
        string file = TwoMainWindows.WriteProject("closed"),
            background = TwoMainWindows.WriteProject("closed-background");
        ProjectSession kept = await TwoMainWindows.OpenProjectAsync(left, TwoMainWindows.WriteProject("left"));
        EditViewModel editor = TwoMainWindows.EditorOf(left);
        await TwoMainWindows.OpenProjectAsync(closed, background);
        Scene backgroundScene = TwoMainWindows.Edit(closed, 51);
        ProjectSessionRegistry sessions = closed.ProjectService.Sessions;
        await TwoMainWindows.OpenProjectAsync(closed, file);
        Scene scene = TwoMainWindows.Edit(closed, 52);

        Assert.That(await closed.TryDisposeForWindowCloseAsync().WaitAsync(s_timeout), Is.True);
        await closed.WaitForDisposalAsync().WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(TwoMainWindows.ReadDuration(scene), Is.EqualTo(MediaTime.FromSeconds(52)));
            Assert.That(TwoMainWindows.ReadDuration(backgroundScene), Is.EqualTo(MediaTime.FromSeconds(51)));
            Assert.That(sessions.Sessions, Is.Empty);
            Assert.That(left.ProjectService.Sessions.Sessions, Is.EqualTo(new[] { kept }));
            Assert.That(left.ProjectService.Sessions.ActiveSession.Value, Is.SameAs(kept));
            Assert.That(TwoMainWindows.EditorOf(left), Is.SameAs(editor));
            Assert.That(editor.IsEnabled.Value, Is.True);
            Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { kept.Project }));
            Assert.That(
                BeutlApplication.Current.ActiveProject.Value,
                Is.SameAs(kept.Project),
                "The other window takes over."
            );
            Assert.That(
                windows
                    .App.LoadedProjects.GetServicesOfOthers(left.ProjectService.Sessions)
                    .Select(services => services.Projects),
                Has.None.SameAs(closed.ProjectService)
            );
        });

        Scene edited = TwoMainWindows.Edit(left, 53);
        await left.MenuBar.SaveAll.ExecuteAsync();
        Assert.That(TwoMainWindows.ReadDuration(edited), Is.EqualTo(MediaTime.FromSeconds(53)));

        // Nothing opens in the window that has gone, and its files are free.
        Assert.That(await closed.ProjectService.EnsureSessionAsync(file), Is.Null);
        await TwoMainWindows.OpenProjectAsync(left, file);
        Assert.That(windows.Requests, Is.Empty);
    }

    // The ledger outlives every window. Whatever else holds one that has closed, a garbage collection would not tell
    // the ledger from it, so this follows the references of the ledger itself.
    [AvaloniaTest]
    public async Task A_window_that_has_closed_is_not_reachable_from_the_ledger()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        MainViewModel closed = windows.First;
        await TwoMainWindows.OpenProjectAsync(closed, TwoMainWindows.WriteProject("reachable"));
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("left"));
        ProjectSessionRegistry sessions = closed.ProjectService.Sessions;
        Assert.That(IsReachable(), Is.True, "The ledger has the window while it is open.");

        Assert.That(await closed.TryDisposeForWindowCloseAsync().WaitAsync(s_timeout), Is.True);
        await closed.WaitForDisposalAsync().WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.That(IsReachable(), Is.False);

        bool IsReachable()
        {
            var next = new Queue<object>([windows.App.LoadedProjects]);
            var seen = new HashSet<object>(next, ReferenceEqualityComparer.Instance);
            while (next.TryDequeue(out object? from))
            {
                foreach (object to in GetReferences(from))
                {
                    if (ReferenceEquals(to, closed))
                        return true;

                    // The application, the windows that are open and this test, which listens to the ledger, lead
                    // everywhere. So do the other listeners: what a phone is shown, and the lists of the open windows.
                    if (
                        to is BeutlApplication or TwoMainWindows or AppRemoteProjectSources or ILogger or MemberInfo
                        || (to is ProjectSessionRegistry && !ReferenceEquals(to, sessions))
                        || (to is RecentProjectsFeed && !GetReferences(to).Contains(closed))
                    )
                    {
                        continue;
                    }

                    if (seen.Add(to))
                        next.Enqueue(to);
                }
            }

            return false;
        }

        static IEnumerable<object> GetReferences(object from)
        {
            if (from is Array array)
                return CanRefer(array.GetType().GetElementType()!) ? array.Cast<object?>().OfType<object>() : [];

            var references = new List<object>();
            for (Type? type = from.GetType(); type is not null; type = type.BaseType)
            {
                const BindingFlags Declared =
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                references.AddRange(
                    type.GetFields(Declared)
                        .Where(field => CanRefer(field.FieldType))
                        .Select(field => field.GetValue(from))
                        .OfType<object>()
                );
            }

            return references;
        }

        static bool CanRefer(Type type) =>
            type is { IsPrimitive: false, IsEnum: false, IsPointer: false, IsFunctionPointer: false }
            && type != typeof(string);
    }
}
