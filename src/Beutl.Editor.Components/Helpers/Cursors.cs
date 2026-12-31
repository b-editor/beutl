using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Beutl.Editor.Components.Helpers;

public static class Cursors
{
    public static readonly Cursor Arrow = new(StandardCursorType.Arrow);
    public static readonly Cursor SizeWestEast = new(StandardCursorType.SizeWestEast);
    public static readonly Cursor SizeNorthSouth = new(StandardCursorType.SizeNorthSouth);
    public static readonly Cursor Cross = new(StandardCursorType.Cross);
    // For a tool whose own mark is drawn at the pointer.
    public static readonly Cursor None = new(StandardCursorType.None);
    public static readonly Cursor Hand;
    public static readonly Cursor HandGrab;

    static Cursors()
    {
        using (Stream handStream = AssetLoader.Open(new("avares://Beutl.Controls/Assets/cursor-hand.png")))
        using (Stream grabStream = AssetLoader.Open(new("avares://Beutl.Controls/Assets/cursor-hand-grab.png")))
        {
            Hand = new Cursor(new Bitmap(handStream), new(12, 12));
            HandGrab = new Cursor(new Bitmap(grabStream), new(12, 12));
        }
    }
}
