using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.HeadlessUITests.ComputerExports;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.OtherComputers;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;
using Beutl.Views;

namespace Beutl.HeadlessUITests.ProjectSync;

// The window of Beutl on the laptop, which shows a project of the studio. The studio exports it itself.
internal sealed class OtherProjectStage : IAsyncDisposable
{
    public const string ProjectName = "Summer trip";
    private readonly string[] _recentProjects = [.. ViewConfig.RecentProjects];
    private readonly bool _isListExpanded = ViewConfig.IsProjectListExpanded.Value;
    private RemoteMethods _methods = null!;
    private MainView _view = null!;

    public AppWithComputers App { get; private set; } = null!;

    public LinkedComputer Studio { get; private set; } = null!;

    // The project, as the studio lets others use it.
    public OperatedProject Operated { get; } = new();

    // Those that the studio lists, with their pictures.
    public List<(RemoteProject Project, byte[] Picture)> Listed { get; } = [];

    // What the studio writes files with.
    public PanelEncoder StudioEncoder { get; } = new();

    public SyncedFolder StudioDrive { get; } = new();

    // The scene on the studio, which has a sound of a second.
    public Scene StudioScene { get; private set; } = null!;

    public string Sound => StudioDrive.Get("sound.wav");

    public ExportPanelHarness Harness { get; private set; } = null!;

    public ExportPanelViewModel Panel => Harness.Panel;

    public Window Window { get; private set; } = null!;

    public static OtherProjectViewModel? Shown => TestShell.MainViewModel.OtherProject.Value;

    private static ViewConfig ViewConfig => TestShell.Configuration.ViewConfig;

    // isOld is for a studio whose Beutl does not export scenes of its own.
    public static async Task<OtherProjectStage> StartAsync(bool isOld = false, string studio = "Studio PC", string project = ProjectName, int width = 1280, int height = 720)
    {
        await TestReset.ResetShellAsync();
        TestShell.EnsureDecoder<WaveDecoderInfo>();
        var stage = new OtherProjectStage();
        ViewConfig.RecentProjects.Clear();
        ViewConfig.IsProjectListExpanded.Value = true;
        stage.App = await AppWithComputers.StartAsync(hasOtherProjects: true);
        stage.Studio = await stage.App.AddAsync(studio, stage.StudioEncoder, register: stage.Register);
        if (isOld) stage.Studio.Scenes.IsOffered = false;
        if (isOld) await stage.RestartStudioAsync();
        stage.CreateProject(project);
        // The laptop may have asked already.
        stage.TellProjects();
        stage.Bind();
        stage._view = new MainView { DataContext = TestShell.MainViewModel };
        stage.Window = new Window { Content = stage._view, Width = width, Height = height };
        stage.Window.Show();
        TestShell.Editor.Window = stage.Window;
        stage.Harness = ExportPanelHarness.Attach(() => TestShell.MainViewModel.ExportPanel.Value!, Path.Combine(stage.App.Others.Directory, "movies"));
        HeadlessTestHelpers.Render(2);
        return stage;
    }

    private void Register(RemoteMethods methods)
    {
        _methods = methods;
        methods.Add(RemoteProjectMethods.Capability, RemoteProjectMethods.List, (_, _) => Task.FromResult(new RemoteProjectList([.. Listed.Select(listed => listed.Project)])));
        methods.Add<RemoteThumbnailParams, RemoteThumbnail>(RemoteProjectMethods.Capability, RemoteProjectMethods.Thumbnail, (_, parameters, _) =>
        {
            (RemoteProject project, byte[] picture) = Listed.Single(listed => listed.Project.Id == parameters.Id);
            return Task.FromResult(new RemoteThumbnail(project.ThumbnailVersion!, 16, 9, Convert.ToBase64String(picture)));
        });
        Operated.Register(methods);
    }

