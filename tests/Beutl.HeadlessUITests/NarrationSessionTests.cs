using System.Reactive;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.Components.Narration;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Narration;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// Recording a voice over a scene, with a microphone and a playback of the test's own.
[TestFixture, NonParallelizable]
public sealed class NarrationSessionTests
{
    [SetUp]
    public void SetUp()
    {
        Preferences.Default.Set("Narration.Microphone", "");
        Preferences.Default.Set("Narration.SkipsCount", false);
        Preferences.Default.Set("Narration.PlaysOthers", false);
    }

    [AvaloniaTest]
    public async Task The_seconds_before_the_playhead_are_played_muted_and_the_voice_goes_where_it_was_said()
    {
        using Stage stage = await Stage.CreateAsync("narration-take");
        await stage.Session.OpenAsync();
        Assert.That((stage.Session.State.Value, stage.Session.Microphone.Value), Is.EqualTo((NarrationState.Ready, "Desk")));

        stage.Clock.Seek(MediaTime.FromSeconds(5));
        stage.Session.Record();
        await stage.WaitAsync(() => stage.Player.IsPlaying.Value);
        Assert.That((stage.Player.StartedAt, stage.Player.Mutes, stage.Session.Count.Value), Is.EqualTo((MediaTime.FromSeconds(2), 1, 3)));
        stage.Player.Time = MediaTime.FromSeconds(3.5);
        await stage.WaitAsync(() => stage.Session.Count.Value == 2);

        await stage.SpeakAsync(from: 5.1);
        // The scene can end before the voice does.
        stage.Player.End();
        await stage.WaitAsync(() => stage.Session.Elapsed.Value > TimeSpan.FromSeconds(1));
        Assert.That(stage.Session.Track.Value, Has.Property("Start").EqualTo(MediaTime.FromSeconds(5)).And.Property("Layer").EqualTo(1));

        stage.Session.Stop();
        NarrationResult result = await stage.EndAsync();
        using (Assert.EnterMultipleScope())
        {
            Element element = result.Element!;
            Assert.That((element.Start.Value, element.ZIndex.Value), Is.EqualTo((MediaTime.FromSeconds(5), 1)), "the first layer has the picture");
            Assert.That(element.Length.Value, Is.GreaterThan(MediaTime.FromSeconds(1)));
            string file = element.Objects.OfType<SourceSound>().Single().Source.Value!.Uri.LocalPath;
            Assert.That(File.Exists(file), Is.True);
            Assert.That(Path.GetDirectoryName(file), Does.EndWith(Path.Combine("resources", "materials")));
            Assert.That((stage.Player.Mutes, stage.Session.State.Value), Is.EqualTo((0, NarrationState.Off)));
            Assert.That(stage.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(5)), "to listen to it");
        }

