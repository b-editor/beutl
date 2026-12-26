using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Helpers;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.Views.Dock;

// The window a tool floats into. In the main window, a key that a tool leaves reaches the editor's commands and then
// MainView's, and this window hands such a key to the same commands. On macOS it also shows the main window's menu bar,
// which AppKit otherwise replaces with the application menu alone while this window has the keyboard. The main window is the
// one that shows the editor, also while the user is in another one: the window of its scene, while it has one, which then
// owns this one too.
//
// It has no title bar of its own: the tabs are where that would be, with the buttons of the window beside them, and the free
// part between them moves the window (see ToolTabHeaderPanel).
internal sealed class FloatingToolWindow : HostWindow
{
    private readonly EditViewModel _editor;
    private readonly CompositeDisposable _menuSubscriptions = [];
    private IDisposable? _selectionSubscription;
    private IDisposable? _hostSubscription;
    private Window? _menuHost;
    private Window? _ownerBeforeHide;
    private bool _hasPlace;

    public FloatingToolWindow(EditViewModel editor)
    {
        _editor = editor;
        HostServices.SetFrom(this, editor);
        // After this window's own handlers, so that Tab keeps moving the focus within it and the key that closes a
        // secondary window keeps closing its tab.
        AddHandler(KeyDownEvent, OnKeyDownLeftByTools);
    }

