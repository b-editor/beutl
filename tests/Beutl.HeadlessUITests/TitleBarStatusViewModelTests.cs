using System.Reactive.Linq;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class TitleBarStatusViewModelTests
{
    [AvaloniaTest]
    public async Task The_download_keeps_its_progress_while_another_task_runs_beside_it()
    {
        var startup = new ReactivePropertySlim<bool>(true);
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices().Add<Beutl.Configuration.GlobalConfiguration>(() => TestShell.Configuration), TestShell.Sessions);
        await using var endpoint = new AgentHostEndpoint(
            new ProjectService(new Beutl.Configuration.ViewConfig(), TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), editorService, UnavailableAgentAiBackend.Instance, AgentHostEndpoint.DefaultPort, "test-token");
        using var status = new TitleBarStatusViewModel(
            startup,
            editorService,
            endpoint,
            Observable.Return<AuthenticatedUser?>(null),
            Observable.Return(AiJobMonitorSnapshot.Empty),
            CreateJobKinds(),
            () => { },
            Observable.Return(new AppUpdateStatus("Downloading", IsBusy: true, Progress: 0.5)));
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.Startup | TitleBarActivities.Update));
            Assert.That(status.UpdateProgress.Value, Is.EqualTo(0.5));
        });

        startup.Value = false;
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.Update));
            Assert.That(status.UpdateProgress.Value, Is.EqualTo(0.5));
        });
    }

    [AvaloniaTest]
    public async Task Busy_and_the_update_row_follow_the_app_update()
    {
        var update = new ReactivePropertySlim<AppUpdateStatus>(AppUpdateStatus.Idle);
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices().Add<Beutl.Configuration.GlobalConfiguration>(() => TestShell.Configuration), TestShell.Sessions);
        await using var endpoint = new AgentHostEndpoint(
            new ProjectService(new Beutl.Configuration.ViewConfig(), TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), editorService, UnavailableAgentAiBackend.Instance, AgentHostEndpoint.DefaultPort, "test-token");
        bool opened = false;
        using var status = new TitleBarStatusViewModel(
            Observable.Return(false),
            editorService,
            endpoint,
            Observable.Return<AuthenticatedUser?>(null),
            Observable.Return(AiJobMonitorSnapshot.Empty),
            CreateJobKinds(),
            () => { },
            update,
            () => opened = true);
        Dispatcher.UIThread.RunJobs();
        Assert.That(status.AppUpdate.Value.IsActive, Is.False);

        update.Value = new AppUpdateStatus("Downloading", IsBusy: true);
        Dispatcher.UIThread.RunJobs();
        Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.Update));
        Assert.That(status.AppUpdate.Value.Text, Is.EqualTo("Downloading"));
        Assert.That(status.UpdateProgress.Value, Is.Null);
        Assert.That(status.ToolTip.Value, Does.Contain("Downloading"));

        update.Value = new AppUpdateStatus("Downloading", IsBusy: true, Progress: 0.5);
        Dispatcher.UIThread.RunJobs();
        Assert.That(status.UpdateProgress.Value, Is.EqualTo(0.5));
        Assert.That(status.IsUpdateInstalling.Value, Is.False);

        update.Value = new AppUpdateStatus("Installing", IsBusy: true, IsInstalling: true);
        Dispatcher.UIThread.RunJobs();
        Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.Update));
        Assert.That(status.IsUpdateInstalling.Value, Is.True);

        update.Value = new AppUpdateStatus("Ready", IsBusy: false, Progress: 1);
        Dispatcher.UIThread.RunJobs();
        Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.None));
        Assert.That(status.UpdateProgress.Value, Is.Null);
        Assert.That(status.IsUpdateInstalling.Value, Is.False);
        Assert.That(status.AppUpdate.Value.IsActive, Is.True);

        status.OpenAppUpdate();
        Assert.That(opened, Is.True);
    }

    [AvaloniaTest]
    public async Task Busy_follows_startup_tasks_running_outputs_and_running_ai_jobs()
    {
        var startup = new ReactivePropertySlim<bool>();
        var snapshots = new ReactivePropertySlim<AiJobMonitorSnapshot>(AiJobMonitorSnapshot.Empty);
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices().Add<Beutl.Configuration.GlobalConfiguration>(() => TestShell.Configuration), TestShell.Sessions);
        await using var endpoint = new AgentHostEndpoint(
            new ProjectService(new Beutl.Configuration.ViewConfig(), TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), editorService, UnavailableAgentAiBackend.Instance, AgentHostEndpoint.DefaultPort, "test-token");
        using var status = new TitleBarStatusViewModel(
            startup,
            editorService,
            endpoint,
            Observable.Return<AuthenticatedUser?>(null),
            snapshots,
            CreateJobKinds(),
            () => { });
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.None));
            Assert.That(status.ToolTip.Value, Is.EqualTo(StatusStrings.Title));
            Assert.That(status.AccountText.Value, Is.EqualTo(StatusStrings.NotSignedIn));
        });

        startup.Value = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.Startup));
            Assert.That(status.StartupText.Value, Is.EqualTo(StatusStrings.Running));
            Assert.That(status.ToolTip.Value, Does.Contain(Strings.RunningStartupTasks));
        });

        startup.Value = false;
        using (OutputProfileItem output = CreateOutput(editorService))
        using (editorService.ActiveWorkspace.Value.TrackRunningOutput(output))
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.Output));
                Assert.That(status.StartupText.Value, Is.EqualTo(StatusStrings.Done));
                Assert.That(status.OutputsText.Value, Is.EqualTo(string.Format(StatusStrings.RunningCount, 1)));
                Assert.That(status.RunningOutputs.Select(row => row.Title), Is.EqualTo(new[] { "intro.scene - Default" }));
                // An output of an extension need not tell how far it is.
                Assert.That(status.RunningOutputs.Single().IsIndeterminate.Value, Is.True);
                Assert.That(status.OutputProgress.Value, Is.Null);
            });
        }

        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.None));
            Assert.That(status.HasRunningOutputs.Value, Is.False);
            Assert.That(status.RunningOutputs, Is.Empty);
        });

        snapshots.Value = new AiJobMonitorSnapshot(
            [CreateJob("running-job", "running"), CreateJob("finished-job", "succeeded")], null, false, null);
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.RunningAiJobCount.Value, Is.EqualTo(1));
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.AiJob));
            Assert.That(status.AiJobsText.Value, Is.EqualTo(string.Format(StatusStrings.RunningCount, 1)));
        });
    }

    [AvaloniaTest]
    public async Task The_dots_stand_for_the_mean_of_the_exports_that_tell_how_far_they_are()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices().Add<Beutl.Configuration.GlobalConfiguration>(() => TestShell.Configuration), TestShell.Sessions);
        await using var endpoint = new AgentHostEndpoint(
            new ProjectService(new Beutl.Configuration.ViewConfig(), TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), editorService, UnavailableAgentAiBackend.Instance, AgentHostEndpoint.DefaultPort, "test-token");
        using var status = new TitleBarStatusViewModel(
            Observable.Return(false),
            editorService,
            endpoint,
            Observable.Return<AuthenticatedUser?>(null),
            Observable.Return(AiJobMonitorSnapshot.Empty),
            CreateJobKinds(),
            () => { });
        var first = new TestRunningOutput("first.mp4");
        var second = new TestRunningOutput("second.mp4");
        EditorWorkspace workspace = editorService.ActiveWorkspace.Value;
        using (workspace.TrackRunningOutput(first))
        {
            Dispatcher.UIThread.RunJobs();
            Assert.That(status.OutputProgress.Value, Is.Null);

            first.Progress.Value = new OutputProgress(OutputStage.Running, 0.8);
            Dispatcher.UIThread.RunJobs();
            Assert.That(status.OutputProgress.Value, Is.EqualTo(0.8));

            using (workspace.TrackRunningOutput(second))
            {
                Dispatcher.UIThread.RunJobs();
                Assert.That(status.OutputProgress.Value, Is.EqualTo(0.8), "the second one still waits for its turn");

                second.Progress.Value = new OutputProgress(OutputStage.Running, 0.2);
                Dispatcher.UIThread.RunJobs();
                Assert.That(status.OutputProgress.Value, Is.EqualTo(0.5));
            }
        }

        Dispatcher.UIThread.RunJobs();
        Assert.That(status.OutputProgress.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task Busy_uses_ai_activity_indicator_while_agents_are_running()
    {
        var runningAgents = new ReactivePropertySlim<int>(0);
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices().Add<Beutl.Configuration.GlobalConfiguration>(() => TestShell.Configuration), TestShell.Sessions);
        await using var endpoint = new AgentHostEndpoint(
            new ProjectService(new Beutl.Configuration.ViewConfig(), TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), editorService, UnavailableAgentAiBackend.Instance, AgentHostEndpoint.DefaultPort, "test-token");
        using var status = new TitleBarStatusViewModel(
            Observable.Return(false),
            editorService,
            endpoint,
            Observable.Return<AuthenticatedUser?>(null),
            Observable.Return(AiJobMonitorSnapshot.Empty),
            CreateJobKinds(),
            () => { },
            runningAgentCount: runningAgents);
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.None));
            Assert.That(status.AgentsText.Value, Is.EqualTo(StatusStrings.None));
        });

        runningAgents.Value = 2;
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.RunningAgentCount.Value, Is.EqualTo(2));
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.AiJob));
            Assert.That(status.AgentsText.Value, Is.EqualTo(string.Format(StatusStrings.RunningCount, 2)));
            Assert.That(status.ToolTip.Value, Does.Contain(AgentStrings.Title));
        });

        runningAgents.Value = 0;
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(status.Activities.Value, Is.EqualTo(TitleBarActivities.None));
            Assert.That(status.AgentsText.Value, Is.EqualTo(StatusStrings.None));
            Assert.That(status.ToolTip.Value, Is.EqualTo(StatusStrings.Title));
        });
    }

    [AvaloniaTest]
    public async Task Opening_the_popup_samples_resources_and_services()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices().Add<Beutl.Configuration.GlobalConfiguration>(() => TestShell.Configuration), TestShell.Sessions);
        await using var endpoint = new AgentHostEndpoint(
            new ProjectService(new Beutl.Configuration.ViewConfig(), TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), editorService, UnavailableAgentAiBackend.Instance, AgentHostEndpoint.DefaultPort, "test-token");
        using var status = new TitleBarStatusViewModel(
            Observable.Return(false),
            editorService,
            endpoint,
            Observable.Return<AuthenticatedUser?>(null),
            Observable.Return(AiJobMonitorSnapshot.Empty),
            CreateJobKinds(),
            () => { });

        status.OnPopupOpened();
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(status.ProcessMemoryText.Value, Is.Not.EqualTo(StatusStrings.Loading));
                Assert.That(status.ManagedHeapText.Value, Is.Not.EqualTo(StatusStrings.Loading));
                Assert.That(status.LiveMcpText.Value, Is.EqualTo(StatusStrings.Stopped));
                Assert.That(status.LiveMcpEndpoint.Value, Is.Null);
            });

            // The frame cache is counted off the UI thread.
            await HeadlessTestHelpers.WaitUntilAsync(
                () => status.FrameCacheText.Value != StatusStrings.Loading,
                TimeSpan.FromSeconds(1));
        }
        finally
        {
            status.OnPopupClosed();
        }
    }

    private static IAiJobKindRegistry CreateJobKinds()
    {
        var jobKinds = new Mock<IAiJobKindRegistry>();
        jobKinds.Setup(registry => registry.GetStatus(It.IsAny<AiJob>()))
            .Returns((AiJob job) => job.Status.Value == "running"
                ? new AiJobStatusSemantics(isTerminal: false, shouldPoll: true)
                : new AiJobStatusSemantics(isTerminal: true, shouldPoll: false));
        return jobKinds.Object;
    }

    private static OutputProfileItem CreateOutput(EditorService editorService)
    {
        var context = new Mock<IOutputContext>();
        context.SetupGet(c => c.Name).Returns(new ReactivePropertySlim<string>("Default"));
        context.SetupGet(c => c.Object).Returns(new Project { Uri = new Uri("file:///work/intro.scene") });
        return new OutputProfileItem(context.Object, TestShell.CreateEditorContextMock().Object, editorService.ActiveWorkspace.Value);
    }

    private static AiJob CreateJob(string id, string status)
    {
        var time = new DateTimeOffset(2026, 10, 10, 9, 0, 0, TimeSpan.Zero);
        return new AiJob(
            new AiJobId(id),
            new AiJobKindId("image"),
            new AiJobStatusId(status),
            null,
            null,
            null,
            null,
            false,
            time,
            time);
    }
}
