using Beutl.Audio;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using FoundPoint = Beutl.Editor.Services.EditPoint;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// What a key did to the chosen edit point, for the readout beside it: how far it is from where it was chosen.
internal readonly record struct EditPointMove(EditPoint Point, MediaTime Change, string Details, bool IsStopped);

public sealed partial class TimelineTabViewModel
{
    private static readonly MediaTime s_playedBesideEditPoint = MediaTime.FromSeconds(1.5);

    private readonly Dictionary<Element, ElementEdgeMark> _edgeMarks = [];
    private MediaTime _editPointOrigin;
    private bool _isEditPointStopped;
    private bool _choosingEditPoint;
    private MediaTime? _playedAroundFrom;
    private int _playsAround;

    // The keys that nudge elements move it instead while there is one. No element is selected meanwhile.
    internal ReactivePropertySlim<EditPoint?> EditPoint { get; } = new();

    // What a click at the pointer would choose.
    internal ReactivePropertySlim<EditPoint?> HoveredEditPoint { get; } = new();

    internal event Action<EditPointMove>? EditPointMoved;

    private void TrackEditPoint()
    {
        EditPoint.Skip(1).Subscribe(_ =>
            {
                _isEditPointStopped = false;
                UpdateEdgeMarks();
                RaiseCanExecuteChanged();
            })
            .AddTo(_disposables);
        HoveredEditPoint.Skip(1).Subscribe(_ => UpdateEdgeMarks()).AddTo(_disposables);
        // A point follows its element through an undo, and goes when its element does.
        EditorContext.GetService<HistoryManager>()?.StateChanged.Subscribe(_ => RefreshEditPoint()).AddTo(_disposables);
        _selection.SelectedElements.CollectionChangedAsObservable()
            .Where(_ => !_choosingEditPoint && _selection.SelectedElements.Count > 0)
            .Subscribe(_ => EditPoint.Value = null)
            .AddTo(_disposables);
        EditPoint.AddTo(_disposables);
        HoveredEditPoint.AddTo(_disposables);
    }

    // The properties go on with the element, but no element is selected, so that the keys clearly act on the point.
    internal void ChooseEditPoint(EditPoint point, Element? followed = null)
    {
        FollowWithoutSelecting(followed ?? point.Element);
        _editPointOrigin = point.Time;
        HoveredEditPoint.Value = null;
        EditPoint.Value = point;
    }

    internal void FollowWithoutSelecting(Element element)
    {
        _choosingEditPoint = true;
        try
        {
            _selection.Select(element);
            _selection.SelectedElements.Clear();
        }
        finally
        {
            _choosingEditPoint = false;
        }
    }

    internal void ClearEditPoint()
    {
        HoveredEditPoint.Value = null;
        if (EditPoint.Value is null) return;

        EditPoint.Value = null;
        if (_selection.SelectedElements.Count == 0 && _selection.SelectedObject.Value is Element)
            _selection.Select(null);
    }

    // The point that a click at an edge chooses. A second click on a place that is chosen leaves only what was clicked, and
    // the next one takes what is linked with it again.
    internal EditPoint? FindClickedEditPoint(Element element, bool atStart, bool isCut)
    {
        if (FoundPoint.Find(Scene, element, atStart, isCut) is not { } point) return null;
        return IsChosen(point) && !EditPoint.Value!.IsAlone ? point with { IsAlone = IsEditPointLinked() } : point;
    }

    // Whether another click on the chosen point changes what is linked with it.
    internal bool IsEditPointLinked()
        => EditPoint.Value is { } point
           && (point.IsAlone || (point.Resolve(Scene) is { } parts && Math.Max(parts.Pairs.Count, parts.Edges.Count) > 1));

    // The point that a drag of an edge moves, which stays without what is linked with it when it was chosen so.
    internal EditPoint? FindDraggedEditPoint(Element element, bool atStart, bool isCut)
        => FoundPoint.Find(Scene, element, atStart, isCut) is not { } point ? null
            : IsChosen(point) ? point with { IsAlone = EditPoint.Value!.IsAlone }
            : point;

    // Whether the point is among what the chosen one moves.
    internal bool IsChosen(EditPoint point)
        => EditPoint.Value is { } chosen && chosen.Side == point.Side && chosen.Time == point.Time
           && chosen.Resolve(Scene)?.Contains(point.Element) == true;

