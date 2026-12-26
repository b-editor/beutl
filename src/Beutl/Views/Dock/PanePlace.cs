using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Dock.Model.Core;

namespace Beutl.Views.Dock;

// Where a pane, or a splitter between two, is shown in the dock, and where the layout has it. Both in the coordinates of the
// outermost split.
//
// A place belongs to what is shown there and not to its control: a split that is put around a pane, or taken away around the
// last one in it, makes another control for the pane, which goes on from where it was.
internal sealed class PanePlace(IDockable model)
{
    // Where the picture is in the pane.
    private Point _pictureAt;

    // Whether the picture goes out to the left or upwards. It keeps to the edge that moves, as a pane that opens does.
    private bool _goesLeft;
    private bool _goesUp;

    public PaneEdges Edges;

    public IDockable Model => model;

    public Rect Goal { get; set; }

    // The control at the place. Null once it has gone, until the place has closed.
    public DockPane? Pane { get; set; }

    // Whether it was there at the end of the last layout pass. What comes in the same one has not been anywhere yet.
    public bool IsSettled { get; set; }

    public bool IsMoving { get; set; }

    // Whether the pane is coming in, and is uncovered on the way rather than laid out anew.
    public bool Opens { get; set; }

    public bool Closes { get; private set; }

    // What part of its split it had as that began to close as a whole.
    public Rect? Share { get; set; }

    // What the pane showed, and what is behind that where the picture does not cover what is under it.
    public RenderTargetBitmap? Picture { get; private set; }

    public IBrush? Background { get; init; }

    public void Keep(RenderTargetBitmap? picture, Point at = default)
    {
        Picture?.Dispose();
        Picture = picture;
        _pictureAt = at;
    }

    // The pane shows again on the way out, and turns back from there.
    public void Reopen()
    {
        Closes = false;
        Opens = true;
        Share = null;
        Keep(null);
    }

    // Closes the place on an edge, or goes on to another one.
    public void Close(Rect end)
    {
        Goal = end;
        if (Closes)
            return;

        Closes = true;
        IsMoving = true;
        _goesLeft = end.Width <= 0 && end.X <= Edges.Rect.X;
        _goesUp = end.Height <= 0 && end.Y <= Edges.Rect.Y;
    }

    // Moves the place on by the time since the last frame. Returns whether it has arrived.
    public bool Step(TimeSpan elapsed)
    {
        // One that closes is done once nothing of it shows, wherever it is.
        if (Edges.Step(Goal, elapsed) || (Closes && Math.Min(Edges.Rect.Width, Edges.Rect.Height) < 0.3))
            Settle();
        return !IsMoving;
    }

    public void Settle()
    {
        Edges = PaneEdges.At(Goal);
        IsMoving = false;
        Opens = false;
    }

    public void Draw(DrawingContext context, double scale)
    {
        if (Picture is not { } picture)
            return;

        Rect shown = Edges.ToPixels(scale);
        Size size = picture.Size;
        var origin = new Point(
            _goesLeft ? shown.Right - size.Width : shown.X + _pictureAt.X,
            _goesUp ? shown.Bottom - size.Height : shown.Y + _pictureAt.Y
        );
        if (Background is { } background)
            context.FillRectangle(background, shown);
        using (context.PushClip(shown))
            DockPicture.Draw(context, picture, origin);
    }
}
