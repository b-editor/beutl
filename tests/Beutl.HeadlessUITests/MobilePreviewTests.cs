using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.PreviewStreaming;
using Beutl.RemoteControl;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[NonParallelizable]
public sealed class MobilePreviewTests
{
    [TestCase(6)]
    [TestCase(8)]
    public void SampleAudio_FoldsCenterAndSurrounds(int channels)
    {
        var input = new float[960 * channels];
        for (int i = 0; i < 960; i++)
        {
            input[i * channels + 2] = 0.25f;
            input[i * channels + 4] = 0.125f;
        }
        var snapshot = new Beutl.Editor.Models.AudioFrameSnapshot(input, 48000, channels, MediaTime.Zero) { PlaybackId = 7 };
        var output = new float[960 * 2];
        Assert.That(MobilePreviewServer.SampleAudio([snapshot], 7, 0, output), Is.True);
        var matrix = AudioChannelMatrix.Create(AudioChannelLayout.GetDefault(channels), AudioChannelLayout.Stereo);
        Assert.That(output[0], Is.EqualTo(0.25f * matrix.GetCoefficient(0, 2) + 0.125f * matrix.GetCoefficient(0, 4)));
        Assert.That(output[1], Is.EqualTo(0.25f * matrix.GetCoefficient(1, 2)));
    }

