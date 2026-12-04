using Beutl.Services;

namespace Beutl.ViewModels;

// The commands of the main window, and the parts of them that its views, its title bar and its sidebar use.
public sealed partial class MainViewModel : IContextCommandStateNotifier
{
    internal WindowCommands Commands { get; }

    public MenuBarViewModel MenuBar => Commands.MenuBar;

    public IReadOnlyList<MainMenuItem> MenuItems => Commands.MenuItems;

    public CommandPaletteViewModel CommandPalette => Commands.CommandPalette;

    public TabSwitcherViewModel TabSwitcher => Commands.TabSwitcher;

    internal EditViewModel? EnabledSceneEditor => Commands.EnabledSceneEditor;

    IObservable<Unit> IContextCommandStateNotifier.CanExecuteChanged => Commands.EditorAvailabilityChanges;

    internal void CloseTab(Action closeWindow) => Commands.CloseTab(closeWindow);

    internal Task SwitchEditorAsync(EditorTabItem selectedTab, EditorExtension editorExtension)
        => Commands.SwitchEditorAsync(selectedTab, editorExtension);
}
