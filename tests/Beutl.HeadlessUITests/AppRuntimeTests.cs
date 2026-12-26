using Avalonia.Headless.NUnit;
using Beutl.Services;
using Beutl.Services.StartupTasks;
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
        MainViewModel first = new(app),
            second = new(app);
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
        finally
        {
            await DisposeAsync(first, second);
        }
    }

    [AvaloniaTest]
    public async Task Each_window_has_its_own_of_what_belongs_to_a_window()
    {
        await TestReset.ResetShellAsync();
        AppRuntime app = CreateRuntime();
        MainViewModel first = new(app),
            second = new(app);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                foreach ((string name, Func<MainViewModel, object?> read) in s_onePerWindow)
                    Assert.That(read(second), Is.Not.Null.And.Not.SameAs(read(first)), name);
            }
        }
        finally
        {
            await DisposeAsync(first, second);
        }
    }

    private static AppRuntime CreateRuntime()
    {
        var app = new AppRuntime(TestShell.MainViewModel.AppServices, TestShell.MainViewModel.SessionId, static _ =>
        { });
        app.ExtensionProvider.AddExtensions(0, LoadPrimitiveExtensionTask.PrimitiveExtensions);
        return app;
    }

    private static async Task DisposeAsync(params MainViewModel[] windows)
    {
        foreach (MainViewModel window in windows)
        {
            window.Dispose();
            await window.WaitForDisposalAsync();
        }
    }
}
