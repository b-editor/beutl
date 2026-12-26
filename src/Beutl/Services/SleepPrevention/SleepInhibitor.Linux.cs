using System.Runtime.Versioning;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace Beutl.Services.SleepPrevention;

internal static partial class SleepInhibitor
{
    private static readonly TimeSpan s_replyTimeout = TimeSpan.FromSeconds(10);

    internal readonly record struct DBusAddresses(string? Session, string? System)
    {
        internal static DBusAddresses OfThisProcess => new(DBusAddress.Session, DBusAddress.System);
    }

    // Which of the two the desktop listens to depends on it. The portal is the one a Flatpak reaches, but it answers with
    // a request even where nothing behind it knows how to keep the system awake. logind is what suspends where no desktop
    // does, and some desktops respect its inhibitors. So both are asked, and one is enough.
    [SupportedOSPlatform("linux")]
    internal static async Task<IDisposable> AcquireOnLinuxAsync(string reason, DBusAddresses addresses)
    {
        Task<IDisposable> portal = WithConnectionAsync(addresses.Session, connection =>
            InhibitThroughPortalAsync(connection, reason)
        );
        Task<IDisposable> logind = WithConnectionAsync(addresses.System, connection =>
            InhibitThroughLogindAsync(connection, reason)
        );
        try
        {
            await Task.WhenAll(portal, logind).ConfigureAwait(false);
        }
        catch (Exception ex) when (portal.IsCompletedSuccessfully || logind.IsCompletedSuccessfully)
        {
            Log.CreateLogger(typeof(SleepInhibitor))
                .LogInformation(
                    ex,
                    "Only {Service} keeps the system awake.",
                    portal.IsCompletedSuccessfully ? "the desktop portal" : "logind"
                );
        }

        return new CompositeDisposable(
            new[] { portal, logind }.Where(task => task.IsCompletedSuccessfully).Select(task => task.Result)
        );
    }

    // A connection of its own for each request: the portal takes back what a connection asked for when it closes.
    private static async Task<IDisposable> WithConnectionAsync(
        string? address,
        Func<DBusConnection, Task<IDisposable>> inhibit
    )
    {
        if (string.IsNullOrEmpty(address))
            throw new InvalidOperationException("The address of the bus is not known.");

        var connection = new DBusConnection(address);
        try
        {
            return await ConnectAndInhibitAsync().WaitAsync(s_replyTimeout).ConfigureAwait(false);
        }
        catch
        {
            // Also ends a call that timed out, and closes a descriptor that arrives with a late reply.
            connection.Dispose();
            throw;
        }

        async Task<IDisposable> ConnectAndInhibitAsync()
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            return await inhibit(connection).ConfigureAwait(false);
        }
    }

    // https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.Inhibit.html
    private static async Task<IDisposable> InhibitThroughPortalAsync(DBusConnection connection, string reason)
    {
        await connection.CallMethodAsync(CreateMessage()).ConfigureAwait(false);
        return connection;

        MessageBuffer CreateMessage()
        {
            const uint Suspend = 4;

            using MessageWriter writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.portal.Desktop",
                path: "/org/freedesktop/portal/desktop",
                @interface: "org.freedesktop.portal.Inhibit",
                member: "Inhibit",
                signature: "sua{sv}"
            );
            writer.WriteString(""); // No parent window: the request shows nothing.
            writer.WriteUInt32(Suspend);
            writer.WriteDictionary(new Dictionary<string, VariantValue> { ["reason"] = reason });
            return writer.CreateMessage();
        }
    }

    // https://systemd.io/INHIBITOR_LOCKS
    private static async Task<IDisposable> InhibitThroughLogindAsync(DBusConnection connection, string reason)
    {
        // The lock lasts as long as the descriptor is open, also without the connection.
        SafeFileHandle handle = await connection
            .CallMethodAsync(CreateMessage(), static (message, _) =>
                message.GetBodyReader().ReadHandle<SafeFileHandle>()
            )
            .ConfigureAwait(false);
        connection.Dispose();
        return handle;

        MessageBuffer CreateMessage()
        {
            using MessageWriter writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.login1",
                path: "/org/freedesktop/login1",
                @interface: "org.freedesktop.login1.Manager",
                member: "Inhibit",
                signature: "ssss"
            );
            // "idle" and not "sleep", which would also refuse a user who puts the computer to sleep.
            writer.WriteString("idle");
            writer.WriteString("Beutl");
            writer.WriteString(reason);
            writer.WriteString("block");
            return writer.CreateMessage();
        }
    }
}
