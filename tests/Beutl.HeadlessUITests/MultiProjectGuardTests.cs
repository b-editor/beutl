using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.ExtensionsPages;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// Features that need the projects closed, or look for an open project, also know about the projects loaded in the
// background (#4795).
[TestFixture]
public sealed class MultiProjectGuardTests
{
    private bool _oldAutoCommitOnClose;
    private bool _oldAutoSaveSuppressed;

    private static ProjectSessionRegistry Registry => TestShell.Project.Sessions;

    [SetUp]
    public void SuppressBackgroundSaves()
    {
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        _oldAutoCommitOnClose = config.AutoCommitOnClose.Value;
        _oldAutoSaveSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        config.AutoCommitOnClose.Value = false;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
    }

    [TearDown]
    public void RestoreBackgroundSaves()
    {
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        EditViewModel.IsAutoSaveSuppressedForTesting = _oldAutoSaveSuppressed;
    }

    // The user is asked about the active project only; the background ones close keeping their edits, as an idle
    // unload does, whatever the answer for the active one.
    [AvaloniaTest]
    public async Task Closing_for_a_package_change_saves_and_closes_the_projects_in_the_background_too()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("package-background");
            string second = await CreateClosedProjectAsync("package-active");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            var backgroundEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Scene backgroundScene = backgroundEditor.Scene;
            backgroundScene.Duration.Value = MediaTime.FromSeconds(37);
            backgroundEditor.HistoryManager.Commit();
            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            Project active = TestShell.Project.CurrentProject.Value!;
            var handler = new PackageOperationHandler(
                TestShell.MainViewModel._beutlClients,
                TestShell.Editor,
                TestShell.Project
            );

            bool cancelled = await handler.HandleProjectCloseChoice(FAContentDialogResult.None, active);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(cancelled, Is.False);
                Assert.That(Registry.Sessions, Has.Count.EqualTo(2), "Cancelling closes nothing.");
            });

            bool closed = await handler.HandleProjectCloseChoice(FAContentDialogResult.Primary, active);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(closed, Is.True);
                Assert.That(Registry.Sessions, Is.Empty);
                Assert.That(
                    CoreSerializer.RestoreFromUri<Scene>(backgroundScene.Uri!).Duration.Value,
                    Is.EqualTo(MediaTime.FromSeconds(37))
                );
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A link to a hosted repository whose clone is loaded in the background shows that project, as selecting it in
    // the project list does, instead of offering to open or clone it again.
    [AvaloniaTest]
    public async Task A_repository_link_activates_its_project_loaded_in_the_background()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Guid repositoryId = Guid.NewGuid();
        Project linked = await git.CreateProjectAsync("repository-link-background", "linked", initialize: false);
        string linkedFile = linked.Uri!.LocalPath;
        string root = Path.GetDirectoryName(linkedFile)!;
        await GitTestSupport.RunGitAsync(git.GitPath, root, "init");
        await GitTestSupport.RunGitAsync(
            git.GitPath,
            root,
            "remote",
            "add",
            "origin",
            $"{BeutlApiApplication.BaseUrl}/api/v3/git/{repositoryId:D}.git"
        );
        await git.CreateProjectAsync("repository-link-active", "active", initialize: false);
        Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.SameAs(linked));
        var window = new Window { Width = 400, Height = 300 };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            window.Show();
            var request = new RepositoryOpenRequest(repositoryId, null);

            await TestShell
                .MainViewModel.RepositoryClone.OpenAsync(window, request)
                .WaitAsync(TimeSpan.FromSeconds(30));
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(linked));
                Assert.That(Registry.Sessions, Has.Count.EqualTo(2));
            });

            await TestShell
                .MainViewModel.RepositoryClone.OpenAsync(window, request)
                .WaitAsync(TimeSpan.FromSeconds(30));
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(linked));
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(Strings.HostedGit_ProjectAlreadyOpen)
                );
            });
        }
        finally
        {
            window.Close();
        }
    }

    // A background project that cannot be saved for its close snapshot stops a package change without asking, as its
    // idle unload does, and quitting asks about it by its file (#4925).
    [AvaloniaTest]
    public async Task A_background_project_whose_close_snapshot_fails_is_named_and_not_asked_about_for_a_package()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(autoCommitOnClose: true);
        Project tracked = await git.CreateProjectAsync("snapshot-package-background", "snapshot-package-background");
        string trackedFile = tracked.Uri!.LocalPath;
        string other = await CreateClosedProjectAsync("snapshot-package-active");
        await TestShell.Project.OpenProject(other);
        HeadlessTestHelpers.Settle();
        Project active = TestShell.Project.CurrentProject.Value!;
        ProjectSession background = Registry.Find(trackedFile)!;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
                TestShell.Project.CurrentTransition is null
                && Registry.Sessions.All(s => !TestShell.Editor.WorkspaceFor(s).Activity.HasActiveLeases),
            message: "The loaded projects did not settle."
        );
        var coordinator = (VersionControlCoordinator)TestShell.Editor.WorkspaceFor(background).VersionControl!;
        Assert.That(coordinator.IsTracked.Value, Is.True);
        var asked = new List<string>();
        coordinator.ConfirmCloseWithoutSnapshotAsync = (project, _) =>
        {
            asked.Add(project);
            return Task.FromResult(true);
        };
        var handler = new PackageOperationHandler(
            TestShell.MainViewModel._beutlClients,
            TestShell.Editor,
            TestShell.Project
        );
        using var notifications = new NotificationCapture(TestShell.Notifications);

        using (
            StorageWriteTransaction.InjectFaultsForTesting(
                (step, path) =>
                {
                    if (step == StorageWriteStep.Replace && path == trackedFile)
                        throw new IOException("Injected close-snapshot save failure.");
                }
            )
        )
        {
            bool closed = await handler.HandleProjectCloseChoice(FAContentDialogResult.Primary, active);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(closed, Is.False);
                Assert.That(asked, Is.Empty, "A package change asks only about the active project.");
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(
                    notifications.All.Where(n => n.Type == NotificationType.Warning).Select(n => n.Message),
                    Has.Some.Contains(trackedFile)
                );
            });

            await TestShell.Project.CloseAllProjectsAsync();
            HeadlessTestHelpers.Settle();
        }

        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.EqualTo(new[] { trackedFile }));
            Assert.That(Registry.Sessions, Is.Empty);
        });
    }

    private static async Task<string> CreateClosedProjectAsync(string name)
    {
        Project project = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                name,
                TestShell.NewWorkspace($"multi-project-guard-{name}")
            )
        )!;
        HeadlessTestHelpers.Settle();
        string file = project.Uri!.LocalPath;
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        return file;
    }
}
