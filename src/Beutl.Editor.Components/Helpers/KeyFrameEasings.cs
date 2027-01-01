using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// The easings of some lines, each of which is between two keyframes and kept with the later one. The menus of the keyframes and the
// list of easings change all of them together, in one step of the history, and each gets an easing of its own.
internal sealed class KeyFrameEasings
{
    private const double MenuIconSize = 16;

    // The list with the settings of a spline, which is the tallest that it gets.
    private static readonly Size s_listSize = new(EasingPicker.UsualWidth + 18, 250);

    private readonly IKeyFrame[] _keyFrames;
    private readonly IServiceProvider _editor;
    private readonly HistoryManager _history;
    private readonly LibraryService _library;
    private readonly Func<bool> _canEdit;
    private readonly Action? _edited;

    // edited is told of each change, also of those of a drag that goes on.
    public KeyFrameEasings(IKeyFrame[] keyFrames, IServiceProvider editor, Func<bool> canEdit, Action? edited = null)
    {
        _keyFrames = keyFrames;
        _editor = editor;
        _history = editor.GetRequiredService<HistoryManager>();
        _library = editor.GetRequiredService<LibraryService>();
        _canEdit = canEdit;
        _edited = edited;
    }

    // The later keyframes of the lines.
    public IReadOnlyList<IKeyFrame> KeyFrames => _keyFrames;

    // The lines that the selected keyframes stand for: those between neighbours that are both selected. One without a selected
    // neighbour stands for the line to the next keyframe, and the last one for the line to itself. keyFrames are in the order of time.
    public static IKeyFrame[] FindLines(IReadOnlyList<IKeyFrame> keyFrames, Predicate<IKeyFrame> isSelected)
    {
        var lines = new List<IKeyFrame>();
        for (int i = 0; i < keyFrames.Count; i++)
        {
            if (!isSelected(keyFrames[i])) continue;

            bool isLast = i == keyFrames.Count - 1;
            bool followsSelected = i > 0 && isSelected(keyFrames[i - 1]);
            if (!isLast && (!followsSelected || isSelected(keyFrames[i + 1]))) lines.Add(keyFrames[i + 1]);
            else if (isLast && i > 0 && !followsSelected) lines.Add(keyFrames[i]);
        }

        return [.. lines];
    }

    public static IKeyFrame[] FindLines(IReadOnlyList<IKeyFrame> keyFrames, IKeyFrame selected)
        => FindLines(keyFrames, keyFrame => ReferenceEquals(keyFrame, selected));

    // Null without a line, and for several that have different easings.
    public static Easing? FindCommon(IReadOnlyList<IKeyFrame> keyFrames)
        => keyFrames.Count > 0 && keyFrames[0].Easing.Value is var first && keyFrames.All(other => IsSame(first, other.Easing.Value))
            ? first
            : null;

    // For a menu that ends with them and is there before its keyframe is known.
    public static void ReplaceItems(FAMenuFlyout menu, FAMenuFlyoutItem[] items)
    {
        int start = menu.Items.IndexOf(menu.Items.OfType<FAMenuFlyoutSeparator>().Last()) + 1;
        while (menu.Items.Count > start)
            menu.Items.RemoveAt(menu.Items.Count - 1);
        foreach (FAMenuFlyoutItem item in items)
            menu.Items.Add(item);
    }

    private static bool IsSame(Easing first, Easing second)
        => first.ValuesEqual(second) || (EasingFamilies.IsLinear(first) && EasingFamilies.IsLinear(second));

    // The ones that one click takes, and the one that opens the list of all. The ways keep what kind of curve there is.
    public FAMenuFlyoutItem[] CreateMenuItems(bool isEnabled, Action openList)
    {
        Easing? common = FindCommon(_keyFrames);
        FARadioMenuFlyoutItem[] choices =
        [
            CreateChoice(EasingItems.GetName(new LinearEasing(), _library), _ => new LinearEasing(), EasingFamilies.IsLinear),
            .. EasingFamilies.Ways.Select(way => CreateChoice(
                EasingFamilies.GetName(way),
                easing => EasingFamilies.WithWay(easing, way),
                easing => EasingFamilies.Find(easing.GetType())?.Way == way)),
        ];
        var more = new FAMenuFlyoutItem { Text = Strings.Easing_More, IsEnabled = isEnabled };
        if (common is not null && !choices.Any(choice => choice.IsChecked))
            ItemDetail.SetText(more, EasingItems.GetName(common, _library));
        // At the click the menu is still open.
        more.Click += (_, _) => Dispatcher.UIThread.Post(openList);
        return [.. choices, more];

        FARadioMenuFlyoutItem CreateChoice(string name, Func<Easing?, Easing> create, Func<Easing, bool> isTaken)
        {
            bool isCurrent = _keyFrames.Length > 0 && _keyFrames.All(keyFrame => isTaken(keyFrame.Easing.Value));
            var item = new FARadioMenuFlyoutItem
            {
                Text = name,
                GroupName = nameof(KeyFrameEasings),
                IsChecked = isCurrent,
                IsEnabled = isEnabled,
                IconSource = new FAPathIconSource { Data = EasingGraph.CreateIcon(create(common), MenuIconSize, strokeThickness: 1.5) },
            };
            item.Click += (_, _) =>
            {
                if (!isCurrent) Set(create);
            };
            return item;
        }
    }

