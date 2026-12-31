using System.Collections.Concurrent;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.FFmpegIpc;
using Beutl.HeadlessUITests.ComputerExports;
using Beutl.Media;
using Beutl.Models;
using Beutl.PreviewStreaming;
using Beutl.RemoteControl;
using Beutl.Services.OtherComputers;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests.ProjectSync;

// A project of another computer that plays here. The playhead over there is the one of a stand-in, and the stream comes over a real connection
// on this computer. In place of an FFmpeg there is a decoder that makes a picture as wide as its number.
[TestFixture, NonParallelizable]
public sealed class OtherProjectPlayerTests
{
    private const double Frame = 1 / 30.0;
    private LinkedComputers _all = null!;
    private LinkedComputer _studio = null!;
    private OperatedProject _operated = null!;
    private OtherProjectSession _session = null!;
    private OtherProjectPlayer? _started;
    private readonly ConcurrentQueue<int> _shown = new();
    private Exception? _decoderFailure;
    private int _relayServers;

    private PlayedProject Playback => _operated.Playback;

    private OtherProjectPlayer Player => _started!;

    private OtherProjectStreamState State => Player.Stream.State.Value;

    [SetUp]
    public async Task SetUp()
    {
        (_all, _operated, _decoderFailure, _relayServers) = (new LinkedComputers(), new OperatedProject(), null, 0);
        _shown.Clear();
        LinkedComputer laptop = await _all.StartAsync("MacBook Air");
        _studio = await _all.StartAsync("Studio PC", route: null, [], register: methods =>
        {
            methods.Add(RemoteProjectMethods.Capability, RemoteProjectMethods.List, (_, _) => Task.FromResult(new RemoteProjectList([_operated.Describe()])));
            _operated.Register(methods);
        });
        await LinkedComputers.LinkAsync(laptop, _studio);
        var project = new RemoteProject(
            "id-trip", "Summer trip", "/projects/trip.bep", false, 0, 0, RemoteAgentState.Idle, true, DateTimeOffset.UnixEpoch, new RemoteSceneSummary(1920, 1080, "30", 1));
        _operated.Set(project, () => project, new RemoteTimelineOverview(project.Id, "Main.scene", 1, "30", [], 0, false));
        _session = new OtherProjectSession(laptop.Host, _studio.Key, "Studio PC", project) { GetPause = _ => TimeSpan.FromMilliseconds(20) };
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_started is not null) await _started.DisposeAsync();
        _started = null;
        await _session.DisposeAsync();
        await Playback.StopAsync();
        await _all.DisposeAsync();
    }

    private sealed class Decoder(Exception? failure) : IPreviewDecoder
    {
        public Task PrepareAsync(CancellationToken cancellationToken) => failure is null ? Task.CompletedTask : Task.FromException(failure);

        public Task<Bitmap?> DecodePictureAsync(byte[] packet, CancellationToken cancellationToken) => Task.FromResult<Bitmap?>(new Bitmap(packet[1], 1));

        public Task<float[]> DecodeSoundAsync(byte[] packet, CancellationToken cancellationToken) => Task.FromResult<float[]>([]);

        public void Dispose()
        {
        }
    }

    private void Start()
    {
        var stream = new OtherProjectStream(_session, _ =>
        {
            _relayServers++;
            return Task.FromResult<PreviewIceServer[]>([new(["turn:127.0.0.1:9"], "nobody", "nothing")]);
        })
        {
            DirectServers = [],
            CreateDecoder = _ => new Decoder(_decoderFailure),
            OpenSound = () => throw new InvalidOperationException("There is no sound device."),
            Delay = TimeSpan.FromMilliseconds(20),
            Patience = (TestLimits.Hang, TestLimits.Hang),
            Steady = TimeSpan.Zero,
        };
        stream.PictureShown += picture =>
        {
            using (picture) _shown.Enqueue(picture.Width);
        };
        _started = new OtherProjectPlayer(_session, stream);
        _session.Open();
    }

    private async Task StartConnectedAsync()
    {
        Start();
        await UntilAsync(() => State == OtherProjectStreamState.Connected, "There is no stream");
    }

    private async Task UntilAsync(Func<bool> condition, string message)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(condition, TestLimits.Hang);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"{message}. {_session.State}, {State}, asked: {string.Join(", ", Playback.Asked)}. {_session.Failure}");
        }
    }

    // The first ones can be too early for the connection.
    private Task UntilShownAsync(byte number) => UntilAsync(() =>
    {
        Playback.SendPicture(number);
        return _shown.Contains(number);
    }, $"Picture {number} does not show");

    private string[] TakeAsked()
    {
        var asked = new List<string>();
        while (Playback.Asked.TryDequeue(out string? one)) asked.Add(one);
        return [.. asked];
    }

    [AvaloniaTest]
    public async Task It_plays_from_where_the_playhead_is_and_stays_where_the_user_pauses()
    {
        await StartConnectedAsync();
        Assert.That(TakeAsked(), Is.EqualTo(new[] { "state", "offer" }));
        await UntilShownAsync(1);

        await Player.SeekAsync(MediaTime.FromSeconds(0.2));
        await Player.PlayAsync();
        Assert.That(Player.IsPlaying.Value, Is.True);
        await UntilShownAsync(2);
        await UntilAsync(() => Player.Position.Value > MediaTime.FromSeconds(0.3), "The playhead does not go on");

        Task pausing = Player.PauseAsync();
        MediaTime position = Player.Position.Value;
        await pausing;
        Assert.That(TakeAsked(), Is.EqualTo(new[] { "seek 0.2", "play", "pause", $"seek {position.ToSeconds():0.###}" }));
        Assert.That((Player.IsPlaying.Value, Player.Position.Value), Is.EqualTo((false, position)));
        Assert.That(Playback.Position, Is.EqualTo(position.ToSeconds()).Within(1e-9));
        await UntilShownAsync(3);

        await Player.StepAsync(1);
        Assert.That(Player.Position.Value, Is.EqualTo(position + MediaTime.FromFrames(1, new Rational(30))));
        await Player.StepAsync(-100);
        Assert.That(Player.Position.Value, Is.EqualTo(MediaTime.Zero));
        await Player.SeekAsync(MediaTime.FromSeconds(9));
        Assert.That(Player.Position.Value, Is.EqualTo(Player.LastFrame));
        Assert.That(Playback.Position, Is.EqualTo(1 - Frame).Within(1e-9));
    }

    [AvaloniaTest]
    public async Task At_the_end_it_stops_or_begins_again()
    {
        await StartConnectedAsync();
        await Player.PlayAsync();
        Playback.End();
        await UntilAsync(() => !Player.IsPlaying.Value, "It does not stop");
        Assert.That(Player.Position.Value, Is.EqualTo(Player.LastFrame));

        Player.IsLoopEnabled.Value = true;
        await Player.PlayAsync();
        bool hasStopped = false;
        using IDisposable watching = Player.IsPlaying.Subscribe(isPlaying => hasStopped |= !isPlaying);
        TakeAsked();
        Playback.End();
        await UntilAsync(() => Playback.Asked.Contains("play") && Playback.IsPlaying, "It does not begin again");
        await UntilAsync(() => Player.Position.Value < Player.LastFrame, "The playhead stays at the end");
        Assert.That(hasStopped, Is.False);
    }

    // The other computer is asked for one picture after the other, and not for all that the playhead has gone over.
    [AvaloniaTest]
    public async Task Dragging_asks_only_for_the_last_place()
    {
        await StartConnectedAsync();
        TakeAsked();
        var held = new TaskCompletionSource();
        _studio.HoldAnswer = method => method == RemotePlaybackMethods.Seek ? held.Task : Task.CompletedTask;
        Task first = Player.SeekAsync(MediaTime.FromSeconds(0.1));
        await UntilAsync(() => !Playback.Asked.IsEmpty, "Nobody is asked");
        Task last = Task.CompletedTask;
        for (int i = 2; i <= 8; i++) last = Player.SeekAsync(MediaTime.FromSeconds(i / 10.0));
        Assert.That(Player.Position.Value, Is.EqualTo(MediaTime.FromSeconds(0.8)));

        // Whatever comes after it is not mixed up with it.
        Task resized = Player.SetResolutionAsync(RenderScale.Half);
        Task later = Player.SeekAsync(MediaTime.FromSeconds(0.5));
        held.SetResult();
        await Task.WhenAll(first, last, resized, later);
        Assert.That(TakeAsked(), Is.EqualTo(new[] { "seek 0.1", "seek 0.8", "Half", "seek 0.5" }));
        Assert.That(Player.Position.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
    }

    // An answer says how it was when it was made, and what is told after that can overtake it here.
    [AvaloniaTest]
    public async Task What_is_told_last_counts()
    {
        await StartConnectedAsync();
        Playback.ChangeDuration(3);
        await UntilAsync(() => Player.Duration.Value == MediaTime.FromSeconds(3), "The new length does not come");

        var made = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _studio.HoldAnswer = method =>
        {
            if (method != RemotePlaybackMethods.Seek) return Task.CompletedTask;

            made.TrySetResult();
            return sent.Task;
        };
        Task seeking = Player.SeekAsync(MediaTime.FromSeconds(1));
        await made.Task.WaitAsync(TestLimits.Hang);
        Playback.ChangeDuration(5);
        sent.SetResult();
        await seeking;
        Assert.That(Player.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        Assert.That(Player.Position.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    [AvaloniaTest]
    public async Task Playing_waits_for_the_stream()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Playback.Ready = ready.Task;
        Start();
        await UntilAsync(() => Playback.Asked.Contains("offer"), "Nobody asks for a stream");
        await Player.PlayAsync();
        Assert.That(Player.IsPlaying.Value, Is.True);
        await Player.PauseAsync();
        Assert.That(Player.IsPlaying.Value, Is.False);
        await Player.PlayAsync();
        await Player.SeekAsync(MediaTime.FromSeconds(0.5));
        Assert.That(Player.IsPlaying.Value, Is.True);
        Assert.That(TakeAsked(), Is.EqualTo(new[] { "state", "offer", "seek 0.5" }));

        // The encoder over there takes a while to start.
        Playback.IsSlow = true;
        ready.SetResult();
        await UntilAsync(() => Playback.IsConnected, "The two do not find each other");
        HeadlessTestHelpers.Settle();
        Assert.That((State, Playback.Asked.IsEmpty), Is.EqualTo((OtherProjectStreamState.Connecting, true)));
        await UntilShownAsync(2);
        await UntilAsync(() => Player.Position.Value > MediaTime.FromSeconds(0.5), "It does not play");
        Assert.That(TakeAsked(), Is.EqualTo(new[] { "play" }));
    }

    [AvaloniaTest]
    public async Task When_the_two_do_not_reach_each_other_a_relay_is_tried_and_the_user_can_try_again()
    {
        Playback.IsOutOfReach = true;
        Start();
        await UntilAsync(() => State == OtherProjectStreamState.Failed, "It does not fail");
        await UntilAsync(() => Playback.Asked.Contains("close"), "The other computer goes on");
        Assert.That(TakeAsked(), Is.EqualTo(new[] { "state", "offer", "relayed", "close" }));
        Assert.That(_relayServers, Is.EqualTo(1));

        Playback.IsOutOfReach = false;
        await Player.PlayAsync();
        await UntilAsync(() => Player.Position.Value > MediaTime.Zero, "It does not play");
        Assert.That(TakeAsked(), Is.EqualTo(new[] { "offer", "play" }));
    }

    [AvaloniaTest]
    public async Task Nobody_waits_for_ever_for_an_answer()
    {
        Playback.Ready = new TaskCompletionSource().Task;
        Start();
        Player.Stream.Patience = (TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
        await UntilAsync(() => State == OtherProjectStreamState.Failed, "It does not fail");
    }

    [AvaloniaTest]
    public async Task A_connection_that_is_lost_is_made_again()
    {
        await StartConnectedAsync();
        await UntilShownAsync(1);
        await Player.PlayAsync();
        TakeAsked();
        Playback.Disconnect();
        await UntilAsync(() => Playback.Asked.Contains("offer") && State == OtherProjectStreamState.Connected, "It is not made again");
        Assert.That(Player.IsPlaying.Value, Is.True);
        await UntilShownAsync(2);
    }

    [AvaloniaTest]
    public async Task Without_a_decoder_nothing_plays()
    {
        _decoderFailure = new FFmpegLibrariesNotFoundException("There is no FFmpeg.");
        Start();
        await UntilAsync(() => State == OtherProjectStreamState.NeedsFFmpeg, "Nobody notices");
        await Player.PlayAsync();
        await UntilAsync(() => State == OtherProjectStreamState.NeedsFFmpeg && !Player.IsPlaying.Value, "It plays");
        Assert.That(TakeAsked(), Does.Not.Contain("play"));

        // It is installed.
        _decoderFailure = null;
        await Player.PlayAsync();
        await UntilAsync(() => Player.Position.Value > MediaTime.Zero, "It does not play");
    }

    [AvaloniaTest]
    public async Task It_stops_when_the_other_computer_cannot_make_the_stream()
    {
        await StartConnectedAsync();
        await Player.PlayAsync();
        TakeAsked();
        Playback.Fail("encoding-failed");
        await UntilAsync(() => State == OtherProjectStreamState.FailedThere && !Player.IsPlaying.Value, "It goes on");
        await UntilAsync(() => Playback.Asked.Count == 3, "The other computer goes on");
        Assert.That(TakeAsked(), Is.SupersetOf(new[] { "close", "pause" }));
    }

    [AvaloniaTest]
    public async Task When_the_other_computer_is_back_it_shows_the_same_place()
    {
        await StartConnectedAsync();
        await Player.SeekAsync(MediaTime.FromSeconds(0.5));
        await Player.SetResolutionAsync(RenderScale.Quarter);
        TakeAsked();

        await _studio.StopAsync();
        await _studio.StartAsync();

        await UntilAsync(() => Playback.Asked.LastOrDefault() == "offer" && Playback.Asked.Contains("Quarter") && State == OtherProjectStreamState.Connected,
            "The stream does not come back");
        // The lost connection may have been asked for again before the project was open.
        Assert.That(TakeAsked().SkipWhile(asked => asked == "offer"), Is.EqualTo(new[] { "state", "seek 0.5", "Quarter", "offer" }));
        Assert.That(Player.Position.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        await UntilShownAsync(5);
    }

    // #6682: the end of the old connection can be noticed only then.
    [AvaloniaTest]
    public async Task The_lost_connection_is_not_made_again_beside_the_new_one()
    {
        await StartConnectedAsync();
        TakeAsked();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Playback.StateReady = ready.Task;

        await _studio.StopAsync();
        await _studio.StartAsync();
        await UntilAsync(() => Playback.Asked.Contains("state"), "The project is not open again");
        bool isTold = false;
        // After the stream, which has heard it first.
        _session.Told += (_, _) => Dispatcher.UIThread.Post(() => isTold = true);
        Playback.Lose();
        await UntilAsync(() => isTold, "Nobody hears that it is lost");
        Assert.That(State, Is.EqualTo(OtherProjectStreamState.None));
        ready.SetResult();

        await UntilAsync(() => Playback.Asked.LastOrDefault() == "offer" && State == OtherProjectStreamState.Connected, "The stream does not come back");
        Assert.That(TakeAsked().SkipWhile(asked => asked == "offer"), Is.EqualTo(new[] { "state", "offer" }));
    }
}
