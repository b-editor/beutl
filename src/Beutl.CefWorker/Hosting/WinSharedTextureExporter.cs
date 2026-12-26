using System.Diagnostics;
using System.Runtime.Versioning;
using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>
/// Copies the frames that CEF hands over as D3D11 textures into textures of the worker's own, on the GPU, and gives the host a handle
/// to each.
/// </summary>
/// <remarks>
/// <para>
/// CEF's texture is an NT handle that is valid in this process and only inside the paint callback; the texture goes back to a pool
/// that is drawn into again. The frame that is kept is a copy, made by the GPU on a device of the worker's, in a texture that can be
/// shared by handle. The worker waits for the copy to finish (an event query), makes the handle, duplicates it into the host
/// process, and lets go of its own: the host owns the copy it was given, and the texture goes when the host closes the handle.
/// </para>
/// <para>
/// A handle is the host's alone, which is what keeps a frame from other processes; the surfaces of macOS are global.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WinSharedTextureExporter : ISharedTextureExporter
{
    private static readonly TimeSpan s_copyTimeout = TimeSpan.FromSeconds(2);

    private void* _device;
    private void* _device1;
    private void* _context;
    private void* _query;
    private nint _host;
    private void* _staging;
    private uint _stagingWidth;
    private uint _stagingHeight;

    private WinSharedTextureExporter() { }

    /// <summary>Opens a device on the default adapter and the host process, or says why textures cannot be handed over here.</summary>
    public static ISharedTextureExporter? TryCreate(int hostProcessId, out string? failure)
    {
        if (hostProcessId <= 0)
        {
            failure = "The worker was not told which process it works for, so it has nobody to give a texture to.";
            return null;
        }

        var exporter = new WinSharedTextureExporter();
        try
        {
            exporter._host = D3D11Native.OpenForDuplication(hostProcessId);
            if (exporter._host == 0)
            {
                failure = "The host process could not be opened to give it a handle.";
                exporter.Dispose();
                return null;
            }

            void* device;
            void* context;
            int created = D3D11Native.CreateDevice(&device, &context);
            if (created < 0)
            {
                failure = $"Direct3D 11 gave no device (0x{created:x8}).";
                exporter.Dispose();
                return null;
            }

            exporter._device = device;
            exporter._context = context;
            void* device1;
            if (D3D11Native.QueryInterface(device, D3D11Native.IidDevice1, &device1) < 0)
            {
                failure = "The device cannot open the NT handles that CEF gives.";
                exporter.Dispose();
                return null;
            }

            exporter._device1 = device1;
            var queryDesc = new D3D11QueryDesc { Query = D3D11Native.QueryEvent };
            void* query;
            if (D3D11Native.CreateQuery(device, &queryDesc, &query) < 0)
            {
                failure = "The device gave no query to wait for a copy with.";
                exporter.Dispose();
                return null;
            }

            exporter._query = query;
            failure = null;
            return exporter;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            failure = "Direct3D 11 could not be loaded: " + ex.Message;
            exporter.Dispose();
            return null;
        }
    }

    public string Kind => "win32";

    public bool TryExport(void* info, out SharedTextureFrame frame, out string? failure)
    {
        frame = default;
        nint shared = ((cef_accelerated_paint_info_win*)info)->shared_texture_handle;
        void* source = null;
        void* destination = null;
        void* resource = null;
        nint local = 0;
        try
        {
            if (!TryOpen(shared, out source, out D3D11Texture2DDesc description, out failure))
            {
                return false;
            }

            if (description.Format != D3D11Native.FormatB8G8R8A8Unorm)
            {
                failure = $"The frame's format {description.Format} is not BGRA.";
                return false;
            }

            var copy = new D3D11Texture2DDesc
            {
                Width = description.Width,
                Height = description.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = description.Format,
                SampleCount = 1,
                Usage = D3D11Native.UsageDefault,
                BindFlags = D3D11Native.BindShaderResource | D3D11Native.BindRenderTarget,
                MiscFlags = D3D11Native.MiscShared | D3D11Native.MiscSharedNtHandle,
            };
            int made = D3D11Native.CreateTexture2D(_device, &copy, &destination);
            if (made < 0)
            {
                failure = $"The texture for the frame could not be made (0x{made:x8}).";
                return false;
            }

            D3D11Native.CopyResource(_context, destination, source);
            // Issue the copy completion query and flush immediately so QueryInterface and CreateSharedHandle
            // overlap with the GPU executing the copy instead of running sequentially after the wait.
            D3D11Native.End(_context, _query);
            D3D11Native.Flush(_context);

            int queried = D3D11Native.QueryInterface(destination, D3D11Native.IidDxgiResource1, &resource);
            if (queried < 0)
            {
                failure = $"The texture cannot be shared by handle (0x{queried:x8}).";
                return false;
            }

            int shareable = D3D11Native.CreateSharedHandle(resource, D3D11Native.SharedResourceReadWrite, &local);
            if (shareable < 0 || local == 0)
            {
                failure = $"The texture gave no handle (0x{shareable:x8}).";
                return false;
            }

            if (!WaitForCopyQuery(out failure))
            {
                return false;
            }

            if (!D3D11Native.DuplicateInto(_host, local, out nint given))
            {
                failure = "The handle could not be given to the host process.";
                return false;
            }

            frame = new SharedTextureFrame(
                (ulong)given,
                (int)description.Width,
                (int)description.Height,
                (int)description.Width * 4
            );
            failure = null;
            return true;
        }
        finally
        {
            if (local != 0)
            {
                D3D11Native.CloseHandle(local);
            }

            D3D11Native.Release(resource);
            D3D11Native.Release(destination);
            D3D11Native.Release(source);
        }
    }

    public bool TryReadPixels(
        void* info,
        void* destination,
        long capacity,
        out int width,
        out int height,
        out string? failure
    )
    {
        width = 0;
        height = 0;
        nint shared = ((cef_accelerated_paint_info_win*)info)->shared_texture_handle;
        void* source = null;
        try
        {
            if (!TryOpen(shared, out source, out D3D11Texture2DDesc description, out failure))
            {
                return false;
            }

            if (description.Format != D3D11Native.FormatB8G8R8A8Unorm)
            {
                failure = $"The frame's format {description.Format} is not BGRA.";
                return false;
            }

            width = (int)description.Width;
            height = (int)description.Height;
            if ((long)width * height * 4 > capacity)
            {
                failure = $"The frame is {width}x{height}, which does not fit the page's buffer.";
                return false;
            }

            if (!TryGetStaging(description, out failure))
            {
                return false;
            }

            D3D11Native.CopyResource(_context, _staging, source);
            var mapped = default(D3D11MappedSubresource);
            int mapResult = D3D11Native.Map(_context, _staging, D3D11Native.MapRead, &mapped);
            if (mapResult < 0)
            {
                failure = $"The copy of the frame could not be read (0x{mapResult:x8}).";
                return false;
            }

            try
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(
                        (byte*)mapped.Data + ((long)y * mapped.RowPitch),
                        (byte*)destination + ((long)y * width * 4),
                        width * 4,
                        width * 4
                    );
                }
            }
            finally
            {
                D3D11Native.Unmap(_context, _staging);
            }

            failure = null;
            return true;
        }
        finally
        {
            D3D11Native.Release(source);
        }
    }

    // What the host is given is the host's own: nothing is kept here.
    public void ReleaseExported() { }

    private bool TryOpen(nint shared, out void* texture, out D3D11Texture2DDesc description, out string? failure)
    {
        void* opened = null;
        description = default;
        int result = D3D11Native.OpenSharedResource1(_device1, shared, D3D11Native.IidTexture2D, &opened);
        texture = opened;
        if (result < 0 || opened == null)
        {
            failure =
                $"CEF's texture could not be opened on this device (0x{result:x8}): it may be on another adapter.";
            return false;
        }

        fixed (D3D11Texture2DDesc* pointer = &description)
        {
            D3D11Native.GetDesc(opened, pointer);
        }

        failure = null;
        return true;
    }

    // The copy was recorded and flushed on the GPU's queue; wait on the event query until the GPU has got to it, which is when the host may read.
    private bool WaitForCopyQuery(out string? failure)
    {
        var watch = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (true)
        {
            int state = D3D11Native.GetData(_context, _query);
            if (state == 0)
            {
                failure = null;
                return true;
            }

            if (state < 0)
            {
                failure = $"The device failed while it copied the frame (0x{state:x8}).";
                return false;
            }

            if (watch.Elapsed > s_copyTimeout)
            {
                failure = "The copy of the frame did not finish in time.";
                return false;
            }

            spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    private bool TryGetStaging(D3D11Texture2DDesc description, out string? failure)
    {
        if (_staging != null && _stagingWidth == description.Width && _stagingHeight == description.Height)
        {
            failure = null;
            return true;
        }

        D3D11Native.Release(_staging);
        _staging = null;
        var staging = new D3D11Texture2DDesc
        {
            Width = description.Width,
            Height = description.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = description.Format,
            SampleCount = 1,
            Usage = D3D11Native.UsageStaging,
            CpuAccessFlags = D3D11Native.CpuAccessRead,
        };
        void* texture;
        int made = D3D11Native.CreateTexture2D(_device, &staging, &texture);
        if (made < 0)
        {
            failure = $"The texture to read a frame through could not be made (0x{made:x8}).";
            return false;
        }

        _staging = texture;
        _stagingWidth = description.Width;
        _stagingHeight = description.Height;
        failure = null;
        return true;
    }

    public void Dispose()
    {
        D3D11Native.Release(_staging);
        D3D11Native.Release(_query);
        D3D11Native.Release(_context);
        D3D11Native.Release(_device1);
        D3D11Native.Release(_device);
        _staging = _query = _context = _device1 = _device = null;
        if (_host != 0)
        {
            D3D11Native.CloseHandle(_host);
            _host = 0;
        }
    }
}
