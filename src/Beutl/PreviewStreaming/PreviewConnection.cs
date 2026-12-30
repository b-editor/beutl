using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Beutl.Api;

namespace Beutl.PreviewStreaming;

// The end of a stream that asks for it and receives it, as a phone does. told gets the offer (as Answer), the candidates and the states of
// the connection, and received the RTP packets of the video (true) and of the sound. Both are called on threads of the native library,
// which must neither wait nor call this, and never again once Dispose has returned.
internal sealed class PreviewConnection : IDisposable
{
    private static readonly ConcurrentDictionary<long, PreviewConnection> s_connections = new();
    private static readonly PreviewNative.EventCallback s_eventCallback = OnNativeEvent;
    private static readonly PreviewNative.PacketCallback s_packetCallback = OnNativePacket;
    private static long s_nextToken;

    private readonly Action<PreviewTransportEventKind, string, string> _told;
    private readonly Action<bool, byte[]> _received;
    private readonly long _token = Interlocked.Increment(ref s_nextToken);
    private readonly object _gate = new();
    private IntPtr _handle;

    public PreviewConnection(
        IEnumerable<PreviewIceServer> servers, bool relayOnly, Action<PreviewTransportEventKind, string, string> told, Action<bool, byte[]> received)
    {
        _told = told;
        _received = received;
        s_connections[_token] = this;
        PreviewNative.IceServer[] ice = PreviewNative.Describe(servers);
        _handle = PreviewNative.Offer(hdr: 0, relayOnly ? 1 : 0, ice, ice.Length, _token, s_eventCallback, s_packetCallback);
        if (_handle != IntPtr.Zero) return;

        s_connections.TryRemove(_token, out _);
        throw new InvalidOperationException($"No preview stream can be asked for: {PreviewNative.ReadError()}");
    }

    // False when the other end's answer or candidate cannot be used.
    public bool Answer(string sdp)
    {
        lock (_gate) return _handle != IntPtr.Zero && PreviewNative.Answer(_handle, sdp) == 0;
    }

    public bool AddCandidate(string candidate, string mid)
    {
        lock (_gate) return _handle != IntPtr.Zero && PreviewNative.Candidate(_handle, candidate, mid) == 0;
    }

    // Tells the sender something of a track in an RTCP packet.
    public void Report(bool video, byte[] packet)
    {
        lock (_gate)
        {
            // One that is not connected any more tells so itself.
            if (_handle != IntPtr.Zero) _ = PreviewNative.Report(_handle, video ? 1 : 0, packet, packet.Length);
        }
    }

    private static void OnNativeEvent(long token, int kind, IntPtr value, IntPtr mid)
    {
        if (s_connections.TryGetValue(token, out PreviewConnection? connection))
            connection._told((PreviewTransportEventKind)kind, Marshal.PtrToStringUTF8(value) ?? "", Marshal.PtrToStringUTF8(mid) ?? "");
    }

    private static void OnNativePacket(long token, int video, IntPtr data, int size)
    {
        if (size <= 0 || !s_connections.TryGetValue(token, out PreviewConnection? connection)) return;

        byte[] packet = new byte[size];
        Marshal.Copy(data, packet, 0, size);
        connection._received(video != 0, packet);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return;

            s_connections.TryRemove(_token, out _);
            PreviewNative.Delete(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
