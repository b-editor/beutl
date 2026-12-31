using System.Diagnostics;
using Avalonia.Threading;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Narration;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.Narration;

internal enum NarrationState
{
    Off,
    // The microphone is heard, and nothing is kept of it.
    Ready,
    // The scene plays up to where the recording begins.
    Counting,
    Recording,
}

internal enum NarrationProblem
{
    None,
    // Only the settings of the system give access.
    AccessDenied,
    NoMicrophone,
}

// What the timeline shows of a recording that goes on: where it began, on which layer, and how loud it was in each hundredth of a second.
internal sealed record NarrationTrack(MediaTime Start, int Layer, string Name, List<float> Peaks);

// What came of a recording. Element is null when there is nothing in it.
internal sealed record NarrationResult(Element? Element, NarrationEnd End, bool IsClipped = false);

// Records a voice over the scene: listens to the microphone, plays the scene muted from a little before the playhead, and puts what is
// said into the timeline, where it was said. An editor has one of these. Used on the UI thread.
internal sealed class NarrationSession : IDisposable
{
    // Of the editor, for the key and the menus.
    public const string CommandId = "editor.recordNarration";
    public const int CountSeconds = 3;
    private const string MicrophoneKey = "Narration.Microphone";
    private const string SkipsCountKey = "Narration.SkipsCount";
    private const string PlaysOthersKey = "Narration.PlaysOthers";
    private static readonly TimeSpan s_tick = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan s_microphoneInterval = TimeSpan.FromSeconds(1);
    // For that long without any sound, something is wrong with the microphone.
    private static readonly TimeSpan s_silence = TimeSpan.FromSeconds(3);
    // Less than this is a press too many, and no recording.
    private static readonly TimeSpan s_shortest = TimeSpan.FromMilliseconds(300);
    // While it is not known how long a recording becomes.
    private static readonly MediaTime s_longest = MediaTime.FromSeconds(1_000_000);
    // How many times it is asked where the playback is, as one answer can be some milliseconds off.
    private const int LeastEstimates = 5;
    // A scene closes even when the recording does not come to its end.
    private static readonly TimeSpan s_stopLimit = TimeSpan.FromSeconds(5);

    private readonly ILogger _logger = Log.CreateLogger<NarrationSession>();
    private readonly IServiceProvider _services;
    private readonly Scene _scene;
    private readonly IMicrophones _microphones;
    private readonly DispatcherTimer _timer;
    private readonly List<long> _estimates = [];
    private NarrationRecorder? _recorder;
    private IDisposable? _mute;
    // Keeps the project from closing by itself.
    private IDisposable? _activity;
    private Task<bool>? _playing;
    // When the count began, which is once nothing plays any more, and for how long nothing plays yet, as the scene begins later than the count.
    private long? _countStart;
    private TimeSpan _wait;
    private MediaTime _playedFrom;
    private MediaTime _start;
    private bool _hasBegun;
    private bool _isEnding;
    private TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // The recording that gives way to the new one, and the step of the history that brings it back.
    private Element? _replaced;
    private long _replacedStep;
    private long _lastLook;
    private int _opening;
    private bool _isDisposed;

    public NarrationSession(IServiceProvider services, Scene scene, IMicrophones microphones)
    {
        _services = services;
        _scene = scene;
        _microphones = microphones;
        _timer = new DispatcherTimer(s_tick, DispatcherPriority.Input, (_, _) => OnTick());
        _timer.Stop();
    }

    public ReactivePropertySlim<NarrationState> State { get; } = new();

    public ReactivePropertySlim<NarrationProblem> Problem { get; } = new();

    public ReactivePropertySlim<IReadOnlyList<string>> Microphones { get; } = new([]);

    // The one that is heard, or null for none.
    public ReactivePropertySlim<string?> Microphone { get; } = new();

    // From 0 to 1, above which the sound is cut off.
    public ReactivePropertySlim<double> Level { get; } = new();

    // The seconds that are left before the recording begins, and 0 when none are counted.
    public ReactivePropertySlim<int> Count { get; } = new();

    public ReactivePropertySlim<TimeSpan> Elapsed { get; } = new();

    // Nothing at all comes from the microphone.
    public ReactivePropertySlim<bool> IsSilent { get; } = new();

    public ReactivePropertySlim<NarrationTrack?> Track { get; } = new();

    // Published with every tick in which the track has grown.
    public event Action? TrackGrown;

    // A recording has ended, after its element is in the scene.
    public event Action<NarrationResult>? Ended;

    // Plays the seconds before the recording while they are counted.
    public bool CountsDown
    {
        get => !Preferences.Default.Get(SkipsCountKey, false);
        set => Preferences.Default.Set(SkipsCountKey, !value);
    }