    [TestCase(600, "10:00")]
    [TestCase(59.1, "1:00")]
    [TestCase(0.1, "0:01")]
    [TestCase(0, null)]
    [TestCase(-1, null)]
    public void Pairing_expiry_uses_remaining_time_across_midnight(double remainingSeconds, string? remaining)
    {
        var expires = new DateTimeOffset(2026, 10, 28, 0, 0, 0, TimeSpan.FromHours(9));
        var now = expires.ToUniversalTime().AddSeconds(-remainingSeconds);
        string expected = remaining is null ? Beutl.Language.Strings.MobilePreviewCodeExpired
            : string.Format(Beutl.Language.Strings.MobilePreviewExpires, remaining);
        Assert.That(MobilePreviewTabViewModel.FormatExpiry(expires, now), Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public async Task Pairing_expiry_updates_while_sharing_and_renewing_the_code_resets_it()
    {
        await using var host = await RelayHost.StartAsync();
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("mobile-preview-expiry");
        var mobile = new MobilePreviewTabViewModel(editor);
        var view = new MobilePreviewTabView { DataContext = mobile };
        var owner = new Window { Content = view, Width = 300, Height = 420 };
        try
        {
            owner.Show();
            Assert.That(editor.OpenToolTab(mobile), Is.True);
            await mobile.StartSharingAsync(host.Session);
            await host.AcceptAsync();
            string initialExpiry = mobile.Expiry.Value;
            Assert.That(mobile.Expiry.Value, Is.Not.EqualTo(Beutl.Language.Strings.MobilePreviewCodeExpired));
            await HeadlessTestHelpers.WaitUntilAsync(() => mobile.Expiry.Value != initialExpiry);
            await mobile.StopSharingAsync();
            await mobile.StartSharingAsync(host.Session with { CodeExpires = DateTimeOffset.UtcNow.AddSeconds(-1) });
            var relay = await host.AcceptAsync();
            HeadlessTestHelpers.Render();
            Assert.That(view.FindControl<Avalonia.Controls.TextBlock>("ExpiryText")!.Text, Is.EqualTo(Beutl.Language.Strings.MobilePreviewCodeExpired));
            HeadlessCapture.SaveIfRequested(owner, nameof(MobilePreviewTests), "desktop-code-expired");

            mobile.RenewCode();
            Assert.That(mobile.Expiry.Value, Is.EqualTo(string.Format(Beutl.Language.Strings.MobilePreviewExpires, "10:00")));
            var pairing = await ReadMessage(relay, m => m.GetProperty("type").GetString() == "pairing");
            Assert.That(pairing.GetProperty("expires").GetInt64(), Is.EqualTo(mobile.Server!.CodeExpires.ToUnixTimeMilliseconds()));
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(owner, nameof(MobilePreviewTests), "desktop-code-renewed");
        }
        finally
        {
            editor.CloseToolTab(mobile);
            await mobile.StopSharingAsync();
            owner.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public async Task Signaling_clients_keep_only_the_latest_bitmap_and_disconnect_releases_it()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        using var red = SolidFrame(255, 0, 0);
        server.Publish(red, UIToneMappingOperator.None, 0, false);
        Assert.That(red.RefCount, Is.EqualTo(1));
        var socket = await host.AcceptAsync();
        await Roster(socket, ["one"]);
        await WaitUntil(() => server.GetClients().Length == 1);
        string id = server.GetClients().Single().Id;
        int released = 0;
        for (int i = 0; i < 100; i++)
        {
            using var transient = Ref<Bitmap>.Create(new Bitmap(16, 16), () => Interlocked.Increment(ref released));
            server.Publish(transient, UIToneMappingOperator.None, 0, true);
        }
        using var blue = SolidFrame(0, 0, 255);
        server.Publish(blue, UIToneMappingOperator.None, 0, false);
        await WaitUntil(() => Volatile.Read(ref released) == 100);
        Assert.That(blue.RefCount, Is.GreaterThanOrEqualTo(2));
        server.Disconnect(id);
        await Roster(socket, []);
        await WaitUntil(() => server.GetClients().Length == 0 && blue.RefCount == 1);
        Assert.That(server.GetDevices(), Is.Empty);
    }

    [Test]
    public async Task Relay_keeps_other_viewers_alive_after_malformed_signals_and_lists_offline_devices()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        Task Send(object message) => SendMessage(relay, message);
        var devices = new[] { new { id = "one", address = "Phone 1" }, new { id = "two", address = "Phone 2" } };
        await Send(new { clients = devices, paired = devices });
        await WaitUntil(() => server.GetClients().Length == 2);
        Assert.That(server.GetDevices().All(d => d.Connected), Is.True);
        for (int i = 0; i < 1000; i++) server.PublishPlayback(true, i / 10.0, 0, 120, 30, true);
        server.RenewPairingCode();
        var pairing = await ReadMessage(relay, _ => true);
        Assert.That(pairing.GetProperty("type").GetString(), Is.EqualTo("pairing"),
            "Frequent playback updates must never enter the billed relay, even before WebRTC is ready.");
        Assert.That(pairing.GetProperty("code").GetString(), Is.EqualTo(server.PairingCode));

        server.ControlRequested = (id, _, _) => Task.FromResult(id == "two");
        foreach (string message in new[] { "null", "[]", "{\"type\":false}", "{\"type\":\"offer\"}",
                     "{\"type\":\"offer\",\"sdp\":17}", "{\"type\":\"candidate\"}",
                     "{\"type\":\"offer\",\"sdp\":\"invalid SDP\",\"hdr\":\"false\"}",
                     "{\"type\":\"candidate\",\"candidate\":{\"candidate\":17}}" })
            await Send(new { type = "signal", id = "one", signal = JsonSerializer.Deserialize<JsonElement>(message) });

        Task Offer(string id, string connectionId, object iceServers) => Send(new
        {
            type = "signal",
            id,
            signal = new { type = "offer", connectionId, sdp = PreviewTransportTests.Offer, iceServers }
        });
        async Task AssertAnswer(string connectionId)
        {
            var answer = await ReadSignal(relay, m => m.GetProperty("type").GetString() == "answer"
                && m.GetProperty("connectionId").GetString() == connectionId);
            Assert.That(answer.GetProperty("sdp").GetString(), Does.Contain("a=rtpmap:98 VP8/90000"));
            Assert.That(answer.GetProperty("hdr").GetBoolean(), Is.False);
        }
        await Offer("two", "connected", Array.Empty<PreviewIceServer>());
        await AssertAnswer("connected");
        foreach (string ice in new[] { "{}", "null", "[null]", "[{}]", "[{\"urls\":null}]", "[{\"urls\":[null]}]", "[{\"urls\":[17]}]" })
        {
            await Offer("one", "malformed", JsonSerializer.Deserialize<JsonElement>(ice));
            var error = await ReadSignal(relay, m => m.GetProperty("type").GetString() == "error"
                && m.GetProperty("connectionId").GetString() == "malformed");
            Assert.That(error.GetProperty("message").GetString(), Is.EqualTo("negotiation-failed"));
        }
        foreach (object candidate in new object[] { new { candidate = 17 }, "invalid", new { candidate = "" } })
            await Send(new { type = "signal", id = "two", signal = new { type = "candidate", connectionId = "connected", candidate } });
        await Offer("one", "recovered", Array.Empty<PreviewIceServer>());
        await AssertAnswer("recovered");
        await Send(new { type = "signal", id = "two", signal = new { type = "control", requestId = 1, action = "play" } });
        var result = await ReadMessage(relay, m => m.GetProperty("type").GetString() == "signal"
            && m.GetProperty("signal").GetProperty("type").GetString() == "control-result");
        Assert.That(result.GetProperty("id").GetString(), Is.EqualTo("two"));
        Assert.That(result.GetProperty("signal").GetProperty("ok").GetBoolean(), Is.True);

        await Send(new { clients = devices[1..], paired = devices });
        await WaitUntil(() => server.GetClients().Length == 1);
        Assert.That(server.GetDevices().Single(d => d.Id == "one").Connected, Is.False);
        server.Disconnect("one");
        var disconnect = await ReadMessage(relay, m => m.GetProperty("type").GetString() == "disconnect");
        Assert.That(disconnect.GetProperty("id").GetString(), Is.EqualTo("one"));
        await Send(new { clients = devices[1..], paired = devices[1..] });
        await WaitUntil(() => server.GetDevices().Length == 1);

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RelayDisconnected += (_, _) => disconnected.TrySetResult();
        await relay.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Test complete", CancellationToken.None);
        await disconnected.Task.WaitAsync(TestLimits.Hang);
        Assert.That(server.GetClients(), Is.Empty);
    }

    [Test]
    public async Task A_viewer_whose_offer_fails_is_no_longer_encoded_for()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        var devices = new[] { new { id = "one", address = "Phone 1" } };
        await SendMessage(relay, new { clients = devices, paired = devices });
        await WaitUntil(() => server.GetClients().Length == 1);

        await SendMessage(relay, new
        {
            type = "signal",
            id = "one",
            signal = new { type = "offer", connectionId = "rejected", sdp = "invalid SDP" }
        });
        var error = await ReadSignal(relay, m => m.GetProperty("type").GetString() == "error"
            && m.GetProperty("connectionId").GetString() == "rejected");
        Assert.That(error.GetProperty("message").GetString(), Is.EqualTo("negotiation-failed"));

        // The encoders pick their profiles, and the audio loop decides whether to run, from these viewers.
        var peers = (Dictionary<string, MobilePreviewServer.Viewer>)typeof(MobilePreviewServer)
            .GetField("_peers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(server)!;
        await WaitUntil(() => peers.Count == 0);
    }

    [Test]
    public async Task Viewers_keep_whether_their_offer_allows_only_a_turn_relay()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one", "two"]);
        await WaitUntil(() => server.GetClients().Length == 2);
        var peers = (Dictionary<string, MobilePreviewServer.Viewer>)typeof(MobilePreviewServer)
            .GetField("_peers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(server)!;

        foreach (var (id, relayOnly) in new[] { ("one", true), ("two", false) })
            await SendMessage(relay, new
            {
                type = "signal",
                id,
                signal = new { type = "offer", connectionId = id, sdp = PreviewTransportTests.Offer, relayOnly }
            });
        await WaitUntil(() => peers.Count == 2);
        Assert.That(peers["one"], Is.EqualTo(new MobilePreviewServer.Viewer(false, true)));
        Assert.That(peers["two"], Is.EqualTo(new MobilePreviewServer.Viewer(false, false)));
    }

    [Test]
    public async Task A_viewer_that_asks_for_less_never_lowers_what_another_viewer_gets()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one", "two"]);
        await WaitUntil(() => server.GetClients().Length == 2);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var peers = (Dictionary<string, MobilePreviewServer.Viewer>)typeof(MobilePreviewServer).GetField("_peers", flags)!.GetValue(server)!;
        var keyFrame = typeof(MobilePreviewServer).GetField("_keyFrame", flags)!;
        foreach (string id in new[] { "one", "two" })
            await SendMessage(relay, new
            {
                type = "signal",
                id,
                signal = new { type = "offer", connectionId = id, sdp = PreviewTransportTests.Offer }
            });
        await WaitUntil(() => peers.Count == 2);
        var direct = new MobilePreviewServer.StreamSettings(Relayed: false, Background: false);
        Assert.That(server.Settings, Is.EqualTo(direct));

        // With nothing published, a key frame request stays pending, so it shows when a switch asks for one.
        bool SwitchStartsAgain(string id, RemotePreviewQuality quality)
        {
            keyFrame.SetValue(server, 0);
            server.SetQuality(id, quality);
            return (int)keyFrame.GetValue(server)! == 1;
        }

        foreach (var less in new[] { RemotePreviewQuality.Reduced, RemotePreviewQuality.Background })
        {
            Assert.That(SwitchStartsAgain("one", less), Is.False, "nothing the viewers get changed");
            Assert.That(server.Settings, Is.EqualTo(direct), "the other viewer still shows the preview");
        }

        Assert.That(SwitchStartsAgain("two", RemotePreviewQuality.Reduced), Is.True, "the lower settings start from a key frame");
        Assert.That(server.Settings, Is.EqualTo(direct with { Relayed = true }), "the best that a viewer asks for");
        Assert.That(SwitchStartsAgain("two", RemotePreviewQuality.Background), Is.True);
        Assert.That(server.Settings, Is.EqualTo(direct with { Background = true }));

        Assert.That(SwitchStartsAgain("one", RemotePreviewQuality.Full), Is.True);
        Assert.That(server.Settings, Is.EqualTo(direct), "one viewer back on the preview restores the full settings");
    }

    [TestCase(RemotePreviewQuality.Full, false, 30, 1920, 8_000_000, 12_000_000)]
    [TestCase(RemotePreviewQuality.Full, true, 15, 1280, 2_000_000, 4_000_000)]
    [TestCase(RemotePreviewQuality.Reduced, false, 15, 1280, 2_000_000, 4_000_000)]
    [TestCase(RemotePreviewQuality.Reduced, true, 15, 1280, 2_000_000, 4_000_000)]
    [TestCase(RemotePreviewQuality.Background, false, 4, 640, 250_000, 400_000)]
    [TestCase(RemotePreviewQuality.Background, true, 4, 640, 250_000, 400_000)]
    public async Task Each_quality_picks_its_settings_on_a_direct_and_on_a_relayed_path(RemotePreviewQuality quality, bool relayOnly,
        int frameRate, int width, int bitRate, int hdrBitRate)
    {
        await using var server = MobilePreviewServer.StartDirect("phone", (_, _) => { });
        server.SetQuality("phone", quality);
        await server.SignalAsync("phone", JsonSerializer.SerializeToElement(new
        {
            type = "offer",
            connectionId = "one",
            sdp = PreviewTransportTests.Offer,
            relayOnly
        }), CancellationToken.None);
        var settings = server.Settings;
        using var bitmap = new Bitmap(2560, 1440);
        Assert.Multiple(() =>
        {
            Assert.That(settings.FrameRate, Is.EqualTo(frameRate));
            Assert.That(MobilePreviewServer.FrameSize(bitmap, settings.Relayed, settings.Background).Width, Is.EqualTo(width));
            Assert.That(settings.VideoBitRate(hdr: false), Is.EqualTo(bitRate));
            Assert.That(settings.VideoBitRate(hdr: true), Is.EqualTo(hdrBitRate));
        });
    }

    [Test]
    public async Task The_next_frame_is_converted_while_the_last_one_is_encoded()
    {
        var encoder = new HeldEncoder();
        await using var server = MobilePreviewServer.StartDirect("phone", (_, _) => { }, (_, _, _, _) => encoder);
        await OfferViewer(server, "phone", false);
        using var red = SolidFrame(255, 0, 0);
        using var blue = SolidFrame(0, 0, 255);

        server.Publish(red, UIToneMappingOperator.None, 0, true, 0, 7);
        await WaitUntil(() => encoder.Begun.Count == 1);
        var first = encoder.Begun.First();
        Assert.That(first.Color, Is.EqualTo(new SKColor(255, 0, 0)));
        server.Publish(blue, UIToneMappingOperator.None, 0, true, 1, 7);
        await WaitUntil(() => HeldEncoder.ColorOf(first.Pixels) == new SKColor(0, 0, 255));

        first.Packet.SetResult([0x10]);
        await WaitUntil(() => encoder.Begun.Count == 2);
        Assert.That(encoder.Begun.Last().Color, Is.EqualTo(new SKColor(0, 0, 255)));
        Assert.That(encoder.HasOverlapped, Is.False, "The encoder takes one frame at a time.");
    }

    [Test]
    public async Task An_encoder_is_kept_until_its_last_frame_is_encoded()
    {
        var encoders = new ConcurrentQueue<HeldEncoder>();
        await using var server = MobilePreviewServer.StartDirect("phone", (_, _) => { }, (_, _, _, _) =>
        {
            var encoder = new HeldEncoder();
            encoders.Enqueue(encoder);
            return encoder;
        });
        await OfferViewer(server, "phone", false);
        using var small = SolidFrame(255, 0, 0);
        using var large = Ref<Bitmap>.Create(new Bitmap(32, 32));

        server.Publish(small, UIToneMappingOperator.None, 0, true, 0, 7);
        await WaitUntil(() => encoders.FirstOrDefault()?.Begun.Count == 1);
        var first = encoders.First();
        server.Publish(large, UIToneMappingOperator.None, 0, true, 1, 7);
        await WaitUntil(() => large.RefCount == 3);
        await Task.Delay(100);
        Assert.That((first.IsDisposed, encoders.Count), Is.EqualTo((false, 1)));

        first.Begun.First().Packet.SetResult([0x10]);
        await WaitUntil(() => encoders.Count == 2 && first.IsDisposed);
    }

    [TestCase(false, "encoding-failed")]
    [TestCase(true, "hdr-unavailable")]
    public async Task An_encoder_that_fails_is_reported_without_another_frame(bool hdr, string message)
    {
        var encoder = new HeldEncoder();
        var errors = new ConcurrentQueue<string?>();
        await using var server = MobilePreviewServer.StartDirect("phone", (_, signal) =>
        {
            if (signal.GetProperty("type").GetString() == "error"
                && !(signal.TryGetProperty("component", out var component) && component.ValueKind == JsonValueKind.String))
                errors.Enqueue(signal.GetProperty("message").GetString());
        }, (_, _, _, _) => encoder);
        await OfferViewer(server, "phone", hdr);
        using var image = SolidFrame(255, 0, 0);

        server.Publish(image, UIToneMappingOperator.None, 0, true, 0, 7);
        await WaitUntil(() => encoder.Begun.Count == 1);
        encoder.Begun.First().Packet.SetException(new IOException("The worker is gone."));

        await WaitUntil(() => !errors.IsEmpty);
        Assert.That(errors, Is.EqualTo(new[] { message }));
        Assert.That(encoder.Begun, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task An_encoder_that_fails_does_not_wait_for_the_frame_of_another_one()
    {
        var encoders = new ConcurrentQueue<HeldEncoder>();
        bool restartedEarly = false;
        await using var server = MobilePreviewServer.StartDirect("phone", (_, _) => { }, (_, _, _, _) =>
        {
            if (encoders.Count == 2)
                restartedEarly = !encoders.Last().Begun.First().Packet.Task.IsCompleted;
            var encoder = new HeldEncoder();
            encoders.Enqueue(encoder);
            return encoder;
        });
        await OfferViewer(server, "phone", hdr: false);
        using var image = SolidFrame(255, 0, 0);
        server.Publish(image, UIToneMappingOperator.None, 0, true, 0, 7);
        await WaitUntil(() => encoders.FirstOrDefault()?.Begun.Count == 1);
        await OfferViewer(server, "phone", hdr: true);
        server.Publish(image, UIToneMappingOperator.None, 0, true, 1, 7);
        await WaitUntil(() => encoders.Count == 2 && encoders.Last().Begun.Count == 1);

        encoders.First().Begun.First().Packet.SetException(new IOException("The worker is gone."));

        await WaitUntil(() => encoders.Last().IsDisposed);
        var pending = encoders.Last().Begun.First().Packet;
        Assert.That(pending.Task.IsCompleted, Is.False);

        await OfferViewer(server, "phone", hdr: false);
        server.Publish(image, UIToneMappingOperator.None, 0, true, 2, 7);
        await OfferViewer(server, "phone", hdr: false);
        pending.SetResult([0x10]);
        await WaitUntil(() => encoders.Count == 3);
        Assert.That(restartedEarly, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Sdr_continues_after_hdr_failure(bool playing)
    {
        var hdrEncoder = new HeldEncoder();
        var sdr = new HeldEncoder();
        int hdrStarts = 0;
        var errors = new ConcurrentQueue<(string, string?)>();
        await using var server = MobilePreviewServer.StartDirect("hdr", (id, signal) =>
        {
            if (signal.GetProperty("type").GetString() == "error"
                && !(signal.TryGetProperty("component", out var component) && component.ValueKind == JsonValueKind.String))
                errors.Enqueue((id, signal.GetProperty("message").GetString()));
        }, (_, _, hdr, _) =>
        {
            if (!hdr) return sdr;
            Interlocked.Increment(ref hdrStarts);
            return hdrEncoder;
        });
        await OfferViewer(server, "hdr", true);
        await OfferViewer(server, "sdr", false);
        using var red = SolidFrame(255, 0, 0);
        server.Publish(red, UIToneMappingOperator.None, 0, playing, 0, 7);
        await WaitUntil(() => hdrEncoder.Begun.Count == 1);
        if (playing)
        {
            await WaitUntil(() => sdr.Begun.Count == 1 && red.RefCount == 2);
            sdr.Begun.First().Packet.SetResult([0x10]);
        }
        else
        {
            Assert.That(sdr.Begun, Is.Empty);
        }

        hdrEncoder.Begun.First().Packet.SetException(new IOException("The worker is gone."));
        await WaitUntil(() => hdrEncoder.IsDisposed && !server.HasHdrViewer);
        if (playing)
        {
            using var blue = SolidFrame(0, 0, 255);
            server.Publish(blue, UIToneMappingOperator.None, 0, true, 1, 7);
            await WaitUntil(() =>
            {
                var last = sdr.Begun.Last();
                if (last.Color == new SKColor(0, 0, 255)) return true;
                last.Packet.TrySetResult([0x10]);
                return false;
            });
        }
        else
        {
            await WaitUntil(() => sdr.Begun.Count == 1);
            sdr.Begun.First().Packet.SetResult([]);
            await WaitUntil(() => sdr.Begun.Count == 2);
            // The failed HDR send wakes the loop too, so only a third encode shows that the paused frame is refined.
            sdr.Begun.Last().Packet.SetResult([0x10]);
            await WaitUntil(() => sdr.Begun.Count == 3);
        }
        Assert.That(errors, Is.EqualTo(new[] { ("hdr", "hdr-unavailable") }));
        Assert.That(hdrStarts, Is.EqualTo(1));
        Assert.That(sdr.IsDisposed, Is.False);
    }

    [TestCase(false, "encoding-failed")]
    [TestCase(true, "hdr-unavailable")]
    public async Task An_encoder_that_fails_after_its_viewer_has_left_is_not_used_again(bool hdr, string message)
    {
        var encoders = new ConcurrentQueue<HeldEncoder>();
        var errors = new ConcurrentQueue<string?>();
        await using var server = MobilePreviewServer.StartDirect("phone", (_, signal) =>
        {
            if (signal.GetProperty("type").GetString() == "error"
                && !(signal.TryGetProperty("component", out var component) && component.ValueKind == JsonValueKind.String))
                errors.Enqueue(signal.GetProperty("message").GetString());
        }, (_, _, _, _) =>
        {
            var encoder = new HeldEncoder();
            encoders.Enqueue(encoder);
            return encoder;
        });
        await OfferViewer(server, "phone", hdr);
        using var image = SolidFrame(255, 0, 0);
        server.Publish(image, UIToneMappingOperator.None, 0, true, 0, 7);
        await WaitUntil(() => encoders.FirstOrDefault()?.Begun.Count == 1);

        await OfferViewer(server, "phone", !hdr);
        encoders.First().Begun.First().Packet.SetException(new IOException("The worker is gone."));
        await WaitUntil(() => encoders.First().IsDisposed);
        await OfferViewer(server, "phone", hdr);

        await WaitUntil(() => !errors.IsEmpty);
        Assert.That(errors.First(), Is.EqualTo(message));
        Assert.That(encoders.First().Begun, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A_frame_goes_out_as_soon_as_it_is_encoded()
    {
        var encoder = new HeldEncoder();
        var received = new ConcurrentQueue<byte>();
        PreviewConnection? viewer = null;
        await using var server = MobilePreviewServer.StartDirect("phone", (_, signal) =>
        {
            switch (signal.GetProperty("type").GetString())
            {
                case "answer":
                    viewer!.Answer(signal.GetProperty("sdp").GetString()!);
                    break;
                case "candidate":
                    var candidate = signal.GetProperty("candidate");
                    viewer!.AddCandidate(candidate.GetProperty("candidate").GetString()!, candidate.GetProperty("sdpMid").GetString()!);
                    break;
            }
        }, (_, _, _, _) => encoder);
        var signals = Channel.CreateUnbounded<object>();
        using var connection = viewer = new PreviewConnection([], relayOnly: false, (kind, value, mid) =>
        {
            if (kind == PreviewTransportEventKind.Answer) signals.Writer.TryWrite(new { type = "offer", connectionId = "one", sdp = value });
            if (kind == PreviewTransportEventKind.Candidate)
                signals.Writer.TryWrite(new { type = "candidate", connectionId = "one", candidate = new { candidate = value, sdpMid = mid } });
        }, (_, packet) =>
        {
            bool isReport = packet[1] is >= 192 and <= 223;
            if (!isReport) received.Enqueue(packet[^1]);
        });
        using var image = SolidFrame(255, 0, 0);

        double time = 0;
        await WaitUntil(() =>
        {
            while (signals.Reader.TryRead(out var signal))
                server.SignalAsync("phone", JsonSerializer.SerializeToElement(signal), CancellationToken.None).Wait(TestLimits.Hang);
            if (encoder.Begun.LastOrDefault() is not { Packet.Task.IsCompleted: false } held)
                server.Publish(image, UIToneMappingOperator.None, 0, true, time++, 7);
            else
                held.Packet.SetResult([0x10, 0, 1]);
            return received.Contains((byte)1);
        });
        int count;
        do
        {
            count = encoder.Begun.Count;
            encoder.Begun.Last().Packet.TrySetResult([0x10, 0, 1]);
            await Task.Delay(200);
        } while (encoder.Begun.Count != count);

        server.Publish(image, UIToneMappingOperator.None, 0, true, time, 7);
        await WaitUntil(() => encoder.Begun.Count > count);
        encoder.Begun.Last().Packet.SetResult([0x10, 0, 2]);
        await WaitUntil(() => received.Contains((byte)2));
    }

    private sealed class HeldEncoder : IPreviewEncoder
    {
        public ConcurrentQueue<(ReadOnlyMemory<byte> Pixels, SKColor Color, TaskCompletionSource<byte[]> Packet)> Begun { get; } = new();

        public bool Relayed => false;

        public bool Background => false;

        public volatile bool IsDisposed;

        public volatile bool HasOverlapped;

        public static SKColor ColorOf(ReadOnlyMemory<byte> pixels) => new(pixels.Span[2], pixels.Span[1], pixels.Span[0]);

        public Task<Task<byte[]>> BeginEncodeAsync(ReadOnlyMemory<byte> pixels, bool keyFrame, CancellationToken cancellationToken)
        {
            HasOverlapped |= Begun.Any(encode => !encode.Packet.Task.IsCompleted);
            var packet = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Begun.Enqueue((pixels, ColorOf(pixels), packet));
            return Task.FromResult(packet.Task.WaitAsync(cancellationToken));
        }

        public void Dispose() => IsDisposed = true;
    }

    // Is done at once. A computer without an encoder for 10-bit VP9 would give up HDR after the first picture, which empties the cache, and one
    // without any would end the sharing.
    private sealed class InstantEncoder(MobilePreviewServer.StreamSettings settings) : IPreviewEncoder
    {
        public bool Relayed => settings.Relayed;

        public bool Background => settings.Background;

        public static IPreviewEncoder Create(int width, int height, bool hdr, MobilePreviewServer.StreamSettings settings) => new InstantEncoder(settings);

        public static IPreviewEncoder CreateAudio() => new InstantEncoder(default);

        public Task<Task<byte[]>> BeginEncodeAsync(ReadOnlyMemory<byte> pixels, bool keyFrame, CancellationToken cancellationToken)
            => Task.FromResult(Task.FromResult(new byte[] { 0x10, 0, 1 }));

        public void Dispose()
        {
        }
    }

    [Test]
    public void A_background_stream_takes_a_small_picture()
    {
        using var bitmap = new Bitmap(2560, 1440);
        Assert.That(MobilePreviewServer.FrameSize(bitmap, relayed: false, background: true), Is.EqualTo((640, 360)));
        Assert.That(MobilePreviewServer.FrameSize(bitmap, relayed: true, background: true), Is.EqualTo((640, 360)));
    }

    [Test]
    public void Direct_viewers_get_a_larger_picture_than_relayed_ones()
    {
        using var bitmap = new Bitmap(2560, 1440);
        Assert.That(MobilePreviewServer.FrameSize(bitmap, relayed: true), Is.EqualTo((1280, 720)));
        Assert.That(MobilePreviewServer.FrameSize(bitmap, relayed: false), Is.EqualTo((1920, 1080)));
    }

    [Test]
    public void A_paused_frame_is_coded_again_until_enough_frames_follow_its_last_key_frame()
    {
        const int count = MobilePreviewServer.StillRefinement.Count;
        var still = new MobilePreviewServer.StillRefinement();
        // Codes a paused frame for as long as the refinement asks, and returns how often it was coded.
        int Coded(long frame, bool keyFrames = false, bool firstIsKeyFrame = false)
        {
            for (int times = 1; ; times++)
            {
                if (!still.Coded(frame, playing: false, keyFrame: keyFrames || (firstIsKeyFrame && times == 1)))
                    return times;
            }
        }

        Assert.That(still.Coded(1, playing: true, keyFrame: false), Is.False, "Playback keeps sending new frames.");
        Assert.That(Coded(2), Is.EqualTo(count));
        Assert.That(still.Coded(2, playing: false, keyFrame: false), Is.False, "A refined frame is not coded again.");
        Assert.That(Coded(3), Is.EqualTo(count), "A new paused frame starts over.");
        // A key frame, requested or scheduled, falls back to one frame's budget, so the count restarts after it,
        // however often the frame was refined before.
        Assert.That(Enumerable.Range(0, 4).Select(_ => Coded(3, firstIsKeyFrame: true)).ToArray(), Is.All.EqualTo(count));
        // Key frames that keep arriving while a frame is refined cannot make it be coded forever.
        Assert.That(Coded(4, keyFrames: true), Is.EqualTo(count * 3));
        Assert.That(Coded(4, firstIsKeyFrame: true), Is.EqualTo(count), "A key frame asked for after that is refined again.");
    }

    [TestCase(new byte[] { 0x10, 0x02, 0x00 }, false, true)]
    [TestCase(new byte[] { 0x31, 0x02, 0x00 }, false, false)]
    [TestCase(new byte[] { 0x92, 0x49, 0x83 }, true, true)]
    [TestCase(new byte[] { 0x96, 0x00, 0x00 }, true, false)]
    [TestCase(new byte[] { 0x98, 0x00, 0x00 }, true, false)]
    [TestCase(new byte[0], false, false)]
    public void Key_frames_are_read_from_the_first_byte(byte[] data, bool hdr, bool keyFrame)
    {
        // VP8: the frame tag's lowest bit is 0 on a key frame. VP9 profile 2: 10 (marker), 0 1 (profile),
        // then show_existing_frame and frame_type, both 0 on a key frame.
        Assert.That(MobilePreviewServer.IsKeyFrame(data, hdr), Is.EqualTo(keyFrame));
    }

    [TestCase(320, 200, 320, 200, UIToneMappingOperator.None)]
    [TestCase(480, 300, 320, 200, UIToneMappingOperator.None)]
    [TestCase(320, 200, 320, 200, UIToneMappingOperator.ACES)]
    [TestCase(480, 300, 320, 200, UIToneMappingOperator.ACES)]
    public void Converting_a_frame_in_bands_matches_drawing_it_in_one_piece(int width, int height, int targetWidth, int targetHeight,
        UIToneMappingOperator toneMapping)
    {
        using var bitmap = new Bitmap(width, height, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        var random = new Random(1);
        // Values up to 4 give the tone mapper highlights to compress.
        foreach (ref var pixel in bitmap.GetPixelSpan<RgbaF16>())
            pixel = new RgbaF16((Half)(random.NextSingle() * 4), (Half)(random.NextSingle() * 4), (Half)(random.NextSingle() * 4), (Half)1);
        // Four bands whatever the processor count, so every machine checks the band edges.
        using var converter = new MobilePreviewServer.FrameConverter(targetWidth, targetHeight, hdr: false, bands: 4);
        byte[] banded = converter.Convert(bitmap, toneMapping, 0);

        using var whole = new SKBitmap(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(whole))
        {
            canvas.Clear(SKColors.Black);
            // The converter skips resampling for a frame already at its size.
            Beutl.Controls.PreviewFrameRenderer.Draw(canvas, bitmap, SKRect.Create(width, height), SKRect.Create(targetWidth, targetHeight),
                width == targetWidth ? Avalonia.Media.Imaging.BitmapInterpolationMode.None : Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality,
                toneMapping, 0);
        }
        byte[] expected = whole.Bytes;
        Assert.That(banded.Zip(expected, (a, b) => Math.Abs(a - b)).Max(), Is.LessThanOrEqualTo(1));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void Audio_continues_between_low_rate_video_frames_and_stops_on_pause(int frameRate)
    {
        var blocks = new[] { new AudioFrameSnapshot(Enumerable.Repeat(0.25f, 48000 * 2).ToArray(),
            48000, 2, MediaTime.Zero) { PlaybackId = 7 } };
        using var frame = new MobilePreviewServer.PendingFrame(SolidFrame(0, 0, 0), UIToneMappingOperator.None,
            0, true, 0, 7, 0);
        long nextSample = 0;
        var samples = new float[960 * 2];
        for (int packet = 0; packet < 50 / frameRate; packet++)
        {
            Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame, packet * 0.02, ref nextSample, samples), Is.True,
                $"Audio packet {packet} between {frameRate} fps frames.");
            Assert.That(samples, Is.All.EqualTo(0.25f));
            nextSample += 960;
        }
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame with { Playing = false }, 1, ref nextSample, samples), Is.False);
        Assert.That(nextSample, Is.Zero);
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame with { PlaybackId = 8 }, 1, ref nextSample, samples), Is.False);
    }

    [Test]
    public async Task Republishing_a_frame_preserves_audio_time_but_new_playback_resets_it()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one"]);
        await WaitUntil(() => server.GetClients().Length == 1);
        using var image = SolidFrame(0, 0, 0);
        var latest = typeof(MobilePreviewServer).GetField("_latest", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        MobilePreviewServer.PendingFrame Frame() => (MobilePreviewServer.PendingFrame)latest.GetValue(server)!;

        server.Publish(image, UIToneMappingOperator.None, 0, true, 0, 7);
        double clock = Frame().Clock;
        await Task.Delay(100);
        server.Publish(image, UIToneMappingOperator.ACES, 1, true, 0, 7);
        Assert.That(Frame().Clock, Is.EqualTo(clock));
        var samples = Enumerable.Repeat(0.25f, 24000 * 2).Concat(Enumerable.Repeat(0.5f, 24000 * 2)).ToArray();
        var blocks = new[] { new AudioFrameSnapshot(samples, 48000, 2, MediaTime.Zero) { PlaybackId = 7 } };
        long nextSample = (long)((clock + 0.55) * 48000);
        var packet = new float[960 * 2];
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, Frame(), clock + 0.55, ref nextSample, packet), Is.True);
        Assert.That(packet, Is.All.EqualTo(0.5f));

        server.Publish(image, UIToneMappingOperator.None, 0, true, 1, 7);
        Assert.That(Frame().Clock, Is.GreaterThan(clock), "A new video frame reanchors the audio timeline.");
        clock = Frame().Clock;
        await Task.Delay(20);
        server.Publish(image, UIToneMappingOperator.None, 0, true, 1, 8);
        Assert.That(Frame().Clock, Is.GreaterThan(clock), "A new playback session must not inherit the old clock.");
        server.PublishStopped();
        clock = Frame().Clock;
        await Task.Delay(20);
        server.Publish(image, UIToneMappingOperator.None, 0, true, 1, 8);
        Assert.That(Frame().Clock, Is.GreaterThan(clock), "Resuming playback must reset the paused clock.");
    }

    [Test]
    public void Audio_selects_the_visible_time_and_playback_and_crosses_block_boundaries()
    {
        var blocks = new[] {
            new AudioFrameSnapshot(Enumerable.Repeat(0.25f, 48000 * 2).ToArray(), 48000, 2, MediaTime.Zero) { PlaybackId = 7 },
            new AudioFrameSnapshot(Enumerable.Repeat(0.5f, 48000 * 2).ToArray(), 48000, 2, MediaTime.FromSeconds(1)) { PlaybackId = 7 },
            new AudioFrameSnapshot(Enumerable.Repeat(-0.25f, 48000 * 2).ToArray(), 48000, 2, MediaTime.Zero) { PlaybackId = 8 }
        };
        var sample = new float[960 * 2];
        Assert.That(MobilePreviewServer.SampleAudio(blocks, 7, 0.99, sample), Is.True);
        Assert.That(sample[0], Is.EqualTo(0.25f));
        Assert.That(sample[^1], Is.EqualTo(0.5f));
        Assert.That(MobilePreviewServer.SampleAudio(blocks, 8, 0, sample), Is.True);
        Assert.That(sample[0], Is.EqualTo(-0.25f));
        Assert.That(MobilePreviewServer.SampleAudio(blocks, 9, 0, sample), Is.False);
    }

    [Test]
    public void A_frame_that_plays_is_stamped_with_its_place_in_the_scene_and_a_still_one_with_the_time_now()
    {
        // The playhead was at 1 s when the media clock was at 10 s.
        (double, double) playback = (1, 10);
        using var frame = new MobilePreviewServer.PendingFrame(SolidFrame(0, 0, 0), UIToneMappingOperator.None, 0, true, 1.5, 7, 10.56);
        Assert.That(MobilePreviewServer.GetTimestamp(frame, playback, 10.6, 0), Is.EqualTo(10.5 * 90000));
        Assert.That(MobilePreviewServer.GetTimestamp(frame with { Playing = false }, playback, 10.6, 0), Is.EqualTo(10.6 * 90000));
        Assert.That(MobilePreviewServer.GetTimestamp(frame, null, 10.6, 0), Is.EqualTo(10.6 * 90000), "Nobody knows where its playhead was.");
        Assert.That(MobilePreviewServer.GetTimestamp(frame, playback, 10.6, 945000), Is.EqualTo(945001), "It is another picture.");
    }

    [Test]
    public void The_sound_of_a_playback_begins_with_its_first_sample_and_catches_up()
    {
        // Each sample is as loud as its time in seconds.
        float[] ramp = [.. Enumerable.Range(0, 48000).Select(i => i / 48000f)];
        var blocks = new[] { new AudioFrameSnapshot(ramp, 48000, 1, MediaTime.Zero) { PlaybackId = 7 } };
        using var frame = new MobilePreviewServer.PendingFrame(SolidFrame(0, 0, 0), UIToneMappingOperator.None, 0, true, 0, 7, 10.03);
        long nextSample = 0;
        // The playback began when the media clock was at 10 s, and the first block took 45 ms.
        Assert.That(new[] { Next(10.045), Next(10.045), Next(10.045), Next(10.045) }, Is.EqualTo(new double?[] { 0, 0.02, 0.04, null }));
        Assert.That(new[] { Next(10.065), Next(10.066), Next(10.085) }, Is.EqualTo(new double?[] { 0.06, null, 0.08 }), "A tick more than usual sends nothing.");
        Assert.That(Next(10.5), Is.EqualTo(0.3), "What is later than that is left out.");

        double? Next(double clock)
        {
            var packet = new float[960 * 2];
            if (!MobilePreviewServer.SampleCurrentAudio(blocks, frame, clock, ref nextSample, packet, playbackClock: (0, 10))) return null;

            nextSample += 960;
            return Math.Round(packet[0], 3);
        }
    }

    [Test]
    public void Playback_clock_keeps_audio_on_the_playhead_when_a_frame_renders_late()
    {
        var blocks = new[] {
            new AudioFrameSnapshot(Enumerable.Repeat(0.25f, 48000 * 2).ToArray(), 48000, 2, MediaTime.Zero) { PlaybackId = 7 },
            new AudioFrameSnapshot(Enumerable.Repeat(0.5f, 48000 * 2).ToArray(), 48000, 2, MediaTime.FromSeconds(1)) { PlaybackId = 7 }
        };
        // The frame shows time 0, but it was published at clock 0.5 after a slow render.
        using var frame = new MobilePreviewServer.PendingFrame(SolidFrame(0, 0, 0), UIToneMappingOperator.None,
            0, true, 0, 7, 0.5);
        var sample = new float[960 * 2];
        long nextSample = (long)(1.2 * 48000);
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame, 1.2, ref nextSample, sample, playbackClock: (0, 0)), Is.True);
        Assert.That(sample, Is.All.EqualTo(0.5f), "the elapsed render time does not hold the audio at frame time 0");

