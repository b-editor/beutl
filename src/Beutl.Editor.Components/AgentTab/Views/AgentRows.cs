using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

/// <summary>
/// Lists the rows of the agent's timeline, of a turn or of a group of tools, and moves them as the list changes.
/// </summary>
/// <remarks>
/// <para>
/// Rows that come in rise out of the row above them and fade in. Rows that go fade out as the rest closes up. Rows that take
/// the place of others fade in over them as the difference between their heights closes. All of it is layout, so the rest of
/// the timeline and its scroll offset go along in every frame, and it follows the same spring as <see cref="SmoothHeight"/>
/// and <see cref="RevealHost"/>, so what opens and what closes by as much leaves the rest where it is. Where motion is
/// reduced, a row that comes in still fades in, at its full height; one that goes is gone at once.
/// </para>
/// <para>
/// A row that goes over to another list of the same timeline in one update, as the reply does when its turn ends, stays the
/// same control and takes its room along: building it again would lay its text out again, and for Markdown a moment later. One
/// that was still coming in goes on doing so.
/// </para>
/// </remarks>
internal sealed class AgentRows : Panel
{
    public static readonly StyledProperty<IReadOnlyList<object>?> ItemsSourceProperty = AvaloniaProperty.Register<
        AgentRows,
        IReadOnlyList<object>?
    >(nameof(ItemsSource));

    public static readonly StyledProperty<double> SpacingProperty = StackPanel.SpacingProperty.AddOwner<AgentRows>();

    /// <summary>Whether items that all give way to others, as those of another thread do, do so at once.</summary>
    public static readonly StyledProperty<bool> ReplacesAtOnceProperty = AvaloniaProperty.Register<AgentRows, bool>(
        nameof(ReplacesAtOnce)
    );

    private static readonly TimeSpan s_fadeIn = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan s_fadeOut = TimeSpan.FromMilliseconds(120);

    private readonly List<Run> _runs = [];
    private INotifyCollectionChanged? _source;
    private bool _laidOut;
    private bool _awaitsFrame;
    private TimeSpan? _lastFrame;

    public IReadOnlyList<object>? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    public bool ReplacesAtOnce
    {
        get => GetValue(ReplacesAtOnceProperty);
        set => SetValue(ReplacesAtOnceProperty, value);
    }

    /// <summary>Raised in the layout in which all items gave way to others at once: see <see cref="ReplacesAtOnce"/>.</summary>
    public event Action? Replaced;

    // Height changes show at once while nobody has seen the list, or can see it now, and where motion is
    // reduced; a row that comes in still fades there, as UiMotion promises.
    private bool CanMove => _laidOut && UiMotion.CanMove(this);

