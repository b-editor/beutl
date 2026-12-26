using System.Runtime.Versioning;

namespace Beutl.CefWorker.Interop;

/// <summary>The description of a 2D texture, as <c>D3D11_TEXTURE2D_DESC</c> lays it out.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct D3D11Texture2DDesc
{
    public uint Width;
    public uint Height;
    public uint MipLevels;
    public uint ArraySize;
    public uint Format;
    public uint SampleCount;
    public uint SampleQuality;
    public uint Usage;
    public uint BindFlags;
    public uint CpuAccessFlags;
    public uint MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct D3D11QueryDesc
{
    public uint Query;
    public uint MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct D3D11MappedSubresource
{
    public void* Data;
    public uint RowPitch;
    public uint DepthPitch;
}

/// <summary>
/// The calls of Direct3D 11, DXGI and Win32 that the worker opens CEF's textures with and makes the host's with. A COM method is
/// called through its place in the vtable of its interface; the places are those of the Windows SDK headers (<c>d3d11.h</c>,
/// <c>d3d11_1.h</c>, <c>dxgi1_2.h</c>, SDK 10.0.26100), read from the declarations and not counted by hand.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class D3D11Native
{
    public const uint DriverTypeHardware = 1;
    public const uint CreateDeviceBgraSupport = 0x20;
    public const uint SdkVersion = 7;
    public const uint FeatureLevel11_1 = 0xb100;
    public const uint FeatureLevel11_0 = 0xb000;

    public const uint FormatB8G8R8A8Unorm = 87;

    public const uint UsageDefault = 0;
    public const uint UsageStaging = 3;
    public const uint BindShaderResource = 0x8;
    public const uint BindRenderTarget = 0x20;
    public const uint CpuAccessRead = 0x20000;
    public const uint MiscShared = 0x2;
    public const uint MiscSharedNtHandle = 0x800;

    public const uint QueryEvent = 0;
    public const uint MapRead = 1;

    // DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE
    public const uint SharedResourceReadWrite = 0x80000001;

    private const uint ProcessDuplicateHandle = 0x40;
    private const uint DuplicateSameAccess = 0x2;

    // ID3D11Texture2D, ID3D11Device1, IDXGIResource1.
    public static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    public static readonly Guid IidDevice1 = new("a04bfb29-08ef-43d6-a49c-a9bdbdcbe686");
    public static readonly Guid IidDxgiResource1 = new("30961379-4609-4a41-998e-54fe567ee0c1");

    [DllImport("d3d11", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        void* adapter,
        uint driverType,
        nint software,
        uint flags,
        uint* featureLevels,
        uint featureLevelCount,
        uint sdkVersion,
        void** device,
        uint* featureLevel,
        void** immediateContext
    );

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern nint OpenProcess(uint access, int inherit, uint processId);

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern int DuplicateHandle(
        nint sourceProcess,
        nint sourceHandle,
        nint targetProcess,
        nint* targetHandle,
        uint access,
        int inherit,
        uint options
    );

    [DllImport("kernel32", ExactSpelling = true)]
    public static extern int CloseHandle(nint handle);

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    /// <summary>Makes a device on the default adapter, with the context it draws through.</summary>
    public static int CreateDevice(void** device, void** context)
    {
        uint* levels = stackalloc uint[] { FeatureLevel11_1, FeatureLevel11_0 };
        uint level;
        return D3D11CreateDevice(
            null,
            DriverTypeHardware,
            0,
            CreateDeviceBgraSupport,
            levels,
            2,
            SdkVersion,
            device,
            &level,
            context
        );
    }

    /// <summary>A handle of this process that can duplicate handles into <paramref name="processId"/>'s; zero when it cannot be had.</summary>
    public static nint OpenForDuplication(int processId) => OpenProcess(ProcessDuplicateHandle, 0, (uint)processId);

    /// <summary>Gives <paramref name="handle"/> to the process behind <paramref name="targetProcess"/>, which then owns the copy.</summary>
    public static bool DuplicateInto(nint targetProcess, nint handle, out nint duplicate)
    {
        nint result;
        bool done =
            DuplicateHandle(GetCurrentProcess(), handle, targetProcess, &result, 0, 0, DuplicateSameAccess) != 0;
        duplicate = done ? result : 0;
        return done;
    }

    // ---- COM, through the vtable ----

    private static void* Slot(void* self, int index) => (*(void***)self)[index];

    public static int QueryInterface(void* self, Guid iid, void** result) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Slot(self, 0))(self, &iid, result);

    public static void Release(void* self)
    {
        if (self != null)
        {
            ((delegate* unmanaged[Stdcall]<void*, uint>)Slot(self, 2))(self);
        }
    }

    // ID3D11Device
    public static int CreateTexture2D(void* device, D3D11Texture2DDesc* desc, void** texture) =>
        ((delegate* unmanaged[Stdcall]<void*, D3D11Texture2DDesc*, void*, void**, int>)Slot(device, 5))(
            device,
            desc,
            null,
            texture
        );

    public static int CreateQuery(void* device, D3D11QueryDesc* desc, void** query) =>
        ((delegate* unmanaged[Stdcall]<void*, D3D11QueryDesc*, void**, int>)Slot(device, 24))(device, desc, query);

    public static void GetImmediateContext(void* device, void** context) =>
        ((delegate* unmanaged[Stdcall]<void*, void**, void>)Slot(device, 40))(device, context);

    // ID3D11Device1
    public static int OpenSharedResource1(void* device1, nint handle, Guid iid, void** resource) =>
        ((delegate* unmanaged[Stdcall]<void*, nint, Guid*, void**, int>)Slot(device1, 48))(
            device1,
            handle,
            &iid,
            resource
        );

    // ID3D11Texture2D
    public static void GetDesc(void* texture, D3D11Texture2DDesc* desc) =>
        ((delegate* unmanaged[Stdcall]<void*, D3D11Texture2DDesc*, void>)Slot(texture, 10))(texture, desc);

    // IDXGIResource1
    public static int CreateSharedHandle(void* resource, uint access, nint* handle) =>
        ((delegate* unmanaged[Stdcall]<void*, void*, uint, char*, nint*, int>)Slot(resource, 13))(
            resource,
            null,
            access,
            null,
            handle
        );

    // ID3D11DeviceContext
    public static int Map(void* context, void* resource, uint mapType, D3D11MappedSubresource* mapped) =>
        ((delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, D3D11MappedSubresource*, int>)Slot(context, 14))(
            context,
            resource,
            0,
            mapType,
            0,
            mapped
        );

    public static void Unmap(void* context, void* resource) =>
        ((delegate* unmanaged[Stdcall]<void*, void*, uint, void>)Slot(context, 15))(context, resource, 0);

    public static void End(void* context, void* asynchronous) =>
        ((delegate* unmanaged[Stdcall]<void*, void*, void>)Slot(context, 28))(context, asynchronous);

    public static int GetData(void* context, void* asynchronous) =>
        ((delegate* unmanaged[Stdcall]<void*, void*, void*, uint, uint, int>)Slot(context, 29))(
            context,
            asynchronous,
            null,
            0,
            0
        );

    public static void CopyResource(void* context, void* destination, void* source) =>
        ((delegate* unmanaged[Stdcall]<void*, void*, void*, void>)Slot(context, 47))(context, destination, source);

    public static void Flush(void* context) => ((delegate* unmanaged[Stdcall]<void*, void>)Slot(context, 111))(context);
}
