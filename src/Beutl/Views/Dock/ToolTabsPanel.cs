using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;
using Beutl.Controls;
using Dock.Avalonia.Controls;

namespace Beutl.Views.Dock;

// The tabs of a pane side by side, or those of the tools that hide at an edge of the dock, which are one above the other at
// its sides. A tab that comes opens a gap for itself and one that goes closes it, so the tabs after it and the button behind
// them move along. Tabs that change places slide there, and so does the accent line under the selected one.
//
// While a tab is dragged along the strip, Dock moves it and the tabs in its way with their render transforms, and reckons
// with their bounds. The panel leaves both alone: what a tab still has to go to its place is only drawn, by the compositor.
internal sealed class ToolTabsPanel : StackPanel
{
    private const double UnderlineHeight = 2;

    // In the order they are shown, with those of tabs that are going.
    private readonly List<Slot> _slots = [];
    private readonly GoingTabs _going;
    private readonly MotionFrames _frames;

    // Over a tab that is dragged, which Dock puts over all others.
    private readonly Border _underline = new()
    {
        IsHitTestVisible = false,
        ZIndex = 1000,
        Classes = { "toolTabUnderline" },
    };
    private ItemsControl? _strip;
    private double _thickness;

    // The slot the line is under, and what is left of its way there and of its change of width.
    private Slot? _underlined;
    private MotionSpring _lineShift;
    private MotionSpring _lineStretch;

    static ToolTabsPanel()
    {
        RenderTransformProperty.Changed.AddClassHandler<ToolTabStripItem>(OnTransformChanged);
        RenderTransformProperty.Changed.AddClassHandler<ToolPinItemControl>(OnTransformChanged);
        SelectingItemsControl.IsSelectedProperty.Changed.AddClassHandler<ToolTabStripItem>(
            (tab, _) => (tab.GetVisualParent() as ToolTabsPanel)?.InvalidateArrange()
        );
    }

    public ToolTabsPanel()
    {
        _frames = new MotionFrames(this, Step);
        Orientation = Orientation.Horizontal;
        ClipToBounds = false;
        // After the tabs in the list of visuals, which the panel keeps in step with its children by their index.
        _going = new GoingTabs(this);
        LogicalChildren.AddRange([_going, _underline]);
        VisualChildren.AddRange([_going, _underline]);
    }

    private bool IsUpright => Orientation == Orientation.Vertical;

