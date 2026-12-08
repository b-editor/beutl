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
using Dock.Avalonia.Controls;

namespace Beutl.Views.Dock;

// The window a tool floats into. In the main window, a key that a tool leaves reaches the editor's commands and then
// MainView's, and this window hands such a key to the same commands. On macOS it also shows the main window's menu bar,
// which AppKit otherwise replaces with the application menu alone while this window has the keyboard. The main window is the
// one that shows the editor, also while the user is in another one: the window of its scene, while it has one, which then
// owns this one too.
internal sealed class FloatingToolWindow : HostWindow
{
    private readonly EditViewModel _editor;
    private readonly CompositeDisposable _menuSubscriptions = [];
    private IDisposable? _selectionSubscription;
    private IDisposable? _hostSubscription;
    private Window? _menuHost;
    private Window? _ownerBeforeHide;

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
        _selectionSubscription ??= _editor.EditorService.IsSelectedEditor(_editor)
            .Subscribe(UpdateSceneVisibility);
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
            FloatingToolWindow[] owned = [.. OwnedWindows.OfType<FloatingToolWindow>().Where(static window => window.IsVisible)];
            ShowWithoutActivating(() =>
            {
                Hide();
                Show(host);
            });
            foreach (FloatingToolWindow window in owned)
            {
                if (!window.IsVisible)
                    window.ShowWithoutActivating(() => window.Show(this));
            }
        }

        if (!ReferenceEquals(_menuHost, host))
            BuildNativeMenu();
    }

    // Shows the window without taking the keyboard from the one the user is in.
    private void ShowWithoutActivating(Action show)
    {
        bool showActivated = ShowActivated;
        SetCurrentValue(ShowActivatedProperty, false);
        try
        {
            show();
        }
        finally
        {
            SetCurrentValue(ShowActivatedProperty, showActivated);
        }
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
            bool showActivated = ShowActivated;
            SetCurrentValue(ShowActivatedProperty, false);
            try
            {
                if (MainWindow is { IsVisible: true } host && !ReferenceEquals(host, _ownerBeforeHide))
                    Show(host);
                else if (_ownerBeforeHide is { } owner)
                    Show(owner);
                else
                    Show();
            }
            finally
            {
                SetCurrentValue(ShowActivatedProperty, showActivated);
            }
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

        if (e.Handled
            || MainWindow is not { DataContext: ICommandWindow main } mainWindow
            || IsCloseWindowKey(commands, e))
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
    private static bool IsCloseWindowKey(ContextCommandManager commands, KeyEventArgs e)
        => commands.GetDefinitions<MainViewExtension>()
                .FirstOrDefault(entry => entry.Definition.Id == MainViewExtension.CloseWindowCommandId) is { } close
            && ContextCommandManager.Matches(close, e);

    private static bool IsOverlayOpen(ICommandWindow main)
        => main.Commands.TabSwitcher.IsOpen.Value || main.Commands.CommandPalette.IsOpen.Value;
}
