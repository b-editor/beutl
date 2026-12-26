using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>
/// Copies the frames that CEF hands over as IOSurfaces into IOSurfaces of the worker's own, on the GPU, and names them for the host.
/// </summary>
/// <remarks>
/// <para>
/// CEF's surface is valid only inside the paint callback, and goes back to a pool whose frames are drawn into again, so a frame that
/// is kept is a copy. The copy is a blit on a Metal queue of the worker, waited for before the host is told about it: what the host
/// opens is finished.
/// </para>
/// <para>
/// A surface is made for each frame, and is global, so that the host can open it by its id: the host starts the worker as a process
/// of its own, and there is no Mach port between the two to pass a surface through. A global surface can be looked up by any process
/// of the same user that guesses the id (ids count up from small numbers), and it can be for as long as anything holds a reference to
/// it: the worker, the host while the frame is in its cache, and any process that opened it and kept it. The worker holds a surface
/// for as short a time as it can. The host opens it right after the answer and takes a reference of its own, and a request for the
/// next frame comes only after that, which is when the worker lets go (<see cref="ReleaseExported"/>). That ends the worker's hold
/// and no one else's: the surface lives, and can be looked up, until the last reference is gone.
/// </para>
/// </remarks>
internal sealed unsafe class MacSharedTextureExporter : ISharedTextureExporter
{
    private const uint BgraPixelFormat = 0x42475241; // 'BGRA'
    private const nuint MtlPixelFormatBgra8Unorm = 80;
    private const nuint MtlTextureUsageShaderRead = 1;
    private const nuint MtlTextureUsageShaderWrite = 2;
    private const nuint MtlTextureUsageRenderTarget = 4;
    private const nuint MtlCommandBufferStatusCompleted = 4;
    private const int CFNumberSInt32Type = 3;

    // Metal wants the rows of a texture on a surface aligned to what the device asks for; 256 bytes is above any of them.
    private const int RowAlignment = 256;

    private static readonly nint s_textureDescriptorClass = MacNative.GetClass("MTLTextureDescriptor");
    private static readonly nint s_descriptorSelector = MacNative.Selector(
        "texture2DDescriptorWithPixelFormat:width:height:mipmapped:"
    );
    private static readonly nint s_setUsage = MacNative.Selector("setUsage:");
    private static readonly nint s_newTexture = MacNative.Selector("newTextureWithDescriptor:iosurface:plane:");
    private static readonly nint s_newCommandQueue = MacNative.Selector("newCommandQueue");
    private static readonly nint s_commandBuffer = MacNative.Selector("commandBuffer");
    private static readonly nint s_blitEncoder = MacNative.Selector("blitCommandEncoder");
    private static readonly nint s_copyTexture = MacNative.Selector("copyFromTexture:toTexture:");
    private static readonly nint s_endEncoding = MacNative.Selector("endEncoding");
    private static readonly nint s_commit = MacNative.Selector("commit");
    private static readonly nint s_waitUntilCompleted = MacNative.Selector("waitUntilCompleted");
    private static readonly nint s_status = MacNative.Selector("status");
    private static readonly nint s_release = MacNative.Selector("release");

    private readonly nint _device;
    private readonly nint _queue;
    private readonly Queue<nint> _kept = new();
    private readonly nint _keyWidth = IOSurfaceNative.GetConstant("kIOSurfaceWidth");
    private readonly nint _keyHeight = IOSurfaceNative.GetConstant("kIOSurfaceHeight");
    private readonly nint _keyBytesPerElement = IOSurfaceNative.GetConstant("kIOSurfaceBytesPerElement");
    private readonly nint _keyBytesPerRow = IOSurfaceNative.GetConstant("kIOSurfaceBytesPerRow");
    private readonly nint _keyPixelFormat = IOSurfaceNative.GetConstant("kIOSurfacePixelFormat");
    private readonly nint _keyIsGlobal = IOSurfaceNative.GetConstant("kIOSurfaceIsGlobal");
    private readonly nint _true = MacNative.CoreFoundationConstant("kCFBooleanTrue");
    private readonly nint _keyCallBacks = MacNative.CoreFoundationSymbol("kCFTypeDictionaryKeyCallBacks");
    private readonly nint _valueCallBacks = MacNative.CoreFoundationSymbol("kCFTypeDictionaryValueCallBacks");