    private Window? MainWindow => IEditorWindowHost.Find(_editor);

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_hasPlace)
        {
            // It is as large as the tool was in the dock and opens at the pointer, so it can reach over an edge of the screen,
            // with its buttons.
            _hasPlace = true;
            WindowPlacement.MoveIntoWorkingArea(this);
        }

        _selectionSubscription ??= _editor.EditorService.IsSelectedEditor(_editor).Subscribe(UpdateSceneVisibility);
        _hostSubscription ??= _editor.EditorService.DetachedScenesChanged.Subscribe(_ => FollowEditorWindow());
        if (NativeMenu.GetMenu(this) is null)
            BuildNativeMenu();
        // Dock takes the owner from the first dock control of the editor, which can be one that the scene left behind when it
        // went to a window of its own. It belongs to the window that shows the scene, once it has opened.
        if (Owner is null)
            Dispatcher.UIThread.Post(FollowEditorWindow);
    }

    private void BuildNativeMenu()
    {
        _menuSubscriptions.Clear();
        _menuHost = MainWindow;
        if (OperatingSystem.IsMacOS() && MainWindow?.DataContext is ICommandWindow main)
        {
            // Built for this window, so that the Edit entries act on the control with its focus.
            var menu = new NativeMenu();
            MainMenuBuilder.AddMenus(menu, main.Commands.MenuItems, this, _menuSubscriptions);
            NativeMenu.SetMenu(this, menu);
        }
    }

    // The scene went to a window of its own, or came back. This window goes with it, and shows the menus of that window. One
    // that another floating tool window owns, as Dock makes the windows floated after the first one, goes with that one.
    private void FollowEditorWindow()
    {
        if (!IsVisible || MainWindow is not { } host)
            return;

        if (!ReferenceEquals(Owner, host) && Owner is not FloatingToolWindow)
        {
            // Hiding a window hides those it owns and lets them go, so they are shown again with it.
            FloatingToolWindow[] owned =
            [
                .. OwnedWindows.OfType<FloatingToolWindow>().Where(static window => window.IsVisible),
            ];
            MainWindows.ShowWithoutActivating(this, () =>
            {
                Hide();
                Show(host);
            });
            foreach (FloatingToolWindow window in owned)
            {
                if (!window.IsVisible)
                    MainWindows.ShowWithoutActivating(window, () => window.Show(this));
            }
        }

        if (!ReferenceEquals(_menuHost, host))
            BuildNativeMenu();
    }

    // Whether the pane is the one that reaches into the top right corner of its window, where the buttons of the window are.
    internal static bool IsAtTopRight(IDockable pane)
    {
        for (IDockable node = pane; node.Owner is IDock owner; node = owner)
        {
            if (owner is not IProportionalDock { VisibleDockables: { } panes } split)
                continue;

            IEnumerable<IDockable> shown = panes.Where(static other =>
                other is not IProportionalDockSplitter and not { IsEmpty: true }
            );
            IDockable? corner =
                split.Orientation == Orientation.Horizontal ? shown.LastOrDefault() : shown.FirstOrDefault();
            if (!ReferenceEquals(corner, node))
                return false;
        }

        return true;
    }

    // Moves the window as the title bar of any other one does. Dock's own title bar also docks the tools where the window is let
    // go, so that it could not be left over the main window. A tab is what goes back to the dock.
    internal void OnTitleBarPressed(PointerPressedEventArgs e)
    {
        if (e.ClickCount == 2)
            WindowCommandHandlers.ToggleZoom(this);
        else if (e.Pointer.IsPrimary)
            BeginMoveDrag(e);
    }

    // As a tab is dropped that has the window to itself, with its corner at the place on the screen. The frame around it, which the
    // position is of, can be wider than what is seen of it.
    internal void MoveTo(PixelPoint place)
    {
        WindowState = WindowState.Normal;
        Position = place - (this.PointToScreen(default) - Position);
        WindowPlacement.MoveIntoWorkingArea(this);
    }

    // Puts the tools back into the dock. The window goes with the last one.
    internal void DockBack()
    {
        if (Window is not { Layout: { } layout, Factory: BeutlDockFactory factory } window)
            return;

        IDockable? front = layout.FocusedDockable;
        IDockable[] tabs = BeutlDockFactory.TabsOf(window);
        foreach (IDockable tab in tabs)
            factory.DockBack(tab);

        if (front is not null && tabs.Contains(front))
            factory.SetActiveDockable(front);
    }

    // Closes the tools. One that cannot be closed, such as the preview, goes back into the dock.
    internal void CloseTabs()
    {
        if (Window is not { Factory: BeutlDockFactory factory } window)
            return;

        foreach (IDockable tab in BeutlDockFactory.TabsOf(window))
        {
            if (tab.CanClose)
                factory.CloseDockable(tab);
            else
                factory.DockBack(tab);
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Closed by the user, by a key or from the taskbar. When the editor or the main window goes, the layout keeps the window.
        if (
            IsTracked
            && e.CloseReason == WindowCloseReason.WindowClosing
            && Window is { } window
            && BeutlDockFactory.TabsOf(window).Any(static tab => !tab.CanClose)
        )
        {
            // It would take the tool with it.
            e.Cancel = true;
            Dispatcher.UIThread.Post(CloseTabs);
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _selectionSubscription?.Dispose();
        _selectionSubscription = null;
        _hostSubscription?.Dispose();
        _hostSubscription = null;
        _ownerBeforeHide = null;
        _menuHost = null;
        // The menus follow lists that outlive the window.
        _menuSubscriptions.Dispose();
        base.OnClosed(e);
    }

    private void UpdateSceneVisibility(bool selected)
    {
        if (!selected)
        {
            _ownerBeforeHide = Owner as Window;
            Hide();
        }
        else if (!IsVisible)
        {
            // Keep the focus in the main window during keyboard tab switching. Avalonia clears Owner
            // on Hide; use the saved owner while the main DockControl is detached for the scene switch, unless the scene
            // has gone to another window meanwhile.
            MainWindows.ShowWithoutActivating(this, () =>
            {
                if (MainWindow is { IsVisible: true } host && !ReferenceEquals(host, _ownerBeforeHide))
                    Show(host);
                else if (_ownerBeforeHide is { } owner)
                    Show(owner);
                else
                    Show();
            });
        }
    }

    private void OnKeyDownLeftByTools(object? sender, KeyEventArgs e)
    {
        // A dialog keeps its keys, as in the main window, whose overlays lie outside MainView.
        if ((e.Source as Visual)?.FindAncestorOfType<OverlayLayer>() is not null)
            return;

        if (_editor.IsEnabled.Value)
            _editor.Player.HandleEffectComparisonEscape(e);

        if (e.Handled || AppHelper.GetContextCommandManager?.Invoke() is not { } commands)
            return;

        // The main window's editor view takes no keys while the editor is suspended.
        if (_editor.IsEnabled.Value)
            commands.HandleKeyDown(_editor.Extension, _editor, e);

        if (
            e.Handled
            || MainWindow is not { DataContext: ICommandWindow main } mainWindow
            || IsCloseWindowKey(commands, e)
        )
        {
            return;
        }

        bool wasOpen = IsOverlayOpen(main);
        commands.HandleKeyDown(MainViewExtension.Instance, main, e);
        // The tab switcher and the command palette open in the main window and take its keys, such as the release of
        // the modifier that ends the switcher.
        if (!wasOpen && IsOverlayOpen(main))
            mainWindow.Activate();
    }

    // Close Window closes the window it is used in. Its key, Alt+F4 on Windows and Linux, is left to the system here, which
    // closes this window and not the main one.
    private static bool IsCloseWindowKey(ContextCommandManager commands, KeyEventArgs e) =>
        commands
            .GetDefinitions<MainViewExtension>()
            .FirstOrDefault(entry => entry.Definition.Id == MainViewExtension.CloseWindowCommandId)
            is { } close
        && ContextCommandManager.Matches(close, e);

    private static bool IsOverlayOpen(ICommandWindow main) =>
        main.Commands.TabSwitcher.IsOpen.Value || main.Commands.CommandPalette.IsOpen.Value;
}
