using System.Threading.Channels;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

// Two connected ends of an ordered, lossless transport. Closing either end ends both, like a dropped connection.
internal sealed class MemoryTransport : IRemoteTransport
{
    private readonly Channel<string> _incoming;
    private readonly Channel<string> _outgoing;
    private int _closed;

    private MemoryTransport(Channel<string> incoming, Channel<string> outgoing)
    {
        _incoming = incoming;
        _outgoing = outgoing;
    }

    // Rewrites each outgoing frame, to tamper with or record traffic.
    public Func<string, string>? OnSend { get; set; }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public static (MemoryTransport Client, MemoryTransport Host) CreatePair()
    {
        var toHost = Channel.CreateUnbounded<string>();
        var toClient = Channel.CreateUnbounded<string>();
        return (new MemoryTransport(toClient, toHost), new MemoryTransport(toHost, toClient));
    }

    public async ValueTask SendAsync(string frame, CancellationToken cancellationToken)
    {
        if (IsClosed)
            throw new IOException("The transport is closed.");
        try
        {
            await _outgoing.Writer.WriteAsync(OnSend?.Invoke(frame) ?? frame, cancellationToken);
        }
        catch (ChannelClosedException ex)
        {
            throw new IOException("The transport is closed.", ex);
        }
    }

    public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _incoming.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    // Drops the connection in both directions, discarding frames still in flight.
    public void Drop()
    {
        Interlocked.Exchange(ref _closed, 1);
        _outgoing.Writer.TryComplete();
        _incoming.Writer.TryComplete();
        while (_incoming.Reader.TryRead(out _)) { }
        while (_outgoing.Reader.TryRead(out _)) { }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _closed, 1);
        _outgoing.Writer.TryComplete();
        _incoming.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
