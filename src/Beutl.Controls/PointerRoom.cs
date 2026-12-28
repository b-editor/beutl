using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Beutl.Controls;

// The room for a menu above and below the pointer.
internal readonly record struct PointerRoom(double Above, double Below)
{
    public PointerRoom Deflate(double margin) => new(Above - margin, Below - margin);

    // On the screen that the pointer is on, or in the window for a popup that lies in its overlay layer.
    public static PointerRoom? Find(Control target, bool inOverlay)
    {
        if (TopLevel.GetTopLevel(target) is not { } topLevel || GetLastPointerPosition(topLevel) is not { } pointer) return null;

        double y = topLevel.PointToClient(pointer).Y;
        // The layer itself knows its size only after the first popup in it.
        if (inOverlay) return new PointerRoom(y, topLevel.ClientSize.Height - y);

        if (topLevel.Screens?.ScreenFromPoint(pointer) is not { } screen) return null;

        PixelRect area = screen.WorkingArea;
        return new PointerRoom(
            y - topLevel.PointToClient(area.TopLeft).Y,
            topLevel.PointToClient(area.BottomLeft).Y - y);
    }

    // Internal so that a test on Linux CI finds a rename in an Avalonia update.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_LastPointerPosition")]
    internal static extern PixelPoint? GetLastPointerPosition(TopLevel topLevel);
}