    private bool CanFade => _laidOut && UiMotion.CanFade(this);

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        Connect();
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        Disconnect();
        base.OnDetachedFromLogicalTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            Disconnect();
            if (((ILogical)this).IsAttachedToLogicalTree)
                Connect();
        }
        else if (change.Property == SpacingProperty)
        {
            InvalidateMeasure();
        }
    }

    private void Connect()
    {
        _source = ItemsSource as INotifyCollectionChanged;
        _source?.CollectionChanged += OnItemsChanged;
        TakeItems();
    }

    private void Disconnect()
    {
        _source?.CollectionChanged -= OnItemsChanged;
        _source = null;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                Insert(e.NewStartingIndex, e.NewItems!);
                break;
            case NotifyCollectionChangedAction.Remove:
                Remove(e.OldStartingIndex, e.OldItems!.Count);
                break;
            case NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move:
                Remove(e.OldStartingIndex, e.OldItems!.Count);
                Insert(e.NewStartingIndex, e.NewItems!);
                break;
            default:
                TakeItems();
                break;
        }

        InvalidateMeasure();
    }

    // Shows the items as they are now, and keeps the rows of those that it has already: the list may have changed while it was
    // out of its window, as it does when the agent works behind another tab.
    private void TakeItems()
    {
        _laidOut = false;
        Settle();
        IReadOnlyList<object> items = ItemsSource ?? [];
        int start = 0;
        while (start < _runs.Count && start < items.Count && Item(start) == items[start])
            start++;
        int oldEnd = _runs.Count;
        int newEnd = items.Count;
        while (oldEnd > start && newEnd > start && Item(oldEnd - 1) == items[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }

        Remove(start, oldEnd - start);
        for (int i = start; i < newEnd; i++)
            Insert(i, items[i]);
        InvalidateMeasure();

        // At rest, each run is a row.
        object Item(int index) => _runs[index].Rows[0].Item;
    }

    // Ends whatever is on its way.
    private void Settle()
    {
        Row[] rows = [.. _runs.SelectMany(run => run.Rows)];
        foreach (Row row in _runs.SelectMany(run => run.Leaving).ToArray())
            Drop(row);
        _runs.Clear();
        foreach (Row row in rows)
        {
            row.Show();
            _runs.Add(new Run(row));
        }
    }

    private AgentRow Build(object item) =>
        new() { DataContext = item, Child = this.FindDataTemplate(item)?.Build(item) };

    private void Insert(int index, System.Collections.IList items)
    {
        foreach (object item in items)
            Insert(index++, item);
    }

    private void Insert(int index, object item)
    {
        Room room = default;
        Row? taken = Timeline?.LeavingRows.GetValueOrDefault(item)?.Release(item, out room);
        Row row = taken ?? new Row(item, Build(item));
        bool rests =
            taken is { IsNew: false } && Math.Abs(room.Height - row.Height) < 0.01 && Math.Abs(room.Speed) < 0.01;
        bool moves = !rests && CanMove;
        int at = FindRun(index, moves, out int offset);
        Run? run = at < _runs.Count ? _runs[at] : null;
        if (moves)
            row.FadeIn(inPlace: run is { IsFresh: true, Leaving.Count: > 0 });
        else if (!rests && CanFade)
            // Where motion is reduced the room is already its own: the row fades in where it lands.
            row.FadeIn(inPlace: false);
        else if (taken is { IsComingIn: true })
            // At rest but still coming in: its fade goes on here, so Show() would jump it to full opacity.
            row.View.IsHitTestVisible = true;
        else
            row.Show();

        if (run is not null && offset > 0 && offset < run.Rows.Count && moves && !run.Moves)
        {
            // The rows around it stay as they are.
            _runs.Insert(++at, run.SplitAt(offset));
            run = null;
        }

        if (run is null || (offset == 0 && !(moves && run.IsFresh)))
        {
            run = new Run(row) { Moves = moves };
            _runs.Insert(at, run);
        }
        else
        {
            run.Rows.Insert(offset, row);
        }

        run.Add(moves ? room : new Room(row.Height, 0, row.Height, IsMoving: false));
        run.IsFresh |= moves;
        AddView(row);
    }

    // The run to put a row in, or before with an offset of 0: one that has changed in the same update, for rows that come and
    // go together to move as one, else the one around the position, else the first one past it.
    private int FindRun(int index, bool moves, out int offset)
    {
        int first = 0;
        if (moves)
        {
            for (int i = 0; i < _runs.Count && first <= index; i++)
            {
                offset = index - first;
                if (_runs[i].IsFresh && offset <= _runs[i].Rows.Count)
                    return i;
                first += _runs[i].Rows.Count;
            }
        }

        first = 0;
        int at = 0;
        while (at < _runs.Count && first + _runs[at].Rows.Count <= index)
            first += _runs[at++].Rows.Count;
        offset = index - first;
        // A row that comes over at rest goes above what closes where it left.
        while (!moves && offset == 0 && at > 0 && _runs[at - 1] is { IsFresh: true, Rows.Count: 0 })
            at--;
        return at;
    }

    private void Remove(int index, int count)
    {
        for (int i = index + count - 1; i >= index; i--)
            Remove(i);
    }

    private void Remove(int index)
    {
        int at = 0,
            first = 0;
        while (first + _runs[at].Rows.Count <= index)
            first += _runs[at++].Rows.Count;

        Run run = _runs[at];
        int offset = index - first;
        Row row = run.Rows[offset];
        if (!CanMove)
        {
            // The room closes at once, but the row stays as leaving until the next frame, so a list it
            // goes over to in the same update can take the same row at its full opacity, as with motion.
            row.Top = run.Rows.Take(offset).Sum(other => other.Height);
            run.Rows.RemoveAt(offset);
            run.Leaving.Add(row);
            row.View.IsHitTestVisible = false;
            if (Timeline is { } owner)
                owner.LeavingRows[row.Item] = this;
            return;
        }

        if (!run.Moves && run.Rows.Count > 1)
        {
            // The others stay where they are.
            if (offset + 1 < run.Rows.Count)
                _runs.Insert(at + 1, run.SplitAt(offset + 1));
            if (offset > 0)
                _runs.Insert(++at, run = run.SplitAt(offset));
            offset = 0;
        }

        row.Top = run.Rows.Take(offset).Sum(other => other.Height);
        run.Rows.RemoveAt(offset);
        run.Leaving.Add(row);
        run.Moves = true;
        run.IsFresh = true;
        row.FadeOut();
        if (Timeline is { } timeline)
            timeline.LeavingRows[row.Item] = this;

        // What goes together closes as one, for what comes in its place to join.
        if (at + 1 < _runs.Count && _runs[at + 1] is { IsFresh: true } next && next.Rows.All(other => other.IsNew))
        {
            run.Append(next);
            _runs.RemoveAt(at + 1);
        }

        if (at > 0 && _runs[at - 1] is { IsFresh: true } previous && run.Rows.All(other => other.IsNew))
        {
            previous.Append(run);
            _runs.RemoveAt(at);
        }
    }

    // Hands over a row that is leaving to the list it now belongs to, with the room it has here: all it needs, unless it was
    // still coming in or has been leaving for a while.
    private Row? Release(object item, out Room room)
    {
        room = default;
        foreach (Run run in _runs)
        {
            if (run.Leaving.Find(row => ReferenceEquals(row.Item, item)) is not { } row)
                continue;

            double all = run.Rows.Concat(run.Leaving).Sum(other => other.Height);
            room = run.Take(all > 0 ? row.Height / all : 0);
            run.Leaving.Remove(row);
            foreach (Row other in run.Leaving.Where(other => other.Top > row.Top))
                other.Top -= row.Height;
            if (run is { Rows.Count: 0, Leaving.Count: 0 })
                _runs.Remove(run);
            Drop(row);
            InvalidateMeasure();
            return row;
        }

        return null;
    }

    // Takes the row's control out, and what else knows of the row.
    private void Drop(Row row)
    {
        Children.Remove(row.View);
        if (Timeline is { } timeline && timeline.LeavingRows.GetValueOrDefault(row.Item) == this)
            timeline.LeavingRows.Remove(row.Item);
    }

    private AgentTimelineView? Timeline => this.FindAncestorOfType<AgentTimelineView>();

    // Puts the row's control right before that of the row below it, for the keyboard to find them in the order of the rows. What
    // leaves its place to the row is above it then, and is drawn under it.
    private void AddView(Row row)
    {
        Row? below = _runs.SelectMany(run => run.Rows).SkipWhile(other => other != row).Skip(1).FirstOrDefault();
        Children.Insert(below is null ? Children.Count : Children.IndexOf(below.View), row.View);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (
            ReplacesAtOnce
            && _runs.Count > 0
            && _runs.All(run => run.IsFresh)
            && _runs.Any(run => run.Leaving.Count > 0)
        )
        {
            Settle();
            Replaced?.Invoke();
        }

        Size constraint = availableSize.WithHeight(double.PositiveInfinity);
        double scale = LayoutHelper.GetLayoutScale(this);
        double width = 0,
            total = 0;
        bool isFirst = true,
            moves = false;
        foreach (Run run in _runs)
        {
            double target = 0,
                moved = 0;
            foreach (Row row in run.Rows)
            {
                row.View.Measure(constraint);
                row.Space = isFirst ? 0 : Spacing;
                double height = row.Space + row.View.DesiredSize.Height;
                // What a row gets a moment after it has come, as a reply does its text, is part of its coming in. What changes in
                // it after that moves by itself.
                if (!row.IsComingIn)
                    moved += height - row.Height;
                row.Height = height;
                width = Math.Max(width, row.View.DesiredSize.Width);
                target += height;
                isFirst = false;
            }

            foreach (Row row in run.Leaving)
                row.View.Measure(constraint);

            run.Target = target;
            if (run.Moves)
                run.Height.Set(run.Height.Value + moved, run.Height.Velocity);
            else
                run.Height.Set(target);
            // It sets off in its second frame, as the other heights do: the first comes after what may be a slow layout.
            run.AwaitsStart |= run.Moves && !run.WasMoving;
            run.WasMoving = run.Moves;
            run.IsFresh = false;
            run.Shown = run.Height.ToPixels(target, scale);
            total += run.Shown;
            moves |= run.Moves || run.Leaving.Count > 0 || run.Rows.Any(row => row.IsFading);
        }

        if (moves)
            AwaitFrame();
        else
            _lastFrame = null;
        return new Size(width, total);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double top = 0;
        foreach (Run run in _runs)
        {
            double y = top;
            foreach (Row row in run.Rows)
            {
                Arrange(row, y + row.Space);
                y += row.Height;
            }

            // With nothing in their place, rows slide up under the one above as they close.
            double slide =
                run.Rows.Count == 0 && run.Leaving.Count > 0
                    ? run.Shown - run.Leaving.Max(row => row.Top + row.Height)
                    : 0;
            foreach (Row row in run.Leaving)
            {
                Arrange(row, top + slide + row.Top + row.Space);
                // Where motion is reduced the room it had is already closed, so a leaving row kept
                // only to hand over is not drawn over the rows that moved up.
                if (!run.Moves)
                    row.View.Clip = new RectangleGeometry(new Rect(0, 0, 0, 0));
            }

            top += run.Shown;

            void Arrange(Row row, double at)
            {
                double height = row.View.DesiredSize.Height;
                row.View.Arrange(new Rect(0, at, finalSize.Width, height));
                double from = Math.Max(top - at, 0);
                double to = Math.Min(top + run.Shown - at, height);
                // Wide enough for what a row draws past its sides.
                row.View.Clip =
                    (run.Moves || run.Leaving.Count > 0) && (from > 0 || to < height)
                        ? new RectangleGeometry(new Rect(-20, from, finalSize.Width + 40, Math.Max(to - from, 0)))
                        : null;
            }
        }

        _laidOut = true;
        return finalSize;
    }

    private void AwaitFrame()
    {
        if (_awaitsFrame || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        _awaitsFrame = true;
        topLevel.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan now)
    {
        _awaitsFrame = false;
        TimeSpan elapsed = now - (_lastFrame ?? now);
        _lastFrame = now;
        for (int i = _runs.Count - 1; i >= 0; i--)
        {
            Run run = _runs[i];
            // What has begun to move since the last layout sets off after the next.
            if (run.IsFresh && !run.WasMoving)
                continue;

            if (run.AwaitsStart)
            {
                run.AwaitsStart = false;
                continue;
            }

            foreach (Row row in run.Rows)
                row.Fade(elapsed);
            foreach (Row row in run.Leaving.ToArray())
            {
                row.Fade(elapsed);
                if (row.IsFading)
                    continue;
                run.Leaving.Remove(row);
                Drop(row);
            }

            if (run is { Moves: false, Rows.Count: 0, Leaving.Count: 0 })
            {
                _runs.RemoveAt(i);
                continue;
            }

            if (!run.Moves)
                continue;
            // One that has changed since the last layout has not arrived, whatever is left of its way until then.
            run.Moves = !run.Height.Step(run.Target, elapsed) || run.Leaving.Count > 0 || run.IsFresh;
            run.WasMoving = run.Moves;
            if (run is { Moves: false, Rows.Count: 0 })
                _runs.RemoveAt(i);
        }

        // Measuring asks for the next frame.
        InvalidateMeasure();
    }

    // Rows that move as one: those that came in or went in one update, or one that is at rest.
    private sealed class Run(Row row)
    {
        public List<Row> Rows { get; } = [row];

        // Rows that have gone from the list and still show, with where they were in the run.
        public List<Row> Leaving { get; } = [];

        public MotionSpring Height;

        // What its rows took together in the last layout, which the height goes to.
        public double Target { get; set; }

        public double Shown { get; set; }

        public bool Moves { get; set; }

        // Changed since the last layout.
        public bool IsFresh { get; set; }

        // Was moving in the last layout already.
        public bool WasMoving { get; set; }

        public bool AwaitsStart { get; set; }

        public void Add(Room room)
        {
            Height.Set(Height.Value + room.Height, Height.Velocity + room.Speed);
            Target += room.Target;
            WasMoving |= room.IsMoving;
        }

        public Room Take(double share)
        {
            var room = new Room(Height.Value * share, Height.Velocity * share, Target * share, WasMoving);
            Height.Set(Height.Value - room.Height, Height.Velocity - room.Speed);
            Target -= room.Target;
            return room;
        }

        // Leaves the rows before the offset in a run at rest, and returns the others.
        public Run SplitAt(int offset)
        {
            var rest = new Run(Rows[offset]);
            rest.Rows.AddRange(Rows.Skip(offset + 1));
            Rows.RemoveRange(offset, Rows.Count - offset);
            rest.Add(Take(Target > 0 ? rest.Rows.Sum(row => row.Height) / Target : 0));
            return rest;
        }

        public void Append(Run next)
        {
            foreach (Row row in next.Leaving)
                row.Top += Height.Value;
            Rows.AddRange(next.Rows);
            Leaving.AddRange(next.Leaving);
            Moves = IsFresh = true;
            Add(next.Take(1));
        }
    }

    // The height that rows have, how fast it changes, and where the last layout had it go.
    private readonly record struct Room(double Height, double Speed, double Target, bool IsMoving);

    private sealed class Row(object item, AgentRow view)
    {
        private TimeSpan _fading;
        private TimeSpan _duration;
        private double _from;
        private double _to = 1;
        private bool _isEven;

        public object Item { get; } = item;

        public AgentRow View { get; } = view;

        // The space above the row, and the height it takes with it.
        public double Space { get; set; }

        public double Height { get; set; }

        // Where it was in its run as it left.
        public double Top { get; set; }

        // Whether it has not been laid out yet.
        public bool IsNew => Height == 0;

        public bool IsFading { get; private set; }

        public bool IsComingIn => IsNew || (IsFading && _to > 0);

        public void Show()
        {
            IsFading = false;
            View.Opacity = 1;
            View.IsHitTestVisible = true;
        }

        // One that takes the place of others lets them go first, or the text of both would be in the way of each other.
        public void FadeIn(bool inPlace)
        {
            Fade(IsNew ? 0 : View.Opacity, 1, s_fadeIn, inPlace);
            // One that comes over from another list was leaving it.
            View.IsHitTestVisible = true;
        }

        public void FadeOut()
        {
            Fade(View.Opacity, 0, s_fadeOut);
            View.IsHitTestVisible = false;
        }

        public void Fade(TimeSpan elapsed)
        {
            if (!IsFading)
                return;

            _fading += elapsed;
            double progress = Math.Clamp(_fading / _duration, 0, 1);
            if (!_isEven)
                progress = UiMotion.Decelerate.Ease(progress);
            View.Opacity = _from + ((_to - _from) * progress);
            IsFading = _fading < _duration;
        }

        private void Fade(double from, double to, TimeSpan duration, bool isEven = false)
        {
            _from = from;
            _to = to;
            _duration = duration;
            _isEven = isEven;
            _fading = default;
            IsFading = true;
            View.Opacity = from;
        }
    }
}

/// <summary>Holds what shows an item in <see cref="AgentRows"/>.</summary>
internal sealed class AgentRow : Decorator;
