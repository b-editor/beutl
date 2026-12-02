using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Beutl.Controls;

public enum RevealMotionMode
{
    None,
    Slide,
    Fade,
    Pop,
}

// Animates a visual when its IsVisible turns from false to true while shown in a window (tool mode badges,
// shuttle speed pills, view mode switches, the content of an expander that opens). Visuals that are already visible
// when first attached stay put. Hidden by IsVisible it goes at once, or fades out first where FadesOnHide is set; driven by
// IsShown it leaves the way it came.
public static class RevealMotion
{
    public static readonly AttachedProperty<RevealMotionMode> ModeProperty =
        AvaloniaProperty.RegisterAttached<Visual, RevealMotionMode>("Mode", typeof(RevealMotion));

    // How long a reveal takes.
    public static readonly AttachedProperty<TimeSpan> DurationProperty =
        AvaloniaProperty.RegisterAttached<Visual, TimeSpan>("Duration", typeof(RevealMotion), UiMotion.Normal);

    // When true, a style-driven hide fades the visual out over UiMotion.Fast before hiding it.
    public static readonly AttachedProperty<bool> FadesOnHideProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("FadesOnHide", typeof(RevealMotion));

    // Where a Slide comes from, and goes back to when IsShown hides it: just above, or past the edge that a card over
    // something belongs to.
    public static readonly AttachedProperty<Vector> FromProperty =
        AvaloniaProperty.RegisterAttached<Visual, Vector>("From", typeof(RevealMotion), new Vector(0, -UiMotion.RevealOffset));

    // Set in place of IsVisible, for a visual with a Mode that also leaves: it fades out the way it came, quicker, and hides
    // then. Its content should stay until it has (see KeepLastConverter).
    public static readonly AttachedProperty<bool> IsShownProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("IsShown", typeof(RevealMotion), true);

    // Whether IsShown took the input away from a visual on its way out, for it to have it back.
    private static readonly AttachedProperty<bool> TakesNoInputProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("TakesNoInput", typeof(RevealMotion));

    private static readonly AttachedProperty<Tracker?> TrackerProperty =
        AvaloniaProperty.RegisterAttached<Visual, Tracker?>("Tracker", typeof(RevealMotion));

    static RevealMotion()
    {
        IsShownProperty.Changed.AddClassHandler<Visual>((visual, e) => OnIsShownChanged(visual, e.GetNewValue<bool>()));
        ModeProperty.Changed.AddClassHandler<Visual>((visual, e) =>
        {
            visual.GetValue(TrackerProperty)?.Dispose();
            RevealMotionMode mode = e.GetNewValue<RevealMotionMode>();
            visual.SetValue(TrackerProperty, mode != RevealMotionMode.None ? new Tracker(visual, mode) : null);
        });
    }

    public static RevealMotionMode GetMode(Visual visual) => visual.GetValue(ModeProperty);

    public static void SetMode(Visual visual, RevealMotionMode value) => visual.SetValue(ModeProperty, value);

    public static TimeSpan GetDuration(Visual visual) => visual.GetValue(DurationProperty);

    public static void SetDuration(Visual visual, TimeSpan value) => visual.SetValue(DurationProperty, value);

    public static bool GetFadesOnHide(Visual visual) => visual.GetValue(FadesOnHideProperty);

    public static void SetFadesOnHide(Visual visual, bool value) => visual.SetValue(FadesOnHideProperty, value);

    public static Vector GetFrom(Visual visual) => visual.GetValue(FromProperty);

    public static void SetFrom(Visual visual, Vector value) => visual.SetValue(FromProperty, value);

    public static bool GetIsShown(Visual visual) => visual.GetValue(IsShownProperty);

    public static void SetIsShown(Visual visual, bool value) => visual.SetValue(IsShownProperty, value);

