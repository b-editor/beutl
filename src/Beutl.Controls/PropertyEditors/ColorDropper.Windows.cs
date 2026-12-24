#if WINDOWS

using FluentAvalonia.UI.Media;

namespace Beutl.Controls.PropertyEditors;

public partial class ColorDropper
{
    private static bool WindowsIsClickDown()
        => User32.GetKeyState(User32.VK_LBUTTON) < 0;

    private static bool WindowsIsEscapeDown()
        => User32.GetKeyState(User32.VK_ESCAPE) < 0;

    private static (int X, int Y) WindowsGetCursorPosition()
        => User32.GetCursorPos(out User32.POINT position) ? (position.X, position.Y) : default;

    private static Color2 WindowsGetColorAtPoint(int x, int y)
    {
        // The device context of the desktop covers every screen.
        nint desktop = User32.GetDC(0);
        try
        {
            // 0x00BBGGRR
            uint color = User32.GetPixel(desktop, x, y);
            return Color2.FromRGB((byte)color, (byte)(color >> 8), (byte)(color >> 16));
        }
        finally
        {
            User32.ReleaseDC(0, desktop);
        }
    }
}

#endif