        stage.Editor.HistoryManager.Undo();
        Assert.That(stage.Scene.Children, Has.Count.EqualTo(1), "a step back takes all of it");
    }

    [AvaloniaTest]
    public async Task Recording_again_takes_the_place_of_the_last_recording_which_a_step_back_brings_back()
    {
        using Stage stage = await Stage.CreateAsync("narration-again");
        stage.Session.CountsDown = false;
        Element first = (await RecordAsync()).Element!;

        // What is stopped while it is counted leaves the last one there.
        stage.Session.CountsDown = true;
        await stage.Session.RecordAgainAsync(new NarrationResult(first, NarrationEnd.Stopped));
        Assert.That((stage.Session.State.Value, stage.Scene.Children.Contains(first)), Is.EqualTo((NarrationState.Counting, false)));
        stage.Session.Stop();
        Assert.That((stage.Session.State.Value, stage.Scene.Children.Contains(first)), Is.EqualTo((NarrationState.Off, true)));

        // So does one that was edited over, which leaves nothing to redo.
        await stage.Session.RecordAgainAsync(new NarrationResult(first, NarrationEnd.Stopped));
        Edit("While it was counted");
        stage.Session.Stop();
        Assert.That(stage.Scene.Children, Does.Contain(first));

        stage.Session.CountsDown = false;
        await stage.Session.RecordAgainAsync(new NarrationResult(first, NarrationEnd.Stopped));
        await stage.WaitAsync(() => stage.Player.IsPlaying.Value);
        await stage.SpeakAsync(from: 4.2);
        Edit("While it was recorded");
        stage.Session.Stop();
        Element second = (await stage.EndAsync()).Element!;
        Assert.That(stage.Scene.Children.Skip(1), Is.EqualTo(new[] { second }));
        Assert.That((second.Start.Value, second.ZIndex.Value), Is.EqualTo((first.Start.Value, first.ZIndex.Value)));
        Assert.That(second.Name.Value, Is.Not.EqualTo(first.Name.Value), "its file is another one");

        stage.Editor.HistoryManager.Undo();
        Assert.That(stage.Scene.Children.Skip(1), Is.EqualTo(new[] { first }));

        void Edit(string name)
            => stage.Editor.HistoryManager.ExecuteInTransaction(() => stage.Scene.Children[0].Name.Value = name, "Rename");

        async Task<NarrationResult> RecordAsync()
        {
            stage.Clock.Seek(MediaTime.FromSeconds(4));
            await stage.Session.OpenAsync();
            stage.Session.Record();
            await stage.WaitAsync(() => stage.Player.IsPlaying.Value);
            await stage.SpeakAsync(from: 4.2);
            stage.Session.Stop();
            return await stage.EndAsync();
        }
    }

    [AvaloniaTest]
    public async Task Its_key_alone_opens_the_bar_begins_the_recording_and_ends_it()
    {
        using Stage stage = await Stage.CreateAsync("narration-key");
        stage.Session.CountsDown = false;
        stage.Session.Advance();
        await stage.WaitAsync(() => stage.Session.State.Value == NarrationState.Ready && stage.Session.Microphone.Value is not null);

        stage.Session.Advance();
        await stage.WaitAsync(() => stage.Player.IsPlaying.Value);
        await stage.SpeakAsync(from: 0.2);
        Assert.That(stage.Session.State.Value, Is.EqualTo(NarrationState.Recording));

        stage.Session.Advance();
        Assert.That((await stage.EndAsync()).Element, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task What_plays_is_stopped_before_the_count_and_before_the_scene_changes()
    {
        using Stage stage = await Stage.CreateAsync("narration-pause");
        await stage.Session.OpenAsync();
        stage.Clock.Seek(MediaTime.FromSeconds(5));
        stage.Player.Pausing = new TaskCompletionSource();
        stage.Session.Record();
        // The level comes with the ticks of the count.
        stage.Microphones.Input!.Say(480);
        await stage.WaitAsync(() => stage.Session.Level.Value > 0);
        Assert.That((stage.Session.State.Value, stage.Player.IsPlaying.Value), Is.EqualTo((NarrationState.Counting, false)));

        stage.Player.Pausing.SetResult();
        await stage.WaitAsync(() => stage.Player.IsPlaying.Value);
        Assert.That(stage.Player.StartedAt, Is.EqualTo(MediaTime.FromSeconds(2)));
        await stage.SpeakAsync(from: 5.1);

        stage.Player.Pausing = new TaskCompletionSource();
        stage.Session.Stop();
        await stage.WaitAsync(() => !stage.Player.IsPlaying.Value);
        Assert.That((stage.Scene.Children.Count, stage.Player.Mutes), Is.EqualTo((1, 1)));
        stage.Player.Pausing.SetResult();
        Assert.That((await stage.EndAsync()).Element, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task A_microphone_that_is_missing_or_forbidden_is_told_of_until_it_is_there()
    {
        using Stage stage = await Stage.CreateAsync("narration-problem");
        stage.Microphones.IsAccessDenied = true;
        await stage.Session.OpenAsync();
        Assert.That(stage.Session.Problem.Value, Is.EqualTo(NarrationProblem.AccessDenied));

        stage.Microphones.Names.Clear();
        stage.Microphones.IsAccessDenied = false;
        await stage.WaitAsync(() => stage.Session.Problem.Value == NarrationProblem.NoMicrophone);
        stage.Session.Record();
        Assert.That(stage.Session.State.Value, Is.EqualTo(NarrationState.Ready), "nothing to record with");

        stage.Microphones.Names.Add("Headset");
        await stage.WaitAsync(() => stage.Session.Problem.Value == NarrationProblem.None);
        Assert.That(stage.Session.Microphone.Value, Is.EqualTo("Headset"));
        stage.Session.Close();
        Assert.That((stage.Session.State.Value, stage.Microphones.Input!.IsClosed), Is.EqualTo((NarrationState.Off, true)));
    }

    [AvaloniaTest]
    public async Task A_pause_ends_the_recording_and_an_unplugged_microphone_keeps_it()
    {
        using Stage stage = await Stage.CreateAsync("narration-ends");
        stage.Session.CountsDown = false;
        await StartAsync();
        await stage.Player.Pause();
        Assert.That((await stage.EndAsync()).End, Is.EqualTo(NarrationEnd.Stopped));

        stage.Clock.Seek(MediaTime.FromSeconds(8));
        await StartAsync();
        stage.Microphones.Input!.IsConnected = false;
        NarrationResult result = await stage.EndAsync();
        Assert.That((result.End, result.Element?.Start.Value), Is.EqualTo((NarrationEnd.Disconnected, (MediaTime?)MediaTime.FromSeconds(8))));

        async Task StartAsync()
        {
            MediaTime start = stage.Clock.CurrentTime.Value;
            await stage.Session.OpenAsync();
            stage.Session.Record();
            await stage.WaitAsync(() => stage.Player.IsPlaying.Value);
            await stage.SpeakAsync(from: start.ToSeconds() + 0.2);
        }
    }

    [AvaloniaTest]
    public async Task A_scene_that_closes_keeps_what_was_said_until_then()
    {
        var microphones = new FakeMicrophones();
        var app = (TestApp)Avalonia.Application.Current!;
        app.Microphones = microphones;
        try
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("narration-close", duration: MediaTime.FromSeconds(1));
            NarrationSession session = editor.GetRequiredService<NarrationSession>();
            session.CountsDown = false;
            // Behind the end of the scene nothing plays, and the recording goes on.
            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1));
            await session.OpenAsync();
            session.Record();
            await HeadlessTestHelpers.WaitUntilAsync(() => session.State.Value == NarrationState.Recording, TestLimits.Hang, "It did not begin.");
            microphones.Input!.Say(48_000);
            await HeadlessTestHelpers.WaitUntilAsync(() => session.Elapsed.Value >= TimeSpan.FromSeconds(0.5), TestLimits.Hang, "Nothing was heard.");

            await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!, saveChanges: true);
            Element element = scene.Children.Single();
            Assert.That((element.Start.Value, File.Exists(element.Uri!.LocalPath)), Is.EqualTo((MediaTime.FromSeconds(1), true)));
        }
        finally
        {
            app.Microphones = null;
        }
    }

    [AvaloniaTest]
    public async Task A_scene_that_closes_while_the_system_asks_for_the_microphone_leaves_it_closed()
    {
        using Stage stage = await Stage.CreateAsync("narration-asked");
        stage.Microphones.Asking = new TaskCompletionSource();
        Task opening = stage.Session.OpenAsync();
        stage.Session.Dispose();
        stage.Microphones.Asking.SetResult();
        await opening;
        Assert.That(stage.Microphones.Input, Is.Null);
    }

    private sealed class Stage : IDisposable
    {
        private TaskCompletionSource<NarrationResult> _ended = new();

        private Stage(EditViewModel editor)
        {
            Editor = editor;
            Session = new NarrationSession(new Services(editor, Player), editor.Scene, Microphones);
            Player.Playhead = () => Clock.CurrentTime.Value;
            Session.Ended += result => _ended.TrySetResult(result);
        }

        public EditViewModel Editor { get; }

        public Scene Scene => Editor.Scene;

        public IEditorClock Clock => Editor.GetRequiredService<IEditorClock>();

        public FakePlayer Player { get; } = new();

        public FakeMicrophones Microphones { get; } = new();

        public NarrationSession Session { get; }

        public static async Task<Stage> CreateAsync(string name)
        {
            (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync(name, duration: MediaTime.FromSeconds(10));
            await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, MediaTime.FromSeconds(10));
            return new Stage(editor);
        }

        public Task WaitAsync(Func<bool> isSo) => HeadlessTestHelpers.WaitUntilAsync(isSo, TestLimits.Hang, "It did not come to that.");

        // The playback goes on from there, and so does the voice, for more than a second.
        public async Task SpeakAsync(double from)
        {
            for (double time = from; Session.State.Value == NarrationState.Counting; time += 0.001)
            {
                Player.Time = MediaTime.FromSeconds(time);
                Microphones.Input!.Say(480);
                await Task.Delay(5);
                HeadlessTestHelpers.Settle();
            }

            while (Session.Elapsed.Value < TimeSpan.FromSeconds(1.1))
            {
                Microphones.Input!.Say(4800);
                await Task.Delay(5);
                HeadlessTestHelpers.Settle();
            }
        }

        public async Task<NarrationResult> EndAsync()
        {
            await WaitAsync(() => _ended.Task.IsCompleted);
            NarrationResult result = await _ended.Task;
            _ended = new TaskCompletionSource<NarrationResult>();
            return result;
        }

        public void Dispose() => Session.Dispose();
    }

    private sealed class Services(EditViewModel editor, IPreviewPlayer player) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(IPreviewPlayer) ? player : editor.GetService(type);
    }

    internal sealed class FakePlayer : IPreviewPlayer
    {
        private TaskCompletionSource<bool>? _played;
        private readonly ReactivePropertySlim<bool> _isPlaying = new();

        public IReadOnlyReactiveProperty<Ref<Bitmap>?> PreviewImage { get; } = new ReactivePropertySlim<Ref<Bitmap>?>();

        public IObservable<Unit> AfterRendered { get; } = System.Reactive.Linq.Observable.Never<Unit>();

        public IReadOnlyReactiveProperty<bool> IsPlaying => _isPlaying;

        // As the test sets it, or where it started.
        public MediaTime? Time { get; set; }

        public MediaTime StartedAt { get; private set; }

        public int Mutes { get; private set; }

        public Func<MediaTime> Playhead { get; set; } = () => MediaTime.Zero;

        MediaTime? IPreviewPlayer.GetPlaybackTime() => _isPlaying.Value ? Time ?? MediaTime.Zero : null;

        Task<bool> IPreviewPlayer.PlayUntilAsync(MediaTime end)
        {
            Time = null;
            StartedAt = Playhead();
            _isPlaying.Value = true;
            _played = new TaskCompletionSource<bool>();
            return _played.Task;
        }

        // What a pause waits for, or null when nothing is still busy with the scene.
        public TaskCompletionSource? Pausing { get; set; }

        public void End() => Finish(true);

        public Task Pause()
        {
            Finish(false);
            return Pausing?.Task ?? Task.CompletedTask;
        }

        private void Finish(bool isPlayed)
        {
            _isPlaying.Value = false;
            _played?.TrySetResult(isPlayed);
        }

        IDisposable IPreviewPlayer.Mute()
        {
            Mutes++;
            return System.Reactive.Disposables.Disposable.Create(() => Mutes--);
        }
    }

    internal sealed class FakeMicrophones : IMicrophones
    {
        public List<string> Names { get; } = ["Desk", "Camera"];

        public bool IsAccessDenied { get; set; }

        public FakeInput? Input { get; private set; }

        public IReadOnlyList<string> GetNames() => [.. Names];

        // The question of the system, or null when it has been answered before.
        public TaskCompletionSource? Asking { get; set; }

        public async Task<bool> RequestAccessAsync()
        {
            if (Asking is { } asking) await asking.Task;
            return !IsAccessDenied;
        }

        public void OpenAccessSettings()
        {
        }

        public IMicrophoneInput Open(string? name) => Input = new FakeInput();
    }

    internal sealed class FakeInput : IMicrophoneInput
    {
        private int _waiting;

        public int SampleRate => 48_000;

        public bool IsConnected { get; set; } = true;

        public bool IsClosed { get; private set; }

        public void Say(int samples) => Interlocked.Add(ref _waiting, samples);

        public int Read(Span<float> samples)
        {
            int count = Math.Min(Interlocked.Exchange(ref _waiting, 0), samples.Length);
            samples[..count].Fill(0.25f);
            return count;
        }

        public void Dispose() => IsClosed = true;
    }
}
