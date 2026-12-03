using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Beutl.Controls;

// A vertical stack whose children open and close the room they take, the spacing included, so that what is below moves with
// them on every frame. A child slides out from under the one above it as its room opens and back under it as the room closes.
//
// A child does so when IsShown changes, which is set in place of IsVisible, and when it alone is added to the stack, as an
// item is to a list. The room of one that alone is removed closes empty. Everything else is taken at once: what the stack
// starts with, children that are replaced as a whole, and a height that a child changes by itself.
public partial class RevealStackPanel : StackPanel
{
    // One for each child, in their order, and between them those of removed children that are still closing.
    private readonly List<Room> _rooms = [];

    // Tells whether the stack can be seen moving. Each room that moves has a motion of its own.
    private readonly HeightMotion _motion;

    // The rooms of the children that came and went since the last layout.
    private readonly List<Room> _changed = [];

    // Whether the children changed out of sight, or in a way that has no room to open or close.
    private bool _changedAtOnce;

    // Whether the stack has been laid out. What it starts with shows at once.
    private bool _laidOut;

    static RevealStackPanel()
    {
        IsShownProperty.Changed.AddClassHandler<Control>((control, e) =>
        {
            if (control.GetVisualParent() is RevealStackPanel panel)
                panel.Turn(control, e.GetNewValue<bool>());
            else
                control.IsVisible = e.GetNewValue<bool>();
        });
    }

    public RevealStackPanel()
    {
        _motion = new HeightMotion(this);
    }

    // Set on a child in place of IsVisible. It hides when its room has closed, so its content should stay until then (see
    // KeepLastConverter).
    [GeneratedAttachedProperty(DefaultValue = true)]
    public static partial bool GetIsShown(Control control);

    private bool CanMove => _laidOut && _motion.CanMove;

    private void Turn(Control child, bool shown)
    {
        Room? room = _rooms.Find(room => room.Child == child);
        if (room is null || !CanMove)
        {
            child.IsVisible = shown;
            return;
        }

        if (shown) child.IsVisible = true;
        room.Turns = true;
        InvalidateMeasure();
    }

    protected override void ChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove)
        {
            foreach (Control child in (e.OldItems ?? Array.Empty<Control>()).OfType<Control>())
            {
                if (_rooms.Find(room => room.Child == child) is not { } room) continue;

                room.Release();
                _changed.Add(room);
            }

            if (e.NewItems is { } added)
            {
                int at = RoomIndex(e.NewStartingIndex);
                foreach (Control child in added.OfType<Control>())
                {
                    var room = new Room(this, child);
                    _rooms.Insert(at++, room);
                    _changed.Add(room);
                }
            }

            if (!CanMove) _changedAtOnce = true;
        }
        else
        {
            foreach (Room room in _rooms)
                room.Release();
            _rooms.Clear();
            _rooms.AddRange(Children.Select(child => new Room(this, child)));
            _changedAtOnce = true;
        }

        base.ChildrenChanged(sender, e);
    }

    // Where the room of a child goes that comes in at this index: right before that of the child it pushes on.
    private int RoomIndex(int childIndex)
    {
        for (int i = 0; i < _rooms.Count; i++)
        {
            if (_rooms[i].Child is not null && childIndex-- == 0) return i;
        }

        return _rooms.Count;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (Room room in _rooms)
            room.Stop();
        _laidOut = false;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Orientation == Orientation.Horizontal) return base.MeasureOverride(availableSize);

        // A row that takes the place of another, or many at once, are there at once.
        if (_changed.Count == 1 && !_changedAtOnce)
            _changed[0].Turns = true;
        _changed.Clear();
        _changedAtOnce = false;

        Size constraint = availableSize.WithHeight(double.PositiveInfinity);
        bool canMove = CanMove;
        double width = 0;
        double height = 0;
        foreach (Room room in _rooms)
        {
            room.Measure(constraint, Spacing, canMove);
            width = Math.Max(width, room.Child?.DesiredSize.Width ?? 0);
            height += room.Height;
        }

        _rooms.RemoveAll(room => room.Child is null && room.Height <= 0);
        _laidOut = true;
        return new Size(width, Math.Max(height - Spacing, 0));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Orientation == Orientation.Horizontal) return base.ArrangeOverride(finalSize);

        double top = 0;
        foreach (Room room in _rooms)
        {
            room.Arrange(top, finalSize.Width);
            top += room.Height;
        }

        return finalSize;
    }

    // What a child takes of the stack's height, with the spacing below it.
    private sealed class Room(RevealStackPanel owner, Control? child)
    {
        // Only while the room opens or closes.
        private HeightMotion? _motion;
        private double _needed;
        private bool _clips;

        // Null once the child has gone.
        public Control? Child { get; private set; } = child;

        public double Height { get; private set; }

        // Whether the room is to open or close from the height it has.
        public bool Turns { get; set; }

        private bool IsOpen => Child is { } child && GetIsShown(child);

        public void Release()
        {
            Unclip();
            Child = null;
        }

        public void Stop()
        {
            Turns = false;
            _motion?.Stop();
        }

        public void Measure(Size constraint, double spacing, bool canMove)
        {
            double needed = _needed;
            if (Child is { } child)
            {
                child.Measure(constraint);
                needed = child.IsVisible ? child.DesiredSize.Height + spacing : 0;
            }

            if (Turns && canMove && _motion is null)
            {
                _motion = new HeightMotion(owner, OnArrived);
                _motion.SetTo(Height);
            }
            else if (!canMove)
            {
                _motion?.Stop();
            }

            Turns = false;
            // A child that changes on the way is as far on it as before.
            if (_motion is not null && _needed > 0 && needed != _needed)
                _motion.Rescale(needed / _needed);
            _needed = needed;

            double target = IsOpen ? needed : 0;
            Height = _motion?.MoveTo(target) ?? target;
            // Opened and closed again before it was laid out.
            if (_motion is { IsMoving: false }) OnArrived();
            if (_motion is null && !IsOpen) Hide();
        }

        public void Arrange(double top, double width)
        {
            if (Child is not { IsVisible: true } child) return;

            // The child keeps its bottom at that of its room.
            double above = _motion is null ? 0 : _needed - Height;
            Size size = child.DesiredSize;
            child.Arrange(new Rect(0, top - above, Math.Max(width, size.Width), size.Height));
            if (above > 0)
            {
                // Nothing but what is above the room is cut off: a focus border reaches past the sides.
                child.Clip = new RectangleGeometry(new Rect(-Reach, above - child.Margin.Top, width + (2 * Reach), size.Height + Reach));
                _clips = true;
            }
            else
            {
                Unclip();
            }
        }

        private const double Reach = 1000;

        private void OnArrived()
        {
            _motion = null;
            Unclip();
            if (!IsOpen) Hide();
        }

        private void Hide()
        {
            if (Child is { IsVisible: true } child) child.IsVisible = false;
        }

        private void Unclip()
        {
            if (_clips && Child is { } child) child.Clip = null;
            _clips = false;
        }
    }
}
