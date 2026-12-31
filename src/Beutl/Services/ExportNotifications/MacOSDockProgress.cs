using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SkiaSharp;
using ObjCRuntime = Beutl.Controls.ObjCRuntime;

namespace Beutl.Services.ExportNotifications;

// macOS: a bar over the lower end of Beutl's icon in the Dock, as in other apps. The tile then shows a view of ours with the icon
// of the application, and that one alone again once the exports have ended.
[SupportedOSPlatform("macos")]
internal sealed class MacOSDockProgress : IExportProgressDisplay
{
    // In pixels. The Dock draws its tiles at 128 points at the most.
    private const int Size = 256;

    private nint _tile;
    private nint _icon;
    private nint _bar;

    [ExcludeFromCodeCoverage(Justification = "AppKit interop runs only on macOS; CI collects coverage on Linux.")]
    public void Show(double ratio) => WithPool(() =>
    {
        nint app = Application;
        if (_tile == 0)
        {
            _tile = ObjCRuntime.Send(app, ObjCRuntime.Selector("dockTile"));
            _icon = NewImageView();
            _bar = NewImageView();
            ObjCRuntime.SendVoid(_icon, ObjCRuntime.Selector("addSubview:"), _bar);
        }

        // It follows the setting for the icon.
        ObjCRuntime.SendVoid(_icon, ObjCRuntime.Selector("setImage:"), ObjCRuntime.Send(app, ObjCRuntime.Selector("applicationIconImage")));
        nint image = CreateImage(DrawBar(ratio));
        ObjCRuntime.SendVoid(_bar, ObjCRuntime.Selector("setImage:"), image);
        ObjCRuntime.SendVoid(image, ObjCRuntime.Selector("release"));
        ObjCRuntime.SendVoid(_tile, ObjCRuntime.Selector("setContentView:"), _icon);
        ObjCRuntime.SendVoid(_tile, ObjCRuntime.Selector("display"));
    });

    [ExcludeFromCodeCoverage(Justification = "AppKit interop runs only on macOS; CI collects coverage on Linux.")]
    public void Clear() => WithPool(() =>
    {
        if (_tile == 0) return;

        ObjCRuntime.SendVoid(_tile, ObjCRuntime.Selector("setContentView:"), 0);
        ObjCRuntime.SendVoid(_tile, ObjCRuntime.Selector("display"));
    });

    // A PNG that covers the whole tile, transparent but for the bar.
    internal static byte[] DrawBar(double ratio)
    {
        const float Left = 34, Top = 186, Width = Size - (2 * Left), Height = 22, Inset = 4;
        using var surface = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Bgra8888, SKAlphaType.Premul));
        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 190) };
        canvas.DrawRoundRect(Left, Top, Width, Height, Height / 2, Height / 2, paint);
        paint.IsStroke = true;
        paint.StrokeWidth = 1.5f;
        paint.Color = new SKColor(255, 255, 255, 110);
        canvas.DrawRoundRect(Left, Top, Width, Height, Height / 2, Height / 2, paint);
        paint.IsStroke = false;
        paint.Color = SKColors.White;
        const float Inner = Height - (2 * Inset);
        // A circle at the least, so that one that has just begun is seen too.
        float filled = Math.Max(Inner, (float)((Width - (2 * Inset)) * Math.Clamp(ratio, 0, 1)));
        canvas.DrawRoundRect(Left + Inset, Top + Inset, filled, Inner, Inner / 2, Inner / 2, paint);
        using SKImage image = surface.Snapshot();
        using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static nint Application => ObjCRuntime.Send(ObjCRuntime.GetClass("NSApplication"), ObjCRuntime.Selector("sharedApplication"));

    private static nint NewImageView()
    {
        nint view = ObjCRuntime.Send(
            ObjCRuntime.Send(ObjCRuntime.GetClass("NSImageView"), ObjCRuntime.Selector("alloc")), ObjCRuntime.Selector("initWithFrame:"),
            new ObjCRuntime.NSRect(0, 0, Size / 2, Size / 2));
        // NSImageScaleProportionallyUpOrDown, and as wide and as high as the tile.
        ObjCRuntime.SendVoid(view, ObjCRuntime.Selector("setImageScaling:"), 3);
        ObjCRuntime.SendVoid(view, ObjCRuntime.Selector("setAutoresizingMask:"), 2 | 16);
        return view;
    }

    // The caller releases it.
    private static nint CreateImage(byte[] png)
    {
        GCHandle pinned = GCHandle.Alloc(png, GCHandleType.Pinned);
        try
        {
            // dataWithBytes:length: copies the bytes.
            nint data = ObjCRuntime.Send(
                ObjCRuntime.GetClass("NSData"), ObjCRuntime.Selector("dataWithBytes:length:"), pinned.AddrOfPinnedObject(), png.Length);
            return ObjCRuntime.Send(
                ObjCRuntime.Send(ObjCRuntime.GetClass("NSImage"), ObjCRuntime.Selector("alloc")), ObjCRuntime.Selector("initWithData:"), data);
        }
        finally
        {
            pinned.Free();
        }
    }

    private static void WithPool(Action action)
    {
        nint pool = ObjCRuntime.Send(ObjCRuntime.GetClass("NSAutoreleasePool"), ObjCRuntime.Selector("new"));
        try
        {
            action();
        }
        finally
        {
            ObjCRuntime.SendVoid(pool, ObjCRuntime.Selector("drain"));
        }
    }
}
