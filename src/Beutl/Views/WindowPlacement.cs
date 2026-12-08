using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Beutl.Configuration;

namespace Beutl.Views;

// Restores, fits and saves the bounds of a main window through ViewConfig, and places one beside another.
internal static class WindowPlacement
{
    // Of both kinds of main windows, in device-independent units.
    public const double TitleBarHeight = 40;

    // A saved size below this, in device-independent units, was saved in a broken state: a zero width
    // makes a window that no one can see, wherever it is placed.
    private const int MinimumRestoredWidth = 320;
    private const int MinimumRestoredHeight = 200;

    public static void Restore(Window window, ViewConfig viewConfig)
    {
        (int X, int Y)? pos = viewConfig.WindowPosition.Value;
        (int Width, int Height)? size = viewConfig.WindowSize.Value;

        if (viewConfig.IsWindowMaximized.Value == true)
        {
            window.WindowState = WindowState.Maximized;
        }
        // The position was saved together with an unusable size, so neither is kept and the window
        // is placed as on a first launch.
        else if (pos.HasValue && size is { Width: >= MinimumRestoredWidth, Height: >= MinimumRestoredHeight })
        {
            // The size is saved in device-independent units.
            var rect = new PixelRect(pos.Value.X, pos.Value.Y, size.Value.Width, size.Value.Height);
            SetBounds(window, rect, scaling: 1);
        }
    }

    // Places a window that has not been shown yet beside opener, from which it opens: as large, and lower and further to the
    // right by a title bar, so that the one of opener stays in view. Nothing is beside a maximized or full-screen window, and
    // the new one is maximized on the same screen. One that is minimized has no bounds to go by, and window keeps its own.
    public static void PlaceBeside(Window window, Window opener)
    {
        if (opener.WindowState == WindowState.Minimized
            || (opener.Screens.ScreenFromWindow(opener) ?? opener.Screens.Primary) is not { } screen)
        {
            return;
        }

        // The new window is on the screen of opener, and so has its scaling.
        double scaling = opener.DesktopScaling;
        PixelRect area = screen.WorkingArea;
        if (opener.WindowState == WindowState.Normal)
        {
            window.WindowState = WindowState.Normal;
            SetBounds(window, GetRectBeside(
                new PixelRect(opener.Position, PixelSize.FromSize(opener.ClientSize, scaling)), area, scaling), scaling);
        }
        else
        {
            // A window is maximized on the screen that has most of the bounds it goes back to.
            SetBounds(window, area.CenterRect(new PixelRect(0, 0, area.Width * 3 / 4, area.Height * 3 / 4)), scaling);
            window.WindowState = WindowState.Maximized;
        }
    }

    // In screen pixels. Beside opener, or from the top left of the area when that would leave it.
    internal static PixelRect GetRectBeside(PixelRect opener, PixelRect workingArea, double scaling)
    {
        int offset = (int)Math.Ceiling(TitleBarHeight * scaling);
        var rect = new PixelRect(
            opener.X + offset,
            opener.Y + offset,
            Math.Min(opener.Width, workingArea.Width),
            Math.Min(opener.Height, workingArea.Height));
        return workingArea.Contains(rect) ? rect : new PixelRect(workingArea.Position, rect.Size);
    }

    public static void FitToWorkingArea(Window window)
    {
        if (window.WindowState == WindowState.Maximized)
            return;

        // A window that no screen shows, because a display was unplugged or rearranged after the
        // position was saved, is brought onto the primary screen.
        Screen? screen = window.Screens.ScreenFromWindow(window);
        bool offScreen = screen == null;
        screen ??= window.Screens.Primary ?? window.Screens.All.FirstOrDefault();
        if (screen == null)
            return;

        // Moved there before it is measured, so it already has that screen's scaling.
        if (offScreen)
            window.Position = screen.WorkingArea.Position;

        // The position and the working area are in screen pixels, the size in device-independent units.
        double scaling = window.DesktopScaling;
        PixelRect area = screen.WorkingArea;
        var rect = new PixelRect(window.Position, PixelSize.FromSize(window.ClientSize, scaling));
        if (!offScreen && area.Contains(rect))
            return;

        rect = rect.WithWidth(Math.Min(area.Width, rect.Width)).WithHeight(Math.Min(area.Height, rect.Height));
        SetBounds(window, area.CenterRect(rect), scaling);
    }

    public static void Save(Window window, ViewConfig viewConfig)
    {
        viewConfig.WindowSize.Value = ((int)window.ClientSize.Width, (int)window.ClientSize.Height);
        viewConfig.WindowPosition.Value = (window.Position.X, window.Position.Y);
        viewConfig.IsWindowMaximized.Value = window.WindowState == WindowState.Maximized;
    }

    private static void SetBounds(Window window, PixelRect rect, double scaling)
    {
        window.Position = rect.Position;
        window.Width = rect.Width / scaling;
        window.Height = rect.Height / scaling;
    }
}
