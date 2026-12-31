using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Tmds.DBus.Protocol;

namespace Beutl.Services.ExportNotifications;

// Linux: the notifications of the desktop. In a Flatpak they go through its portal, which needs no right of its own and knows Beutl
// by the sandbox. Outside one the portal does not know the app, and the service of the desktop takes them.
[SupportedOSPlatform("linux")]
[ExcludeFromCodeCoverage(Justification = "Needs a session bus with a desktop behind it.")]
internal sealed class LinuxNotifier : ISystemNotifier
{
    private const string Service = "org.freedesktop.Notifications";
    private const string ServicePath = "/org/freedesktop/Notifications";
    private const string Portal = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string PortalInterface = "org.freedesktop.portal.Notification";
    private const string OpenAction = "open";
    private const string ButtonAction = "button";
    private static readonly TimeSpan s_replyTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = Log.CreateLogger<LinuxNotifier>();
    private readonly bool _isSandboxed = File.Exists("/.flatpak-info");
    private readonly SemaphoreSlim _connecting = new(1);
    // The numbers that the service gave.
    private readonly Dictionary<uint, string> _shown = [];
    private DBusConnection? _connection;

    public event Action<SystemNotificationClick>? Clicked;

    // Nobody is asked here.
    public Task PrepareAsync() => Task.CompletedTask;

    // Desktops do not tell.
    public Task<bool> IsTurnedOffAsync() => Task.FromResult(false);

    public void OpenSettings()
    {
    }

    public async Task ShowAsync(SystemNotification notification)
    {
        DBusConnection connection = await ConnectAsync().ConfigureAwait(false);
        if (_isSandboxed)
        {
            await connection.CallMethodAsync(CreatePortalMessage(connection, notification)).WaitAsync(s_replyTimeout).ConfigureAwait(false);
            return;
        }

        uint number = await connection.CallMethodAsync(
            CreateMessage(connection, notification), static (message, _) => message.GetBodyReader().ReadUInt32())
            .WaitAsync(s_replyTimeout).ConfigureAwait(false);
        lock (_shown) _shown[number] = notification.Id;
    }

    // The clicks come over the connection that showed the notification, so there is one for as long as Beutl runs.
    private async Task<DBusConnection> ConnectAsync()
    {
        await _connecting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_connection is not null) return _connection;
            if (DBusAddress.Session is not { Length: > 0 } address) throw new InvalidOperationException("The address of the bus is not known.");

            var connection = new DBusConnection(address);
            try
            {
                await connection.ConnectAsync().AsTask().WaitAsync(s_replyTimeout).ConfigureAwait(false);
                await ListenAsync(connection).WaitAsync(s_replyTimeout).ConfigureAwait(false);
            }
            catch
            {
                connection.Dispose();
                throw;
            }

            return _connection = connection;
        }
        finally
        {
            _connecting.Release();
        }
    }

    private async Task ListenAsync(DBusConnection connection)
    {
        if (_isSandboxed)
        {
            await connection.AddMatchAsync(
                new MatchRule { Type = MessageType.Signal, Interface = PortalInterface, Member = "ActionInvoked", Path = PortalPath },
                static (message, _) =>
                {
                    Reader reader = message.GetBodyReader();
                    return (Id: reader.ReadString(), Action: reader.ReadString());
                },
                notice =>
                {
                    if (notice.HasValue) Click(notice.Value.Id, notice.Value.Action);
                }, false, ObserverFlags.None).ConfigureAwait(false);
            return;
        }

        await connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = Service, Member = "ActionInvoked", Path = ServicePath },
            static (message, _) =>
            {
                Reader reader = message.GetBodyReader();
                return (Number: reader.ReadUInt32(), Action: reader.ReadString());
            },
            notice =>
            {
                if (notice.HasValue)
                {
                    string? id;
                    // Those of other apps are heard of too.
                    lock (_shown) id = _shown.GetValueOrDefault(notice.Value.Number);
                    if (id is not null) Click(id, notice.Value.Action);
                }
            }, false, ObserverFlags.None).ConfigureAwait(false);
    }

    private void Click(string id, string action)
    {
        try
        {
            Clicked?.Invoke(new SystemNotificationClick(id, action == ButtonAction));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A click on a notification was lost.");
        }
    }

    // https://specifications.freedesktop.org/notification-spec/latest/protocol.html
    private static MessageBuffer CreateMessage(DBusConnection connection, SystemNotification notification)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, ServicePath, Service, "Notify", signature: "susssasa{sv}i");
        writer.WriteString("Beutl");
        writer.WriteUInt32(0);
        writer.WriteString("");
        writer.WriteString(notification.Title);
        writer.WriteString(EscapeMarkup(notification.Body));
        // The one named "default" is for a click on the notification itself, whose text no desktop shows.
        string[] actions = notification.Button is { } button ? ["default", notification.Title, ButtonAction, button] : ["default", notification.Title];
        writer.WriteArray(actions);
        var hints = new Dictionary<string, VariantValue> { ["desktop-entry"] = "beutl" };
        if (notification.Picture is { } picture) hints["image-path"] = new Uri(picture).AbsoluteUri;
        writer.WriteDictionary(hints);
        // As long as the desktop does by itself.
        writer.WriteInt32(-1);
        return writer.CreateMessage();
    }

    // The body can have markup.
    private static string EscapeMarkup(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.Notification.html
    private static MessageBuffer CreatePortalMessage(DBusConnection connection, SystemNotification notification)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Portal, PortalPath, PortalInterface, "AddNotification", signature: "sa{sv}");
        writer.WriteString(notification.Id);
        var fields = new Dictionary<string, VariantValue>
        {
            ["title"] = notification.Title,
            ["body"] = notification.Body,
            ["default-action"] = OpenAction,
        };
        if (notification.Button is { } button)
        {
            fields["buttons"] = new Array<Dict<string, VariantValue>>
            {
                new() { ["label"] = button, ["action"] = ButtonAction },
            };
        }

        writer.WriteDictionary(fields);
        return writer.CreateMessage();
    }
}