    private static void OnIsShownChanged(Visual visual, bool shown)
    {
        if (shown)
        {
            GiveInputBack(visual);
            // Still on its way out, it comes back from where it is; hidden, its tracker reveals it.
            if (visual.IsVisible)
                UiMotion.Return(visual, GetDuration(visual));
            else
                visual.IsVisible = true;
        }
        else if (GetMode(visual) == RevealMotionMode.None || TopLevel.GetTopLevel(visual) is null || !visual.IsEffectivelyVisible)
        {
            visual.IsVisible = false;
        }
        else
        {
            Vector to = GetMode(visual) == RevealMotionMode.Slide ? GetFrom(visual) : default;
            // A second click should not press what the first one made go.
            if (visual is InputElement { IsHitTestVisible: true } input)
            {
                input.IsHitTestVisible = false;
                input.SetValue(TakesNoInputProperty, true);
            }

            // Hiding it settles its opacity.
            UiMotion.Leave(visual, to, UiMotion.Fast, () => visual.IsVisible = false);
        }
    }

    private static void GiveInputBack(Visual visual)
    {
        if (visual is not InputElement input || !input.GetValue(TakesNoInputProperty)) return;

        input.ClearValue(TakesNoInputProperty);
        input.IsHitTestVisible = true;
    }

    private sealed class Tracker : IDisposable
    {
        private readonly Visual _owner;
        private readonly RevealMotionMode _mode;
        private bool _attached;
        private bool _hiding;
        private bool _suppressVisibilityChange;

        public Tracker(Visual owner, RevealMotionMode mode)
        {
            _owner = owner;
            _mode = mode;
            _attached = TopLevel.GetTopLevel(_owner) is not null;
            _owner.PropertyChanged += OnPropertyChanged;
            _owner.AttachedToVisualTree += OnAttached;
            _owner.DetachedFromVisualTree += OnDetached;
        }

        public void Dispose()
        {
            Settle();
            _owner.PropertyChanged -= OnPropertyChanged;
            _owner.AttachedToVisualTree -= OnAttached;
            _owner.DetachedFromVisualTree -= OnDetached;
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            _attached = TopLevel.GetTopLevel(_owner) is not null;
        }

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            _attached = false;
            Settle();
            // One that was on its way out has left.
            if (!GetIsShown(_owner)) _owner.IsVisible = false;
        }

        private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != Visual.IsVisibleProperty || _suppressVisibilityChange)
                return;

            bool visible = e.GetNewValue<bool>();
            if (!visible)
            {
                if (!_hiding && GetFadesOnHide(_owner) && _attached && TopLevel.GetTopLevel(_owner) is not null)
                {
                    _hiding = true;
                    _suppressVisibilityChange = true;
                    try
                    {
                        _owner.SetCurrentValue(Visual.IsVisibleProperty, true);
                    }
                    finally
                    {
                        _suppressVisibilityChange = false;
                    }
                    UiMotion.FadeOut(_owner, UiMotion.Fast, () =>
                    {
                        if (!_hiding) return;
                        _hiding = false;
                        _suppressVisibilityChange = true;
                        try
                        {
                            _owner.ClearValue(Visual.IsVisibleProperty);
                            _owner.Opacity = 1;
                        }
                        finally
                        {
                            _suppressVisibilityChange = false;
                        }
                    });
                    return;
                }
                Settle();
                return;
            }

            if (_hiding)
            {
                _hiding = false;
                _suppressVisibilityChange = true;
                try
                {
                    _owner.ClearValue(Visual.IsVisibleProperty);
                }
                finally
                {
                    _suppressVisibilityChange = false;
                }
            }

            if (!_attached || TopLevel.GetTopLevel(_owner) is null)
                return;

            TimeSpan duration = GetDuration(_owner);
            switch (_mode)
            {
                case RevealMotionMode.Slide:
                    UiMotion.Reveal(_owner, GetFrom(_owner), duration);
                    break;
                case RevealMotionMode.Fade:
                    UiMotion.FadeIn(_owner, duration);
                    break;
                case RevealMotionMode.Pop:
                    UiMotion.Pop(_owner, duration);
                    break;
            }
        }

        // Stops a reveal and leaves the visual fully opaque.
        private void Settle()
        {
            if (_hiding)
            {
                _hiding = false;
                _suppressVisibilityChange = true;
                try
                {
                    _owner.ClearValue(Visual.IsVisibleProperty);
                }
                finally
                {
                    _suppressVisibilityChange = false;
                }
            }
            UiMotion.Cancel(_owner);
            if (_owner.Opacity < 1)
                _owner.Opacity = 1;
        }
    }
}
