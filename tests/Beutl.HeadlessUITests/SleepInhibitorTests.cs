using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Beutl.Services.SleepPrevention;
using Tmds.DBus.Protocol;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed partial class SleepInhibitorTests
{
    private const string Reason = "Beutl test: an export is running";

    [Test, Platform("Win"), SupportedOSPlatform("windows")]
    public async Task Windows_lists_the_request_until_it_is_disposed()
    {
        string? before = await ReadAsync("powercfg", "/requests");
        using (await SleepInhibitor.AcquireAsync(Reason))
        {
            Assert.That(IsSystemRequired(), Is.True);
            // Only an administrator may read the list, as on the CI's runner. Without it the flag above is all there is to
            // see, and that is of the whole system: it says nothing where something else keeps that awake.
            if (before is null)
                Assert.Ignore("powercfg needs an administrator.");

            Assert.That(await ReadAsync("powercfg", "/requests"), Does.Contain(Reason));
        }

        Assert.That(await ReadAsync("powercfg", "/requests"), Does.Not.Contain(Reason));

        static bool IsSystemRequired()
        {
            const int SystemExecutionState = 16;
            const uint SystemRequired = 1;
            int status = CallNtPowerInformation(SystemExecutionState, 0, 0, out uint state, sizeof(uint));
            Assert.That(status, Is.Zero);
            return (state & SystemRequired) != 0;
        }
    }

    [LibraryImport("powrprof.dll")]
    private static partial int CallNtPowerInformation(
        int informationLevel,
        nint input,
        uint inputLength,
        out uint output,
        uint outputLength
    );

    [Test, Platform("MacOSX"), SupportedOSPlatform("macos")]
    public async Task MacOS_lists_the_assertion_until_it_is_disposed()
    {
        using (await SleepInhibitor.AcquireAsync(Reason))
        {
            string[] lines = (await ReadAsync("pmset", "-g", "assertions"))!.Split('\n');
            Assert.That(
                lines,
                Has.One.Matches<string>(line =>
                    line!.Contains(Reason, StringComparison.Ordinal)
                    && line.Contains("PreventUserIdleSystemSleep", StringComparison.Ordinal)
                )
            );
        }

        Assert.That(await ReadAsync("pmset", "-g", "assertions"), Does.Not.Contain(Reason));
    }

    // What the program prints, or null where it fails.
    private static async Task<string?> ReadAsync(string fileName, params string[] arguments)
    {
        using Process process = Process.Start(
            new ProcessStartInfo(fileName, arguments) { RedirectStandardOutput = true }
        )!;
        string text = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? text : null;
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [Platform("Linux"), SupportedOSPlatform("linux")]
    public async Task Linux_asks_the_portal_and_logind_and_one_is_enough(bool hasPortal, bool hasLogind)
    {
        using var bus = await PrivateBus.StartAsync();
        using DBusConnection service = await bus.ConnectAsync();
        var portal = new FakePortal();
        var logind = new FakeLogind();
        service.AddMethodHandlers([portal, logind]);
        if (hasPortal)
            await service.RequestNameAsync("org.freedesktop.portal.Desktop");
        if (hasLogind)
            await service.RequestNameAsync("org.freedesktop.login1");

        IDisposable block = await SleepInhibitor.AcquireOnLinuxAsync(Reason, new(bus.Address, bus.Address));

        Assert.That(portal.Request, Is.EqualTo(hasPortal ? ("", 4u, Reason) : default));
        Assert.That(logind.Request, Is.EqualTo(hasLogind ? ("idle", "Beutl", Reason, "block") : default));
        await Task.Delay(100);
        Assert.That(logind.Released.IsCompleted, Is.False);
        if (hasPortal)
            Assert.That(await service.ListServicesAsync(), Does.Contain(portal.Sender));

        block.Dispose();

        if (hasLogind)
            await logind.Released.WaitAsync(TimeSpan.FromSeconds(10));
        if (hasPortal)
        {
            // The portal drops the requests of a connection that closes. Not a delayed constraint, which would block the
            // thread the connection receives on.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((await service.ListServicesAsync()).Contains(portal.Sender))
                await Task.Delay(50, timeout.Token);
        }
    }

    [Test, Platform("Linux"), SupportedOSPlatform("linux")]
    public async Task Linux_fails_where_neither_answers()
    {
        using var bus = await PrivateBus.StartAsync();
        Assert.That(
            async () => await SleepInhibitor.AcquireOnLinuxAsync(Reason, new(bus.Address, bus.Address)),
            Throws.Exception
        );
        Assert.That(
            async () => await SleepInhibitor.AcquireOnLinuxAsync(Reason, new(null, "unix:path=/nonexistent")),
            Throws.Exception
        );
    }

    private sealed class PrivateBus(Process daemon, string address) : IDisposable
    {
        public string Address => address;

        public static async Task<PrivateBus> StartAsync()
        {
            Process? daemon = null;
            try
            {
                daemon = Process.Start(
                    new ProcessStartInfo("dbus-daemon", ["--session", "--nofork", "--print-address=1"])
                    {
                        RedirectStandardOutput = true,
                    }
                );
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Ignore("dbus-daemon is not installed.");
            }

            string? address = await daemon!.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(address, Is.Not.Null.And.Not.Empty);
            return new PrivateBus(daemon, address!);
        }

        public async Task<DBusConnection> ConnectAsync()
        {
            var connection = new DBusConnection(address);
            await connection.ConnectAsync();
            return connection;
        }

        public void Dispose()
        {
            daemon.Kill();
            daemon.WaitForExit();
            daemon.Dispose();
        }
    }

    private sealed class FakePortal : IPathMethodHandler
    {
        public string Path => "/org/freedesktop/portal/desktop";

        public bool HandlesChildPaths => false;

        public (string Window, uint Flags, string Reason) Request { get; private set; }

        public string? Sender { get; private set; }

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            Assert.That(context.Request.InterfaceAsString, Is.EqualTo("org.freedesktop.portal.Inhibit"));
            Assert.That(context.Request.MemberAsString, Is.EqualTo("Inhibit"));
            Assert.That(context.Request.SignatureAsString, Is.EqualTo("sua{sv}"));
            Reader reader = context.Request.GetBodyReader();
            string window = reader.ReadString();
            uint flags = reader.ReadUInt32();
            Request = (window, flags, reader.ReadDictionaryOfStringToVariantValue()["reason"].GetString());
            Sender = context.Request.SenderAsString;

            using MessageWriter writer = context.CreateReplyWriter("o");
            writer.WriteObjectPath("/org/freedesktop/portal/desktop/request/1/1");
            context.Reply(writer.CreateMessage());
            return default;
        }
    }

    // Like logind, it hands out one end of a pipe and sees on the other when the last copy of it closes.
    private sealed class FakeLogind : IPathMethodHandler
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Path => "/org/freedesktop/login1";

        public bool HandlesChildPaths => false;

        public (string What, string Who, string Why, string Mode) Request { get; private set; }

        public Task Released => _released.Task;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            Assert.That(context.Request.InterfaceAsString, Is.EqualTo("org.freedesktop.login1.Manager"));
            Assert.That(context.Request.MemberAsString, Is.EqualTo("Inhibit"));
            Assert.That(context.Request.SignatureAsString, Is.EqualTo("ssss"));
            Reader reader = context.Request.GetBodyReader();
            Request = (reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString());

            var pipe = new AnonymousPipeServerStream(PipeDirection.In);
            using MessageWriter writer = context.CreateReplyWriter("h");
            writer.WriteHandle(pipe.ClientSafePipeHandle);
            context.Reply(writer.CreateMessage());
            _ = WaitForReleaseAsync(pipe);
            return default;
        }

        private async Task WaitForReleaseAsync(AnonymousPipeServerStream pipe)
        {
            await using (pipe)
            {
                pipe.DisposeLocalCopyOfClientHandle();
                if (await pipe.ReadAsync(new byte[1]) == 0)
                    _released.TrySetResult();
            }
        }
    }
}
