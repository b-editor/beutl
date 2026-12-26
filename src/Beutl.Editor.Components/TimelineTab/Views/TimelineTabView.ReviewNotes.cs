using Avalonia;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

// With the preview's note tool on, a drag on the ruler marks a stretch of the timeline for a note to the agent. The playhead
// goes along, and a click still seeks.
public sealed partial class TimelineTabView
{
    // Where the drag began, while one may mark a range.
    private MediaTime? _noteRangeAnchor;
    private double _noteRangePressX;
    private TimelineNoteRange? _pendingNoteRange;

    // The editor of a range's note, while it is open.
    internal AgentNoteFlyout? NoteFlyout { get; private set; }

    private static AgentReviewSession? ReviewSession(TimelineTabViewModel viewModel) =>
        viewModel.EditorContext.GetService<AgentReviewSession>();

    private void SubscribeNoteRanges(TimelineTabViewModel viewModel)
    {
        if (ReviewSession(viewModel) is not { } session)
            return;

        // The notes tell their times from the start of the scene.
        session
            .Notes.CombineLatest(viewModel.Scene.Start.GetObservable())
            .Subscribe(_ => ShowNoteRanges(viewModel))
            .DisposeWith(_disposables);
        Disposable
            .Create(() =>
            {
                _noteRangeAnchor = null;
                _pendingNoteRange = null;
                Scale.SetNoteRanges([]);
            })
            .DisposeWith(_disposables);
    }

    private void ShowNoteRanges(TimelineTabViewModel viewModel)
    {
        if (ReviewSession(viewModel) is not { } session)
            return;

        var ranges = session
            .Notes.Value.Select(
                (note, index) =>
                    note.EndSeconds is { } end
                    && session.TimeOf(note, note.StartSeconds) is { } from
                    && session.TimeOf(note, end) is { } to
                        ? new TimelineNoteRange(from, to, index + 1)
                        : null
            )
            .Append(_pendingNoteRange)
            .OfType<TimelineNoteRange>();
        Scale.SetNoteRanges([.. ranges]);
    }

    private void BeginNoteRange(TimelineTabViewModel viewModel, double x)
    {
        // The press has not closed the editor of the last range yet.
        NoteFlyout?.Hide();
        if (ReviewSession(viewModel) is not { IsAvailable: true, IsMarking.Value: true })
            return;

        _noteRangeAnchor = viewModel.ClickedFrame;
        _noteRangePressX = x;
    }

    private void DragNoteRange(TimelineTabViewModel viewModel, double x)
    {
        if (
            _noteRangeAnchor is not { } anchor
            || ReviewSession(viewModel) is not { } session
            || (_pendingNoteRange is null && Math.Abs(x - _noteRangePressX) < MarkerDragThreshold)
        )
        {
            return;
        }

        MediaTime first = KeepInScene(viewModel, anchor),
            last = KeepInScene(viewModel, _pointerFrame);
        _pendingNoteRange = new TimelineNoteRange(
            first < last ? first : last,
            first < last ? last : first,
            session.Notes.Value.Length + 1
        );
        ShowNoteRanges(viewModel);
    }

    private static MediaTime KeepInScene(TimelineTabViewModel viewModel, MediaTime time)
    {
        MediaTime start = viewModel.Scene.Start.Value,
            end = start + viewModel.Scene.Duration.Value;
        return time < start ? start
            : time > end ? end
            : time;
    }

    private void EndNoteRange(TimelineTabViewModel viewModel)
    {
        _noteRangeAnchor = null;
        if (_pendingNoteRange is not { } range || ReviewSession(viewModel) is not { } session)
            return;

        if (range.Start == range.End)
        {
            Close();
            return;
        }

        var note = session.Create(range.Start, range.End);
        double left = Math.Max(0, range.Start.TimeToPixel(Scale.Scale) - Scale.Offset.X);
        double right = Math.Min(Scale.Bounds.Width, range.End.TimeToPixel(Scale.Scale) - Scale.Offset.X);
        NoteFlyout = AgentNoteFlyout.Show(
            Scale,
            new Rect(left, 0, Math.Max(1, right - left), Scale.Bounds.Height),
            note,
            range.Number,
            isNew: true,
            keep: text =>
            {
                Close();
                _ = session.AddAsync(note with { Text = text });
            },
            remove: Close
        );

        void Close()
        {
            NoteFlyout = null;
            if (!ReferenceEquals(_pendingNoteRange, range))
                return;
            _pendingNoteRange = null;
            ShowNoteRanges(viewModel);
        }
    }
}