    // Opens the list, which stays open while easings are tried.
    public Flyout ShowList(Control target, PlacementMode placement) => ShowList(target, new Flyout { Placement = placement });

    // Opens it above or below a place, to the left or the right, wherever it hides the least of the lines. All are in target.
    public Flyout ShowList(Control target, Rect place, IReadOnlyList<IReadOnlyList<Point>> lines)
    {
        (PopupAnchor anchor, PopupGravity gravity) = FindCorner(target, place, lines);
        var window = new Flyout { Placement = PlacementMode.AnchorAndGravity, PlacementAnchor = anchor, PlacementGravity = gravity };
        // To a popup, one without a width is none.
        window.Popup.PlacementRect = place.WithWidth(Math.Max(place.Width, 1));
        return ShowList(target, window);
    }

    private static (PopupAnchor Anchor, PopupGravity Gravity) FindCorner(
        Control target, Rect place, IReadOnlyList<IReadOnlyList<Point>> lines)
    {
        Rect? window = TopLevel.GetTopLevel(target) is { } topLevel && topLevel.TranslatePoint(default, target) is { } origin
            ? new Rect(origin, topLevel.ClientSize)
            : null;
        ReadOnlySpan<(PopupAnchor Anchor, PopupGravity Gravity, Point Corner)> corners =
        [
            (PopupAnchor.BottomLeft, PopupGravity.BottomRight, place.BottomLeft),
            (PopupAnchor.BottomRight, PopupGravity.BottomLeft, place.BottomRight - new Point(s_listSize.Width, 0)),
            (PopupAnchor.TopLeft, PopupGravity.TopRight, place.TopLeft - new Point(0, s_listSize.Height)),
            (PopupAnchor.TopRight, PopupGravity.TopLeft, place.TopRight - new Point(s_listSize.Width, s_listSize.Height)),
        ];
        (PopupAnchor, PopupGravity) best = default;
        double least = double.PositiveInfinity;
        foreach ((PopupAnchor anchor, PopupGravity gravity, Point corner) in corners)
        {
            var list = new Rect(corner, s_listSize);
            double hidden = lines.Sum(line => DrawnLine.MeasureInside(line, list));
            // One that does not fit would be moved over what it is beside.
            if (window is { } area && area.Intersect(list) is var shown)
                hidden += ((list.Width - shown.Width) + (list.Height - shown.Height)) * 10;
            if (hidden >= least) continue;

            least = hidden;
            best = (anchor, gravity);
        }

        return best;
    }

    private Flyout ShowList(Control target, Flyout window)
    {
        var picker = new EasingPicker
        {
            Items = EasingItems.CreateEditorItems(typeof(Easing), _library),
            Width = EasingPicker.UsualWidth,
        };
        var subscriptions = new CompositeDisposable { Connect(picker) };
        window.Content = picker;
        window.Closed += (_, _) => subscriptions.Dispose();
        // Nothing is left to change when a keyframe is taken away meanwhile.
        EventHandler<HierarchyAttachmentEventArgs> removed = (_, _) => window.Hide();
        foreach (IKeyFrame keyFrame in _keyFrames)
        {
            keyFrame.DetachedFromHierarchy += removed;
            subscriptions.Add(Disposable.Create(() => keyFrame.DetachedFromHierarchy -= removed));
        }

        if (target.IsAttachedToVisualTree()) window.ShowAt(target);
        else subscriptions.Dispose();
        return window;
    }

    // Lets picker show and change them until it is disposed. A drag of a handle or of a number shows while it goes on.
    public IDisposable Connect(EasingPicker picker) => new Connection(this, picker);

    private bool CanEdit()
        => _keyFrames.Length > 0 && _canEdit() && _keyFrames.All(keyFrame => keyFrame.HierarchicalParent is not null);

    private void Set(Func<Easing?, Easing> create)
    {
        if (!CanEdit()) return;

        _history.ExecuteInTransaction(() =>
        {
            foreach (IKeyFrame keyFrame in _keyFrames)
                keyFrame.Easing.Value = create(keyFrame.Easing.Value);
        }, CommandNames.ChangeEasing);
        OnEdited();
    }

