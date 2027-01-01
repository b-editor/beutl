using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class CreateNewProjectDialogTests
{
    // A whole rate, a fraction, or an NTSC rate as its decimal, kept reduced since a whole rate such as 60/2 would be
    // written as its numerator.
    [TestCase("30", 30, 1)]
    [TestCase(" 24 ", 24, 1)]
    [TestCase("30.0", 30, 1)]
    [TestCase("29.97", 30000, 1001)]
    [TestCase("23.976", 24000, 1001)]
    [TestCase("59.94", 60000, 1001)]
    [TestCase("30000/1001", 30000, 1001)]
    [TestCase("60/2", 30, 1)]
    [TestCase("12.5", 25, 2)]
    public void The_frame_rate_box_reads_whole_fractional_and_NTSC_rates(string text, long numerator, long denominator)
    {
        Rational? rate = FrameRateText.Parse(text);

        Assert.Multiple(() =>
        {
            Assert.That(rate?.Numerator, Is.EqualTo(numerator));
            Assert.That(rate?.Denominator, Is.EqualTo(denominator));
            Assert.That(FrameRateText.Validate(text), Is.Null);
        });
    }

    [TestCase("", true)]
    [TestCase("fps", true)]
    [TestCase("1e3", true)]
    [TestCase("0", false)]
    [TestCase("-29.97", false)]
    [TestCase("30/0", false)]
    public void The_frame_rate_box_rejects_what_is_not_a_positive_rate(string text, bool notANumber)
    {
        Assert.That(
            FrameRateText.Validate(text),
            Is.EqualTo(notANumber ? MessageStrings.InvalidString : MessageStrings.ValueLessThanOrEqualToZero));
    }

    [AvaloniaTest]
    public async Task A_project_created_at_an_NTSC_rate_keeps_the_fraction()
    {
        await TestReset.ResetShellAsync();
        try
        {
            CreateNewProjectViewModel viewModel = CreateViewModel(TestShell.Project);
            string location = Path.Combine(Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!, "create-ntsc");
            Directory.CreateDirectory(location);
            viewModel.Location.Value = location;
            viewModel.Name.Value = "ntsc-project";
            viewModel.FrameRate.Value = "29.97";
            viewModel.ChannelLayout.Value = SpeakerLayout.Surround71;
            await AnsweredAsync(viewModel);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();
            Assert.That(viewModel.CanCreate.Value, Is.True);

            await viewModel.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            Scene scene = project.Items.OfType<Scene>().Single();
            System.Text.Json.Nodes.JsonNode file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(scene.Uri!.LocalPath))!;
            Assert.Multiple(() =>
            {
                Assert.That(scene.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround71));
                Assert.That((int?)file["ChannelLayout"], Is.EqualTo((int)SpeakerLayout.Surround71));
                Assert.That(scene.FrameRate.Value, Is.EqualTo(new Rational(30000, 1001)));
                Assert.That((string?)file["FrameRate"], Is.EqualTo("30000/1001"));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_frame_rate_that_is_not_a_rate_blocks_creation()
    {
        CreateNewProjectViewModel viewModel = CreateViewModel(new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions));
        viewModel.FrameRate.Value = "fast";
        await AnsweredAsync(viewModel);
        Beutl.Testing.Headless.HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanCreate.Value, Is.False);
            Assert.That(viewModel.FrameRate.HasErrors, Is.True);
        });
    }

    // The folder the settings name comes before the location of the project used last, and stays the default while it is
    // missing. A path that is not a full one names no folder.
    [Test]
    public void The_default_location_is_the_one_the_settings_name_or_that_of_the_project_used_last()
    {
        string root = Path.Combine(Path.GetTempPath(), "beutl-default-location-" + Guid.NewGuid().ToString("N"));
        string used = Path.Combine(root, "used");
        string chosen = Path.Combine(root, "chosen");
        var configuration = new GlobalConfiguration();
        IProperty<string?> setting = configuration.EditorConfig.DefaultProjectDirectory;

        Assert.That(CreateNewProjectViewModel.GetDefaultLocation(configuration),
            Is.EqualTo(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));

        configuration.ViewConfig.UpdateRecentProject(Path.Combine(used, "Project1", "Project1.bep"));
        Assert.That(CreateNewProjectViewModel.GetDefaultLocation(configuration), Is.EqualTo(used));

        setting.Value = chosen;
        Assert.That(CreateNewProjectViewModel.GetDefaultLocation(configuration), Is.EqualTo(chosen));

        setting.Value = "chosen";
        Assert.That(CreateNewProjectViewModel.GetDefaultLocation(configuration), Is.EqualTo(used));
    }

    [AvaloniaTest]
    public async Task A_project_goes_to_the_default_location_which_is_made_when_it_is_missing()
    {
        await TestReset.ResetShellAsync();
        IProperty<string?> setting = TestShell.Configuration.EditorConfig.DefaultProjectDirectory;
        string location = Path.Combine(
            Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!, "default-location", "projects");
        try
        {
            setting.Value = location;
            CreateNewProjectViewModel viewModel = CreateViewModel(TestShell.Project);
            Assert.That(viewModel.Location.Value, Is.EqualTo(location));
            viewModel.Name.Value = "in-default";
            await AnsweredAsync(viewModel);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();

            await viewModel.Create.ExecuteAsync();

            Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath,
                Is.EqualTo(Path.Combine(location, "in-default", "in-default.bep")));

            // Another location chosen for one project leaves the default as it is.
            viewModel = CreateViewModel(TestShell.Project);
            viewModel.Location.Value = Path.Combine(location, "elsewhere");
            viewModel.Name.Value = "once";
            await AnsweredAsync(viewModel);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();
            await viewModel.Create.ExecuteAsync();

            Assert.That(CreateViewModel(TestShell.Project).Location.Value, Is.EqualTo(location));
        }
        finally
        {
            setting.Value = null;
            await TestReset.ResetShellAsync();
        }
    }

    // As on a drive that is not connected: the user learns why, and no other folder takes the project.
    [AvaloniaTest]
    public async Task A_project_whose_default_location_cannot_be_made_is_not_created_and_the_user_learns_why()
    {
        await TestReset.ResetShellAsync();
        IProperty<string?> setting = TestShell.Configuration.EditorConfig.DefaultProjectDirectory;
        // No system makes a folder under a file.
        string file = Path.Combine(
            Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!, "not-a-folder-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "");
        try
        {
            using var notifications = new NotificationCapture(TestShell.Notifications);
            setting.Value = Path.Combine(file, "projects");
            CreateNewProjectViewModel viewModel = CreateViewModel(TestShell.Project);
            viewModel.Name.Value = "nowhere";
            await AnsweredAsync(viewModel);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();

            await viewModel.Create.ExecuteAsync();

            Notification notification = notifications.All.Single();
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));
                Assert.That(notification.Message, Does.Contain(file));
            });
        }
        finally
        {
            setting.Value = null;
            File.Delete(file);
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Track_history_uses_the_configured_default_and_is_present_in_the_dialog()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        bool oldValue = config.EnableForNewProjects.Value;
        try
        {
            config.EnableForNewProjects.Value = false;
            CreateNewProjectViewModel vm = CreateViewModel(new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions));
            // The option sits at the left of the dialog's buttons.
            var dialog = new CreateNewProject { DataContext = vm };
            var checkbox = (CheckBox)dialog.FooterContent!;

            Assert.Multiple(() =>
            {
                Assert.That(vm.TrackHistory.Value, Is.False);
                Assert.That(checkbox.Content, Is.EqualTo(Strings.VersionControl_TrackHistory));
            });
        }
        finally
        {
            config.EnableForNewProjects.Value = oldValue;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Enable_version_control_command_is_gated_by_the_open_project_state_and_mapped_as_a_context_command()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        string? previousPath = config.GitExecutablePath.Value;
        try
        {
            GitAvailability detected = await TestShell.VersionControl.GetAvailabilityAsync();
            if (detected is not { State: GitAvailabilityState.Installed, GitPath: { } gitPath })
            {
                Assert.Ignore("git is not available on this machine.");
                return;
            }

            config.GitExecutablePath.Value = gitPath;
            GitAvailability configured = await TestShell.VersionControl.GetAvailabilityAsync();
            Assert.That(configured.State, Is.EqualTo(GitAvailabilityState.Installed));

            var command = TestShell.MainViewModel.MenuBar.EnableVersionControl;
            Assert.That(((System.Windows.Input.ICommand)command).CanExecute(null), Is.False);

            await TestShell.CreateProjectAsync("command-gating");

            Assert.Multiple(() =>
            {
                Assert.That(((System.Windows.Input.ICommand)command).CanExecute(null), Is.True);
                Assert.That(
                    MainViewExtension.Instance.CanRun(
                        TestShell.MainViewModel, new ContextCommandExecution("main.enableVersionControl")),
                    Is.True);
            });
        }
        finally
        {
            config.GitExecutablePath.Value = previousPath;
            await TestShell.VersionControl.GetAvailabilityAsync();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Enable_version_control_command_is_disabled_when_git_is_unavailable()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        string? previousPath = config.GitExecutablePath.Value;
        try
        {
            config.GitExecutablePath.Value = Path.Combine(
                Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!,
                "missing-git");
            GitAvailability availability
                = await TestShell.VersionControl.GetAvailabilityAsync();
            Assert.That(availability.State, Is.EqualTo(GitAvailabilityState.NotInstalled));

            await TestShell.CreateProjectAsync("unavailable-command-gating");

            Assert.That(
                ((System.Windows.Input.ICommand)TestShell.MainViewModel.MenuBar.EnableVersionControl)
                .CanExecute(null),
                Is.False);
        }
        finally
        {
            config.GitExecutablePath.Value = previousPath;
            await TestShell.VersionControl.GetAvailabilityAsync();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Tracking_default_is_applied_only_after_git_availability_is_visible()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        bool previousDefault = config.EnableForNewProjects.Value;
        var availabilitySource = new TaskCompletionSource<GitAvailability>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            config.EnableForNewProjects.Value = true;
            var initializer = new TestVersionControlInitializer(
                _ => availabilitySource.Task,
                (_, _) => Task.FromResult(true));
            var viewModel = new CreateNewProjectViewModel(
                TestShell.Project,
                initializer, TestShell.Configuration);

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.IsGitAvailable.Value, Is.False);
                Assert.That(viewModel.TrackHistory.Value, Is.False);
            });

            availabilitySource.SetResult(s_installedGit);
            await Beutl.Testing.Headless.HeadlessTestHelpers.WaitUntilAsync(
                () => viewModel.IsGitAvailable.Value, TestLimits.Hang);

            Assert.That(viewModel.TrackHistory.Value, Is.True);
        }
        finally
        {
            config.EnableForNewProjects.Value = previousDefault;
            availabilitySource.TrySetResult(GitAvailability.NotInstalled);
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Creation_during_git_detection_does_not_enable_tracking_without_visible_opt_in()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        bool previousDefault = config.EnableForNewProjects.Value;
        var availabilitySource = new TaskCompletionSource<GitAvailability>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int initializationRequests = 0;
        Task? createTask = null;
        try
        {
            config.EnableForNewProjects.Value = true;
            var initializer = new TestVersionControlInitializer(
                _ => availabilitySource.Task,
                (_, _) =>
                {
                    Interlocked.Increment(ref initializationRequests);
                    return Task.FromResult(true);
                });
            var viewModel = new CreateNewProjectViewModel(
                TestShell.Project,
                initializer, TestShell.Configuration);
            var availabilityPublished = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using IDisposable availabilitySubscription = viewModel.IsGitAvailable
                .Where(static value => value)
                .Take(1)
                .Subscribe(_ => availabilityPublished.TrySetResult());
            string location = Path.Combine(
                Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!,
                "create-detection-race");
            Directory.CreateDirectory(location);
            viewModel.Location.Value = location;
            viewModel.Name.Value = "untracked-project";
            await AnsweredAsync(viewModel);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.CanCreate.Value, Is.True);
                Assert.That(viewModel.IsGitAvailable.Value, Is.False);
                Assert.That(viewModel.TrackHistory.Value, Is.False);
            });

            createTask = viewModel.Create.ExecuteAsync();
            await Beutl.Testing.Headless.HeadlessTestHelpers.WaitUntilAsync(
                () => TestShell.Project.CurrentProject.Value is not null, TestLimits.Hang);
            availabilitySource.SetResult(s_installedGit);
            await createTask.WaitAsync(TestLimits.Hang);
            await availabilityPublished.Task.WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.IsGitAvailable.Value, Is.True);
                Assert.That(viewModel.TrackHistory.Value, Is.True);
                Assert.That(Volatile.Read(ref initializationRequests), Is.Zero);
                Assert.That(initializer.BeginCalls, Is.Zero);
            });
        }
        finally
        {
            config.EnableForNewProjects.Value = previousDefault;
            availabilitySource.TrySetResult(GitAvailability.NotInstalled);
            try
            {
                if (createTask is not null)
                {
                    await createTask.WaitAsync(TestLimits.Hang);
                }
            }
            finally
            {
                await TestReset.ResetShellAsync();
            }
        }
    }

    [AvaloniaTest]
    public async Task Git_detection_failure_does_not_fail_project_creation()
    {
        await TestReset.ResetShellAsync();
        int initializationRequests = 0;
        try
        {
            var initializer = new TestVersionControlInitializer(
                _ => Task.FromException<GitAvailability>(
                    new IOException("simulated Git probe failure")),
                (_, _) =>
                {
                    Interlocked.Increment(ref initializationRequests);
                    return Task.FromResult(true);
                });
            var viewModel = new CreateNewProjectViewModel(
                TestShell.Project,
                initializer, TestShell.Configuration);
            string location = Path.Combine(
                Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!,
                "create-detection-failure");
            Directory.CreateDirectory(location);
            viewModel.Location.Value = location;
            viewModel.Name.Value = "untracked-project";
            viewModel.TrackHistory.Value = true;
            await AnsweredAsync(viewModel);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();

            await viewModel.Create.ExecuteAsync();
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null);
                Assert.That(viewModel.IsGitAvailable.Value, Is.False);
                Assert.That(Volatile.Read(ref initializationRequests), Is.Zero);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Version_control_initializes_the_created_project_before_its_editor_opens()
    {
        await TestReset.ResetShellAsync();
        Project? initializationTarget = null;
        Project? openProjectDuringInitialization = null;
        int tabsDuringInitialization = -1;
        bool projectFileWrittenBeforeInitialization = false;
        var initializationEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialization = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task? createTask = null;
        try
        {
            var initializer = new TestVersionControlInitializer(
                _ => Task.FromResult(s_installedGit),
                async (project, _) =>
                {
                    initializationTarget = project;
                    openProjectDuringInitialization = TestShell.Project.CurrentProject.Value;
                    tabsDuringInitialization = TestShell.Editor.TabItems.Count;
                    projectFileWrittenBeforeInitialization = File.Exists(project.Uri!.LocalPath);
                    initializationEntered.TrySetResult();
                    await releaseInitialization.Task;
                    return true;
                });
            var viewModel = new CreateNewProjectViewModel(
                TestShell.Project,
                initializer, TestShell.Configuration);
            await Beutl.Testing.Headless.HeadlessTestHelpers.WaitUntilAsync(
                () => viewModel.IsGitAvailable.Value, TestLimits.Hang);
            string location = Path.Combine(
                Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!,
                "create-explicit-version-control-target");
            Directory.CreateDirectory(location);
            viewModel.Location.Value = location;
            viewModel.Name.Value = "created-project";
            viewModel.TrackHistory.Value = true;
            await AnsweredAsync(viewModel);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();

            createTask = viewModel.Create.ExecuteAsync();
            await initializationEntered.Task.WaitAsync(TestLimits.Hang);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(openProjectDuringInitialization, Is.Null);
                Assert.That(tabsDuringInitialization, Is.Zero);
                Assert.That(projectFileWrittenBeforeInitialization, Is.True);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(TestShell.Editor.TabItems, Is.Empty);
                Assert.That(createTask.IsCompleted, Is.False);
            });

            releaseInitialization.TrySetResult();
            await createTask.WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(initializationTarget, Is.Not.Null);
                Assert.That(initializationTarget, Is.SameAs(TestShell.Project.CurrentProject.Value));
                Assert.That(TestShell.Editor.TabItems, Has.Count.EqualTo(1));
                Assert.That(initializer.BeginCalls, Is.EqualTo(1));
                Assert.That(initializer.DisposeCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            releaseInitialization.TrySetResult();
            try
            {
                if (createTask is not null)
                {
                    await createTask.WaitAsync(TestLimits.Hang);
                }
            }
            finally
            {
                await TestReset.ResetShellAsync();
            }
        }
    }

    [AvaloniaTest]
    public async Task Version_control_initialization_failure_keeps_created_project_open_and_notifies_user()
    {
        await TestReset.ResetShellAsync();
        int initializationRequests = 0;
        try
        {
            using var notifications = new NotificationCapture(TestShell.Notifications);
            var initializer = new TestVersionControlInitializer(
                _ => Task.FromResult(s_installedGit),
                (_, _) =>
                {
                    Interlocked.Increment(ref initializationRequests);
                    return Task.FromException<bool>(
                        new IOException("simulated Git initialization failure"));
                });
            var viewModel = new CreateNewProjectViewModel(
                TestShell.Project,
                initializer, TestShell.Configuration);
            await Beutl.Testing.Headless.HeadlessTestHelpers.WaitUntilAsync(
                () => viewModel.IsGitAvailable.Value, TestLimits.Hang);
            string location = Path.Combine(
                Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!,
                "create-initialization-failure");
            Directory.CreateDirectory(location);
            viewModel.Location.Value = location;
            viewModel.Name.Value = "created-project";
            viewModel.TrackHistory.Value = true;
            await AnsweredAsync(viewModel);
            Beutl.Testing.Headless.HeadlessTestHelpers.Settle();

            await viewModel.Create.ExecuteAsync();

            Notification notification = notifications.All.Single();
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null);
                Assert.That(
                    Path.GetFileName(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath),
                    Is.EqualTo("created-project.bep"));
                Assert.That(Volatile.Read(ref initializationRequests), Is.EqualTo(1));
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));
                Assert.That(notification.Message, Is.EqualTo("simulated Git initialization failure"));
                Assert.That(TestShell.Editor.TabItems, Has.Count.EqualTo(1));
                Assert.That(initializer.DisposeCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // #6170: on a network drive that does not answer, each question to the disk takes about 21 seconds.
    [AvaloniaTest]
    public async Task The_dialog_opens_before_the_disk_answers_and_then_takes_the_first_free_name()
    {
        string location = NewLocation("Project1", "Project2");
        using var disk = new HeldDisk();
        CreateNewProjectViewModel viewModel = CreateViewModel(location, disk);
        await using ShownDialog shown = await ShownDialog.OpenAsync(viewModel);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Location.Value, Is.EqualTo(location));
            Assert.That(viewModel.Name.Value, Is.EqualTo("Project1"));
            Assert.That(shown.NameBox.Text, Is.EqualTo("Project1"));
            Assert.That(viewModel.Name.HasErrors, Is.False);
            Assert.That(viewModel.CanCreate.Value, Is.False);
            Assert.That(shown.CreateButton.IsEffectivelyEnabled, Is.False);
        });

        disk.Release();
        await AnsweredAsync(viewModel);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Name.Value, Is.EqualTo("Project3"));
            Assert.That(shown.NameBox.Text, Is.EqualTo("Project3"));
            Assert.That(viewModel.Name.HasErrors, Is.False);
            Assert.That(viewModel.CanCreate.Value, Is.True);
            Assert.That(shown.CreateButton.IsEffectivelyEnabled, Is.True);
        });

        // Neither does a later change of the name, the location or the size ask on the UI thread.
        viewModel.Name.Value = "Project2";
        await AnsweredAsync(viewModel);
        viewModel.Location.Value = NewLocation();
        await AnsweredAsync(viewModel);
        viewModel.Width.Value = 1280;
        await AnsweredAsync(viewModel);

        Assert.That(disk.Asked, Is.Not.Empty);
        Assert.That(disk.Asked.Where(question => question.OnUIThread), Is.Empty);
    }

    // A name the user types while the first free one is looked for is theirs, even once it reads as the proposed one.
    [AvaloniaTest]
    [TestCase("mine", true)]
    [TestCase("Project1", false)]
    public async Task A_name_typed_before_the_answer_is_not_replaced(string typed, bool free)
    {
        string location = NewLocation("Project1");
        using var disk = new HeldDisk();
        CreateNewProjectViewModel viewModel = CreateViewModel(location, disk);
        Task first = viewModel.Checking;

        viewModel.Name.Value = "Project";
        viewModel.Name.Value = typed;
        disk.Release();
        await first.WaitAsync(s_answerTimeout);
        await AnsweredAsync(viewModel);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Name.Value, Is.EqualTo(typed));
            Assert.That(viewModel.CanCreate.Value, Is.EqualTo(free));
        });
    }

    // Another location can be chosen while the disk does not answer, as it is asked about at once.
    [AvaloniaTest]
    public async Task Another_location_is_asked_about_without_waiting_for_the_first_one()
    {
        string slow = NewLocation("Project1");
        string other = NewLocation("Project1", "Project2");
        using var disk = new HeldDisk();
        CreateNewProjectViewModel viewModel = CreateViewModel(slow, disk);
        Task first = viewModel.Checking;

        viewModel.Location.Value = other;
        disk.Release(path => path.StartsWith(other, StringComparison.Ordinal));
        await AnsweredAsync(viewModel);
        AssertTheFreeNameOfTheOtherLocation();

        // The late answer about the first location changes nothing.
        disk.Release();
        await first.WaitAsync(s_answerTimeout);
        HeadlessTestHelpers.Settle();
        AssertTheFreeNameOfTheOtherLocation();

        // Once a first name is found, a new location is only asked about it.
        viewModel.Location.Value = NewLocation("Project3");
        await AnsweredAsync(viewModel);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Name.Value, Is.EqualTo("Project3"));
            Assert.That(NameError(viewModel), Is.EqualTo(MessageStrings.AlreadyExists));
        });

        void AssertTheFreeNameOfTheOtherLocation() => Assert.Multiple(() =>
        {
            Assert.That(viewModel.Location.Value, Is.EqualTo(other));
            Assert.That(viewModel.Name.Value, Is.EqualTo("Project3"));
            Assert.That(viewModel.Name.HasErrors, Is.False);
            Assert.That(viewModel.CanCreate.Value, Is.True);
        });
    }

    // Only the answer about the current name counts, whatever order the answers come in.
    [AvaloniaTest]
    [TestCase("taken", "free")]
    [TestCase("free", "taken")]
    public async Task An_answer_that_a_later_change_overtook_is_dropped(string earlier, string later)
    {
        string location = NewLocation("taken");
        using var disk = new HeldDisk();
        disk.Release(path => Path.GetFileName(path) is not ("taken" or "free"));
        CreateNewProjectViewModel viewModel = CreateViewModel(location, disk);
        await AnsweredAsync(viewModel);

        viewModel.Name.Value = earlier;
        Task earlierCheck = viewModel.Checking;
        viewModel.Name.Value = later;
        disk.Release(path => Path.GetFileName(path) == later);
        await AnsweredAsync(viewModel);
        AssertTheAnswerAboutTheLaterName();

        disk.Release();
        await earlierCheck.WaitAsync(s_answerTimeout);
        HeadlessTestHelpers.Settle();
        AssertTheAnswerAboutTheLaterName();

        void AssertTheAnswerAboutTheLaterName() => Assert.Multiple(() =>
        {
            Assert.That(NameError(viewModel), Is.EqualTo(later == "taken" ? MessageStrings.AlreadyExists : null));
            Assert.That(viewModel.CanCreate.Value, Is.EqualTo(later == "free"));
        });
    }

    [AvaloniaTest]
    public async Task The_errors_of_the_name_follow_the_name_and_the_location()
    {
        string location = NewLocation("taken");
        using var disk = new HeldDisk();
        disk.Release(path => !path.EndsWith("a/b", StringComparison.Ordinal));
        CreateNewProjectViewModel viewModel = CreateViewModel(location, disk);
        await AnsweredAsync(viewModel);

        viewModel.Name.Value = "taken";
        await AnsweredAsync(viewModel);
        AssertName(MessageStrings.AlreadyExists, canCreate: false);

        viewModel.Name.Value = "untaken";
        await AnsweredAsync(viewModel);
        AssertName(null, canCreate: true);

        // An invalid name shows before the disk has answered about it.
        viewModel.Name.Value = "a/b";
        Assert.That(NameError(viewModel), Is.EqualTo(MessageStrings.InvalidString));
        disk.Release();
        await AnsweredAsync(viewModel);
        Assert.That(NameError(viewModel), Is.EqualTo(MessageStrings.InvalidString));

        viewModel.Name.Value = "taken";
        await AnsweredAsync(viewModel);
        AssertName(MessageStrings.AlreadyExists, canCreate: false);

        // A new location is asked about the same name.
        viewModel.Location.Value = NewLocation();
        await AnsweredAsync(viewModel);
        AssertName(null, canCreate: true);

        viewModel.Location.Value = location;
        await AnsweredAsync(viewModel);
        AssertName(MessageStrings.AlreadyExists, canCreate: false);

        void AssertName(string? error, bool canCreate) => Assert.Multiple(() =>
        {
            Assert.That(NameError(viewModel), Is.EqualTo(error));
            Assert.That(viewModel.CanCreate.Value, Is.EqualTo(canCreate));
        });
    }

    [AvaloniaTest]
    public async Task A_change_of_the_format_asks_the_disk_nothing_and_leaves_Create_enabled()
    {
        using var disk = new HeldDisk();
        disk.Release();
        CreateNewProjectViewModel viewModel = CreateViewModel(NewLocation(), disk);
        await AnsweredAsync(viewModel);
        int asked = disk.Asked.Count;

        viewModel.Size.Value = new PixelSize(1280, 720);
        viewModel.FrameRate.Value = "60";
        viewModel.SampleRate.Value = 48000;
        viewModel.ChannelLayout.Value = SpeakerLayout.Surround51;
        viewModel.SelectTemplate(viewModel.BuiltInTemplates.Single(t => t.Id == "builtin:portrait-short"));
        Assert.That(viewModel.CanCreate.Value, Is.True);

        await AnsweredAsync(viewModel);
        Assert.That(disk.Asked, Has.Count.EqualTo(asked));
    }

    // #6170: the free name can come after the dialog selected the proposed one, and typing then still replaces it.
    [AvaloniaTest]
    [TestCase("nothing", "Project10", "Project10")]
    [TestCase("types", "mine", "")]
    [TestCase("moves the caret", "Project10", "")]
    [TestCase("goes to another box", "Project10", "")]
    public async Task The_free_name_keeps_what_the_user_did_with_the_name_box(
        string userDoes, string expectedName, string expectedSelection)
    {
        // The free name is longer than the proposed one.
        string location = NewLocation([.. Enumerable.Range(1, 9).Select(number => $"Project{number}")]);
        using var disk = new HeldDisk();
        CreateNewProjectViewModel viewModel = CreateViewModel(location, disk);
        await using ShownDialog shown = await ShownDialog.OpenAsync(viewModel);
        TextBox name = shown.NameBox;
        TextBox locationBox = shown.Dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.Text == location);
        Assert.That(name.IsFocused, Is.True);
        Assert.That(name.SelectedText, Is.EqualTo("Project1"));

        switch (userDoes)
        {
            case "types":
                shown.Window.KeyTextInput("mine");
                break;
            case "moves the caret":
                PressKey(shown.Window, PhysicalKey.End);
                break;
            case "goes to another box":
                locationBox.Focus();
                break;
        }

        disk.Release();
        await AnsweredAsync(viewModel);

        TextBox focused = userDoes == "goes to another box" ? locationBox : name;
        Assert.Multiple(() =>
        {
            Assert.That(name.Text, Is.EqualTo(expectedName));
            Assert.That(name.SelectedText, Is.EqualTo(expectedSelection));
            Assert.That(shown.Window.FocusManager!.GetFocusedElement(), Is.SameAs(focused));
            if (userDoes == "types")
                Assert.That(name.CaretIndex, Is.EqualTo("mine".Length));
            else if (userDoes == "moves the caret")
                Assert.That(name.CaretIndex, Is.EqualTo("Project1".Length));
        });

        if (userDoes == "nothing")
        {
            shown.Window.KeyTextInput("replaced");
            Assert.That(viewModel.Name.Value, Is.EqualTo("replaced"));
        }
    }

    // While the disk has yet to answer, neither Enter nor a double click on a template creates anything.
    [AvaloniaTest]
    [TestCase("Enter")]
    [TestCase("double click")]
    public async Task Nothing_is_created_until_the_disk_has_answered(string gesture)
    {
        await TestReset.ResetShellAsync();
        string location = NewLocation();
        using var disk = new HeldDisk();
        CreateNewProjectViewModel viewModel = CreateViewModel(location, disk);
        try
        {
            await using ShownDialog shown = await ShownDialog.OpenAsync(viewModel);
            ListBox templates = shown.Dialog.GetVisualDescendants().OfType<ListBox>()
                .Single(list => list.Name == "BuiltInTemplates");
            // The height box leaves Enter to the dialog, which the name box and a template card keep for themselves.
            TextBox height = shown.Dialog.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "PART_InnerSecondTextBox");
            // Nothing is created either way when the gesture never arrives, so what reaches the dialog is counted.
            int reached = 0;
            if (gesture == "Enter")
                shown.Dialog.PrimaryButtonClick += (_, _) => reached++;
            else
                shown.Dialog.AddHandler(InputElement.DoubleTappedEvent, (_, _) => reached++, handledEventsToo: true);
            async Task ActAsync(int template)
            {
                if (gesture == "Enter")
                {
                    height.Focus();
                    PressKey(shown.Window, PhysicalKey.Enter);
                }
                else
                {
                    HeadlessTestHelpers.DoubleClick(
                        shown.Window, HeadlessTestHelpers.Center(templates.ContainerFromIndex(template)!, shown.Window));
                }
            }

            await ActAsync(template: 1);
            await SettleDialogAsync();
            Assert.Multiple(() =>
            {
                Assert.That(reached, Is.EqualTo(1));
                Assert.That(shown.Closed.IsCompleted, Is.False);
                Assert.That(shown.Dialog.IsVisible, Is.True);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(Directory.EnumerateFileSystemEntries(location), Is.Empty);
            });

            disk.Release();
            await AnsweredAsync(viewModel);
            // Another card, which the double click selects and then creates from.
            await ActAsync(template: 2);

            await shown.Closed.WaitAsync(s_answerTimeout);
            await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.Project.CurrentProject.Value is not null);
            Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath,
                Is.EqualTo(Path.Combine(location, "Project1", "Project1.bep")));
        }
        finally
        {
            disk.Release();
            await TestReset.ResetShellAsync();
        }
    }

    // As in the new scene dialog (#6218).
    [AvaloniaTest]
    public async Task A_second_Enter_while_the_dialog_closes_does_not_create_the_project_again()
    {
        await TestReset.ResetShellAsync();
        using var disk = new HeldDisk();
        disk.Release();
        CreateNewProjectViewModel viewModel = CreateViewModel(NewLocation(), disk);
        int created = 0;
        using IDisposable counter = viewModel.Create.Subscribe(() =>
        {
            created++;
            return Task.CompletedTask;
        });
        try
        {
            await using ShownDialog shown = await ShownDialog.OpenAsync(viewModel);
            await AnsweredAsync(viewModel);
            int clicks = 0;
            shown.Dialog.PrimaryButtonClick += (_, _) => clicks++;

            shown.CreateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            shown.CreateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            await shown.Closed.WaitAsync(s_answerTimeout);
            Assert.That((clicks, created), Is.EqualTo((2, 1)));
            await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.Project.CurrentProject.Value is not null);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static readonly TimeSpan s_answerTimeout = TestLimits.Hang;

    private static readonly GitAvailability s_installedGit =
        new(GitAvailabilityState.Installed, "git", new Version(2, 50, 0), LfsInstalled: false);

    // A new folder that holds the given ones.
    private static string NewLocation(params string[] folders)
    {
        string location = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"new-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(location);
        foreach (string folder in folders)
            Directory.CreateDirectory(Path.Combine(location, folder));
        return location;
    }

    // The files are written on the UI thread, so a network drive that does not answer held the whole app (#6219).
    [AvaloniaTest]
    public async Task The_dialog_waits_for_a_drive_that_does_not_answer()
    {
        await TestReset.ResetShellAsync();
        string location = Path.Combine(Beutl.Testing.Headless.BeutlHomeIsolation.CurrentHome!, "create-waits");
        Directory.CreateDirectory(location);
        using var answered = new ManualResetEventSlim();
        bool answers = false;
        Thread? disk = null;
        var viewModel = new CreateNewProjectViewModel(
            TestShell.Project,
            new TestVersionControlInitializer(_ => Task.FromResult(GitAvailability.NotInstalled), (_, _) => Task.FromResult(true)),
            TestShell.Configuration, location, savedLayouts: [])
        {
            QuietTime = TimeSpan.Zero,
            TryFolder = folder =>
            {
                if (answers)
                {
                    disk = Thread.CurrentThread;
                    answered.Set();
                    NewDocumentValidation.TryFolder(folder);
                    return;
                }

                answered.Wait();
                throw new IOException("away", OperatingSystem.IsWindows() ? unchecked((int)0x80070035) : OperatingSystem.IsMacOS() ? 60 : 110);
            },
        };
        viewModel.Name.Value = "waits";
        await AnsweredAsync(viewModel);
        try
        {
            await using ShownDialog shown = await ShownDialog.OpenAsync(viewModel);
            TextBox place = shown.Dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.Text == location);

            HeadlessTestHelpers.Click(shown.CreateButton);
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.IsCreating.Value);
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(place.IsEffectivelyEnabled, Is.False);
                Assert.That(shown.CreateButton.IsEffectivelyEnabled, Is.False);
                Assert.That(shown.CreateButton.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                    Is.EqualTo(new[] { Strings.CreateNewProject_Creating }));
            });
            HeadlessCapture.SaveIfRequested(shown.Window, "new-project-waits", "creating");

            PressKey(shown.Window, PhysicalKey.Escape);
            await HeadlessTestHelpers.WaitUntilAsync(() => !viewModel.IsCreating.Value);
            Assert.Multiple(() =>
            {
                Assert.That(shown.Closed.IsCompleted, Is.False, "A cancel goes back to what was filled in.");
                Assert.That(place.IsEffectivelyEnabled, Is.True);
                Assert.That(viewModel.Name.Value, Is.EqualTo("waits"));
            });

            HeadlessTestHelpers.Click(shown.CreateButton);
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.IsCreating.Value);
            answered.Set();
            await HeadlessTestHelpers.WaitUntilAsync(() => !viewModel.IsCreating.Value);
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(shown.Closed.IsCompleted, Is.False);
                Assert.That(DataValidationErrors.GetErrors(place), Is.EqualTo(new[] { Strings.CreateNewProject_NoAnswer }));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            });
            HeadlessCapture.SaveIfRequested(shown.Window, "new-project-waits", "failed");

            // A drive that has answered before the click is over closes the dialog too.
            answered.Reset();
            answers = true;
            using IDisposable answersFirst = viewModel.IsCreating.Where(creating => creating).Subscribe(_ =>
            {
                answered.Wait();
                disk!.Join();
            });
            HeadlessTestHelpers.Click(shown.CreateButton);
            Assert.That(await shown.Closed.WaitAsync(s_answerTimeout), Is.EqualTo(FAContentDialogResult.Primary));
            await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.Project.CurrentProject.Value is not null);
            Assert.That(File.Exists(Path.Combine(location, "waits", "waits.bep")), Is.True);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public void Trying_a_folder_leaves_the_disk_as_it_was()
    {
        string root = Directory.CreateTempSubdirectory("beutl-try").FullName;
        string file = Path.Combine(root, "file");
        File.WriteAllText(file, "");
        try
        {
            NewDocumentValidation.TryFolder(Path.Combine(root, "new", "project"));

            Assert.That(() => NewDocumentValidation.TryFolder(Path.Combine(file, "project")), Throws.InstanceOf<IOException>());
            Assert.That(Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories), Is.EqualTo(new[] { file }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Waits until the running check has been applied.
    private static async Task AnsweredAsync(NewDocumentViewModel viewModel)
    {
        await viewModel.Checking.WaitAsync(s_answerTimeout);
        HeadlessTestHelpers.Settle();
    }

    private static object? NameError(NewDocumentViewModel viewModel)
        => viewModel.Name.GetErrors(null)?.Cast<object>().Single();

    private static void PressKey(TopLevel topLevel, PhysicalKey key)
    {
        topLevel.KeyPressQwerty(key, RawInputModifiers.None);
        topLevel.KeyReleaseQwerty(key, RawInputModifiers.None);
        HeadlessTestHelpers.Settle();
    }

    private static async Task SettleDialogAsync()
    {
        HeadlessTestHelpers.Render(4);
        await Task.Delay(300);
        HeadlessTestHelpers.Render(4);
    }

    private static CreateNewProjectViewModel CreateViewModel(string location, HeldDisk disk)
    {
        return new CreateNewProjectViewModel(
            TestShell.Project,
            new TestVersionControlInitializer(
                _ => Task.FromResult(GitAvailability.NotInstalled),
                (_, _) => Task.FromResult(true)), TestShell.Configuration,
            location, savedLayouts: [], directoryExists: disk.Exists);
    }

    private static CreateNewProjectViewModel CreateViewModel(ProjectService projectService)
    {
        return new CreateNewProjectViewModel(
            projectService,
            new TestVersionControlInitializer(
                _ => Task.FromResult(GitAvailability.NotInstalled),
                (_, _) => Task.FromResult(true)), TestShell.Configuration);
    }

    // The new project dialog, shown over a window of its own.
    private sealed class ShownDialog : IAsyncDisposable
    {
        private ShownDialog(Window window, CreateNewProject dialog)
        {
            Window = window;
            Dialog = dialog;
            window.Show();
            Closed = dialog.ShowAsync(window);
        }

        public Window Window { get; }

        public CreateNewProject Dialog { get; }

        public Task<FAContentDialogResult> Closed { get; }

        public TextBox NameBox => Dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "NameBox");

        public Button CreateButton
            => Dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PrimaryButton");

        public static async Task<ShownDialog> OpenAsync(CreateNewProjectViewModel viewModel)
        {
            var shown = new ShownDialog(
                new Window { Width = 1200, Height = 800 }, new CreateNewProject { DataContext = viewModel });
            await SettleDialogAsync();
            return shown;
        }

        public async ValueTask DisposeAsync()
        {
            if (!Closed.IsCompleted)
                Dialog.Hide();
            await Closed;
            Window.Close();
        }
    }

    private sealed class TestVersionControlInitializer(
        Func<CancellationToken, Task<GitAvailability>> getAvailabilityAsync,
        Func<Project, CancellationToken, Task<bool>> initializeNewProjectAsync)
        : IProjectVersionControlInitializer
    {
        private readonly Func<Project, CancellationToken, Task<bool>> _initializeNewProjectAsync =
            initializeNewProjectAsync;
        private int _beginCalls;
        private int _disposeCalls;

        public int BeginCalls => Volatile.Read(ref _beginCalls);

        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        public Task<GitAvailability> GetAvailabilityAsync(
            CancellationToken cancellationToken)
        {
            return getAvailabilityAsync(cancellationToken);
        }

        // The dialog records the first version before the project opens, so it never initializes the
        // open project.
        public Task<bool> InitializeCurrentProjectAsync(
            Project project,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException(
                "The new-project dialog must not initialize the open project.");
        }

        public INewProjectVersionControlSetup BeginNewProject()
        {
            Interlocked.Increment(ref _beginCalls);
            return new Setup(this);
        }

        private sealed class Setup(TestVersionControlInitializer owner) : INewProjectVersionControlSetup
        {
            public Task<bool> InitializeAsync(Project project, CancellationToken cancellationToken)
            {
                return owner._initializeNewProjectAsync(project, cancellationToken);
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref owner._disposeCalls);
                return ValueTask.CompletedTask;
            }
        }
    }
}
