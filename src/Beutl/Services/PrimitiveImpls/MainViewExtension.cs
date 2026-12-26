using System.Runtime.InteropServices;
using System.Windows.Input;
using Beutl.ViewModels;

namespace Beutl.Services.PrimitiveImpls;

// The commands of a window, which run on its view model: the main window's, and that of any other window with commands of
// its own.
public class MainViewExtension : ViewExtension
{
    public const string ShowCommandPaletteCommandId = "main.showCommandPalette";
    public const string NextTabCommandId = "main.nextTab";
    public const string PreviousTabCommandId = "main.previousTab";
    public const string NextToolTabCommandId = "main.nextToolTab";
    public const string PreviousToolTabCommandId = "main.previousToolTab";
    public const string CreateToolTabCommandId = "main.createToolTab";
    public const string ShowSettingsCommandId = "main.showSettings";
    public const string CloseTabCommandId = "main.closeTab";
    public const string OpenSceneInWindowCommandId = "main.openSceneInWindow";
    public const string NewWindowCommandId = "main.newWindow";
    public const string CloseWindowCommandId = "main.closeWindow";
    public const string ExitCommandId = "main.exit";

    public static readonly MainViewExtension Instance = new();

    public override string Name => "MainView";

    public override string DisplayName => Strings.MainView;

    public override IEnumerable<ContextCommandDefinition> ContextCommands =>
        [
            Navigation(NextTabCommandId, Strings.TabSwitcher_Next, [new("Ctrl+Tab")]),
            Navigation(PreviousTabCommandId, Strings.TabSwitcher_Previous, [new("Ctrl+Shift+Tab")]),
            Navigation(NextToolTabCommandId, Strings.TabSwitcher_NextTool, [new("Alt+F7"), new("Alt+Tab")]),
            Navigation(
                PreviousToolTabCommandId,
                Strings.TabSwitcher_PreviousTool,
                [new("Alt+Shift+F7"), new("Alt+Shift+Tab")]
            ),
            Navigation(
                CreateToolTabCommandId,
                Strings.TabSwitcher_Create,
                [new("Ctrl+T"), new("Cmd+T", OSPlatform.OSX)]
            ),
            Menu(
                "main.createNewProject",
                Strings.CreateNewProject,
                "",
                [new("Ctrl+Shift+N"), new("Cmd+Shift+N", OSPlatform.OSX)],
                menuBar => menuBar.CreateNewProject
            ),
            Menu(
                "main.createNewFile",
                Strings.CreateNewScene,
                "",
                [new("Ctrl+N"), new("Cmd+N", OSPlatform.OSX)],
                menuBar => menuBar.NewScene
            ),
            Menu(
                "main.openProject",
                Strings.OpenProject,
                "",
                [new("Ctrl+Shift+O"), new("Cmd+Shift+O", OSPlatform.OSX)],
                menuBar => menuBar.OpenProject
            ),
            Menu("main.openFile", Strings.OpenFile, "", [new("Ctrl+O"), new("Cmd+O", OSPlatform.OSX)], menuBar =>
                menuBar.OpenFile
            ),
            // No key: Ctrl+N and Ctrl+Shift+N make a scene and a project, and Ctrl+Alt with a letter types a character where
            // AltGr is Ctrl+Alt.
            Menu(NewWindowCommandId, Strings.NewWindow, Strings.NewWindow_Description, [], menuBar =>
                menuBar.NewWindow
            ),
            Menu(
                "main.save",
                Strings.Save,
                Strings.Save_Description,
                [new("Ctrl+S"), new("Cmd+S", OSPlatform.OSX)],
                menuBar => menuBar.Save
            ),
            Menu(
                "main.saveAll",
                Strings.SaveAll,
                Strings.SaveAll_Description,
                [new("Ctrl+Shift+S"), new("Cmd+Shift+S", OSPlatform.OSX)],
                menuBar => menuBar.SaveAll
            ),
            Palette(
                "main.openRecentProject",
                Strings.OpenRecentProject,
                commands => commands.MenuBar.RecentProjectItems.Count > 0,
                (commands, interaction) => commands.OpenRecentProjectAsync(interaction)
            ),
            Palette(
                "main.openRecentFile",
                Strings.OpenRecentFile,
                commands => commands.MenuBar.RecentFileItems.Count > 0,
                (commands, interaction) => commands.OpenRecentFileAsync(interaction)
            ),
            Palette(
                "main.changeTheme",
                Strings.ChangeTheme,
                _ => ThemeRegistry.Enumerate().Count > 1,
                (commands, interaction) => commands.ChangeThemeAsync(interaction)
            ),
            Menu("main.enableVersionControl", Strings.VersionControl_Enable, "", [], menuBar =>
                menuBar.EnableVersionControl
            ),
            new ContextCommandDefinition<ICommandWindow>("main.commitVersion", Strings.VersionControl_Commit, "", [])
            {
                CanExecuteOn = (window, _) => ((ICommand)window.Commands.MenuBar.CommitVersion).CanExecute(null),
                // The palette asks for the message; otherwise the menu's flyout does.
                ExecuteOnAsync = (window, execution) =>
                    execution.Interaction is { } interaction
                        ? window.Commands.CommitVersionAsync(interaction)
                        : MenuBarViewModel.ExecuteCommandAsync(window.Commands.MenuBar.CommitVersion),
            },
            Menu(CloseTabCommandId, Strings.CloseTab, "", [new("Ctrl+W"), new("Cmd+W", OSPlatform.OSX)], menuBar =>
                menuBar.CloseTab
            ),
            Menu(
                "main.closeProject",
                Strings.CloseProject,
                Strings.CloseProject_Description,
                [new("Ctrl+Shift+F4"), new("Cmd+Shift+W", OSPlatform.OSX)],
                menuBar => menuBar.CloseProject
            ),
            Menu("main.renameProject", Strings.RenameProject, "", [], menuBar => menuBar.RenameProject),
            Menu("main.renameScene", Strings.RenameScene, "", [], menuBar => menuBar.RenameScene),
            Menu(
                OpenSceneInWindowCommandId,
                Strings.OpenInOwnWindow,
                Strings.OpenInOwnWindow_Description,
                [],
                menuBar => menuBar.OpenSceneInWindow
            ),
            Menu(
                "main.undo",
                Strings.Undo,
                Strings.Undo_Description,
                [new("Ctrl+Z"), new("Cmd+Z", OSPlatform.OSX)],
                menuBar => menuBar.Undo
            ),
            // Windows and Linux take Ctrl+Shift+Z as well as Ctrl+Y, as the graph editor does.
            Menu(
                "main.redo",
                Strings.Redo,
                Strings.Redo_Description,
                [new("Ctrl+Y"), new("Ctrl+Shift+Z"), new("Cmd+Shift+Z", OSPlatform.OSX)],
                menuBar => menuBar.Redo
            ),
            Menu(
                ShowSettingsCommandId,
                Strings.Settings,
                "",
                [new("Ctrl+OemComma"), new("Cmd+OemComma", OSPlatform.OSX)],
                menuBar => menuBar.ShowSettings
            ),
            Menu("main.showTutorials", Strings.Tutorials, "", [new("Cmd+Shift+OemQuestion", OSPlatform.OSX)], menuBar =>
                menuBar.ShowTutorials
            ),
            // Only macOS gives these window commands default shortcuts.
            Menu("main.minimizeWindow", Strings.MinimizeWindow, "", [new("Cmd+M", OSPlatform.OSX)], menuBar =>
                menuBar.MinimizeWindow
            ),
            Menu("main.toggleFullScreen", Strings.ToggleFullScreen, "", [new("Cmd+Ctrl+F", OSPlatform.OSX)], menuBar =>
                menuBar.ToggleFullScreen
            ),
            // Alt+F4 closes the window it is pressed in, as it does in other apps, and the last one quits. On macOS Cmd+W closes
            // a tab and Cmd+Shift+W the project, so the menu has the command without a key. It comes before Exit: a key map
            // that has kept Alt+F4 for Exit as well, saved with a second key, closes the window with it.
            Menu(
                CloseWindowCommandId,
                Strings.CloseWindow,
                Strings.CloseWindow_Description,
                [new("Alt+F4", OSPlatform.Windows), new("Alt+F4", OSPlatform.Linux)],
                menuBar => menuBar.CloseWindow
            ),
            // Quits with every window.
            Menu(ExitCommandId, Strings.Exit, Strings.Exit_Description, [new("Cmd+Q", OSPlatform.OSX)], menuBar =>
                menuBar.Exit
            ),
            new ContextCommandDefinition<ICommandWindow>(
                ShowCommandPaletteCommandId,
                Strings.ShowCommandPalette,
                Strings.ShowCommandPalette_Description,
                [new("Ctrl+Shift+P"), new("Cmd+Shift+P", OSPlatform.OSX)]
            )
            {
                ExecuteOnAsync = (window, _) =>
                {
                    window.Commands.TabSwitcher.Close();
                    window.Commands.CommandPalette.Toggle();
                    return Task.CompletedTask;
                },
            },
        ];