    private MacSharedTextureExporter(nint device, nint queue)
    {
        _device = device;
        _queue = queue;
    }

    /// <summary>Opens the GPU's queue, or says why the frames cannot be shared on this machine.</summary>
    public static ISharedTextureExporter? TryCreate(out string? failure)
    {
        try
        {
            nint device = MacNative.MTLCreateSystemDefaultDevice();
            if (device == 0)
            {
                failure = "There is no Metal device.";
                return null;
            }

            nint queue = MacNative.Send(device, s_newCommandQueue);
            if (queue == 0)
            {
                MacNative.Send(device, s_release);
                failure = "The Metal device gave no command queue.";
                return null;
            }

            failure = null;
            return new MacSharedTextureExporter(device, queue);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            failure = "Metal could not be loaded: " + ex.Message;
            return null;
        }
    }

    public string Kind => "iosurface";

    public bool TryExport(void* info, out SharedTextureFrame frame, out string? failure) =>
        TryExport(((cef_accelerated_paint_info_mac*)info)->shared_texture_io_surface, out frame, out failure);

    public bool TryReadPixels(
        void* info,
        void* destination,
        long capacity,
        out int width,
        out int height,
        out string? failure
    )
    {
        nint surface = ((cef_accelerated_paint_info_mac*)info)->shared_texture_io_surface;
        width = (int)IOSurfaceNative.IOSurfaceGetWidth(surface);
        height = (int)IOSurfaceNative.IOSurfaceGetHeight(surface);
        if (width <= 0 || height <= 0 || (long)width * height * 4 > capacity)
        {
            failure = $"The frame is {width}x{height}, which does not fit the page's buffer.";
            return false;
        }

        if (IOSurfaceNative.IOSurfaceGetPixelFormat(surface) != BgraPixelFormat)
        {
            failure = $"The frame's pixel format 0x{IOSurfaceNative.IOSurfaceGetPixelFormat(surface):x} is not BGRA.";
            return false;
        }

        uint seed = 0;
        int locked = IOSurfaceNative.IOSurfaceLock(surface, IOSurfaceNative.LockReadOnly, &seed);
        if (locked != 0)
        {
            failure = $"IOSurfaceLock failed: {locked}.";
            return false;
        }

        try
        {
            byte* source = (byte*)IOSurfaceNative.IOSurfaceGetBaseAddress(surface);
            int rowBytes = (int)IOSurfaceNative.IOSurfaceGetBytesPerRow(surface);
            for (int y = 0; y < height; y++)
            {
                Buffer.MemoryCopy(
                    source + ((long)y * rowBytes),
                    (byte*)destination + ((long)y * width * 4),
                    width * 4,
                    width * 4
                );
            }
        }
        finally
        {
            IOSurfaceNative.IOSurfaceUnlock(surface, IOSurfaceNative.LockReadOnly, &seed);
        }

        failure = null;
        return true;
    }

