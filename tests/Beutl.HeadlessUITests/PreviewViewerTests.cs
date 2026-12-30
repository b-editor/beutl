using System.Collections.Concurrent;
using System.Diagnostics;
using Beutl.Audio;
using Beutl.Media;
using Beutl.PreviewStreaming;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// Both ends of a preview stream on this computer, with a real connection between them. The codecs are left out: the test sends what an
// encoder could have made, and looks at what the decoders get.
[NonParallelizable]
public sealed class PreviewViewerTests
{
    private sealed class Decoder(ConcurrentQueue<byte[]> decoded, Func<Task> hold) : IPreviewDecoder
    {
        public Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        // A picture as wide as its number, which is the second byte.
        public async Task<Bitmap?> DecodePictureAsync(byte[] packet, CancellationToken cancellationToken)
        {
            decoded.Enqueue(packet);
            await hold().WaitAsync(cancellationToken);
            return new Bitmap(packet[1] + 1, 1);
        }

        public Task<float[]> DecodeSoundAsync(byte[] packet, CancellationToken cancellationToken)
        {
            decoded.Enqueue(packet);
            return Task.FromResult(new float[960 * 2]);
        }

        public void Dispose()
        {
        }
    }

    private sealed class Link : IAsyncDisposable
    {
        private const string Id = "computer";
        private readonly PreviewTransport _host;

        public Link(TimeSpan? delay = null)
        {
            _host = new PreviewTransport(OnHostTold);
            Viewer = new PreviewViewer(
                [], relayOnly: false, OnViewerTold, picture =>
                {
                    using (picture) Shown.Enqueue(picture.Width - 1);
                }, Failures.Enqueue, () => throw new InvalidOperationException("There is no sound device."), isAudio => new Decoder(isAudio ? Sounds : Pictures, () => Hold()), delay);
        }

        // What the decoder waits for with each picture.
        public Func<Task> Hold { get; set; } = static () => Task.CompletedTask;

        public PreviewViewer Viewer { get; }

        public ConcurrentQueue<byte[]> Pictures { get; } = new();

        public ConcurrentQueue<byte[]> Sounds { get; } = new();

        public ConcurrentQueue<int> Shown { get; } = new();

        public ConcurrentQueue<Exception> Failures { get; } = new();

        public int ConnectedEnds;

        public int KeyFrameRequests;

        private void OnViewerTold(PreviewTransportEventKind kind, string value, string mid)
        {
            // The viewer tells of them before its constructor returns, and the host may answer only once Viewer is set.
            if (kind is PreviewTransportEventKind.Answer or PreviewTransportEventKind.Candidate) _found.Enqueue((kind, value, mid));
            if (kind == PreviewTransportEventKind.State && value == "connected") Interlocked.Increment(ref ConnectedEnds);
            if (kind == PreviewTransportEventKind.State && value == "failed") HasFailed = true;
        }

        public volatile bool HasFailed;

        // The other computer is gone.
        public void Disconnect() => _host.Remove(Id);

        // The offer of the viewer (as Answer), and its candidates after it.
        private readonly ConcurrentQueue<(PreviewTransportEventKind Kind, string Value, string Mid)> _found = new();

        private void OnHostTold(PreviewTransportEvent told)
        {
            switch (told.Kind)
            {
                case PreviewTransportEventKind.Answer:
                    Assert.That(Viewer.Answer(told.Value), Is.True);
                    break;
                case PreviewTransportEventKind.Candidate:
                    Assert.That(Viewer.AddCandidate(told.Value, told.Mid), Is.True);
                    break;
                case PreviewTransportEventKind.State when told.Value == "connected":
                    Interlocked.Increment(ref ConnectedEnds);
                    break;
                case PreviewTransportEventKind.KeyFrame:
                    Interlocked.Increment(ref KeyFrameRequests);
                    break;
            }
        }

        // Hands over what the viewer has found meanwhile, in its order: the host takes no candidate without the offer.
        public async Task ConnectAsync()
        {
            await UntilAsync(() =>
            {
                while (_found.TryDequeue(out (PreviewTransportEventKind Kind, string Value, string Mid) found))
                {
                    if (found.Kind == PreviewTransportEventKind.Answer) _host.Offer(Id, "1", found.Value, hdr: false, [], relayOnly: false);
                    else _host.AddCandidate(Id, "1", found.Value, found.Mid);
                }

                return Volatile.Read(ref ConnectedEnds) == 2;
            }, "The two ends do not connect.");
        }

        public void Send(byte[] data, uint timestamp, bool isVideo) => _host.SendMedia(data, timestamp, isVideo);