    // The microphone would hear the other sounds from the speakers.
    public bool MutesOthers
    {
        get => !Preferences.Default.Get(PlaysOthersKey, false);
        set => Preferences.Default.Set(PlaysOthersKey, !value);
    }

    private IPreviewPlayer Player => _services.GetRequiredService<IPreviewPlayer>();

    private IEditorClock Clock => _services.GetRequiredService<IEditorClock>();

    private HistoryManager History => _services.GetRequiredService<HistoryManager>();

    private bool IsBusy => State.Value is NarrationState.Counting or NarrationState.Recording;

    // What its key does, so that a recording needs no other one: opens the bar, begins the recording, and ends it.
    public void Advance()
    {
        if (State.Value == NarrationState.Off) _ = OpenAsync();
        else if (IsBusy) Stop();
        else Record();
    }

    // Listens to the microphone, so that the user sees that it is the right one and hears them.
    public async Task OpenAsync()
    {
        if (_isDisposed || State.Value != NarrationState.Off) return;

        int opening = ++_opening;
        State.Value = NarrationState.Ready;
        Look();
        bool isAllowed = await RequestAccessAsync();
        // It can have been closed while the system asked the user, and the scene too.
        if (_isDisposed || opening != _opening || State.Value != NarrationState.Ready) return;

        if (!isAllowed) Problem.Value = NarrationProblem.AccessDenied;
        else Listen();
        _timer.Start();
    }

    private async Task<bool> RequestAccessAsync()
    {
        try
        {
            return await _microphones.RequestAccessAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The access to the microphone could not be asked for.");
            return true;
        }
    }

    public void Close()
    {
        if (IsBusy) return;

        _opening++;
        _timer.Stop();
        StopListening();
        Problem.Value = NarrationProblem.None;
        State.Value = NarrationState.Off;
    }

    public void SelectMicrophone(string name)
    {
        if (State.Value != NarrationState.Ready) return;

        Preferences.Default.Set(MicrophoneKey, name);
        Listen();
    }

    public void OpenAccessSettings()
    {
        try
        {
            _microphones.OpenAccessSettings();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The settings of the system could not be opened.");
        }
    }

    private void Look()
    {
        _lastLook = Stopwatch.GetTimestamp();
        IReadOnlyList<string> names = _microphones.GetNames();
        if (!names.SequenceEqual(Microphones.Value)) Microphones.Value = names;
    }

    // Opens the microphone that was used last, or that of the system.
    private void Listen()
    {
        StopListening();
        string last = Preferences.Default.Get(MicrophoneKey, "");
        string? name = Microphones.Value.Contains(last) ? last : Microphones.Value.FirstOrDefault();
        if (name is null || _microphones.Open(name) is not { } input)
        {
            Problem.Value = _microphones.IsAccessDenied ? NarrationProblem.AccessDenied : NarrationProblem.NoMicrophone;
            return;
        }

        Problem.Value = NarrationProblem.None;
        Microphone.Value = name;
        _recorder = new NarrationRecorder(input);
    }

    private void StopListening()
    {
        _recorder?.Dispose();
        _recorder = null;
        Microphone.Value = null;
        Level.Value = 0;
        IsSilent.Value = false;
    }

    public void Record()
    {
        if (State.Value == NarrationState.Ready && _recorder is not null) Record(Clock.CurrentTime.Value.RoundToFrame(_scene.GetFrameRate(), MidpointRounding.AwayFromZero));
    }

    // Records once more from where the last recording began, which gives way to the new one.
    public async Task RecordAgainAsync(NarrationResult last)
    {
        if (State.Value != NarrationState.Off || last.Element is not { } element) return;

        MediaTime start = element.Start.Value;
        await OpenAsync();
        if (State.Value != NarrationState.Ready || _recorder is null) return;

        // It is there again when the new one is put in, so that a step back brings it back.
        if (_scene.Children.Contains(element) && History.Undo() && !_scene.Children.Contains(element))
            (_replaced, _replacedStep) = (element, History.PeekRedo()!.Id);
        Record(start);
    }

    private async void Record(MediaTime start)
    {
        NarrationRecorder? recorder = _recorder;
        _start = start;
        _hasBegun = false;
        _countStart = null;
        _playing = null;
        _estimates.Clear();
        Elapsed.Value = TimeSpan.Zero;
        TimeSpan count = CountsDown ? TimeSpan.FromSeconds(CountSeconds) : TimeSpan.Zero;
        Count.Value = (int)count.TotalSeconds;
        State.Value = NarrationState.Counting;
        _over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activity = _services.GetService<IEditorContext>() is { } editor ? IToolActivityHost.Begin(editor) : null;
        IPreviewPlayer player = Player;
        await player.Pause();
        if (_isDisposed || _isEnding || _recorder != recorder || State.Value != NarrationState.Counting) return;

        if (MutesOthers) _mute = player.Mute();
        MediaTime from = start - MediaTime.FromTimeSpan(count);
        _playedFrom = from > _scene.Start.Value ? from : start < _scene.Start.Value ? start : _scene.Start.Value;
        _wait = count - (start - _playedFrom).ToTimeSpan();
        _countStart = Stopwatch.GetTimestamp();
        Clock.Seek(_playedFrom);
        OnTick();
    }

