using System.Text.Json;
using System.Threading.Channels;

namespace Beutl.RemoteControl;

// Carries frames between two devices: a Beutl Web relay route or a WebRTC DataChannel. Each frame is one JSON
// object as text. A transport delivers frames in order, or ends; it never reorders or drops a frame silently.
public interface IRemoteTransport : IAsyncDisposable
{
    // True for a direct transport such as a WebRTC DataChannel, false for the Beutl Web relay.
    bool IsDirect => false;

    ValueTask SendAsync(string frame, CancellationToken cancellationToken);

    // Returns null once the transport has closed.
    ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken);
}

internal static class RemoteFrames
{
    internal static ValueTask SendAsync(
        IRemoteTransport transport,
        RemoteFrame frame,
        CancellationToken cancellationToken
    ) => transport.SendAsync(JsonSerializer.Serialize(frame, RemoteJson.Options), cancellationToken);

    internal static async Task<RemoteFrame> ReceiveAsync(
        IRemoteTransport transport,
        CancellationToken cancellationToken
    )
    {
        string text = await transport.ReceiveAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new RemoteProtocolException("The transport closed during the handshake.");
        return Parse(text);
    }

    internal static RemoteFrame Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<RemoteFrame>(text, RemoteJson.Options)
                ?? throw new RemoteProtocolException("A frame is empty.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new RemoteProtocolException("A frame is malformed.", ex);
        }
    }
}

// A transport after the handshake: session messages go in, sealed frames go out. One writer task seals and sends
// in the order messages were posted, so posting never blocks the caller.
internal sealed class RemoteLink : IAsyncDisposable
{
    private readonly IRemoteTransport _transport;
    private readonly RemoteCipher _cipher;
    private readonly Channel<RemoteSessionMessage> _outgoing = Channel.CreateUnbounded<RemoteSessionMessage>(
        new UnboundedChannelOptions { SingleReader = true }
    );
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _writer;
    private int _disposed;

    internal RemoteLink(IRemoteTransport transport, RemoteCipher cipher)
    {
        _transport = transport;
        _cipher = cipher;
        _writer = WriteAsync();
    }

    internal void Post(RemoteSessionMessage message) => _outgoing.Writer.TryWrite(message);

    internal bool IsDirect => _transport.IsDirect;

    // Returns null once the link has ended, whichever side ended it. A frame that fails to open ends the link.
    internal async ValueTask<RemoteSessionMessage?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        try
        {
            string? text = await _transport.ReceiveAsync(linked.Token).ConfigureAwait(false);
            if (text is null)
                return null;
            if (RemoteFrames.Parse(text) is not RemoteSealedFrame frame)
                throw new RemoteProtocolException("Expected a sealed frame.");
            return _cipher.Open(frame);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (var message in _outgoing.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
                await RemoteFrames.SendAsync(_transport, _cipher.Seal(message), _stop.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A failed send ends the link; the reader sees it end and the session resumes on another link.
        }
        finally
        {
            _stop.Cancel();
        }
    }

    // Sends what is already posted, waiting at most flushTimeout, then closes the transport.
    internal async Task CloseAsync(TimeSpan flushTimeout)
    {
        _outgoing.Writer.TryComplete();
        try
        {
            await _writer.WaitAsync(flushTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _outgoing.Writer.TryComplete();
        _stop.Cancel();
        await _writer.ConfigureAwait(false);
        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _cipher.Dispose();
        }
    }

    // A failed handshake owns the link once there is one, and only the transport before that.
    internal static async Task DisposeEitherAsync(RemoteLink? link, IRemoteTransport transport)
    {
        if (link is not null)
            await link.DisposeAsync().ConfigureAwait(false);
        else
            await transport.DisposeAsync().ConfigureAwait(false);
    }
}
