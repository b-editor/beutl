namespace Beutl.RemoteControl;

// Connects two computers that do not reach each other at an address, such as those behind the routers of two homes. Each one finds out how
// it can be reached from outside, and then both try at the same time, which their routers let through. Nothing passes a server.
public interface IRemotePeers
{
    // For the computer that begins.
    Task<IRemotePeer> OfferAsync(CancellationToken cancellationToken);

    // For the other one, which has got the description of the first.
    Task<IRemotePeer> AnswerAsync(string offer, CancellationToken cancellationToken);
}

// One end of such a connection. Any method may throw an IOException when it cannot come about.
public interface IRemotePeer : IAsyncDisposable
{
    // How this computer can be reached, for the other one.
    string Description { get; }

    // The bytes between the two, once they have found each other. answer is the description of the other one, for the computer that has
    // begun. The stream owns this end from then on.
    Task<Stream> ConnectAsync(string? answer, CancellationToken cancellationToken);
}
