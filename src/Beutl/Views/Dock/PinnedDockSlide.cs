using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;
using Beutl.Controls;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.Views.Dock;

// Lets a tool that hides at an edge of the dock slide out from there over the panes, and back. Dock calls such a tool pinned
// and shows it in the grid that this holds.
//
// Only what is drawn moves. The tool has its place at once, and what it covers does not change.
internal sealed class PinnedDockSlide : Decorator, IDockPictureKeeper
{
    // The docks that tools have come out in: Dock makes one each time. A tool that is still out as the dock around it comes
    // back into its window, with new controls, is there at once.
    private static readonly ConditionalWeakTable<IDock, object?> s_out = new();

    // The tools that slide back.
    private readonly List<PanePlace> _closing = [];
    private readonly ClosingPictures _pictures;
    private readonly MotionFrames _frames;

    // The tool that is out, as of the last layout pass, and what is left of its way there.
    private ShownTool? _shown;
    private MotionSpring _way;

    // What it showed, once it has gone.
    private RenderTargetBitmap? _picture;
    private Point _pictureAt;
    private bool _expectsPass;

    public PinnedDockSlide()
    {
        _pictures = new ClosingPictures(() => _closing);
        _frames = new MotionFrames(this, Step);
        // It comes out from under the edge.
        ClipToBounds = true;
        LogicalChildren.Add(_pictures);
        VisualChildren.Add(_pictures);
    }

    public bool WantsPicture => _shown is not null && UiMotion.CanMove(this);

    public void KeepPicture(RenderTargetBitmap picture, Point at)
    {
        _picture?.Dispose();
        _picture = picture;
        _pictureAt = at;
        ExpectPass();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        ExpectPass();
        _pictures.Measure(availableSize);
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        ExpectPass();
        _pictures.Arrange(new Rect(finalSize));
        return base.ArrangeOverride(finalSize);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _frames.Stop();
        foreach (PanePlace place in _closing)
            place.Keep(null);
        _closing.Clear();
        _picture?.Dispose();
        _picture = null;
        _shown = null;
        _way.Set(0);
    }

    // The tool goes and another comes in more than one step, all of which are done when the layout pass has ended.
    private void ExpectPass()
    {
        if (_expectsPass)
            return;

        _expectsPass = true;
        LayoutUpdated += OnLayoutUpdated;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        LayoutUpdated -= OnLayoutUpdated;
        _expectsPass = false;
        ShownTool? last = _shown;
        _shown = FindShown();
        // Tools that hide at the same edge take each other's place, as the tabs of a dock do.
        bool replaced = last is not null && last.Edge == _shown?.Edge;
        if (_picture is { } picture)
        {
            _picture = null;
            if (last is not null && !replaced && UiMotion.CanMove(this) && !IsInPane(last.Tool))
                Close(last, picture);
            else
                picture.Dispose();
        }

        if (_shown is { } shown)
        {
            bool isNew = s_out.TryAdd(shown.Dock, null);
            if (replaced && last is { Length: > 0 } && last.Length != shown.Length)
                Rescale(shown.Length / last.Length);
            else if (!replaced && isNew)
                Open(shown);
        }

        Draw();
    }

    private void Open(ShownTool tool)
    {
        if (!UiMotion.CanMove(this))
        {
            _way.Set(0);
            if (Child is { } child && UiMotion.CanFade(child))
                UiMotion.FadeIn(child, UiMotion.Normal);
            return;
        }

        // One that was sliding back turns from where it had got to.
        Rect from = tool.Hidden;
        if (_closing.Find(place => place.Model == tool.Tool) is { } closing)
        {
            from = closing.Edges.Rect;
            closing.Keep(null);
            _closing.Remove(closing);
        }

        _way.Set(tool.Length - (tool.IsSideways ? from.Width : from.Height));
        _frames.Start();
    }

    // The tool gets its size in more than one layout pass. It stays as far on its way.
    private void Rescale(double factor) => _way.Set(_way.Value * factor, _way.Velocity * factor);

    private void Close(ShownTool tool, RenderTargetBitmap picture)
    {
        var place = new PanePlace(tool.Tool)
        {
            Edges = PaneEdges.At(tool.PlaceAfter(_way.Value)),
            Background = tool.Background,
        };
        place.Keep(picture, _pictureAt);
        place.Close(tool.Hidden);
        _closing.Add(place);
        _way.Set(0);
        _frames.Start();
    }

    private bool Step(TimeSpan elapsed)
    {
        bool isThere = _way.Step(0, elapsed);
        foreach (PanePlace place in _closing.ToArray())
        {
            if (!place.Step(elapsed))
                continue;
            place.Keep(null);
            _closing.Remove(place);
        }

        Draw();
        return isThere && _closing.Count == 0;
    }

    private void Draw()
    {
        if (Child is { } child && ElementComposition.GetElementVisual(child) is { } visual)
        {
            Vector outwards = (_shown?.Outwards ?? default) * _way.Value;
            visual.Translation = new Vector3D(outwards.X, outwards.Y, 0);
        }

        _pictures.InvalidateVisual();
    }

    private ShownTool? FindShown()
    {
        return
            Child is { IsEffectivelyVisible: true } child
            && DataContext is IRootDock { PinnedDock: { ActiveDockable: { } tool } dock }
            && child.FindDescendantOfType<ToolDockControl>() is { } control
            && control.TranslatePoint(default, this) is { } at
            ? new ShownTool(tool, dock, dock.Alignment, new Rect(at, control.Bounds.Size), control.Background)
            : null;
    }

    // Whether the tool has gone back to a pane, and so is in sight there.
    private static bool IsInPane(IDockable tool) =>
        tool.Owner is IDock { VisibleDockables: { } tools } && tools.Contains(tool);

    private sealed record ShownTool(IDockable Tool, IDock Dock, Alignment Edge, Rect Place, IBrush? Background)
    {
        public bool IsSideways => Edge is not (Alignment.Top or Alignment.Bottom);

        public Vector Outwards =>
            Edge switch
            {
                Alignment.Top => new Vector(0, -1),
                Alignment.Right => new Vector(1, 0),
                Alignment.Bottom => new Vector(0, 1),
                _ => new Vector(-1, 0),
            };

        // How far it slides.
        public double Length => IsSideways ? Place.Width : Place.Height;

        public Rect Hidden => PlaceAfter(Length);

        // What can be seen of the place while the tool still has this far to go.
        public Rect PlaceAfter(double way) =>
            Edge switch
            {
                Alignment.Top => Place.WithHeight(Math.Max(0, Place.Height - way)),
                Alignment.Right => new Rect(Place.X + way, Place.Y, Math.Max(0, Place.Width - way), Place.Height),
                Alignment.Bottom => new Rect(Place.X, Place.Y + way, Place.Width, Math.Max(0, Place.Height - way)),
                _ => Place.WithWidth(Math.Max(0, Place.Width - way)),
            };
    }
}
