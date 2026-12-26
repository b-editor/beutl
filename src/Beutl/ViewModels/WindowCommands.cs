using System.Collections.ObjectModel;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// The commands of one window, as its menus, its command palette and its tab switcher offer them. They use the project,
// editor and version-control services of the main window that the window belongs to.
internal sealed partial class WindowCommands : IDisposable
{
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly VersionControlCoordinators _versionControl;
    private readonly INotificationService? _sceneNotifications;

    // window is the view model of the window, which a key and the palette both run its commands on. show brings another
    // scene or file on screen, which for a window that keeps to one scene means in another window. scene is that one scene,
    // for the window of a scene of its own.
    public WindowCommands(
        ICommandWindow window,
        MainViewModel main,
        IReadOnlyReactiveProperty<EditorTabItem?> shownTab,
        Action<CoreObject> show,
        SceneInItsOwnWindow? scene = null
    )
    {
        Main = main;
        ShownTab = shownTab;
        Scene = scene;
        _projectService = main.ProjectService;
        _editorService = main.EditorService;
        _versionControl = main.VersionControl;
        // The messages of the window of a scene show in it while it is on the screen, and in the main window otherwise.
        if (scene is not null)
            _sceneNotifications = new WindowNotificationService(
                () => scene.Window,
                Services.GetRequiredService<INotificationService>()
            );

        // A save in the window of a scene waits for the turn of the scene's project, which the main window can leave meanwhile.
        MenuBar = new MenuBarViewModel(
            _projectService,
            _editorService,
            _versionControl,
            shownTab,
            show,
            scene is null
                ? null
                : token => _editorService.WorkspaceForFile(scene.ProjectFile).BeginProjectFileWriteAsync(token),
            _sceneNotifications
        );

        var paletteService = new CommandPaletteService(
            ContextCommandManager,
            new CommandPaletteHandlerProvider(() => window, shownTab),
            () => MenuBar,
            _editorService,
            ExtensionProvider,
            shownTab
        );
        CommandPalette = new CommandPaletteViewModel(paletteService, _editorService, shownTab);
        TabSwitcher = new TabSwitcherViewModel(_editorService, shownTab, show);

        MenuBar.OpenToolTab.Subscribe(OpenToolTab);
        MenuBar.SwitchEditor.Subscribe(SwitchEditor);
        MenuBar.RenameProject.Subscribe(() => main.RenameCurrentProjectAsync(DialogHost));
        // The menu and the palette name no tab, and mean the one that the window shows.
        MenuBar.RenameScene.Subscribe(item => main.RenameSceneTabAsync(item ?? shownTab.Value));
        MenuItems = CreateMenuItems();
    }

    // The main window that the window belongs to, which is the window itself for the main window's own commands.
    public MainViewModel Main { get; }

    // The tab that the window shows, which is EditorService.SelectedTabItem for the main window. A version-control operation
    // or a rename replaces the tab and its editor, and between the two there is none. What acts for the window therefore
    // reads it when it is used, and keeps neither of them.
    public IReadOnlyReactiveProperty<EditorTabItem?> ShownTab { get; }

    // The scene of a window that keeps to one, which it shows instead of the main window.
    public SceneInItsOwnWindow? Scene { get; }

    public bool KeepsToOneScene => Scene is not null;

    // Where what the window asks shows: the window that shows its editor.
    private IEditorWindowHost DialogHost => ShownTab.Value?.Context.Value as IEditorWindowHost ?? _editorService;

    public MenuBarViewModel MenuBar { get; }

    public CommandPaletteViewModel CommandPalette { get; }

    public TabSwitcherViewModel TabSwitcher { get; }

    public ContextCommandManager ContextCommandManager => Main.ContextCommandManager;

    private IServiceProvider Services => Main.Services;

    // Where the messages of the window show.
    internal INotificationService Notifications =>
        _sceneNotifications ?? Services.GetRequiredService<INotificationService>();

    private GlobalConfiguration Configuration => Main.Configuration;

    private ExtensionProvider ExtensionProvider => Main.ExtensionProvider;

    private ReadOnlyObservableCollection<ToolTabExtension> ToolTabExtensions => Main.ToolTabExtensions;

    private ReadOnlyObservableCollection<EditorExtension> EditorExtensions => Main.EditorExtensions;

    private ReadOnlyObservableCollection<ToolWindowExtension> ToolWindowExtensions => Main.ToolWindowExtensions;

    private bool IsDebuggerAttached => Main.IsDebuggerAttached;

    public void Dispose()
    {
        DisposeMenus();
        CommandPalette.Dispose();
        TabSwitcher.Dispose();
    }

    // The main window disposes the parts one by one, between the other steps of its shutdown.
    public void DisposeMenus()
    {
        _menuSubscriptions.Dispose();
        MenuBar.Dispose();
    }
}
