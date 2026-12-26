using System.Threading.Channels;
using Beutl.RemoteControl;

namespace Beutl.PreviewStreaming;

// Remote control frames on a viewer's negotiated beutl-control DataChannel (ID 1). The phone moves its remote control
// session here while it shows the preview; the frames stay sealed end to end, as on the relay.
internal sealed partial class MobilePreviewServer
{
    private readonly Dictionary<string, PreviewControlTransport> _controls = [];

    // A viewer sent the first control frame on its current peer. The handler takes ownership of the transport.
    internal event Action<IRemoteTransport>? ControlTransportOpened;

    private void OnControlMessage(string id, string connectionId, string frame)
    {
        PreviewControlTransport? opened = null;
        lock (_gate)
        {
            if (
                !_controls.TryGetValue(id, out var transport)
                || transport.ConnectionId != connectionId
                || transport.IsClosed
            )
            {
                transport?.Complete();
                _controls[id] = opened = transport = new PreviewControlTransport(this, id, connectionId);
            }
            transport.Deliver(frame);
        }
        if (opened is null)
            return;
        if (ControlTransportOpened is { } handler)
            handler(opened);
        else
            _ = opened.DisposeAsync().AsTask();
    }

    // The viewer's peer or its control channel ended.
    private void EndControl(string id)
    {
        PreviewControlTransport? transport;
        lock (_gate)
            _controls.Remove(id, out transport);
        transport?.Complete();
    }

    private void EndAllControls()
    {
        PreviewControlTransport[] controls;
        lock (_gate)
        {
            controls = [.. _controls.Values];
            _controls.Clear();
        }
        foreach (var control in controls)
            control.Complete();
    }

    private void SendControl(PreviewControlTransport transport, string frame)
    {
        PreviewTransport? peers;
        lock (_gate)
        {
            if (!_controls.TryGetValue(transport.ViewerId, out var current) || current != transport)
                throw new IOException("The control channel is closed.");
            peers = _transport;
        }
        if (peers is null || !peers.SendControl(transport.ViewerId, transport.ConnectionId, frame))
        {
            // A new offer may have replaced the channel meanwhile; end only this transport, never its successor.
            ForgetControl(transport);
            transport.Complete();
            throw new IOException("The control channel is closed.");
        }
    }

    private void ForgetControl(PreviewControlTransport transport)
    {
        lock (_gate)
            if (_controls.TryGetValue(transport.ViewerId, out var current) && current == transport)
                _controls.Remove(transport.ViewerId);
    }

    private sealed class PreviewControlTransport(MobilePreviewServer owner, string viewerId, string connectionId)
        : IRemoteTransport
    {
        private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>(
            new UnboundedChannelOptions { SingleReader = true }
        );
        private int _closed;

        internal string ViewerId { get; } = viewerId;

        internal string ConnectionId { get; } = connectionId;

        internal bool IsClosed => Volatile.Read(ref _closed) != 0;

        public bool IsDirect => true;

        internal void Deliver(string frame) => _incoming.Writer.TryWrite(frame);

        internal void Complete()
        {
            Interlocked.Exchange(ref _closed, 1);
            _incoming.Writer.TryComplete();
        }

        public ValueTask SendAsync(string frame, CancellationToken cancellationToken)
        {
            if (IsClosed)
                throw new IOException("The control channel is closed.");
            owner.SendControl(this, frame);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public ValueTask DisposeAsync()
        {
            Complete();
            owner.ForgetControl(this);
            return ValueTask.CompletedTask;
        }
    }
}
