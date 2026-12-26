using Avalonia.Input;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AvaPoint = Avalonia.Point;

namespace Beutl.Views;

// The note tool: a click marks an element and a drag a part of the frame, a small editor asks what should change there, and the
// note waits in the Agent tab until it is sent. A click on the number of a note edits it.
public partial class PlayerView
{
    private const double NoteDragThreshold = 4;

    // The editor of a note, while it is open.
    internal AgentNoteFlyout? NoteFlyout { get; private set; }

    private async Task AskForNoteAsync(PlayerViewModel viewModel, AgentNoteRegion mark, AvaPoint at)
    {
        var session = viewModel.EditViewModel.GetRequiredService<AgentReviewSession>();
        if (!session.IsAvailable)
        {
            noteOverlay.Pending = null;
            return;
        }

        noteOverlay.Pending = mark;
        try
        {
            // A mark made while playing is on the frame that playback has stopped at.
            await viewModel.Pause();
            MediaTime time = ShownFrame();
            var marked = await session.FindMarkedElementsAsync(time, mark);
            // Another mark or another scene has taken its place meanwhile.
            if (!ReferenceEquals(DataContext, viewModel) || !ReferenceEquals(noteOverlay.Pending, mark))
                return;

            AgentNoteRegion region = noteOverlay.Pending = marked.Region;
            AgentReviewNote note = session.Create(time, region: region, elements: marked.Elements);
            // Drawn while the user writes. A seek since the mark was made has left its frame, which the note then tells of alone.
            Task<AgentAttachedFile?> picture =
                ShownFrame() == time ? session.CapturePictureAsync(region) : Task.FromResult<AgentAttachedFile?>(null);
            NoteFlyout = AgentNoteFlyout.Show(
                noteOverlay,
                noteOverlay.PlaceEditor(region, at),
                note,
                noteOverlay.NextNumber,
                isNew: true,
                keep: text =>
                {
                    ClosePendingNote(region);
                    _ = session.AddAsync(note with { Text = text }, picture);
                },
                remove: () =>
                {
                    ClosePendingNote(region);
                    _ = session.DropPictureAsync(picture);
                }
            );
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Could not mark the frame for a note.");
            if (ReferenceEquals(noteOverlay.Pending, mark))
                noteOverlay.Pending = null;
        }

        MediaTime ShownFrame() =>
            viewModel.CurrentFrame.Value.RoundToFrame(viewModel.GetFrameRate(), MidpointRounding.AwayFromZero);
    }

    private void ClosePendingNote(AgentNoteRegion region)
    {
        NoteFlyout = null;
        if (ReferenceEquals(noteOverlay.Pending, region))
            noteOverlay.Pending = null;
    }

    private void EditNote(PlayerViewModel viewModel, AgentReviewNote note, int number)
    {
        if (noteOverlay.GetBadgeBounds(note) is not { } bounds)
            return;

        var session = viewModel.EditViewModel.GetRequiredService<AgentReviewSession>();
        NoteFlyout = AgentNoteFlyout.Show(
            noteOverlay,
            bounds,
            note,
            number,
            isNew: false,
            keep: text => session.SetText(note.Id, text),
            remove: () => session.Remove(note.Id)
        );
    }

    private sealed class MouseControlNote(PlayerView view, PlayerViewModel model) : IEditingInteraction
    {
        // In the frame's pixels, x and y in turn.
        private readonly List<double> _points = [];
        private IPointer? _pointer;
        private AvaPoint _pressInView;
        private bool _isOnFrame;
        private bool _isDrag;
        private (AgentReviewNote Note, int Number)? _pressedNote;

        public void OnPressed(PointerPressedEventArgs e)
        {
            // The press has not closed the editor of the last mark yet.
            view.NoteFlyout?.Hide();
            if (view.ViewportTransform is null)
                return;

            _pressedNote = view.noteOverlay.HitTest(e.GetPosition(view.noteOverlay));
            _pressInView = e.GetPosition(view);
            _isOnFrame = view.FramePointUnder(e) is not null;
            _pointer = e.Pointer;
            _pointer.Capture(view.framePanel);
            Add(e);
            if (model.IsPlaybackActive)
                _ = model.Pause();
            e.Handled = true;
        }

        public void OnMoved(PointerEventArgs e)
        {
            if (_pointer is null || _pressedNote is not null)
                return;

            e.Handled = true;
            AvaPoint inView = e.GetPosition(view);
            _isDrag |=
                Math.Abs(inView.X - _pressInView.X) >= NoteDragThreshold
                || Math.Abs(inView.Y - _pressInView.Y) >= NoteDragThreshold;
            if (!_isDrag)
                return;

            Add(e);
            view.noteOverlay.Pending = Region();
        }

        // Where the pointer is, kept on the frame.
        private void Add(PointerEventArgs e)
        {
            if (view.ViewportTransform is not { } viewport)
                return;
            AvaPoint point = viewport.ToFrame(e.GetPosition(view.image));
            _points.Add(Math.Clamp(point.X, 0, viewport.FrameSize.Width));
            _points.Add(Math.Clamp(point.Y, 0, viewport.FrameSize.Height));
        }

        private AgentNoteRegion Region() =>
            model.DrawsNoteByHand.Value
                ? AgentNoteMarks.Path(_points)
                : AgentNoteMarks.Box(
                    Math.Min(_points[0], _points[^2]),
                    Math.Min(_points[1], _points[^1]),
                    Math.Max(_points[0], _points[^2]),
                    Math.Max(_points[1], _points[^1])
                );

        public void OnReleased(PointerReleasedEventArgs e)
        {
            if (_pointer is null)
                return;

            e.Handled = true;
            ReleasePointer();
            if (_pressedNote is { } pressed)
                view.EditNote(model, pressed.Note, pressed.Number);
            else if (_isDrag || _isOnFrame)
                _ = view.AskForNoteAsync(
                    model,
                    _isDrag ? Region() : AgentNoteMarks.Point(_points[0], _points[1]),
                    e.GetPosition(view.noteOverlay)
                );
        }

        public void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key != Key.Escape || _pointer is null)
                return;
            e.Handled = true;
            EndInteraction();
        }

        public void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => EndInteraction();

        // Without a release there is no mark.
        public void EndInteraction()
        {
            if (_pointer is null)
                return;
            ReleasePointer();
            view.noteOverlay.Pending = null;
        }

        private void ReleasePointer()
        {
            IPointer? pointer = _pointer;
            _pointer = null;
            if (pointer is not null && ReferenceEquals(pointer.Captured, view.framePanel))
                pointer.Capture(null);
        }
    }
}
