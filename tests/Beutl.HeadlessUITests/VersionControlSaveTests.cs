using System.Reactive.Linq;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.ViewModels.ExtensionsPages;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;
using static Beutl.HeadlessUITests.GitTestSupport;
using static Beutl.Testing.Headless.HeadlessTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class VersionControlSaveTests
{
    [AvaloniaTest]
    public async Task Save_all_does_not_snapshot_partially_saved_files()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: true,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync("version-control-partial-save", "partial-save");

        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        int commitsBeforeSave = await CountCommitsAsync(git.GitPath, projectRoot);
        var failedCommands = new FailedSaveOperation();
        var failedItem = new Scene { Uri = new Uri(Path.Combine(projectRoot, "failed.scene")) };
        TestShell.Editor.TabItems.Add(
            new EditorTabItem(new FailedSaveEditorContext(failedItem, failedCommands.SaveAsync))
        );
        project.Variables.Value["partially-saved"] = "true";

        await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();

        int commitsAfterSave = await CountCommitsAsync(git.GitPath, projectRoot);
        int saveSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "save");
        WorkspaceStatus status = await TestShell.VersionControl.CurrentService!.GetStatusAsync(CancellationToken.None);
        Project persisted = CoreSerializer.RestoreFromUri<Project>(project.Uri);
        Assert.Multiple(() =>
        {
            Assert.That(failedCommands.SaveCalls, Is.EqualTo(1));
            Assert.That(persisted.Variables.Value["partially-saved"], Is.EqualTo("true"));
            Assert.That(commitsAfterSave, Is.EqualTo(commitsBeforeSave));
            Assert.That(saveSnapshots, Is.Zero);
            Assert.That(status.IsClean, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Opening_and_auto_save_hash_updates_leave_pending_files_uncommitted()
    {
        bool oldAutoSave = EditViewModel.IsAutoSaveSuppressedForTesting;
        try
        {
            // Inside the try, so the shell resets before auto-save is back on.
            await using RealGitScope git = await RealGitScope.StartAsync(
                autoCommitOnSave: true,
                autoCommitOnClose: false,
                useLfsWhenAvailable: false
            );
            EditViewModel.IsAutoSaveSuppressedForTesting = false;
            Project project = await git.CreateProjectAsync(
                "version-control-background-media",
                "tracked",
                initialize: false
            );
            string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            Scene scene = project.Items.OfType<Scene>().Single();
            byte[] png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
            );
            void AddMedia(string name)
            {
                string media = Path.Combine(projectRoot, name + ".png");
                File.WriteAllBytes(media, png);
                var source = new Beutl.Media.Source.ImageSource();
                source.ReadFrom(new Uri(media));
                var element = new Element
                {
                    Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, name + ".belm")),
                };
                element.Objects.Add(new Beutl.Graphics.SourceImage { Source = { Value = source } });
                scene.Children.Add(element);
            }
            AddMedia("old");
            CoreSerializer.StoreToUri(scene, scene.Uri!);
            Assert.That(
                await GitTestSupport.InitializeCurrentProjectAsync(project, _ =>
                    Task.FromResult<GitIdentity?>(new GitIdentity("Beutl Headless Test", "headless@example.invalid"))
                ),
                Is.True
            );
            int initialCommits = await CountCommitsAsync(git.GitPath, projectRoot);
            File.WriteAllText(Path.Combine(projectRoot, "pending.txt"), "Work the user has not committed.");
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            await editor.WaitForMediaFingerprintsAsync();
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).MediaFingerprints, Has.Count.EqualTo(1));
            Assert.That(await CountCommitsAsync(git.GitPath, projectRoot), Is.EqualTo(initialCommits));

            AddMedia("new");
            editor.HistoryManager.Commit("Add media");
            HeadlessTestHelpers.Settle();
            await editor.WaitForMediaFingerprintsAsync();
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).MediaFingerprints, Has.Count.EqualTo(2));
            Assert.That(await CountCommitsAsync(git.GitPath, projectRoot), Is.EqualTo(initialCommits));
            Assert.That(await CountSnapshotsAsync(git.GitPath, projectRoot, "save"), Is.Zero);
            Assert.That(
                await RunGitAsync(git.GitPath, projectRoot, "ls-tree", "-r", "--name-only", "HEAD"),
                Does.Not.Contain("pending.txt")
            );
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = oldAutoSave;
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Delayed_media_fingerprints_are_recorded_by_the_next_save(bool saveAll)
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: true,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        var release = new TaskCompletionSource();
        try
        {
            Project project = await git.CreateProjectAsync($"version-control-delayed-media-{saveAll}", "tracked");
            string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            await editor.WaitForMediaFingerprintsAsync();
            string media = Path.Combine(projectRoot, "image.png");
            File.WriteAllBytes(
                media,
                Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
                )
            );
            using (editor.HistoryManager.SuppressRecording())
            {
                var element = new Element
                {
                    Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "media.belm")),
                };
                var source = new Beutl.Media.Source.ImageSource();
                source.ReadFrom(new Uri(media));
                element.Objects.Add(new Beutl.Graphics.SourceImage { Source = { Value = source } });
                scene.Children.Add(element);
            }
            var entered = new TaskCompletionSource();
            editor.CaptureMediaFingerprints = async (value, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                await new Beutl.Editor.MissingMediaService(
                    TestShell.FontManager,
                    TestShell.Decoders
                ).UpdateFingerprintsAsync(value, token);
            };
            if (saveAll)
                await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();
            else
                await TestShell.MainViewModel.MenuBar.Save.ExecuteAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(await CountSnapshotsAsync(git.GitPath, projectRoot, "save"), Is.EqualTo(1));
            // An ordinary auto-save must not cancel the explicit save that is
            // waiting for its media hash, nor request a snapshot of its own.
            scene.Duration.Value += MediaTime.FromSeconds(1);
            editor.HistoryManager.Commit("Edit while hashing");
            HeadlessTestHelpers.Settle();
            await TestShell.WaitForProjectWritesAsync();
            release.SetResult();
            await editor.WaitForMediaFingerprintsAsync();
            // The save wrote the scene file before the media were hashed, so it references no fingerprint file,
            // and the update writes none and asks for no snapshot. The scene keeps the fingerprints instead.
            string hash = scene.MediaFingerprints[new Uri(media).AbsoluteUri].Sha256;
            Assert.That(File.Exists(MediaFingerprintFile.GetPath(scene.Uri!.LocalPath)), Is.False);
            Assert.That(await CountSnapshotsAsync(git.GitPath, projectRoot, "save"), Is.EqualTo(1));

            // The next save writes them, and its snapshot records them.
            if (saveAll)
                await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();
            else
                await TestShell.MainViewModel.MenuBar.Save.ExecuteAsync();
            await editor.WaitForMediaFingerprintsAsync();
            string relativeScene = Path.GetRelativePath(projectRoot, scene.Uri.LocalPath).Replace('\\', '/');
            string committedScene = await RunGitAsync(git.GitPath, projectRoot, "show", $"HEAD:{relativeScene}");
            string relativeFingerprints = Path.GetRelativePath(
                    projectRoot,
                    MediaFingerprintFile.GetPath(scene.Uri.LocalPath)
                )
                .Replace('\\', '/');
            string committedFingerprints = await RunGitAsync(
                git.GitPath,
                projectRoot,
                "show",
                $"HEAD:{relativeFingerprints}"
            );
            Assert.That(committedFingerprints, Does.Contain(hash));
            Assert.That(committedScene, Does.Contain("\"MediaFingerprintFile\": \"media-fingerprints.json\""));
            Assert.That(committedScene, Does.Not.Contain(nameof(Scene.MediaFingerprints)));
            Assert.That(await CountSnapshotsAsync(git.GitPath, projectRoot, "save"), Is.EqualTo(2));
            Assert.That(
                (await TestShell.VersionControl.CurrentService!.GetStatusAsync(CancellationToken.None)).IsClean,
                Is.True
            );
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Saving_after_only_a_media_timestamp_changed_leaves_the_scene_and_history_alone()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: true,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project project = await git.CreateProjectAsync("version-control-media-timestamp", "tracked");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        Scene scene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        await editor.WaitForMediaFingerprintsAsync();
        string media = Path.Combine(projectRoot, "image.png");
        File.WriteAllBytes(
            media,
            Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
            )
        );
        using (editor.HistoryManager.SuppressRecording())
        {
            var element = new Element
            {
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "media.belm")),
            };
            var source = new Beutl.Media.Source.ImageSource();
            source.ReadFrom(new Uri(media));
            element.Objects.Add(new Beutl.Graphics.SourceImage { Source = { Value = source } });
            scene.Children.Add(element);
        }
        // Hash the media before the first save, which then writes the fingerprints with the scene.
        editor.ScheduleMediaFingerprints();
        await editor.WaitForMediaFingerprintsAsync();
        await TestShell.MainViewModel.MenuBar.Save.ExecuteAsync();
        await editor.WaitForMediaFingerprintsAsync();
        Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri).MediaFingerprints, Has.Count.EqualTo(1));
        Assert.That(
            (await TestShell.VersionControl.CurrentService!.GetStatusAsync(CancellationToken.None)).IsClean,
            Is.True
        );
        // The fingerprints are committed in their own file next to the scene, not in the scene file.
        string fingerprintFile = MediaFingerprintFile.GetPath(scene.Uri.LocalPath);
        string relativeFingerprints = Path.GetRelativePath(projectRoot, fingerprintFile).Replace('\\', '/');
        Assert.That(
            (await RunGitAsync(git.GitPath, projectRoot, "ls-tree", "-r", "--name-only", "HEAD")).Split('\n'),
            Does.Contain(relativeFingerprints)
        );
        Assert.That(File.ReadAllText(scene.Uri.LocalPath), Does.Not.Contain(nameof(Scene.MediaFingerprints)));
        int snapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "save");
        byte[] savedScene = File.ReadAllBytes(scene.Uri.LocalPath);
        byte[] savedFingerprints = File.ReadAllBytes(fingerprintFile);
        DateTime fingerprintsWritten = File.GetLastWriteTimeUtc(fingerprintFile);

        // As after a checkout on another machine: the same file with another timestamp.
        File.SetLastWriteTimeUtc(media, File.GetLastWriteTimeUtc(media).AddHours(-3));
        await TestShell.MainViewModel.MenuBar.Save.ExecuteAsync();
        await editor.WaitForMediaFingerprintsAsync();

        int snapshotsAfter = await CountSnapshotsAsync(git.GitPath, projectRoot, "save");
        bool clean = (await TestShell.VersionControl.CurrentService!.GetStatusAsync(CancellationToken.None)).IsClean;
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(scene.Uri.LocalPath), Is.EqualTo(savedScene));
            Assert.That(File.ReadAllBytes(fingerprintFile), Is.EqualTo(savedFingerprints));
            Assert.That(
                File.GetLastWriteTimeUtc(fingerprintFile),
                Is.EqualTo(fingerprintsWritten),
                "The fingerprint file is not rewritten."
            );
            Assert.That(snapshotsAfter, Is.EqualTo(snapshots));
            Assert.That(clean, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Explicit_save_persists_element_edits_when_auto_save_is_disabled()
    {
        await TestReset.ResetShellAsync();
        bool oldAutoSave = EditViewModel.IsAutoSaveSuppressedForTesting;
        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            string location = Path.Combine(BeutlHomeIsolation.CurrentHome!, "explicit-element-save");
            Directory.CreateDirectory(location);
            Project project = (
                await TestShell.Project.CreateProject(640, 480, new Rational(30), 44100, "explicit-save", location)
            )!;
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
            await AddRectangleAsync(adder);
            HeadlessTestHelpers.Settle();
            Element element = scene.Children.Single();
            element.Name.Value = "saved-without-auto-save";

            await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();

            Element persisted = CoreSerializer.RestoreFromUri<Element>(element.Uri!);
            Assert.That(persisted.Name.Value, Is.EqualTo("saved-without-auto-save"));
        }
        finally
        {
            try
            {
                await TestReset.ResetShellAsync();
            }
            finally
            {
                EditViewModel.IsAutoSaveSuppressedForTesting = oldAutoSave;
            }
        }
    }

    [AvaloniaTest]
    public async Task Explicit_save_creates_one_snapshot_and_a_second_clean_save_creates_none()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: true,
            autoCommitOnClose: true,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync("version-control-save", "tracked");

        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        Assert.That(await CountCommitsAsync(git.GitPath, projectRoot), Is.EqualTo(1));

        Scene scene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        Assert.That(
            editor.GetService(typeof(IProjectVersionControlService)),
            Is.SameAs(TestShell.VersionControl.CurrentService)
        );

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await AddRectangleAsync(adder);
        HeadlessTestHelpers.Settle();

        await TestShell.MainViewModel.MenuBar.Save.ExecuteAsync();
        int afterFirstSave = await CountCommitsAsync(git.GitPath, projectRoot);
        int saveSnapshotsAfterFirstSave = await CountSnapshotsAsync(git.GitPath, projectRoot, "save");

        await TestShell.MainViewModel.MenuBar.Save.ExecuteAsync();
        int afterSecondSave = await CountCommitsAsync(git.GitPath, projectRoot);
        int saveSnapshotsAfterSecondSave = await CountSnapshotsAsync(git.GitPath, projectRoot, "save");

        Assert.Multiple(() =>
        {
            Assert.That(afterFirstSave, Is.EqualTo(2));
            Assert.That(saveSnapshotsAfterFirstSave, Is.EqualTo(1));
            Assert.That(afterSecondSave, Is.EqualTo(2));
            Assert.That(saveSnapshotsAfterSecondSave, Is.EqualTo(1));
        });

        await File.WriteAllTextAsync(Path.Combine(projectRoot, "close-marker.txt"), "close\n");
        await TestShell.MainViewModel.MenuBar.CloseProject.ExecuteAsync();
        int afterClose = await CountCommitsAsync(git.GitPath, projectRoot);
        int closeSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "close");

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(afterClose, Is.EqualTo(3));
            Assert.That(closeSnapshots, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Explicit_save_reports_snapshot_failure_without_reporting_file_save_failure(bool saveAll)
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: true,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync(
            $"version-control-save-snapshot-warning-{saveAll}",
            "snapshot-warning"
        );

        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        Scene scene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await AddRectangleAsync(adder);
        HeadlessTestHelpers.Settle();

        string hookPath = Path.Combine(projectRoot, ".git", "hooks", "pre-commit");
        // A rejecting hook explains itself on stderr; the warning has to pass that on.
        const string hookReason = "pre-commit: simulated lint rejection";
        await File.WriteAllTextAsync(hookPath, $"#!/bin/sh\necho '{hookReason}' >&2\nexit 17\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hookPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        if (saveAll)
        {
            await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();
        }
        else
        {
            await TestShell.MainViewModel.MenuBar.Save.ExecuteAsync();
        }

        HeadlessTestHelpers.Settle();
        Notification[] observed = notifications.All.ToArray();
        string savedScene = await File.ReadAllTextAsync(scene.Uri!.LocalPath);
        int commitCount = await CountCommitsAsync(git.GitPath, projectRoot);
        Assert.Multiple(() =>
        {
            Assert.That(savedScene, Does.Contain(".belm"));
            Assert.That(observed.Count(item => item.Type == NotificationType.Success), Is.EqualTo(1));
            Assert.That(observed.Count(item => item.Type == NotificationType.Warning), Is.EqualTo(1));
            Assert.That(
                observed.Count(item =>
                    item.Type == NotificationType.Warning && item.Message.Contains(hookReason, StringComparison.Ordinal)
                ),
                Is.EqualTo(1),
                "The snapshot warning must carry the hook's reason."
            );
            Assert.That(observed.Any(item => item.Type == NotificationType.Error), Is.False);
            Assert.That(observed.Any(item => item.Message == MessageStrings.OperationFailed), Is.False);
            Assert.That(commitCount, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Initialization_publishes_tracked_state_and_disables_the_enable_command()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(useLfsWhenAvailable: false);

        GitAvailability availability = await TestShell.VersionControl.GetAvailabilityAsync();
        Assert.That(availability.State, Is.EqualTo(GitAvailabilityState.Installed));

        await git.CreateProjectAsync("version-control-tracked-state", "tracked-state", initialize: false);

        var enableCommand = (System.Windows.Input.ICommand)TestShell.MainViewModel.MenuBar.EnableVersionControl;
        Assert.Multiple(() =>
        {
            Assert.That(TestShell.VersionControl.IsTracked.Value, Is.False);
            Assert.That(enableCommand.CanExecute(null), Is.True);
        });

        bool initialized = await GitTestSupport.InitializeCurrentProjectAsync(
            TestShell.Project.CurrentProject.Value!,
            _ => Task.FromResult<GitIdentity?>(new GitIdentity("Beutl Headless Test", "headless@example.invalid"))
        );
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(initialized, Is.True);
            Assert.That(TestShell.VersionControl.IsTracked.Value, Is.True);
            Assert.That(enableCommand.CanExecute(null), Is.False);
            Assert.That(
                ((System.Windows.Input.ICommand)TestShell.MainViewModel.MenuBar.CommitVersion).CanExecute(null),
                Is.True
            );
        });
    }

    [AvaloniaTest]
    public async Task New_project_dialog_opens_the_editor_after_git_records_the_first_version()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnClose: true,
            useLfsWhenAvailable: false
        );
        var editorStates = new List<(ProjectLifecycleActivity Activity, bool Enabled)>();
        var disabledEditors = new List<ProjectLifecycleActivity>();
        var subscriptions = new List<IDisposable>();
        System.Collections.Specialized.NotifyCollectionChangedEventHandler onTabsChanged = (_, e) =>
        {
            foreach (EditorTabItem item in e.NewItems?.OfType<EditorTabItem>() ?? [])
            {
                IEditorContext context = item.Context.Value;
                editorStates.Add((TestShell.Editor.LifecycleActivity.Value, context.IsEnabled.Value));
                subscriptions.Add(
                    context.IsEnabled.Subscribe(enabled =>
                    {
                        if (!enabled)
                        {
                            disabledEditors.Add(TestShell.Editor.LifecycleActivity.Value);
                        }
                    })
                );
            }
        };

        try
        {
            ((System.Collections.Specialized.INotifyCollectionChanged)TestShell.Editor.TabItems).CollectionChanged +=
                onTabsChanged;
            string location = Path.Combine(BeutlHomeIsolation.CurrentHome!, "version-control-new-project-dialog");
            Directory.CreateDirectory(location);
            int identityRequests = 0;
            TestShell.VersionControl.RequestIdentityAsync = _ =>
            {
                identityRequests++;
                return Task.FromResult<GitIdentity?>(
                    new GitIdentity("Beutl Headless Test", "headless@example.invalid")
                );
            };
            var viewModel = new CreateNewProjectViewModel(
                TestShell.Project,
                TestShell.VersionControl,
                TestShell.Configuration
            );
            await WaitUntilAsync(() => viewModel.IsGitAvailable.Value);
            viewModel.Location.Value = location;
            viewModel.Name.Value = "dialog-tracked";
            viewModel.TrackHistory.Value = true;
            await viewModel.Checking;
            HeadlessTestHelpers.Settle();

            await viewModel.Create.ExecuteAsync();
            HeadlessTestHelpers.Settle();

            Project project = TestShell.Project.CurrentProject.Value!;
            string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            string? repositoryRoot = TestShell.VersionControl.CurrentService?.Repository?.ProjectRoot;
            int commits = await CountCommitsAsync(git.GitPath, projectRoot);
            string status = await RunGitAsync(git.GitPath, projectRoot, "status", "--porcelain");
            Assert.Multiple(() =>
            {
                Assert.That(identityRequests, Is.EqualTo(1));
                Assert.That(commits, Is.EqualTo(1));
                Assert.That(status.Trim(), Is.Empty);
                Assert.That(TestShell.VersionControl.IsTracked.Value, Is.True);
                Assert.That(
                    repositoryRoot is not null && FilePathComparison.AreSameCanonicalPath(repositoryRoot, projectRoot),
                    Is.True,
                    $"Repository root '{repositoryRoot}' should match project root '{projectRoot}'."
                );
                // The editor opens once, behind the progress view, and is never disabled for Git.
                Assert.That(editorStates, Is.EqualTo(new[] { (ProjectLifecycleActivity.CreatingProject, true) }));
                Assert.That(disabledEditors, Is.Empty);
                Assert.That(TestShell.Editor.TabItems.Single().Context.Value.IsEnabled.Value, Is.True);
                Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.None));
            });

            await TestShell.MainViewModel.MenuBar.CloseProject.ExecuteAsync();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                // Closing disables the editor only behind the progress view.
                Assert.That(disabledEditors, Is.Not.Empty);
                Assert.That(disabledEditors, Has.All.EqualTo(ProjectLifecycleActivity.ClosingProject));
                Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.None));
            });
        }
        finally
        {
            ((System.Collections.Specialized.INotifyCollectionChanged)TestShell.Editor.TabItems).CollectionChanged -=
                onTabsChanged;
            foreach (IDisposable subscription in subscriptions)
            {
                subscription.Dispose();
            }
        }
    }

    [AvaloniaTest]
    public async Task Enabling_version_control_disables_the_open_editor_only_behind_the_progress_view()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(useLfsWhenAvailable: false);
        var editorStates = new List<(bool Enabled, ProjectLifecycleActivity Activity)>();
        IDisposable? subscription = null;

        try
        {
            Project project = await git.CreateProjectAsync(
                "version-control-enable-progress",
                "enable-progress",
                initialize: false
            );
            IEditorContext editor = TestShell.Editor.TabItems.Single().Context.Value;
            subscription = editor
                .IsEnabled.Skip(1)
                .Subscribe(enabled => editorStates.Add((enabled, TestShell.Editor.LifecycleActivity.Value)));
            var identityRequests = new List<(bool EditorEnabled, ProjectLifecycleActivity Activity)>();

            bool initialized = await GitTestSupport.InitializeCurrentProjectAsync(project, _ =>
            {
                identityRequests.Add((editor.IsEnabled.Value, TestShell.Editor.LifecycleActivity.Value));
                return Task.FromResult<GitIdentity?>(
                    new GitIdentity("Beutl Headless Test", "headless@example.invalid")
                );
            });
            HeadlessTestHelpers.Settle();

            string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            int commits = await CountCommitsAsync(git.GitPath, projectRoot);
            string status = await RunGitAsync(git.GitPath, projectRoot, "status", "--porcelain");
            Assert.Multiple(() =>
            {
                Assert.That(initialized, Is.True);
                Assert.That(commits, Is.EqualTo(1));
                Assert.That(status.Trim(), Is.Empty);
                Assert.That(TestShell.VersionControl.IsTracked.Value, Is.True);
                // The identity is asked for while the editor is usable and in view.
                Assert.That(identityRequests, Is.EqualTo(new[] { (true, ProjectLifecycleActivity.None) }));
                // Both attempts, before and after the identity prompt, disable the editor only behind the
                // progress view.
                Assert.That(
                    editorStates,
                    Is.EqualTo(
                        new[]
                        {
                            (false, ProjectLifecycleActivity.EnablingVersionControl),
                            (true, ProjectLifecycleActivity.EnablingVersionControl),
                            (false, ProjectLifecycleActivity.EnablingVersionControl),
                            (true, ProjectLifecycleActivity.EnablingVersionControl),
                        }
                    )
                );
                Assert.That(editor.IsEnabled.Value, Is.True);
                Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.None));
            });
        }
        finally
        {
            subscription?.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Discovered_repository_hygiene_finishes_before_tracked_service_publication()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync("version-control-auto-hygiene", "auto-hygiene");

        string projectFile = project.Uri!.LocalPath;
        string projectRoot = Path.GetDirectoryName(projectFile)!;
        int initialCommitCount = await CountCommitsAsync(git.GitPath, projectRoot);
        await TestShell.MainViewModel.MenuBar.CloseProject.ExecuteAsync();
        File.Delete(Path.Combine(projectRoot, ".gitignore"));
        File.Delete(Path.Combine(projectRoot, ".gitattributes"));

        await TestShell.Project.OpenProject(projectFile);
        await WaitUntilAsync(() => TestShell.VersionControl.CurrentService?.Repository is not null);
        string staged = await RunGitAsync(git.GitPath, projectRoot, "diff", "--cached", "--name-only");
        int finalCommitCount = await CountCommitsAsync(git.GitPath, projectRoot);

        Assert.Multiple(() =>
        {
            Assert.That(
                File.ReadAllText(Path.Combine(projectRoot, ".gitignore")),
                Is.EqualTo("**/.beutl/\n*.[tT][mM][pP]\n")
            );
            Assert.That(
                File.ReadAllText(Path.Combine(projectRoot, ".gitattributes")),
                Does.Contain("*.[bB][eE][pP] text eol=lf\n")
            );
            Assert.That(finalCommitCount, Is.EqualTo(initialCommitCount));
            Assert.That(staged, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task Identity_view_model_prefills_the_os_user_and_writes_the_repository_identity()
    {
        var viewModel = new GitIdentityDialogViewModel();

        Assert.That(viewModel.Name.Value, Is.EqualTo(Environment.UserName));
        viewModel.Email.Value = "local@example.invalid";
        GitIdentity identity = viewModel.CreateIdentity();

        Assert.That(identity, Is.EqualTo(new GitIdentity(Environment.UserName, "local@example.invalid")));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Save_reserves_the_workspace_while_an_extension_writes_files(bool saveAll)
    {
        await TestReset.ResetShellAsync();
        try
        {
            BlockingSaveOperation blocking = await CreateProjectWithBlockingEditorAsync(
                saveAll ? "save-all-workspace-lease" : "save-workspace-lease"
            );

            Task save = saveAll
                ? TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync()
                : TestShell.MainViewModel.MenuBar.Save.ExecuteAsync();
            try
            {
                await WaitUntilAsync(() => blocking.SaveEntered, message: "The extension save never started.");

                using IDisposable? blockedMutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
                Assert.That(
                    blockedMutation,
                    Is.Null,
                    "A worktree mutation must not start while an extension is still writing files."
                );
            }
            finally
            {
                // A failed assertion must not leave the extension save parked: it holds the
                // process-wide write lease, which would wedge every later test in the assembly.
                blocking.Release();
            }

            // Awaiting an unbounded pending save would turn a lease deadlock into a hung CI job
            // instead of a failing test.
            await WaitUntilAsync(() => save.IsCompleted, message: "The save never completed.");
            await save;

            using IDisposable? mutationAfterSave = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
            Assert.That(mutationAfterSave, Is.Not.Null, "The write lease must be released once every save completed.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static async Task<BlockingSaveOperation> CreateProjectWithBlockingEditorAsync(string directoryName)
    {
        string location = Path.Combine(BeutlHomeIsolation.CurrentHome!, directoryName);
        Directory.CreateDirectory(location);
        Project project = (
            await TestShell.Project.CreateProject(640, 480, new Rational(30), 44100, directoryName, location)
        )!;
        HeadlessTestHelpers.Settle();

        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        var blocking = new BlockingSaveOperation();
        var blockingItem = new Scene { Uri = new Uri(Path.Combine(projectRoot, "blocking.scene")) };
        var tabItem = new EditorTabItem(new FailedSaveEditorContext(blockingItem, blocking.SaveAsync));
        TestShell.Editor.TabItems.Add(tabItem);
        TestShell.Editor.SelectedTabItem.Value = tabItem;
        HeadlessTestHelpers.Settle();
        return blocking;
    }

    private static string ToRepositoryPath(string repositoryRoot, string path)
    {
        return Path.GetRelativePath(repositoryRoot, path).Replace(Path.DirectorySeparatorChar, '/');
    }

    private static async Task<int> CountCommitsAsync(string gitPath, string repositoryRoot)
    {
        string output = await RunGitAsync(gitPath, repositoryRoot, "rev-list", "--count", "HEAD");
        return int.Parse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> CountSnapshotsAsync(string gitPath, string repositoryRoot, string kind)
    {
        string output = await RunGitAsync(gitPath, repositoryRoot, "log", "--format=%B");
        return CountOccurrences(output, $"Beutl-Snapshot: {kind}");
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    [AvaloniaTest]
    public async Task Initial_revision_records_editor_state_that_autosave_has_not_written()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync(
            "version-control-initial-revision",
            "initial-revision",
            initialize: false
        );
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;

        Scene scene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await TestShell.WaitForProjectWritesAsync();
        using (editor.HistoryManager.SuppressRecording())
            await AddRectangleAsync(adder);
        HeadlessTestHelpers.Settle();

        bool initialized = await GitTestSupport.InitializeCurrentProjectAsync(
            TestShell.Project.CurrentProject.Value!,
            _ => Task.FromResult<GitIdentity?>(new GitIdentity("Beutl Headless Test", "headless@example.invalid"))
        );
        Assert.That(initialized, Is.True);

        WorkspaceStatus status = await TestShell.VersionControl.CurrentService!.GetStatusAsync(CancellationToken.None);
        string committedScene = await RunGitAsync(
            git.GitPath,
            projectRoot,
            "show",
            $"HEAD:{ToRepositoryPath(projectRoot, scene.Uri!.LocalPath)}"
        );
        int commits = await CountCommitsAsync(git.GitPath, projectRoot);

        Assert.Multiple(() =>
        {
            Assert.That(commits, Is.EqualTo(1));
            Assert.That(status.IsClean, Is.True);
            Assert.That(committedScene, Does.Contain(".belm"));
        });
    }

    [AvaloniaTest]
    public async Task Close_snapshot_records_editor_state_that_autosave_has_not_written()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: true,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync("version-control-close-persists", "close-persists");

        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        Scene scene = project.Items.OfType<Scene>().Single();
        string scenePath = ToRepositoryPath(projectRoot, scene.Uri!.LocalPath);
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await AddRectangleAsync(adder);
        HeadlessTestHelpers.Settle();

        await TestShell.MainViewModel.MenuBar.CloseProject.ExecuteAsync();

        string committedScene = await RunGitAsync(git.GitPath, projectRoot, "show", $"HEAD:{scenePath}");
        string statusOutput = await RunGitAsync(git.GitPath, projectRoot, "status", "--porcelain");
        int closeSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "close");

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(closeSnapshots, Is.EqualTo(1));
            Assert.That(committedScene, Does.Contain(".belm"));
            Assert.That(statusOutput.Trim(), Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task Switching_projects_keeps_the_unsaved_edits_and_leaves_the_close_snapshot_to_the_close()
    {
        bool oldAutoSave = EditViewModel.IsAutoSaveSuppressedForTesting;

        try
        {
            // Inside the try, so the shell resets before auto-save is back on.
            await using RealGitScope git = await RealGitScope.StartAsync(
                autoCommitOnSave: false,
                autoCommitOnClose: true,
                useLfsWhenAvailable: false
            );
            Project original = await git.CreateProjectAsync(
                "shared-scene-on-close",
                "original",
                width: 320,
                height: 180
            );
            string projectRoot = Path.GetDirectoryName(original.Uri!.LocalPath)!;

            Scene scene = original.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            string alternate = Path.Combine(projectRoot, "alternate.bep");
            File.Copy(original.Uri.LocalPath, alternate);

            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            scene.Duration.Value = MediaTime.FromSeconds(73);
            MediaTime saved = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value;
            Assert.That(saved, Is.Not.EqualTo(scene.Duration.Value));

            await TestShell.Project.OpenProject(alternate);
            Project opened = TestShell.Project.CurrentProject.Value!;
            Scene openedScene = opened.Items.OfType<Scene>().Single();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(opened.Uri!.LocalPath, Is.EqualTo(alternate));
                Assert.That(
                    TestShell.Project.Sessions.Find(original),
                    Is.Not.Null,
                    "The original project stays loaded."
                );
                Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)), "Its edit stays in memory.");
                Assert.That(openedScene.Duration.Value, Is.EqualTo(saved), "The other project reads what is on disk.");
            });
            Assert.That(
                await CountSnapshotsAsync(git.GitPath, projectRoot, "close"),
                Is.Zero,
                "A deactivation records no close snapshot."
            );

            Assert.That(
                await TestShell.Project.TryCloseProjectAsync(original, ProjectService.ProjectCloseIntent.SaveChanges),
                Is.True
            );
            HeadlessTestHelpers.Settle();

            int closeSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "close");
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(opened));
                Assert.That(
                    CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value,
                    Is.EqualTo(MediaTime.FromSeconds(73)),
                    "The close saves the edits it kept."
                );
                Assert.That(closeSnapshots, Is.EqualTo(1));
            });
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = oldAutoSave;
        }
    }

    [AvaloniaTest]
    public async Task Switching_branches_is_refused_while_another_project_in_the_folder_is_loaded()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project original = await git.CreateProjectAsync("worktree-shared", "original");
        string projectRoot = Path.GetDirectoryName(original.Uri!.LocalPath)!;
        await RunGitAsync(git.GitPath, projectRoot, "branch", "other");
        string alternate = Path.Combine(projectRoot, "alternate.bep");
        File.Copy(original.Uri.LocalPath, alternate);
        await TestShell.Project.OpenProject(alternate);
        await TestShell.Project.OpenProject(original.Uri.LocalPath);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(original));
        VersionControlCoordinator coordinator = TestShell.VersionControl;
        await WaitUntilAsync(() => coordinator.CurrentService?.Repository is not null);
        coordinator.ConfirmSwitchBranchAsync = (_, _) => Task.FromResult(true);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        bool switched = await coordinator.SwitchBranchAsync("other");
        string branch = (await RunGitAsync(git.GitPath, projectRoot, "branch", "--show-current")).Trim();

        Assert.Multiple(() =>
        {
            Assert.That(switched, Is.False);
            Assert.That(branch, Is.Not.EqualTo("other"));
            Assert.That(
                notifications.All.Select(n => n.Message),
                Does.Contain(Strings.VersionControl_OtherProjectInWorktree)
            );
            Assert.That(TestShell.Project.Sessions.Sessions, Has.Count.EqualTo(2));
        });
    }

    // Two requests in a row load both projects, and the older one stays loaded without ever being shown. Its
    // files are in the worktree of the project that is shown, so a branch switch has to see it too.
    [AvaloniaTest]
    public async Task Switching_branches_is_refused_for_a_project_loaded_in_the_background_without_being_shown()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project tracked = await git.CreateProjectAsync("worktree-background-loaded", "tracked");
        string projectRoot = Path.GetDirectoryName(tracked.Uri!.LocalPath)!;
        string trackedFile = tracked.Uri.LocalPath;
        await RunGitAsync(git.GitPath, projectRoot, "branch", "other");
        string backgroundFile = Path.Combine(projectRoot, "background.bep");
        File.Copy(trackedFile, backgroundFile);

        // The newer request shows this project, which is outside the worktree of tracked.
        Project foreground = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                "foreground",
                TestShell.NewWorkspace("version-control-background-loaded-foreground")
            )
        )!;
        string foregroundFile = foreground.Uri!.LocalPath;
        Assert.That(
            await TestShell.Project.TryCloseProjectAsync(foreground, ProjectService.ProjectCloseIntent.SaveChanges),
            Is.True
        );
        await TestShell.Project.OpenProject(trackedFile);
        HeadlessTestHelpers.Settle();

        // Hold the transition so both open requests are pending when it is given up: the older request then loads
        // its project for the newer one to show.
        var activated = new List<ProjectSession?>();
        using IDisposable activationSubscription = TestShell.Project.Sessions.ActiveSession.Subscribe(activated.Add);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task holding = TestShell.Project.RunExclusiveOfTransitionsAsync(async () =>
        {
            held.TrySetResult();
            await release.Task;
        });
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<ProjectSession?> backgroundOpen = TestShell.Project.EnsureSessionAsync(backgroundFile);
        Task<ProjectSession?> foregroundOpen = TestShell.Project.EnsureSessionAsync(foregroundFile);
        release.TrySetResult();
        await holding.WaitAsync(TimeSpan.FromSeconds(10));
        ProjectSession? background = await backgroundOpen.WaitAsync(TimeSpan.FromSeconds(20));
        ProjectSession? shown = await foregroundOpen.WaitAsync(TimeSpan.FromSeconds(20));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(background, Is.Not.Null);
            Assert.That(shown, Is.Not.Null);
            Assert.That(TestShell.Project.Sessions.Find(backgroundFile), Is.SameAs(background));
            Assert.That(
                TestShell.Project.CurrentProject.Value,
                Is.SameAs(shown!.Project),
                "The newer request shows its project."
            );
            Assert.That(
                activated,
                Does.Not.Contain(background),
                "The older request loaded its project without showing it."
            );
        });

        // The tracked project is shown again.
        await TestShell.Project.OpenProject(trackedFile);
        HeadlessTestHelpers.Settle();
        VersionControlCoordinator coordinator = TestShell.VersionControl;
        await WaitUntilAsync(() =>
            coordinator.TrackedProject == tracked && coordinator.CurrentService?.Repository is not null
        );
        coordinator.ConfirmSwitchBranchAsync = (_, _) => Task.FromResult(true);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        bool switched = await coordinator.SwitchBranchAsync("other").WaitAsync(TimeSpan.FromSeconds(30));
        string branch = (await RunGitAsync(git.GitPath, projectRoot, "branch", "--show-current")).Trim();

        Assert.Multiple(() =>
        {
            Assert.That(
                TestShell.Project.Sessions.ActiveSession.Value?.Project,
                Is.SameAs(tracked),
                "Opening the tracked project shows it again, with the background project still loaded."
            );
            Assert.That(switched, Is.False);
            Assert.That(branch, Is.Not.EqualTo("other"));
            Assert.That(
                notifications.All.Select(item => item.Message),
                Does.Contain(Strings.VersionControl_OtherProjectInWorktree)
            );
        });
    }

    [AvaloniaTest]
    public async Task A_new_project_in_a_loaded_projects_repository_waits_for_that_projects_export()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project loaded = await git.CreateProjectAsync("enclosing-repository", "loaded");
        string loadedRoot = Path.GetDirectoryName(loaded.Uri!.LocalPath)!;
        int loadedCommits = int.Parse(
            (await RunGitAsync(git.GitPath, loadedRoot, "rev-list", "--count", "HEAD")).Trim()
        );
        VersionControlCoordinators versionControl = TestShell.MainViewModel.VersionControl;
        VersionControlCoordinator creator = versionControl.All.Single(c => c.TrackedProject is null);
        creator.ConfirmUseEnclosingRepositoryAsync = (_, _) => Task.FromResult(true);
        Func<CancellationToken, Task<GitIdentity?>> oldIdentity = creator.RequestIdentityAsync;
        creator.RequestIdentityAsync = _ =>
            Task.FromResult<GitIdentity?>(new GitIdentity("Beutl Headless Test", "headless@example.invalid"));
        using var notifications = new NotificationCapture(TestShell.Notifications);
        bool? initialized = null;

        // The loaded project's export reads files the enclosing repository's first commit of the new project stages.
        using (IDisposable? export = TestShell.Editor.WorkspaceFor(loaded).TryBeginOutputOperation())
        {
            Assert.That(export, Is.Not.Null);
            INewProjectVersionControlSetup setup = versionControl.BeginNewProject();
            try
            {
                await TestShell.Project.CreateProject(
                    320,
                    180,
                    new Rational(30),
                    44100,
                    "nested",
                    loadedRoot,
                    async (project, cancellationToken) =>
                        initialized = await setup.InitializeAsync(project, cancellationToken)
                );
            }
            finally
            {
                await setup.DisposeAsync();
                creator.RequestIdentityAsync = oldIdentity;
            }
        }

        HeadlessTestHelpers.Settle();
        int commitsAfter = int.Parse(
            (await RunGitAsync(git.GitPath, loadedRoot, "rev-list", "--count", "HEAD")).Trim()
        );
        Assert.Multiple(() =>
        {
            Assert.That(
                initialized,
                Is.False,
                "The initialization is refused while the export holds the repository's files."
            );
            Assert.That(commitsAfter, Is.EqualTo(loadedCommits));
            Assert.That(notifications.All.Select(n => n.Message), Does.Contain(Strings.VersionControl_WorkspaceBusy));
        });
    }

    [AvaloniaTest]
    public async Task A_save_is_snapshotted_by_the_project_it_wrote_after_another_one_became_active()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: true,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project saved = await git.CreateProjectAsync("save-routing-saved", "saved");
        string projectRoot = Path.GetDirectoryName(saved.Uri!.LocalPath)!;
        Scene scene = saved.Items.OfType<Scene>().Single();
        int before = await CountSnapshotsAsync(git.GitPath, projectRoot, "save");
        EditorWorkspace savedWorkspace = TestShell.Editor.WorkspaceFor(saved);

        // The save holds the saved project's lease when another project becomes active.
        using IProjectFileWriteLease write = await savedWorkspace.BeginProjectFileWriteAsync(CancellationToken.None);
        scene.Duration.Value = MediaTime.FromSeconds(29);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        Project active = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                "save-routing-active",
                TestShell.NewWorkspace("save-routing-active")
            )
        )!;
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(active));

        await TestShell.MainViewModel.VersionControl.NotifySavedAsync(write);
        HeadlessTestHelpers.Settle();

        Assert.That(await CountSnapshotsAsync(git.GitPath, projectRoot, "save"), Is.EqualTo(before + 1));
    }

    [AvaloniaTest]
    public async Task A_project_closed_in_the_background_takes_the_close_snapshot_the_settings_ask_for_then()
    {
        bool oldAutoSave = EditViewModel.IsAutoSaveSuppressedForTesting;
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;

        try
        {
            await using RealGitScope git = await RealGitScope.StartAsync(
                autoCommitOnSave: false,
                autoCommitOnClose: false,
                useLfsWhenAvailable: false
            );
            Project background = await git.CreateProjectAsync("background-close-snapshot", "background");
            string projectRoot = Path.GetDirectoryName(background.Uri!.LocalPath)!;
            Scene scene = background.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            VersionControlCoordinator tracking = TestShell.VersionControl;
            IProjectVersionControlService service = tracking.CurrentService!;
            Assert.That(service.Repository, Is.Not.Null);

            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            scene.Duration.Value = MediaTime.FromSeconds(37);
            Project foreground = (
                await TestShell.Project.CreateProject(
                    320,
                    180,
                    new Rational(30),
                    44100,
                    "foreground",
                    TestShell.NewWorkspace("background-close-foreground")
                )
            )!;
            HeadlessTestHelpers.Settle();
            var foregroundEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(foreground));
                Assert.That(
                    TestShell.VersionControl,
                    Is.Not.SameAs(tracking),
                    "The new project has a coordinator of its own."
                );
                Assert.That(tracking.TrackedProject, Is.SameAs(background), "The background project stays tracked.");
                Assert.That(tracking.CurrentService, Is.SameAs(service), "with the backend and watcher it had.");
            });

            // Turned on while the project is in the background: the close, not the switch, decides the snapshot.
            config.AutoCommitOnClose.Value = true;
            var activities = new List<ProjectLifecycleActivity>();
            var foregroundEnabled = new List<bool>();
            using IDisposable activitySubscription = TestShell.Editor.LifecycleActivity.Subscribe(activities.Add);
            using IDisposable enabledSubscription = foregroundEditor.IsEnabled.Subscribe(foregroundEnabled.Add);
            Assert.That(
                await TestShell.Project.TryCloseProjectAsync(background, ProjectService.ProjectCloseIntent.SaveChanges),
                Is.True
            );
            HeadlessTestHelpers.Settle();
            await WaitUntilAsync(() => tracking.CurrentService is null);

            int closeSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "close");
            string status = await RunGitAsync(git.GitPath, projectRoot, "status", "--porcelain");
            Assert.Multiple(() =>
            {
                Assert.That(closeSnapshots, Is.EqualTo(1));
                Assert.That(
                    CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value,
                    Is.EqualTo(MediaTime.FromSeconds(37))
                );
                Assert.That(status.Trim(), Is.Empty);
                Assert.That(
                    activities,
                    Is.All.EqualTo(ProjectLifecycleActivity.None),
                    "Closing a project in the background covers nothing the user sees."
                );
                Assert.That(foregroundEnabled, Is.All.True, "The active project's editors are never suspended.");
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(foreground));
            });
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = oldAutoSave;
        }
    }

    [AvaloniaTest]
    public async Task Expected_project_close_does_not_close_a_queued_replacement_project()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        bool oldAutoCommitOnClose = config.AutoCommitOnClose.Value;

        try
        {
            config.AutoCommitOnClose.Value = false;
            string replacementLocation = Path.Combine(
                BeutlHomeIsolation.CurrentHome!,
                "version-control-expected-close-replacement"
            );
            string expectedLocation = Path.Combine(
                BeutlHomeIsolation.CurrentHome!,
                "version-control-expected-close-current"
            );
            Directory.CreateDirectory(replacementLocation);
            Directory.CreateDirectory(expectedLocation);
            Project replacement = (
                await TestShell.Project.CreateProject(
                    640,
                    480,
                    new Rational(30),
                    44100,
                    "replacement",
                    replacementLocation
                )
            )!;
            string replacementFile = replacement.Uri!.LocalPath;
            Project expected = (
                await TestShell.Project.CreateProject(640, 480, new Rational(30), 44100, "expected", expectedLocation)
            )!;

            ProjectService.ProjectTransitionScope transition =
                await TestShell.Project.BeginVersionControlTransitionAsync(
                    TestShell.VersionControl,
                    CancellationToken.None
                );
            Task<bool> queuedClose = TestShell.Project.TryCloseProjectAsync(
                expected,
                ProjectService.ProjectCloseIntent.SaveChanges
            );
            try
            {
                await transition.CloseProjectAsync();
                await transition.OpenProjectAsync(replacementFile);
                Assert.That(queuedClose.IsCompleted, Is.False);
            }
            finally
            {
                await transition.DisposeAsync();
            }

            bool closed = await queuedClose.WaitAsync(TimeSpan.FromSeconds(5));
            var packageHandler = new PackageOperationHandler(
                TestShell.MainViewModel._beutlClients,
                TestShell.Editor,
                TestShell.Project
            );
            bool primaryClosed = await packageHandler.HandleProjectCloseChoice(FAContentDialogResult.Primary, expected);
            bool secondaryClosed = await packageHandler.HandleProjectCloseChoice(
                FAContentDialogResult.Secondary,
                expected
            );
            Assert.Multiple(() =>
            {
                Assert.That(closed, Is.False);
                Assert.That(primaryClosed, Is.False);
                Assert.That(secondaryClosed, Is.False);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null);
                Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Is.EqualTo(replacementFile));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
            config.AutoCommitOnClose.Value = oldAutoCommitOnClose;
        }
    }

    [AvaloniaTest]
    public async Task Package_close_without_saving_discards_edits_and_skips_the_close_snapshot()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: true,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync(
            "version-control-package-discard-close",
            "package-discard-close"
        );

        string projectFile = project.Uri!.LocalPath;
        string projectRoot = Path.GetDirectoryName(projectFile)!;
        int commitsBefore = await CountCommitsAsync(git.GitPath, projectRoot);
        project.Variables.Value["package-discard"] = "must not be persisted";
        var packageHandler = new PackageOperationHandler(
            TestShell.MainViewModel._beutlClients,
            TestShell.Editor,
            TestShell.Project
        );

        bool closed = await packageHandler.HandleProjectCloseChoice(FAContentDialogResult.Primary, project);

        int commitsAfter = await CountCommitsAsync(git.GitPath, projectRoot);
        int closeSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "close");
        Project persisted = CoreSerializer.RestoreFromUri<Project>(new Uri(projectFile));
        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.True);
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(commitsAfter, Is.EqualTo(commitsBefore));
            Assert.That(closeSnapshots, Is.Zero);
            Assert.That(persisted.Variables.Value.ContainsKey("package-discard"), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Package_close_without_saving_does_not_commit_edits_already_on_disk()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: true,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync(
            "version-control-package-discard-autosaved-close",
            "package-discard-autosaved-close"
        );

        string projectFile = project.Uri!.LocalPath;
        string projectRoot = Path.GetDirectoryName(projectFile)!;
        int commitsBefore = await CountCommitsAsync(git.GitPath, projectRoot);
        // Autosave writes an edit the moment it is made, so the worktree already differs from
        // HEAD when the user picks the close path that keeps nothing.
        project.Variables.Value["package-discard"] = "autosaved before the close";
        CoreSerializer.StoreToUri(project, project.Uri, CoreSerializationMode.Write);
        var packageHandler = new PackageOperationHandler(
            TestShell.MainViewModel._beutlClients,
            TestShell.Editor,
            TestShell.Project
        );

        bool closed = await packageHandler.HandleProjectCloseChoice(FAContentDialogResult.Primary, project);

        int commitsAfter = await CountCommitsAsync(git.GitPath, projectRoot);
        int closeSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "close");
        string committedProject = await RunGitAsync(
            git.GitPath,
            projectRoot,
            "show",
            $"HEAD:{Path.GetFileName(projectFile)}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.True);
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(commitsAfter, Is.EqualTo(commitsBefore));
            Assert.That(closeSnapshots, Is.Zero);
            // The project file also names the scene after the project, so look for the value.
            Assert.That(committedProject, Does.Not.Contain("autosaved before the close"));
        });
    }

    [AvaloniaTest]
    public async Task Package_save_and_close_notifies_version_control_before_retirement()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: true,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync("version-control-package-save-close", "package-save-close");

        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        int commitsBefore = await CountCommitsAsync(git.GitPath, projectRoot);
        project.Variables.Value["package-save"] = "persisted before close";
        var packageHandler = new PackageOperationHandler(
            TestShell.MainViewModel._beutlClients,
            TestShell.Editor,
            TestShell.Project
        );

        bool closed = await packageHandler.HandleProjectCloseChoice(FAContentDialogResult.Secondary, project);

        int commitsAfter = await CountCommitsAsync(git.GitPath, projectRoot);
        int saveSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "save");
        int closeSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "close");
        string committedProject = await RunGitAsync(
            git.GitPath,
            projectRoot,
            "show",
            $"HEAD:{Path.GetFileName(project.Uri.LocalPath)}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.True);
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(commitsAfter, Is.EqualTo(commitsBefore + 1));
            Assert.That(saveSnapshots, Is.EqualTo(1));
            Assert.That(closeSnapshots, Is.Zero);
            Assert.That(committedProject, Does.Contain("package-save"));
        });
    }

    [AvaloniaTest]
    public async Task Window_close_is_cancelled_when_an_editor_cannot_save_the_close_snapshot()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: true,
            useLfsWhenAvailable: false
        );
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;

        try
        {
            Project project = await git.CreateProjectAsync("version-control-close-refused", "close-refused");

            string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            int commitsBeforeClose = await CountCommitsAsync(git.GitPath, projectRoot);
            var failedCommands = new FailedSaveOperation();
            var failedItem = new Scene { Uri = new Uri(Path.Combine(projectRoot, "refuses-to-save.scene")) };
            var failedContext = new FailedSaveEditorContext(failedItem, failedCommands.SaveAsync);
            var failedTab = new EditorTabItem(failedContext);
            TestShell.Editor.TabItems.Add(failedTab);

            bool disposed = await TestShell.MainViewModel.TryDisposeForWindowCloseAsync();

            int closeSnapshots = await CountSnapshotsAsync(git.GitPath, projectRoot, "close");
            int commitsAfterClose = await CountCommitsAsync(git.GitPath, projectRoot);
            Assert.Multiple(() =>
            {
                Assert.That(disposed, Is.False);
                Assert.That(failedCommands.SaveCalls, Is.EqualTo(1));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
                Assert.That(TestShell.Editor.TabItems, Does.Contain(failedTab));
                Assert.That(failedContext.IsEnabled.Value, Is.True);
                Assert.That(TestShell.VersionControl.CurrentService, Is.Not.Null);
                Assert.That(closeSnapshots, Is.Zero);
                Assert.That(commitsAfterClose, Is.EqualTo(commitsBeforeClose));
            });

            var packageHandler = new PackageOperationHandler(
                TestShell.MainViewModel._beutlClients,
                TestShell.Editor,
                TestShell.Project
            );
            config.AutoCommitOnClose.Value = false;
            Assert.That(
                await packageHandler.HandleProjectCloseChoice(FAContentDialogResult.Secondary, project),
                Is.False
            );
            int commitsAfterFailedPackageSave = await CountCommitsAsync(git.GitPath, projectRoot);
            config.AutoCommitOnClose.Value = true;
            Assert.Throws<ProjectCloseAbortedException>(TestShell.Project.CloseAllProjectsOrThrow);
            Assert.Multiple(() =>
            {
                Assert.That(failedCommands.SaveCalls, Is.EqualTo(3));
                Assert.That(commitsAfterFailedPackageSave, Is.EqualTo(commitsBeforeClose));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
                Assert.That(TestShell.Editor.TabItems, Does.Contain(failedTab));
            });
        }
        finally
        {
            // Cleared before the reset: the tab that refuses to save is still open, so the reset's
            // own close would be refused too and leave the project open for the next case.
            config.AutoCommitOnClose.Value = false;
        }
    }

    // An update that refuses the handover does so after ClosingFinalizing has retired the project's version control.
    // The project stays open, and it is tracked again with its history readable (#4807).
    [AvaloniaTest]
    public async Task A_refused_update_handover_keeps_the_project_tracked()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );

        Project project = await git.CreateProjectAsync("version-control-update-refused", "update-refused");
        ProjectSession session = TestShell.Project.Sessions.Find(project)!;
        var coordinator = (VersionControlCoordinator)TestShell.Editor.WorkspaceFor(session).VersionControl!;
        await WaitUntilAsync(
            () => coordinator.IsTracked.Value,
            message: "The project was not tracked before the update."
        );
        bool handedOver = false;

        bool accepted = await TestShell.MainViewModel.TryDisposeForUpdateAsync(() =>
        {
            handedOver = true;
            return false;
        });

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.False);
            Assert.That(handedOver, Is.True, "The handover was refused at the commit step.");
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
        });
        await WaitUntilAsync(
            () => coordinator.IsTracked.Value && coordinator.CurrentService is not null,
            message: "The project stayed untracked after the refused handover."
        );
        Assert.That(coordinator.TrackedProject, Is.SameAs(project));
        IReadOnlyList<CommitInfo> history = await coordinator.CurrentService!.GetHistoryAsync(
            0,
            10,
            CancellationToken.None
        );
        Assert.That(history, Is.Not.Empty, "The repository still answers.");
    }

    [AvaloniaTest]
    public async Task Initialization_identity_prompt_resaves_edits_made_while_prompt_is_open()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(useLfsWhenAvailable: false);
        Project project = await git.CreateProjectAsync(
            "version-control-identity-freshness",
            "identity-freshness",
            initialize: false
        );
        var promptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> initialization = GitTestSupport.InitializeCurrentProjectAsync(project, async _ =>
        {
            promptEntered.SetResult();
            await releasePrompt.Task;
            return new GitIdentity("Beutl Test", "beutl@example.invalid");
        });
        await promptEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        project.Variables.Value["identity-race"] = "edited-during-prompt";
        releasePrompt.SetResult();
        Assert.That(await initialization, Is.True);

        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string projectName = Path.GetFileName(project.Uri.LocalPath);
        string committed = await RunGitAsync(git.GitPath, projectRoot, "show", $"HEAD:{projectName}");
        Assert.That(committed, Does.Contain("edited-during-prompt"));
    }

    private static async Task AddRectangleAsync(IElementAdder adder)
    {
        ElementAddResult result = await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.Zero,
                    Length: MediaTime.FromSeconds(1),
                    Layer: 0,
                    Source: new ElementSource.EngineObject(() => new RectShape())
                ),
            ],
            CancellationToken.None
        );
        Assert.That(result.IsSuccess, Is.True, result.Failure?.Message);
    }

    private sealed class FailedSaveEditorContext(CoreObject obj, Func<ValueTask<bool>> saveAsync)
        : ISavableEditorContext
    {
        public CoreObject Object { get; } = obj;

        public EditorExtension Extension => SceneEditorExtension.Instance;

        public IReactiveProperty<bool> IsEnabled { get; } = new ReactivePropertySlim<bool>(true);

        public ValueTask<bool> SaveAsync() => saveAsync();

        public object? GetService(Type serviceType) =>
            serviceType == typeof(Beutl.Services.INotificationService) ? TestShell.Notifications
            : serviceType == typeof(Beutl.Media.FontManager) ? TestShell.FontManager
            : serviceType == typeof(Beutl.Media.Decoding.DecoderRegistry) ? TestShell.Decoders
            : serviceType == typeof(Beutl.Configuration.GlobalConfiguration) ? TestShell.Configuration
            : null;

        public T? FindToolTab<T>(Func<T, bool> condition)
            where T : IToolContext
        {
            return default;
        }

        public T? FindToolTab<T>()
            where T : IToolContext
        {
            return default;
        }

        public bool OpenToolTab(IToolContext item) => false;

        public void CloseToolTab(IToolContext item) { }
    }

    private sealed class FailedSaveOperation
    {
        public int SaveCalls { get; private set; }

        public ValueTask<bool> SaveAsync()
        {
            SaveCalls++;
            return ValueTask.FromResult(false);
        }
    }

    private sealed class BlockingSaveOperation
    {
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool SaveEntered { get; private set; }

        public async ValueTask<bool> SaveAsync()
        {
            SaveEntered = true;
            return await _release.Task;
        }

        public void Release() => _release.TrySetResult(true);
    }
}
