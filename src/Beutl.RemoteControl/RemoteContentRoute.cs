using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Beutl.RemoteControl;

// How two computers reach each other directly.
internal enum RemoteContentWay
{
    HostListens,
    ClientListens,
    // Neither has an address for the other one (IRemotePeers).
    Peers,
}

// Connects two computers that agreed on it over the session: one of them listens, and the other one tries all of its
// addresses at once. That reaches a computer in the same network or in the same VPN.
internal sealed class RemoteContentRoute
{
    private const int MaxAddresses = 32;
    private const int MaxVisitors = 64;
    // For one direction. Within a network an answer takes milliseconds, and in a VPN rarely more than a second.
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromMilliseconds(500);

    // Tests stay on this computer, where no firewall asks its user about them, and put themselves between the two ends.
    internal IPAddress? OnlyAddress { get; init; }

    internal bool CanDial { get; init; } = true;

    internal Func<Stream, Stream> Wrap { get; init; } = static stream => stream;

    internal TimeSpan DialTimeout { get; init; } = s_timeout;

    // For the client. The host first has to tell where it listens, and waits for longer.
    internal TimeSpan ListenTimeout { get; init; } = s_timeout;

    // For two computers without an address for each other. Most find each other within a second.
    internal TimeSpan PeerTimeout { get; init; } = TimeSpan.FromSeconds(8);

    // For how long nothing else is tried first between two that have found each other without an address.
    internal TimeSpan PeersMemory { get; init; } = TimeSpan.FromMinutes(10);

    // Windows asks its user before anyone may connect to a program, and macOS before a program connects to another computer
    // in the network. So Windows connects and a Mac listens. Between two of them the question comes up on the client, which
    // is the computer that the user is at.
    internal static bool HostListensFirst(bool isClientWindows, string hostPlatform)
        => hostPlatform.StartsWith("macOS", StringComparison.Ordinal)
            || (isClientWindows && !hostPlatform.StartsWith("Windows", StringComparison.Ordinal));

    // Throws a Win32Exception, such as a SocketException, when this computer cannot listen.
    internal Listener Listen() => new(OnlyAddress, Wrap);

    internal static IReadOnlyList<string> GetAddresses()
        => [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus != OperationalStatus.Down && network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            // A link-local address means nothing without the network of the computer that it is on.
            .Where(address => !address.IsIPv6LinkLocal && !IPAddress.IsLoopback(address))
            .OrderBy(address => address.AddressFamily)
            .Take(MaxAddresses)
            .Select(address => address.ToString())];

    private static long? GetLinkSpeed(Socket socket)
    {
        try
        {
            IPAddress address = ((IPEndPoint)socket.LocalEndPoint!).Address;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(network => network.GetIPProperties().UnicastAddresses.Any(unicast => unicast.Address.Equals(address)))
                ?.Speed is > 0 and var speed ? speed : null;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or SocketException or ObjectDisposedException)
        {
            return null;
        }
    }

    // Null when none of the addresses leads to the other computer.
    internal async Task<RemoteContentStream?> DialAsync(IReadOnlyList<string> addresses, int port, RemoteContentSecret secret, bool isHost,
        CancellationToken cancellationToken)
    {
        if (!CanDial || port is < IPEndPoint.MinPort + 1 or > IPEndPoint.MaxPort) return null;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ending.CancelAfter(DialTimeout);
        var race = new Race(secret, isHost, Wrap, ending);
        var attempts = new List<Task>();
        foreach (string text in addresses.Take(MaxAddresses))
        {
            if (IPAddress.TryParse(text, out IPAddress? address)) attempts.Add(DialAsync(address, port, race));
        }
        await Task.WhenAll(attempts).ConfigureAwait(false);
        return await race.EndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DialAsync(IPAddress address, int port, Race race)
    {
        while (!race.Token.IsCancellationRequested)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(new IPEndPoint(address, port), race.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                socket?.Dispose();
                // macOS refuses at once for as long as its user has not said that the program may use the local network.
                if (!OperatingSystem.IsMacOS() || ex is not SocketException { SocketErrorCode: SocketError.HostUnreachable }) return;
                await Task.Delay(s_retryDelay, race.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }
            await race.EnterAsync(socket, isDialer: true).ConfigureAwait(false);
            return;
        }
    }

    // Null when the two do not find each other within the time. Takes ownership of the peer.
    internal async Task<RemoteContentStream?> MeetAsync(IRemotePeer peer, string? answer, RemoteContentSecret secret, bool isHost, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ending.CancelAfter(timeout);
        var race = new Race(secret, isHost, Wrap, ending);
        try
        {
            await race.EnterAsync(await peer.ConnectAsync(answer, race.Token).ConfigureAwait(false), isDialer: !isHost).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            await peer.DisposeAsync().ConfigureAwait(false);
        }
        return await race.EndAsync(cancellationToken).ConfigureAwait(false);
    }

    internal sealed class Listener : IDisposable
    {
        private readonly Socket _socket;
        private readonly Func<Stream, Stream> _wrap;

        internal Listener(IPAddress? address, Func<Stream, Stream> wrap)
        {
            _wrap = wrap;
            bool isDual = address is null && Socket.OSSupportsIPv6;
            address ??= isDual ? IPAddress.IPv6Any : IPAddress.Any;
            _socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (isDual) _socket.DualMode = true;
                _socket.Bind(new IPEndPoint(address, 0));
                _socket.Listen(MaxVisitors);
                Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
                Addresses = address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Any) ? GetAddresses() : [address.ToString()];
            }
            catch
            {
                _socket.Dispose();
                throw;
            }
        }

