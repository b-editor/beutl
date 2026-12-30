using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Text;
using Beutl.Api;
using Beutl.PreviewStreaming;
using Beutl.RemoteControl;

namespace Beutl.Services;

// Connects two computers with WebRTC, as the preview does, for the contents of files. Never over a relay, which such an amount would cost
// its owner money (native/libdatachannel/channel.cpp).
internal sealed class WebRtcPeers : IRemotePeers
{
    // A STUN server that does not answer would hold up the others for much longer.
    private static readonly TimeSpan s_search = TimeSpan.FromSeconds(2);

    // For tests.
    internal IReadOnlyList<PreviewIceServer> Servers { get; init; } = PreviewIceServer.Direct;

    public Task<IRemotePeer> OfferAsync(CancellationToken cancellationToken) => CreateAsync(offer: null, cancellationToken);

    public Task<IRemotePeer> AnswerAsync(string offer, CancellationToken cancellationToken) => CreateAsync(offer, cancellationToken);

    private async Task<IRemotePeer> CreateAsync(string? offer, CancellationToken cancellationToken)
    {
        var peer = new Peer(offer, Servers);
        try
        {
            await peer.SearchAsync(s_search, cancellationToken).ConfigureAwait(false);
            return peer;
        }
        catch
        {
            await peer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static class Native
    {
        private const string Library = "BeutlDataChannel";

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void EventCallback(long token, Event kind);

        // This one may wait.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal unsafe delegate void BytesCallback(long token, byte* data, int size);

        internal enum Event
        {
            Described = 1,
            Opened = 2,
            HasRoom = 3,
            Ended = 4,
        }

        [DllImport(Library, EntryPoint = "beutl_channel_create", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Create([MarshalAs(UnmanagedType.LPUTF8Str)] string? offer, [In] PreviewNative.IceServer[] servers, int count, long token,
            EventCallback callback, BytesCallback bytes);

        [DllImport(Library, EntryPoint = "beutl_channel_description", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetDescription(IntPtr channel, [Out] byte[] buffer, int size);

        [DllImport(Library, EntryPoint = "beutl_channel_answer", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Answer(IntPtr channel, [MarshalAs(UnmanagedType.LPUTF8Str)] string answer);

        [DllImport(Library, EntryPoint = "beutl_channel_send", CallingConvention = CallingConvention.Cdecl)]
        internal static extern unsafe long Send(IntPtr channel, byte* data, int size);

        [DllImport(Library, EntryPoint = "beutl_channel_delete", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Delete(IntPtr channel);
    }

    private sealed class Peer : IRemotePeer
    {
        internal const int MaxMessage = 64 * 1024;
        // What waits here to be read, and what waits in the library to be sent.
        private const int MaxReceived = 4 * 1024 * 1024;
        private const int MaxWaiting = 1024 * 1024;
        private const int MaxDescriptionLength = 64 * 1024;
        private static readonly ConcurrentDictionary<long, Peer> s_peers = new();
        private static readonly Native.EventCallback s_onEvent = OnEvent;
        private static readonly unsafe Native.BytesCallback s_onBytes = OnBytes;
        private static long s_nextToken;

        private readonly long _token = Interlocked.Increment(ref s_nextToken);
        private readonly object _gate = new();
        private readonly TaskCompletionSource _described = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _ended = new();
        private readonly Pipe _received = new(new PipeOptions(pauseWriterThreshold: MaxReceived, resumeWriterThreshold: MaxReceived / 2, useSynchronizationContext: false));
        private TaskCompletionSource _room = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IntPtr _handle;
        // Under _received.
        private bool _isOver;

        public Peer(string? offer, IEnumerable<PreviewIceServer> servers)
        {
            PreviewNative.IceServer[] ice = PreviewNative.Describe(servers);
            unsafe
            {
                s_peers[_token] = this;
                try { _handle = Native.Create(offer, ice, ice.Length, _token, s_onEvent, s_onBytes); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { throw Fail(ex.Message, ex); }
            }
            if (_handle == IntPtr.Zero) throw Fail(PreviewNative.ReadError());

            IOException Fail(string? reason, Exception? cause = null)
            {
                s_peers.TryRemove(_token, out _);
                return new IOException($"This computer cannot be reached: {reason}", cause);
            }
        }

        public string Description { get; private set; } = "";

        // Until all candidates of this computer are known, or the time is over.
        public async Task SearchAsync(TimeSpan time, CancellationToken cancellationToken)
        {
            await Task.WhenAny(_described.Task, Task.Delay(time, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            byte[] buffer = new byte[MaxDescriptionLength];
            int length;
            lock (_gate) length = Native.GetDescription(_handle, buffer, buffer.Length);
            if (length is <= 0 or > MaxDescriptionLength) throw new IOException("This computer does not know how it can be reached.");
            Description = Encoding.UTF8.GetString(buffer, 0, length);
        }

        public async Task<Stream> ConnectAsync(string? answer, CancellationToken cancellationToken)
        {
            if (answer is not null)
            {
                lock (_gate)
                {
                    if (_handle == IntPtr.Zero || Native.Answer(_handle, answer) != 0)
                        throw new IOException($"The other computer cannot be reached: {PreviewNative.ReadError()}");
                }
            }
            await _opened.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new PeerStream(this);
        }

        private static void OnEvent(long token, Native.Event kind)
        {
            if (!s_peers.TryGetValue(token, out Peer? peer)) return;
            switch (kind)
            {
                case Native.Event.Described: peer._described.TrySetResult(); break;
                case Native.Event.Opened: peer._opened.TrySetResult(); break;
                case Native.Event.HasRoom: Volatile.Read(ref peer._room).TrySetResult(); break;
                case Native.Event.Ended: peer.End(); break;
            }
        }

        // What has arrived can still be read.
        private void End()
        {
            lock (_received)
            {
                if (_isOver) return;

                _isOver = true;
                _received.Writer.Complete();
            }

            _opened.TrySetException(new IOException("The two computers do not find each other."));
            // Nobody may be waiting for it.
            _ = _opened.Task.Exception;
            _ = _ended.CancelAsync();
        }

        private static unsafe void OnBytes(long token, byte* data, int size)
        {
            if (!s_peers.TryGetValue(token, out Peer? peer)) return;

            ValueTask<FlushResult> flushing;
            lock (peer._received)
            {
                if (peer._isOver) return;

                peer._received.Writer.Write(new ReadOnlySpan<byte>(data, size));
                flushing = peer._received.Writer.FlushAsync();
            }

            // The other computer waits once this one does not keep up.
            if (!flushing.IsCompleted) flushing.AsTask().GetAwaiter().GetResult();
        }

        // One at a time.
        public async ValueTask SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            Volatile.Write(ref _room, new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Send(bytes.Span) is var waiting && waiting < 0) throw new IOException("The other computer is not connected any more.");
            if (waiting <= MaxWaiting) return;

            using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);
            try { await _room.Task.WaitAsync(ending.Token).ConfigureAwait(false); }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("The other computer is not connected any more.", ex);
            }
        }

        private unsafe long Send(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                if (_handle == IntPtr.Zero) return -1;
                fixed (byte* data = bytes) return Native.Send(_handle, data, bytes.Length);
            }
        }

        public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            => _received.Reader.AsStream(leaveOpen: true).ReadAsync(buffer, cancellationToken);

        // Nothing may be receiving any more.
        public async ValueTask DisposeAsync()
        {
            IntPtr handle;
            lock (_gate) (handle, _handle) = (_handle, IntPtr.Zero);
            if (handle == IntPtr.Zero) return;

            // Lets a callback go that waits for a reader.
            await _received.Reader.CompleteAsync().ConfigureAwait(false);
            await Task.Run(() => Native.Delete(handle)).ConfigureAwait(false);
            s_peers.TryRemove(_token, out _);
            End();
        }
    }

    private sealed class PeerStream(Peer peer) : Stream
    {
        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => peer.ReceiveAsync(buffer, cancellationToken);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            for (int size; buffer.Length > 0; buffer = buffer[size..])
            {
                size = Math.Min(buffer.Length, Peer.MaxMessage);
                await peer.SendAsync(buffer[..size], cancellationToken).ConfigureAwait(false);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override ValueTask DisposeAsync() => peer.DisposeAsync();
    }
}