    // The history drops the cached frames only once a change is complete.
    private void OnEdited()
    {
        if (_editor.GetService<IFrameCacheInvalidator>() is { } frames)
        {
            foreach (Element element in _keyFrames.Select(keyFrame => keyFrame.FindHierarchicalParent<Element>()).OfType<Element>().Distinct())
                frames.Invalidate(element.Range);
        }

        _edited?.Invoke();
    }

    private sealed class Connection : IDisposable
    {
        private readonly KeyFrameEasings _easings;
        private readonly EasingPicker _picker;
        private readonly CompositeDisposable _subscriptions = [];
        private EditSession? _preview;
        private IDisposable? _escape;
        private bool _isWriting;

        public Connection(KeyFrameEasings easings, EasingPicker picker)
        {
            _easings = easings;
            _picker = picker;
            picker.ValueChanged += OnPreviewed;
            picker.ValueConfirmed += OnConfirmed;
            // An undo and an edit from somewhere else show, too, also where they change the values of an easing that stays.
            foreach (IKeyFrame keyFrame in easings._keyFrames)
                _subscriptions.Add(keyFrame.Easing.GetObservable().Select(ObserveValues).Switch().Skip(1).Subscribe(_ => Show()));
            Show();
        }

        private HistoryManager History => _easings._history;

        // What a drag has reached by then stays.
        public void Dispose()
        {
            _picker.ValueChanged -= OnPreviewed;
            _picker.ValueConfirmed -= OnConfirmed;
            _subscriptions.Dispose();
            _picker.StopDrag();
            EndPreview(keeps: true);
        }

        private static IObservable<Easing> ObserveValues(Easing easing)
            => Observable.FromEventPattern(handler => easing.Changed += handler, handler => easing.Changed -= handler)
                .Select(_ => easing).StartWith(easing);

        private void Show()
        {
            if (!_isWriting) _picker.Value = FindCommon(_easings._keyFrames);
        }

        // The events of a popup go on to what it belongs to, so both stop here.
        private void OnPreviewed(object? sender, PropertyEditorValueChangedEventArgs e)
        {
            e.Handled = true;
            if (e is not PropertyEditorValueChangedEventArgs<Easing?> { NewValue: { } easing }) return;

            if (TryBeginPreview() is { } preview)
            {
                using (preview.Enter())
                    Write(easing);
                _easings.OnEdited();
            }
            else
            {
                Show();
            }
        }

        private void OnConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
        {
            e.Handled = true;
            if (e is not PropertyEditorValueChangedEventArgs<Easing?> { NewValue: { } easing } args) return;

            // A drag that ends where it began tells of the same easing twice.
            bool isChanged = !ReferenceEquals(easing, args.OldValue);
            if (_preview is { IsOpen: true } preview)
            {
                if (isChanged)
                {
                    using (preview.Enter())
                        Write(easing);
                }

                EndPreview(keeps: isChanged);
            }
            else if (isChanged && _easings.CanEdit())
            {
                History.ExecuteInTransaction(() => Write(easing), CommandNames.ChangeEasing);
            }

            Show();
            _easings.OnEdited();
        }

        // The first one takes what the picker holds, which it goes on with while a handle is dragged.
        private void Write(Easing easing)
        {
            _isWriting = true;
            try
            {
                IKeyFrame[] keyFrames = _easings._keyFrames;
                for (int i = 0; i < keyFrames.Length; i++)
                    keyFrames[i].Easing.Value = i == 0 ? easing : easing.Copy();
            }
            finally
            {
                _isWriting = false;
            }
        }

        // Null while the keyframes cannot be edited, or something else is being dragged.
        private EditSession? TryBeginPreview()
        {
            if (!_easings.CanEdit()) return null;
            if (_preview is { IsOpen: true } open) return open;

            History.FlushPendingMutations();
            if (History.IsEditing) return null;

            _preview = History.BeginYieldingEdit(CommandNames.ChangeEasing);
            _preview.CancelRequested = CancelPreview;
            // Before the window of the list, which Escape closes otherwise.
            _escape = InputElement.KeyDownEvent.AddClassHandler<InputElement>((_, e) =>
            {
                if (e.Key != Key.Escape || e.Handled) return;

                e.Handled = true;
                CancelPreview();
            }, RoutingStrategies.Tunnel);
            return _preview;
        }

        private void CancelPreview()
        {
            _picker.StopDrag();
            EndPreview(keeps: false);
            _easings.OnEdited();
        }

        private void EndPreview(bool keeps)
        {
            if (_preview is not { } preview) return;

            _preview = null;
            _escape?.Dispose();
            _escape = null;
            preview.CancelRequested = null;
            if (!preview.IsOpen) return;

            if (keeps) preview.Complete();
            else preview.Cancel();
        }
    }
}
