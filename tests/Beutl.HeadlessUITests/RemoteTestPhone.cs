using System.Threading.Channels;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.RemoteControl;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// A phone talking to a RemoteControlService over an in-memory transport, for the remote control method tests.
internal static class RemoteTestPhone
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static BeutlApiApplication CreateApi() =>
        new(
            new HttpClient(),
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );

    // Trusts phone and starts the host by hand: signed out, the service keeps it stopped, and a change to the store
    // stops it again, so it starts once the service has settled.
    public static async Task StartAsync(RemoteControlService service, RemoteIdentity phone)
    {
        service.Store.Trust(
            new RemoteTrustedDevice(phone.PublicKey.Value, "iPhone", "iOS 26.2", DateTimeOffset.UtcNow)
        );
        await service.UpdateCompletion;
        service.Host.Start();
    }

    public static RemoteClient CreateClient(
        RemoteControlService service,
        RemoteIdentity phone,
        IReadOnlyList<string> capabilities,
        RemoteNotificationHandler? notifications = null
    ) =>
        new(
            phone,
            service.Host.PublicKey!,
            new RemoteClientOptions
            {
                Info = new("Beutl for iOS", "1.0"),
                Capabilities = capabilities,
                NotificationHandler = notifications,
            }
        );

    public static async Task<RemoteConnection> ConnectAsync(
        RemoteControlService service,
        RemoteClient client,
        bool direct = false
    )
    {
        var (phoneEnd, hostEnd) = MemoryTransport.Create(direct);
        _ = service.Host.AcceptAsync(hostEnd);
        return await client.ConnectAsync(phoneEnd).WaitAsync(Timeout);
    }

    private sealed class MemoryTransport(Channel<string> incoming, Channel<string> outgoing, bool isDirect)
        : IRemoteTransport
    {
        public bool IsDirect => isDirect;

        public static (MemoryTransport, MemoryTransport) Create(bool direct = false)
        {
            var a = Channel.CreateUnbounded<string>();
            var b = Channel.CreateUnbounded<string>();
            return (new MemoryTransport(a, b, direct), new MemoryTransport(b, a, direct));
        }

        public async ValueTask SendAsync(string frame, CancellationToken cancellationToken)
        {
            try
            {
                await outgoing.Writer.WriteAsync(frame, cancellationToken);
            }
            catch (ChannelClosedException ex)
            {
                throw new IOException("Closed.", ex);
            }
        }

        public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await incoming.Reader.ReadAsync(cancellationToken);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public ValueTask DisposeAsync()
        {
            incoming.Writer.TryComplete();
            outgoing.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