        internal IReadOnlyList<string> Addresses { get; }

        internal int Port { get; }

        // Waits for the other computer. Null when it has not come within the time, which starts now.
        internal async Task<RemoteContentStream?> AcceptAsync(RemoteContentSecret secret, bool isHost, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ending.CancelAfter(timeout);
            var race = new Race(secret, isHost, _wrap, ending);
            // Anyone in the network can connect, and gets no further without the secret.
            using var visitors = new SemaphoreSlim(MaxVisitors);
            var visits = new List<Task>();
            try
            {
                while (true)
                {
                    await visitors.WaitAsync(race.Token).ConfigureAwait(false);
                    Socket socket = await _socket.AcceptAsync(race.Token).ConfigureAwait(false);
                    visits.RemoveAll(visit => visit.IsCompleted);
                    visits.Add(VisitAsync(socket));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
            await Task.WhenAll(visits).ConfigureAwait(false);
            return await race.EndAsync(cancellationToken).ConfigureAwait(false);

            async Task VisitAsync(Socket socket)
            {
                await race.EnterAsync(socket, isDialer: false).ConfigureAwait(false);
                visitors.Release();
            }
        }

        public void Dispose() => _socket.Dispose();
    }

    // Several connections between the two computers can come about at once. The host shows on each that it knows the secret.
    // The client answers on the first one only, so both know which one it is. The others end with ending.
    private sealed class Race(RemoteContentSecret secret, bool isHost, Func<Stream, Stream> wrap, CancellationTokenSource ending)
    {
        private int _isAnswered;
        private RemoteContentStream? _winner;

        internal CancellationToken Token => ending.Token;

        // Once everyone who took part has ended.
        internal async Task<RemoteContentStream?> EndAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested && _winner is not null) await _winner.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return _winner;
        }

        internal async Task EnterAsync(Socket socket, bool isDialer)
        {
            try
            {
                Prepare(socket);
                await EnterAsync(new NetworkStream(socket, ownsSocket: true), isDialer, () => GetLinkSpeed(socket)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // It has gone again.
                socket.Dispose();
            }
        }

        // Takes ownership of the stream.
        internal async Task EnterAsync(Stream network, bool isDialer, Func<long?>? getLinkSpeed = null)
        {
            RemoteContentStream? stream = null;
            try
            {
                stream = isDialer
                    ? await RemoteContentStream.DialAsync(wrap(network), secret, isHost, Token).ConfigureAwait(false)
                    : await RemoteContentStream.AcceptAsync(wrap(network), secret, isHost, Token).ConfigureAwait(false);
                if (isHost) await stream.SendAsync(RemoteContentRecord.Ready, default, Token).ConfigureAwait(false);
                if (await stream.ReceiveAsync(Token).ConfigureAwait(false) is not (RemoteContentRecord.Ready, _)) return;
                if (Interlocked.Exchange(ref _isAnswered, 1) != 0) return;
                if (!isHost)
                {
                    await stream.SendAsync(RemoteContentRecord.Ready, default, Token).ConfigureAwait(false);
                    stream.LinkSpeed = getLinkSpeed?.Invoke();
                }
                (_winner, stream) = (stream, null);
                await ending.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or RemoteProtocolException)
            {
                // Not the other computer, or it answers on another connection.
            }
            finally
            {
                if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            }
        }

        private static void Prepare(Socket socket)
        {
            socket.NoDelay = true;
            // A computer that is gone without a word, as when its cable is pulled, is noticed within half a minute.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 4);
        }
    }
}
