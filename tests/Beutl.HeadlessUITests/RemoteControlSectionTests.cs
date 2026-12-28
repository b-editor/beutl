using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.RemoteControl;
using Beutl.RemoteControl.Tests;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// The "Control from a phone" row of the Account settings (#5521).
[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class RemoteControlSectionTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-section", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static BeutlApiApplication CreateApi()
        => new(new HttpClient(), new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig);

    [AvaloniaTest]
    public async Task The_row_asks_for_sign_in_while_signed_out()
    {
        await using var api = CreateApi();
        await using var service = new RemoteControlService(api, new NotificationService(), _directory);
        using var viewModel = new RemoteControlSectionViewModel(service, new ReactivePropertySlim<bool>(false));
        var section = new RemoteControlSection { DataContext = viewModel };
        var window = new Window { Content = section, Width = 800, Height = 400, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            ToggleSwitch toggle = section.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            Assert.That(toggle.IsEnabled, Is.False);
            Assert.That(viewModel.StatusText.Value, Is.EqualTo(SettingsStrings.RemoteControl_SignInRequired));
            HeadlessCapture.SaveIfRequested(window, nameof(RemoteControlSectionTests), "signed-out");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Opening_the_row_keeps_control_on()
    {
        await using var api = CreateApi();
        await using var service = new RemoteControlService(api, new NotificationService(), _directory);
        service.Store.SetAllowControl(true);

        using var viewModel = new RemoteControlSectionViewModel(service, new ReactivePropertySlim<bool>(true));

        Assert.That(viewModel.AllowControl.Value, Is.True);
        Assert.That(service.Store.AllowControl, Is.True);
    }

    [AvaloniaTest]
    public async Task The_switch_approvals_and_removal_act_on_the_store()
    {
        await using var api = CreateApi();
        await using var service = new RemoteControlService(api, new NotificationService(), _directory);
        using var approved = RemoteIdentity.Create();
        service.Store.Trust(new RemoteTrustedDevice(approved.PublicKey.Value, "Yuto's iPhone", "iOS 26.1", DateTimeOffset.UtcNow));
        using var viewModel = new RemoteControlSectionViewModel(service, new ReactivePropertySlim<bool>(true));
        var section = new RemoteControlSection { DataContext = viewModel };
        var window = new Window { Content = section, Width = 800, Height = 520, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            ToggleSwitch toggle = section.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            Assert.That(toggle.IsEnabled, Is.True);
            toggle.IsChecked = true;
            Assert.That(service.Store.AllowControl, Is.True);

            // Signed out, the service keeps the host stopped; start it by hand once it has settled.
            await service.UpdateCompletion;
            // An unknown phone reaches the host (here without a relay): it waits for approval in the row.
            service.Host.Start();
            using var phone = RemoteIdentity.Create();
            var (phoneEnd, hostEnd) = TransportPair.Create();
            Task accept = service.Host.AcceptAsync(hostEnd);
            var client = new RemoteClient(phone, service.Host.PublicKey!, new RemoteClientOptions { Info = new("Beutl for iOS", "1.0") });
            var refused = await Assert.ThrowsAsync<RemoteRejectedException>(() => client.ConnectAsync(phoneEnd));
            Assert.That(refused!.Reason, Is.EqualTo(RemoteRejectReason.ApprovalRequired));
            await accept;
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Pending.Count == 1);
            HeadlessTestHelpers.Render(3);
            Assert.That(section.GetVisualDescendants().OfType<Beutl.Controls.OptionsDisplayItem>().Single().IsExpanded, Is.True,
                "a waiting phone unfolds the row");

            Assert.That(viewModel.Devices.Select(d => d.Name), Is.EqualTo(new[] { "Yuto's iPhone" }));
            if (HeadlessCapture.IsRequested)
            {
                // Past the unfold animation, which runs on the wall clock.
                await Task.Delay(800);
                HeadlessTestHelpers.Render(3);
            }
            HeadlessCapture.SaveIfRequested(window, nameof(RemoteControlSectionTests), "pending-and-approved");

            Button allow = section.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, SettingsStrings.RemoteControl_Allow));
            allow.Command!.Execute(null);
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Devices.Count == 2 && viewModel.Pending.Count == 0);
            Assert.That(service.Store.IsTrusted(phone.PublicKey), Is.True);

            Button remove = section.GetVisualDescendants().OfType<Button>()
                .First(button => Equals(button.Content, SettingsStrings.RemoteControl_Remove));
            remove.Command!.Execute(null);
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Devices.Count == 1);
            Assert.That(service.Store.IsTrusted(approved.PublicKey), Is.False);
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(RemoteControlSectionTests), "after-removal");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task What_a_phone_is_called_cannot_pass_for_its_key([Values] bool isHostile)
    {
        string fake = isHostile ? "\n\n0000 0000 0000 0000\n\n" : "";
        string shownFake = isHostile ? " 0000 0000 0000 0000" : "";
        await using var stage = await AskAsync("iPhone" + fake, "iOS 26.1" + fake);
        using var viewModel = new RemoteControlSectionViewModel(stage.Service, new ReactivePropertySlim<bool>(true));

        string key = RemoteControlService.ShortFingerprint(stage.Phone.PublicKey);
        Notification question = stage.Notifications.Single();
        RemotePendingDeviceViewModel row = viewModel.Pending.Single();
        Assert.That(question.Title, Is.EqualTo(string.Format(SettingsStrings.RemoteControl_ApprovalTitle, "iPhone" + shownFake)));
        Assert.That(question.Message, Is.EqualTo(string.Format(SettingsStrings.RemoteControl_ApprovalMessage, key)));
        Assert.That(row.Name, Is.EqualTo("iPhone" + shownFake));
        Assert.That(row.Details, Is.EqualTo($"{string.Format(SettingsStrings.RemoteControl_DeviceKey, key)} · iOS 26.1{shownFake}"));
    }

    [AvaloniaTest]
    public async Task A_phone_that_asked_in_one_account_is_not_allowed_in_the_next()
    {
        await using var stage = await AskAsync("iPhone", "iOS 26.1");
        Notification question = stage.Notifications.Single();

        AccountTestSupport.SetAuthenticatedUser(stage.Api, "someone-else");
        // Before the relay of the account before has closed.
        question.Actions![0].Callback();

        Assert.That(question.CancellationToken.IsCancellationRequested, Is.True);
        await stage.Service.UpdateCompletion.WaitAsync(TestLimits.Hang);
        Assert.That(stage.Service.Store.Devices, Is.Empty);
    }

    // A phone that is not known here asks over the relay, and its question has arrived.
    private async Task<AskingPhone> AskAsync(string name, string platform)
    {
        var relay = new FakeRelay();
        var api = CreateApi();
        AccountTestSupport.SetAuthenticatedUser(api);
        var notifications = new NotificationCapture();
        var service = new RemoteControlService(api, notifications, _directory,
            connectRelay: (key, _) => relay.ConnectAsync(RemoteRelayPeer.HostRole, key, "Desktop", "Test OS"));
        service.SetAllowControl(true);
        await HeadlessTestHelpers.WaitUntilAsync(() => service.Host.Status == RemoteRelayStatus.Online);

        var phone = RemoteIdentity.Create();
        var phoneRelay = new RemoteRelayClient(await relay.ConnectAsync("client", phone.PublicKey, name, platform));
        _ = phoneRelay.Start();
        var stage = new AskingPhone(relay, api, notifications, service, phone, phoneRelay);
        await HeadlessTestHelpers.WaitUntilAsync(() => service.Host.OnlinePeers.Count == 1 && phoneRelay.Peers.Count == 1);
        await using var client = new RemoteClient(phone, service.Host.PublicKey!, new RemoteClientOptions { Info = new("Beutl for iOS", "1.0") });
        await Assert.ThrowsAsync<RemoteRejectedException>(
            () => client.ConnectAsync(phoneRelay.Open(service.Host.PublicKey!.Fingerprint)).WaitAsync(TestLimits.Hang));
        await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty);
        return stage;
    }

    private sealed record AskingPhone(FakeRelay Relay, BeutlApiApplication Api, NotificationCapture Notifications,
        RemoteControlService Service, RemoteIdentity Phone, RemoteRelayClient PhoneRelay) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await PhoneRelay.DisposeAsync();
            Phone.Dispose();
            await Service.DisposeAsync();
            await Api.DisposeAsync();
            await Relay.DisposeAsync();
        }
    }

    // Two connected ends, enough for one handshake.
    private sealed class TransportPair(Channel<string> incoming, Channel<string> outgoing) : IRemoteTransport
    {
        public static (TransportPair, TransportPair) Create()
        {
            var a = Channel.CreateUnbounded<string>();
            var b = Channel.CreateUnbounded<string>();
            return (new TransportPair(a, b), new TransportPair(b, a));
        }

        public async ValueTask SendAsync(string frame, CancellationToken cancellationToken)
        {
            try { await outgoing.Writer.WriteAsync(frame, cancellationToken); }
            catch (ChannelClosedException ex) { throw new IOException("Closed.", ex); }
        }

        public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try { return await incoming.Reader.ReadAsync(cancellationToken); }
            catch (ChannelClosedException) { return null; }
        }

        public ValueTask DisposeAsync()
        {
            incoming.Writer.TryComplete();
            outgoing.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
