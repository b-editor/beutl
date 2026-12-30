using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Beutl.Testing.Headless;

public static class HeadlessTestHelpers
{
    public static void Settle(int rounds = 2)
    {
        for (int i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    public static void Render(int ticks = 1)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(ticks);
        Settle();
    }

    // Waits until the condition holds, settling the dispatcher between checks unless pump is false (off the UI
    // thread), and throws a TimeoutException if it still does not hold after the timeout (a minute unless given).
    // With settleAfterDelay it settles after each delay instead of before it, so every check follows a settle.
    public static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan? timeout = null,
        string? message = null,
        bool pump = true,
        bool settleAfterDelay = false)
    {
        var elapsed = Stopwatch.StartNew();
        TimeSpan limit = timeout ?? TimeSpan.FromMinutes(1);
        while (!condition())
        {
            if (elapsed.Elapsed >= limit)
            {
                throw new TimeoutException(message ?? "The expected state was not reached.");
            }

            if (pump && !settleAfterDelay)
            {
                Settle();
            }

            await Task.Delay(10);
            if (pump && settleAfterDelay)
            {
                Settle();
            }
        }
    }

    // The center of the visual, in relativeTo's coordinates.
    public static Point Center(Visual visual, Visual relativeTo)
        => visual.TranslatePoint(new Point(visual.Bounds.Width / 2, visual.Bounds.Height / 2), relativeTo)
            ?? throw new InvalidOperationException("The visuals are not in the same visual tree.");

    // Clicks the control at local, its center unless given, through the top level that shows it (a popup's own
    // top level for a control in a popup), moving the pointer there first when move is true, and then renders
    // the given number of ticks (0 only settles). While the control is not what a click there hits, as one that has
    // just been shown or still moves, it renders more frames first; one that is covered is clicked at in the end.
    public static void Click(
        Control control, Point? local = null, MouseButton button = MouseButton.Left,
        RawInputModifiers modifiers = RawInputModifiers.None, bool move = false, int ticks = 1)
    {
        TopLevel topLevel = TopLevel.GetTopLevel(control)
            ?? throw new InvalidOperationException("The control is not shown.");
        Point point = Locate();
        for (int frame = 0; frame < 30; frame++)
        {
            if (move)
            {
                topLevel.MouseMove(point, modifiers);
                Point moved = Locate();
                if (moved != point)
                {
                    point = moved;
                    Render();
                    continue;
                }
            }

            if (IsHitAt(topLevel, control, point))
                break;

            Render();
            point = Locate();
        }

        topLevel.MouseDown(point, button, modifiers);
        topLevel.MouseUp(point, button, modifiers);
        if (ticks > 0)
        {
            Render(ticks);
        }
        else
        {
            Settle();
        }

        Point Locate()
        {
            // Flush pending layout before locating the target so MouseMove cannot shift it out from under the click.
            topLevel.UpdateLayout();
            return local is { } position
                ? control.TranslatePoint(position, topLevel)
                    ?? throw new InvalidOperationException("The control is not in the top level's visual tree.")
                : Center(control, topLevel);
        }
    }

    // Double-clicks at the point, in the top level's coordinates, moving the pointer there first, and then renders the given
    // number of ticks (0 only settles). Clicks before and after it, even at the same place, do not count towards it.
    // The first of the two can already be checked in afterFirst, and the second can close the top level.
    public static void DoubleClick(
        TopLevel topLevel, Point point, MouseButton button = MouseButton.Left,
        RawInputModifiers modifiers = RawInputModifiers.None, int ticks = 1, Action? afterFirst = null)
    {
        topLevel.MouseMove(point, modifiers);
        EndClickCount(topLevel, point);
        // The second press of a double click has to come half a second after the first at the latest. What the first one does,
        // such as drawing what it selects, can take longer on a machine with too much to do, so the clock stands still.
        Stopwatch clock = FindInputClock(topLevel);
        clock.Stop();
        try
        {
            topLevel.MouseDown(point, button, modifiers);
            topLevel.MouseUp(point, button, modifiers);
            afterFirst?.Invoke();
            topLevel.MouseDown(point, button, modifiers);
            if (topLevel.IsVisible) topLevel.MouseUp(point, button, modifiers);
        }
        finally
        {
            clock.Start();
        }

        if (topLevel.IsVisible) EndClickCount(topLevel, point);
        if (ticks > 0)
        {
            Render(ticks);
        }
        else
        {
            Settle();
        }
    }