        nextSample = (long)(1.2 * 48000);
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame, 1.2, ref nextSample, sample), Is.True);
        Assert.That(sample, Is.All.EqualTo(0.25f), "without a playback clock the frame's publish time defines the sample");

        // Consecutive packets advance by 960 samples even when timer ticks are 25 ms apart.
        nextSample = (long)(0.976 * 48000);
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame with { Clock = 0 }, 0.976, ref nextSample, sample, playbackClock: (0, 0)), Is.True);
        Assert.That(sample, Is.All.EqualTo(0.25f));
        nextSample += 960;
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame with { Clock = 0 }, 1.001, ref nextSample, sample, playbackClock: (0, 0)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(sample[0], Is.EqualTo(0.25f), "the next 20 ms starts where the last packet ended, not at the late tick");
            Assert.That(sample[^1], Is.EqualTo(0.5f));
        });
    }

    private static Task OfferViewer(MobilePreviewServer server, string id, bool hdr)
    {
        string sdp = hdr
            ? PreviewTransportTests.Offer.Replace("VP8/90000", "VP9/90000\r\na=fmtp:98 profile-id=2"
                + "\r\na=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/color-space")
            : PreviewTransportTests.Offer;
        return server.SignalAsync(id, JsonSerializer.SerializeToElement(new
        {
            type = "offer",
            connectionId = Guid.NewGuid().ToString(),
            sdp,
            hdr
        }), CancellationToken.None);
    }

    [AvaloniaTest]
    public async Task Mobile_hdr_cache_follows_negotiated_viewers_and_the_watched_editor()
    {
        TestGpu.RequireAnyDevice();
        await using var host = await RelayHost.StartAsync();
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("mobile-hdr-lifetime", 320, 240);
        var config = editor.GetRequiredService<GlobalConfiguration>().EditorConfig;
        var oldMode = config.ToneMappingMode.Value;
        bool oldHdr = config.UseHdrPreview.Value;
        bool oldCache = config.IsFrameCacheEnabled.Value;
        var mobile = new MobilePreviewTabViewModel(editor) { CreateEncoder = InstantEncoder.Create, CreateAudioEncoder = InstantEncoder.CreateAudio };
        try
        {
            config.UseHdrPreview.Value = false;
            config.ToneMappingMode.Value = UIToneMappingOperator.Auto;
            config.IsFrameCacheEnabled.Value = true;
            Assert.That(editor.OpenToolTab(mobile), Is.True);
            await mobile.StartSharingAsync(host.Session);
            var server = mobile.Server!;
            var socket = await host.AcceptAsync();
            await Roster(socket, ["one", "two"]);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Player.IsCleanPreviewEnabled);
            var cache = editor.FrameCacheManager.Value;

            async Task Offer(string id, bool hdr, bool linear)
            {
                await OfferViewer(server, id, hdr);
                HeadlessTestHelpers.Settle();
                Assert.That(cache.Options.PreserveLinearLight, Is.EqualTo(linear), $"Viewer {id}, HDR={hdr}");
            }

            await Offer("one", false, false);
            editor.Player.QueuePreviewRender();
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(cache.TryGet(0, out var sdr), Is.True);
            using (sdr) Assert.That(sdr!.Value.ColorType, Is.EqualTo(BitmapColorType.Bgra8888));
            await Offer("two", true, true);
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(cache.TryGet(0, out var hdrFrame), Is.True);
            using (hdrFrame) Assert.That(hdrFrame!.Value.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));

            await Offer("one", true, true);
            await Offer("two", false, true);
            await Offer("one", false, false);
            await Offer("one", true, true);
            // A replacement without VP9 profile 2 is rejected and drops the previous peer.
            await server.SignalAsync("one", JsonSerializer.SerializeToElement(new
            {
                type = "offer",
                connectionId = "rejected",
                sdp = PreviewTransportTests.Offer,
                hdr = true
            }), CancellationToken.None);
            HeadlessTestHelpers.Settle();
            Assert.That(cache.Options.PreserveLinearLight, Is.False);
            await Offer("one", true, true);
            await Roster(socket, ["two"]);
            await HeadlessTestHelpers.WaitUntilAsync(() => !cache.Options.PreserveLinearLight);
            Assert.That(editor.Player.IsCleanPreviewEnabled, Is.True);

            await Offer("two", true, true);
            config.UseHdrPreview.Value = true;
            await Roster(socket, []);
            await HeadlessTestHelpers.WaitUntilAsync(() => !editor.Player.IsCleanPreviewEnabled);
            Assert.That(cache.Options.PreserveLinearLight, Is.True);
            config.UseHdrPreview.Value = false;
            Assert.That(cache.Options.PreserveLinearLight, Is.False);

            await Roster(socket, ["two"]);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Player.IsCleanPreviewEnabled);
            await Offer("two", true, true);
            AgentHostTestHelpers.OpenScene(TestShell.Editor, TestShell.ProjectRoot(editor), "other");
            await HeadlessTestHelpers.WaitUntilAsync(() => !mobile.IsSharing.Value);
            var other = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.That(other, Is.Not.SameAs(editor));
            Assert.That(cache.Options.PreserveLinearLight, Is.False);
            Assert.That(other.FrameCacheManager.Value.Options.PreserveLinearLight, Is.False);
        }
        finally
        {
            await mobile.StopSharingAsync();
            editor.CloseToolTab(mobile);
            config.IsFrameCacheEnabled.Value = oldCache;
            config.ToneMappingMode.Value = oldMode;
            config.UseHdrPreview.Value = oldHdr;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(UIToneMappingOperator.Auto)]
    [TestCase(UIToneMappingOperator.None)]
    [TestCase(UIToneMappingOperator.Reinhard)]
    public async Task Mobile_hdr_cache_preserves_highlights(UIToneMappingOperator mode)
    {
        TestGpu.RequireAnyDevice();
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("mobile-hdr", 320, 240);
        var config = editor.GetRequiredService<GlobalConfiguration>().EditorConfig;
        var oldMode = config.ToneMappingMode.Value;
        bool oldHdr = config.UseHdrPreview.Value;
        bool oldCache = config.IsFrameCacheEnabled.Value;
        try
        {
            config.UseHdrPreview.Value = false;
            config.ToneMappingMode.Value = mode;
            config.IsFrameCacheEnabled.Value = true;
            await TestShell.AddElementAsync(editor, () => new RectShape
            {
                Width = { Value = 200 },
                Height = { Value = 160 },
                Fill = { Value = new SolidColorBrush(Colors.White) },
                FilterEffect = { Value = new ColorGrading { Exposure = { Value = 2 } } }
            }, MediaTime.Zero, MediaTime.FromSeconds(10));
            await using var server = MobilePreviewServer.StartDirect("phone", (_, _) => { }, InstantEncoder.Create);
            await OfferViewer(server, "phone", true);
            Assert.That(server.HasViewer, Is.True);
            using var mobile = new MobilePreviewPlayer(editor.Player, server);
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            var cache = editor.FrameCacheManager.Value;
            cache.Clear();
            ushort Render()
            {
                editor.Player.QueuePreviewRender();
                RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
                using var image = editor.Player.GetCleanPreviewFrame().Image!;
                var (width, height) = MobilePreviewServer.FrameSize(image.Value, relayed: true);
                using var converter = new MobilePreviewServer.FrameConverter(width, height, hdr: true);
                var data = converter.Convert(image.Value, mode, 0);
                // The center of the white rectangle, red channel of the 16-bit RGBA PQ frame.
                int center = (height / 2 * width + width / 2) * 8;
                return BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(center));
            }

            ushort fresh = Render();
            Assert.That(cache.TryGet(0, out var entry), Is.True);
            entry!.Dispose();
            ushort cached = Render();
            Assert.That(fresh / 65535d, Is.GreaterThan(0.7));
            Assert.That(cached, Is.EqualTo(fresh));
        }
        finally
        {
            config.IsFrameCacheEnabled.Value = oldCache;
            config.ToneMappingMode.Value = oldMode;
            config.UseHdrPreview.Value = oldHdr;
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public void Hdr_conversion_preserves_highlights_above_reference_white()
    {
        using var bitmap = new Bitmap(32, 32, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        var (width, height) = MobilePreviewServer.FrameSize(bitmap, relayed: true);
        using var converter = new MobilePreviewServer.FrameConverter(width, height, hdr: true);
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)1, (Half)1, (Half)1, (Half)1));
        ushort white = BinaryPrimitives.ReadUInt16LittleEndian(converter.Convert(bitmap, UIToneMappingOperator.ACES, 0));
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)4, (Half)4, (Half)4, (Half)1));
        ushort highlight = BinaryPrimitives.ReadUInt16LittleEndian(converter.Convert(bitmap, UIToneMappingOperator.ACES, 0));
        Assert.That(white / 65535d, Is.EqualTo(0.581).Within(0.01), "PQ reference white is 203 nits.");
        Assert.That(highlight / 65535d, Is.EqualTo(0.73).Within(0.02));
        Assert.That(highlight, Is.GreaterThan(white));
    }

    [TestCase(UIToneMappingOperator.None, 0f, 0.25f, 137)]
    [TestCase(UIToneMappingOperator.None, 0f, 2f, 255)]
    // An SDR preview shows no HDR, so Auto clips as None does where FitToDisplay rolls off.
    [TestCase(UIToneMappingOperator.Auto, 0f, 1f, 255)]
    [TestCase(UIToneMappingOperator.Auto, 0f, 2f, 255)]
    [TestCase(UIToneMappingOperator.Reinhard, 0f, 0.25f, 124)]
    [TestCase(UIToneMappingOperator.Reinhard, 1f, 0.25f, 156)]
    [TestCase(UIToneMappingOperator.Reinhard, 0f, 4f, 231)]
    [TestCase(UIToneMappingOperator.ACES, 0f, 4f, 252)]
    [TestCase(UIToneMappingOperator.Hable, 0f, 4f, 220)]
    [TestCase(UIToneMappingOperator.FitToDisplay, 0f, 0.25f, 137)]
    [TestCase(UIToneMappingOperator.FitToDisplay, 0f, 1f, 229)]
    [TestCase(UIToneMappingOperator.FitToDisplay, 0f, 2f, 250)]
    [TestCase(UIToneMappingOperator.FitToDisplay, -1f, 4f, 250)]
    public void Linear_frames_are_tone_mapped_and_encoded_as_sdr(UIToneMappingOperator mode, float exposure, float intensity, int expected)
    {
        using var bitmap = new Bitmap(32, 32, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)intensity, (Half)intensity, (Half)intensity, (Half)1));
        using var decoded = SdrBitmap(bitmap, mode, exposure);
        SKColor pixel = decoded.GetPixel(16, 16);
        Assert.That(pixel.Red, Is.EqualTo(expected).Within(3));
        Assert.That(pixel.Green, Is.EqualTo(expected).Within(3));
        Assert.That(pixel.Blue, Is.EqualTo(expected).Within(3));
    }

    [Test]
    public void Fit_to_display_rolls_colors_off_without_shifting_their_hue()
    {
        using var bitmap = new Bitmap(32, 32, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)4, (Half)2, (Half)1, (Half)1));
        using var clipped = SdrBitmap(bitmap, UIToneMappingOperator.None, 0);
        using var fitted = SdrBitmap(bitmap, UIToneMappingOperator.FitToDisplay, 0);

        // Every channel is above 1.0, so clipping each one turns the orange white.
        SKColor white = clipped.GetPixel(16, 16);
        Assert.That((white.Red, white.Green, white.Blue), Is.EqualTo(((byte)255, (byte)255, (byte)255)));

        // The largest channel rolls off just under 1.0 and the others keep their 4:2:1 ratio to it.
        SKColor pixel = fitted.GetPixel(16, 16);
        Assert.That(pixel.Red, Is.EqualTo(255).Within(3));
        Assert.That(pixel.Green, Is.EqualTo(187).Within(3));
        Assert.That(pixel.Blue, Is.EqualTo(137).Within(3));
    }

    // Below the roll-off, FitToDisplay leaves every color sRGB holds as it is, the saturated ones on its edge included.
    [TestCase(0.4f, 0f, 0f)]
    [TestCase(0f, 0.4f, 0f)]
    [TestCase(0f, 0f, 0.4f)]
    [TestCase(0.3f, 0.1f, 0.02f)]
    public void Fit_to_display_leaves_colors_inside_srgb_as_they_are(float red, float green, float blue)
    {
        using var bitmap = LinearFrame(red, green, blue);
        using var clipped = SdrBitmap(bitmap, UIToneMappingOperator.None, 0);
        using var fitted = SdrBitmap(bitmap, UIToneMappingOperator.FitToDisplay, 0);

        SKColor expected = clipped.GetPixel(16, 16);
        SKColor pixel = fitted.GetPixel(16, 16);
        Assert.That((int)pixel.Red, Is.EqualTo((int)expected.Red).Within(red == 0 ? 0 : 1));
        Assert.That((int)pixel.Green, Is.EqualTo((int)expected.Green).Within(green == 0 ? 0 : 1));
        Assert.That((int)pixel.Blue, Is.EqualTo((int)expected.Blue).Within(blue == 0 ? 0 : 1));
    }

    [Test]
    public void Fit_to_display_desaturates_colors_outside_srgb_at_their_luminance()
    {
        // BT.2020's green at 35%, below the roll-off, which sRGB needs negative red and blue for.
        using var bitmap = LinearFrame(-0.2057f, 0.3965f, -0.0352f);
        using var clipped = SdrBitmap(bitmap, UIToneMappingOperator.None, 0);
        using var fitted = SdrBitmap(bitmap, UIToneMappingOperator.FitToDisplay, 0);

        // Clipping the negative channels leaves sRGB's own green, a fifth brighter than the color.
        SKColor green = clipped.GetPixel(16, 16);
        Assert.That(green.Red, Is.EqualTo(0));
        Assert.That(green.Green, Is.EqualTo(169).Within(2));
        Assert.That(green.Blue, Is.EqualTo(0));
        Assert.That(Luminance(green), Is.EqualTo(0.284).Within(0.005));

        // Moving toward the gray of the color's luminance keeps that luminance and the hue, a bluer green than
        // sRGB's, and stops where red reaches zero.
        SKColor pixel = fitted.GetPixel(16, 16);
        Assert.That(pixel.Red, Is.EqualTo(0));
        Assert.That(pixel.Green, Is.EqualTo(154).Within(2));
        Assert.That(pixel.Blue, Is.EqualTo(85).Within(2));
        Assert.That(Luminance(pixel), Is.EqualTo(0.237).Within(0.005));
    }

    [Test]
    public void Fit_to_display_fits_bright_colors_outside_srgb_on_both_counts()
    {
        // BT.2020's red at reference white: brighter than sRGB's red and outside sRGB.
        using var bitmap = LinearFrame(1.6605f, -0.1246f, -0.0182f);
        using var clipped = SdrBitmap(bitmap, UIToneMappingOperator.None, 0);
        using var fitted = SdrBitmap(bitmap, UIToneMappingOperator.FitToDisplay, 0);

        SKColor red = clipped.GetPixel(16, 16);
        Assert.That((red.Red, red.Green, red.Blue), Is.EqualTo(((byte)255, (byte)0, (byte)0)));

        // It moves into sRGB first, where its blue is 6% of its red, and then rolls off below 1.0 with that ratio.
        SKColor pixel = fitted.GetPixel(16, 16);
        Assert.That(pixel.Red, Is.EqualTo(237).Within(2));
        Assert.That(pixel.Green, Is.EqualTo(0));
        Assert.That(pixel.Blue, Is.EqualTo(63).Within(2));
    }

    [AvaloniaTest]
    public void Mobile_sdr_colors_match_the_editor_surface()
    {
        using var bitmap = Ref<Bitmap>.Create(new Bitmap(32, 32, BitmapColorType.RgbaF16,
            BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb));
        bitmap.Value.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)4, (Half)4, (Half)4, (Half)1));
        var image = new Beutl.Controls.BitmapView { Source = bitmap, ToneMapping = UIToneMappingOperator.Reinhard };
        var window = new Window { Content = image, Width = 64, Height = 64 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            using var screen = window.CaptureRenderedFrame()!;
            using var preview = SdrBitmap(bitmap.Value, UIToneMappingOperator.Reinhard, 0);
            var expected = HeadlessTestHelpers.ReadPixel(screen, new Avalonia.PixelPoint(32, 32));
            SKColor actual = preview.GetPixel(16, 16);
            Assert.That((int)actual.Red, Is.EqualTo(expected.R).Within(3));
            Assert.That((int)actual.Green, Is.EqualTo(expected.G).Within(3));
            Assert.That((int)actual.Blue, Is.EqualTo(expected.B).Within(3));
        }
        finally { image.Source = null; window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Presentation_and_mobile_outputs_have_independent_lifetimes(bool closePresentationFirst)
    {
        await using var host = await RelayHost.StartAsync();
        TestGpu.RequireAnyDevice();
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("mobile-preview", 320, 240);
        var owner = new Window { Content = new EditView { DataContext = editor }, Width = 1100, Height = 800 };
        var presentation = new PresentationWindow(editor.Player);
        MobilePreviewTabViewModel? mobile = null;
        try
        {
            await TestShell.AddElementAsync(editor, () => new RectShape
            {
                Width = { Value = 60 },
                Height = { Value = 50 },
                Fill = { Value = new SolidColorBrush(Colors.Red) }
            }, MediaTime.Zero, MediaTime.FromSeconds(10));
            editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Last());
            owner.Show();
            HeadlessTestHelpers.Render();
            var playerView = owner.GetVisualDescendants().OfType<PlayerView>().Single();
            void OpenMobile()
            {
                var button = playerView.GetVisualDescendants().OfType<Button>()
                    .Single(button => AutomationProperties.GetName(button) == Beutl.Language.Strings.PresentationWindow);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                HeadlessTestHelpers.Render();
                var popup = owner.OpenedPopups.Single(popup => popup.Child is FAMenuFlyoutPresenter);
                HeadlessCapture.SaveIfRequested(owner, nameof(MobilePreviewTests), "projection-menu");
                var item = ((FAMenuFlyoutPresenter)popup.Child!).Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == Beutl.Language.Strings.MobilePreview);
                item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                popup.IsOpen = false;
            }
            OpenMobile();
            mobile = editor.FindToolTab<MobilePreviewTabViewModel>()!;
            Assert.That(mobile, Is.Not.Null);
            Assert.That(mobile.Extension.Header, Is.Null);
            HeadlessTestHelpers.Render();
            MobilePreviewTabView View() => owner.GetVisualDescendants().OfType<MobilePreviewTabView>().Single();
            void AssertPage(string name)
            {
                foreach (string page in new[] { "StartPage", "ConnectionPage", "DetailsPage" })
                    Assert.That(View().FindControl<ScrollViewer>(page)!.IsEffectivelyVisible, Is.EqualTo(page == name), page);
            }
            void Capture(string name)
            {
                HeadlessCapture.SaveIfRequested(owner, nameof(MobilePreviewTests), name);
                if (!HeadlessCapture.IsRequested || !closePresentationFirst) return;
                var theme = owner.RequestedThemeVariant;
                owner.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                HeadlessTestHelpers.Render();
                HeadlessCapture.SaveIfRequested(owner, nameof(MobilePreviewTests), name + "-dark");
                owner.RequestedThemeVariant = theme;
                HeadlessTestHelpers.Render();
            }
            AssertPage("StartPage");
            Capture("desktop-ready");
            var start = View().FindControl<Button>("StartButton")!;
            var icon = View().FindControl<FluentIcons.Avalonia.Fluent.FluentIcon>("StartIcon")!;
            var progress = View().FindControl<Beutl.Controls.ProgressRing>("StartProgress")!;
            var buttonSize = start.Bounds.Size;
            mobile.IsBusy.Value = true;
            await Task.Delay(250);
            HeadlessTestHelpers.Render();
            Assert.That(start.IsEnabled, Is.False);
            Assert.That(icon.IsEffectivelyVisible, Is.False);
            Assert.That(progress.IsEffectivelyVisible && progress.IsIndeterminate, Is.True);
            Assert.That(start.Bounds.Size, Is.EqualTo(buttonSize));
            Capture("desktop-starting");
            mobile.IsBusy.Value = false;
            HeadlessTestHelpers.Render();
            Assert.That(start.IsEnabled && icon.IsEffectivelyVisible, Is.True);
            Assert.That(progress.IsEffectivelyVisible, Is.False);
            presentation.ShowOnScreen(owner, null, false);
            OpenMobile();
            Assert.That(editor.FindToolTab<MobilePreviewTabViewModel>(), Is.SameAs(mobile));
            Assert.That(editor.DockHost.Factory.EnumerateTools().Count(t => t.ToolContext is MobilePreviewTabViewModel), Is.EqualTo(1));
            await mobile.StartSharingAsync(host.Session);
            var server = mobile.Server!;
            var socket = await host.AcceptAsync();
            HeadlessTestHelpers.Render();
            AssertPage("ConnectionPage");
            Assert.That(View().FindControl<Button>("DetailsButton")!.IsEffectivelyVisible, Is.False);
            Capture("desktop-waiting");
            await Roster(socket, ["one"]);
            // The server roster changes before the UI-thread callback switches the page.
            await HeadlessTestHelpers.WaitUntilAsync(() => mobile.ShowDetails.Value);
            HeadlessTestHelpers.Settle();
            AssertPage("DetailsPage");
            Assert.That(View().FindControl<Button>("DetailsButton")!.IsEffectivelyVisible, Is.False);
            editor.Player.QueuePreviewRender();
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            using var cleanFrame = editor.Player.GetCleanPreviewFrame().Image!;
            using var clean = SdrBitmap(cleanFrame.Value, UIToneMappingOperator.None, 0);
            Assert.That(clean.Pixels.Count(p => p.Red > 200 && p.Green < 60 && p.Blue < 60), Is.GreaterThan(0));
            Assert.That(clean.Pixels.Count(p => p.Red > 240 && p.Green > 240 && p.Blue > 240), Is.Zero);
            Capture("desktop-sharing");
            Assert.That(editor.OpenToolTab(new PreviewSettingsTabViewModel(editor)), Is.True);
            HeadlessTestHelpers.Render();
            Assert.That(mobile.Server, Is.SameAs(server), "Selecting another tool must keep sharing alive.");
            OpenMobile();
            HeadlessTestHelpers.Render();
            AssertPage("DetailsPage");
            View().FindControl<Button>("AddDeviceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render();
            AssertPage("ConnectionPage");
            Assert.That(View().FindControl<Button>("DetailsButton")!.IsEffectivelyVisible, Is.True);
            Assert.That(View().FindControl<Image>("QrImage")!.Source, Is.SameAs(mobile.QrImage.Value));

            await Roster(socket, [], ["one"]);
            await HeadlessTestHelpers.WaitUntilAsync(() => server.GetClients().Length == 0);
            HeadlessTestHelpers.Settle();
            AssertPage("ConnectionPage");
            View().FindControl<Button>("DetailsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render();
            AssertPage("DetailsPage");
            Capture("desktop-offline-device");
            await Roster(socket, ["one"]);
            await HeadlessTestHelpers.WaitUntilAsync(() => server.GetClients().Length == 1);
            // The mobile player acquires the clean preview in a UI-thread post raised after the server's client
            // list changes, so wait for its consumer next to the presentation window's, not for the client count.
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Player.CleanPreviewConsumerCount == 2);
            HeadlessTestHelpers.Settle();

            if (closePresentationFirst)
            {
                presentation.Close();
                Assert.That(editor.Player.IsCleanPreviewEnabled, Is.True);
                await mobile.StopSharingAsync();
            }
            else
            {
                await mobile.StopSharingAsync();
                Assert.That(editor.Player.IsCleanPreviewEnabled, Is.True);
                presentation.Close();
            }
            Assert.That(editor.Player.IsCleanPreviewEnabled, Is.False);
            Assert.That(editor.Player.CleanPreviewImage.Value, Is.Null);
            HeadlessTestHelpers.Render();
            AssertPage("StartPage");

            await mobile.StartSharingAsync(host.Session);
            Assert.That(mobile.Server, Is.Not.SameAs(server));
            HeadlessTestHelpers.Render();
            AssertPage("ConnectionPage");
            Assert.That(View().FindControl<Button>("DetailsButton")!.IsEffectivelyVisible, Is.False);
            if (closePresentationFirst) TestShell.Editor.SelectedTabItem.Value = null;
            else editor.CloseToolTab(mobile);
            await mobile.StopSharingAsync();
            Assert.That(mobile.IsSharing.Value, Is.False);
            Assert.That(mobile.Server, Is.Null);
        }
        finally
        {
            if (mobile is not null)
            {
                editor.CloseToolTab(mobile);
                await mobile.StopSharingAsync();
            }
            presentation.Close();
            owner.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Paired_controls_follow_the_player_and_seek_safely_during_playback()
    {
        await using var host = await RelayHost.StartAsync();
        TestGpu.RequireAnyDevice();
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("mobile-controls", 320, 240);
        var owner = new Window();
        var mobile = new MobilePreviewTabViewModel(editor);
        try
        {
            await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, MediaTime.FromSeconds(120));
            owner.Show();
            Assert.That(editor.OpenToolTab(mobile), Is.True);
            await mobile.StartSharingAsync(host.Session);
            var server = mobile.Server!;
            var socket = await host.AcceptAsync();
            await Roster(socket, ["one"]);
            await HeadlessTestHelpers.WaitUntilAsync(() => server.GetClients().Length == 1, pump: false);

            editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(1);
            int request = 0;
            async Task<bool> Control(string action, double position = 0)
            {
                int id = ++request;
                await SendMessage(socket, new { type = "signal", id = "one", signal = new { type = "control", requestId = id, action, position } });
                var result = await ReadSignal(socket, m => m.GetProperty("type").GetString() == "control-result" && m.GetProperty("requestId").GetInt32() == id);
                return result.GetProperty("ok").GetBoolean();
            }

            Assert.That(await Control("play"), Is.True);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Player.CurrentFrame.Value > MediaTime.FromSeconds(1.1), pump: false);
            Assert.That(await Control("seek", 2.5), Is.True);
            Assert.That(editor.Player.IsPlaying.Value, Is.False);
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            MediaTime frame = MediaTime.FromFrames(1, editor.Player.GetFrameRate());
            Assert.That(await Control("next"), Is.True);
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(2.5) + frame));
            Assert.That(await Control("previous"), Is.True);
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(await Control("play"), Is.True);
            Assert.That(await Control("pause"), Is.True);
            Assert.That(editor.Player.IsPlaying.Value, Is.False);

            editor.IsEnabled.Value = false;
            var before = editor.Player.CurrentFrame.Value;
            Assert.That(await Control("next"), Is.False);
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(before));
            editor.IsEnabled.Value = true;
            MediaTime end = editor.Player.Duration.Value;
            Assert.That(await Control("seek", double.MaxValue), Is.True);
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(end));
            Assert.That(await Control("next"), Is.True, "Stepping follows the desktop even beyond the scene end.");
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(end + frame));
            Assert.That(await Control("seek", 0), Is.True);
            Assert.That(await Control("previous"), Is.True);
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(-frame));
        }
        finally
        {
            editor.IsEnabled.Value = true;
            await editor.Player.Pause();
            editor.CloseToolTab(mobile);
            await mobile.StopSharingAsync();
            owner.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public async Task Disconnecting_a_viewer_cancels_its_queued_controls()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one", "two"]);
        await WaitUntil(() => server.GetClients().Length == 2);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;
        server.ControlRequested = async (_, _, ct) =>
        {
            Interlocked.Increment(ref applied);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return true;
        };
        Task Control(string id, int requestId) => SendMessage(relay, new
        {
            type = "signal",
            id,
            signal = new { type = "control", requestId, action = "next" }
        });
        try
        {
            await Control("one", 1);
            await entered.Task.WaitAsync(TestLimits.Hang);
            await Control("two", 2);
            server.Disconnect("two");
            release.TrySetResult();
            await Control("one", 3);
            await ReadSignal(relay, m => m.GetProperty("type").GetString() == "control-result" && m.GetProperty("requestId").GetInt32() == 3);
            Assert.That(applied, Is.EqualTo(2), "The revoked device's queued command must not run; the remaining device still works.");
        }
        finally { release.TrySetResult(); }
    }

    [Test]
    public void Repeated_key_frame_requests_hold_the_relayed_settings_longer_each_time()
    {
        var backoff = new MobilePreviewServer.CongestionBackoff();
        TimeSpan? Request(double seconds) => backoff.KeyFrameRequested(TimeSpan.FromSeconds(seconds));
        TimeSpan? Burst(double seconds) => Request(seconds) ?? Request(seconds + 1) ?? Request(seconds + 2);

        // Requests further apart than the window never add up; three within it start a hold.
        Assert.That(new[] { 0, 11, 22, 25 }.Select(time => Request(time)).ToArray(), Is.All.Null);
        Assert.That(Request(27), Is.EqualTo(TimeSpan.FromSeconds(30)));
        Assert.That(backoff.IsCongested(TimeSpan.FromSeconds(56)), Is.True);
        Assert.That(backoff.IsCongested(TimeSpan.FromSeconds(57)), Is.False);
        Assert.That(Burst(40), Is.Null, "Requests during a hold neither count nor extend it.");

        // Losing packets again soon after a hold doubles the next one, up to five minutes.
        Assert.That(Burst(60), Is.EqualTo(TimeSpan.FromSeconds(60)));
        Assert.That(Burst(130), Is.EqualTo(TimeSpan.FromSeconds(120)));
        Assert.That(Burst(260), Is.EqualTo(TimeSpan.FromSeconds(240)));
        Assert.That(Burst(510), Is.EqualTo(TimeSpan.FromMinutes(5)));
        // Five quiet minutes after the last hold start over.
        Assert.That(Burst(1112), Is.EqualTo(TimeSpan.FromSeconds(30)));
    }

    [Test]
    public void Key_frame_requests_right_after_connecting_do_not_count()
    {
        var backoff = new MobilePreviewServer.CongestionBackoff();
        backoff.Connected(TimeSpan.FromSeconds(100));
        Assert.That(new[] { 100.5, 101, 104.9 }.Select(time => backoff.KeyFrameRequested(TimeSpan.FromSeconds(time))).ToArray(), Is.All.Null);
        Assert.That(new[] { 106, 107 }.Select(time => backoff.KeyFrameRequested(TimeSpan.FromSeconds(time))).ToArray(), Is.All.Null);
        Assert.That(backoff.KeyFrameRequested(TimeSpan.FromSeconds(108)), Is.EqualTo(TimeSpan.FromSeconds(30)));
    }

    [Test]
    public async Task A_direct_viewer_that_keeps_asking_for_key_frames_moves_the_stream_to_the_relayed_settings()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one"]);
        await WaitUntil(() => server.GetClients().Length == 1);
        await SendMessage(relay, new
        {
            type = "signal",
            id = "one",
            signal = new { type = "offer", connectionId = "direct", sdp = PreviewTransportTests.Offer }
        });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var peers = (Dictionary<string, MobilePreviewServer.Viewer>)typeof(MobilePreviewServer).GetField("_peers", flags)!.GetValue(server)!;
        await WaitUntil(() => peers.Count == 1);
        object gate = typeof(MobilePreviewServer).GetField("_gate", flags)!.GetValue(server)!;
        var usesRelayedSettings = typeof(MobilePreviewServer).GetMethod("UsesRelayedSettings", flags)!;
        var onTransportMessage = typeof(MobilePreviewServer).GetMethod("OnTransportMessage", flags)!;
        bool Relayed() { lock (gate) return (bool)usesRelayedSettings.Invoke(server, null)!; }
        void Report(PreviewTransportEventKind kind, string value = "") => onTransportMessage.Invoke(server,
            [new PreviewTransportEvent(kind, "one", "direct", false, value)]);
        void RequestKeyFrames(int count)
        {
            for (int i = 0; i < count; i++) Report(PreviewTransportEventKind.KeyFrame);
        }

        // A browser asks for key frames to start decoding, both before and right after its connection is up.
        RequestKeyFrames(3);
        Assert.That(Relayed(), Is.False, "Requests before connecting do not count.");
        Report(PreviewTransportEventKind.State, "connected");
        RequestKeyFrames(3);
        Assert.That(Relayed(), Is.False, "Requests right after connecting do not count.");

        // As if the viewer had connected long enough ago.
        var congestion = (Dictionary<string, MobilePreviewServer.CongestionBackoff>)typeof(MobilePreviewServer)
            .GetField("_congestion", flags)!.GetValue(server)!;
        lock (gate) congestion["one"].Connected(-MobilePreviewServer.CongestionBackoff.Settling);
        RequestKeyFrames(2);
        Assert.That(Relayed(), Is.False, "One lost key frame can bring two requests.");
        RequestKeyFrames(1);
        Assert.That(Relayed(), Is.True);
    }

    [TestCase(RemotePreviewQuality.Full)]
    [TestCase(RemotePreviewQuality.Reduced)]
    public async Task A_paused_frame_is_sent_again_when_the_end_of_a_hold_brings_better_settings(RemotePreviewQuality quality)
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one"]);
        await WaitUntil(() => server.GetClients().Length == 1);
        await SendMessage(relay, new
        {
            type = "signal",
            id = "one",
            signal = new { type = "offer", connectionId = "direct", sdp = PreviewTransportTests.Offer }
        });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var peers = (Dictionary<string, MobilePreviewServer.Viewer>)typeof(MobilePreviewServer).GetField("_peers", flags)!.GetValue(server)!;
        await WaitUntil(() => peers.Count == 1);
        object gate = typeof(MobilePreviewServer).GetField("_gate", flags)!.GetValue(server)!;
        var congestion = (Dictionary<string, MobilePreviewServer.CongestionBackoff>)typeof(MobilePreviewServer)
            .GetField("_congestion", flags)!.GetValue(server)!;
        var keyFrame = typeof(MobilePreviewServer).GetField("_keyFrame", flags)!;
        var usesRelayedSettings = typeof(MobilePreviewServer).GetMethod("UsesRelayedSettings", flags)!;
        var onKeyFrameRequested = typeof(MobilePreviewServer).GetMethod("OnKeyFrameRequested", flags)!;
        bool Relayed() { lock (gate) return (bool)usesRelayedSettings.Invoke(server, null)!; }

        server.SetQuality("one", quality);
        // A viewer that connected long enough ago, with a short hold.
        var backoff = new MobilePreviewServer.CongestionBackoff(TimeSpan.FromSeconds(1));
        backoff.Connected(-MobilePreviewServer.CongestionBackoff.Settling);
        lock (gate) congestion["one"] = backoff;
        // With nothing published, a key frame request stays pending, so it shows the paused frame being asked for again.
        keyFrame.SetValue(server, 0);
        for (int i = 0; i < MobilePreviewServer.CongestionBackoff.Requests; i++) onKeyFrameRequested.Invoke(server, ["one"]);
        Assert.That(Relayed(), Is.True);
        if (quality == RemotePreviewQuality.Reduced)
        {
            await WaitUntil(() => !Relayed());
            await Task.Delay(300);
            Assert.That((int)keyFrame.GetValue(server)!, Is.Zero, "The reduced quality has the same settings without the hold.");
            return;
        }
        await WaitUntil(() => (int)keyFrame.GetValue(server)! == 1);
        Assert.That(Relayed(), Is.False, "The frame is asked for again once the hold has ended, not before.");
    }

    [AvaloniaTest]
    public async Task Closing_during_startup_leaves_no_relay_or_preview_consumer()
    {
        await using var host = await RelayHost.StartAsync();
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("mobile-preview-cancel");
        var owner = new Window();
        var mobile = new MobilePreviewTabViewModel(editor);
        try
        {
            owner.Show();
            Assert.That(editor.OpenToolTab(mobile), Is.True);
            Task start = mobile.StartSharingAsync(host.Session);
            editor.CloseToolTab(mobile);
            try { await start; } catch (OperationCanceledException) { }
            await mobile.StopSharingAsync();
            Assert.That(mobile.Server, Is.Null);
            Assert.That(editor.Player.IsCleanPreviewEnabled, Is.False);
        }
        finally { owner.Close(); await TestReset.ResetShellAsync(); }
    }

    private static async Task SendMessage(WebSocket socket, object message)
        => await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    private static Task Roster(WebSocket socket, string[] connected, string[]? paired = null)
        => SendMessage(socket, new
        {
            clients = connected.Select(id => new { id, address = "Phone " + id }),
            paired = (paired ?? connected).Select(id => new { id, address = "Phone " + id })
        });

    private static async Task<JsonElement> ReadSignal(WebSocket socket, Func<JsonElement, bool> predicate)
    {
        var message = await ReadMessage(socket, m => m.GetProperty("type").GetString() == "signal" && predicate(m.GetProperty("signal")));
        return message.GetProperty("signal").Clone();
    }

    // Only the test host listens on HTTP. It supplies authenticated publisher signaling,
    // while the production desktop owns neither pairing endpoints nor viewer assets.
    private sealed class RelayHost(WebApplication app) : IAsyncDisposable
    {
        private readonly Channel<WebSocket> _sockets = Channel.CreateUnbounded<WebSocket>();
        private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal PreviewSessionResponse Session { get; private set; } = null!;

        internal static async Task<RelayHost> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var host = new RelayHost(app);
            app.UseWebSockets();
            app.Run(async context =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await host._sockets.Writer.WriteAsync(socket);
                await host._stop.Task;
            });
            await app.StartAsync();
            host.Session = new PreviewSessionResponse(new Uri("https://beutl.beditor.net/preview/" + new string('a', 64) + "/" + Guid.NewGuid() + "/"),
                new UriBuilder(app.Urls.Single()) { Scheme = "ws" }.Uri, "test-publisher", "123456", DateTimeOffset.UtcNow.AddMinutes(10));
            return host;
        }

        internal async Task<WebSocket> AcceptAsync()
        {
            using var timeout = new CancellationTokenSource(TestLimits.Hang);
            return await _sockets.Reader.ReadAsync(timeout.Token);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.TrySetResult();
            await app.DisposeAsync();
        }
    }

    private static async Task<JsonElement> ReadMessage(WebSocket socket, Func<JsonElement, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        byte[] buffer = new byte[65536];
        while (true)
        {
            int count = 0;
            ValueWebSocketReceiveResult message;
            do
            {
                message = await socket.ReceiveAsync(buffer.AsMemory(count), timeout.Token);
                Assert.That(message.MessageType, Is.EqualTo(WebSocketMessageType.Text));
                count += message.Count;
            } while (!message.EndOfMessage);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (predicate(json.RootElement)) return json.RootElement.Clone();
        }
    }

    private static Bitmap LinearFrame(float red, float green, float blue)
    {
        var bitmap = new Bitmap(32, 32, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)red, (Half)green, (Half)blue, (Half)1));
        return bitmap;
    }

    // The relative luminance of an 8-bit sRGB pixel.
    private static double Luminance(SKColor color)
    {
        static double Linear(byte value)
        {
            double c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(color.Red) + 0.7152 * Linear(color.Green) + 0.0722 * Linear(color.Blue);
    }

    private static SKBitmap SdrBitmap(Bitmap image, UIToneMappingOperator mode, float exposure)
    {
        var (width, height) = MobilePreviewServer.FrameSize(image, relayed: true);
        var result = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var converter = new MobilePreviewServer.FrameConverter(width, height, hdr: false);
        byte[] pixels = converter.Convert(image, mode, exposure);
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, result.GetPixels(), pixels.Length);
        return result;
    }

    private static Ref<Bitmap> SolidFrame(byte red, byte green, byte blue)
    {
        var bitmap = new Bitmap(16, 16);
        bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(red, green, blue, 255));
        return Ref<Bitmap>.Create(bitmap);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TestLimits.Hang);
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
}
