using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.VisualTree;
using Beutl.Controls;
using Dock.Avalonia.Controls;
using Dock.Model.Core;

namespace Beutl.Views.Dock;

// Moves the panes of a dock control to where a changed layout has them, and closes the places of those that have gone.
//
// The panes tile the dock on every frame. They all go by the same frames and share their edges (see PaneEdges); a pane opens
// on an edge between two others, and one that has gone closes on the edge where those beside it meet (see PaneNeighbors).
internal sealed class DockPaneMotion
{
    private static readonly ConditionalWeakTable<DockControl, DockPaneMotion> s_motions = new();

    private readonly DockControl _dock;
    private readonly List<DockPanesControl> _splits = [];
    private readonly Dictionary<IDockable, PanePlace> _places = [];
    private readonly PaneNeighbors _neighbors;
    private readonly ClosingPictures _pictures;
    private readonly MotionFrames _frames;
    private DockPanesControl? _pictureHost;

    // The size that the places are for.
    private Size _size;
    private bool _glides;
    private bool _expectsPass;

    private DockPaneMotion(DockControl dock)
    {
        _dock = dock;
        _neighbors = new PaneNeighbors(_splits, _places);
        _pictures = new ClosingPictures(() => Closing);
        _frames = new MotionFrames(dock, Step);
        _dock.DetachedFromVisualTree += (_, _) => Clear();
    }

    // Whether the panes can be seen moving, and may.
    public bool CanMove => UiMotion.CanMove(_dock);

    // Whether the panes take their time to where the layout has them now: a pane has come, gone or changed places since the
    // last layout pass, or some are still on their way. Otherwise all of them go along with the layout at once.
    public bool Glides =>
        CanMove
        && (_glides |= _splits.Exists(split => split.IsRearranged) || _places.Values.Any(place => place.IsMoving));

    // The places of panes that have gone.
    public IEnumerable<PanePlace> Closing => _places.Values.Where(place => place.Closes);

    public static DockPaneMotion? For(Visual visual) =>
        visual.FindAncestorOfType<DockControl>() is { } dock
            ? s_motions.GetValue(dock, static dock => new(dock))
            : null;

    public void Attach(DockPanesControl split) => _splits.Add(split);

    public void Detach(DockPanesControl split)
    {
        _splits.Remove(split);
        if (split == _pictureHost)
            HidePictures();
    }

    public PanePlace? Find(IDockable model) => _places.GetValueOrDefault(model);

    public bool HasOthers(PanePlace place) =>
        _places.Values.Any(other => other != place && other.Pane is { IsSplitter: false });

    // The dock goes along with its window at once, with all that is on its way in it.
    public void Resize(Size size)
    {
        if (_size is { Width: > 0, Height: > 0 } && _size != size && Glides)
        {
            var factor = new Vector(size.Width / _size.Width, size.Height / _size.Height);
            foreach (PanePlace place in _places.Values)
            {
                place.Edges.Stretch(factor);
                place.Pane?.InvalidateMeasure();
            }
        }

        _size = size;
    }

    // Puts the control at the place of what it holds, which the layout has here now.
    public PanePlace Put(DockPane pane, Rect goal)
    {
        ExpectPass();
        IDockable model = pane.Model!;
        if (!_places.TryGetValue(model, out PanePlace? place))
        {
            PaneEdges? edge = Glides ? _neighbors.FindStart(pane, goal) : null;
            place = new PanePlace(model)
            {
                Edges = edge ?? PaneEdges.At(goal),
                Opens = edge is not null && !pane.IsSplitter,
            };
            _places.Add(model, place);
        }
        else if (place.Closes)
        {
            place.Reopen();
        }
        else if (!Glides)
        {
            place.Edges = PaneEdges.At(goal);
        }

        place.Pane = pane;
        place.Goal = goal;
        if (place.Edges.IsAt(goal))
        {
            place.Settle();
        }
        else if (!place.IsMoving)
        {
            place.IsMoving = true;
            _frames.Start();
        }

        return place;
    }

    public void Leave(PanePlace place, DockPane pane)
    {
        if (place.Pane != pane)
            return;

        place.Pane = null;
        ExpectPass();
    }

    // Something changes, or is being laid out: takes stock when the layout pass has ended.
    public void ExpectPass()
    {
        if (_expectsPass)
            return;

        _expectsPass = true;
        _dock.LayoutUpdated += OnLayoutUpdated;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        _dock.LayoutUpdated -= OnLayoutUpdated;
        _expectsPass = false;
        _neighbors.Update();
        // Where motion is reduced, a pane that comes in beside others only fades in.
        bool fades =
            UiMotion.IsReduced(_dock)
            && UiMotion.CanFade(_dock)
            && _places.Values.Any(place => place is { IsSettled: true, Pane: not null });
        foreach (PanePlace place in _places.Values.ToArray())
        {
            if (place.Pane is { } pane)
            {
                if (fades && !place.IsSettled && !pane.IsSplitter)
                    UiMotion.FadeIn(pane, UiMotion.Normal);

                // It got another tab after its last one had gone.
                place.Keep(null);
                place.IsSettled = true;
            }
            else if (CanMove && _neighbors.FindEnd(place) is { } end)
            {
                place.Close(end);
            }
            else
            {
                Remove(place);
            }
        }

        foreach (DockPanesControl split in _splits)
            split.EndPass();
        _glides = false;
        ShowState();
    }

    private bool Step(TimeSpan elapsed)
    {
        foreach (PanePlace place in _places.Values.Where(place => place.IsMoving).ToArray())
        {
            bool isThere = place.Step(elapsed);
            place.Pane?.InvalidateMeasure();
            // One whose control has only just gone waits for the layout pass.
            if (isThere && place.Closes)
                Remove(place);
        }

        _pictures.InvalidateVisual();
        ShowState();
        return !_places.Values.Any(place => place.IsMoving);
    }

    // The pictures are there while places close, and a split in another one cuts its panes off only while they stand still.
    private void ShowState()
    {
        bool moves = _places.Values.Any(place => place.IsMoving);
        foreach (DockPanesControl split in _splits)
            split.Pane?.LetOut(moves);

        if (!Closing.Any())
        {
            HidePictures();
        }
        else if (_splits.Find(split => split.Pane is null) is { } outermost)
        {
            if (_pictureHost != outermost)
            {
                HidePictures();
                _pictureHost = outermost;
                outermost.ShowLayer(_pictures);
            }

            _frames.Start();
        }
    }

    private void HidePictures()
    {
        _pictureHost?.HideLayer(_pictures);
        _pictureHost = null;
    }

    private void Remove(PanePlace place)
    {
        place.Keep(null);
        _places.Remove(place.Model);
    }

    // The dock control has gone out of its window. It comes back as it is by then.
    private void Clear()
    {
        foreach (PanePlace place in _places.Values)
            place.Keep(null);

        _places.Clear();
        _neighbors.Clear();
        _size = default;
        _glides = false;
        HidePictures();
        _frames.Stop();
    }
}
