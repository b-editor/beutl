using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Audio.Composing;
using Beutl.Editor.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// One main window plays at a time (#5305). Real playback needs an audio device, so the player that plays already only looks like
// it, and the one that starts is a shuttle where it has to move.
[TestFixture, NonParallelizable]
public sealed class PlaybackOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum Start { PlayButton, PresentationWindow, Extension, ExtensionOnAnotherThread, ShuttleForward, ShuttleBackward }

    [AvaloniaTest]
    public async Task Playback_pauses_the_player_of_the_other_window([Values] Start start)
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        PlayerViewModel playing = await OpenPlayerAsync(windows.First), starting = await OpenPlayerAsync(windows.Second);
        TaskCompletionSource playback = LookLikePlaying(playing);

        // A preview that is only drawn is no playback.
        starting.Next.Execute();
        HeadlessTestHelpers.Settle();
        Assert.That(playing.IsPlaying.Value, Is.True);

        bool? startedByThen = null;
        using IDisposable pause = playing.IsPlaying.Skip(1).Subscribe(_ => startedByThen = starting.IsPlaying.Value);
        await StartAsync(starting, start);
        await HeadlessTestHelpers.WaitUntilAsync(() => !playing.IsPlaying.Value, s_timeout, "The other window plays on.");

        Assert.That(PauseOf(starting).IsCompleted, Is.True, "Nobody has paused the one that has started.");
        if (start != Start.ExtensionOnAnotherThread)
            Assert.That(startedByThen, Is.True);
        await StopAsync(playing, playback);
        await starting.Pause().WaitAsync(s_timeout);
    }

    // A pause ends once the sound that is being composed is done, however long that takes.
    [AvaloniaTest]
    public async Task The_new_playback_does_not_wait_for_the_other_one_to_stop()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        PlayerViewModel playing = await OpenPlayerAsync(windows.First), starting = await OpenPlayerAsync(windows.Second);
        TaskCompletionSource playback = LookLikePlaying(playing);
        using var composed = new ManualResetEventSlim();
        Task composing = ComposeThread.Dispatcher.InvokeAsync(() => { composed.Wait(s_timeout); });
        try
        {
            starting.ShuttleForward();
            playback.SetResult();
            await WaitUntilItMovesAsync(starting);

            Assert.That(playing.IsPlaying.Value, Is.False);
            Assert.That(PauseOf(playing).IsCompleted, Is.False, "It has not stopped yet.");
        }
        finally
        {
            composed.Set();
            await composing.WaitAsync(s_timeout);
        }

        await StopAsync(playing, playback);
        await starting.Pause().WaitAsync(s_timeout);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Of_two_that_start_at_once_one_plays_on(bool oldestFirst)
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        PlayerViewModel first = await OpenPlayerAsync(windows.First), second = await OpenPlayerAsync(windows.Second);
        (PlayerViewModel earlier, PlayerViewModel later) = oldestFirst ? (first, second) : (second, first);

        earlier.ShuttleForward();
        later.ShuttleForward();

        await HeadlessTestHelpers.WaitUntilAsync(() => !earlier.IsPlaybackActive, s_timeout, "Both play.");
        await WaitUntilItMovesAsync(later);
        Assert.That(earlier.IsPlaybackActive, Is.False);
        await later.Pause().WaitAsync(s_timeout);
    }

    [AvaloniaTest]
    public async Task What_the_players_of_one_window_do_is_up_to_it()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        PlayerViewModel own = await OpenPlayerAsync(windows.First), other = await OpenPlayerAsync(windows.Second);
        windows.First.MenuBar.OpenFileCore(SceneOf(TwoMainWindows.WriteProject("second-scene")));
        HeadlessTestHelpers.Settle();
        PlayerViewModel starting = TwoMainWindows.EditorOf(windows.First).Player;
        Assert.That(starting, Is.Not.SameAs(own));
        TaskCompletionSource ownPlayback = LookLikePlaying(own), otherPlayback = LookLikePlaying(other);

        starting.ShuttleForward();

        await HeadlessTestHelpers.WaitUntilAsync(() => !other.IsPlaying.Value, s_timeout, "The other window plays on.");
        Assert.That(own.IsPlaying.Value, Is.True);
        Assert.That(PauseOf(own).IsCompleted, Is.True);
        await StopAsync(own, ownPlayback);
        await StopAsync(other, otherPlayback);
        await starting.Pause().WaitAsync(s_timeout);
    }

    // A sound of the file tab is heard without the scenes of any window.
    [AvaloniaTest]
    public async Task A_sound_file_pauses_the_players_of_all_windows()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        PlayerViewModel first = await OpenPlayerAsync(windows.First), second = await OpenPlayerAsync(windows.Second);
        TaskCompletionSource firstPlayback = LookLikePlaying(first), secondPlayback = LookLikePlaying(second);

        windows.App.PauseScenes();

        await HeadlessTestHelpers.WaitUntilAsync(() => !first.IsPlaying.Value && !second.IsPlaying.Value, s_timeout, "A scene plays on.");
        await StopAsync(first, firstPlayback);
        await StopAsync(second, secondPlayback);
    }

    private static async Task StartAsync(PlayerViewModel player, Start start)
    {
        switch (start)
        {
            // The command of the space bar and of the palette as well.
            case Start.PlayButton:
                await player.PlayPause.ExecuteAsync();
                break;
            case Start.PresentationWindow:
                var owner = new Window();
                owner.Show();
                var presentation = new PresentationWindow(player);
                presentation.ShowOnScreen(owner, null, fullscreen: false);
                presentation.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
                owner.Close();
                break;
            // The mobile preview calls it too.
            case Start.Extension:
                ((IPreviewPlayer)player).Play();
                break;
            case Start.ExtensionOnAnotherThread:
                await Task.Run(((IPreviewPlayer)player).Play);
                break;
            case Start.ShuttleForward:
                player.ShuttleForward();
                break;
            case Start.ShuttleBackward:
                player.ShuttleBackward();
                break;
        }
    }

    // With the playhead in the middle of its scene.
    private static async Task<PlayerViewModel> OpenPlayerAsync(MainViewModel window)
    {
        await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject("playing"));
        EditViewModel editor = TwoMainWindows.EditorOf(window);
        ClockOf(editor.Player).Seek(MediaTime.FromSeconds(10));
        return editor.Player;
    }

    private static string SceneOf(string project)
    {
        string name = Path.GetFileNameWithoutExtension(project);
        return Path.Combine(Path.GetDirectoryName(project)!, name, $"{name}.scene");
    }

    // Until the returned source is completed, its playback has not ended, as when a native call does not return.
    private static TaskCompletionSource LookLikePlaying(PlayerViewModel player)
    {
        var playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PlaybackOf(player) = playback.Task;
        player.IsPlaying.Value = true;
        return playback;
    }

    private static async Task StopAsync(PlayerViewModel player, TaskCompletionSource playback)
    {
        playback.TrySetResult();
        await player.Pause().WaitAsync(s_timeout);
    }

    private static async Task WaitUntilItMovesAsync(PlayerViewModel player)
    {
        MediaTime from = ClockOf(player).CurrentTime.Value;
        await HeadlessTestHelpers.WaitUntilAsync(() => ClockOf(player).CurrentTime.Value > from, s_timeout, "It does not play.");
        Assert.That(player.IsPlaying.Value, Is.True);
    }

    private static IEditorClock ClockOf(PlayerViewModel player)
        => (IEditorClock)player.EditViewModel.GetService(typeof(IEditorClock))!;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playbackTask")]
    private static extern ref Task PlaybackOf(PlayerViewModel player);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pauseTask")]
    private static extern ref Task PauseOf(PlayerViewModel player);
}
