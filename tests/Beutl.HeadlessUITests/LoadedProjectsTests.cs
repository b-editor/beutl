using System.Runtime.CompilerServices;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The ledger of the loaded projects, with a registry and services for each window and no window around them.
[TestFixture]
public sealed class LoadedProjectsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [AvaloniaTest]
    public void Every_registry_of_an_application_is_on_one_ledger()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry first = new(app),
            second = new(app);
        ProjectSession a = Add(first),
            b = Add(second);

        Assert.Multiple(() =>
        {
            Assert.That(second.Ledger, Is.SameAs(first.Ledger).And.SameAs(LoadedProjects.Of(app)));
            Assert.That(new ProjectSessionRegistry(new BeutlApplication()).Ledger, Is.Not.SameAs(first.Ledger));
            Assert.That(first.Sessions, Is.EqualTo(new[] { a }), "A window has its own projects only.");
            Assert.That(second.Sessions, Is.EqualTo(new[] { b }));
            Assert.That(first.Find(b.Project), Is.Null);
            Assert.That(first.Ledger.Sessions, Is.EquivalentTo(new[] { a, b }));
            Assert.That(app.Projects, Is.EqualTo(new[] { a.Project, b.Project }));
            Assert.Throws<InvalidOperationException>(() => first.Activate(b));
            Assert.Throws<InvalidOperationException>(() => first.Add(b.Project, TestShell.FontManager.Fork()));
        });
    }

    [AvaloniaTest]
    public void The_active_project_is_that_of_the_window_that_activated_last()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry first = new(app),
            second = new(app);
        ProjectSession a = Add(first),
            b = Add(second),
            background = Add(second);

        first.Activate(a);
        Assert.That(app.ActiveProject.Value, Is.SameAs(a.Project));

        second.Activate(b);
        Assert.Multiple(() =>
        {
            Assert.That(app.ActiveProject.Value, Is.SameAs(b.Project));
            Assert.That(first.ActiveSession.Value, Is.SameAs(a), "The other window goes on showing its project.");
        });

        // What the window that is not the current one closes leaves it alone, and so does a project in the background.
        first.Remove(a);
        second.Remove(background);
        Assert.Multiple(() =>
        {
            Assert.That(app.ActiveProject.Value, Is.SameAs(b.Project));
            Assert.That(second.ActiveSession.Value, Is.SameAs(b));
            Assert.That(app.Projects, Is.EqualTo(new[] { b.Project }));
        });
    }

    // The rule for a current window that shows nothing. A switch leaves no project active for a moment, and the project
    // of another window must not pass for the active one then.
    [AvaloniaTest]
    public void The_active_project_is_never_that_of_a_window_that_is_not_current()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry first = new(app),
            second = new(app);
        ProjectSession elsewhere = Add(first),
            from = Add(second),
            to = Add(second);
        first.Activate(elsewhere);
        second.Activate(from);
        var seen = new List<Project?>();
        app.ActiveProject.ValueChanged += (_, e) => seen.Add(e.NewValue);

        second.Activate(null);
        second.Activate(to);
        second.Remove(to);

        Assert.Multiple(() =>
        {
            Assert.That(seen, Is.EqualTo(new[] { null, to.Project, null }));
            Assert.That(first.ActiveSession.Value, Is.SameAs(elsewhere));
        });
    }

    [AvaloniaTest]
    public void Once_told_the_ledger_follows_the_window_the_user_is_in()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry first = new(app),
            second = new(app);
        ProjectSession a = Add(first),
            next = Add(first),
            b = Add(second);
        first.Activate(a);
        second.Activate(b);

        first.Ledger.MakeCurrent(first);
        Assert.That(app.ActiveProject.Value, Is.SameAs(a.Project));

        // A window in which something opens by itself, as an agent does it, is not where the user is.
        second.Activate(null);
        second.Activate(b);
        Assert.That(app.ActiveProject.Value, Is.SameAs(a.Project));

        first.Activate(next);
        Assert.That(app.ActiveProject.Value, Is.SameAs(next.Project));

        second.Ledger.MakeCurrent(second);
        Assert.That(app.ActiveProject.Value, Is.SameAs(b.Project));
        Assert.Throws<InvalidOperationException>(() =>
            first.Ledger.MakeCurrent(new ProjectSessionRegistry(new BeutlApplication()))
        );

        // The window the user was in has gone, and nobody has said yet where the user is now.
        var third = new ProjectSessionRegistry(app);
        ProjectSession c = Add(third);
        second.Dispose();
        Assert.That(app.ActiveProject.Value, Is.SameAs(next.Project));
        third.Activate(c);
        Assert.That(app.ActiveProject.Value, Is.SameAs(c.Project));
    }

    [AvaloniaTest]
    public void When_the_current_window_goes_the_one_before_it_takes_over()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry first = new(app),
            second = new(app),
            third = new(app);
        ProjectSession a = Add(first),
            b = Add(second),
            c = Add(third);
        first.Activate(a);
        third.Activate(c);
        second.Activate(b);

        // One that is not current takes nothing with it but its project.
        third.Dispose();
        Assert.That(app.ActiveProject.Value, Is.SameAs(b.Project));

        second.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(app.ActiveProject.Value, Is.SameAs(a.Project));
            Assert.That(app.Projects, Is.EqualTo(new[] { a.Project }), "What a window leaves loaded is unloaded.");
            Assert.That(c.Project.HierarchicalParent, Is.Null);
            Assert.Throws<ObjectDisposedException>(() => Add(second));
        });

        first.Dispose();
        first.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(app.ActiveProject.Value, Is.Null);
            Assert.That(first.Ledger.Current, Is.Null);
        });
    }

    [AvaloniaTest]
    public void A_project_file_belongs_to_one_window_from_the_reservation_on()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry first = new(app),
            second = new(app);
        string file = TwoMainWindows.WriteProject("reserved");
        // Another spelling of the same path.
        string alias = Path.Combine(Path.GetDirectoryName(file)!, "reserved", "..", Path.GetFileName(file));

        ProjectFileReservation reservation = first.TryReserve(file)!;
        using (ProjectFileReservation? again = first.TryReserve(alias))
        {
            Assert.That(
                again,
                Is.Not.Null,
                "A newer request of the same window has the file beside the one it replaces."
            );
        }

        Assert.Multiple(() =>
        {
            Assert.That(second.TryReserve(alias), Is.Null);
            Assert.That(second.FindElsewhere(alias), Is.SameAs(first));
            Assert.That(first.FindElsewhere(file), Is.Null);
            Assert.That(second.Ledger.IsOpeningElsewhere(second), Is.True);
            Assert.Throws<InvalidOperationException>(() => Add(second, alias));
            Assert.That(app.Projects, Is.Empty);
        });

        // The session takes over from the reservation.
        ProjectSession session = Add(first, file);
        reservation.Dispose();
        reservation.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(second.TryReserve(alias), Is.Null);
            Assert.That(second.FindElsewhere(alias), Is.SameAs(first));
            Assert.That(second.Ledger.IsOpeningElsewhere(second), Is.False);
        });

        first.Remove(session);
        using ProjectFileReservation? free = second.TryReserve(alias);
        Assert.That(free, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task A_change_of_files_waits_for_the_openings_of_other_windows_and_holds_new_ones_back()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry changing = new(app),
            opening = new(app);
        LoadedProjects ledger = changing.Ledger;
        IDisposable running = ledger.TryBeginOpening(opening)!;
        // Its own window is kept as it is by the project transition, so what runs there is not waited for.
        using IDisposable ownOpening = ledger.TryBeginOpening(changing)!;

        Task<IDisposable> hold = ledger.HoldOpeningsAsync(changing, CancellationToken.None).AsTask();
        HeadlessTestHelpers.Settle();
        Assert.That(hold.IsCompleted, Is.False, "A project is being opened.");
        // The running one can take another step, as the change waits for it anyway.
        ledger.TryBeginOpening(opening)!.Dispose();

        running.Dispose();
        IDisposable changingFiles = await hold.WaitAsync(s_timeout);
        Assert.That(ledger.TryBeginOpening(opening), Is.Null);
        Task<IDisposable> next = ledger.BeginOpeningAsync(opening, CancellationToken.None).AsTask();
        HeadlessTestHelpers.Settle();
        Assert.That(next.IsCompleted, Is.False, "Files are being changed.");

        changingFiles.Dispose();
        (await next.WaitAsync(s_timeout)).Dispose();
    }

    // Two windows can both be about to change files, and the one whose turn it is can close and open its project
    // meanwhile, as a rename does.
    [AvaloniaTest]
    public async Task Changes_of_files_in_two_windows_take_turns()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry first = new(app),
            second = new(app),
            third = new(app);
        LoadedProjects ledger = first.Ledger;
        IDisposable turn = await ledger.HoldOpeningsAsync(first, CancellationToken.None);
        Task<IDisposable> next = ledger.HoldOpeningsAsync(second, CancellationToken.None).AsTask();
        using var cancellation = new CancellationTokenSource();
        Task<IDisposable> canceled = ledger.HoldOpeningsAsync(third, cancellation.Token).AsTask();
        HeadlessTestHelpers.Settle();
        Assert.That(next.IsCompleted, Is.False);

        using (
            IDisposable own = await ledger
                .BeginOpeningAsync(first, CancellationToken.None)
                .AsTask()
                .WaitAsync(s_timeout)
        )
        {
            turn.Dispose();
            HeadlessTestHelpers.Settle();
            Assert.That(next.IsCompleted, Is.False, "The first window is still opening its project.");
        }

        await next.WaitAsync(s_timeout);
        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await canceled);
        next.Result.Dispose();
        Assert.That(ledger.TryBeginOpening(first), Is.Not.Null, "The one that was canceled holds nothing back.");
    }

    [AvaloniaTest]
    public async Task A_window_that_goes_gives_back_what_it_held()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry gone = new(app),
            left = new(app);
        LoadedProjects ledger = left.Ledger;
        string file = TwoMainWindows.WriteProject("left-behind");
        Assert.That(gone.TryReserve(file), Is.Not.Null);
        Assert.That(ledger.TryBeginOpening(gone), Is.Not.Null);
        Task<IDisposable> hold = ledger.HoldOpeningsAsync(left, CancellationToken.None).AsTask();

        gone.Dispose();

        (await hold.WaitAsync(s_timeout)).Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(left.FindElsewhere(file), Is.Null);
            Assert.That(gone.TryReserve(file), Is.Null, "Nothing opens in a window that has gone.");
        });
    }

    [AvaloniaTest]
    public async Task Overlapping_projects_of_two_windows_share_the_reservation()
    {
        var app = new BeutlApplication();
        (ProjectSessionRegistry first, EditorService firstEditors) = CreateWindow(app);
        (ProjectSessionRegistry second, EditorService secondEditors) = CreateWindow(app);
        string file = TwoMainWindows.WriteProject("overlap");
        EditorWorkspace one = firstEditors.WorkspaceFor(Add(first, file));
        EditorWorkspace other = secondEditors.WorkspaceFor(Add(second, TwoMainWindows.CopyProject(file, "alternate")));
        EditorWorkspace unrelated = secondEditors.WorkspaceFor(Add(second, TwoMainWindows.WriteProject("unrelated")));

        using (IDisposable? output = other.TryBeginOutputOperation())
            Assert.That(one.TryBeginWorktreeMutation(), Is.Null, "An export reads files the mutation would replace.");
        using (IDisposable? write = other.TryBeginProjectFileWrite())
            Assert.That(one.TryBeginWorktreeMutation(), Is.Null, "A save writes files the mutation would replace.");
        using (IDisposable? output = unrelated.TryBeginOutputOperation())
        using (IDisposable? mutation = one.TryBeginWorktreeMutation())
            Assert.That(mutation, Is.Not.Null, "An unrelated project is left alone.");

        Task<IProjectFileWriteLease> waiting;
        using (IDisposable? mutation = one.TryBeginWorktreeMutation())
        {
            waiting = other.BeginProjectFileWriteAsync(CancellationToken.None).AsTask();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(mutation, Is.Not.Null);
                Assert.That(other.TryBeginWorktreeMutation(), Is.Null);
                Assert.That(other.TryBeginOutputOperation(), Is.Null);
                Assert.That(other.TryBeginEditorFileOpen(), Is.Null);
                Assert.That(waiting.IsCompleted, Is.False, "A save waits until the files are replaced.");
                Assert.That(unrelated.TryBeginOutputOperation(), Is.Not.Null);
            });
        }

        (await waiting.WaitAsync(s_timeout)).Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(one.FindOverlappingLoadedProject(), Is.SameAs(second.Sessions[0].Project));
            Assert.That(other.FindOverlappingLoadedProject(), Is.SameAs(first.Sessions[0].Project));
            Assert.That(unrelated.FindOverlappingLoadedProject(), Is.Null);
        });

        // The workspace goes with its project.
        second.Remove(second.Sessions[0]);
        HeadlessTestHelpers.Settle();
        Assert.That(one.FindOverlappingLoadedProject(), Is.Null);
    }

    [AvaloniaTest]
    public void Files_another_window_opens_a_project_from_are_not_replaced()
    {
        var app = new BeutlApplication();
        (ProjectSessionRegistry first, EditorService firstEditors) = CreateWindow(app);
        ProjectSessionRegistry second = new(app);
        string file = TwoMainWindows.WriteProject("kept");
        string alternate = TwoMainWindows.CopyProject(file, "alternate");
        EditorWorkspace workspace = firstEditors.WorkspaceFor(Add(first, file));

        using (ProjectFileReservation reservation = second.TryReserve(alternate)!)
        {
            using (IDisposable? mutation = workspace.TryBeginWorktreeMutation())
            {
                Assert.That(mutation, Is.Not.Null, "A request that has not begun to read keeps nothing.");
                Assert.That(reservation.TryKeepFiles(), Is.False);
            }

            Assert.That(reservation.TryKeepFiles(), Is.True);
            Assert.That(workspace.TryBeginWorktreeMutation(), Is.Null);
            Assert.That(workspace.TryBeginOutputOperation(), Is.Not.Null, "Reading the files beside it is fine.");
        }
    }

    // What a deletion or a rename reserves in the other windows, beside what it looks for in their projects.
    [AvaloniaTest]
    public void Files_are_not_changed_while_another_window_opens_one_or_exports_outside_any_project()
    {
        var app = new BeutlApplication();
        (ProjectSessionRegistry first, EditorService firstEditors) = CreateWindow(app);
        (ProjectSessionRegistry second, EditorService secondEditors) = CreateWindow(app);
        var projects = new ProjectService(
            new ViewConfig(),
            TestShell.FontManager,
            TestShell.Notifications,
            secondEditors
        );
        using IDisposable services = second.AddServices(projects, secondEditors);
        EditorWorkspace own = firstEditors.WorkspaceFor(Add(first, TwoMainWindows.WriteProject("changed")));

        // The other window shows no project. An export there can read any file.
        using (secondEditors.ShellWorkspace.TryBeginOutputOperation())
            Assert.That(firstEditors.TryReserveForFileChange(own), Is.Null);
        using (IDisposable? reservation = firstEditors.TryReserveForFileChange(own))
        {
            Assert.That(reservation, Is.Not.Null);
            Assert.That(secondEditors.ShellWorkspace.TryBeginOutputOperation(), Is.Null);
        }

        // It shows one, whose own work goes on. Only a file it opens can be one that is about to go.
        ProjectSession shown = Add(second, TwoMainWindows.WriteProject("shown"));
        second.Activate(shown);
        using (secondEditors.TryBeginEditorFileOpen())
            Assert.That(firstEditors.TryReserveForFileChange(own), Is.Null);
        using (IDisposable? reservation = firstEditors.TryReserveForFileChange(own))
        {
            Assert.That(reservation, Is.Not.Null);
            Assert.That(secondEditors.TryBeginEditorFileOpen(), Is.Null);
            using IDisposable? write = secondEditors.WorkspaceFor(shown).TryBeginProjectFileWrite();
            Assert.That(write, Is.Not.Null);
        }

        using IDisposable? open = secondEditors.TryBeginEditorFileOpen();
        Assert.That(open, Is.Not.Null);
        GC.KeepAlive(projects);
    }

    // The editor service follows its registry weakly, and the ledger has its workspaces no other way.
    [AvaloniaTest]
    public void The_ledger_keeps_no_editor_service_alive()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry registry = new(app),
            other = new(app);
        string file = TwoMainWindows.WriteProject("collected");
        ProjectSession session = Add(registry, file);
        registry.Activate(session);
        (WeakReference editors, WeakReference workspace) = CreateAndForget(registry, session);

        Collect();

        Assert.Multiple(() =>
        {
            Assert.That(editors.IsAlive, Is.False);
            Assert.That(workspace.IsAlive, Is.False);
            Assert.That(registry.Ledger.GetServicesOfOthers(other), Is.Empty);
        });
        GC.KeepAlive(registry);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference Editors, WeakReference Workspace) CreateAndForget(
            ProjectSessionRegistry registry,
            ProjectSession session
        )
        {
            EditorService editors = CreateEditors(registry);
            var projects = new ProjectService(
                new ViewConfig(),
                TestShell.FontManager,
                TestShell.Notifications,
                editors
            );
            registry.AddServices(projects, editors);
            return (new WeakReference(editors), new WeakReference(editors.WorkspaceFor(session)));
        }
    }

    [AvaloniaTest]
    public void The_ledger_keeps_no_window_that_has_gone()
    {
        var app = new BeutlApplication();
        var left = new ProjectSessionRegistry(app);
        WeakReference[] gone = OpenAndCloseWindow(app);

        Collect();

        Assert.That(gone.Select(reference => reference.IsAlive), Is.All.False);
        GC.KeepAlive(left);
        GC.KeepAlive(app);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference[] OpenAndCloseWindow(BeutlApplication app)
        {
            (ProjectSessionRegistry registry, EditorService editors) = CreateWindow(app);
            string file = TwoMainWindows.WriteProject("gone");
            ProjectSession session = Add(registry, file);
            registry.Activate(session);
            // What a request under way holds when its window goes.
            _ = registry.TryReserve(file);
            _ = registry.Ledger.TryBeginOpening(registry);
            registry.Dispose();
            return [new WeakReference(registry), new WeakReference(editors), new WeakReference(session)];
        }
    }

    private static void Collect()
    {
        HeadlessTestHelpers.Settle();
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    private static (ProjectSessionRegistry Registry, EditorService Editors) CreateWindow(BeutlApplication app)
    {
        var registry = new ProjectSessionRegistry(app);
        return (registry, CreateEditors(registry));
    }

    private static EditorService CreateEditors(ProjectSessionRegistry registry) =>
        new(new ExtensionProvider(new ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices(), registry);

    private static ProjectSession Add(ProjectSessionRegistry registry, string? file = null) =>
        registry.Add(
            new Project
            {
                // A session holds a project that is in a file; nothing has to be there.
                Uri = UriHelper.CreateFromPath(
                    file ?? Path.Combine(Path.GetTempPath(), $"beutl-session-{Guid.NewGuid():N}.bep")
                ),
            },
            TestShell.FontManager.Fork()
        );
}
