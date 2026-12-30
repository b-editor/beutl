using System.Runtime.InteropServices;
using Beutl.Api;

namespace Beutl.PreviewStreaming;

// The functions of native/libdatachannel/preview.cpp.
internal static class PreviewNative
{
    private const string Library = "BeutlDataChannel";

    [StructLayout(LayoutKind.Sequential)]
    internal struct IceServer
    {
        [MarshalAs(UnmanagedType.LPUTF8Str)] internal string Url;
        [MarshalAs(UnmanagedType.LPUTF8Str)] internal string? Username;
        [MarshalAs(UnmanagedType.LPUTF8Str)] internal string? Password;
    }

    // Called on threads of the library, which must neither wait nor call it back.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void EventCallback(long token, int kind, IntPtr value, IntPtr mid);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void PacketCallback(long token, int video, IntPtr data, int size);

    internal static IceServer[] Describe(IEnumerable<PreviewIceServer> servers) =>
    [
        .. servers.SelectMany(server => server.Urls.Select(url => new IceServer { Url = url, Username = server.Username, Password = server.Credential })),
    ];

    internal static string? ReadError() => Marshal.PtrToStringUTF8(Error());

    [DllImport(Library, EntryPoint = "beutl_rtc_create", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Create([MarshalAs(UnmanagedType.LPUTF8Str)] string sdp, int hdr, int relayOnly,
        [In] IceServer[] servers, int count, long token, EventCallback callback);

    [DllImport(Library, EntryPoint = "beutl_rtc_offer", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Offer(int hdr, int relayOnly, [In] IceServer[] servers, int count, long token, EventCallback callback, PacketCallback packet);

    [DllImport(Library, EntryPoint = "beutl_rtc_answer", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Answer(IntPtr peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp);

    [DllImport(Library, EntryPoint = "beutl_rtc_candidate", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Candidate(IntPtr peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string candidate, [MarshalAs(UnmanagedType.LPUTF8Str)] string mid);

    [DllImport(Library, EntryPoint = "beutl_rtc_send", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Send(IntPtr peer, int video, [In] byte[] data, int size, uint timestamp);

    [DllImport(Library, EntryPoint = "beutl_rtc_report", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Report(IntPtr peer, int video, [In] byte[] data, int size);

    [DllImport(Library, EntryPoint = "beutl_rtc_control", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Control(IntPtr peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string frame);

    [DllImport(Library, EntryPoint = "beutl_rtc_playback", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Playback(IntPtr peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string state);

    [DllImport(Library, EntryPoint = "beutl_rtc_delete", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Delete(IntPtr peer);

    [DllImport(Library, EntryPoint = "beutl_rtc_error", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Error();
}