    // Makes the next press the first click of its own, even at the same place and right after the last one. A button that
    // does nothing here ends the count of the clicks. There are two of them, so that neither counts to two when this
    // runs twice in a row: some controls take the second click of any button as a double click.
    public static void EndClickCount(TopLevel topLevel, Point point)
    {
        topLevel.MouseDown(point, MouseButton.XButton1);
        topLevel.MouseUp(point, MouseButton.XButton1);
        topLevel.MouseDown(point, MouseButton.XButton2);
        topLevel.MouseUp(point, MouseButton.XButton2);
    }

    // The clock that a headless top level takes the times of its input from.
    private static Stopwatch FindInputClock(TopLevel topLevel)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object window = typeof(TopLevel).GetProperty("PlatformImpl", Any)!.GetValue(topLevel)!;
        return (Stopwatch)window.GetType().GetField("_st", Any)!.GetValue(window)!;
    }

    // The hit test answers from the last frame that was rendered. A disabled control is never hit, only what is behind it.
    private static bool IsHitAt(TopLevel topLevel, Control control, Point point)
        => !control.IsEffectivelyEnabled || !control.IsHitTestVisible
            || topLevel.InputHitTest(point) is Visual hit && (hit == control || control.IsVisualAncestorOf(hit));

    // Reads the frame the top level rendered last, as 32bpp RGBA or BGRA rows.
    public static (byte[] Pixels, int RowBytes, PixelSize Size) CaptureFramePixels(TopLevel topLevel)
    {
        using WriteableBitmap frame = topLevel.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("The top level has not rendered a frame.");
        using ILockedFramebuffer buffer = frame.Lock();
        if (buffer.Format != PixelFormat.Rgba8888 && buffer.Format != PixelFormat.Bgra8888)
        {
            throw new InvalidOperationException($"Expected a 32bpp RGBA or BGRA frame, but it is {buffer.Format}.");
        }

        var pixels = new byte[buffer.RowBytes * buffer.Size.Height];
        Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        return (pixels, buffer.RowBytes, buffer.Size);
    }

    // Reads one pixel of a 32bpp RGBA or BGRA frame.
    public static unsafe (int R, int G, int B) ReadPixel(Bitmap frame, PixelPoint point)
    {
        byte* bytes = stackalloc byte[4];
        frame.CopyPixels(new PixelRect(point, new PixelSize(1, 1)), (nint)bytes, 4, 4);
        return DecodePixel(frame.Format, bytes[0], bytes[1], bytes[2]);
    }

    public static (int R, int G, int B) ReadPixel(WriteableBitmap frame, PixelPoint point)
    {
        using ILockedFramebuffer buffer = frame.Lock();
        nint pixel = buffer.Address + point.Y * buffer.RowBytes + point.X * 4;
        byte first = Marshal.ReadByte(pixel);
        byte second = Marshal.ReadByte(pixel, 1);
        byte third = Marshal.ReadByte(pixel, 2);
        return DecodePixel(buffer.Format, first, second, third);
    }

    private static (int R, int G, int B) DecodePixel(PixelFormat? format, byte first, byte second, byte third)
    {
        if (format == PixelFormat.Rgba8888)
        {
            return (first, second, third);
        }

        if (format == PixelFormat.Bgra8888)
        {
            return (third, second, first);
        }

        throw new InvalidOperationException($"Expected a 32bpp RGBA or BGRA frame, but it is {format}.");
    }
}
