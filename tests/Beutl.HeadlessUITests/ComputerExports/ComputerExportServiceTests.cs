using System.Collections.Concurrent;
using System.Net;
using System.Reactive.Disposables;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.RemoteControl;
using Beutl.RemoteControl.Tests;
using Beutl.Services;
using Beutl.Services.ComputerExports;

namespace Beutl.HeadlessUITests.ComputerExports;

// The remote control service of the app takes the exports of linked computers.
[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class ComputerExportServiceTests
{
    [AvaloniaTest]
    public async Task A_linked_computer_asks_for_an_export_and_hears_how_it_goes()
    {
        await using var all = new LinkedComputers();
        LinkedComputer laptop = await all.StartAsync("MacBook Air");
        using var server = new HttpClient(new NoServer());
        await using var api = new BeutlApiApplication(server, new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig);
        AccountTestSupport.SetAuthenticatedUser(api);
        var listed = new ConcurrentQueue<IRunningOutput>();
        var services = new ComputerExportServices(laptop.Extensions, TestShell.FontManager, TestShell.Decoders, components: null, output =>
        {
            listed.Enqueue(output);
            return Disposable.Empty;
        });
        string directory = Path.Combine(all.Directory, "service");
        using var notifications = new NotificationCapture();
        await using var service = new RemoteControlService(api, notifications, directory, exports: services,
            connectRelay: (key, _) => all.Relay.ConnectAsync(RemoteRelayPeer.HostRole, key, "Studio PC", "Test OS"));
        await UntilAsync(() => service.Host.Status == RemoteRelayStatus.Online);
        RemotePublicKey key = service.Host.PublicKey!;
        laptop.Store.Link(new RemoteTrustedDevice(key.Value, "Studio PC", "Test OS", DateTimeOffset.UtcNow));
        service.Store.Link(new RemoteTrustedDevice(laptop.Key.Value, "MacBook Air", "Test OS", DateTimeOffset.UtcNow));
        await UntilAsync(() => laptop.Host.OnlinePeers.Any(peer => peer.Key == key.Value));
        // Its project is missing. The contents are put there by hand, as the two would otherwise open a port to the network.
        var job = new RemoteComputerExportJob("trip.mp4", "project.bep", Guid.NewGuid(), [], new RemoteComputerExportFormat(".mp4", ""));
        string file = Path.Combine(all.Directory, "job.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(job, RemoteJson.Options));
        RemoteContent content = await ContentHashes.ComputeAsync(file, CancellationToken.None);
        string stored = new RemoteContentStore(Path.Combine(directory, "contents")).GetPath(content);
        Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
        File.Copy(file, stored);

        var news = new ConcurrentQueue<RemoteComputerExport>();
        await using RemoteComputerConnection connection = await laptop.Host.ConnectAsync(key, [RemoteComputerExportMethods.Capability],
            (_, _, parameters) => news.Enqueue(RemoteJson.FromElement<RemoteComputerExport>(parameters)!)).WaitAsync(TestLimits.Hang);
        var start = new RemoteComputerExportStartParams(Guid.NewGuid(), content);
        await connection.RequestAsync<RemoteComputerExportStartParams, RemoteComputerExport>(
            RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Start, start).WaitAsync(TestLimits.Hang);

        await UntilAsync(() => news.Any(export => export.State == RemoteComputerExportState.Failed));
        Assert.That(news.Select(export => export.Id), Is.All.EqualTo(start.Id));
        IRunningOutput output = listed.Single();
        Assert.That((output.Name, output.Computer), Is.EqualTo(("trip.mp4", string.Format(ExportStrings.FromComputer, "MacBook Air"))));
    }

    private static async Task UntilAsync(Func<bool> condition)
        => Assert.That(await TestLimits.UntilAsync(condition), Is.True, "Timed out waiting for the condition.");

    private sealed class NoServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