    private void RefreshEditPoint()
    {
        if (EditPoint.Value is { } point && point.Resolve(Scene) is null)
            ClearEditPoint();
        else if (_edgeMarks.Count > 0)
            UpdateEdgeMarks();
    }

    private void UpdateEdgeMarks()
    {
        var marks = new Dictionary<Element, ElementEdgeMark>();
        void Add(Element element, ElementEdges edge, bool hovered)
        {
            ElementEdgeMark mark = marks.GetValueOrDefault(element);
            marks[element] = hovered
                ? mark with { Hovered = mark.Hovered | edge }
                : mark with { Chosen = mark.Chosen | edge, IsStopped = _isEditPointStopped };
        }

        void AddAll(EditPoint? point, bool hovered)
        {
            if (point?.Resolve(Scene) is not { } parts) return;

            foreach ((Element front, Element back) in parts.Pairs)
            {
                Add(front, ElementEdges.End, hovered);
                Add(back, ElementEdges.Start, hovered);
            }

            foreach (Element edge in parts.Edges)
                Add(edge, point.Side == EditPointSide.Start ? ElementEdges.Start : ElementEdges.End, hovered);
        }

        AddAll(EditPoint.Value, hovered: false);
        AddAll(HoveredEditPoint.Value, hovered: true);
        foreach (Element element in _edgeMarks.Keys)
        {
            if (!marks.ContainsKey(element) && FindViewModelFor(element) is { } left) left.EdgeMark.Value = default;
        }

        _edgeMarks.Clear();
        foreach ((Element element, ElementEdgeMark mark) in marks)
        {
            _edgeMarks.Add(element, mark);
            if (GetViewModelFor(element) is { } marked) marked.EdgeMark.Value = mark;
        }
    }

    internal bool HasNudgeTarget => EditPoint.Value is not null || SelectedElements.Count > 0;

    internal void Nudge(int direction, NudgeUnit unit)
    {
        if (EditPoint.Value is { } point)
            MoveEditPoint(point, GetNudgeFrames(direction, unit));
        else
            NudgeSelectedElements(direction, unit);
    }

    private void MoveEditPoint(EditPoint point, int frames)
    {
        if (EditorContext.GetService<IElementResizeService>() is not ElementResizeService resize
            || EditorContext.GetService<IElementNudgeService>() is not ElementNudgeService nudge)
        {
            return;
        }

        if (point.Resolve(Scene) is not { } parts)
        {
            ClearEditPoint();
            return;
        }

        Rational rate = Scene.GetFrameRate();
        MediaTime requested = point.Time.RoundToFrame(rate, MidpointRounding.AwayFromZero) + MediaTime.FromFrames(frames, rate) - point.Time;
        bool ripple = IsRippleEnabled.Value;
        MediaTime moved = MediaTime.Zero;
        if (parts.Locked is null)
        {
            void Move() => moved = resize.ApplyEditPointMove(Scene, point, parts, requested, ripple);
            bool ran = point.Side == EditPointSide.Both
                ? nudge.Collect(CommandNames.RollElements, Move)
                : nudge.Collect(CommandNames.MoveElement, Move);
            if (!ran) return;
        }

        EditPointStop stop = ElementResizeService.FindStop(Scene, point, parts, requested, moved, ripple, isApplied: true);
        SetEditPointStopped(stop != EditPointStop.None);
        EditPointMoved?.Invoke(new EditPointMove(
            point, point.Time - _editPointOrigin, DescribeEditPoint(point, MediaTime.Zero, stop), stop != EditPointStop.None));
    }

    internal void SetEditPointStopped(bool isStopped)
    {
        if (_isEditPointStopped == isStopped) return;

        _isEditPointStopped = isStopped;
        UpdateEdgeMarks();
    }

    // As the ruler and the player write times.
    internal string FormatTime(MediaTime time)
    {
        string text = TimeDisplayFormatter.Format(time, FrameRate.Value, TimeDisplayFormat.Value);
        return TimeDisplayFormat.Value == Beutl.Configuration.TimeDisplayFormat.Frames ? text + "f" : text;
    }

