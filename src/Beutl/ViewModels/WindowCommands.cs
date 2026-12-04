using System.Collections.ObjectModel;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Services;

namespace Beutl.ViewModels;

// The commands of one window, as its menus, its command palette and its tab switcher offer them. They use the project,
// editor and version-control services of the main window that the window belongs to.
internal sealed partial class WindowCommands : IDisposable
{
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly VersionControlCoordinators _versionControl;

    public WindowCommands(MainViewModel main)
    {
        Main = main;
        _projectService = main.ProjectService;
        _editorService = main.EditorService;
        _versionControl = main.VersionControl;
        MenuBar = new MenuBarViewModel(_projectService, _editorService, _versionControl);

        var paletteService = new CommandPaletteService(
            ContextCommandManager,
            new CommandPaletteHandlerProvider(() => main, _editorService),
            () => MenuBar,
            _editorService,
            ExtensionProvider);
        CommandPalette = new CommandPaletteViewModel(paletteService, _editorService);
        TabSwitcher = new TabSwitcherViewModel(_editorService);

        MenuBar.OpenToolTab.Subscribe(OpenToolTab);
        MenuBar.SwitchEditor.Subscribe(SwitchEditor);
        MenuBar.RenameProject.Subscribe(main.RenameCurrentProjectAsync);
        MenuBar.RenameScene.Subscribe(main.RenameSceneTabAsync);
        MenuItems = CreateMenuItems();
    }

    // The main window that the window belongs to, which is the window itself for the main window's own commands.
    public MainViewModel Main { get; }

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
    public void DisposeMenus() => _menuSubscriptions.Dispose();
}
