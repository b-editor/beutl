using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;

namespace Beutl.Controls;

// Shows a list, or in its place the page that one of its rows opens. The page comes in from the right and pushes the list
// out to the left; closing it pushes the list back in. The first child is the list and the second the page.
//
// The compositor moves both, so the push runs on while the UI thread lays out what the page loads.
public sealed partial class DrillDownPanel : Panel
{
    public static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(400);

    private const string TranslationKey = "Translation";

    private bool _moving;

    public DrillDownPanel()
    {
        ClipToBounds = true;
    }

    [GeneratedStyledProperty]
    public partial bool IsPageOpen { get; set; }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        Settle();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        // The composition visuals are new in each window.
        Place();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_moving)
            Finish();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPageOpenProperty)
        {
            if (IsInitialized)
                Switch();
        }
        else if (
            change.Property == BoundsProperty
            && change.GetOldValue<Rect>().Width != change.GetNewValue<Rect>().Width
        )
        {
            // A push on its way was for the old width.
            if (_moving)
                Finish();
            else
                Place();
        }
    }

    private void Switch()
    {
        if (Children is not [Control list, Control page])
            return;

        (Control shown, Control left) = IsPageOpen ? (page, list) : (list, page);
        // A push turned back halfway goes on from where both are. Otherwise what comes in has to wait at its edge.
        // Where motion is reduced the two swap at once.
        if (
            !UiMotion.CanMove(this)
            || TopLevel.GetTopLevel(this) is not { } topLevel
            || ElementComposition.GetElementVisual(shown) is not { } incoming
            || ElementComposition.GetElementVisual(left) is not { } outgoing
            || (!_moving && incoming.Translation == default)
        )
        {
            Settle();
            return;
        }

        shown.IsVisible = true;
        // Only what comes in takes input while both are in view. Hiding the other would take the focus out of it only then.
        shown.IsHitTestVisible = true;
        left.IsHitTestVisible = false;
        if (left.IsKeyboardFocusWithin)
            topLevel.FocusManager?.Focus(null);
        Move(incoming, default);
        Move(outgoing, Edge(left));
        _moving = true;
        UiMotion.Run(this, Duration, static _ => { }, Settle);
    }

    // Where a child is while the other is shown: the list past the left edge and the page past the right one.
    private Vector3D Edge(Control child) =>
        new(ReferenceEquals(child, Children[0]) ? -Bounds.Width : Bounds.Width, 0, 0);

    // Moves the visual from where it is.
    private static void Move(CompositionVisual visual, Vector3D to)
    {
        Vector3DKeyFrameAnimation animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
        animation.InsertKeyFrame(1, to, UiMotion.Glide);
        animation.Duration = Duration;
        // The compositor gets the animation in place of this value, which is where the visual is from now on.
        visual.Translation = to;
        visual.StartAnimation(TranslationKey, animation);
    }

    private void Finish()
    {
        UiMotion.Cancel(this);
        Settle();
    }

    private void Settle()
    {
        _moving = false;
        for (int i = 0; i < Children.Count; i++)
        {
            Children[i].IsVisible = i == (IsPageOpen ? 1 : 0);
            Children[i].IsHitTestVisible = true;
        }

        Place();
    }

    // Puts the one shown in place and the other at its edge, ready to come in: an animation shows its start only from the
    // frame after its first, so one that also set the start would flash what comes in at its end.
    private void Place()
    {
        if (_moving)
            return;

        foreach (Control child in Children)
        {
            if (ElementComposition.GetElementVisual(child) is not { } visual)
                continue;

            Vector3D at = child.IsVisible ? default : Edge(child);
            // Only a value that differs is sent, and one has to be: an animation on its way to the same place ends with it.
            if (visual.Translation == at)
                visual.Translation = at + new Vector3D(1, 0, 0);
            visual.Translation = at;
        }
    }
}