    private void CreateProject(string name)
    {
        ComputerExportHostTests.WriteSound(Sound);
        StudioScene = new Scene(1920, 1080, "Main") { Uri = new Uri(StudioDrive.Get($"{name}/Main/Main.scene")) };
        StudioScene.Duration.Value = MediaTime.FromSeconds(1);
        SyncedFolder.AddElement(StudioScene, "0.belm", new Audio.SourceSound { Source = { Value = ComputerExportHostTests.OpenSound(Sound) } }, 0);
        _ = new Project { Uri = new Uri(StudioDrive.Get($"{name}/{name}.bep")), Items = { StudioScene } };
        Studio.Scenes.Add(StudioScene);
        var project = new RemoteProject(
            "id-trip", name, $"C:\\Videos\\{name}\\{name}.bep", false, 0, 0, RemoteAgentState.Idle, false, DateTime.Today.AddHours(-1), new RemoteSceneSummary(1920, 1080, "30", 1));
        Listed.Add((project, []));
        Operated.Set(project, () => Listed.Single(listed => listed.Project.Id == project.Id).Project, ReadTimeline());
    }

    // As the studio tells it.
    private RemoteTimelineOverview ReadTimeline()
        => RemoteTimelineWatch.Compose("id-trip", RemoteTimelineSnapshot.Take(StudioScene, StudioScene.Uri!.LocalPath), RemoteTimelineWatch.MaxOverviewBytes).Overview;

    // Somebody has changed the scene over there.
    public void TellTimeline() => Operated.Show(ReadTimeline());

    public void TellProjects() => _methods.Notify(RemoteProjectMethods.Capability, RemoteProjectMethods.Changed, new RemoteProjectsChanged(
        [.. Listed.Select(listed => listed.Project)], [], [.. Listed.Select(listed => listed.Project.Id)]));

    private void Bind()
    {
        App.Service.OtherProjects!.CreateStream = Operated.Playback.CreateStream;
        TestShell.MainViewModel.BindProjectSync(App.Service.Synchronizer, App.Service.ProjectOverview);
        SyncedWindow.List.Feed.Bind(ViewConfig, TestShell.MainViewModel);
    }

    public async Task RestartStudioAsync()
    {
        await Studio.StopAsync();
        await Studio.StartAsync();
        await App.WaitUntilSeenAsync(Studio);
    }

    // Beutl on the laptop is started again.
    public async Task RestartAsync(Func<Task> meanwhile)
    {
        await CloseAsync();
        TestShell.MainViewModel.BindProjectSync(null, null);
        await App.StopServiceAsync();
        await meanwhile();
        await App.StartServiceAsync();
        await App.WaitUntilSeenAsync(Studio);
        Bind();
    }

    public async Task OpenAsync(string project = ProjectName)
    {
        await SyncedWindow.UntilAsync(() => SyncedWindow.List.Rows.OfType<RecentProjectItem>().Any(item => item.Name == project && !item.IsAway.Value), "The project is not listed.");
        SyncedWindow.List.Open(SyncedWindow.GetItem(project, isElsewhere: true));
        await SyncedWindow.UntilAsync(() => Shown is { State.Value: OtherProjectState.Open, ExportPanel.Value: not null }, "The project does not open.");
        HeadlessTestHelpers.Render(2);
    }

    public static Task CloseAsync() => TestShell.MainViewModel.OtherProjects.CloseAsync().WaitAsync(TestLimits.Hang);

    public async Task UntilAsync(Func<bool> condition, string message)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(condition, TestLimits.Hang);
        }
        catch (TimeoutException)
        {
            ExportPanelViewModel? panel = TestShell.MainViewModel.ExportPanel.Value;
            string rows = string.Join(" / ", panel?.ActiveJobs.Concat(panel.PastJobs).Select(job => $"{job.Status.Value} {job.Ratio.Value:0.00}") ?? []);
            Assert.Fail($"{message} Notices: {string.Join(" / ", panel?.Notices.Select(notice => notice.Text) ?? [])}. Rows: {rows}. Studio: {StudioEncoder.Started} started.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        StudioEncoder.Release = Task.CompletedTask;
        await CloseAsync();
        ExportPanelHarness.RemoveEncoders();
        TestShell.Editor.Window = null;
        Window.Close();
        _view.DataContext = null;
        await TestReset.ResetShellAsync();
        TestShell.MainViewModel.BindProjectSync(null, null);
        SyncedWindow.List.Feed.Bind(ViewConfig, TestShell.MainViewModel);
        await Operated.Playback.StopAsync();
        await App.DisposeAsync();
        StudioDrive.Dispose();
        ViewConfig.RecentProjects.Replace(_recentProjects);
        ViewConfig.IsProjectListExpanded.Value = _isListExpanded;
        HeadlessTestHelpers.Settle();
    }
}
