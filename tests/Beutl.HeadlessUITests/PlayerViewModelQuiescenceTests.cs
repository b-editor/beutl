using System.Reactive.Linq;
using System.Reflection;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Editor.Services;
using Beutl.Graphics.Rendering;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class PlayerViewModelQuiescenceTests
{
    [AvaloniaTest]
    public async Task History_waits_for_active_composition_after_the_playback_timeout()
    {
        EditViewModel editor = await OpenEditor();
        var sound = AddBlockingSound(editor.Scene);
        Task playback = StartComposition(editor);
        Task<bool>? mutation = null;
        bool mutated = false;
        try
        {
            await sound.Entered.Task.WaitAsync(TestLimits.Hang);
            mutation = editor.ExecuteGuardedHistoryMutationAsync(() => true, () =>
            {
                mutated = true;
                editor.Scene.Children.Clear();
                return true;
            }).AsTask();

            await Task.WhenAny(mutation, Task.Delay(TimeSpan.FromSeconds(6)));
            bool uiResponded = false;
            await Dispatcher.UIThread.InvokeAsync(() => uiResponded = true);
            Assert.Multiple(() =>
            {
                Assert.That(playback.IsCompleted, Is.False, "composition is still using the live scene");
                Assert.That(mutation.IsCompleted, Is.False, "the native playback timeout must not release scene readers");
                Assert.That(mutated, Is.False);
                Assert.That(uiResponded, Is.True, "waiting for composition must yield the UI thread");
            });
        }
        finally
        {
            sound.Release.Set();
            await playback.WaitAsync(TestLimits.Hang);
            if (mutation is not null)
                await mutation.WaitAsync(TestLimits.Hang);
            sound.Release.Dispose();
        }

        Assert.That(mutated, Is.True);
    }

    [AvaloniaTest]
    public async Task A_pending_pause_prevents_queued_playback_startup()
    {
        EditViewModel editor = await OpenEditor();
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        editor.Scene.Duration.Value = MediaTime.FromSeconds(30);
        clock.Seek(MediaTime.FromSeconds(5));
        int startedBuffers = 0;
        using var subscription = editor.BufferStatus.StartTime.Subscribe(time =>
        {
            if (time != MediaTime.Zero)
                Interlocked.Increment(ref startedBuffers);
        });
        object sessionLock = typeof(PlaybackSessionGuard)
            .GetField("_sync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(GetSessionGuard(editor.Player))!;
        Task? pause = null;
        try
        {
            Task playback;
            lock (sessionLock)
            {
                // Let Play claim its session, but keep its worker out of PlayInternal until
                // Pause has closed admission and queued its UI-side drain.
                editor.Player.Play();
                playback = (Task)typeof(PlayerViewModel)
                    .GetField("_playbackTask", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(editor.Player)!;
                pause = editor.Player.Pause();
            }

            // Keep this UI turn occupied so PauseCore cannot retire the generation yet. The
            // queued worker must stop without initializing scene buffers or an audio backend.
            // A loaded CI runner can delay the worker; the ordering, not the 5-second budget,
            // is what this test checks.
            bool stopped = playback.Wait(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(stopped, Is.True);
                Assert.That(Volatile.Read(ref startedBuffers), Is.Zero);
                Assert.That(editor.Player.IsPlaying.Value, Is.False);
                Assert.That(pause.IsCompleted, Is.False);
            });
        }
        finally
        {
            if (pause is not null)
                await pause.WaitAsync(TestLimits.Hang);
        }
    }

    [AvaloniaTest]
    public async Task A_faulted_playback_task_still_drains_scene_work_before_history_mutation()
    {
        EditViewModel editor = await OpenEditor();
        var sound = AddBlockingSound(editor.Scene);
        Task composition = StartComposition(editor);
        Task<bool>? mutation = null;
        bool mutated = false;
        try
        {
            await sound.Entered.Task.WaitAsync(TestLimits.Hang);
            SetPlaybackTask(editor.Player, Task.FromException(new InvalidOperationException("Playback failed.")));
            mutation = editor.ExecuteGuardedHistoryMutationAsync(() => true, () =>
            {
                mutated = true;
                editor.Scene.Children.Clear();
                return true;
            }).AsTask();

            // Keep composition blocked while the other stop work finishes, so a regressed
            // Pause that omits its compose barrier cannot pass only because it has not resumed.
            await Task.WhenAny(mutation, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.Multiple(() =>
            {
                Assert.That(mutation.IsCompleted, Is.False);
                Assert.That(mutated, Is.False, "a failed backend must not release active scene readers");
            });
        }
        finally
        {
            sound.Release.Set();
            await composition.WaitAsync(TestLimits.Hang);
            if (mutation is not null)
                await mutation.WaitAsync(TestLimits.Hang);
            sound.Release.Dispose();
        }

        Assert.That(mutated, Is.True, "a backend failure must not prevent a safe history operation");
        await editor.Player.Pause().WaitAsync(TestLimits.Hang);
    }

    [AvaloniaTest]
    [TestCase(true, false, 2.0f)]
    [TestCase(true, true, 0.5f)]
    [TestCase(false, false, 1.0f)]
    public async Task Shuttle_during_normal_playback_goes_on_from_its_speed(bool forward, bool fineGrain, float speed)
    {
        EditViewModel editor = await OpenEditor();
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        editor.Scene.Duration.Value = MediaTime.FromSeconds(600);
        clock.Seek(MediaTime.FromSeconds(300));
        PlayerViewModel player = editor.Player;
        // As normal playback is, which needs an audio device.
        var playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetPlaybackTask(player, playback.Task);
        player.PlaybackDirection.Value = PlaybackDirection.Forward;
        player.IsPlaying.Value = true;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = player.IsPlaying.Skip(1).Subscribe(playing =>
        {
            if (playing) started.TrySetResult();
        });

        try
        {
            if (forward) player.ShuttleForward(fineGrain);
            else player.ShuttleBackward(fineGrain);
            playback.SetResult();
            await started.Task.WaitAsync(TestLimits.Hang);

            Assert.That(player.PlaybackDirection.Value, Is.EqualTo(forward ? PlaybackDirection.Forward : PlaybackDirection.Backward));
            Assert.That(player.PlaybackSpeed.Value, Is.EqualTo(speed));
        }
        finally
        {
            playback.TrySetResult();
            await player.Pause().WaitAsync(TestLimits.Hang);
        }
    }

    [AvaloniaTest]
    public async Task Shuttle_pause_drains_clock_updates_before_restarting_in_the_other_direction()
    {
        EditViewModel editor = await OpenEditor();
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        editor.Scene.Duration.Value = MediaTime.FromSeconds(20);
        clock.Seek(MediaTime.FromSeconds(5));

        await MoveAndPause(forward: true);
        await MoveAndPause(forward: false);

        async Task MoveAndPause(bool forward)
        {
            MediaTime start = clock.CurrentTime.Value;
            var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = clock.CurrentTime.Subscribe(time =>
            {
                if (forward ? time > start : time < start)
                    moved.TrySetResult();
            });
            try
            {
                if (forward)
                    editor.Player.ShuttleForward();
                else
                    editor.Player.ShuttleBackward();
                await moved.Task.WaitAsync(TestLimits.Hang);
                Assert.That(editor.Player.IsPlaying.Value, Is.True);
            }
            finally
            {
                await editor.Player.Pause().WaitAsync(TestLimits.Hang);
            }

            MediaTime stoppedTime = clock.CurrentTime.Value;
            // A retired shuttle may have already posted another clock update to the UI thread.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            Assert.Multiple(() =>
            {
                Assert.That(clock.CurrentTime.Value, Is.EqualTo(stoppedTime));
                Assert.That(editor.Player.IsPlaying.Value, Is.False);
                Assert.That(editor.Player.PlaybackDirection.Value, Is.EqualTo(PlaybackDirection.Stopped));
                Assert.That(editor.Player.PlaybackSpeed.Value, Is.EqualTo(1.0f));
            });
        }
    }

    [AvaloniaTest]
    public async Task Closing_an_editor_keeps_its_composer_alive_until_active_composition_finishes()
    {
        EditViewModel editor = await OpenEditor();
        PlayerViewModel player = editor.Player;
        SceneComposer composer = editor.Composer.Value;
        var sound = AddBlockingSound(editor.Scene);
        Task playback = StartComposition(editor);
        Task? closing = null;
        try
        {
            await sound.Entered.Task.WaitAsync(TestLimits.Hang);
            closing = TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!, saveChanges: false).AsTask();

            await Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds(6)));
            Assert.Multiple(() =>
            {
                Assert.That(closing.IsCompleted, Is.False);
                Assert.That(composer.IsDisposed, Is.False, "the audio graph is still in use");
                Assert.That(player.Scene, Is.Not.Null);
            });
        }
        finally
        {
            sound.Release.Set();
            await playback.WaitAsync(TestLimits.Hang);
            if (closing is not null)
                await closing.WaitAsync(TestLimits.Hang);
            sound.Release.Dispose();
        }

        Assert.That(composer.IsDisposed, Is.True);
        Assert.That(player.Scene, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_hung_native_backend_does_not_prevent_pause_when_scene_work_has_finished()
    {
        EditViewModel editor = await OpenEditor();
        var backend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetPlaybackTask(editor.Player, backend.Task);
        try
        {
            await editor.Player.Pause().WaitAsync(TestLimits.Hang);
            Assert.That(backend.Task.IsCompleted, Is.False, "only the backend may be abandoned");
            await editor.Player.Pause().WaitAsync(TestLimits.Hang);
        }
        finally
        {
            backend.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Pause_drains_render_work_and_shares_the_drain_with_overlapping_callers()
    {
        EditViewModel editor = await OpenEditor();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        Task render = RenderThread.Dispatcher.InvokeAsync(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TestLimits.Hang))
                throw new TimeoutException("The test did not release rendering.");
        });
        Task? pause = null;
        try
        {
            await entered.Task.WaitAsync(TestLimits.Hang);
            pause = editor.Player.Pause();
            Assert.That(editor.Player.Pause(), Is.SameAs(pause));
            editor.Player.Play();
            editor.Player.ShuttleForward();
            Assert.Multiple(() =>
            {
                Assert.That(pause.IsCompleted, Is.False, "the playback task can finish before its render producer");
                Assert.That(editor.Player.IsPlaying.Value, Is.False, "a new session must not enter behind the barrier");
            });
            Assert.That(await ((IPreviewPlayer)editor.Player).ComposeAudioAsync(MediaTime.Zero, MediaTime.FromSeconds(1)),
                Is.Null, "idle audio requests must be suspended while draining");
        }
        finally
        {
            release.Set();
            await render.WaitAsync(TestLimits.Hang);
            if (pause is not null)
                await pause.WaitAsync(TestLimits.Hang);
        }
    }

    [AvaloniaTest]
    public async Task Concurrent_pause_callers_share_one_scene_drain()
    {
        EditViewModel editor = await OpenEditor();
        var renderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRender = new ManualResetEventSlim();
        Task render = RenderThread.Dispatcher.InvokeAsync(() =>
        {
            renderEntered.TrySetResult();
            if (!releaseRender.Wait(TestLimits.Hang))
                throw new TimeoutException("The test did not release rendering.");
        });
        using var callersStarted = new CountdownEvent(2);
        TaskCompletionSource<Task>[] calls =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously)
        ];
        Thread[] threads = calls.Select(call => new Thread(() =>
        {
            callersStarted.Signal();
            try
            {
                call.SetResult(editor.Player.Pause());
            }
            catch (Exception ex)
            {
                call.SetException(ex);
            }
        })
        { IsBackground = true }).ToArray();
        try
        {
            await renderEntered.Task.WaitAsync(TestLimits.Hang);
            object requestLock = typeof(PlayerViewModel)
                .GetField("_renderRequestLock", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(editor.Player)!;
            lock (requestLock)
            {
                foreach (Thread thread in threads)
                    thread.Start();
                Assert.That(callersStarted.Wait(TestLimits.Hang), Is.True);
                // Hold startup before its first await. Both callers must reach the contended
                // lock before releasing it, so the check-then-start race is deterministic.
                Assert.That(SpinWait.SpinUntil(() => threads.All(thread =>
                    (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0),
                    TestLimits.Hang), Is.True);
            }

            Task first = await calls[0].Task.WaitAsync(TestLimits.Hang);
            Task second = await calls[1].Task.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(first, Is.SameAs(second));
                Assert.That(editor.Player.Pause(), Is.SameAs(first));
                Assert.That(first.IsCompleted, Is.False, "all callers must await the blocked scene work");
            });
        }
        finally
        {
            releaseRender.Set();
            await render.WaitAsync(TestLimits.Hang);
            foreach (var call in calls)
            {
                Task pause = await call.Task.WaitAsync(TestLimits.Hang);
                await pause.WaitAsync(TestLimits.Hang);
            }
            foreach (Thread thread in threads)
                Assert.That(thread.Join(TestLimits.Hang), Is.True);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_queued_audio_buffer_checks_stop_state_on_the_compose_thread(bool cancelToken)
    {
        EditViewModel editor = await OpenEditor();
        var sound = AddBlockingSound(editor.Scene);
        sound.Release.Set();
        using var cts = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task blocker = ComposeThread.Dispatcher.InvokeAsync(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TestLimits.Hang))
                throw new TimeoutException("The test did not release the compose dispatcher.");
        });
        Task? pause = null;
        Task<(AudioBuffer? Audio, MediaTime SceneEnd)>? buffer = null;
        bool bufferWasComposed = false;
        try
        {
            await entered.Task.WaitAsync(TestLimits.Hang);
            int generation = GetSessionGuard(editor.Player).Claim(static () => { });
            buffer = ComposeThread.Dispatcher.InvokeAsync(() =>
                editor.Player.FillAudioData(MediaTime.Zero, editor.Scene, generation, cts.Token));
            if (cancelToken)
                cts.Cancel();
            else
            {
                SetPlaybackTask(editor.Player, buffer);
                pause = editor.Player.Pause();
            }
        }
        finally
        {
            release.Set();
            // Keep this UI turn until the queued audio reaches its admission check. PauseCore
            // may still be queued on the UI dispatcher, but the stop request must already apply.
            if (pause is not null)
                ComposeThread.Dispatcher.Invoke(static () => { });
            await blocker.WaitAsync(TestLimits.Hang);
            if (buffer is not null)
            {
                using var audio = (await buffer.WaitAsync(TestLimits.Hang)).Audio;
                bufferWasComposed = audio is not null;
            }
            if (pause is not null)
                await pause.WaitAsync(TestLimits.Hang);
            sound.Release.Dispose();
        }
        Assert.That(bufferWasComposed, Is.False);
        Assert.That(sound.Entered.Task.IsCompleted, Is.False, "the retired buffer must not compose the live scene");
    }

    [AvaloniaTest]
    public async Task Auxiliary_audio_reads_leave_active_device_playback_contiguous()
    {
        EditViewModel editor = await OpenEditor();
        var second = MediaTime.FromSeconds(1);
        var twoSeconds = MediaTime.FromSeconds(2);
        editor.Scene.Duration.Value = MediaTime.FromSeconds(4);
        var sound = new PlaybackAudioReadProbe();
        var element = new Element { Length = { Value = editor.Scene.Duration.Value } };
        element.AddObject(sound);
        editor.Scene.Children.Add(element);

        var devicePlayback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        Task blocker = ComposeThread.Dispatcher.InvokeAsync(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TestLimits.Hang))
                throw new TimeoutException("The test did not release the compose dispatcher.");
        });

        try
        {
            await entered.Task.WaitAsync(TestLimits.Hang);
            int generation = GetSessionGuard(editor.Player).Claim(static () => { });
            var firstRead = ComposeThread.Dispatcher.InvokeAsync(() =>
                editor.Player.FillAudioData(MediaTime.Zero, editor.Scene, generation, CancellationToken.None));
            IPreviewPlayer preview = editor.Player;
            var queuedAuxiliary = preview.ComposeAudioAsync(twoSeconds, second);
            // Let the UI admit the auxiliary request before publishing the active playback task.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Normal);
            SetPlaybackTask(editor.Player, devicePlayback.Task);
            release.Set();

            using var first = (await firstRead.WaitAsync(TestLimits.Hang)).Audio;
            var queuedSnapshot = await queuedAuxiliary.WaitAsync(TestLimits.Hang);
            var activeSnapshot = await preview.ComposeAudioAsync(twoSeconds, second).WaitAsync(TestLimits.Hang);
            int graphCount = sound.BlockStartsByGraph.Count;
            using var next = editor.Player.FillAudioData(second, editor.Scene, generation, CancellationToken.None).Audio;

            Assert.Multiple(() =>
            {
                Assert.That(first, Is.Not.Null);
                Assert.That(next, Is.Not.Null);
                foreach (var snapshot in new[] { queuedSnapshot, activeSnapshot })
                {
                    Assert.That(snapshot?.StartTime, Is.EqualTo(twoSeconds));
                    Assert.That(snapshot?.SampleCount, Is.EqualTo(first?.SampleCount));
                    Assert.That(snapshot?.Interleaved[0], Is.EqualTo(0.25f));
                }
                Assert.That(sound.BlockStartsByGraph.Count, Is.EqualTo(graphCount),
                    "the second device read must reuse its graph");
                Assert.That(sound.BlockStartsByGraph[0], Is.EqualTo(new[] { MediaTime.Zero, second, twoSeconds }),
                    "the original graph must keep its buffered input and compose only the next block");
            });
        }
        finally
        {
            release.Set();
            devicePlayback.TrySetResult();
            await blocker.WaitAsync(TestLimits.Hang);
        }
    }

    [AvaloniaTest]
    public async Task Background_idle_audio_requests_cannot_enter_during_a_history_mutation()
    {
        EditViewModel editor = await OpenEditor();
        var sound = AddBlockingSound(editor.Scene);
        sound.Release.Set();
        Task? audio = null;
        Task? request = null;
        try
        {
            await editor.ExecuteGuardedHistoryMutationAsync(() => true, () =>
            {
                var requested = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                request = Task.Run(() => requested.SetResult(((IPreviewPlayer)editor.Player)
                    .ComposeAudioAsync(MediaTime.Zero, MediaTime.FromSeconds(1))));
                audio = requested.Task.WaitAsync(TestLimits.Hang).GetAwaiter().GetResult();
                // Flush any audio work already admitted by the background caller, while the UI
                // thread is still executing this synchronous history mutation.
                ComposeThread.Dispatcher.Invoke(static () => { });
                Assert.That(sound.Entered.Task.IsCompleted, Is.False);
                return true;
            });
            await audio!.WaitAsync(TestLimits.Hang);
            Assert.That(sound.Entered.Task.IsCompleted, Is.True);
        }
        finally
        {
            if (request is not null)
                await request.WaitAsync(TestLimits.Hang);
            if (audio is not null)
                await audio.WaitAsync(TestLimits.Hang);
            sound.Release.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task History_waiting_for_composition_does_not_mutate_an_editor_that_is_closing()
    {
        EditViewModel editor = await OpenEditor();
        var sound = AddBlockingSound(editor.Scene);
        Task playback = StartComposition(editor);
        Task<bool>? mutation = null;
        Task? closing = null;
        bool mutated = false;
        try
        {
            await sound.Entered.Task.WaitAsync(TestLimits.Hang);
            mutation = editor.ExecuteGuardedHistoryMutationAsync(() => true, () => mutated = true).AsTask();
            closing = TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!, saveChanges: false).AsTask();
        }
        finally
        {
            sound.Release.Set();
            await playback.WaitAsync(TestLimits.Hang);
            if (mutation is not null)
                await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                    await mutation.WaitAsync(TestLimits.Hang));
            if (closing is not null)
                await closing.WaitAsync(TestLimits.Hang);
            sound.Release.Dispose();
        }
        Assert.That(mutated, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_stopped_render_producer_cannot_publish_a_new_wait(bool cancelToken)
    {
        EditViewModel editor = await OpenEditor();
        using var cts = new CancellationTokenSource();
        using var playing = new ReactivePropertySlim<bool>(true);
        using var producer = new BufferedPlayer(editor, playing, new Rational(30), cts.Token);
        if (cancelToken)
            cts.Cancel();
        else
            playing.Value = false;
        var gate = (BufferedPlayerWaitGate)typeof(BufferedPlayer)
            .GetField("_waitRenderGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(producer)!;
        using var wait = new CancellationTokenSource();
        Assert.That(gate.Publish(wait), Is.False, "a pause before wait publication must not leave the render barrier blocked");
    }

    private static async Task<EditViewModel> OpenEditor()
        => (await TestShell.OpenNewSceneAsync("playback-quiescence")).Editor;

    private static BlockingPlaybackSound AddBlockingSound(Scene scene)
    {
        var sound = new BlockingPlaybackSound();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
        element.Objects.Add(sound);
        scene.Children.Add(element);
        return sound;
    }

    private static Task StartComposition(EditViewModel editor)
    {
        int generation = GetSessionGuard(editor.Player).Claim(static () => { });
        Task playback = Task.Run(() =>
        {
            using var audio = editor.Player.FillAudioData(
                MediaTime.Zero, editor.Scene, generation, CancellationToken.None).Audio;
        });
        SetPlaybackTask(editor.Player, playback);
        return playback;
    }

    private static PlaybackSessionGuard GetSessionGuard(PlayerViewModel player) =>
        (PlaybackSessionGuard)typeof(PlayerViewModel)
            .GetField("_sessionGuard", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(player)!;

    private static void SetPlaybackTask(PlayerViewModel player, Task playback)
    {
        typeof(PlayerViewModel).GetField("_playbackTask", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(player, playback);
    }
}

public sealed partial class BlockingPlaybackSound : Sound
{
    public BlockingPlaybackSound() => ScanProperties<BlockingPlaybackSound>();

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ManualResetEventSlim Release { get; } = new();

    public override void Compose(AudioContext context, Sound.Resource resource)
    {
        Entered.TrySetResult();
        if (!Release.Wait(TestLimits.Hang))
            throw new TimeoutException("The test did not release audio composition.");
        context.Clear();
    }

    public partial class Resource
    {
        public override SoundSource.Resource? GetSoundSource() => null;
    }
}

public sealed partial class PlaybackAudioReadProbe : Sound
{
    public PlaybackAudioReadProbe() => ScanProperties<PlaybackAudioReadProbe>();

    internal List<List<MediaTime>> BlockStartsByGraph { get; } = [];

    public override void Compose(AudioContext context, Sound.Resource resource)
    {
        var blockStarts = new List<MediaTime>();
        BlockStartsByGraph.Add(blockStarts);
        context.MarkAsOutput(context.AddNode(new ProbeNode(blockStarts)));
    }

    public partial class Resource
    {
        public override SoundSource.Resource? GetSoundSource() => null;
    }

    private sealed class ProbeNode(List<MediaTime> blockStarts) : AudioNode
    {
        public override int GetLatencySamples(int sampleRate) => 16;

        public override AudioBuffer Process(AudioProcessContext context)
        {
            blockStarts.Add(context.TimeRange.Start);
            var buffer = new AudioBuffer(context.SampleRate, LastProcessedChannelCount, context.GetSampleCount());
            for (int ch = 0; ch < buffer.ChannelCount; ch++)
                buffer.GetChannelData(ch).Fill(0.25f);
            return buffer;
        }
    }
}
