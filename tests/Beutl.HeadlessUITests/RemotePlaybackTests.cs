using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Editor.Models;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Models;
using Beutl.PreviewStreaming;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// Playback from the phone and the background stream (#5544).
[TestFixture]
[NonParallelizable] // uses the shared test shell
public sealed class RemotePlaybackTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-playback", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [AvaloniaTest]
    public async Task A_phone_plays_seeks_and_steps_its_own_playhead_and_the_desktop_keeps_its_own()
    {
        var (project, scene, editor) = await TestShell.OpenNewSceneAsync("remote-playback", 320, 180, duration: MediaTime.FromSeconds(10));
        try
        {
            var desktopFrame = MediaTime.FromSeconds(2);
            editor.Player.CurrentFrame.Value = desktopFrame;
            HeadlessTestHelpers.Settle();
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);

            // The stream is signaled over the remote control channel.
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            var answer = await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            Assert.Multiple(() =>
            {
                Assert.That(answer.ConnectionId, Is.EqualTo("first"));
                Assert.That(answer.Sdp, Does.Contain("a=rtpmap:98 VP8/90000"));
                Assert.That(answer.Hdr, Is.False);
            });
            var playback = harness.Service.Playbacks!.Active.Single();
            var frames = new ConcurrentQueue<(MediaTime Time, int Width, int Height)>();
            playback.FrameRendered += (time, frame) => frames.Enqueue((time, frame.Width, frame.Height));

            var state = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(id, 1.0));
            Assert.Multiple(() =>
            {
                Assert.That(state.Position, Is.EqualTo(1.0).Within(1e-9));
                Assert.That(state.IsPlaying, Is.False);
                Assert.That(state.Duration, Is.EqualTo(10.0).Within(1e-9));
                Assert.That(state.FrameRate, Is.EqualTo("30/1"));
                Assert.That(state.Scene, Is.EqualTo(scene.Uri!.LocalPath));
                Assert.That(state.IsStreaming, Is.True);
                Assert.That(state.Resolutions.Select(choice => (choice.Resolution, choice.Width, choice.Height)), Is.EqualTo(new[]
                {
                    (RemotePlaybackResolution.Full, 320, 180), (RemotePlaybackResolution.Half, 160, 90),
                    (RemotePlaybackResolution.Quarter, 80, 45)
                }));
            });
            await WaitForFrameAsync(frames, frame => frame.Time == MediaTime.FromSeconds(1));
            var changed = await harness.WaitForChangeAsync(change => change.Position == 1.0);
            Assert.That(changed.IsPlaying, Is.False);

            state = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Step, new RemotePlaybackStepParams(id, 3));
            Assert.That(state.Position, Is.EqualTo(1.1).Within(1e-9));
            await WaitForFrameAsync(frames, frame => frame.Time == MediaTime.FromFrames(33, new Rational(30)));
            state = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Step, new RemotePlaybackStepParams(id, -40));
            Assert.That(state.Position, Is.Zero, "stepping stops at the first frame");

            state = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            Assert.That(state.IsPlaying, Is.True);
            frames.Clear();
            await HeadlessTestHelpers.WaitUntilAsync(() => frames.Select(frame => frame.Time).Distinct().Count() >= 3,
                TestLimits.Hang, "Playing on the phone renders frames that move on.");
            var times = frames.Select(frame => frame.Time).ToArray();
            Assert.That(times, Is.Ordered, "the phone's playhead moves forward");
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.IsPlaying.Value, Is.False, "the desktop does not play, nor play its audio");
                Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(desktopFrame), "the desktop's playhead stays");
            });

            state = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Pause, new RemotePlaybackParams(id));
            Assert.That(state.IsPlaying, Is.False);
            Assert.That(state.Position, Is.GreaterThan(0));

            state = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.SetResolution,
                new RemotePlaybackResolutionParams(id, RemotePlaybackResolution.Half));
            Assert.That(state.Resolution, Is.EqualTo(RemotePlaybackResolution.Half));
            await WaitForFrameAsync(frames, frame => frame.Width == 160 && frame.Height == 90);

            // The desktop's own playback and seeking leave the phone's playhead alone too.
            editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(5);
            HeadlessTestHelpers.Settle();
            var phone = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State, new RemotePlaybackParams(id));
            Assert.That(phone.Position, Is.EqualTo(state.Position));
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // The stream takes 30 pictures a second at most. Whatever else this computer does, none is made twice.
    [AvaloniaTest]
    public async Task Playing_takes_even_steps_through_the_scene([Values(24, 30, 50, 60)] int frameRate)
    {
        var (project, _, _) = await TestShell.OpenNewSceneAsync("remote-steps", 320, 180, frameRate, duration: MediaTime.FromSeconds(60));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer, new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            var frames = new ConcurrentQueue<MediaTime>();
            harness.Service.Playbacks!.Active.Single().FrameRendered += (time, _) => frames.Enqueue(time);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await HeadlessTestHelpers.WaitUntilAsync(() => frames.Any(time => time > MediaTime.FromSeconds(0.7)), TestLimits.Hang, "It does not play.");

            var rate = new Rational(frameRate);
            // The first one is also what the still picture shows.
            MediaTime[] played = [.. frames.SkipWhile(time => time == MediaTime.Zero)];
            long[] numbers = [.. played.Select(time => time.ToFrame(rate, MidpointRounding.AwayFromZero))];
            Assert.That(played, Is.EqualTo(numbers.Select(number => MediaTime.FromFrames(number, rate))));
            Assert.That(numbers.Zip(numbers.Skip(1), (one, other) => other - one), Is.All.GreaterThanOrEqualTo(frameRate > 30 ? 2 : 1));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_background_quality_lowers_the_frame_rate_and_bitrate_and_full_restores_them()
    {
        var (project, _, _) = await TestShell.OpenNewSceneAsync("remote-quality", 320, 180, duration: MediaTime.FromSeconds(60));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            // The quality may be chosen before the stream opens.
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality,
                new RemotePreviewQualityParams(id, RemotePreviewQuality.Background));
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var server = playback.Server!;
            Assert.That(server.Settings, Is.EqualTo(new MobilePreviewServer.StreamSettings(Relayed: false, Background: true)));
            Assert.Multiple(() =>
            {
                Assert.That(server.Settings.FrameRate, Is.EqualTo(4));
                Assert.That(server.Settings.VideoBitRate(hdr: false), Is.EqualTo(250_000));
                Assert.That(new MobilePreviewServer.StreamSettings(false, false).FrameRate, Is.EqualTo(30));
                Assert.That(new MobilePreviewServer.StreamSettings(false, false).VideoBitRate(hdr: false), Is.EqualTo(8_000_000));
            });

            int rendered = 0;
            playback.FrameRendered += (_, _) => Interlocked.Increment(ref rendered);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            int background = await CountFramesAsync(() => Volatile.Read(ref rendered));

            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality, new RemotePreviewQualityParams(id, RemotePreviewQuality.Full));
            Assert.That(server.Settings.Background, Is.False, "the stream's settings change at once");
            int full = await CountFramesAsync(() => Volatile.Read(ref rendered));
            var change = await harness.WaitForChangeAsync(state => state.Quality == RemotePreviewQuality.Full);
            TestContext.Out.WriteLine($"Frames rendered in a second: background {background}, full {full}");
            Assert.Multiple(() =>
            {
                Assert.That(background, Is.InRange(2, 6), "a few frames a second in the background");
                Assert.That(full, Is.GreaterThan(background * 2), "full quality renders at the stream's full rate");
                Assert.That(change.IsPlaying, Is.True);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_reduced_quality_lowers_the_picture_while_the_sound_plays_on()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-reduced", 320, 180, duration: MediaTime.FromSeconds(60));
        scene.Children.Add(CreateAudioElement(length: 60));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var server = playback.Server!;
            var audio = new ConcurrentQueue<AudioFrameSnapshot>();
            playback.AudioPublished += block => audio.Enqueue(block);
            int rendered = 0;
            playback.FrameRendered += (_, _) => Interlocked.Increment(ref rendered);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await WaitForAudioAsync(audio, block => block.StartTime == MediaTime.Zero);

            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality,
                new RemotePreviewQualityParams(id, RemotePreviewQuality.Reduced));
            Assert.That(server.Settings, Is.EqualTo(new MobilePreviewServer.StreamSettings(Relayed: true, Background: false)));
            await harness.WaitForChangeAsync(state => state.Quality == RemotePreviewQuality.Reduced);
            var clock = Stopwatch.StartNew();
            int earlier = Volatile.Read(ref rendered);
            await Task.Delay(1000);
            Assert.That(await TestLimits.UntilAsync(() => Volatile.Read(ref rendered) > earlier), Is.True, "it goes on");
            double rate = (Volatile.Read(ref rendered) - earlier) / clock.Elapsed.TotalSeconds;
            Assert.That(rate, Is.LessThan(18), "at most 15 frames a second");

            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality,
                new RemotePreviewQualityParams(id, RemotePreviewQuality.Full));
            Assert.That(server.Settings.Relayed, Is.False);
            int count = audio.Count;
            await HeadlessTestHelpers.WaitUntilAsync(() => audio.Count >= count + 2, TestLimits.Hang, "The sound plays on.");
            // Read once, as another block may arrive meanwhile.
            double[] starts = [.. audio.Select(block => block.StartTime.ToSeconds())];
            Assert.That(starts, Is.EqualTo(Enumerable.Range(0, starts.Length).Select(second => (double)second)).Within(1e-6),
                "one block follows the other: no switch composed the sound again or left a part out");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_reduced_quality_needs_its_capability()
    {
        var (project, _, _) = await TestShell.OpenNewSceneAsync("remote-reduced-older-phone", 320, 180, duration: MediaTime.FromSeconds(10));
        try
        {
            await using var harness = await Harness.StartAsync(_directory,
                capabilities: [RemoteProjectMethods.Capability, RemotePlaybackMethods.Capability]);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            Assert.That(await CodeOfAsync(harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality,
                new RemotePreviewQualityParams(id, RemotePreviewQuality.Reduced))), Is.EqualTo(RemoteErrorCodes.CapabilityNotNegotiated));
            var state = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State, new RemotePlaybackParams(id));
            Assert.That(state.Quality, Is.EqualTo(RemotePreviewQuality.Full), "the refused quality changes nothing");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_phone_plays_audio_for_its_own_playhead_and_resets_it_on_seek_and_pause()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-audio", 320, 180, duration: MediaTime.FromSeconds(10));
        scene.Children.Add(CreateAudioElement(length: 10));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var audio = new ConcurrentQueue<AudioFrameSnapshot>();
            playback.AudioPublished += block => audio.Enqueue(block);

            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Seek,
                new RemotePlaybackSeekParams(id, 1.0));
            await Task.Delay(150);
            Assert.That(audio, Is.Empty, "a paused playback publishes no audio");

            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await WaitForAudioAsync(audio, block => block.StartTime == MediaTime.FromSeconds(1));
            var first = audio.First(block => block.StartTime == MediaTime.FromSeconds(1));
            Assert.Multiple(() =>
            {
                Assert.That(first.PlaybackId, Is.GreaterThan(0));
                Assert.That(first.SampleCount, Is.GreaterThan(0));
                Assert.That(first.Interleaved.Any(sample => Math.Abs(sample) > 0.1f), Is.True,
                    "the scene's sound is in the phone's audio");
            });

            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Seek,
                new RemotePlaybackSeekParams(id, 5.0));
            await WaitForAudioAsync(audio, block => block.StartTime == MediaTime.FromSeconds(5));
            var second = audio.First(block => block.StartTime == MediaTime.FromSeconds(5));
            Assert.That(second.PlaybackId, Is.GreaterThan(first.PlaybackId),
                "a seek starts a new playback id");

            var paused = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Pause,
                new RemotePlaybackParams(id));
            await HeadlessTestHelpers.WaitUntilAsync(() => !playback.IsAudioActive, TestLimits.Hang,
                "The audio loop stopped after pause.");
            int count = audio.Count;
            Assert.That(audio.Any(block => block.PlaybackId == playback.PlaybackId), Is.False,
                "a paused playback publishes no audio for its new playback ID");

            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await WaitForAudioAsync(audio, block => block.PlaybackId == playback.PlaybackId);
            var resumed = audio.ElementAt(count);
            Assert.Multiple(() =>
            {
                Assert.That(resumed.PlaybackId, Is.EqualTo(playback.PlaybackId));
                Assert.That(resumed.StartTime.ToSeconds(), Is.EqualTo(paused.Position).Within(1e-4),
                    "playing again starts audio from the paused playhead");
                Assert.That(resumed.Interleaved.Any(sample => Math.Abs(sample) > 0.1f), Is.True);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Background_quality_skips_audio_and_full_quality_resumes_it()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-audio-background", 320, 180, duration: MediaTime.FromSeconds(10));
        scene.Children.Add(CreateAudioElement(length: 10));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var audio = new ConcurrentQueue<AudioFrameSnapshot>();
            playback.AudioPublished += block => audio.Enqueue(block);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await WaitForAudioAsync(audio, block => block.StartTime == MediaTime.Zero);

            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality,
                new RemotePreviewQualityParams(id, RemotePreviewQuality.Background));
            await harness.WaitForChangeAsync(state => state.Quality == RemotePreviewQuality.Background);
            await HeadlessTestHelpers.WaitUntilAsync(() => !playback.IsAudioActive, TestLimits.Hang,
                "The audio loop stopped in background quality.");
            int count = audio.Count;

            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality,
                new RemotePreviewQualityParams(id, RemotePreviewQuality.Full));
            await harness.WaitForChangeAsync(state => state.Quality == RemotePreviewQuality.Full);
            await HeadlessTestHelpers.WaitUntilAsync(() => audio.Count > count, TestLimits.Hang,
                "audio resumes after returning to full quality");
            var resumed = audio.ElementAt(count);
            Assert.Multiple(() =>
            {
                Assert.That(resumed.PlaybackId, Is.EqualTo(audio.First().PlaybackId));
                Assert.That(resumed.StartTime, Is.GreaterThan(MediaTime.Zero),
                    "the resumed audio starts at the current playhead, not from the beginning");
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Moving_the_scene_start_during_playback_replaces_audio_ahead_of_the_playhead()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-audio-start", 320, 180, duration: MediaTime.FromSeconds(60));
        scene.Children.Add(CreateAudioElement(start: 30, length: 60));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var audio = new ConcurrentQueue<AudioFrameSnapshot>();
            playback.AudioPublished += block => audio.Enqueue(block);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await WaitForAudioAsync(audio, block => block.StartTime == MediaTime.Zero);
            await HeadlessTestHelpers.WaitUntilAsync(() => audio.Count >= 3, TestLimits.Hang,
                "The initial audio lookahead was published.");
            MediaTime ahead = audio.Max(block => block.StartTime);
            Assert.That(audio.First().Interleaved[0], Is.Zero);

            scene.Start.Value = MediaTime.FromSeconds(30);

            await WaitForAudioAsync(audio, block => block.Interleaved[0] > 0.1f);
            var audible = audio.First(block => block.Interleaved[0] > 0.1f);
            Assert.That(audible.StartTime, Is.LessThan(ahead),
                "Sound from the new scene start must replace the queued silence.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Quick_background_and_full_switch_keeps_audio_at_the_playhead()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-audio-quick-quality", 320, 180, duration: MediaTime.FromSeconds(10));
        scene.Children.Add(CreateAudioElement(length: 10));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var audio = new ConcurrentQueue<AudioFrameSnapshot>();
            playback.AudioPublished += block => audio.Enqueue(block);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await WaitForAudioAsync(audio, block => block.StartTime == MediaTime.Zero);
            await HeadlessTestHelpers.WaitUntilAsync(() => audio.Count >= 3, TestLimits.Hang,
                "The initial audio lookahead was published.");
            var first = audio.First();
            int count = audio.Count;
            var before = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State,
                new RemotePlaybackParams(id));

            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality,
                new RemotePreviewQualityParams(id, RemotePreviewQuality.Background));
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.SetQuality,
                new RemotePreviewQualityParams(id, RemotePreviewQuality.Full));

            await HeadlessTestHelpers.WaitUntilAsync(() => audio.Count > count, TestLimits.Hang,
                "Audio restarts after a quick quality round trip.");
            var resumed = audio.ElementAt(count);
            Assert.Multiple(() =>
            {
                Assert.That(resumed.PlaybackId, Is.EqualTo(first.PlaybackId));
                Assert.That(resumed.StartTime.ToSeconds(), Is.GreaterThanOrEqualTo(before.Position - 0.1),
                    "the restarted audio starts at the current playhead");
                Assert.That(resumed.StartTime, Is.LessThan(MediaTime.FromSeconds(1.5)),
                    "old lookahead blocks were cleared and composition restarted");
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Reopening_the_stream_during_playback_restarts_audio_at_the_playhead()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-audio-reopen", 320, 180, duration: MediaTime.FromSeconds(10));
        scene.Children.Add(CreateAudioElement(length: 10));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var audio = new ConcurrentQueue<AudioFrameSnapshot>();
            playback.AudioPublished += block => audio.Enqueue(block);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await WaitForAudioAsync(audio, block => block.StartTime == MediaTime.Zero);
            await HeadlessTestHelpers.WaitUntilAsync(() => audio.Count >= 3, TestLimits.Hang,
                "The initial audio lookahead was published.");
            var first = audio.First();
            MediaTime ahead = audio.Max(block => block.StartTime);
            int count = audio.Count;
            var before = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State,
                new RemotePlaybackParams(id));

            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Close, new RemotePlaybackParams(id));
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "second", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer
                && signal.ConnectionId == "second");

            await HeadlessTestHelpers.WaitUntilAsync(() => audio.Count > count, TestLimits.Hang,
                "Audio restarts on the reopened stream.");
            var resumed = audio.ElementAt(count);
            Assert.Multiple(() =>
            {
                Assert.That(resumed.PlaybackId, Is.EqualTo(first.PlaybackId));
                Assert.That(resumed.StartTime.ToSeconds(), Is.GreaterThanOrEqualTo(before.Position - 0.1),
                    "the reopened stream starts audio at the current playhead");
                Assert.That(resumed.StartTime, Is.LessThan(ahead),
                    "the audio cursor was reset instead of resuming past the old lookahead");
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Playback_needs_the_project_loaded_and_ends_when_the_phone_leaves_it()
    {
        var (project, _, _) = await TestShell.OpenNewSceneAsync("remote-leave", 160, 90, duration: MediaTime.FromSeconds(5));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            Assert.That(await CodeOfAsync(harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State,
                new RemotePlaybackParams(Guid.NewGuid().ToString("D")))), Is.EqualTo(RemoteErrorCodes.ProjectNotFound));
            Assert.That(await CodeOfAsync(harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State,
                new RemotePlaybackParams(id, "/no/such/scene.scene"))), Is.EqualTo(RemoteErrorCodes.InvalidParams));
            Assert.That(await CodeOfAsync(harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "", PreviewTransportTests.Offer))), Is.EqualTo(RemoteErrorCodes.InvalidParams));

            await harness.OpenAsync(id);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            Assert.That(harness.Service.Playbacks!.Active, Has.Count.EqualTo(1));
            await harness.CloseAsync(id);
            Assert.That(harness.Service.Playbacks.Active, Is.Empty, "leaving the project ends its playback");

            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await harness.Connection.Session.CloseAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => harness.Service.Playbacks.Active.Count == 0,
                message: "A playback outlived its session.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_project_on_the_desktop_ends_the_phones_playback()
    {
        var (project, _, _) = await TestShell.OpenNewSceneAsync("remote-unload", 160, 90, duration: MediaTime.FromSeconds(5));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            var playback = harness.Service.Playbacks!.Active.Single();

            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();

            await HeadlessTestHelpers.WaitUntilAsync(() => harness.Service.Playbacks.Active.Count == 0 && playback.Server is null,
                message: "The phone kept streaming a project the desktop closed.");
            // The phone is told, so it stops moving its playhead.
            await harness.WaitForChangeAsync(state => !state.IsPlaying && !state.IsStreaming);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task An_offer_that_was_still_finding_the_scene_when_the_phone_left_starts_no_stream()
    {
        var (project, _, _) = await TestShell.OpenNewSceneAsync("remote-leave-race", 160, 90, duration: MediaTime.FromSeconds(5));
        try
        {
            await using var harness = await Harness.StartAsync(_directory, gated: true);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            var gate = harness.Gate!;
            gate.Hold();
            var offer = harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await gate.Entered.Task.WaitAsync(RemoteTestPhone.Timeout);

            await harness.CloseAsync(id);
            gate.Release();

            Assert.That(await CodeOfAsync(offer), Is.EqualTo(RemoteErrorCodes.ProjectNotOpen));
            Assert.That(harness.Service.Playbacks!.Active, Is.Empty, "the phone left the project");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_request_that_was_still_finding_the_scene_when_the_phone_left_does_not_play_the_ended_playback()
    {
        var (project, _, _) = await TestShell.OpenNewSceneAsync("remote-leave-play", 160, 90, duration: MediaTime.FromSeconds(5));
        try
        {
            await using var harness = await Harness.StartAsync(_directory, gated: true);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State, new RemotePlaybackParams(id));
            var gate = harness.Gate!;
            gate.Hold();
            var play = harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
            await gate.Entered.Task.WaitAsync(RemoteTestPhone.Timeout);

            await harness.CloseAsync(id);
            gate.Release();

            Assert.That(await CodeOfAsync(play), Is.EqualTo(RemoteErrorCodes.ProjectNotOpen));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Shortening_the_scene_moves_the_paused_playhead_to_its_new_last_frame()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-shorten", 160, 90, duration: MediaTime.FromSeconds(5));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var frames = new ConcurrentQueue<(MediaTime Time, int Width, int Height)>();
            playback.FrameRendered += (time, frame) => frames.Enqueue((time, frame.Width, frame.Height));
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(id, 4.0));
            await WaitForFrameAsync(frames, frame => frame.Time == MediaTime.FromSeconds(4));

            scene.Duration.Value = MediaTime.FromSeconds(2);

            var last = MediaTime.FromFrames(59, new Rational(30));
            var change = await harness.WaitForChangeAsync(state => state.Duration == 2.0);
            Assert.That(change.Position, Is.EqualTo(last.ToSeconds()).Within(1e-9));
            await WaitForFrameAsync(frames, frame => frame.Time == last);
            var stepped = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Step, new RemotePlaybackStepParams(id, -1));
            Assert.That(stepped.Position, Is.EqualTo(MediaTime.FromFrames(58, new Rational(30)).ToSeconds()).Within(1e-9),
                "stepping starts from the frame the phone shows");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Resizing_the_scene_streams_the_paused_picture_at_the_new_size()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-resize", 160, 90, duration: MediaTime.FromSeconds(5));
        try
        {
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var frames = new ConcurrentQueue<(MediaTime Time, int Width, int Height)>();
            playback.FrameRendered += (time, frame) => frames.Enqueue((time, frame.Width, frame.Height));
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(id, 1.0));
            await WaitForFrameAsync(frames, frame => frame.Width == 160 && frame.Height == 90);

            scene.FrameSize.Value = new PixelSize(320, 180);

            await WaitForFrameAsync(frames, frame => frame.Width == 320 && frame.Height == 180);
            await harness.WaitForChangeAsync(state => state.Resolutions[0].Width == 320);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task An_edit_inside_a_scene_the_scene_shows_streams_a_new_paused_picture()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-nested", 160, 90, duration: MediaTime.FromSeconds(5));
        try
        {
            var inner = new Scene(160, 90, "inner");
            var shape = new RectShape();
            inner.Children.Add(CreateElement(shape));
            project.Items.Add(inner);
            scene.Children.Add(CreateElement(new SceneDrawable
            {
                ReferencedScene = { Expression = new ReferenceExpression<Scene?>(inner.Id.Value) }
            }));
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            var frames = new ConcurrentQueue<(MediaTime Time, int Width, int Height)>();
            playback.FrameRendered += (time, frame) => frames.Enqueue((time, frame.Width, frame.Height));
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(id, 1.0));
            await WaitForFrameAsync(frames, frame => frame.Time == MediaTime.FromSeconds(1));
            // Let the frames that were already asked for settle.
            await Task.Delay(300);
            int before = frames.Count;

            shape.Width.Value = 40;

            await HeadlessTestHelpers.WaitUntilAsync(() => frames.Count > before, TestLimits.Hang,
                "The paused picture kept the nested scene as it was.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // The editor's preview follows the project's fonts as well (ProjectFontChangeTests).
    [AvaloniaTest]
    public async Task A_font_added_to_the_project_streams_a_new_paused_picture()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-font", 160, 90, duration: MediaTime.FromSeconds(5));
        try
        {
            scene.Children.Add(CreateElement(new TextBlock
            {
                Text = { Value = "IIII" },
                FontFamily = { Value = ProjectFontChangeTests.Family }
            }));
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            var playback = harness.Service.Playbacks!.Active.Single();
            byte[]? shown = null;
            playback.FrameRendered += (time, frame) =>
            {
                if (time == MediaTime.FromSeconds(1)) Volatile.Write(ref shown, frame.GetPixelSpan().ToArray());
            };
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(id, 1.0));
            await HeadlessTestHelpers.WaitUntilAsync(() => Volatile.Read(ref shown) is not null);
            byte[] fallback = Volatile.Read(ref shown)!;

            ProjectFontChangeTests.WriteFont(Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, "resources", "fonts"));

            await HeadlessTestHelpers.WaitUntilAsync(() => !Volatile.Read(ref shown)!.SequenceEqual(fallback), TestLimits.Hang,
                "The paused picture kept the text as it was.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public void Phone_frames_and_audio_follow_the_desktop_range()
    {
        Rational[] rates = [new(30), new(30000, 1001), new(29), new(59), new(2997, 100)];
        foreach (var rate in rates)
        {
            var scene = new Scene(32, 32, "remote-range") { FrameRate = { Value = rate } };
            MediaTime Tenths(int n) => MediaTime.FromFrames(n, rate * 10);
            foreach (int start in new[] { 0, 140, 991, 994, 995, 997, 999 })
                foreach (int duration in new[] { 0, 1, 4, 5, 9, 10, 20, 53, 55, 56, 60 })
                {
                    scene.Start.Value = Tenths(start);
                    scene.Duration.Value = Tenths(duration);
                    var preview = PlaybackRange.From(scene.Start.Value, scene.Start.Value, scene.Duration.Value, rate);
                    int count = preview.EndFrame - preview.StartFrame;
                    string Case(int k) => $"rate={rate}, start={start}/10, duration={duration}/10, k={k}";
                    var range = RemotePlayback.PlaybackTimeRange(scene);
                    Assert.That(range, Is.EqualTo(ExportRange.From(scene)), Case(0));
                    Assert.That(range.End, Is.EqualTo(scene.Start.Value + scene.Duration.Value), Case(0));
                    var last = RemotePlayback.LastFrame(scene);
                    if (count <= 0)
                    {
                        Assert.That(last, Is.EqualTo(MediaTime.Zero), Case(0));
                        Assert.That(RemotePlayback.EvaluateTime(scene, MediaTime.Zero), Is.EqualTo(scene.Start.Value), Case(0));
                        continue;
                    }

                    Assert.That(range.Start, Is.EqualTo(MediaTime.FromFrames(preview.StartFrame, rate)), Case(0));
                    Assert.That(last, Is.EqualTo(MediaTime.FromFrames(count - 1, rate)), Case(count - 1));
                    for (int k = 0; k < count; k++)
                    {
                        var time = RemotePlayback.EvaluateTime(scene, MediaTime.FromFrames(k, rate));
                        Assert.That(time, Is.EqualTo(MediaTime.FromFrames(preview.StartFrame + k, rate)), Case(k));
                    }
                }
        }
    }

    [AvaloniaTest]
    public Task A_cut_at_59_fps_is_on_the_next_frame() => CheckCutAsync(59, 14, 15, 20, 5);

    [AvaloniaTest]
    public Task Rounding_up_starts_picture_and_sound_at_the_cut()
        // Keep playback running while the first audio block is composed on a busy machine.
        => CheckCutAsync(30, 99.7, 100, 400, 299, startsAtCut: true);

    [AvaloniaTest]
    public Task Rounding_down_and_moving_the_paused_start_follow_the_preview() => CheckCutAsync(30, 99.4, 100, 105, 5, moveStart: true);

    private async Task CheckCutAsync(int fps, double startFrame, int cutFrame, int endFrame, int lastOffset,
        bool startsAtCut = false, bool moveStart = false)
    {
        var rate = new Rational(fps);
        MediaTime Frame(int i) => MediaTime.FromFrames(i, rate);
        var start = MediaTime.FromFrames((long)Math.Round(startFrame * 10), rate * 10);
        var cut = Frame(cutFrame);
        var (project, scene, _) = await TestShell.OpenNewSceneAsync("remote-cut", 160, 90,
            frameRate: fps, duration: Frame(endFrame) - start);
        try
        {
            scene.Start.Value = start;
            void AddPicture(Color color, MediaTime from, MediaTime to)
            {
                var element = CreateElement(new RectShape
                {
                    Width = { Value = 160 },
                    Height = { Value = 90 },
                    Fill = { Value = new SolidColorBrush(color) }
                });
                element.Start.Value = from;
                element.Length.Value = to - from;
                scene.Children.Add(element);
            }

            AddPicture(Colors.Red, MediaTime.Zero, cut);
            AddPicture(Colors.Lime, cut, Frame(cutFrame + 10));
            var sound = CreateAudioElement(length: 10);
            sound.Start.Value = cut;
            scene.Children.Add(sound);
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State, new RemotePlaybackParams(id));
            var playback = harness.Service.Playbacks!.Active.Single();
            var frames = new ConcurrentQueue<(MediaTime Time, byte Red, byte Green)>();
            playback.FrameRendered += (time, bitmap) =>
            {
                using var image = bitmap.Convert(BitmapColorType.Bgra8888);
                var pixels = image.GetPixelSpan();
                int center = (image.Height / 2 * image.Width + image.Width / 2) * 4;
                frames.Enqueue((time, pixels[center + 2], pixels[center + 1]));
            };
            var audio = new ConcurrentQueue<AudioFrameSnapshot>();
            playback.AudioPublished += audio.Enqueue;
            await harness.RequestAsync<JsonElement?>(RemotePlaybackMethods.Offer,
                new RemotePreviewOfferParams(id, "first", PreviewTransportTests.Offer));
            await harness.WaitForSignalAsync(signal => signal.Type == RemotePreviewSignalType.Answer);
            await HeadlessTestHelpers.WaitUntilAsync(() => frames.Any(f => f.Time == MediaTime.Zero));
            var first = frames.First(f => f.Time == MediaTime.Zero);
            await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Step, new RemotePlaybackStepParams(id, 1));
            await HeadlessTestHelpers.WaitUntilAsync(() => frames.Any(f => f.Time == Frame(1)));
            var next = frames.First(f => f.Time == Frame(1));
            var last = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Step, new RemotePlaybackStepParams(id, lastOffset + 1));
            await HeadlessTestHelpers.WaitUntilAsync(() => frames.Any(f => f.Time.ToSeconds() == last.Position));

            if (startsAtCut)
            {
                await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Seek, new RemotePlaybackSeekParams(id, 0));
                await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.Play, new RemotePlaybackParams(id));
                await WaitForAudioAsync(audio, block => block.StartTime == MediaTime.Zero);
            }

            Assert.Multiple(() =>
            {
                Assert.That(startsAtCut ? first.Green > first.Red : first.Red > first.Green, Is.True, $"First picture {first}");
                Assert.That(next.Green, Is.GreaterThan(next.Red), $"Next picture {next}");
                Assert.That(last.Position, Is.EqualTo(Frame(lastOffset).ToSeconds()));
                if (startsAtCut)
                    Assert.That(audio.First(b => b.StartTime == MediaTime.Zero).Interleaved[0], Is.GreaterThan(0.1f));
            });

            if (moveStart)
            {
                scene.Start.Value = MediaTime.FromSeconds(99.7 / fps);
                await HeadlessTestHelpers.WaitUntilAsync(() => frames.Any(f => f.Time == Frame(4) && f.Green > f.Red));
                var state = await harness.RequestAsync<RemotePlaybackState>(RemotePlaybackMethods.State, new RemotePlaybackParams(id));
                Assert.That(state.Position, Is.EqualTo(Frame(4).ToSeconds()));
                Assert.That(state.IsPlaying, Is.False);
            }
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static Element CreateElement(Beutl.Engine.EngineObject obj)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(5) }
        };
        element.AddObject(obj);
        return element;
    }

    private static Element CreateAudioElement(double start = 0, double length = 5)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) }
        };
        element.AddObject(new StepAudioSound());
        return element;
    }

    private static async Task<int> CountFramesAsync(Func<int> read)
    {
        // Settle into the new rate first.
        await Task.Delay(400);
        int start = read();
        await Task.Delay(1000);
        return read() - start;
    }

    private static Task WaitForFrameAsync(ConcurrentQueue<(MediaTime Time, int Width, int Height)> frames,
        Func<(MediaTime Time, int Width, int Height), bool> match)
        => HeadlessTestHelpers.WaitUntilAsync(() => frames.Any(match), TestLimits.Hang, "The frame was not streamed.");

    private static Task WaitForAudioAsync(ConcurrentQueue<AudioFrameSnapshot> audio,
        Func<AudioFrameSnapshot, bool> match)
        => HeadlessTestHelpers.WaitUntilAsync(() => audio.Any(match), TestLimits.Hang, "Audio was not published.");

    private static async Task<int> CodeOfAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (RemoteRpcException ex)
        {
            return ex.Code;
        }
        Assert.Fail("The request succeeded.");
        return 0;
    }

    // A RemoteControlService over the test shell's window, and a phone with the projects and playback capabilities unless
    // a test names others.
    private sealed class Harness : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _owned = [];
        private readonly ConcurrentQueue<RemotePlaybackState> _changes = new();
        private readonly ConcurrentQueue<RemotePreviewSignal> _signals = new();

        public RemoteConnection Connection { get; private set; }

        public RemoteControlService Service { get; private set; } = null!;

        // The scene lookups, which a test can hold; only with gated.
        public GatedScenes? Gate { get; private set; }

        public static async Task<Harness> StartAsync(string directory, bool gated = false, string[]? capabilities = null)
        {
            var harness = new Harness();
            var runtime = new AgentRuntimeManager(new AgentTabTestBridge(), new AgentThreadStore(Path.Combine(directory, "agents")),
                new AgentBinaryLocator(probeVersions: false));
            harness._owned.Add(runtime);
            var api = RemoteTestPhone.CreateApi();
            harness._owned.Add(api);
            var sources = new AppRemoteProjectSources(BeutlApplication.Current, TestShell.Configuration.ViewConfig, runtime,
                TestShell.Project.Sessions.Ledger, TestShell.CreateRenderServices(), TestShell.Configuration.EditorConfig,
                api, TestShell.Configuration);
            IRemoteProjectSources projects = sources;
            if (gated)
                projects = harness.Gate = new GatedScenes(sources);
            harness.Service = new RemoteControlService(api, TestShell.Notifications, Path.Combine(directory, "remote"), projects);
            harness._owned.Insert(0, harness.Service);
            var phone = RemoteIdentity.Create();
            await RemoteTestPhone.StartAsync(harness.Service, phone);
            var client = RemoteTestPhone.CreateClient(harness.Service, phone,
                capabilities ?? [RemoteProjectMethods.Capability, RemotePlaybackMethods.Capability, RemotePlaybackMethods.ReducedCapability],
                harness.OnNotification);
            harness._owned.Insert(0, client);
            harness.Connection = await RemoteTestPhone.ConnectAsync(harness.Service, client);
            return harness;
        }

        private void OnNotification(RemoteSession session, string method, JsonElement? parameters)
        {
            if (parameters is not { } element) return;
            if (method == RemotePlaybackMethods.Changed)
                _changes.Enqueue(element.Deserialize<RemotePlaybackState>(RemoteJson.Options)!);
            else if (method == RemotePlaybackMethods.Signal)
                _signals.Enqueue(element.Deserialize<RemotePreviewSignal>(RemoteJson.Options)!);
        }

        public async Task<RemotePreviewSignal> WaitForSignalAsync(Func<RemotePreviewSignal, bool> match)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => _signals.Any(match), RemoteTestPhone.Timeout, "No such signal arrived.");
            return _signals.First(match);
        }

        public async Task<RemotePlaybackState> WaitForChangeAsync(Func<RemotePlaybackState, bool> match)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => _changes.Any(match), RemoteTestPhone.Timeout, "No such playback/changed arrived.");
            return _changes.Last(match);
        }

        public async Task<IReadOnlyList<RemoteProject>> ListAsync()
            => (await RequestAsync<RemoteProjectList>(RemoteProjectMethods.List, null)).Projects;

        public Task<RemoteProjectOpened> OpenAsync(string id)
            => RequestAsync<RemoteProjectOpened>(RemoteProjectMethods.Open, new RemoteProjectOpenParams(id));

        public Task CloseAsync(string id) => RequestAsync<JsonElement?>(RemoteProjectMethods.Close, new RemoteProjectCloseParams(id));

        public async Task<T> RequestAsync<T>(string method, object? parameters)
        {
            JsonElement? element = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, RemoteJson.Options);
            JsonElement result = await Connection.Session.RequestAsync(method, element).WaitAsync(RemoteTestPhone.Timeout);
            return result.Deserialize<T>(RemoteJson.Options)!;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (IAsyncDisposable owned in _owned)
                await owned.DisposeAsync();
        }
    }

    // The app's sources, with scene lookups that wait while held.
    private sealed class GatedScenes(AppRemoteProjectSources inner)
        : IRemoteProjectSources, IRemoteProjectLoader, IRemoteSceneSource, IDisposable
    {
        private TaskCompletionSource? _release;

        public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Hold()
        {
            Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Release() => _release?.TrySetResult();

        public event Action<string?>? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public event Action<Project>? ProjectUnloaded
        {
            add => inner.ProjectUnloaded += value;
            remove => inner.ProjectUnloaded -= value;
        }

        public async Task<RemotePlaybackScene?> FindSceneAsync(string projectFile, string? scenePath, CancellationToken cancellationToken)
        {
            if (_release is { } release)
            {
                Entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            return await inner.FindSceneAsync(projectFile, scenePath, cancellationToken);
        }

        public Task<RemoteLoadedProject> LoadAsync(string projectFile, CancellationToken cancellationToken)
            => inner.LoadAsync(projectFile, cancellationToken);

        public Task<IReadOnlyList<string>> GetRecentProjectsAsync() => inner.GetRecentProjectsAsync();

        public Task<IReadOnlyList<string>> GetOpenProjectsAsync() => inner.GetOpenProjectsAsync();

        public IReadOnlyList<AgentThreadActivity> GetActiveThreads() => inner.GetActiveThreads();

        public Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string projectFile, CancellationToken cancellationToken)
            => inner.ListThreadsAsync(projectFile, cancellationToken);

        public string GetThumbnailPath(string projectFile) => inner.GetThumbnailPath(projectFile);

        public void Dispose() => inner.Dispose();
    }
}