    // Ends the recording. Before it has begun, nothing is left of it.
    public void Stop()
    {
        if (State.Value == NarrationState.Counting) Cancel();
        else if (State.Value == NarrationState.Recording) _recorder!.Stop();
    }

    // The same, and what came of it is in the scene afterwards, as before the scene is saved for the last time.
    public async Task StopAsync()
    {
        if (!IsBusy) return;

        Stop();
        await Task.WhenAny(_over.Task, Task.Delay(s_stopLimit));
    }

    private async void Cancel()
    {
        if (_isEnding) return;

        _isEnding = true;
        _recorder?.Stop();
        await EndPlaybackAsync();
        if (_isDisposed) return;

        PutBackReplaced();
        End(null);
    }

    // The scene can be changed afterwards.
    private async Task EndPlaybackAsync()
    {
        _timer.Stop();
        try
        {
            await Player.Pause();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The playback could not be stopped.");
        }

        _mute?.Dispose();
        _mute = null;
        if (!_isDisposed) Clock.Seek(_start);
    }

    private void PutBackReplaced()
    {
        if (_replaced is not { } element) return;

        _replaced = null;
        // An edit that was made meanwhile has taken the step away.
        if (History.PeekRedo()?.Id == _replacedStep) History.Redo();
        else if (!_scene.Children.Contains(element)) History.ExecuteInTransaction(() => Add(element), CommandNames.RecordNarration);
    }

    private void Add(Element element) => _scene.AddChild(
        element, ElementOverlapHandling.Allow, autoAdjustDuration: _services.GetRequiredService<GlobalConfiguration>().EditorConfig.AutoAdjustSceneDuration.Value);

    private void End(NarrationResult? result)
    {
        _isEnding = false;
        _activity?.Dispose();
        _activity = null;
        Count.Value = 0;
        Track.Value = null;
        _timer.Stop();
        StopListening();
        State.Value = NarrationState.Off;
        _over.TrySetResult();
        if (result is not null) Ended?.Invoke(result);
    }