        public async ValueTask DisposeAsync()
        {
            await Viewer.DisposeAsync();
            await _host.DisposeAsync();
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > TestLimits.Hang) Assert.Fail(message);
            await Task.Delay(5);
        }
    }

    private static byte[] CreatePicture(int number, int size, bool isKey)
    {
        byte[] data = new byte[size];
        new Random(number).NextBytes(data);
        data[0] = (byte)(isKey ? 0x10 : 0x11);
        data[1] = (byte)number;
        return data;
    }

    [Test]
    public async Task Pictures_and_sound_cross_the_connection()
    {
        await using var link = new Link();
        await link.ConnectAsync();
        // Of one packet and of many, and none before the first that needs no other.
        byte[] lost = CreatePicture(9, 500, isKey: false);
        byte[][] pictures = [.. new[] { 40_000, 900, 1100, 1101, 90_000 }.Select((size, i) => CreatePicture(i, size, isKey: i == 0))];
        byte[][] sounds = [.. Enumerable.Range(0, 5).Select(i => new byte[] { (byte)i, 1, 2, 3 })];
        await UntilAsync(() =>
        {
            // The track opens a moment after the connection.
            link.Send(lost, 0, isVideo: true);
            return Volatile.Read(ref link.KeyFrameRequests) > 0;
        }, "Nobody asks for a picture that needs no other.");
        for (int i = 0; i < pictures.Length; i++)
        {
            link.Send(pictures[i], (uint)(3000 * (i + 1)), isVideo: true);
            link.Send(sounds[i], (uint)(960 * (i + 1)), isVideo: false);
            int count = i + 1;
            await UntilAsync(() => link.Pictures.Count == count && link.Sounds.Count == count, $"Picture {i} does not arrive.");
        }

        Assert.That(link.Pictures, Is.EqualTo(pictures));
        Assert.That(link.Sounds, Is.EqualTo(sounds));
        await UntilAsync(() => link.Shown.LastOrDefault() == 4, "The last picture does not show.");
        Assert.That(link.Failures, Is.Empty);
    }

    // Nothing else comes that could remind it, as after the last picture of a scene that is paused.
    [Test]
    public async Task A_picture_that_needs_no_other_is_asked_for_until_it_comes()
    {
        await using var link = new Link();
        await link.ConnectAsync();
        await UntilAsync(() =>
        {
            link.Send(CreatePicture(9, 500, isKey: false), 0, isVideo: true);
            return Volatile.Read(ref link.KeyFrameRequests) > 0;
        }, "Nobody asks.");
        int asked = Volatile.Read(ref link.KeyFrameRequests);
        await UntilAsync(() => Volatile.Read(ref link.KeyFrameRequests) > asked + 1, "Nobody asks again.");
        link.Send(CreatePicture(1, 500, isKey: true), 3000, isVideo: true);
        await UntilAsync(() => link.Shown.LastOrDefault() == 1, "The picture does not show.");
    }

    [Test]
    public async Task A_computer_that_is_too_slow_leaves_pictures_out()
    {
        await using var link = new Link();
        await link.ConnectAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Hold = () => release.Task;
        await UntilAsync(() =>
        {
            link.Send(CreatePicture(0, 500, isKey: true), 0, isVideo: true);
            return !link.Pictures.IsEmpty;
        }, "Nothing is decoded.");
        int number = 0;
        await UntilAsync(() =>
        {
            link.Send(CreatePicture(1, 500, isKey: false), (uint)(3000 * ++number), isVideo: true);
            return number > PreviewViewer.MaxPictures * 2 && Volatile.Read(ref link.KeyFrameRequests) > 0;
        }, "Nobody asks for a picture that needs no other.");
        release.SetResult();
        await UntilAsync(() =>
        {
            link.Send(CreatePicture(2, 500, isKey: true), (uint)(3000 * ++number), isVideo: true);
            return link.Shown.LastOrDefault() == 2;
        }, "The new picture does not show.");
        Assert.That(link.Pictures.Count(picture => picture[1] == 1), Is.LessThanOrEqualTo(PreviewViewer.MaxPictures));
    }

    [Test]
    public async Task The_viewer_is_told_that_the_connection_is_lost()
    {
        await using var link = new Link();
        await link.ConnectAsync();
        link.Disconnect();
        await UntilAsync(() => link.HasFailed, "Nobody tells it.");
    }

    // Each of them is decoded anyway, as the next one builds on it.
    [Test]
    public async Task Pictures_that_come_faster_than_they_are_decoded_show_all_the_same([Values] bool isPlaying)
    {
        await using var link = new Link(delay: TimeSpan.Zero);
        await link.ConnectAsync();
        link.Viewer.IsPlaying = isPlaying;
        link.Hold = static () => Task.Delay(30);
        uint time = 0;
        await UntilAsync(() =>
        {
            link.Send(CreatePicture(1, 500, isKey: true), time += 450, isVideo: true);
            return link.Shown.Count >= 5;
        }, "They do not show.");
    }

    // While something plays, each picture has its time, which nobody waits for after a pause.
    [Test]
    public async Task Pictures_wait_for_their_time_while_they_play()
    {
        await using var link = new Link(delay: TimeSpan.FromHours(1));
        await link.ConnectAsync();
        await UntilAsync(() =>
        {
            link.Send(CreatePicture(0, 2000, isKey: true), 0, isVideo: true);
            return !link.Shown.IsEmpty;
        }, "The first picture does not show.");

        link.Viewer.IsPlaying = true;
        for (int i = 1; i <= 3; i++) link.Send(CreatePicture(i, 2000, isKey: false), (uint)(3000 * i), isVideo: true);
        await Task.Delay(100);
        Assert.That(link.Shown, Has.All.Zero);
        link.Viewer.IsPlaying = false;
        await UntilAsync(() => link.Shown.LastOrDefault() == 3, "The last picture waits for its time.");
        Assert.That(link.Pictures.Skip(link.Pictures.Count - 3).Select(picture => picture[1]), Is.EqualTo(new byte[] { 1, 2, 3 }), "Each builds on the one before it.");
    }
}