    private bool CanMove => UiMotion.CanMove(this);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _strip = this.FindAncestorOfType<ItemsControl>();
        if (_strip is not null)
            _strip.ItemsView.CollectionChanged += OnTabsChanging;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_strip is not null)
            _strip.ItemsView.CollectionChanged -= OnTabsChanging;
        _strip = null;
        foreach (Slot slot in _slots)
            slot.DropPicture();

        _slots.Clear();
        _underlined = null;
        _frames.Stop();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // A strip that shows for the first time, or gets its first tab, has it at once.
        bool moves = CanMove && _slots.Exists(slot => slot.IsShown);
        TakeStock(moves);

        Size constraint = IsUpright
            ? availableSize.WithHeight(double.PositiveInfinity)
            : availableSize.WithWidth(double.PositiveInfinity);
        double length = 0;
        double thickness = 0;
        double scale = LayoutHelper.GetLayoutScale(this);
        foreach (Slot slot in _slots)
        {
            if (slot.Tab is { } tab)
            {
                tab.Measure(constraint);
                thickness = Math.Max(thickness, IsUpright ? tab.DesiredSize.Width : tab.DesiredSize.Height);
                slot.Goal = slot.IsShown ? Along(tab.DesiredSize) : 0;
            }

            // A title that changes takes its new width at once.
            if (!slot.Turns)
                slot.Length.Set(slot.Goal);
            length += slot.Length.ToPixels(slot.Goal, scale);
        }

        if (Children.Count > 0)
            _thickness = thickness;
        Size size = Place(0, length, _thickness).Size;
        _going.Measure(size);
        _underline.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double scale = LayoutHelper.GetLayoutScale(this);
        double thickness = IsUpright ? finalSize.Width : finalSize.Height;
        double at = 0;
        foreach (Slot slot in _slots)
        {
            slot.At = at;
            slot.Room = slot.Length.ToPixels(slot.Goal, scale);
            slot.AwaitsLayout = false;
            if (slot is { IsShown: true, Tab: { } tab })
            {
                double full = Along(tab.DesiredSize);
                tab.Arrange(Place(at, full, thickness));
                if (slot.Room < full)
                    tab.Clip = new RectangleGeometry(Place(0, slot.Room, thickness));
                else
                    tab.ClearValue(ClipProperty);

                if (ElementComposition.GetElementVisual(tab) is { } visual)
                    visual.Translation = IsUpright
                        ? new Vector3D(0, slot.Shift.Value, 0)
                        : new Vector3D(slot.Shift.Value, 0, 0);

                if (slot.IsOnTop)
                {
                    slot.IsOnTop = IsUnderway(slot.Shift);
                    tab.Classes.Set("settling", slot.IsOnTop);
                    if (slot.IsOnTop)
                        tab.ZIndex = 1;
                    else
                        tab.ClearValue(ZIndexProperty);
                }

                // The strip is scrolled to a new tab while the tab has no width yet.
                if (slot.Turns && tab is ToolTabStripItem { IsSelected: true })
                    tab.BringIntoView();
            }

            at += slot.Room;
        }

        _going.Arrange(new Rect(finalSize));
        ArrangeUnderline(finalSize);
        return finalSize;
    }

    private double Along(Size size) => IsUpright ? size.Height : size.Width;

    private Rect Place(double at, double length, double thickness) =>
        IsUpright ? new Rect(0, at, thickness, length) : new Rect(at, 0, length, thickness);

    // Matches the slots with the tabs there are now.
    private void TakeStock(bool moves)
    {
        // Where motion is reduced, a tab that comes in beside others only fades in.
        bool fades = UiMotion.IsReduced(this) && UiMotion.CanFade(this) && _slots.Exists(slot => slot.IsShown);
        double at = 0;
        foreach (Slot slot in _slots)
        {
            slot.At = at;
            at += slot.Length.Value;
        }

        var slots = new List<Slot>(Children.Count);
        foreach (Control tab in Children)
        {
            // A tab that changes places is taken out and put in again, with a new control.
            Slot? slot = _slots.Find(slot => slot.Tab == tab)
                ?? _slots.Find(slot =>
                    tab.DataContext is { } item && slot.Item == item && !Children.Contains(slot.Tab!)
                );
            if (slot is null)
            {
                slot = new Slot { IsShown = tab.IsVisible, Turns = moves };
                if (fades)
                    UiMotion.FadeIn(tab, UiMotion.Normal);
            }
            else if (slot.IsShown != tab.IsVisible)
            {
                // Dock hides the tab that is dragged to another pane until it is dropped.
                slot.Turns = moves;
                slot.DropPicture();
                if (moves && !tab.IsVisible && tab.FindDescendantOfType<Panel>() is { } shown)
                    slot.Picture = DockPicture.Take(shown);
                slot.IsShown = tab.IsVisible;
            }
            else if (slot.IsShown)
            {
                // It was taken out and put in again at once.
                slot.DropPicture();
            }

            slot.Tab = tab;
            slot.Item = tab.DataContext;
            slots.Add(slot);
        }

        Slot? before = null;
        foreach (Slot slot in _slots)
        {
            if (!slots.Contains(slot))
            {
                if (!moves)
                {
                    slot.DropPicture();
                    continue;
                }

                // The tab has gone. Its gap closes where it was, but for the last one: what is around the strip closes then.
                slot.Tab = null;
                slot.IsShown = false;
                slot.Turns = Children.Count > 0;
                if (slot.Turns)
                    slot.Goal = 0;
                slots.Insert(before is null ? 0 : slots.IndexOf(before) + 1, slot);
            }

            before = slot;
        }

        at = 0;
        foreach (Slot slot in slots)
        {
            // Those that were there and change their order set off from where they are drawn.
            if (moves && _slots.Contains(slot))
                slot.Shift.Set(slot.Shift.Value + slot.At - at, slot.Shift.Velocity);
            if (!moves)
                slot.Settle();
            at += slot.Length.Value;
        }

        _slots.Clear();
        _slots.AddRange(slots);
        // What has gone is drawn from the first frame on.
        _going.InvalidateVisual();
        if (moves)
            _frames.Start();
    }

    private void ArrangeUnderline(Size finalSize)
    {
        Slot? selected = _slots.Find(slot => slot is { IsShown: true, Tab: ToolTabStripItem { IsSelected: true } });
        if (selected != _underlined)
        {
            if (_underlined is { } last && selected is not null && CanMove)
            {
                _lineShift.Set(_lineShift.Value + last.DrawnAt - selected.DrawnAt, _lineShift.Velocity);
                _lineStretch.Set(_lineStretch.Value + last.Room - selected.Room, _lineStretch.Velocity);
                _frames.Start();
            }
            else
            {
                _lineShift.Set(0);
                _lineStretch.Set(0);
            }

            _underlined = selected;
        }

        _underline.Arrange(
            selected is null
                ? default
                : new Rect(
                    selected.DrawnAt + _lineShift.Value,
                    finalSize.Height - UnderlineHeight,
                    Math.Max(0, selected.Room + _lineStretch.Value),
                    UnderlineHeight
                )
        );
    }

    // Dock has moved a tab with its render transform: the one that is dragged, which stays at the pointer, or one that makes
    // way for it, which slides there. All of them go back at once as the drag ends, just before the tabs change places, and
    // from there the way that is left is each tab's way to its new place.
    private static void OnTransformChanged(Control tab, AvaloniaPropertyChangedEventArgs e)
    {
        if (
            tab.GetVisualParent() is not ToolTabsPanel panel
            || panel._slots.Find(slot => slot.Tab == tab) is not { } slot
        )
            return;

        double from = panel.OffsetOf(e.OldValue);
        double to = panel.OffsetOf(e.NewValue);
        if (from == to)
            return;

        slot.Pulled = to;
        bool isDragged = tab.Classes.Contains(":dragging");
        if (panel.CanMove && !(isDragged && to != 0))
        {
            slot.Shift.Set(slot.Shift.Value + from - to, slot.Shift.Velocity);
            slot.AwaitsLayout = to == 0;
            slot.IsOnTop = isDragged;
            panel._frames.Start();
        }

        panel.InvalidateArrange();
    }

    private double OffsetOf(object? transform) =>
        transform is ITransform { Value: var matrix }
            ? IsUpright
                ? matrix.M32
                : matrix.M31
            : 0;

    // Before the strip makes and drops the tabs' controls for the change, so that they can still be drawn.
    private void OnTabsChanging(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_strip is null)
            return;

        if (_strip is ToolTabStrip { ItemsView.Count: 0 })
        {
            // The pane goes with its last tab. Dock has hidden what is around the tool by now.
            if (
                this.FindAncestorOfType<ToolControl>() is { } tool
                && tool.FindAncestorOfType<ToolDockControl>() is { } dock
                && dock.GetVisualAncestors().OfType<IDockPictureKeeper>().FirstOrDefault()
                    is { WantsPicture: true } keeper
                && DockPicture.Take(tool) is { } picture
            )
            {
                keeper.KeepPicture(picture, tool.TranslatePoint(default, dock) ?? default);
            }

            return;
        }

        if (!CanMove || e is not { Action: NotifyCollectionChangedAction.Remove, OldItems: { } gone })
            return;

        for (int i = e.OldStartingIndex; i < e.OldStartingIndex + gone.Count && i < Children.Count; i++)
        {
            if (_slots.Find(slot => slot.Tab == Children[i]) is not { IsShown: true } slot)
                continue;

            slot.DropPicture();
            slot.Picture = DockPicture.Take(Children[i]);
        }
    }

    private bool Step(TimeSpan elapsed)
    {
        bool still = !CanMove;
        bool turns = false;
        foreach (Slot slot in _slots.ToArray())
        {
            turns |= slot.Turns;
            if (still)
                slot.Settle();
            else
                slot.Step(elapsed);

            if (slot is { IsShown: false, Turns: false } && Children.Count > 0)
            {
                slot.DropPicture();
                if (slot.Tab is null)
                    _slots.Remove(slot);
            }
        }

        _lineShift.Step(0, elapsed);
        _lineStretch.Step(0, elapsed);
        if (still)
        {
            _lineShift.Set(0);
            _lineStretch.Set(0);
        }

        if (turns)
        {
            InvalidateMeasure();
            _going.InvalidateVisual();
        }
        else
        {
            InvalidateArrange();
        }

        return !_slots.Exists(slot => slot.IsMoving) && !IsUnderway(_lineShift) && !IsUnderway(_lineStretch);
    }

    private static bool IsUnderway(MotionSpring spring) => spring.Value != 0 || spring.Velocity != 0;

    // Draws the tabs that are going, as they were.
    private sealed class GoingTabs : Control
    {
        private readonly ToolTabsPanel _panel;

        public GoingTabs(ToolTabsPanel panel)
        {
            _panel = panel;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context)
        {
            foreach (Slot slot in _panel._slots)
            {
                if (slot is not { IsShown: false, Picture: { } picture })
                    continue;

                double left = Math.Clamp(slot.Room / Math.Max(1, _panel.Along(picture.Size)), 0, 1);
                Rect room = _panel.Place(slot.At, slot.Room, _panel._thickness);
                using (context.PushClip(room))
                using (context.PushOpacity(left * left))
                    DockPicture.Draw(context, picture, room.Position);
            }
        }
    }

    // The room of one tab.
    private sealed class Slot
    {
        public MotionSpring Length;

        // What is left of the tab's way to its place.
        public MotionSpring Shift;

        // Null once the tab has gone.
        public Control? Tab { get; set; }

        public object? Item { get; set; }

        public bool IsShown { get; set; }

        // The length that the tab needs, or none for one that is going.
        public double Goal { get; set; }

        // Whether the slot is opening or closing.
        public bool Turns { get; set; }

        public double At { get; set; }

        public double Room { get; set; }

        // How far Dock has moved the tab in a drag.
        public double Pulled { get; set; }

        // Whether Dock has let go of the tab, as at the end of a drag. The tabs may change places right after that, so it stays
        // where it is drawn until they are laid out.
        public bool AwaitsLayout { get; set; }

        // Whether the tab was dropped here and slides over the others.
        public bool IsOnTop { get; set; }

        public RenderTargetBitmap? Picture { get; set; }

        public double DrawnAt => At + Pulled + Shift.Value;

        public bool IsMoving => Turns || IsUnderway(Shift);

        public void Step(TimeSpan elapsed)
        {
            if (Turns && Length.Step(Goal, elapsed))
                Turns = false;
            if (IsUnderway(Shift) && !AwaitsLayout)
                Shift.Step(0, elapsed);
        }

        public void Settle()
        {
            Length.Set(Goal);
            Shift.Set(0);
            Turns = false;
        }

        public void DropPicture()
        {
            Picture?.Dispose();
            Picture = null;
        }
    }
}
