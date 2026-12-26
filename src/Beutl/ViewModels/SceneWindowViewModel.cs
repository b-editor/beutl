using Beutl.Services;
using Beutl.Views;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

// The window that shows a scene of its own beside the main window that has its project (#5306). Its commands act on that scene,
// with the services of the main window, and what it picks of another scene shows in the window that has that one.
internal sealed class SceneWindowViewModel : ICommandWindow, IDisposable
{
    private readonly CompositeDisposable _disposables = [];

    public SceneWindowViewModel(MainViewModel main, SceneInItsOwnWindow scene)
    {
        Main = main;
        Scene = scene;
        Commands = new WindowCommands(this, main, scene.Tab, ShowElsewhere, scene);
        // Only while the scene is on the screen or hidden with its project. A window that waits for a new editor, or one that
        // is about to give its scene back, has let go of the old one.
        Editor = scene.Tab
            .CombineLatest(scene.State, static (tab, state) => state is SceneInItsOwnWindowState.Shown or SceneInItsOwnWindowState.Hidden
                ? tab
                : null)
            .Select(static tab => tab?.Context.Select(static context => (IEditorContext?)context)
                                  ?? Observable.Return<IEditorContext?>(null))
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        ExportPanel = Editor
            .Select(static editor => (editor as EditViewModel)?.ExportPanel)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        SceneName = scene.Tab
            .Select(static tab => tab?.FileName.Select(static name => (string?)name)
                                  ?? Observable.Return<string?>(null))
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        // The name it had stays while it waits for its editor.
        Title = SceneName
            .CombineLatest(main.NameOfOpenProject, static (sceneName, project) => (sceneName, project))
            .Scan("Beutl", static (previous, names) => names.sceneName is { } name
                ? names.project is { } project ? $"{name} - {project} - Beutl" : $"{name} - Beutl"
                : previous)
            .ToReadOnlyReactivePropertySlim("Beutl")
            .AddTo(_disposables);
    }

    public MainViewModel Main { get; }

    public SceneInItsOwnWindow Scene { get; }

    public WindowCommands Commands { get; }

    // The editor that the window shows, or null.
    public IReadOnlyReactiveProperty<IEditorContext?> Editor { get; }

    // What the export button opens, or null without an editor.
    public IReadOnlyReactiveProperty<Export.ExportPanelViewModel?> ExportPanel { get; }

    public IReadOnlyReactiveProperty<string?> SceneName { get; }

    public IReadOnlyReactiveProperty<string> Title { get; }

    public ReadOnlyReactivePropertySlim<string?> ProjectName => Main.NameOfOpenProject;

    // What covers the editor area while project work runs, as in the main window.
    public EditorHostViewModel EditorHost => Main.EditorHost;

    public IReadOnlyList<MainMenuItem> MenuItems => Commands.MenuItems;

    public CommandPaletteViewModel CommandPalette => Commands.CommandPalette;

    public TabSwitcherViewModel TabSwitcher => Commands.TabSwitcher;

    // Another scene, or another file, shows in the window that has it: one of its own, or the main window, which comes to the
    // front for it.
    private void ShowElsewhere(CoreObject obj)
    {
        EditorService editors = Main.EditorService;
        editors.ShowTabItem(obj);
        if (editors.TryGetTabItem(obj, out EditorTabItem? tab) && !editors.IsDetached(tab) && editors.Window is { } window)
            MainWindows.BringToFront(window);
    }

    public void Dispose()
    {
        Commands.Dispose();
        _disposables.Dispose();
    }
}
