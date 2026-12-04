using Avalonia.Headless.NUnit;
using Beutl.Api.Services;
using Beutl.Editor.Components.AiWorkspaceTab.ViewModels;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// Two main windows on one AppRuntime: what Beutl runs once per process is made once, and the rest once for each window.
[TestFixture, NonParallelizable]
public sealed class AppRuntimeTests
{
    private static readonly (string Name, Func<MainViewModel, object?> Read)[] s_onePerProcess =
    [
        (nameof(MainViewModel._beutlClients), main => main._beutlClients),
        (nameof(MainViewModel.ExtensionProvider), main => main.ExtensionProvider),
        (nameof(MainViewModel.ToolTabExtensions), main => main.ToolTabExtensions),
        (nameof(MainViewModel.EditorExtensions), main => main.EditorExtensions),
        (nameof(MainViewModel.ToolWindowExtensions), main => main.ToolWindowExtensions),
        (nameof(MainViewModel.ContextCommandManager), main => main.ContextCommandManager),
        (nameof(MainViewModel.SettingsSync), main => main.SettingsSync),
        (nameof(MainViewModel.CaptionSerializer), main => main.CaptionSerializer),
        (nameof(MainViewModel.IsRunningStartupTasks), main => main.IsRunningStartupTasks),
        ("agent runtime", main => main.EditorService.AgentWorkspaceHost?.Runtime),
    ];

    private static readonly (string Name, Func<MainViewModel, object?> Read)[] s_onePerWindow =
    [
        (nameof(MainViewModel.ProjectService), main => main.ProjectService),
        (nameof(MainViewModel.EditorService), main => main.EditorService),
        (nameof(MainViewModel.VersionControl), main => main.VersionControl),
        (nameof(MainViewModel.AgentHostEndpoint), main => main.AgentHostEndpoint),
        ("agent workspace host", main => main.EditorService.AgentWorkspaceHost),
        (nameof(MainViewModel.RepositoryClone), main => main.RepositoryClone),
        (nameof(MainViewModel.ProjectDiskDeletion), main => main.ProjectDiskDeletion),
        (nameof(MainViewModel.ProjectDiskRename), main => main.ProjectDiskRename),
        (nameof(MainViewModel.SceneDiskRename), main => main.SceneDiskRename),
        (nameof(MainViewModel.MenuBar), main => main.MenuBar),
        (nameof(MainViewModel.MenuItems), main => main.MenuItems),
        (nameof(MainViewModel.TitleBreadcrumbBar), main => main.TitleBreadcrumbBar),
        (nameof(MainViewModel.TitleBarBranch), main => main.TitleBarBranch),
        (nameof(MainViewModel.Status), main => main.Status),
        (nameof(MainViewModel.EditorHost), main => main.EditorHost),
        (nameof(MainViewModel.ProjectList), main => main.ProjectList),
        (nameof(MainViewModel.CommandPalette), main => main.CommandPalette),
        (nameof(MainViewModel.TabSwitcher), main => main.TabSwitcher),
    ];

    [AvaloniaTest]
    public async Task Two_windows_share_what_runs_once_per_process()
    {
        await TestReset.ResetShellAsync();
        AppRuntime app = CreateRuntime();
        MainViewModel first = new(app), second = new(app);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                foreach ((string name, Func<MainViewModel, object?> read) in s_onePerProcess)
                    Assert.That(read(second), Is.Not.Null.And.SameAs(read(first)), name);

                // The lists both windows show follow the one provider.
                Assert.That(first.ToolTabExtensions, Is.Not.Empty);
                Assert.That(first.EditorExtensions, Is.Not.Empty);
                Assert.That(first.ToolWindowExtensions, Is.Not.Empty);
            }
        }
        finally { await DisposeAsync(first, second); }
    }

    [AvaloniaTest]
    public async Task Each_window_has_its_own_of_what_belongs_to_a_window()
    {
        await TestReset.ResetShellAsync();
        AppRuntime app = CreateRuntime();
        MainViewModel first = new(app), second = new(app);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                foreach ((string name, Func<MainViewModel, object?> read) in s_onePerWindow)
                    Assert.That(read(second), Is.Not.Null.And.Not.SameAs(read(first)), name);
            }
        }
        finally { await DisposeAsync(first, second); }
    }

    [AvaloniaTest]
    public async Task The_notification_of_a_finished_AI_job_opens_the_job_center_in_a_window()
    {
        await TestReset.ResetShellAsync();
        AppRuntime app = CreateRuntime();
        MainViewModel first = new(app), second = new(app);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            EditViewModel[] editors = [OpenScene(first), OpenScene(second)];
            Assert.That(editors.Count(ShowsJobCenter), Is.Zero);

            var running = new AiJob(new AiJobId("job-1"), AiJobKinds.Video, AiJobStatuses.Running,
                null, null, null, null, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            app.AiJobCompletionNotifier.ProcessSnapshot(new AiJobMonitorSnapshot([running], null, false, null));
            app.AiJobCompletionNotifier.ProcessSnapshot(
                new AiJobMonitorSnapshot([running with { Status = AiJobStatuses.Succeeded }], null, false, null));
            NotificationAction open = notifications.All.SelectMany(notification => notification.Actions ?? [])
                .Single(action => action.Text == Strings.AiJobCenter);

            open.Callback();
            HeadlessTestHelpers.Settle();

            Assert.That(editors.Count(ShowsJobCenter), Is.EqualTo(1), "One window shows it, whichever the runtime picks.");
        }
        finally { await DisposeAsync(first, second); }
    }

    private static AppRuntime CreateRuntime()
    {
        var app = new AppRuntime(TestShell.MainViewModel.AppServices, TestShell.MainViewModel.SessionId, static _ => { });
        app.ExtensionProvider.AddExtensions(0, LoadPrimitiveExtensionTask.PrimitiveExtensions);
        return app;
    }

    private static EditViewModel OpenScene(MainViewModel main)
    {
        string directory = TestShell.NewWorkspace("app-runtime-" + Guid.NewGuid().ToString("N"));
        var scene = new Scene { Uri = new Uri(Path.Combine(directory, "main.scene")) };
        CoreSerializer.StoreToUri(scene, scene.Uri);
        main.EditorService.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        return (EditViewModel)main.EditorService.SelectedTabItem.Value!.Context.Value;
    }

    private static bool ShowsJobCenter(EditViewModel editor)
        => editor.FindToolTab<AiWorkspaceViewModel>(tab => tab.SelectedSection.Value?.Id == AiWorkspaceSection.Jobs) is not null;

    private static async Task DisposeAsync(params MainViewModel[] windows)
    {
        foreach (MainViewModel window in windows)
        {
            window.Dispose();
            await window.WaitForDisposalAsync();
        }
    }
}
