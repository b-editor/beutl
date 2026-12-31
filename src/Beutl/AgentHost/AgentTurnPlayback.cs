using System.Collections.Immutable;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.AgentHost;

// Plays what a turn changed in the preview of an editor, from copies of the scene as the turn found it and as it left it. The
// scene can be edited meanwhile, by another turn too. What the user edits or plays ends it, and so does a seek
// out of the current change. Within it, one can go from frame to frame.
internal sealed class AgentTurnPlayback(EditViewModel editor, Func<Guid, AgentTurnScene?> findScene) : IAgentTurnPlayback, IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentTurnPlayback>();
    // A step back within this much of the start goes to the change before.
    private static readonly MediaTime s_restartAfter = MediaTime.FromSeconds(1);

    private readonly ReactivePropertySlim<AgentTurnPlaybackState?> _state = new();
    private readonly CompositeDisposable _subscriptions = [];
    private Task<Scene>? _sceneBefore, _sceneAfter;
    private SceneCopyPreview? _before, _after;
    private ImmutableDictionary<Guid, Point[]> _removed = ImmutableDictionary<Guid, Point[]>.Empty;
    private MediaTime _home;
    private float _homeOffset;
    // Counts what is asked for. What was asked for before does not go on.
    private int _request;
    private bool _isSeeking;

    public IReadOnlyReactiveProperty<AgentTurnPlaybackState?> State => _state;

    private IEditorClock Clock => editor.GetRequiredService<IEditorClock>();

    private IReactiveProperty<TimelineOptions> TimelineOptions => editor.GetRequiredService<ITimelineOptionsProvider>().Options;

    public void Start(Guid turnId, SceneChanges recorded)
    {
        AgentTurnScene? kept = findScene(turnId);
        ImmutableArray<AgentTurnChange> changes = AgentTurnChange.Create(kept?.Changes ?? recorded, editor.Scene);
        if (changes.IsEmpty) return;

        if (_state.Value is null)
        {
            _home = Clock.CurrentTime.Value;
            _homeOffset = TimelineOptions.Value.Offset.X;
        }

        ReleaseCopies();
        _subscriptions.Clear();
        if (kept is not null)
        {
            _sceneAfter = Task.Run(kept.CopyAfter);
            // At hand once the user wants to see it.
            _sceneBefore = Task.Run(kept.CopyBefore);
        }
        else
        {
            var capture = SceneSnapshot.Capture(editor.Scene);
            _sceneAfter = Task.Run(() => SceneSnapshot.Materialize(capture));
        }

        editor.Player.BeginReview(new(TogglePause, () => Stop(goBack: false), () => Stop(goBack: true)));
        _state.Value = new AgentTurnPlaybackState(turnId, changes, 0, ShowsBefore: false, HasBefore: kept is not null, AgentTurnPlaybackStatus.Playing);
        Watch();
        _ = PlayAsync(0);
    }

    // Goes on from the playhead, or from the first change once all of them were played.
    public void TogglePause()
    {
        if (_state.Value is not { } state) return;

        switch (state.Status)
        {
            case AgentTurnPlaybackStatus.Playing:
                _request++;
                _state.Value = state with { Status = AgentTurnPlaybackStatus.Paused };
                _ = editor.Player.StopPlaybackAsync();
                break;
            case AgentTurnPlaybackStatus.Paused:
                _ = PlayAsync(state.Index, Clock.CurrentTime.Value);
                break;
            default:
                _ = PlayAsync(0);
                break;
        }
    }

    public void GoTo(int index)
    {
        if (_state.Value is { } state) _ = PlayAsync(Math.Clamp(index, 0, state.Changes.Length - 1));
    }

    public void GoToNext() => GoTo((_state.Value?.Index ?? 0) + 1);

    // The start of the change that plays, or the one before it.
    public void GoToPrevious()
    {
        if (_state.Value is not { } state) return;

        bool restarts = Clock.CurrentTime.Value - state.Current.GetRange(state.ShowsBefore).Start > s_restartAfter;
        GoTo(restarts ? state.Index : state.Index - 1);
    }

    // The same change from its start, or the same moment of it while it stands still.
    public void ShowVersion(bool before)
    {
        if (_state.Value is not { } state || state.ShowsBefore == before || (before && !state.HasBefore)) return;

        _state.Value = state with { ShowsBefore = before };
        if (state.Status == AgentTurnPlaybackStatus.Playing)
        {
            _ = PlayAsync(state.Index);
            return;
        }

        TimeRange from = state.Current.GetRange(state.ShowsBefore), to = state.Current.GetRange(before);
        _ = ShowAsync(to.Start + (Clock.CurrentTime.Value - from.Start), ++_request);
    }

    public void Stop(bool goBack)
    {
        if (_state.Value is not { } state) return;

        int request = ++_request;
        _subscriptions.Clear();
        _state.Value = null;
        editor.Player.EndReview();
        if (editor.Player.IsPlaybackActive)
            _ = EndAsync();
        else
            End();

        async Task EndAsync()
        {
            await editor.Player.StopPlaybackAsync();
            // Another turn has taken over, with copies of its own.
            if (request == _request) End();
        }

        void End()
        {
            editor.Player.ShowSceneCopy(null);
            ReleaseCopies();
            if (!goBack) return;

            Clock.Seek(_home);
            // Where the playhead is again, unless it is in sight anyway.
            double playhead = _home.ToSeconds() * PixelsPerSecond(), width = editor.FindToolTab<TimelineTabViewModel>()?.ViewportWidth.Value ?? 0;
            TimelineOptions options = TimelineOptions.Value;
            if (playhead < options.Offset.X || playhead > options.Offset.X + width)
                TimelineOptions.Value = options with { Offset = options.Offset with { X = _homeOffset } };
        }
    }

    private double PixelsPerSecond() => Editor.Components.Helpers.FrameNumberHelper.TimeToPixel(MediaTime.FromSeconds(1), TimelineOptions.Value.Scale);

    // Where the elements of the current change are in the frame of this time, as far as the frame has them. One that the turn
    // removed is told where it was.
    public IReadOnlyList<(AgentTurnChangePart Part, Point[] Corners)> FindParts(MediaTime time)
    {
        if (_state.Value is not { } state || (state.ShowsBefore ? _before : _after) is not { } copy) return [];

        var corners = copy.FindCorners((int)time.ToFrame(editor.Player.GetFrameRate(), MidpointRounding.AwayFromZero));
        var parts = new List<(AgentTurnChangePart, Point[])>();
        foreach (AgentTurnChangePart part in state.Current.Parts)
        {
            if (!part.GetRange(state.ShowsBefore).Contains(time)) continue;

            var known = part.Status == ElementChangeStatus.Removed && !state.ShowsBefore ? _removed : corners;
            if (known?.GetValueOrDefault(part.ElementId) is { } box) parts.Add((part, box));
        }

        return parts;
    }

    // Whether all that the change is about is only heard.
    public bool IsSoundOnly(AgentTurnChange change)
        => change.Parts.Length > 0 && change.Parts.All(part => FindElement(part.ElementId) is { } element
            && element.Objects.OfType<Sound>().Any() && !element.Objects.OfType<Drawable>().Any());

    private Element? FindElement(Guid id)
        => new[] { _after?.Scene, _before?.Scene, editor.Scene }.OfType<Scene>().SelectMany(scene => scene.Children).FirstOrDefault(element => element.Id.Value == id);

    public void Dispose()
    {
        _request++;
        _subscriptions.Dispose();
        _state.Value = null;
        ReleaseCopies();
        _state.Dispose();
    }

    private void Watch()
    {
        Clock.CurrentTime.Skip(1).Subscribe(time =>
        {
            // While it plays, the frames bring the playhead along.
            if (!_isSeeking && _state.Value is { Status: not AgentTurnPlaybackStatus.Playing } state
                && !state.Current.GetRange(state.ShowsBefore).Contains(time))
            {
                Stop(goBack: false);
            }
        }).DisposeWith(_subscriptions);

        HistoryManager history = editor.HistoryManager;
        (long Commit, int Redo) last = Read();
        history.StateChanged.Subscribe(_ =>
        {
            (long Commit, int Redo) now = Read();
            if (now == last) return;

            // What is new has its author, and what is undone or redone is the work of who does that.
            HistoryOrigin author = now.Commit > last.Commit && now.Redo <= last.Redo
                ? history.PeekUndo()!.Origin : HistoryOriginScope.CurrentOrUser;
            last = now;
            if (author.Kind == HistoryOriginKind.User) Stop(goBack: false);
        }).DisposeWith(_subscriptions);

        (long, int) Read() => (history.PeekUndo()?.CommitSequence ?? 0, history.RedoCount);
    }

    private async Task PlayAsync(int index, MediaTime? from = null)
    {
        try
        {
            while (_state.Value is { } state)
            {
                int request = ++_request;
                _state.Value = state = state with { Index = index, Status = AgentTurnPlaybackStatus.Playing };
                TimeRange[] parts = [.. state.Changes.Skip(index).Select(change => change.GetRange(state.ShowsBefore))];
                if (!await ShowAsync(from is { } time && parts[0].Contains(time) ? time : parts[0].Start, request)) return;

                int first = index;
                bool isPlayed = await editor.Player.PlayPartsAsync(parts, shown =>
                {
                    if (request == _request && _state.Value is { } current && current.Index != first + shown)
                        _state.Value = current with { Index = first + shown };
                });
                if (request != _request || _state.Value is not { } played) return;

                // Without a device for the sound, a run ends with its first part.
                if (isPlayed && played.Index < played.Changes.Length - 1)
                {
                    (index, from) = (played.Index + 1, null);
                    continue;
                }

                _state.Value = played with { Status = isPlayed ? AgentTurnPlaybackStatus.Ended : AgentTurnPlaybackStatus.Paused };
                return;
            }
        }
        catch (Exception ex) when (!Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogError(ex, "Could not play what an agent turn changed.");
            Stop(goBack: true);
        }
    }

    // Puts the version that is asked for on the preview, at this time. False once something else was asked for.
    private async Task<bool> ShowAsync(MediaTime time, int request)
    {
        if (_state.Value is not { } state) return false;

        if (editor.Player.IsPlaybackActive)
        {
            await editor.Player.StopPlaybackAsync();
            if (request != _request) return false;
        }

        if (await GetCopyAsync(state.ShowsBefore, state, request) is not { } copy) return false;

        editor.Player.ShowSceneCopy(copy);
        _isSeeking = true;
        try
        {
            Clock.Seek(time);
        }
        finally
        {
            _isSeeking = false;
        }

        return true;
    }

    private async Task<SceneCopyPreview?> GetCopyAsync(bool before, AgentTurnPlaybackState state, int request)
    {
        if ((before ? _before : _after) is { } made) return made;
        if ((before ? _sceneBefore : _sceneAfter) is not { } loading) return null;

        Scene scene = await loading;
        // Another request can have made it while this one waited, and the turn can be another one.
        if ((before ? _sceneBefore : _sceneAfter) != loading) return null;

        SceneCopyPreview copy = (before ? _before : _after)
            ?? new SceneCopyPreview(editor, scene, state.Changes.SelectMany(change => change.Parts).Select(part => part.ElementId).ToHashSet());
        if (before)
            _before = copy;
        else if (_after is null)
        {
            _after = copy;
            _ = FindRemovedAsync(state);
        }

        return request == _request ? copy : null;
    }

    // Where the elements were that the turn removed, in the middle of what is played of them.
    private async Task FindRemovedAsync(AgentTurnPlaybackState state)
    {
        AgentTurnChangePart[] removed = [.. state.Changes.SelectMany(change => change.Parts).Where(part => part.Status == ElementChangeStatus.Removed)];
        if (removed.Length == 0 || _sceneBefore is not { } loading) return;

        try
        {
            Scene scene = await loading;
            if (_sceneBefore != loading) return;

            SceneCopyPreview copy = _before ??= new SceneCopyPreview(
                editor, scene, state.Changes.SelectMany(change => change.Parts).Select(part => part.ElementId).ToHashSet());
            Rational rate = editor.Player.GetFrameRate();
            var found = await RenderThread.Dispatcher.InvokeAsync(() =>
            {
                var corners = ImmutableDictionary.CreateBuilder<Guid, Point[]>();
                foreach (AgentTurnChangePart part in removed)
                {
                    if (copy.Renderer.IsDisposed) break;

                    MediaTime time = (part.Before.Start + new MediaTime(Math.Min(part.Before.Duration.Flicks, MediaTime.FromSeconds(2).Flicks) / 2))
                        .RoundToFrame(rate, MidpointRounding.ToNegativeInfinity);
                    copy.Renderer.UpdateFrame(copy.Renderer.Compositor.EvaluateGraphics(time));
                    if (copy.MeasureNow(part.ElementId) is { } box) corners[part.ElementId] = box;
                }

                return corners.ToImmutable();
            }, Threading.DispatchPriority.Low);
            if (_sceneBefore == loading) _removed = found;
        }
        catch (Exception ex) when (!Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not find where the elements were that an agent turn removed.");
        }
    }

    private void ReleaseCopies()
    {
        _sceneBefore = _sceneAfter = null;
        _removed = ImmutableDictionary<Guid, Point[]>.Empty;
        SceneCopyPreview?[] copies = [_before, _after];
        _before = _after = null;
        foreach (SceneCopyPreview? copy in copies)
        {
            // The preview lets go of it first.
            if (copy is not null && editor.Player?.SceneCopy == copy) editor.Player.ShowSceneCopy(null);
            copy?.Dispose();
        }
    }
}
