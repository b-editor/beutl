using Avalonia;
using Avalonia.Controls;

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
// when first attached stay put.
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

    private static readonly AttachedProperty<Tracker?> TrackerProperty =
        AvaloniaProperty.RegisterAttached<Visual, Tracker?>("Tracker", typeof(RevealMotion));

    static RevealMotion()
    {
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
                    UiMotion.Reveal(_owner, duration);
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
