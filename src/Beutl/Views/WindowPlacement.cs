using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Beutl.Configuration;
using Beutl.Services;

namespace Beutl.Views;

// Restores, fits and saves the bounds of a main window through ViewConfig, places one beside another, and puts the window of a
// scene back where its project's view state says it was.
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
    // Where one of others already is, it goes a step further, so that two windows opened from the same one do not cover
    // each other.
    public static void PlaceBeside(Window window, Window opener, IEnumerable<Window>? others = null)
    {
        if (
            opener.WindowState == WindowState.Minimized
            || (opener.Screens.ScreenFromWindow(opener) ?? opener.Screens.Primary) is not { } screen
        )
        {
            return;
        }

        // The new window is on the screen of opener, and so has its scaling.
        double scaling = opener.DesktopScaling;
        PixelRect area = screen.WorkingArea;
        if (opener.WindowState == WindowState.Normal)
        {
            window.WindowState = WindowState.Normal;
            // A maximized one is not where its position says.
            PixelPoint[] taken =
            [
                .. (others ?? [])
                    .Where(other => other.WindowState == WindowState.Normal)
                    .Select(other => other.Position),
            ];
            SetBounds(
                window,
                GetRectBeside(
                    new PixelRect(opener.Position, PixelSize.FromSize(opener.ClientSize, scaling)),
                    area,
                    scaling,
                    taken
                ),
                scaling
            );
        }
        else
        {
            // A window is maximized on the screen that has most of the bounds it goes back to.
            SetBounds(window, GetRestoreBounds(area), scaling);
            window.WindowState = WindowState.Maximized;
        }
    }

    // The bounds that a window maximized on the screen of workingArea goes back to.
    private static PixelRect GetRestoreBounds(PixelRect workingArea) =>
        workingArea.CenterRect(new PixelRect(0, 0, workingArea.Width * 3 / 4, workingArea.Height * 3 / 4));

    // In screen pixels. Beside opener, or from the top left of the area when that would leave it.
    internal static PixelRect GetRectBeside(PixelRect opener, PixelRect workingArea, double scaling)
    {
        int offset = (int)Math.Ceiling(TitleBarHeight * scaling);
        var rect = new PixelRect(
            opener.X + offset,
            opener.Y + offset,
            Math.Min(opener.Width, workingArea.Width),
            Math.Min(opener.Height, workingArea.Height)
        );
        return workingArea.Contains(rect) ? rect : new PixelRect(workingArea.Position, rect.Size);
    }

    // The same, a step further for as long as the place has its top left where a window of taken already is. The steps
    // come round to the top left of the area, so they end after one for each of those windows: a window as large as the
    // area, say, has no other place, and goes over them.
    internal static PixelRect GetRectBeside(
        PixelRect opener,
        PixelRect workingArea,
        double scaling,
        IReadOnlyCollection<PixelPoint> taken
    )
    {
        PixelRect rect = GetRectBeside(opener, workingArea, scaling);
        for (int step = 0; step < taken.Count && taken.Contains(rect.Position); step++)
            rect = GetRectBeside(rect, workingArea, scaling);

        return rect;
    }

    public static void FitToWorkingArea(Window window)
    {
        if (window.WindowState == WindowState.Maximized || FindScreen(window, out bool offScreen) is not { } screen)
        {
            return;
        }

        // The position and the working area are in screen pixels, the size in device-independent units.
        double scaling = window.DesktopScaling;
        PixelRect area = screen.WorkingArea;
        var rect = new PixelRect(window.Position, PixelSize.FromSize(window.ClientSize, scaling));
        if (!offScreen && area.Contains(rect))
            return;

        rect = rect.WithWidth(Math.Min(area.Width, rect.Width)).WithHeight(Math.Min(area.Height, rect.Height));
        SetBounds(window, area.CenterRect(rect), scaling);
    }

    // Moves a window that reaches over an edge of its screen with its frame back by just as much. One that is larger than the
    // screen gets as large as it is.
    public static void MoveIntoWorkingArea(Window window)
    {
        if (window.WindowState != WindowState.Normal || FindScreen(window, out _) is not { } screen)
            return;

        double scaling = window.DesktopScaling;
        PixelRect area = screen.WorkingArea;
        PixelSize client = PixelSize.FromSize(window.ClientSize, scaling);
        PixelSize frame = window.FrameSize is { } size ? PixelSize.FromSize(size, scaling) : client;
        int width = Math.Min(frame.Width, area.Width);
        int height = Math.Min(frame.Height, area.Height);
        var position = new PixelPoint(
            Math.Clamp(window.Position.X, area.X, area.Right - width),
            Math.Clamp(window.Position.Y, area.Y, area.Bottom - height)
        );
        if (position == window.Position && width == frame.Width && height == frame.Height)
            return;

        var inside = new PixelSize(width - frame.Width + client.Width, height - frame.Height + client.Height);
        SetBounds(window, new PixelRect(position, inside), scaling);
    }

    // The screen that shows window. One that no screen shows, because a display was unplugged or rearranged after the position
    // was saved, is brought onto the primary screen, before it is measured, so that it already has that screen's scaling.
    private static Screen? FindScreen(Window window, out bool offScreen)
    {
        Screen? screen = window.Screens.ScreenFromWindow(window);
        offScreen = screen == null;
        screen ??= window.Screens.Primary ?? window.Screens.All.FirstOrDefault();
        if (offScreen && screen != null)
            window.Position = screen.WorkingArea.Position;

        return screen;
    }

    // The bounds of window in the units that Save keeps, or null for one that is minimized, whose position is no place.
    public static SavedWindowBounds? Read(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
            return null;

        return new SavedWindowBounds(
            window.Position.X,
            window.Position.Y,
            (int)window.ClientSize.Width,
            (int)window.ClientSize.Height,
            window.WindowState
        );
    }

    // Places a window that has not been shown yet where it was, as Read found it. One that was maximized or in full screen
    // goes to the screen it was on, with the bounds it goes back to as PlaceBeside gives them; its state is set by
    // ApplySavedState once it is shown. Without bounds, or with a size that cannot be right, it goes beside opener. A place
    // that no screen shows any more is brought onto one when the window opens (FitToWorkingArea).
    public static void PlaceSaved(
        Window window,
        SavedWindowBounds? bounds,
        Window opener,
        IEnumerable<Window>? others = null
    )
    {
        if (bounds is not { } saved)
        {
            PlaceBeside(window, opener, others);
            return;
        }

        window.WindowState = WindowState.Normal;
        if (saved.State is WindowState.Maximized or WindowState.FullScreen)
        {
            var center = new PixelPoint(saved.X + (saved.Width / 2), saved.Y + (saved.Height / 2));
            if (
                (
                    opener.Screens.ScreenFromPoint(center)
                    ?? opener.Screens.ScreenFromWindow(opener)
                    ?? opener.Screens.Primary
                )
                is not { } screen
            )
            {
                return;
            }

            PixelRect area = screen.WorkingArea;
            SetBounds(window, GetRestoreBounds(area), screen.Scaling);
        }
        else if (saved is { Width: >= MinimumRestoredWidth, Height: >= MinimumRestoredHeight })
        {
            // The size is saved in device-independent units.
            SetBounds(window, new PixelRect(saved.X, saved.Y, saved.Width, saved.Height), scaling: 1);
        }
        else
        {
            PlaceBeside(window, opener, others);
        }
    }

    // Once the window placed by PlaceSaved is shown: it is maximized or goes to full screen as it was. After it is shown, as
    // FitToWorkingArea, when it opens, would move a full-screen window to the working area.
    public static void ApplySavedState(Window window, SavedWindowBounds? bounds)
    {
        if (bounds is { State: WindowState.Maximized or WindowState.FullScreen } saved)
            window.WindowState = saved.State;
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
