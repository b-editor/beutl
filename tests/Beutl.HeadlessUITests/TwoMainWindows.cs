using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// Two main windows on one runtime, each with its own projects. The shell of the tests is a window as well, of another
// runtime on the same ledger. Disposing this closes both windows without saving, and puts the settings back.
internal sealed class TwoMainWindows : IAsyncDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly bool _oldAutoCommitOnClose;
    private readonly bool _oldAutoSaveSuppressed;
    private readonly string[] _oldRecentProjects;
    private readonly string[] _oldRecentFiles;
    private readonly string? _oldLastOpened;
    private readonly string[] _oldWindowProjects;
    private readonly bool _oldProjectListExpanded;
    private readonly List<HeldOpening> _heldOpenings = [];

    private TwoMainWindows()
    {
        // An autosave or a close snapshot would write the edits that a test expects to stay in memory.
        VersionControlConfig versionControl = TestShell.Configuration.VersionControlConfig;
        _oldAutoCommitOnClose = versionControl.AutoCommitOnClose.Value;
        versionControl.AutoCommitOnClose.Value = false;
        _oldAutoSaveSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
        _oldRecentProjects = [.. ViewConfig.RecentProjects];
        _oldRecentFiles = [.. ViewConfig.RecentFiles];
        _oldLastOpened = ViewConfig.LastOpenedProjectFile.Value;
        _oldWindowProjects = [.. ViewConfig.WindowProjectFiles];
        _oldProjectListExpanded = ViewConfig.IsProjectListExpanded.Value;
        ViewConfig.RecentProjects.Clear();

        App = new AppRuntime(TestShell.MainViewModel.AppServices, TestShell.MainViewModel.SessionId, static _ => { });
        App.ExtensionProvider.AddExtensions(0, LoadPrimitiveExtensionTask.PrimitiveExtensions);
        App.LoadedProjects.RequestedElsewhere += OnRequestedElsewhere;
        First = new MainViewModel(App);
        Second = new MainViewModel(App);
        HeadlessTestHelpers.Settle();
    }

    public static ViewConfig ViewConfig => TestShell.Configuration.ViewConfig;

    public AppRuntime App { get; }

    public MainViewModel First { get; }

    public MainViewModel Second { get; }

    // What whoever owns the windows was told: the window that has a project another one was asked for, and the file.
    public List<(ProjectSessionRegistry Window, string File)> Requests { get; } = [];

    // keepShell leaves the project of the shell open, for a test in which the shell is one of the windows.
    public static async Task<TwoMainWindows> OpenAsync(bool keepShell = false)
    {
        if (!keepShell)
            await TestReset.ResetShellAsync();

        return new TwoMainWindows();
    }

    // Opens the project at file in window, which shows it with the editors of its scenes.
    public static async Task<ProjectSession> OpenProjectAsync(MainViewModel window, string file)
    {
        ProjectSession? session = await window.ProjectService.EnsureSessionAsync(file).WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        Assert.That(session, Is.Not.Null);
        Assert.That(window.ProjectService.Sessions.ActiveSession.Value, Is.SameAs(session));
        return session!;
    }

    // Asks window for the project at file, and keeps the window from reading it once it has begun to open it. Disposing
    // this releases what a test that failed on the way has left like that.
    public async Task<HeldOpening> HoldOpeningAsync(MainViewModel window, string file)
    {
        var held = new HeldOpening(window.ProjectService, file);
        _heldOpenings.Add(held);
        await held.Begun.WaitAsync(s_timeout);
        return held;
    }

    // Writes a project with one scene without opening it, in a new folder named after it unless folder says another.
    public static string WriteProject(string name, string? folder = null)
    {
        folder ??= Path.Combine(TestShell.NewWorkspace($"two-windows-{Guid.NewGuid():N}"), name);
        var scene = new Scene(64, 64, name)
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(folder, name, $"{name}.scene")),
            Duration = { Value = MediaTime.FromSeconds(30) },
        };
        var project = new Project
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(folder, $"{name}.bep")),
            Items = { scene },
        };
        CoreSerializer.StoreToUri(scene, scene.Uri);
        CoreSerializer.StoreToUri(project, project.Uri);
        return project.Uri.LocalPath;
    }

    // A second project file beside the one at file, with the same scenes.
    public static string CopyProject(string file, string name)
    {
        string copy = Path.Combine(Path.GetDirectoryName(file)!, $"{name}.bep");
        File.Copy(file, copy);
        return copy;
    }

    public static EditViewModel EditorOf(MainViewModel window) =>
        (EditViewModel)window.EditorService.SelectedTabItem.Value!.Context.Value;

    // Makes an edit in the scene that window shows. It is not saved.
    public static Scene Edit(MainViewModel window, int seconds)
    {
        EditViewModel editor = EditorOf(window);
        editor.Scene.Duration.Value = MediaTime.FromSeconds(seconds);
        editor.HistoryManager.Commit();
        return editor.Scene;
    }

    public static MediaTime ReadDuration(Scene scene) =>
        CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value;

    public static string WriteImage(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, name);
        using var bitmap = new SKBitmap(4, 4);
        bitmap.Erase(SKColors.Coral);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream stream = File.Create(file);
        data.SaveTo(stream);
        return file;
    }

    public static Element AddImage(Scene scene, string file)
    {
        var source = new ImageSource();
        source.ReadFrom(UriHelper.CreateFromPath(file));
        var element = new Element
        {
            Uri = UriHelper.CreateFromPath(
                Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm")
            ),
            Length = { Value = MediaTime.FromSeconds(1) },
        };
        element.AddObject(new SourceImage { Source = { Value = source } });
        scene.Children.Add(element);
        return element;
    }

    private void OnRequestedElsewhere(ProjectSessionRegistry window, string file) => Requests.Add((window, file));

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (HeldOpening held in _heldOpenings)
                held.Release();

            // The second one goes even when the first cannot, as its projects would stay on the ledger for the next test.
            try
            {
                await CloseAsync(First);
            }
            finally
            {
                await CloseAsync(Second);
            }
        }
        finally
        {
            App.LoadedProjects.RequestedElsewhere -= OnRequestedElsewhere;
            TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
            EditViewModel.IsAutoSaveSuppressedForTesting = _oldAutoSaveSuppressed;
            ViewConfig.RecentProjects.Replace(_oldRecentProjects);
            ViewConfig.RecentFiles.Replace(_oldRecentFiles);
            ViewConfig.LastOpenedProjectFile.Value = _oldLastOpened;
            ViewConfig.WindowProjectFiles.Replace(_oldWindowProjects);
            ViewConfig.IsProjectListExpanded.Value = _oldProjectListExpanded;
            HeadlessTestHelpers.Settle();
        }

        static async Task CloseAsync(MainViewModel window)
        {
            // What a test left unsaved must not keep its window open.
            window.EditorService.SelectedTabItem.Value = null;
            foreach (EditorTabItem tab in window.EditorService.TabItems.ToArray())
                await window.EditorService.CloseTabItem(tab, saveChanges: false).AsTask().WaitAsync(s_timeout);
            foreach (EditorTabItem tab in window.EditorService.TakeAllInactiveTabs())
                await tab.DisposeAsync().AsTask().WaitAsync(s_timeout);

            window.Dispose();
            await window.WaitForDisposalAsync().WaitAsync(s_timeout);
        }
    }

    internal sealed class HeldOpening
    {
        private readonly TaskCompletionSource _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HeldOpening(ProjectService projects, string file)
        {
            projects.Opening += opening =>
            {
                if (opening != file)
                    return Task.CompletedTask;

                _begun.TrySetResult();
                return _released.Task;
            };
            Session = projects.EnsureSessionAsync(file);
        }

        public Task Begun => _begun.Task;

        public Task<ProjectSession?> Session { get; }

        public void Release() => _released.TrySetResult();

        // Lets the window go on, and returns what came of it.
        public Task<ProjectSession?> ReleaseAsync()
        {
            Release();
            return Session.WaitAsync(s_timeout);
        }
    }
}
