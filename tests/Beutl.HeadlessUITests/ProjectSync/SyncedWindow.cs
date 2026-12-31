using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Media.Source;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Services.ProjectSync;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests.ProjectSync;

// The window of Beutl on the laptop, which is linked with the studio.
internal sealed class SyncedWindow : IAsyncDisposable
{
    private readonly string[] _recentProjects = [.. ViewConfig.RecentProjects];
    private readonly bool _isListExpanded = ViewConfig.IsProjectListExpanded.Value;
    private readonly Func<string, bool>? _isExpected = OfflineMediaPlaceholder.IsExpected;
    private ProjectSyncOverview _overview = null!;
    private MainView? _view;

    public SyncedComputers All { get; private set; } = null!;

    public SyncedComputer Laptop => All.Laptop;

    public SyncedComputer Studio => All.Studio;

    public Window Window { get; private set; } = null!;

    // What the user is told as long as the window is not shown.
    public NotificationCapture Notifications { get; } = new(TestShell.Notifications);

    public static ProjectListViewModel List => TestShell.MainViewModel.ProjectList;

    public static ProjectSyncCommands Commands => TestShell.MainViewModel.ProjectSync!;

    private static ViewConfig ViewConfig => TestShell.Configuration.ViewConfig;

    // hasLfs is false for a laptop without Git LFS, whatever there is where the test runs.
    public static async Task<SyncedWindow> OpenAsync(
        string studio = "Studio PC", int width = 1280, int height = 720, bool isShown = true, bool hasLfs = true, TimeSpan? peerTimeout = null)
    {
        await TestReset.ResetShellAsync();
        var window = new SyncedWindow();
        ViewConfig.RecentProjects.Clear();
        ViewConfig.IsProjectListExpanded.Value = true;
        window.All = await SyncedComputers.StartAsync(new AppProjectSyncServices(
            LoadedProjects.Of(BeutlApplication.Current), TestShell.Configuration, sharedMediaFolders: null, TestShell.FontManager, new ContentHashes(null),
            git: hasLfs ? null : TestGit.CreateLocator(hasLfs: false)), studio, peerTimeout);
        TestShell.Configuration.EditorConfig.DefaultProjectDirectory.Value = window.Laptop.Drive.Get("projects");
        await window.BeginSyncAsync();
        if (isShown)
        {
            window._view = new MainView { DataContext = TestShell.MainViewModel };
            window.Window = new Window { Content = window._view, Width = width, Height = height };
            window.Window.Show();
            TestShell.Editor.Window = window.Window;
            HeadlessTestHelpers.Render(2);
        }

        return window;
    }

    // Until the window knows the other computer. Also after the laptop was started again.
    public async Task BeginSyncAsync()
    {
        _overview = new ProjectSyncOverview(Laptop.Sync, Laptop.Others);
        Laptop.Host.PeersChanged += (_, _) => _overview.Refresh();
        TestShell.MainViewModel.BindProjectSync(Laptop.Sync, _overview);
        OfflineMediaPlaceholder.IsExpected = Laptop.Sync.IsArriving;
        List.Feed.Bind(ViewConfig, TestShell.MainViewModel);
        await UntilAsync(() => _overview.Computers.Count > 0, "The window does not know the other computer.");
    }

    // A project that the user has, with the picture that it has in the lists.
    public string CreateProject(string name, params Engine.EngineObject[] objects)
    {
        string file = Laptop.Drive.CreateProject(name, objects);
        ViewConfig.UpdateRecentProject(file);
        return file;
    }

    public static Task UntilAsync(Func<bool> condition, string message) => HeadlessTestHelpers.WaitUntilAsync(condition, TestLimits.Hang, message);

    // What the rows of the list say, in their order.
    public static string[] ReadRows() =>
    [
        .. List.Rows.Select(row => row switch
        {
            ProjectListHeading heading => $"# {heading.Name}{(heading.IsOnline ? " *" : "")}{(heading.Detail is null ? "" : $" ({heading.Detail})")}",
            RecentProjectItem { Sync.Value: { } line } item => $"{item.Name}: {line.Text}",
            RecentProjectItem item => item.Name,
            _ => "",
        }),
    ];

    public static RecentProjectItem GetItem(string name, bool isElsewhere = false)
        => List.Rows.OfType<RecentProjectItem>().Single(item => item.Name == name && item.Computer is not null == isElsewhere);

    public ListBox ListBox => Window.GetVisualDescendants().OfType<ProjectListView>().Single().FindControl<ListBox>("projectList")!;

    // Opens the menu of a project in the sidebar. Null when it has nothing to offer.
    public async Task<FAMenuFlyout?> OpenMenuAsync(RecentProjectItem item)
    {
        await UntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return ListBox.ContainerFromItem(item) is not null;
        }, "The sidebar does not show the project.");
        var row = (ListBoxItem)ListBox.ContainerFromItem(item)!;
        var menu = (FAMenuFlyout)row.ContextFlyout!;
        menu.ShowAt(row);
        HeadlessTestHelpers.Render();
        return menu.IsOpen ? menu : null;
    }

    public async ValueTask DisposeAsync()
    {
        await TestShell.MainViewModel.OtherProjects.CloseAsync();
        TestShell.Editor.Window = null;
        Window?.Close();
        _view?.DataContext = null;
        await TestReset.ResetShellAsync();
        TestShell.MainViewModel.BindProjectSync(null, null);
        OfflineMediaPlaceholder.IsExpected = _isExpected;
        List.Feed.Bind(ViewConfig, TestShell.MainViewModel);
        await _overview.DisposeAsync();
        await All.DisposeAsync();
        TestShell.Configuration.EditorConfig.DefaultProjectDirectory.Value = null;
        ViewConfig.RecentProjects.Replace(_recentProjects);
        ViewConfig.IsProjectListExpanded.Value = _isListExpanded;
        Notifications.Dispose();
        HeadlessTestHelpers.Settle();
    }
}