    private void OnTick()
    {
        if (_isDisposed) return;

        try
        {
            switch (State.Value)
            {
                case NarrationState.Ready:
                    TickReady();
                    break;
                case NarrationState.Counting:
                    TickCounting();
                    break;
                case NarrationState.Recording:
                    TickRecording();
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The narration failed.");
            if (IsBusy) Cancel();
        }
    }

    // A microphone that is plugged in or out while the bar is open changes what it shows.
    private void TickReady()
    {
        ShowLevel();
        if (Stopwatch.GetElapsedTime(_lastLook) < s_microphoneInterval) return;

        Look();
        if (Problem.Value == NarrationProblem.AccessDenied)
        {
            if (!_microphones.IsAccessDenied) Listen();
        }
        else if (_recorder is null || _recorder.Ended.IsCompleted)
        {
            Listen();
        }
    }

    private void ShowLevel()
    {
        if (_recorder is null) return;

        Level.Value = _recorder.Level;
        IsSilent.Value = _recorder.SilentFor > s_silence;
    }

    private void TickCounting()
    {
        ShowLevel();
        if (_recorder!.Ended.IsCompleted)
        {
            Cancel();
            return;
        }

        if (_countStart is not { } began) return;

        TimeSpan elapsed = Stopwatch.GetElapsedTime(began);
        if (_playing is null)
        {
            Count.Value = (int)Math.Ceiling(Math.Max(0, (_wait + (_start - _playedFrom).ToTimeSpan() - elapsed).TotalSeconds));
            if (elapsed < _wait) return;

            _playing = Player.PlayUntilAsync(_scene.Start.Value + _scene.Duration.Value);
        }

        // Somebody has paused it, which stops the count too. Behind the end of the scene there is nothing to play.
        bool isOver = _playing.IsCompleted;
        if (isOver && _start < _scene.Start.Value + _scene.Duration.Value && !_playing.Result)
        {
            Cancel();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (isOver)
        {
            if (elapsed >= _wait + (_start - _playedFrom).ToTimeSpan()) Begin(now);
            return;
        }

        // While the playback starts, it stays where it is.
        if (Player.GetPlaybackTime() is not { } time || time <= _playedFrom) return;

        TimeSpan rest = (_start - time).ToTimeSpan();
        _estimates.Add(now + (long)(rest.TotalSeconds * Stopwatch.Frequency));
        Count.Value = (int)Math.Ceiling(Math.Max(0, rest.TotalSeconds));
        if (rest > TimeSpan.Zero || _estimates.Count < LeastEstimates) return;

        // The later answers count, as the first ones can come from before the sound runs evenly.
        long[] last = [.. _estimates.TakeLast(15).Order()];
        Begin(last[last.Length / 2]);
    }

    // The sound that was heard at the moment, a timestamp of the stopwatch, is the first of the recording.
    private void Begin(long moment)
    {
        int number = FindNumber();
        string name = string.Format(CultureInfo.CurrentCulture, Strings.Narration_Name, number);
        _recorder!.Begin(FindFile(name), moment);
        _hasBegun = true;
        Count.Value = 0;
        Track.Value = new NarrationTrack(_start, FindLayer(s_longest), name, []);
        State.Value = NarrationState.Recording;
        _ = FinishAsync(_recorder, name);
    }

    private void TickRecording()
    {
        ShowLevel();
        Elapsed.Value = _recorder!.Written;
        if (Track.Value is { } track && _recorder.GetPeaks(track.Peaks.Count) is { Length: > 0 } peaks)
        {
            track.Peaks.AddRange(peaks);
            TrackGrown?.Invoke();
        }

        if (_playing is not { IsCompleted: true }) return;

        // The recording goes on behind the end of the scene. A pause before it, or playing once more after it, is the user's.
        if (!_playing.Result && _start < _scene.Start.Value + _scene.Duration.Value || Player.IsPlaying.Value) Stop();
    }

    private async Task FinishAsync(NarrationRecorder recorder, string name)
    {
        NarrationTake take = await recorder.Ended;
        if (_isDisposed || _isEnding || !_hasBegun || _recorder != recorder) return;

        _hasBegun = false;
        _isEnding = true;
        await EndPlaybackAsync();
        if (_isDisposed) return;

        Element? replaced = _replaced;
        PutBackReplaced();
        Element? element = null;
        try
        {
            if (take.Length >= s_shortest) element = Insert(take, name, replaced);
            // Without a length it has made no file.
            else if (take.Length is not null) File.Delete(take.File);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The recording could not be put into the timeline. File: {File}", take.File);
        }

        End(element is null && take.End == NarrationEnd.Stopped ? null : new NarrationResult(element, take.End, take.IsClipped));
    }

    private Element Insert(NarrationTake take, string name, Element? replaced)
    {
        Rational rate = _scene.GetFrameRate();
        MediaTime length = MediaTime.FromTimeSpan(take.Length!.Value).RoundToFrame(rate, MidpointRounding.ToPositiveInfinity);
        SoundSource source = SoundSource.Open(take.File);
        Element element = null!;
        History.ExecuteInTransaction(() =>
        {
            int? layer = replaced?.ZIndex.Value;
            if (replaced is not null) _scene.RemoveChild(replaced);
            element = ElementDescriptionMaterializer.CreateElement(
                new SourceSound { Source = { Value = source } }, name, _start, length, layer is { } same && FindLayer(length, same) == same ? same : FindLayer(length), position: null);
            element.Uri = ElementFileNaming.GetUri(_scene.Uri!, element.Id.Value);
            Add(element);
        }, CommandNames.RecordNarration);
        return element;
    }

    // The first layer that has nothing from there on, so that no other element has to move.
    private int FindLayer(MediaTime length, int first = 0)
        => SceneCollectionService.FindFreeRow(_scene, first, int.MaxValue, new TimeRange(_start, length), CompositionTarget.Audio, [])!.Value;

    private string Folder
    {
        get
        {
            Uri file = _scene.FindHierarchicalParent<Project>()?.Uri ?? _scene.Uri!;
            return Path.Combine(Path.GetDirectoryName(file.LocalPath)!, "resources", "materials");
        }
    }

    // Numbered after those that are there, in the scene or as files that an earlier recording left.
    private int FindNumber()
    {
        HashSet<string> names = [.. _scene.Children.Select(element => element.Name.Value)];
        for (int number = 1; ; number++)
        {
            string name = string.Format(CultureInfo.CurrentCulture, Strings.Narration_Name, number);
            if (!names.Contains(name) && !File.Exists(FindFile(name))) return number;
        }
    }

    private string FindFile(string name) => Path.Combine(Folder, name + ".wav");

    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        _timer.Stop();
        _recorder?.Dispose();
        _mute?.Dispose();
        _activity?.Dispose();
        foreach (IDisposable property in (IDisposable[])[State, Problem, Microphones, Microphone, Level, Count, Elapsed, IsSilent, Track]) property.Dispose();
    }
}