    // A tab switcher gesture is not taken from a text box or while the palette is open.
    private static ContextCommandDefinition<ICommandWindow> Navigation(
        string id,
        string displayName,
        ContextCommandKeyGesture[] keyGestures
    ) =>
        new(id, displayName, "", keyGestures)
        {
            CanExecuteOn = (window, execution) =>
                window.Commands.TabSwitcher.CanOpen
                && !TabSwitcherViewModel.IsTextInputGesture(execution.KeyEventArgs)
                && (execution.KeyEventArgs is null || !window.Commands.CommandPalette.IsOpen.Value),
            ExecuteOnAsync = (window, execution) =>
            {
                bool opened = window.Commands.TabSwitcher.ExecuteCommand(execution);
                if (execution.KeyEventArgs is { } args)
                    args.Handled = opened;
                return Task.CompletedTask;
            },
        };

    private static ContextCommandDefinition<ICommandWindow> Menu(
        string id,
        string displayName,
        string description,
        ContextCommandKeyGesture[] keyGestures,
        Func<MenuBarViewModel, ICommand> command
    ) =>
        new(id, displayName, description, keyGestures)
        {
            CanExecuteOn = (window, _) => command(window.Commands.MenuBar).CanExecute(null),
            ExecuteOnAsync = (window, _) => MenuBarViewModel.ExecuteCommandAsync(command(window.Commands.MenuBar)),
        };

    // Palette-only: it asks for its argument, so it has no default gesture.
    private static ContextCommandDefinition<ICommandWindow> Palette(
        string id,
        string displayName,
        Func<WindowCommands, bool> canExecute,
        Func<WindowCommands, IContextCommandInteraction, Task> execute
    ) =>
        new(id, displayName, "", [])
        {
            IsPaletteOnly = true,
            CanExecuteOn = (window, _) => canExecute(window.Commands),
            ExecuteOnAsync = (window, execution) =>
                execution.Interaction is { } interaction ? execute(window.Commands, interaction) : Task.CompletedTask,
        };
}
