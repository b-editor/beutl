using System.Collections.ObjectModel;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// The commands of one window, as its menus, its command palette and its tab switcher offer them. They use the project,
// editor and version-control services of the main window that the window belongs to.
internal sealed partial class WindowCommands : IDisposable
{
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly VersionControlCoordinators _versionControl;

    // window is the view model of the window, which a key and the palette both run its commands on. show brings another
    // scene or file on screen, which for a window that keeps to one scene means in another window.
    public WindowCommands(
        ICommandWindow window,
        MainViewModel main,
        IReadOnlyReactiveProperty<EditorTabItem?> shownTab,
        Action<CoreObject> show)
    {
        Main = main;
        ShownTab = shownTab;
        _projectService = main.ProjectService;
        _editorService = main.EditorService;
        _versionControl = main.VersionControl;
        MenuBar = new MenuBarViewModel(_projectService, _editorService, _versionControl, shownTab, show);

        var paletteService = new CommandPaletteService(
            ContextCommandManager,
            new CommandPaletteHandlerProvider(() => window, shownTab),
            () => MenuBar,
            _editorService,
            ExtensionProvider,
            shownTab);
        CommandPalette = new CommandPaletteViewModel(paletteService, _editorService, shownTab);
        TabSwitcher = new TabSwitcherViewModel(_editorService, shownTab, show);

        MenuBar.OpenToolTab.Subscribe(OpenToolTab);
        MenuBar.SwitchEditor.Subscribe(SwitchEditor);
        MenuBar.RenameProject.Subscribe(main.RenameCurrentProjectAsync);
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

    public MenuBarViewModel MenuBar { get; }

    public CommandPaletteViewModel CommandPalette { get; }

    public TabSwitcherViewModel TabSwitcher { get; }

    public ContextCommandManager ContextCommandManager => Main.ContextCommandManager;

    private IServiceProvider AppServices => Main.AppServices;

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
