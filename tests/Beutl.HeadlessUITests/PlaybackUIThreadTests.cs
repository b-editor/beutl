using System.Collections.Concurrent;
using System.Reactive.Linq;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Editor.Services;
using Beutl.Models;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Playback runs from a frame timer on a thread-pool thread, but editors subscribed to the playhead read collections
// that the UI thread edits. So the playhead, the preview and IsPlaying must change on the UI thread, nothing posted
// for a run may land after it stopped or rewound, and a subscriber that throws must stop playback, not the process.
[NonParallelizable]
[TestFixture]
public class PlaybackUIThreadTests
{
    [AvaloniaTest]
    public async Task Playback_NotifiesThePlayheadPreviewAndIsPlaying_OnTheUIThread()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(0.5));
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        var offThread = new ConcurrentQueue<string>();
        int clockChanges = 0;
        int previewChanges = 0;
        int playingChanges = 0;
        // Once playback stops, the paused preview renders the playhead frame on the render thread; that is not
        // playback, so only the run itself counts.
        bool running = true;
        using IDisposable clockSubscription = clock
            .CurrentTime.Skip(1)
            .Subscribe(_ =>
            {
                if (Volatile.Read(ref running))
                    Record(ref clockChanges, offThread, "CurrentTime");
            });
        using IDisposable previewSubscription = editor
            .Player.PreviewImage.Skip(1)
            .Subscribe(_ =>
            {
                if (Volatile.Read(ref running))
                    Record(ref previewChanges, offThread, "PreviewImage");
            });
        using IDisposable playingSubscription = editor
            .Player.IsPlaying.Skip(1)
            .Subscribe(playing =>
            {
                Record(ref playingChanges, offThread, "IsPlaying");
                if (!playing)
                    Volatile.Write(ref running, false);
            });

        // The scene is half a second long, so playback stops at its end by itself.
        editor.Player.Play();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => playingChanges >= 2 && !editor.Player.IsPlaybackActive,
            TimeSpan.FromSeconds(120),
            pump: false
        );

        Assert.Multiple(() =>
        {
            Assert.That(clockChanges, Is.GreaterThan(1), "playback must move the playhead");
            Assert.That(previewChanges, Is.GreaterThan(1), "playback must show frames");
            Assert.That(offThread, Is.Empty, "notifications that arrived off the UI thread");
        });
    }

    // At the end of a looping scene the playhead goes back to the start and playback goes on. A frame or a stop
    // that the run posted before the rewind must not land after it.
    [AvaloniaTest]
    public async Task LoopPlayback_RewindsToTheStart_AndKeepsPlaying()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(0.3));
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        var times = new ConcurrentQueue<MediaTime>();
        var offThread = new ConcurrentQueue<string>();
        int clockChanges = 0;
        using IDisposable subscription = clock
            .CurrentTime.Skip(1)
            .Subscribe(time =>
            {
                Record(ref clockChanges, offThread, "CurrentTime");
                times.Enqueue(time);
            });
        editor.Player.IsLoopEnabled.Value = true;

        try
        {
            editor.Player.Play();
            // A stop that landed after a restart would end playback before the second rewind.
            await HeadlessTestHelpers.WaitUntilAsync(() => Rewinds(times) >= 2, TimeSpan.FromSeconds(120), pump: false);
        }
        finally
        {
            await editor.Player.Pause();
            editor.Player.IsLoopEnabled.Value = false;
        }

        MediaTime[] seen = [.. times];
        Assert.Multiple(() =>
        {
            Assert.That(offThread, Is.Empty, "notifications that arrived off the UI thread");
            for (int i = 1; i < seen.Length; i++)
            {
                if (seen[i] < seen[i - 1])
                {
                    Assert.That(
                        seen[i],
                        Is.EqualTo(editor.Scene.Start.Value),
                        $"the playhead went back from {seen[i - 1]} to {seen[i]}, not to the start of the scene"
                    );
                }
            }
        });
    }

    // Pause disowns the run first, so what the run posted before it cannot move the playhead afterwards.
    [AvaloniaTest]
    public async Task Pause_LeavesThePlayheadWhereItStopped()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(30));
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();

        editor.Player.Play();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => clock.CurrentTime.Value >= MediaTime.FromSeconds(0.2),
            TimeSpan.FromSeconds(120),
            pump: false
        );
        await editor.Player.Pause();
        MediaTime pausedAt = clock.CurrentTime.Value;

        // Let whatever is still queued on the UI thread run.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(pausedAt));
            Assert.That(editor.Player.IsPlaying.Value, Is.False);
        });
    }

    // A playhead subscriber that threw used to escape the timer callback, which ends the process.
    [AvaloniaTest]
    public async Task SubscriberThatThrows_StopsPlayback()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(30));
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        int thrown = 0;
        using IDisposable subscription = clock
            .CurrentTime.Skip(1)
            .Subscribe(_ =>
            {
                if (Interlocked.Exchange(ref thrown, 1) == 0)
                    throw new InvalidOperationException("A playhead subscriber failed.");
            });

        editor.Player.Play();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => thrown == 1 && !editor.Player.IsPlaybackActive,
            TimeSpan.FromSeconds(120),
            pump: false
        );

        Assert.That(editor.Player.IsPlaying.Value, Is.False);
    }

    // The loop restart sets IsPlaying on the UI thread. If a subscriber throws there, playback must stop rather
    // than stay marked as playing with nothing playing, which would make Play() refuse to start again.
    [AvaloniaTest]
    public async Task LoopRestartWhoseSubscriberThrows_StopsPlayback_AndPlayStartsAgain()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(0.3));
        int starts = 0;
        // The first start is Play() itself; the second is the restart at the end of the first pass.
        using IDisposable subscription = editor
            .Player.IsPlaying.Skip(1)
            .Where(playing => playing)
            .Subscribe(_ =>
            {
                if (Interlocked.Increment(ref starts) == 2)
                    throw new InvalidOperationException("An IsPlaying subscriber failed.");
            });
        editor.Player.IsLoopEnabled.Value = true;

        try
        {
            editor.Player.Play();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => starts >= 2 && !editor.Player.IsPlaybackActive,
                TimeSpan.FromSeconds(120),
                pump: false
            );
            Assert.That(editor.Player.IsPlaying.Value, Is.False);

            editor.Player.Play();
            Assert.That(editor.Player.IsPlaying.Value, Is.True, "Play() must start again");
        }
        finally
        {
            await editor.Player.Pause();
            editor.Player.IsLoopEnabled.Value = false;
        }
    }

    // The end of a looping pass clears IsPlaying on the UI thread. If a subscriber throws there, playback must stop
    // instead of rewinding into the next pass.
    [AvaloniaTest]
    public async Task LoopEndWhoseSubscriberThrows_StopsPlayback()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(0.3));
        int starts = 0;
        int stops = 0;
        using IDisposable subscription = editor
            .Player.IsPlaying.Skip(1)
            .Subscribe(playing =>
            {
                if (playing)
                    Interlocked.Increment(ref starts);
                else if (Interlocked.Increment(ref stops) == 1)
                    throw new InvalidOperationException("An IsPlaying subscriber failed.");
            });
        editor.Player.IsLoopEnabled.Value = true;

        try
        {
            editor.Player.Play();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => stops >= 1 && !editor.Player.IsPlaybackActive,
                TimeSpan.FromSeconds(120),
                pump: false
            );

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.IsPlaying.Value, Is.False);
                Assert.That(starts, Is.EqualTo(1), "playback must not start another pass");
            });
        }
        finally
        {
            await editor.Player.Pause();
            editor.Player.IsLoopEnabled.Value = false;
        }
    }

    // When playback ends, the stopped state is restored on the UI thread: the frame cache leaves its playback mode
    // and the preview follows the playhead again. A subscriber that throws on IsPlaying's change to false must not
    // cut that restoration short.
    [AvaloniaTest]
    public async Task EndWhoseSubscriberThrows_StillRestoresThePausedPreview()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(0.3));
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        int stops = 0;
        using IDisposable subscription = editor
            .Player.IsPlaying.Skip(1)
            .Where(playing => !playing)
            .Subscribe(_ =>
            {
                if (Interlocked.Increment(ref stops) == 1)
                    throw new InvalidOperationException("An IsPlaying subscriber failed.");
            });

        editor.Player.Play();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => stops >= 1 && !editor.Player.IsPlaybackActive,
            TimeSpan.FromSeconds(120),
            pump: false
        );
        Assert.That(
            editor.FrameCacheManager.Value.Options.DeletionStrategy,
            Is.EqualTo(FrameCacheDeletionStrategy.Old)
        );

        // Let the render that the stopped state queued land first, so that only the seek below can change the preview.
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(120));
        int previews = 0;
        using IDisposable previewSubscription = editor
            .Player.PreviewImage.Skip(1)
            .Subscribe(_ => Interlocked.Increment(ref previews));
        clock.Seek(MediaTime.FromSeconds(0.1));
        await HeadlessTestHelpers.WaitUntilAsync(
            () => Volatile.Read(ref previews) >= 1,
            TimeSpan.FromSeconds(120),
            pump: false
        );
    }

    private static void Record(ref int count, ConcurrentQueue<string> offThread, string what)
    {
        Interlocked.Increment(ref count);
        if (!Dispatcher.UIThread.CheckAccess())
            offThread.Enqueue(what);
    }

    private static int Rewinds(ConcurrentQueue<MediaTime> times)
    {
        MediaTime[] seen = [.. times];
        int rewinds = 0;
        for (int i = 1; i < seen.Length; i++)
        {
            if (seen[i] < seen[i - 1])
                rewinds++;
        }

        return rewinds;
    }

    // The playhead moves when a frame is shown. Between two of those moments the playback time still runs on.
    [AvaloniaTest]
    public async Task PlaybackTime_RunsOnBetweenFrames_AndIsNullWhileStopped()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(30));
        IPreviewPlayer player = editor.Player;
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        Assert.That(player.GetPlaybackTime(), Is.Null);

        player.Play();
        try
        {
            Assert.That(player.IsPlaying.Value, Is.True);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => clock.CurrentTime.Value > MediaTime.Zero,
                TimeSpan.FromSeconds(120),
                pump: false
            );

            bool ranOn = false;
            for (int attempt = 0; attempt < 200 && !ranOn; attempt++)
            {
                MediaTime playhead = clock.CurrentTime.Value;
                MediaTime before = player.GetPlaybackTime()!.Value;
                Thread.Sleep(1);
                ranOn = player.GetPlaybackTime()!.Value > before && clock.CurrentTime.Value == playhead;
                await Task.Delay(1);
            }

            Assert.That(ranOn, Is.True);
        }
        finally
        {
            await player.Pause();
        }

        Assert.That(player.GetPlaybackTime(), Is.Null);
    }

    // A native audio call that hangs leaves the playback task and its clock running behind a pause that timed out.
    [AvaloniaTest]
    public async Task PlaybackTime_IsNullOnceStopped_WhateverThePlaybackTaskIsStillDoing()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditor(MediaTime.FromSeconds(30));
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();

        editor.Player.Play();
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () => clock.CurrentTime.Value > MediaTime.Zero,
                TimeSpan.FromSeconds(120),
                pump: false
            );
            Assert.That(editor.Player.GetPlaybackTime(), Is.Not.Null);

            editor.Player.IsPlaying.Value = false;

            Assert.That(editor.Player.GetPlaybackTime(), Is.Null);
        }
        finally
        {
            await editor.Player.Pause();
        }
    }

    private static async Task<EditViewModel> OpenEditor(MediaTime duration)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "playback-ui-thread",
            320,
            240,
            duration: duration
        );

        // Let the preview render queued by opening the scene finish first.
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(120));
        return editor;
    }
}
