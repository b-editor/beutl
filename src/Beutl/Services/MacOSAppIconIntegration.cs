using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Platform;
using ObjCRuntime = Beutl.Controls.ObjCRuntime;

namespace Beutl.Services;

// macOS: while Beutl runs, the Dock shows NSApp's applicationIconImage, because Avalonia's Window.Icon does nothing
// there. Nil gives the Dock back the bundle's icon, which is the dark one. MacOSDockTileIntegration keeps the icon in
// the Dock once Beutl is quit.
[SupportedOSPlatform("macos")]
[ExcludeFromCodeCoverage(Justification = "AppKit interop runs only on macOS; CI collects coverage on Linux.")]
internal sealed class MacOSAppIconIntegration : IAppIconPlatformIntegration
{
    public bool RunsOnUIThread => true;

    public void Apply(AppIconVariant icon)
    {
        nint pool = ObjCRuntime.Send(ObjCRuntime.GetClass("NSAutoreleasePool"), ObjCRuntime.Selector("new"));
        try
        {
            nint image = icon == AppIconVariant.Light ? CreateLightImage() : 0;
            try
            {
                nint app = ObjCRuntime.Send(ObjCRuntime.GetClass("NSApplication"), ObjCRuntime.Selector("sharedApplication"));
                // The application retains the image.
                ObjCRuntime.SendVoid(app, ObjCRuntime.Selector("setApplicationIconImage:"), image);
            }
            finally
            {
                if (image != 0)
                    ObjCRuntime.SendVoid(image, ObjCRuntime.Selector("release"));
            }
        }
        finally
        {
            ObjCRuntime.SendVoid(pool, ObjCRuntime.Selector("drain"));
        }
    }

    // An NSImage of the light tile that the caller owns. The NSData it reads from belongs to the autorelease pool.
    private static nint CreateLightImage()
    {
        byte[] bytes;
        using (Stream stream = AssetLoader.Open(AppIconAssets.MacOSLightTile))
        using (var memory = new MemoryStream())
        {
            stream.CopyTo(memory);
            bytes = memory.ToArray();
        }

        GCHandle pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            // dataWithBytes:length: copies the bytes.
            nint data = ObjCRuntime.Send(
                ObjCRuntime.GetClass("NSData"), ObjCRuntime.Selector("dataWithBytes:length:"),
                pinned.AddrOfPinnedObject(), bytes.Length);
            nint image = ObjCRuntime.Send(
                ObjCRuntime.Send(ObjCRuntime.GetClass("NSImage"), ObjCRuntime.Selector("alloc")),
                ObjCRuntime.Selector("initWithData:"), data);
            return image != 0 ? image : throw new InvalidOperationException("AppKit could not read the light app icon.");
        }
        finally
        {
            pinned.Free();
        }
    }
}