    // The second line of the readout. What a drag has not applied yet comes as change.
    internal string DescribeEditPoint(EditPoint point, MediaTime change, EditPointStop stop)
    {
        switch (stop)
        {
            case EditPointStop.MediaStart: return Strings.EditPoint_MediaStart;
            case EditPointStop.MediaEnd: return Strings.EditPoint_MediaEnd;
            case EditPointStop.TooShort: return Strings.EditPoint_TooShort;
            case EditPointStop.Neighbor: return Strings.EditPoint_Neighbor;
            case EditPointStop.SceneStart: return Strings.EditPoint_SceneStart;
            case EditPointStop.LinkedLocked: return Strings.EditPoint_LinkedLocked;
            case EditPointStop.NeighborLocked: return Strings.EditPoint_NeighborLocked;
        }

        Element element = point.Element;
        if (point.IsAlone && FindLinkedOffset(point) is { } linked)
        {
            MediaTime offset = linked.Offset + change;
            if (offset != MediaTime.Zero)
            {
                bool ahead = offset < MediaTime.Zero;
                return string.Format(
                    linked.IsSound
                        ? ahead ? Strings.EditPoint_AheadOfSound : Strings.EditPoint_BehindSound
                        : ahead ? Strings.EditPoint_AheadOfPicture : Strings.EditPoint_BehindPicture,
                    FormatTime(ahead ? -offset : offset));
            }
        }

        return point.Side switch
        {
            EditPointSide.Both => string.Format(Strings.TimelineDrag_RollLengths, FormatTime(element.Length.Value + change),
                FormatTime((TrimGroupCollector.FindStartingAt(Scene, element.ZIndex.Value, element.Range.End, element)?.Length.Value
                        ?? MediaTime.Zero) - change)),
            EditPointSide.Start => string.Format(Strings.TimelineDrag_StartLength, FormatTime(element.Start.Value + change), FormatTime(element.Length.Value - change)),
            _ => string.Format(Strings.TimelineDrag_EndLength, FormatTime(element.Range.End + change), FormatTime(element.Length.Value + change))
        };
    }

    // How far the point is from the same edge of what its element is linked with, when that is one element: the picture of a
    // sound, or the sound of a picture.
    private (MediaTime Offset, bool IsSound)? FindLinkedOffset(EditPoint point)
    {
        Element[] linked = [.. DuplicateHelper.FindWithGroupSiblings(Scene, [], point.Element.Id.Value).Where(other => other != point.Element)];
        if (linked is not [{ } single]) return null;

        bool isSound = single.Objects.Any(item => item is Sound);
        if (!isSound && !single.Objects.Any(item => item is Drawable)) return null;

        return (point.Time - (point with { Element = single }).Time, isSound);
    }

    internal void GoToEditPoint(bool forward)
    {
        if (EditPoint.Value?.FindNext(Scene, forward) is not { } next) return;

        ChooseEditPoint(next);
        ScrollTo.Execute((new TimeRange(next.Time, new MediaTime(1)), next.Element.ZIndex.Value));
    }

    // Plays the cut with what is on both sides of it, and goes back to where the playhead was, so that it can be moved and
    // played again. After a pause on the way the playhead stays where it is.
    internal async Task PlayAroundEditPointAsync()
    {
        if (EditPoint.Value is not { } point || EditorContext.GetService<IPreviewPlayer>() is not { } player) return;

        MediaTime sceneEnd = Scene.Start.Value + Scene.Duration.Value;
        MediaTime from = point.Time - s_playedBesideEditPoint;
        MediaTime to = point.Time + s_playedBesideEditPoint;
        if (from < Scene.Start.Value) from = Scene.Start.Value;
        if (to > sceneEnd) to = sceneEnd;
        if (from >= to) return;

        FlushPendingNudgeCommit();
        MediaTime before = _playedAroundFrom ??= CurrentTime.Value;
        int play = ++_playsAround;
        await player.Pause();
        if (play != _playsAround || _isDisposed) return;

        Seek(from);
        Task<bool> playing = player.PlayUntilAsync(to);
        // One that is over at once was refused, as by a player that cannot play.
        bool isRefused = playing.IsCompleted;
        bool isPlayed = await playing;
        if (play != _playsAround || _isDisposed) return;

        if (isRefused || isPlayed)
        {
            await player.Pause();
            if (play != _playsAround || _isDisposed) return;

            Seek(before);
        }

        _playedAroundFrom = null;
    }
}