    // Copies the frame in `source` (an IOSurface that CEF lends) into a new surface and names it.
    private bool TryExport(nint source, out SharedTextureFrame frame, out string? failure)
    {
        frame = default;
        int width = (int)IOSurfaceNative.IOSurfaceGetWidth(source);
        int height = (int)IOSurfaceNative.IOSurfaceGetHeight(source);
        if (width <= 0 || height <= 0)
        {
            failure = "The frame has no size.";
            return false;
        }

        if (IOSurfaceNative.IOSurfaceGetPixelFormat(source) != BgraPixelFormat)
        {
            failure = $"The frame's pixel format 0x{IOSurfaceNative.IOSurfaceGetPixelFormat(source):x} is not BGRA.";
            return false;
        }

        nint pool = MacNative.objc_autoreleasePoolPush();
        nint destination = 0;
        nint sourceTexture = 0;
        nint destinationTexture = 0;
        try
        {
            int rowBytes = (width * 4 + RowAlignment - 1) / RowAlignment * RowAlignment;
            destination = CreateSurface(width, height, rowBytes);
            if (destination == 0)
            {
                failure = "The surface for the frame could not be made.";
                return false;
            }

            sourceTexture = NewTexture(source, width, height, MtlTextureUsageShaderRead);
            destinationTexture = NewTexture(
                destination,
                width,
                height,
                MtlTextureUsageShaderRead | MtlTextureUsageShaderWrite | MtlTextureUsageRenderTarget
            );
            if (sourceTexture == 0 || destinationTexture == 0)
            {
                failure = "Metal could not open the frame's surface as a texture.";
                return false;
            }

            nint commandBuffer = MacNative.Send(_queue, s_commandBuffer);
            nint encoder = commandBuffer == 0 ? 0 : MacNative.Send(commandBuffer, s_blitEncoder);
            if (encoder == 0)
            {
                failure = "Metal gave no blit encoder.";
                return false;
            }

            MacNative.Send(encoder, s_copyTexture, sourceTexture, destinationTexture);
            MacNative.Send(encoder, s_endEncoding);
            MacNative.Send(commandBuffer, s_commit);
            MacNative.Send(commandBuffer, s_waitUntilCompleted);
            if ((nuint)MacNative.Send(commandBuffer, s_status) != MtlCommandBufferStatusCompleted)
            {
                failure = "The copy of the frame did not complete.";
                return false;
            }

            frame = new SharedTextureFrame(IOSurfaceNative.IOSurfaceGetID(destination), width, height, rowBytes);
            Keep(destination);
            destination = 0;
            failure = null;
            return true;
        }
        finally
        {
            if (sourceTexture != 0)
            {
                MacNative.Send(sourceTexture, s_release);
            }

            if (destinationTexture != 0)
            {
                MacNative.Send(destinationTexture, s_release);
            }

            if (destination != 0)
            {
                MacNative.CFRelease(destination);
            }

            MacNative.objc_autoreleasePoolPop(pool);
        }
    }

    private nint NewTexture(nint surface, int width, int height, nuint usage)
    {
        nint descriptor = MacNative.Send(
            s_textureDescriptorClass,
            s_descriptorSelector,
            MtlPixelFormatBgra8Unorm,
            (nuint)width,
            (nuint)height,
            0
        );
        if (descriptor == 0)
        {
            return 0;
        }

        MacNative.Send(descriptor, s_setUsage, usage);
        return MacNative.Send(_device, s_newTexture, descriptor, surface, 0);
    }

    private nint CreateSurface(int width, int height, int rowBytes)
    {
        nint dictionary = MacNative.CFDictionaryCreateMutable(0, 0, _keyCallBacks, _valueCallBacks);
        try
        {
            SetNumber(dictionary, _keyWidth, width);
            SetNumber(dictionary, _keyHeight, height);
            SetNumber(dictionary, _keyBytesPerElement, 4);
            SetNumber(dictionary, _keyBytesPerRow, rowBytes);
            SetNumber(dictionary, _keyPixelFormat, unchecked((int)BgraPixelFormat));
            MacNative.CFDictionarySetValue(dictionary, _keyIsGlobal, _true);
            return IOSurfaceNative.IOSurfaceCreate(dictionary);
        }
        finally
        {
            MacNative.CFRelease(dictionary);
        }
    }

    private static void SetNumber(nint dictionary, nint key, int value)
    {
        nint number = MacNative.CFNumberCreate(0, CFNumberSInt32Type, &value);
        MacNative.CFDictionarySetValue(dictionary, key, number);
        MacNative.CFRelease(number);
    }

    private void Keep(nint surface) => _kept.Enqueue(surface);

    public void ReleaseExported()
    {
        while (_kept.Count > 0)
        {
            MacNative.CFRelease(_kept.Dequeue());
        }
    }

    public void Dispose()
    {
        ReleaseExported();
        MacNative.Send(_queue, s_release);
        MacNative.Send(_device, s_release);
    }
}
