using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using FluentAvalonia.UI.Windowing;

namespace Beutl.Views;

// The title bar that the content of a window draws, as MainView and SceneWindowView do, with the bell of its notifications.
internal static class WindowTitleBarLayout
{
    // On macOS the native menu bar has the menus and the traffic lights the left end; keepsPointer exempts a press from dragging.
    public static void UseMacOSLayout(
        Visual view,
        Grid titlebar,
        Control windowIcon,
        Control menuBar,
        Control notificationPanel,
        Func<PointerPressedEventArgs, bool>? keepsPointer = null
    )
    {
        windowIcon.IsVisible = false;
        menuBar.IsVisible = false;
        titlebar.Height = WindowPlacement.TitleBarHeight;
        notificationPanel.Margin = new(0, WindowPlacement.TitleBarHeight + 8, 8, 0);
        // Clear of the traffic lights, held by the icon's empty column so whatever comes first keeps clear.
        titlebar.ColumnDefinitions[0].MinWidth = 80;
        titlebar.PointerPressed += (_, e) =>
        {
            if (keepsPointer?.Invoke(e) == true)
                return;

            if (TopLevel.GetTopLevel(view) is Window { WindowState: not WindowState.FullScreen } window)
            {
                if (e.ClickCount == 2)
                    WindowCommandHandlers.ToggleZoom(view);
                else
                    window.BeginMoveDrag(e);
            }
        };
    }

    // Elsewhere the title bar is part of the content, beside the caption buttons that Avalonia draws.
    public static void ExtendIntoTitleBar(FAAppWindow window, Control titlebar, Control notificationPanel)
    {
        FAAppWindowTitleBar titleBar = window.TitleBar;
        titleBar.ExtendsContentIntoTitleBar = true;
        // Avalonia 12 draws three 46 DIP caption buttons; reserve their width plus spacing.
        titlebar.Margin = new Thickness(0, 0, OperatingSystem.IsWindows() ? 140 : 0, 0);
        WindowDecorationProperties.SetElementRole(titlebar, WindowDecorationsElementRole.TitleBar);
        notificationPanel.Margin = new(0, titleBar.Height + 8, 8, 0);
    }

    // With no notification there is nothing to show, so the bell opens no flyout.
    public static void KeepEmptyFlyoutClosed(Panel hiddenNotifications, EventArgs e)
    {
        if (hiddenNotifications.Children.Count == 0 && e is System.ComponentModel.CancelEventArgs cancel)
            cancel.Cancel = true;
    }
}
